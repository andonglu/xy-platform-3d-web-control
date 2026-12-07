using DispenseHost.Net;
using DispenseHost.PatternPlan;
using Point3D = DispenseHost.CadImport.Point3D;

namespace GantryHost;

/// <summary>
/// 三轴龙门点胶机上位机 — 独立 exe, 复用 DispenseHost.Core。
///
/// 架构 (与激光设备一致):
///   服务端只提供设备原语 —— 轴运动(line 插补)、胶阀开关、IO(上料/下料/夹紧命令 +
///   到位/夹紧/溢胶传感器)、撞机检测、胶水物理模拟(连续开阀胶宽增长/溢胶)。
///   点胶工艺全部在本上位机实现 —— 图案规划、生产循环(上料→夹紧→点胶→下料)、
///   出胶量控制(流量设置 + 提前关胶距离)。
/// </summary>
public sealed class MainForm : Form
{
    private DispenseClient _client = new();
    private string _clientUrl = "";
    private readonly List<PlannedPattern> _patterns = new();

    // ---- 生产引擎 ----
    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private bool _runPaused;
    private bool _valveWasOpen;   // 暂停时记录阀状态, 恢复时重新打开

    // ---- UI ----
    private readonly TextBox _txtUrl = new() { Text = "ws://localhost:8531/ws" };
    private readonly Button _btnConnect = new() { Text = "连接" };
    private readonly Label _lblConn = new() { Text = "● 未连接", AutoSize = true };
    private readonly Label _lblAxes = new() { Text = "X 0.000  Y 0.000  Z 0.000", AutoSize = true };

    private readonly ComboBox _cmbKind = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly NumericUpDown _numCx = new() { DecimalPlaces = 1, Increment = 5, Minimum = -150, Maximum = 150, Value = 0 };
    private readonly NumericUpDown _numCy = new() { DecimalPlaces = 1, Increment = 5, Minimum = -150, Maximum = 150, Value = 0 };
    private readonly NumericUpDown _numR = new() { DecimalPlaces = 1, Increment = 5, Minimum = 1, Maximum = 140, Value = 25 };
    private readonly NumericUpDown _numW = new() { DecimalPlaces = 1, Increment = 5, Minimum = 2, Maximum = 290, Value = 60 };
    private readonly NumericUpDown _numH = new() { DecimalPlaces = 1, Increment = 5, Minimum = 2, Maximum = 290, Value = 40 };
    private readonly NumericUpDown _numCorner = new() { DecimalPlaces = 1, Increment = 1, Minimum = 0, Maximum = 40, Value = 6 };
    private readonly NumericUpDown _numFeed = new() { DecimalPlaces = 0, Increment = 10, Minimum = 1, Maximum = 300, Value = 60 };
    private readonly Label _lblR = new() { Text = "半径 R", AutoSize = true };
    private readonly Label _lblW = new() { Text = "宽", AutoSize = true, Visible = false };
    private readonly Label _lblH = new() { Text = "高", AutoSize = true, Visible = false };
    private readonly Label _lblCorner = new() { Text = "圆角", AutoSize = true, Visible = false };
    private readonly Button _btnAdd = new() { Text = "添加图案" };
    private readonly ListBox _lstPatterns = new();
    private readonly Button _btnClear = new() { Text = "清空图案" };

