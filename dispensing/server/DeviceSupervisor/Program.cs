// ---------------------------------------------------------------------------
// Device Supervisor — 点胶设备管理器 (默认端口 8600)
//   主页面列出所有支持的设备型号; 每台设备 = 独立的 DispenseServer 进程
//   (独立端口 + 独立 data 目录), 设备间状态/程序/生产数据完全隔离。
//   只有启动设备服务后, 该设备端口才有监听, 上位机才能连上。
//
//   启动: DeviceSupervisor.exe [--port 8600] [--data 数据根目录]
//   设备目录: <数据根>/devices.json (首次启动自动生成 4 台预置设备)
//   API:
//     GET  /api/devices                 设备列表 (含运行状态/健康)
//     POST /api/devices/{id}/start      启动设备服务 (拉起 DispenseServer 进程)
//     POST /api/devices/{id}/stop       停止设备服务 (结束进程)
//     GET  /device/?name=..&port=..     设备控制页 (静态托管 Web 控制台)
//   Ctrl+C 退出 (退出前停止所有设备)
// ---------------------------------------------------------------------------

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

var httpPort = 8600;
string dataRoot = Path.Combine(AppContext.BaseDirectory, "supervisor-data");
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--port") httpPort = int.Parse(args[++i]);
    else if (args[i] == "--data") dataRoot = Path.GetFullPath(args[++i]);
}
Directory.CreateDirectory(dataRoot);

// ---- 设备目录 (不存在则生成预置) ----
string catalogPath = Path.Combine(dataRoot, "devices.json");
if (!File.Exists(catalogPath))
{
    var seed = new
    {
        // DispenseServer.exe 路径 (相对 supervisor 输出目录); 服务端需先 Release 编译
        serverExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "DispenseServer", "bin", "Release", "net8.0", "DispenseServer.exe")),
        devices = new[]
        {
            new { id = "five-axis",    name = "五轴点胶机 (AC 双摆头)", profile = "five-axis",    port = 8530, dataDir = "devices/five-axis" },
            new { id = "gantry",       name = "三轴点胶机 · 龙门式",   profile = "gantry",       port = 8531, dataDir = "devices/gantry" },
            new { id = "cantilever",   name = "三轴点胶机 · 悬臂式",   profile = "cantilever",   port = 8532, dataDir = "devices/cantilever" },
            new { id = "moving-table", name = "三轴点胶机 · 工作台移动式", profile = "moving-table", port = 8533, dataDir = "devices/moving-table" },
        },
    };
    File.WriteAllText(catalogPath, JsonSerializer.Serialize(seed,
        new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
}

using var catalogDoc = JsonDocument.Parse(File.ReadAllText(catalogPath));
var root = catalogDoc.RootElement;
string serverExe = root.TryGetProperty("serverExe", out var exeEl)
    ? exeEl.GetString()!
    : Path.Combine(AppContext.BaseDirectory, "DispenseServer.exe");

var devices = root.GetProperty("devices").EnumerateArray().Select(d => new DeviceEntry
{
    Id = d.GetProperty("id").GetString()!,
    Name = d.GetProperty("name").GetString()!,
    Profile = d.GetProperty("profile").GetString()!,
    Port = d.GetProperty("port").GetInt32(),
    DataDir = Path.GetFullPath(Path.Combine(dataRoot, d.GetProperty("dataDir").GetString()!)),
}).ToList();

if (!File.Exists(serverExe))
    Console.WriteLine($"[警告] 找不到 DispenseServer: {serverExe} (请先编译 dispensing/server/DispenseServer)");

// ---- 运行态 ----
var running = new Dictionary<string, Process>();   // deviceId -> process
var exitTimes = new Dictionary<string, DateTime>(); // 停止时间 (卡片显示)

// ---- HTTP 服务 (TcpListener 极简 HTTP/1.1, 不依赖 http.sys — 与设备服务一致地在任意上下文可启动) ----
var listener = new TcpListener(IPAddress.Loopback, httpPort);
listener.Start();
Console.WriteLine($"Device Supervisor — 点胶设备管理器");
Console.WriteLine($"  主页面:   http://localhost:{httpPort}/");
Console.WriteLine($"  设备页:   http://localhost:{httpPort}/device/?name=<设备名>&port=<端口>");
Console.WriteLine($"  设备目录: {catalogPath} (共 {devices.Count} 台)");
Console.WriteLine($"  服务端:   {serverExe}");
Console.WriteLine($"  说明: 设备服务未启动时, 其端口无监听 — 上位机 Studio 无法连接该设备。");
Console.WriteLine($"  Ctrl+C 退出 (退出前停止全部设备)。");
Console.WriteLine();

using var quit = new ManualResetEventSlim(false);
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    foreach (var id in running.Keys.ToList()) StopDevice(id);
    quit.Set();
};

