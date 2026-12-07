namespace DispenseServer.Core;

/// <summary>
/// 设备机型 profile: 服务端启动参数 --profile 选择。
/// 每种机型 = 独立的设备服务进程 (独立端口 + 独立 data 目录)，实现设备间完全隔离。
/// </summary>
/// <param name="Key">profile 键 (命令行 / 设备目录引用)</param>
/// <param name="DisplayName">显示名称</param>
/// <param name="AxisCount">轴数 (3 或 5)</param>
/// <param name="FiveAxis">是否支持 A/C 摆头 + RTCP</param>
/// <param name="AxisConfigs">各轴默认配置 (按 X,Y,Z[,A,C] 顺序)</param>
/// <param name="Description">型号说明</param>
public sealed record MachineProfile(
    string Key,
    string DisplayName,
    int AxisCount,
    bool FiveAxis,
    AxisConfig[] AxisConfigs,
    string Description)
{
    public bool HasAxis(string name) => Axes.FromName(name) is >= 0 and var i && i < AxisCount;
}

public static class MachineProfiles
{
    private static readonly AxisConfig X150 = new(-150, 150, 0, -148, 148, 0, 20);
    private static readonly AxisConfig Y150 = new(-150, 150, 0, -148, 148, 0, 20);
    private static readonly AxisConfig Z80 = new(0, 80, 40, 2, 78, 40, 15);
    private static readonly AxisConfig A105 = new(-105, 105, 0, -108, 108, 0, 30);
    private static readonly AxisConfig C180 = new(-180, 180, 0, -178, 178, 0, 45);

    public static readonly MachineProfile FiveAxis = new(
        "five-axis", "五轴点胶机 (AC 双摆头)", 5, true,
        [X150, Y150, Z80, A105, C180],
        "X/Y/Z 直线轴 + A 摆头(绕X ±105°) / C 回转(绕Z ±180°)，支持 RTCP 五轴联动与标定");

    public static readonly MachineProfile Gantry3 = new(
        "gantry", "三轴点胶机 · 龙门式", 3, false,
        [X150, Y150, Z80],
        "经典龙门结构，X/Y ±150mm，Z 0~80mm，适合中小型工件批量点胶");

    public static readonly MachineProfile Cantilever3 = new(
        "cantilever", "三轴点胶机 · 悬臂式", 3, false,
        [new AxisConfig(-120, 120, 0, -118, 118, 0, 20),
         new AxisConfig(-100, 100, 0, -98, 98, 0, 20),
         new AxisConfig(0, 60, 30, 2, 58, 30, 15)],
        "单悬臂结构，占地小，X ±120mm / Y ±100mm / Z 0~60mm，适合紧凑产线");

    public static readonly MachineProfile MovingTable3 = new(
        "moving-table", "三轴点胶机 · 工作台移动式", 3, false,
        [new AxisConfig(-200, 200, 0, -198, 198, 0, 20),
         new AxisConfig(-150, 150, 0, -148, 148, 0, 20),
         new AxisConfig(0, 100, 50, 2, 98, 50, 15)],
        "横梁固定、工作台沿 Y 移动，X ±200mm / Y ±150mm / Z 0~100mm，适合长工件");

    public static IReadOnlyList<MachineProfile> All { get; } =
        [FiveAxis, Gantry3, Cantilever3, MovingTable3];

    public static MachineProfile? FromKey(string key) =>
        All.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
}
