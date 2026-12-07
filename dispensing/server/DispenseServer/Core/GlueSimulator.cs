namespace DispenseServer.Core;

/// <summary>
/// 胶水物理模拟 (设备层): 胶阀持续打开时胶道变宽, 超过阈值溢胶。
/// 出胶流量由当前胶阀模拟器按物理模型逐周期传入 (压力/转速/频率 → 流量);
/// glue_flow 指令设置的手动覆盖也经胶阀传入。本类只负责物理后果:
///   连续开阀时间越长 → 胶宽越大; 胶宽 ≥ 溢胶阈值 → 溢胶报警 (一次性事件, 锁存到关阀)。
/// 有效关胶即断胶: 连续出胶时间归零, 胶宽回到基础值。
/// </summary>
public sealed class GlueSimulator
{
    /// <summary>本周期出胶流量 mm³/s (胶阀模拟器计算值, 快照展示)</summary>
    public double FlowMm3PerSec { get; private set; } = 20;

    /// <summary>刚开阀时的基础胶宽 mm</summary>
    public double BaseWidthMm { get; set; } = 1.2;

    /// <summary>连续开阀每秒胶宽增长 mm/s (胶阀开的时间过长 → 胶变宽)</summary>
    public double GrowthPerSec { get; set; } = 0.8;

    /// <summary>达到该胶宽即判定溢胶 mm</summary>
    public double OverflowWidthMm { get; set; } = 6.0;

    /// <summary>胶宽上限 mm (模拟饱和)</summary>
    public double MaxWidthMm { get; set; } = 10.0;

    /// <summary>本次开阀连续出胶时长 s</summary>
    public double OpenSec { get; private set; }

    /// <summary>当前胶宽 mm (针头处实时值)</summary>
    public double BeadWidthMm { get; private set; } = 1.2;

    /// <summary>是否正在溢胶 (锁存到关阀)</summary>
    public bool Overflowing { get; private set; }

    /// <summary>累计溢胶次数 (设备寿命计数)</summary>
    public int OverflowCount { get; private set; }

    /// <summary>(level, msg) 溢胶等物理事件上报</summary>
    public event Action<string, string>? OnEvent;

    public void Tick(double dt, bool valveOn, double flowMm3PerSec)
    {
        FlowMm3PerSec = Math.Clamp(flowMm3PerSec, 0, 500);
        if (!valveOn)
        {
            // 断胶: 连续出胶时间归零, 胶宽回基础值, 溢胶解除
            OpenSec = 0;
            BeadWidthMm = BaseWidthMm;
            Overflowing = false;
            return;
        }

        OpenSec += dt;

        // 流量越大胶越宽 (开方压缩大流量差异); 连续开阀时间线性累积变宽
        double flowTerm = Math.Sqrt(FlowMm3PerSec / 20.0);
        double w = (BaseWidthMm + GrowthPerSec * OpenSec) * flowTerm;
        BeadWidthMm = Math.Min(w, MaxWidthMm);

        if (!Overflowing && BeadWidthMm >= OverflowWidthMm)
        {
            Overflowing = true;
            OverflowCount++;
            OnEvent?.Invoke("error",
                $"溢胶! 胶阀连续打开 {OpenSec:F1}s, 胶宽 {BeadWidthMm:F1}mm ≥ 阈值 {OverflowWidthMm:F1}mm" +
                $" (第 {OverflowCount} 次)");
        }
    }

    public object Snapshot() => new
    {
        flow = FlowMm3PerSec,
        openSec = Math.Round(OpenSec, 2),
        beadWidthMm = Math.Round(BeadWidthMm, 2),
        overflowing = Overflowing,
        overflowCount = OverflowCount,
        baseWidthMm = BaseWidthMm,
        overflowWidthMm = OverflowWidthMm,
    };
}