_ = Task.Run(AcceptLoop);
quit.Wait();
Console.WriteLine("已退出。");

// ---------------------------------------------------------------------------
async Task AcceptLoop()
{
    while (!quit.IsSet)
    {
        TcpClient client;
        try { client = await listener.AcceptTcpClientAsync(); }
        catch { break; }
        _ = Task.Run(() => Handle(client));
    }
}

async Task Handle(TcpClient client)
{
    using (client)
    {
        string method = "", path = "/";
        try
        {
            var stream = client.GetStream();
            stream.ReadTimeout = 5000;

            // 读请求行 + 头 (请求体忽略: 本服务只用 POST 触发动作, 无 body)
            var headerBuf = new List<byte>();
            int b;
            int crlf = 0;
            while ((b = stream.ReadByte()) != -1)
            {
                headerBuf.Add((byte)b);
                if (headerBuf.Count > 64 * 1024) return;
                crlf = (b == '\n' && headerBuf.Count >= 4 &&
                        headerBuf[^2] == '\r' && headerBuf[^3] == '\n' && headerBuf[^4] == '\r') ? crlf + 1 : 0;
                if (headerBuf.Count >= 4 && headerBuf[^4] == '\r' && headerBuf[^3] == '\n' &&
                    headerBuf[^2] == '\r' && headerBuf[^1] == '\n') break;
            }
            var head = Encoding.UTF8.GetString(headerBuf.ToArray());
            string[] lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return;
            string[] parts = lines[0].Split(' ');
            if (parts.Length < 2) return;
            method = parts[0].ToUpperInvariant();
            path = parts[1];
            int q = path.IndexOf('?');
            if (q >= 0) path = path[..q];   // 去掉查询串再路由

            object? payload = null;
            int status = 200;
            string? fileMime = null; string? filePath = null;

            if (path == "/api/devices" && method == "GET")
            {
                payload = devices.Select(StatusOf).ToList();
            }
            else if (path.StartsWith("/api/devices/", StringComparison.Ordinal) && path.EndsWith("/start", StringComparison.Ordinal)
                     && method == "POST")
            {
                payload = StartDevice(path.Split('/')[3]);
            }
            else if (path.StartsWith("/api/devices/", StringComparison.Ordinal) && path.EndsWith("/stop", StringComparison.Ordinal)
                     && method == "POST")
            {
                payload = StopDevice(path.Split('/')[3]);
            }
            else if (path == "/" || path == "/index.html")
            {
                fileMime = "text/html; charset=utf-8";
                filePath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html");
            }
            else if (path.StartsWith("/device", StringComparison.Ordinal))
            {
                // 设备控制页: /device/ -> dist/index.html; 其余 /device/xxx -> dist/xxx
                string rel = path["/device".Length..].TrimStart('/');
                if (rel.Length == 0) rel = "index.html";
                string ext = Path.GetExtension(rel).ToLowerInvariant();
                fileMime = ext switch
                {
                    ".html" => "text/html; charset=utf-8",
                    ".js" => "text/javascript; charset=utf-8",
                    ".css" => "text/css; charset=utf-8",
                    ".png" => "image/png",
                    ".svg" => "image/svg+xml",
                    ".json" => "application/json",
                    _ => "application/octet-stream",
                };
                filePath = Path.Combine(AppContext.BaseDirectory, "webdist", rel);
            }
            else
            {
                status = 404;
            }

            byte[] body;
            string contentType;
            if (payload is not null)
            {
                body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload,
                    new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                contentType = "application/json; charset=utf-8";
            }
            else if (filePath is not null && File.Exists(filePath))
            {
                body = await File.ReadAllBytesAsync(filePath);
                contentType = fileMime!;
            }
            else if (status == 200)
            {
                status = 404;
                body = Encoding.UTF8.GetBytes("Not Found");
                contentType = "text/plain; charset=utf-8";
            }
            else
            {
                body = Encoding.UTF8.GetBytes("Not Found");
                contentType = "text/plain; charset=utf-8";
            }

            var resp = new StringBuilder();
            resp.Append($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Not Found")}\r\n");
            resp.Append($"Content-Type: {contentType}\r\n");
            resp.Append($"Content-Length: {body.Length}\r\n");
            resp.Append("Connection: close\r\n");
            resp.Append("Access-Control-Allow-Origin: *\r\n");
            resp.Append("\r\n");
            var headBytes = Encoding.UTF8.GetBytes(resp.ToString());
            await stream.WriteAsync(headBytes);
            await stream.WriteAsync(body);
            await stream.FlushAsync();
        }
        catch (IOException) { }
        catch (SocketException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[http] {method} {path} 处理失败: {ex.Message}");
        }
    }
}