    private readonly NumericUpDown _numBatch = new() { Minimum = 1, Maximum = 999, Value = 3 };
    private readonly NumericUpDown _numFlow = new() { DecimalPlaces = 0, Increment = 5, Minimum = 1, Maximum = 200, Value = 20 };
    private readonly NumericUpDown _numEarlyClose = new() { DecimalPlaces = 1, Increment = 1, Minimum = 0, Maximum = 30, Value = 5 };
    private readonly Button _btnSync = new() { Text = "同步工件与工艺" };
    private readonly Button _btnStart = new() { Text = "▶ 开始生产" };
    private readonly Button _btnPause = new() { Text = "暂停 / 继续" };
    private readonly Button _btnStop = new() { Text = "■ 停止" };
    private readonly Label _lblPiece = new() { Text = "当前件: —", AutoSize = true };
    private readonly Label _lblCount = new() { Text = "完成/批次: 0 / 0", AutoSize = true };
    private readonly Label _lblPart = new() { Text = "工件: 未到位", AutoSize = true };
    private readonly Label _lblClamp = new() { Text = "夹紧: 未夹紧", AutoSize = true };
    private readonly Label _lblGlue = new() { Text = "胶宽: —", AutoSize = true };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1000, Value = 0 };
    private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };

    private const double SafeZ = 30;       // 安全高度
    private const double ApproachFeed = 120;
    private const double PlungeFeed = 60;

    public MainForm()
    {
        Text = "三轴龙门点胶机上位机 (设备服务 ws://localhost:8531)";
        Width = 680;
        Height = 740;
        StartPosition = FormStartPosition.CenterScreen;

        _cmbKind.Items.AddRange(new object[] { "圆形", "矩形" });
        _cmbKind.SelectedIndex = 0;
        _cmbKind.SelectedIndexChanged += (_, _) => SwapKind();

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(8) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));   // 连接
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));   // 图案
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));   // 工艺+生产
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // 日志

        // ---- 连接区 ----
        var gpConn = new GroupBox { Text = "设备连接 (每种设备一个端口, 服务未启动时无法连接)", Dock = DockStyle.Top, AutoSize = true };
        var pConn = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Height = 36 };
        _txtUrl.Width = 220;
        _btnConnect.Width = 70;
        pConn.Controls.AddRange(new Control[] { _txtUrl, _btnConnect, _lblConn, _lblAxes });
        gpConn.Controls.Add(pConn);

        // ---- 图案区 ----
        var gpPattern = new GroupBox { Text = "点胶图案 (可添加多个)", Dock = DockStyle.Top, AutoSize = true };
        var pPat = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        _numCx.Width = _numCy.Width = _numR.Width = _numW.Width = _numH.Width = _numCorner.Width = _numFeed.Width = 70;
        pPat.Controls.AddRange(new Control[]
        {
            new Label { Text = "类型", AutoSize = true }, _cmbKind,
            new Label { Text = "圆心X", AutoSize = true }, _numCx,
            new Label { Text = "圆心Y", AutoSize = true }, _numCy,
            _lblR, _numR, _lblW, _numW, _lblH, _numH, _lblCorner, _numCorner,
            new Label { Text = "进给", AutoSize = true }, _numFeed,
            _btnAdd, _btnClear,
        });
        _lstPatterns.Dock = DockStyle.Top;
        _lstPatterns.Height = 70;
        gpPattern.Controls.Add(_lstPatterns);
        gpPattern.Controls.Add(pPat);

        // ---- 工艺 + 生产区 ----
        var gpProd = new GroupBox
        {
            Text = "生产工艺与连续生产 (工艺在上位机: 流量/提前关胶/生产循环; 服务端只执行运动/胶阀/IO/胶水模拟)",
            Dock = DockStyle.Top, AutoSize = true,
        };
        var pCraft = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        _numFlow.Width = _numEarlyClose.Width = 70;
        pCraft.Controls.AddRange(new Control[]
        {
            new Label { Text = "批次数量", AutoSize = true }, _numBatch,
            new Label { Text = "出胶流量 mm³/s", AutoSize = true }, _numFlow,
            new Label { Text = "提前关胶 mm", AutoSize = true }, _numEarlyClose,
            _btnSync,
        });
        var pBtn = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        pBtn.Controls.AddRange(new Control[] { _btnStart, _btnPause, _btnStop });
        var pStatus = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        pStatus.Controls.AddRange(new Control[] { _lblPiece, _lblCount, _lblPart, _lblClamp, _lblGlue });
        _progress.Dock = DockStyle.Top;
        _progress.Height = 18;
        gpProd.Controls.Add(_progress);
        gpProd.Controls.Add(pStatus);
        gpProd.Controls.Add(pBtn);
        gpProd.Controls.Add(pCraft);

        _log.Dock = DockStyle.Fill;
        root.Controls.Add(gpConn);
        root.Controls.Add(gpPattern);
        root.Controls.Add(gpProd);
        root.Controls.Add(_log);
        Controls.Add(root);

        // ---- 事件 ----
        _btnConnect.Click += async (_, _) => await ToggleConnectAsync();
        _btnAdd.Click += (_, _) => AddPattern();
        _btnClear.Click += (_, _) => { _patterns.Clear(); RefreshPatternList(); };
        _btnSync.Click += async (_, _) => await SyncCraftAsync();
        _btnStart.Click += async (_, _) => await StartProductionAsync();
        _btnPause.Click += async (_, _) => await TogglePauseAsync();
        _btnStop.Click += async (_, _) => await StopProductionAsync();

        _client = EnsureClient();
    }

    /// <summary>URL 变化时重建客户端 (与 Studio 相同的模式)</summary>
    private DispenseClient EnsureClient()
    {
        string url = _txtUrl.Text.Trim();
        if (_clientUrl == url && _client is not null) return _client;

        _client?.Dispose();
        _client = new DispenseClient(url);
        _clientUrl = url;
        _client.OnLog += msg => Ui(() => Log(msg));
        _client.OnEvent += msg => Ui(() => Log(msg));
        _client.OnConnected += ok => Ui(() =>
        {
            _lblConn.Text = ok ? "● 已连接" : "● 未连接";
            _lblConn.ForeColor = ok ? Color.Green : Color.Red;
            _btnConnect.Text = ok ? "断开" : "连接";
        });
        _client.OnState += st => Ui(() =>
        {
            _lblAxes.Text = $"X {st.X.Pos:F2}  Y {st.Y.Pos:F2}  Z {st.Z.Pos:F2}" +
                            (st.Collision ? "  ⚠撞机" : "");
            if (st.World is { } w)
            {
                _lblPart.Text = $"工件: {(w.PartPresent ? "已到位" : "未到位")}";
                _lblClamp.Text = $"夹紧: {(w.ClampOk ? "已夹紧" : "未夹紧")}";
            }
            if (st.Glue is { } g)
            {
                _lblGlue.Text = $"胶宽: {g.BeadWidthMm:F1}mm{(g.Overflowing ? " ⚠溢胶" : "")}  流量: {g.Flow:F0}mm³/s";
                _lblGlue.ForeColor = g.Overflowing ? Color.Red : Color.Black;
            }
        });
        return _client;
    }

    private void Ui(Action a)
    {
        if (IsDisposed) return;
        if (InvokeRequired) BeginInvoke(a);
        else a();
    }

    /// <summary>日志: 生产循环跑在后台线程, AppendText 必须经 Ui 封送到 UI 线程,
    /// 否则 VS 调试器下 (CheckForIllegalCrossThreadCalls=true) 跨线程访问直接抛异常,
    /// 且 catch 块里的 Log 同样抛异常导致任务静默死亡、无任何日志。</summary>
    private void Log(string msg) => Ui(() => _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}"));

    private void SwapKind()
    {
        bool circle = _cmbKind.SelectedIndex == 0;
        _lblR.Visible = _numR.Visible = circle;
        _lblW.Visible = _numW.Visible = _lblH.Visible = _numH.Visible =
            _lblCorner.Visible = _numCorner.Visible = !circle;
    }

    private async Task ToggleConnectAsync()
    {
        var client = EnsureClient();
        if (client.IsConnected) { await client.DisconnectAsync(); return; }
        try
        {
            await client.ConnectAsync();
            await client.GetConfigAsync();
        }
        catch (Exception ex)
        {
            Log("连接失败: " + ex.Message + " (请确认设备服务已启动: 设备管理器 http://localhost:8600/)");
        }
    }

    private void AddPattern()
    {
        try
        {
            var spec = new PatternSpec
            {
                Kind = _cmbKind.SelectedIndex == 0 ? PatternKind.Circle : PatternKind.Rectangle,
                CenterX = (double)_numCx.Value,
                CenterY = (double)_numCy.Value,
                Radius = (double)_numR.Value,
                Width = (double)_numW.Value,
                Height = (double)_numH.Value,
                CornerRadius = (double)_numCorner.Value,
                Feed = (double)_numFeed.Value,
                ValveOn = true,
                Closed = true,
            };
            var p = PatternPlanner.Plan(spec);
            _patterns.Add(p);
            RefreshPatternList();
            Log($"已添加图案: {p.Name} ({p.PointCount} 点 / {p.Length:F0}mm)");
        }
        catch (Exception ex) { Log("图案生成失败: " + ex.Message); }
    }

    private void RefreshPatternList()
    {
        _lstPatterns.Items.Clear();
        foreach (var p in _patterns)
            _lstPatterns.Items.Add($"{p.Name} — {p.Spec.Summary}, {p.PointCount}点, 进给{p.Feed:F0}");
    }

    /// <summary>同步: 工件模型(3D 显示) + 出胶流量工艺参数 + 世界(料位/卸料位)参数</summary>
    private async Task SyncCraftAsync()
    {
        if (!_client.IsConnected) { Log("未连接, 无法同步"); return; }
        if (_patterns.Count == 0) { Log("请先添加至少一个图案"); return; }

        try
        {
            Log("同步中: 工件模型 + 出胶流量 + 世界参数 ...");
            await _client.UploadModelAsync(PlateWorkpiece.Asset());
            await _client.GlueFlowAsync((double)_numFlow.Value);
            await _client.WorldConfigAsync(
                pick: new DispenseHost.PathPlan.Pose3D(-110, -110, 0),
                unload: new DispenseHost.PathPlan.Pose3D(110, -110, 0),
                fixture: new DispenseHost.PathPlan.Pose3D(0, 0, 6),
                approachMm: 30, liftMm: 50, actionDelayMs: 300);
            Log($"同步完成: 流量 {(double)_numFlow.Value:F0}mm³/s, 提前关胶 {(double)_numEarlyClose.Value:F0}mm, 可以开始生产");
        }
        catch (Exception ex) { Log("同步失败: " + ex.Message); }
    }

    // -------------------------------------------------------------------------
    // 生产工艺引擎: 生产循环与出胶量控制完全在上位机
    // -------------------------------------------------------------------------

    private async Task StartProductionAsync()
    {
        if (_runTask is not null) { Log("生产已在运行"); return; }
        if (!_client.IsConnected) { Log("未连接, 无法开始生产"); return; }
        if (_patterns.Count == 0) { Log("请先添加至少一个图案并同步"); return; }

        _runCts = new CancellationTokenSource();
        var ct = _runCts.Token;
        _btnStart.Enabled = false;
        int batch = (int)_numBatch.Value;
        Log($"开始连续生产: {batch} 件 (上料→夹紧→点胶→下料, 工艺由本上位机执行)");

        _runTask = Task.Run(async () =>
        {
            try
            {
                for (int piece = 1; piece <= batch; piece++)
                {
                    int cur = piece;
                    Ui(() =>
                    {
                        _lblPiece.Text = $"当前件: {cur}";
                        _progress.Value = Math.Clamp((int)((cur - 1) * 1000.0 / batch), 0, 1000);
                    });
                    await RunOnePieceAsync(ct);
                    Ui(() =>
                    {
                        _lblCount.Text = $"完成/批次: {cur} / {batch}";
                        _progress.Value = Math.Clamp((int)(cur * 1000.0 / batch), 0, 1000);
                    });
                    Log($"第 {piece}/{batch} 件完成");
                }
                Log($"批次完成: {batch}/{batch}");
            }
            catch (OperationCanceledException)
            {
                Log("生产已停止");
            }
            catch (Exception ex)
            {
                Log("生产异常: " + ex.Message);
                try { await _client.ValveAsync(false); } catch { }
            }
            finally
            {
                Ui(() =>
                {
                    _btnStart.Enabled = true;
                    _lblPiece.Text = "当前件: —";
                });
                _runTask = null;
                _runCts?.Dispose();
                _runCts = null;
            }
        }, ct);
        await Task.CompletedTask;
    }

    /// <summary>单件工艺: 上料(命令 loader_pick, 等到位传感器) → 夹紧 → 点胶 → 松夹 → 下料</summary>
    private async Task RunOnePieceAsync(CancellationToken ct)
    {
        // 1. 上料: 命令上料执行器, 等待工件到位传感器
        await IoPulseAsync("loader_pick", () => _client.LastState.World?.PartPresent == true, ct, "上料");

        // 2. 夹紧: 命令夹紧气缸, 等待夹紧到位传感器
        await IoPulseAsync("clamp_cmd", () => _client.LastState.World?.ClampOk == true, ct, "夹紧");
        Log("工件已到位并夹紧, 开始点胶");

        // 3. 点胶: 逐图案 (下枪 → 开阀 → 走轨迹 → 提前关胶 → 走完尾段 → 抬枪)
        var first = _patterns[0].Points[0];
        await MoveAsync(first.X, first.Y, SafeZ, ApproachFeed, ct, "定位到起点上空");
        foreach (var p in _patterns)
            await DispensePatternAsync(p, ct);

        // 4. 抬枪 + 松夹
        var last = _patterns[^1].Points[^1];
        await MoveAsync(last.X, last.Y, SafeZ, ApproachFeed, ct, "抬枪");
        await _client.IoWriteAsync("clamp_cmd", false);
        await WaitForAsync(() => _client.LastState.World?.ClampOk != true, ct, "松夹");

        // 5. 下料
        await IoPulseAsync("loader_unload", () => _client.LastState.World?.PartPresent == false, ct, "下料");
    }

    /// <summary>单个图案点胶 —— 出胶量工艺在上位机: 按"提前关胶距离"在轨迹尾段前关阀</summary>
    private async Task DispensePatternAsync(PlannedPattern p, CancellationToken ct)
    {
        var pts = p.Points;
        if (pts.Count < 2) return;
        double earlyClose = (double)_numEarlyClose.Value;

        // 找提前关胶分割点 cut: 从终点向前累计 earlyClose mm, cut 之后的线段在关阀后走完
        int cut = pts.Count - 1;
        if (earlyClose > 0)
        {
            double remain = 0;
            for (int i = pts.Count - 1; i > 0; i--)
            {
                remain += Dist(pts[i], pts[i - 1]);
                if (remain >= earlyClose) { cut = i; break; }
            }
        }

        // 下枪到工作高度
        await MoveAsync(pts[0].X, pts[0].Y, pts[0].Z, PlungeFeed, ct, "下枪");

        // 开阀出胶
        await _client.ValveAsync(true);
        _valveWasOpen = true;
        Log($"开阀, 图案 {p.Name} ({p.PointCount} 点, 提前关胶 {earlyClose:F0}mm)");

        // 主体段: 开阀走轨迹
        for (int i = 1; i < cut; i++)
            await MoveAsync(pts[i].X, pts[i].Y, pts[i].Z, p.Feed, ct: ct);

        // 出胶量控制: 提前关胶 (host 工艺, 补偿胶水延时避免拖胶)
        if (cut < pts.Count)
        {
            await _client.ValveAsync(false);
            _valveWasOpen = false;
            Log("提前关胶 (轨迹尾段无胶走完)");
        }

        // 尾段: 关阀后空走
        for (int i = Math.Max(1, cut); i < pts.Count; i++)
            await MoveAsync(pts[i].X, pts[i].Y, pts[i].Z, p.Feed, ct: ct);

        // 闭合图案回到起点
        if (p.Spec.Closed && cut < pts.Count)
            await MoveAsync(pts[0].X, pts[0].Y, pts[0].Z, p.Feed, ct: ct);
    }

    private async Task MoveAsync(double x, double y, double z, double feed, CancellationToken ct, string what = "")
    {
        ct.ThrowIfCancellationRequested();
        await _client.LineAsync(x, y, z, feed, ct: ct);
    }

    /// <summary>写 IO 命令 -> 等待传感器条件 -> 命令复位 (上位机只命令+读传感器, 动作由设备执行)</summary>
    private async Task IoPulseAsync(string outputId, Func<bool> condition, CancellationToken ct, string what)
    {
        ct.ThrowIfCancellationRequested();
        Log($"{what}: 命令 {outputId}");
        await _client.IoWriteAsync(outputId, true);
        await WaitForAsync(condition, ct, what);
        await _client.IoWriteAsync(outputId, false);
    }

    private async Task WaitForAsync(Func<bool> condition, CancellationToken ct, string what, int timeoutMs = 15000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            ct.ThrowIfCancellationRequested();
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"{what} 等待超时 ({timeoutMs / 1000}s)");
            if (_client.LastState.Collision)
                throw new InvalidOperationException($"{what} 中止: 设备撞机报警");
            await Task.Delay(20, ct);
        }
    }

    private async Task TogglePauseAsync()
    {
        if (_runTask is null) { Log("没有正在运行的生产"); return; }
        try
        {
            if (!_runPaused)
            {
                _valveWasOpen = _client.LastState.Valve;
                if (_valveWasOpen) await _client.ValveAsync(false);
                await _client.MotionPauseAsync();
                _runPaused = true;
                Log("已暂停 (运动队列冻结, 胶阀已安全关闭)");
            }
            else
            {
                await _client.MotionResumeAsync();
                if (_valveWasOpen) await _client.ValveAsync(true);
                _runPaused = false;
                Log("已继续");
            }
        }
        catch (Exception ex) { Log("暂停/继续失败: " + ex.Message); }
    }

    private async Task StopProductionAsync()
    {
        if (_runTask is null) { Log("没有正在运行的生产"); return; }
        try
        {
            _runCts?.Cancel();
            await _client.MotionCancelAsync();
            await _client.ValveAsync(false);
            await _client.IoWriteAsync("clamp_cmd", false);
            await _client.IoWriteAsync("loader_pick", false);
            await _client.IoWriteAsync("loader_unload", false);
            Log("停止指令已发送, 等待生产循环退出 ...");
        }
        catch (Exception ex) { Log("停止失败: " + ex.Message); }
    }

    private static double Dist(Point3D a, Point3D b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z));
}
