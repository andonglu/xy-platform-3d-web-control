using DispenseServer.Core;
using DispenseServer.Collision;
using DispenseServer.Net;

// ---------------------------------------------------------------------------
// 3D 点胶设备服务 (默认端口 8530, 与激光项目 8520 分离)
//   功能: 接收上位机上传的 3D 路径, 执行空间插补, 撞机检测报警
//   每种设备型号 = 独立进程 (Device Supervisor 按设备目录启动), 完全隔离
//   启动参数:
//     --port 8531          监听端口 (每种设备一个独立端口)
//     --data-dir PATH      数据目录 (程序库/生产配方/模型, 默认 BaseDirectory/data)
//     --profile five-axis  机型: five-axis | gantry | cantilever | moving-table
//     --name 显示名        设备显示名 (回显给上位机/管理端)
//   Ctrl+C 退出
// ---------------------------------------------------------------------------

// ---- 启动参数解析 ----
int port = 8530;
string dataDir = Path.Combine(AppContext.BaseDirectory, "data");
var profile = MachineProfiles.FiveAxis;
string deviceName = profile.DisplayName;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--port": port = int.Parse(args[++i]); break;
        case "--data-dir": dataDir = Path.GetFullPath(args[++i]); break;
        case "--profile":
            var p = MachineProfiles.FromKey(args[++i]);
            if (p is null)
            {
                Console.WriteLine($"未知机型 profile: {args[i + 1]} (可选: {string.Join(" / ", MachineProfiles.All.Select(m => m.Key))})");
                return;
            }
            profile = p;
            break;
        case "--name": deviceName = args[++i]; break;
    }
}
Axes.Count = profile.AxisCount;
Directory.CreateDirectory(dataDir);

IDispenseAxisCard card = new SimulatedDispenseCard(profile.AxisCount);
// 机型默认行程写入轴卡 (config_axis 可在线改)
for (int i = 0; i < profile.AxisConfigs.Length; i++) card.ConfigureAxis(i, profile.AxisConfigs[i]);

var engine = new DefaultInterpolationEngine();
var collision = new CollisionChecker(card);
collision.SetSafetyMargin(5.0);

// 预置一个禁止区示例 (模拟夹具)
collision.AddForbiddenZone(new CollisionChecker.Aabb(-160, -155, -160, 160, 0, 80, "左墙"));
collision.AddForbiddenZone(new CollisionChecker.Aabb(155, 160, -160, 160, 0, 80, "右墙"));

var controller = new DispenseController(card, collision, engine);

// 脱机程序仓库 + 虚拟 IO (P3): 程序存 <dataDir>/programs/, 经 WS 或 IO 启动执行
var store = new ProgramStore(Path.Combine(dataDir, "programs"));
var io = new IoController(store, controller);
controller.AttachIo(io);
controller.OnJobCompleted += _ => io.NotifyJobDone();
foreach (var w in store.LoadWarnings) Console.WriteLine($"[程序仓库] 跳过损坏文件: {w}");

// 设备世界模拟: 工件搬运/夹紧/到位传感器 (上位机通过 IO 输出命令, 传感器输入只读)
var world = new WorldSimulator(io);
controller.AttachWorld(world);
world.OnEvent += (level, msg) => Console.WriteLine($"[世界] {msg}");

// P9: 恢复模型与配方，但生产状态始终从 Idle 开始，不在重启后自动续产。
var productionStore = new ProductionStore(Path.Combine(dataDir, "production"));
var production = new VirtualProductionController(controller, productionStore);
controller.ProductionStateProvider = () => production.Snapshot;
foreach (var w in productionStore.LoadWarnings) Console.WriteLine($"[生产仓库] {w}");
if (productionStore.CurrentRecipe is not null)
{
    try { production.Configure(productionStore.CurrentRecipe); }
    catch (Exception ex) { Console.WriteLine($"[生产仓库] 配方路径预检失败: {ex.Message}"); }
}

using var server = new DispenseWsServer(controller, collision, store, io, $"http://localhost:{port}/",
    productionStore, production);