object StatusOf(DeviceEntry d)
{
    bool up = running.TryGetValue(d.Id, out var p) && !p.HasExited;
    bool portOpen = up && PortOpen(d.Port);
    return new
    {
        id = d.Id,
        name = d.Name,
        profile = d.Profile,
        port = d.Port,
        status = up ? (portOpen ? "running" : "starting") : "stopped",
        pid = up ? p!.Id : (int?)null,
        connectUrl = $"ws://localhost:{d.Port}/ws",
        devicePage = $"/device/?name={Uri.EscapeDataString(d.Name)}&port={d.Port}",
        stoppedAt = exitTimes.TryGetValue(d.Id, out var t) ? t.ToString("HH:mm:ss") : null,
    };
}

object StartDevice(string id)
{
    var d = devices.FirstOrDefault(x => x.Id == id);
    if (d is null) return new { ok = false, msg = $"未知设备 {id}" };
    if (running.TryGetValue(id, out var existing) && !existing.HasExited)
        return new { ok = false, msg = $"{d.Name} 已在运行 (PID {existing.Id})" };
    if (!File.Exists(serverExe))
        return new { ok = false, msg = $"找不到 DispenseServer: {serverExe}" };

    Directory.CreateDirectory(d.DataDir);
    var psi = new ProcessStartInfo(serverExe)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
        WorkingDirectory = Path.GetDirectoryName(serverExe)!,
    };
    psi.ArgumentList.Add("--port"); psi.ArgumentList.Add(d.Port.ToString());
    psi.ArgumentList.Add("--data-dir"); psi.ArgumentList.Add(d.DataDir);
    psi.ArgumentList.Add("--profile"); psi.ArgumentList.Add(d.Profile);
    psi.ArgumentList.Add("--name"); psi.ArgumentList.Add(d.Name);

    var proc = Process.Start(psi);
    if (proc is null) return new { ok = false, msg = "进程启动失败" };
    running[id] = proc;
    exitTimes.Remove(id);
    // 转发设备日志到 supervisor 控制台 (带设备前缀, 便于排查)
    _ = Task.Run(async () =>
    {
        try
        {
            string prefix = $"[{id}] ";
            var buf = new char[256];
            int n;
            while ((n = await proc.StandardOutput.ReadAsync(buf, 0, 256)) > 0)
                foreach (var line in new string(buf, 0, n).Split('\n'))
                    if (!string.IsNullOrWhiteSpace(line))
                        Console.WriteLine(prefix + line.TrimEnd('\r'));
        }
        catch { }
    });
    proc.EnableRaisingEvents = true;
    proc.Exited += (_, _) =>
    {
        if (!quit.IsSet)
            Console.WriteLine($"[{id}] 设备进程已退出 (代码 {proc.ExitCode})");
    };
    Console.WriteLine($"[{id}] 启动设备服务 → 端口 {d.Port}, 数据目录 {d.DataDir}");
    return new { ok = true, msg = $"{d.Name} 启动中 (端口 {d.Port})", pid = proc.Id };
}

object StopDevice(string id)
{
    if (!running.TryGetValue(id, out var p) || p.HasExited)
    {
        running.Remove(id);
        exitTimes[id] = DateTime.Now;
        return new { ok = false, msg = "设备未在运行" };
    }
    try { p.Kill(true); } catch { }
    p.WaitForExit(3000);
    running.Remove(id);
    exitTimes[id] = DateTime.Now;
    var d = devices.First(x => x.Id == id);
    Console.WriteLine($"[{id}] 设备服务已停止 (端口 {d.Port} 已释放, 上位机无法再连接)");
    return new { ok = true, msg = $"{d.Name} 已停止" };
}

static bool PortOpen(int port)
{
    try
    {
        // 直连 IPv4 回环 (localhost 可能先解析到 ::1)
        using var c = new TcpClient();
        var ar = c.BeginConnect(IPAddress.Loopback, port, null, null);
        bool done = ar.AsyncWaitHandle.WaitOne(400);
        if (!done) { c.Close(); return false; }
        c.EndConnect(ar);
        c.Close();
        return true;
    }
    catch { return false; }
}

sealed class DeviceEntry
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Profile { get; init; }
    public required int Port { get; init; }
    public required string DataDir { get; init; }
}
