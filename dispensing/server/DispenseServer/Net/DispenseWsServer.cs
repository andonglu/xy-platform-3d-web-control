using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DispenseServer.Core;
using DispenseServer.Collision;

namespace DispenseServer.Net;

/// <summary>
/// 点胶设备 WebSocket 服务 (TcpListener + 极简 WS 协议实现, 不依赖 http.sys)。
/// 
/// 下发: hello / state(30Hz) / path(3D) / event / collision_alarm
/// 接收:
///   home / ptp / jog / valve / upload(路径上传) / run / estop / reset_alarm
///   add_zone(添加禁止区) / list_zones
/// </summary>
public sealed class DispenseWsServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly DispenseController _controller;
    private readonly CollisionChecker _collision;
    private readonly ProgramStore? _store;
    private readonly IoController? _io;
    private readonly ProductionStore? _productionStore;
    private readonly VirtualProductionController? _production;

    private sealed class ClientSession
    {
        public NetworkStream Stream { get; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public volatile bool Closed;
        public bool IsOpen => !Closed;
        public ClientSession(NetworkStream stream) => Stream = stream;
        /// 接收缓冲 (减少小读次数)
        public byte[] RxBuf { get; } = new byte[16 * 1024];
        public int RxLen;   // 缓冲内未消费字节数
        public int RxPos;
    }

    private readonly ConcurrentDictionary<Guid, ClientSession> _clients = new();
    private readonly CancellationTokenSource _cts = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public DispenseWsServer(DispenseController controller, CollisionChecker collision,
        ProgramStore? store = null, IoController? io = null,
        string prefix = "http://localhost:8530/",
        ProductionStore? productionStore = null, VirtualProductionController? production = null)
    {
        _controller = controller;
        _collision = collision;
        _store = store;
        _io = io;
        _productionStore = productionStore;
        _production = production;
        int port = new Uri(prefix).Port;
        _listener = new TcpListener(IPAddress.Loopback, port);

        _controller.OnState += msg => Broadcast(msg);
        _controller.OnPath += msg => Broadcast(msg);
        _controller.OnEvent += (level, text) => Broadcast(new { type = "event", level, msg = text });
        _controller.OnMoveDone += seq => Broadcast(new { type = "move_done", seq });
        _controller.Glue.OnEvent += (level, text) => Broadcast(new { type = "event", level, msg = $"[胶水] {text}" });
        if (_production is not null)
        {
            _production.OnSnapshot += snapshot => Broadcast(ProductionMessage(snapshot));
            _production.OnEvent += (level, text) => Broadcast(new { type = "event", level, msg = text });
        }
    }

    public void Start()
    {
        _listener.Start();
        _ = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { break; }
            catch (ObjectDisposedException) { break; }

            _ = Task.Run(() => HandshakeAndReceive(client));
        }
    }

    // ---- WebSocket 握手 (RFC6455) ----
    private static readonly byte[] WsGuid = Encoding.ASCII.GetBytes("258EAFA5-E914-47DA-95CA-C5AB0DC85B11");

    private async Task HandshakeAndReceive(TcpClient client)
    {
        string remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        try
        {
            var stream = client.GetStream();
            stream.ReadTimeout = 10_000;

            // 读 HTTP 请求头
            var head = new List<byte>();
            int b;
            while ((b = stream.ReadByte()) != -1)
            {
                head.Add((byte)b);
                if (head.Count > 16 * 1024) { client.Close(); return; }
                int n = head.Count;
                if (n >= 4 && head[n - 4] == '\r' && head[n - 3] == '\n' && head[n - 2] == '\r' && head[n - 1] == '\n')
                    break;
            }
            if (b == -1) { client.Close(); return; }
            string text = Encoding.UTF8.GetString(head.ToArray());
            string[] lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0 || !lines[0].StartsWith("GET ", StringComparison.Ordinal)) { client.Close(); return; }

            string? key = null, upgrade = null;
            foreach (var line in lines.Skip(1))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                string name = line[..colon].Trim(), value = line[(colon + 1)..].Trim();
                if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase)) key = value;
                else if (name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)) upgrade = value;
            }
            if (key is null || (upgrade ?? "").IndexOf("websocket", StringComparison.OrdinalIgnoreCase) < 0)
            {
                var err = Encoding.UTF8.GetBytes("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(err);
                client.Close();
                return;
            }

            using var sha = SHA1.Create();
            byte[] acceptBytes = sha.ComputeHash(Encoding.ASCII.GetBytes(key).Concat(WsGuid).ToArray());
            string accept = Convert.ToBase64String(acceptBytes);
            var resp = Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
            await stream.WriteAsync(resp);

            var session = new ClientSession(stream);
            var id = Guid.NewGuid();
            _clients[id] = session;
            Console.WriteLine($"[ws-dispense] 客户端接入 {remote} (在线 {_clients.Count})");
            await ReceiveLoop(id, session);
        }
        catch (IOException) { client.Close(); }
        catch (SocketException) { client.Close(); }
        catch (Exception ex)
        {
            Console.WriteLine($"[ws-dispense] 握手失败 {remote}: {ex.Message}");
            client.Close();
        }
    }

    // ---- WebSocket 帧接收: 文本/分片/close/ping ----
    private async Task ReceiveLoop(Guid id, ClientSession session)
    {
        const int MaxMessage = 16 * 1024 * 1024;   // 大模型分片消息上限
        try
        {
            await SendTo(session, new { type = "hello", server = "DispenseServer .NET 8 (3D 点胶)", ver = 1 });
            await ReplayStoredData(session);

            var message = new MemoryStream();
            while (session.IsOpen && !_cts.IsCancellationRequested)
            {
                // 帧头: 2 字节
                var hdr = await ReadExact(session, 2);
                if (hdr is null) break;
                bool fin = (hdr[0] & 0x80) != 0;
                int opcode = hdr[0] & 0x0F;
                bool masked = (hdr[1] & 0x80) != 0;
                long len = hdr[1] & 0x7F;
                if (len == 126)
                {
                    var ext = await ReadExact(session, 2);
                    if (ext is null) break;
                    len = (ext[0] << 8) | ext[1];
                }
                else if (len == 127)
                {
                    var ext = await ReadExact(session, 8);
                    if (ext is null) break;
                    len = BitConverter.ToInt64(ext.Reverse().ToArray());   // 网络字节序
                }
                if (len > MaxMessage) break;

                byte[]? mask = null;
                if (masked)
                {
                    mask = await ReadExact(session, 4);
                    if (mask is null) break;
                }
                var payload = len == 0 ? Array.Empty<byte>() : await ReadExact(session, (int)len);
                if (payload is null) break;
                if (masked)
                    for (int i = 0; i < payload.Length; i++) payload[i] ^= mask![i % 4];

                switch (opcode)
                {
                    case 0x8:   // close
                        await SendFrame(session, 0x8, payload);
                        session.Closed = true;
                        break;
                    case 0x9:   // ping -> pong
                        await SendFrame(session, 0xA, payload);
                        break;
                    case 0xA:   // pong: 忽略
                        break;
                    case 0x1:   // text
                    case 0x0:   // continuation
                    case 0x2:   // binary (按文本处理由上层 JSON 解析报错保护)
                        message.Write(payload, 0, payload.Length);
                        if (fin && message.Length > 0)
                        {
                            string json = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                            message.SetLength(0);
                            HandleCommand(session, json);
                        }
                        break;
                    default:
                        session.Closed = true;
                        break;
                }
                if (!session.IsOpen) break;
            }
        }
        catch (IOException) { }
        catch (SocketException) { }
        catch (OperationCanceledException) { }
        finally
        {
            session.Closed = true;
            _clients.TryRemove(id, out _);
            try { session.Stream.Close(); } catch { }
            Console.WriteLine($"[ws-dispense] 客户端离开 (在线 {_clients.Count})");
        }
    }

    /// <summary>从会话缓冲读满 n 字节; 断链返回 null</summary>
    private static async Task<byte[]?> ReadExact(ClientSession s, int n)
    {
        var buf = new byte[n];
        int got = 0;
        while (got < n)
        {
            if (s.RxPos < s.RxLen)
            {
                int take = Math.Min(n - got, s.RxLen - s.RxPos);
                Array.Copy(s.RxBuf, s.RxPos, buf, got, take);
                s.RxPos += take;
                got += take;
                continue;
            }
            s.RxPos = 0;
            s.RxLen = 0;
            int r = await s.Stream.ReadAsync(s.RxBuf, 0, s.RxBuf.Length);
            if (r <= 0) return null;
            s.RxLen = r;
        }
        return buf;
    }

    /// <summary>发送 WS 帧 (服务端→客户端不掩码)</summary>
    private static async Task SendFrame(ClientSession s, int opcode, byte[] payload)
    {
        await s.SendLock.WaitAsync();
        try
        {
            if (s.Closed) return;
            using var ms = new MemoryStream(capacity: payload.Length + 10);
            ms.WriteByte((byte)(0x80 | opcode));
            if (payload.Length < 126)
            {
                ms.WriteByte((byte)payload.Length);
            }
            else if (payload.Length <= 0xFFFF)
            {
                ms.WriteByte(126);
                ms.WriteByte((byte)(payload.Length >> 8));
                ms.WriteByte((byte)payload.Length);
            }
            else
            {
                ms.WriteByte(127);
                for (int i = 7; i >= 0; i--) ms.WriteByte((byte)((long)payload.Length >> (8 * i)));
            }
            ms.Write(payload, 0, payload.Length);
            await s.Stream.WriteAsync(ms.GetBuffer(), 0, (int)ms.Length);
            await s.Stream.FlushAsync();
        }
        catch (IOException) { s.Closed = true; }
        catch (SocketException) { s.Closed = true; }
        catch (ObjectDisposedException) { }
        finally { s.SendLock.Release(); }
    }

    private void HandleCommand(ClientSession source, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            // 旧客户端使用 type，P9 host 固定使用 cmd；两者仅在接收端兼容。
            string type = root.TryGetProperty("type", out var typeEl) ? typeEl.GetString() ?? "" :
                root.TryGetProperty("cmd", out var cmdEl) ? cmdEl.GetString() ?? "" : "";

            switch (type)
            {
                case "home": if (!RejectProductionConflict("home")) _controller.Home(); break;
                case "ptp":
                    if (RejectProductionConflict("ptp")) break;
                    if (!AxisAvailable(root, out var ptpAxis)) break;
                    _controller.Ptp(ptpAxis,
                                    root.GetProperty("pos").GetDouble());
                    break;
                case "jog":
                    if (RejectProductionConflict("jog")) break;
                    if (!AxisAvailable(root, out var jogAxis)) break;
                    _controller.Jog(jogAxis,
                                    root.GetProperty("dir").GetInt32());
                    break;
                case "valve":
                    if (!RejectProductionConflict("valve")) _controller.SetValve(root.GetProperty("on").GetBoolean());
                    break;

                // ---------------- 胶阀选择与工艺参数 (四种点胶阀模拟) ----------------
                case "valve_select":
                {
                    if (RejectProductionConflict("valve_select")) break;
                    string kindStr = root.GetProperty("kind").GetString() ?? "";
                    if (!Enum.TryParse<ValveKind>(kindStr, ignoreCase: true, out var kind))
                    {
                        Broadcast(new { type = "event", level = "warn",
                            msg = $"未知胶阀类型: '{kindStr}' (可选: syringe / pneumatic / screw / jet)" });
                        break;
                    }
                    string? err = _controller.SelectValve(kind);
                    if (err is not null) Broadcast(new { type = "event", level = "warn", msg = err });
                    break;
                }
                case "valve_params":
                {
                    var cur = _controller.Valve.Params;
                    var vp = new ValveParams(
                        DispenseTimeMs: root.TryGetProperty("dispenseTimeMs", out var vdt) ? vdt.GetDouble() : cur.DispenseTimeMs,
                        PressureKpa: root.TryGetProperty("pressureKpa", out var vpK) ? vpK.GetDouble() : cur.PressureKpa,
                        VacuumKpa: root.TryGetProperty("vacuumKpa", out var vv) ? vv.GetDouble() : cur.VacuumKpa,
                        FrequencyHz: root.TryGetProperty("frequencyHz", out var vf) ? vf.GetDouble() : cur.FrequencyHz,
                        TemperatureC: root.TryGetProperty("temperatureC", out var vt) ? vt.GetDouble() : cur.TemperatureC,
                        Channel: root.TryGetProperty("channel", out var vc) ? vc.GetInt32() : cur.Channel);
                    _controller.SetValveParams(vp);
                    var v = _controller.Valve;
                    Broadcast(new { type = "event", level = "ok",
                        msg = $"胶阀参数已下发: {v.DisplayName} CH{vp.Channel} " +
                              $"时间 {vp.DispenseTimeMs}ms / 压力(转速) {vp.PressureKpa} / 回吸 {vp.VacuumKpa}kPa / " +
                              $"频率 {vp.FrequencyHz}Hz / 温度 {vp.TemperatureC}℃" });
                    break;
                }

                // ---------------- 低层运动接口 (激光风格: 服务端只执行插补, 工艺在上位机) ----------------
                case "line":
                {
                    if (RejectProductionConflict("line")) break;
                    var targets = new double?[Axes.Count];
                    foreach (var name in new[] { "x", "y", "z", "a", "c" })
                    {
                        int ai = Axes.FromName(name);
                        if (ai < 0 || ai >= Axes.Count) continue;
                        if (root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number)
                            targets[ai] = el.GetDouble();
                    }
                    double feed = root.GetProperty("feed").GetDouble();
                    long seq = root.TryGetProperty("seq", out var sq) ? sq.GetInt64() : 0;
                    string? err = _controller.EnqueueLine(targets, feed, seq);
                    if (err is not null)
                        Broadcast(new { type = "event", level = "warn", msg = $"line #{seq} 被拒绝: {err}" });
                    break;
                }
                case "motion_pause": _controller.MotionPause(); break;
                case "motion_resume": _controller.MotionResume(); break;
                case "motion_cancel": _controller.MotionCancel(); break;

                // ---------------- 胶水工艺参数 ( glue_flow = 手动流量覆盖, 0 取消覆盖交还阀物理) ----------------
                case "glue_flow":
                {
                    double mm3 = root.GetProperty("mm3PerSec").GetDouble();
                    string? err = _controller.SetGlueFlowOverride(mm3 <= 0 ? null : mm3);
                    if (err is not null) Broadcast(new { type = "event", level = "warn", msg = err });
                    break;
                }

                // ---------------- 设备世界参数 (料位/卸料位/夹具位姿) ----------------
                case "world_config":
                {
                    if (_controller.World is null)
                    {
                        Broadcast(new { type = "event", level = "warn", msg = "世界模拟未启用" });
                        break;
                    }
                    Pose3D ReadPose(string key, Pose3D fallback) =>
                        root.TryGetProperty(key, out var pe)
                            ? new Pose3D(
                                pe.TryGetProperty("x", out var px) ? px.GetDouble() : fallback.X,
                                pe.TryGetProperty("y", out var py) ? py.GetDouble() : fallback.Y,
                                pe.TryGetProperty("z", out var pz) ? pz.GetDouble() : fallback.Z)
                            : fallback;
                    var cur = _controller.World.Recipe;
                    var recipe = new LoadingRecipe(
                        ReadPose("pick", cur.Pick), ReadPose("unload", cur.Unload),
                        root.TryGetProperty("approachMm", out var am) ? am.GetDouble() : cur.ApproachMm,
                        root.TryGetProperty("liftMm", out var lm) ? lm.GetDouble() : cur.LiftMm,
                        root.TryGetProperty("actionDelayMs", out var dm) ? dm.GetInt32() : cur.ActionDelayMs);
                    _controller.World.Configure(recipe, ReadPose("fixture", _controller.World.FixturePose));
                    break;
                }

                case "upload":
                    if (!RejectProductionConflict("upload")) HandleUpload(root);
                    break;

                case "run": if (!RejectProductionConflict("run")) _controller.RunJob(); break;
                case "estop": _controller.EmergencyStop(); break;
                case "reset_alarm": _controller.ResetAlarm(); break;

                case "add_zone":
                    var zone = new CollisionChecker.Aabb(
                        root.GetProperty("xmin").GetDouble(),
                        root.GetProperty("xmax").GetDouble(),
                        root.GetProperty("ymin").GetDouble(),
                        root.GetProperty("ymax").GetDouble(),
                        root.GetProperty("zmin").GetDouble(),
                        root.GetProperty("zmax").GetDouble(),
                        root.GetProperty("name").GetString() ?? "zone");
                    _collision.AddForbiddenZone(zone);
                    Broadcast(new { type = "event", level = "ok", msg = $"禁止区已添加: {zone.Name}" });
                    break;

                case "list_zones":
                    var zones = _collision.GetForbiddenZones();
                    Broadcast(new { type = "zones", zones = zones.Select(z => new { z.Name, z.XMin, z.XMax, z.YMin, z.YMax, z.ZMin, z.ZMax }) });
                    break;

                case "config_axis":
                {
                    int axisIdx = Axes.FromName(root.GetProperty("axis").GetString() ?? "");
                    if (axisIdx < 0 || axisIdx >= Axes.Count)
                    {
                        Broadcast(new { type = "event", level = "error",
                            msg = axisIdx < 0 ? "无效轴名" : $"该设备无轴 {root.GetProperty("axis").GetString()} (本机 {Axes.Count} 轴)" });
                        break;
                    }
                    var cfg = new AxisConfig(
                        TravelMin: root.GetProperty("travelMin").GetDouble(),
                        TravelMax: root.GetProperty("travelMax").GetDouble(),
                        HomePos: root.GetProperty("homePos").GetDouble(),
                        LimitNegative: root.GetProperty("limitNeg").GetDouble(),
                        LimitPositive: root.GetProperty("limitPos").GetDouble(),
                        HomeSensorPos: root.GetProperty("homeSensor").GetDouble(),
                        HomeVel: root.TryGetProperty("homeVel", out var hv) ? hv.GetDouble() : 20);
                    _controller.ConfigureAxis(axisIdx, cfg);
                    break;
                }

                case "get_config":
                    var configs = _controller.GetConfigs();
                    Broadcast(new
                    {
                        type = "config",
                        axes = configs.Select((c, i) => new
                        {
                            name = Axes.Names[i],
                            travelMin = c.TravelMin,
                            travelMax = c.TravelMax,
                            homePos = c.HomePos,
                            limitNeg = c.LimitNegative,
                            limitPos = c.LimitPositive,
                            homeSensor = c.HomeSensorPos,
                            homeVel = c.HomeVel,
                        }),
                    });
                    break;

                // ---------------- 脱机程序存储 (P3) ----------------
                case "program_save": HandleProgramSave(root); break;
                case "program_list":
                {
                    if (_store is null) { Broadcast(new { type = "event", level = "warn", msg = "程序仓库未启用" }); break; }
                    Broadcast(new
                    {
                        type = "programs",
                        programs = _store.List().Select(p => new
                        {
                            id = p.Id, name = p.Name,
                            stepCount = p.StepCount, pointCount = p.PointCount,
                            savedUtc = p.SavedUtc,
                        }),
                    });
                    break;
                }
                case "program_load": if (!RejectProductionConflict("program_load")) HandleProgramLoad(root, run: false); break;
                case "program_run": if (!RejectProductionConflict("program_run")) HandleProgramLoad(root, run: true); break;
                case "program_delete":
                {
                    if (_store is null) { Broadcast(new { type = "event", level = "warn", msg = "程序仓库未启用" }); break; }
                    int id = root.GetProperty("id").GetInt32();
                    if (_store.Delete(id)) Broadcast(new { type = "event", level = "ok", msg = $"程序 {id} 已删除" });
                    else Broadcast(new { type = "event", level = "error", msg = $"程序 {id} 不存在" });
                    break;
                }

                // ---------------- 五轴 RTCP (P4) ----------------
                case "rtcp":
                    if (Axes.Count < 5)
                    {
                        Broadcast(new { type = "event", level = "warn", msg = "三轴设备不支持 RTCP / 五轴联动" });
                        break;
                    }
                    if (!RejectProductionConflict("rtcp")) _controller.SetRtcp(root.GetProperty("on").GetBoolean());
                    break;
                case "rtcp_calibrate":
                    if (Axes.Count < 5)
                    {
                        Broadcast(new { type = "event", level = "warn", msg = "三轴设备不支持 RTCP / 五轴联动" });
                        break;
                    }
                    if (!RejectProductionConflict("rtcp_calibrate")) _controller.CalibrateRtcp();
                    break;
                case "config_machine":
                {
                    // { toolLengthMm }
                    if (root.TryGetProperty("toolLengthMm", out var tl) && tl.GetDouble() > 0)
                    {
                        _controller.Kinematics.ToolLength = tl.GetDouble();
                        _controller.RealGeometry.ToolLength = tl.GetDouble();
                        Broadcast(new { type = "event", level = "ok", msg = $"工具长度已配置: {tl.GetDouble()}mm" });
                    }
                    break;
                }

                // ---------------- 虚拟 IO 注入 (P3) ----------------
                case "io_write":
                {
                    if (_io is null) { Broadcast(new { type = "event", level = "warn", msg = "IO 层未启用" }); break; }
                    string ioId = root.GetProperty("id").GetString() ?? "";
                    bool ioOn = root.GetProperty("on").GetBoolean();
                    string? err = _io.SetInput(ioId, ioOn);
                    if (err is not null) Broadcast(new { type = "event", level = "warn", msg = err });
                    break;
                }
                case "io_list":
                    Broadcast(new
                    {
                        type = "io_defs",
                        inputs = IoController.InputDefs,
                        outputs = IoController.OutputDefs,
                    });
                    break;

                // ---------------- 原始模型与连续生产 (P9) ----------------
                case "model_begin": HandleModelBegin(source, root); break;
                case "model_chunk": HandleModelChunk(source, root); break;
                case "model_commit": HandleModelCommit(source, root); break;
                case "production_config": HandleProductionConfig(source, root); break;
                case "production_start":
                case "production_pause":
                case "production_resume":
                case "production_stop":
                case "production_reset":
                case "production_retry":
                case "production_step":
                case "production_confirm":
                    HandleProductionCommand(source, root, type);
                    break;

                default:
                    Broadcast(new { type = "event", level = "warn", msg = $"未知指令: {type}" });
                    break;
            }
        }
        catch (Exception ex)
        {
            Broadcast(new { type = "event", level = "error", msg = $"指令解析失败: {ex.Message}" });
        }
    }

    private bool RejectProductionConflict(string command)
    {
        if (_production?.IsActive != true) return false;
        Broadcast(new { type = "event", level = "warn",
            msg = $"生产状态 {_production.Snapshot.Phase} 中拒绝冲突指令 {command}" });
        return true;
    }

    /// <summary>机型轴防护: 解析轴名并检查本设备是否有该轴 (三轴设备无 A/C)</summary>
    private bool AxisAvailable(JsonElement root, out int axis)
    {
        axis = Axes.FromName(root.GetProperty("axis").GetString() ?? "");
        if (axis < 0 || axis >= Axes.Count)
        {
            Broadcast(new { type = "event", level = "warn",
                msg = $"该设备无轴 '{root.GetProperty("axis").GetString()}' (本机 {Axes.Count} 轴)" });
            return false;
        }
        return true;
    }

    private void HandleModelBegin(ClientSession source, JsonElement root)
    {
        string? modelId = null;
        try
        {
            var begin = root.Deserialize<ModelBeginDto>(JsonOpts) ?? throw new InvalidDataException("model_begin 内容为空");
            modelId = begin.ModelId;
            if (_productionStore is null) throw new InvalidOperationException("模型仓库未启用");
            _productionStore.BeginModel(begin);
            SendModelAck(source, modelId, true, null);
            Broadcast(new
            {
                type = "model_begin", cmd = "model_begin", begin.ModelId, begin.FileName, begin.Unit,
                begin.Sha256, begin.TotalBytes, begin.TotalChunks,
            });
        }
        catch (Exception ex) { SendModelAck(source, modelId, false, ex.Message); }
    }

    private void HandleModelChunk(ClientSession source, JsonElement root)
    {
        string? modelId = null;
        try
        {
            var chunk = root.Deserialize<ModelChunkDto>(JsonOpts) ?? throw new InvalidDataException("model_chunk 内容为空");
            modelId = chunk.ModelId;
            if (_productionStore is null) throw new InvalidOperationException("模型仓库未启用");
            _productionStore.AddModelChunk(chunk);
            SendModelAck(source, modelId, true, null);
            Broadcast(new { type = "model_chunk", cmd = "model_chunk", chunk.ModelId, chunk.Index, chunk.Data });
        }
        catch (Exception ex) { SendModelAck(source, modelId, false, ex.Message); }
    }

    private void HandleModelCommit(ClientSession source, JsonElement root)
    {
        string? modelId = null;
        try
        {
            modelId = root.GetProperty("modelId").GetString();
            if (string.IsNullOrWhiteSpace(modelId)) throw new InvalidDataException("模型 ID 不能为空");
            if (_productionStore is null) throw new InvalidOperationException("模型仓库未启用");
            _productionStore.CommitModel(modelId);
            SendModelAck(source, modelId, true, null);
            Broadcast(new { type = "model_commit", cmd = "model_commit", modelId });
        }
        catch (Exception ex) { SendModelAck(source, modelId, false, ex.Message); }
    }

    private static void SendModelAck(ClientSession source, string? modelId, bool ok, string? error)
        => _ = SendTo(source, new { type = "model_ack", modelId = modelId ?? "", ok, error = error ?? "" });

    private void HandleProductionConfig(ClientSession source, JsonElement root)
    {
        string projectId = "";
        long revision = 0;
        try
        {
            var envelope = root.Deserialize<ProductionEnvelope>(JsonOpts)
                           ?? throw new InvalidDataException("production_config 内容为空");
            projectId = envelope.ProjectId ?? "";
            revision = envelope.Revision;
            if (_productionStore is null || _production is null)
                throw new InvalidOperationException("生产仓库或控制器未启用");
            _production.Configure(envelope);       // 先完成路径预检，失败不写存储
            _productionStore.SaveRecipe(envelope); // 再原子保存完整工程
            _ = SendTo(source, new { type = "production_ack", projectId, revision, ok = true, error = "" });
            Broadcast(RecipeMessage(envelope));
        }
        catch (Exception ex)
        {
            _ = SendTo(source, new { type = "production_ack", projectId, revision, ok = false, error = ex.Message });
        }
    }

    private void HandleProductionCommand(ClientSession source, JsonElement root, string command)
    {
        string projectId = root.TryGetProperty("projectId", out var p) ? p.GetString() ?? "" : "";
        long revision = root.TryGetProperty("revision", out var r) && r.TryGetInt64(out var value) ? value : 0;
        bool ok = false;
        string error = "";
        try
        {
            if (_production is null) throw new InvalidOperationException("生产控制器未启用");
            var current = _production.CurrentEnvelope;
            if (!string.IsNullOrEmpty(projectId) && current is not null &&
                (!string.Equals(projectId, current.ProjectId, StringComparison.Ordinal) || revision != current.Revision))
                throw new InvalidOperationException($"工程修订不匹配，服务端当前为 {current.ProjectId} / {current.Revision}");
            ok = command switch
            {
                "production_start" => _production.Start(),
                "production_pause" => _production.Pause(),
                "production_resume" => _production.Resume(),
                "production_stop" => _production.Stop(),
                "production_reset" => ResetProduction(),
                "production_retry" => _production.Retry(),
                "production_step" => _production.Step(),
                "production_confirm" => _production.Confirm(root.GetProperty("signal").GetString() ?? ""),
                _ => false,
            };
            if (!ok) error = _production.Snapshot.Error ?? "当前生产状态不接受该命令";
            Broadcast(ProductionMessage(_production.Snapshot));
        }
        catch (Exception ex) { error = ex.Message; }
        _ = SendTo(source, new { type = "production_ack", projectId, revision, ok, error });
    }

    private bool ResetProduction()
    {
        _production!.Reset();
        return true;
    }

    private static object RecipeMessage(ProductionEnvelope envelope) => new
    {
        type = "production_config", cmd = "production_config", envelope.ProjectId, envelope.Revision,
        envelope.ModelId, envelope.Config, envelope.Steps,
    };

    private static object ProductionMessage(ProductionSnapshot snapshot) => new
    {
        type = "production", snapshot.Phase, snapshot.RunId, snapshot.PieceIndex,
        snapshot.CompletedCount, snapshot.BatchCount, snapshot.Progress,
        snapshot.PartPresent, snapshot.Clamped, snapshot.WorkpiecePose,
        snapshot.Error, snapshot.Paused, snapshot.CanRetry,
    };

    /// <summary>新连接先重放所有已校验模型，再补发当前配方，最后接收实时命令。</summary>
    private async Task ReplayStoredData(ClientSession session)
    {
        if (_productionStore is null) return;
        foreach (var model in _productionStore.ListModels())
        {
            byte[] bytes = _productionStore.ReadModel(model.ModelId);
            await SendTo(session, new
            {
                type = "model_begin", cmd = "model_begin", model.ModelId, model.FileName, model.Unit,
                model.Sha256, model.TotalBytes, model.TotalChunks,
            });
            for (int i = 0; i < model.TotalChunks; i++)
            {
                int offset = i * ProductionStore.ChunkSize;
                int length = (int)Math.Min(ProductionStore.ChunkSize, bytes.LongLength - offset);
                string data = Convert.ToBase64String(bytes, offset, length);
                await SendTo(session, new { type = "model_chunk", cmd = "model_chunk", model.ModelId, index = i, data });
            }
            await SendTo(session, new { type = "model_commit", cmd = "model_commit", model.ModelId });
        }
        if (_productionStore.CurrentRecipe is not null)
            await SendTo(session, RecipeMessage(_productionStore.CurrentRecipe));
        if (_production is not null) await SendTo(session, ProductionMessage(_production.Snapshot));
    }

    /// <summary>program_save: 步骤 → 程序仓库 (原子落盘), 返回程序编号</summary>
    private void HandleProgramSave(JsonElement root)
    {
        if (_store is null) { Broadcast(new { type = "event", level = "warn", msg = "程序仓库未启用" }); return; }
        try
        {
            string name = root.GetProperty("name").GetString() ?? "program";
            var steps = ParseSteps(root.GetProperty("steps"));
            var program = _store.Save(name, steps);
            Broadcast(new { type = "event", level = "ok",
                msg = $"程序已保存: #{program.Id} {program.Name} ({program.StepCount} 步 / {program.PointCount} 点)" });
        }
        catch (Exception ex)
        {
            Broadcast(new { type = "event", level = "error", msg = $"程序保存失败: {ex.Message}" });
        }
    }

    /// <summary>program_load / program_run: 从仓库装载到控制器 (run=true 时立即执行)</summary>
    private void HandleProgramLoad(JsonElement root, bool run)
    {
        if (_store is null) { Broadcast(new { type = "event", level = "warn", msg = "程序仓库未启用" }); return; }
        int id = root.GetProperty("id").GetInt32();
        var program = _store.Get(id);
        if (program is null) { Broadcast(new { type = "event", level = "error", msg = $"程序 {id} 不存在" }); return; }
        var paths = JobBuilder.BuildPaths(program.Steps);
        if (paths.Count == 0) { Broadcast(new { type = "event", level = "error", msg = $"程序 {id} 无有效路径" }); return; }
        if (!_controller.UploadPaths(paths, PathSampler3D.Sample(paths.SelectMany(p => p.Segments)), program.Name)) return;
        Broadcast(new { type = "event", level = "ok", msg = $"程序 {id}《{program.Name}》已装载" });
        if (run)
        {
            _controller.RunJob();
        }
    }

    private static List<JobStepDto> ParseSteps(JsonElement stepsEl)
    {
        var steps = new List<JobStepDto>();
        foreach (var el in stepsEl.EnumerateArray())
        {
            steps.Add(new JobStepDto(
                Kind: el.GetProperty("kind").GetString() ?? "",
                Target: el.TryGetProperty("target", out var t) ? t.Deserialize<double[]>() : null,
                Points: el.TryGetProperty("points", out var p) ? p.Deserialize<double[][]>() : null,
                ArcVia: el.TryGetProperty("arcVia", out var av) ? av.Deserialize<double[]>() : null,
                Feed: el.TryGetProperty("feed", out var f) ? f.GetDouble() : 80,
                ValveOn: el.TryGetProperty("valveOn", out var v) ? v.GetBoolean() : true,
                DwellMs: el.TryGetProperty("dwellMs", out var d) ? d.GetDouble() : 0,
                OpenDelayMs: el.TryGetProperty("openDelayMs", out var od) ? od.GetDouble() : 0,
                EarlyCloseMs: el.TryGetProperty("earlyCloseMs", out var ec) ? ec.GetDouble() : 0,
                CloseDelayMs: el.TryGetProperty("closeDelayMs", out var cd) ? cd.GetDouble() : 0,
                RetractMm: el.TryGetProperty("retractMm", out var rt) ? rt.GetDouble() : 0,
                Normals: el.TryGetProperty("normals", out var nm) ? nm.Deserialize<double[][]>() : null));
        }
        return steps;
    }

    private void HandleUpload(JsonElement root)
    {
        var name = root.GetProperty("name").GetString() ?? "job";
        var steps = ParseSteps(root.GetProperty("steps"));
        var paths = JobBuilder.BuildPaths(steps);
        var preview = PathSampler3D.Sample(paths.SelectMany(p => p.Segments), 1.0);
        _controller.UploadPaths(paths, preview, name);
    }

    public void Broadcast(object msg)
    {
        string text = JsonSerializer.Serialize(msg, JsonOpts);
        foreach (var (id, session) in _clients)
        {
            if (!session.IsOpen) { _clients.TryRemove(id, out _); continue; }
            _ = SendTo(session, text);
        }
    }

    private static async Task SendTo(ClientSession session, object msg)
        => await SendTo(session, JsonSerializer.Serialize(msg, JsonOpts));

    private static async Task SendTo(ClientSession session, string text)
    {
        if (!session.IsOpen) return;
        await SendFrame(session, 0x1, Encoding.UTF8.GetBytes(text));
    }

    public void Dispose()
    {
        _cts.Cancel();
        foreach (var (_, session) in _clients)
        {
            session.Closed = true;
            try { session.Stream.Close(); } catch { }
        }
        _clients.Clear();
        try { _listener.Stop(); } catch (ObjectDisposedException) { }
    }
}