server.Start();

Console.WriteLine($"3D 点胶设备服务 (DispenseServer) — {deviceName}");
Console.WriteLine($"  机型: {profile.Key} ({profile.AxisCount} 轴{(profile.FiveAxis ? ", RTCP 五轴联动" : "")}) — {profile.Description}");
Console.WriteLine("  轴卡: 模拟轴卡 SimulatedDispenseCard (可配置行程/零点/传感器)");
Console.WriteLine("  插补: 3D 空间直线 / 空间圆弧(三点) / 螺旋线");
Console.WriteLine("  出胶时序: 开阀延时 openDelayMs / 提前关胶 earlyCloseMs / 关胶保持 closeDelayMs / 退枪高度 retractMm");
Console.WriteLine("  脱机程序: program_save/list/load/run/delete → data/programs/");
Console.WriteLine("  虚拟 IO: io_write start/pause/reset/sel0..3 + loader_pick/loader_unload/clamp_cmd · io_list · 完成 1s 脉冲");
Console.WriteLine("  设备世界: 上料/下料/夹紧动画 + part_present/clamp_ok/glue_overflow 传感器 (上位机命令→传感器闭环)");
Console.WriteLine("  胶水模拟: 胶宽增长/溢胶物理; 流量由当前胶阀物理模型计算, glue_flow 可手动覆盖");
Console.WriteLine("  胶阀模拟: valve_select syringe(时间压力针筒) / pneumatic(气动撞针回吸) / screw(偏心螺杆) / jet(气动喷射, 非接触4mm, 280Hz上限, 温控门限)");
Console.WriteLine("            valve_params dispenseTimeMs/pressureKpa(螺杆=转速rpm)/vacuumKpa/frequencyHz/temperatureC/channel");
Console.WriteLine("  低层运动: line(x/y/z[/a/c]+feed+seq) FIFO 队列, 完成回 move_done · motion_pause/resume/cancel");
Console.WriteLine("  五轴 RTCP: rtcp on/off · rtcp_calibrate · dispense 带 normals → AC 双摆头联动");
Console.WriteLine("  真实机床误差: A/C 轴线偏 0.9°/0.7° + 枢轴偏移, 标定后修正");
Console.WriteLine("  撞机: 工作空间边界 + 禁止区 + 极限传感器检测");
Console.WriteLine($"  监听: ws://localhost:{port}/ws (设备未启动时上位机无法连接 = 端口无监听)");
Console.WriteLine("  状态广播: 30 Hz (含传感器信号 + io + rtcp), Ctrl+C 退出");
Console.WriteLine();
Console.WriteLine("指令: home / ptp / jog / valve / valve_select / valve_params / line / motion_pause/resume/cancel / glue_flow / world_config");
Console.WriteLine("      upload / run / estop / reset_alarm");
Console.WriteLine("      program_save/list/load/run/delete / io_write / io_list");
Console.WriteLine("      rtcp / rtcp_calibrate / config_machine");
Console.WriteLine("      model_begin/chunk/commit / production_config");
Console.WriteLine("      production_start/pause/resume/stop/reset/retry/step/confirm");
Console.WriteLine("      add_zone / list_zones / config_axis / get_config");
Console.WriteLine();
Console.WriteLine("撞机恢复流程: reset_alarm (清报警+轴恢复Idle) → home (回零) → 正常运动");

// 固定周期控制环 (120 Hz)
using var quit = new ManualResetEventSlim(false);
Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Set(); };

var sw = System.Diagnostics.Stopwatch.StartNew();
double last = sw.Elapsed.TotalSeconds;
const double dt = 1.0 / 120;
while (!quit.IsSet)
{
    double now = sw.Elapsed.TotalSeconds;
    double elapsed = now - last;
    if (elapsed >= dt)
    {
        last = now;
        double tickDt = Math.Min(elapsed, 0.1);
        controller.Tick(tickDt);
        production.Tick(tickDt);
    }
    Thread.Sleep(1);
}

Console.WriteLine("已退出。");
