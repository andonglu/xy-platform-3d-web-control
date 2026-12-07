namespace DispenseServer.Core;

/// <summary>
/// 点胶阀类型 —— 对应 doc/点胶资料/点胶阀与点胶头控制方式汇总.md 的阀类型表。
/// 每种阀有独立的物理模型、参数范围与出胶行为; 真实阀控制器接入时实现同一抽象即可替换。
/// </summary>
public enum ValveKind { Syringe, Pneumatic, Screw, Jet }

/// <summary>
/// 胶阀工艺参数 (valve_params 指令下发, 各阀按自身语义解释):
///   针筒/撞针阀: PressureKpa = 吐出气压, VacuumKpa = 回吸负压, DispenseTimeMs = 点胶时间
///   螺杆阀:      PressureKpa = 电机转速 rpm (容积式, 与气压无关), DispenseTimeMs = 出胶时间
///   喷射阀:      FrequencyHz = 喷射频率, PressureKpa = 单点胶量气压基准, TemperatureC = 阀体温度 (需 ≥ 喷射温度下限)
///   Channel = 配方通道 (1~400, 真实控制器可存储多组); TemperatureC 对压力驱动阀影响胶水粘度
/// </summary>
public sealed record ValveParams(
    double DispenseTimeMs = 50,
    double PressureKpa = 100,
    double VacuumKpa = -5,
    double FrequencyHz = 100,
    double TemperatureC = 25,
    int Channel = 1)
{
    public static readonly ValveParams Default = new();
}

/// <summary>
/// 胶阀模拟器抽象 —— 设备层的"虚拟胶阀控制器"。
/// Tick 契约: 每个控制周期根据触发信号计算本周期实际出胶流量与有效开胶状态,
/// 然后驱动 GlueSimulator 完成胶宽/溢胶物理后果。glue_flow 指令可设手动流量覆盖。
/// </summary>
public interface IValveSimulator
{
    ValveKind Kind { get; }
    string DisplayName { get; }
    string EnglishName { get; }
    /// <summary>接触式阀针尖直达编程点; 非接触阀 (喷射) 在编程点上方 StandoffMm 处出胶</summary>
    bool IsContact { get; }
    /// <summary>非接触喷射高度 mm (接触阀为 0)</summary>
    double StandoffMm { get; }
    /// <summary>是否按频率离散打点 (喷射阀), 3D 端据此做脉动胶束/胶点动画</summary>
    bool DiscreteDots { get; }
    /// <summary>频率上限 Hz (非频率型阀为 0)</summary>
    double MaxFrequencyHz { get; }
    ValveParams Params { get; }
    /// <summary>glue_flow 手动流量覆盖 mm³/s; null = 按阀物理模型计算 (默认)</summary>
    double? ManualFlowOverride { get; set; }
    /// <summary>本周期实际出胶流量 mm³/s (快照用)</summary>
    double FlowActualMm3PerSec { get; }
    /// <summary>本周期有效开胶状态 (考虑响应滞后/回吸/温控门限后的真实出胶)</summary>
    bool EffectiveOpen { get; }

    event Action<string, string>? OnEvent;   // (level, msg) 阀事件 (温控门限/参数告警等)

    void SetParams(ValveParams p);
    void Tick(double dt, bool trigger, GlueSimulator glue);
    void Reset();
    object Snapshot();
}

/// <summary>公共基类: 参数范围钳制、粘度温度模型、快照骨架</summary>
public abstract class ValveSimulatorBase : IValveSimulator
{
    public abstract ValveKind Kind { get; }
    public abstract string DisplayName { get; }
    public abstract string EnglishName { get; }
    public virtual bool IsContact => true;
    public virtual double StandoffMm => 0;
    public virtual bool DiscreteDots => false;
    public virtual double MaxFrequencyHz => 0;
    public ValveParams Params { get; protected set; } = ValveParams.Default;
    public double? ManualFlowOverride { get; set; }
    public double FlowActualMm3PerSec { get; protected set; }
    public bool EffectiveOpen { get; protected set; }

    public event Action<string, string>? OnEvent;

    protected void Emit(string level, string msg) => OnEvent?.Invoke(level, msg);

    public virtual void SetParams(ValveParams p)
    {
        Params = p with
        {
            DispenseTimeMs = Math.Clamp(p.DispenseTimeMs, 1, 99990),
            PressureKpa = Math.Clamp(p.PressureKpa, 5, 700),
            VacuumKpa = Math.Clamp(p.VacuumKpa, -20, 0),
            FrequencyHz = Math.Clamp(p.FrequencyHz, 1, MaxFrequencyHz > 0 ? MaxFrequencyHz : 1000),
            TemperatureC = Math.Clamp(p.TemperatureC, 0, 80),
            Channel = Math.Clamp(p.Channel, 1, 400),
        };
    }

    /// <summary>粘度温度系数: 温度升高粘度下降, 压力驱动型出胶更畅 (约每 ℃ 3%, 钳制防极端)</summary>
    protected double ViscosityFactor(double tempC) =>
        Math.Clamp(Math.Exp(-0.03 * (tempC - 25)), 0.35, 2.2);

    /// <summary>手动覆盖优先, 否则用阀物理计算的流量</summary>
    protected double FinalFlow(double physicsFlow) => ManualFlowOverride ?? physicsFlow;

    protected void DriveGlue(double dt, GlueSimulator glue, bool open, double flow)
    {
        FlowActualMm3PerSec = Math.Max(0, flow);
        EffectiveOpen = open && FlowActualMm3PerSec > 0.01;
        glue.Tick(dt, EffectiveOpen, FlowActualMm3PerSec);
    }

    public abstract void Tick(double dt, bool trigger, GlueSimulator glue);

    public virtual void Reset()
    {
        FlowActualMm3PerSec = 0;
        EffectiveOpen = false;
    }

    protected object BaseSnapshot(object? extra = null) => new
    {
        kind = Kind.ToString().ToLowerInvariant(),
        displayName = DisplayName,
        englishName = EnglishName,
        isContact = IsContact,
        standoffMm = StandoffMm,
        discreteDots = DiscreteDots,
        maxFrequencyHz = MaxFrequencyHz,
        manualFlowOverride = ManualFlowOverride,
        flowActualMm3PerSec = Math.Round(FlowActualMm3PerSec, 3),
        effectiveOpen = EffectiveOpen,
        @params = new
        {
            dispenseTimeMs = Params.DispenseTimeMs,
            pressureKpa = Params.PressureKpa,
            vacuumKpa = Params.VacuumKpa,
            frequencyHz = Params.FrequencyHz,
            temperatureC = Params.TemperatureC,
            channel = Params.Channel,
        },
        extra,
    };

    public abstract object Snapshot();
}

/// <summary>
/// 时间-压力式针筒阀: 气压×时间推针筒活塞出胶 (结构最简单)。
/// 特点: 气路有压缩性 → 触发一阶滞后 (τ≈60ms); 无回吸机构 → 关胶后胶水拖尾拉丝;
/// 胶量受粘度/温度影响明显 (ViscosityFactor)。
/// </summary>
public sealed class SyringeValve : ValveSimulatorBase
{
    public const double TimeConstantSec = 0.06;
    private const double FlowPerKpa = 0.2;   // 100 kPa, 25℃ → 20 mm³/s

    private double _eff;      // 触发一阶响应 0..1
    private double _tailFlow; // 关胶后拖尾流量 mm³/s (指数衰减)

    public override ValveKind Kind => ValveKind.Syringe;
    public override string DisplayName => "时间压力针筒阀";
    public override string EnglishName => "Time-Pressure Syringe";

    public override void Tick(double dt, bool trigger, GlueSimulator glue)
    {
        // 气路一阶滞后 (上升/下降同常数)
        _eff += (trigger ? 1 - _eff : -_eff) * Math.Min(1, dt / TimeConstantSec);

        double physics = _eff * FlowPerKpa * Params.PressureKpa * ViscosityFactor(Params.TemperatureC);

        if (!trigger && _eff > 0.05 && _tailFlow <= 0)
        {
            // 关胶瞬间: 针筒内无回吸, 针头挂胶继续流出 → 拉丝拖尾
            _tailFlow = physics * 0.3;
        }
        if (!trigger)
        {
            _tailFlow -= _tailFlow * 8 * dt;   // τ≈125ms 指数衰减
            if (_tailFlow < 0.05) _tailFlow = 0;
            physics = Math.Max(physics, _tailFlow);
        }

        DriveGlue(dt, glue, physics > 0.05, FinalFlow(physics));
    }

    public override void Reset()
    {
        base.Reset();
        _eff = 0;
        _tailFlow = 0;
    }

    public override object Snapshot() => BaseSnapshot(new
    {
        responseTauMs = TimeConstantSec * 1000,
        tailFlowMm3PerSec = Math.Round(_tailFlow, 3),
        stringing = _tailFlow > 0.05,   // 拖尾中 = 拉丝风险
    });
}

/// <summary>
/// 气动撞针阀 + 回吸: 弹簧压下撞针关胶, 开阀气压抬起; 关胶时撞针上抬并真空回吸, 断胶干净。
/// 特点: 响应快 (τ≈12ms); 回吸负压越大拖尾越短, -20kPa 时完全断胶无拉丝; 适合中高粘度。
/// </summary>
public sealed class PneumaticValve : ValveSimulatorBase
{
    public const double TimeConstantSec = 0.012;
    private const double FlowPerKpa = 0.25;  // 100 kPa → 25 mm³/s

    private double _eff;
    private double _tailFlow;
    private double _tailSeconds;  // 当前拖尾预计持续时间 (快照展示回吸效果)

    public override ValveKind Kind => ValveKind.Pneumatic;
    public override string DisplayName => "气动撞针回吸阀";
    public override string EnglishName => "Pneumatic Needle w/ Suck-back";

    /// <summary>回吸强度 0..1 (|真空|/20kPa) 决定拖尾长短</summary>
    private double SuckbackStrength => Math.Clamp(-Params.VacuumKpa / 20.0, 0, 1);

    public override void Tick(double dt, bool trigger, GlueSimulator glue)
    {
        _eff += (trigger ? 1 - _eff : -_eff) * Math.Min(1, dt / TimeConstantSec);

        double physics = _eff * FlowPerKpa * Params.PressureKpa * ViscosityFactor(Params.TemperatureC);

        if (!trigger && _eff > 0.05 && _tailFlow <= 0)
        {
            // 关胶: 撞针回吸把胶拉回, 拖尾系数 (1 - 回吸强度); -20kPa → 完全无拖尾
            double tailFactor = 0.05 * (1 - SuckbackStrength);
            _tailFlow = physics * tailFactor;
            _tailSeconds = _tailFlow > 0.01 ? 0.03 + 0.07 * (1 - SuckbackStrength) : 0;
        }
        if (!trigger)
        {
            _tailFlow -= _tailFlow * (6 + 10 * SuckbackStrength) * dt;
            if (_tailFlow < 0.03) _tailFlow = 0;
            physics = Math.Max(physics, _tailFlow);
        }

        DriveGlue(dt, glue, physics > 0.05, FinalFlow(physics));
    }

    public override void Reset()
    {
        base.Reset();
        _eff = 0;
        _tailFlow = 0;
        _tailSeconds = 0;
    }

    public override object Snapshot() => BaseSnapshot(new
    {
        responseTauMs = TimeConstantSec * 1000,
        suckbackStrength = Math.Round(SuckbackStrength, 2),
        tailFlowMm3PerSec = Math.Round(_tailFlow, 3),
        tailSeconds = Math.Round(_tailSeconds, 3),
        cleanCutoff = SuckbackStrength >= 0.99,   // 满回吸 = 断胶干净
    });
}

/// <summary>
/// 偏心螺杆阀 (武藏 MOHNOMASTER 类): 伺服/步进电机驱动螺旋转子, 密封腔体沿轴向推送胶体。
/// 特点: 容积式计量, 出胶量与转速严格线性, 对粘度/温度不敏感 (不吃 ViscosityFactor);
/// 可处理 30万–130万 cps 高粘度含填料胶 (锡膏/导热脂); 电机加减速有惯性 (τ≈150ms)。
/// </summary>
public sealed class ScrewValve : ValveSimulatorBase
{
    public const double MotorTimeConstantSec = 0.15;
    private const double FlowPerRpm = 0.05;   // 400 rpm → 20 mm³/s
    public const double MaxRpm = 600;

    private double _rpmActual;   // 电机实际转速 (一阶跟随目标)
    private bool _wasRunning;

    public override ValveKind Kind => ValveKind.Screw;
    public override string DisplayName => "偏心螺杆阀";
    public override string EnglishName => "Eccentric Screw (MOHNO)";

    /// <summary>螺杆阀语义: PressureKpa 参数复用为转速 rpm</summary>
    public double TargetRpm => Math.Clamp(Params.PressureKpa, 0, MaxRpm);

    public override void Tick(double dt, bool trigger, GlueSimulator glue)
    {
        double target = trigger ? TargetRpm : 0;
        _rpmActual += (target - _rpmActual) * Math.Min(1, dt / MotorTimeConstantSec);
        if (_rpmActual < 0.5) _rpmActual = 0;

        if (trigger && !_wasRunning && _rpmActual == 0)
            Emit("ok", $"螺杆启动: 目标 {TargetRpm:F0} rpm (通道 CH{Params.Channel})");
        _wasRunning = trigger;

        // 容积式: 流量 = 每转排量 × 转速, 与粘度无关
        double physics = _rpmActual * FlowPerRpm;

        DriveGlue(dt, glue, physics > 0.5, FinalFlow(physics));
    }

    public override void Reset()
    {
        base.Reset();
        _rpmActual = 0;
        _wasRunning = false;
    }

    public override object Snapshot() => BaseSnapshot(new
    {
        targetRpm = TargetRpm,
        rpmActual = Math.Round(_rpmActual, 1),
        motorTauMs = MotorTimeConstantSec * 1000,
        // 帮助 UI 标注参数语义
        pressureParamMeans = "rpm",
    });
}

/// <summary>
/// 气动喷射阀 (武藏 SuperHiJet 类): 高速电磁阀驱动撞针把胶束"射"出喷嘴, 非接触打点。
/// 特点: 喷嘴距基板 2–5mm (StandoffMm), 省去 Z 轴升降; 按频率离散打点 (上限 280Hz);
/// 单点胶量由气压决定; 阀体温度未达下限禁止喷射; 适合中高粘度、脆弱元件。
/// </summary>
public sealed class JetValve : ValveSimulatorBase
{
    public const double MinJetTempC = 30;      // 阀体温度下限, 未达标禁止喷射
    public const double ShotVolumePer100Kpa = 0.5;  // 100 kPa → 0.5 mm³/点

    private double _phase;        // 喷射相位累加器
    private long _shotCount;      // 累计喷射点数 (设备计数器)
    private bool _tempWarned;

    public override ValveKind Kind => ValveKind.Jet;
    public override string DisplayName => "气动喷射阀";
    public override string EnglishName => "Pneumatic Jet (SuperHiJet)";
    public override bool IsContact => false;
    public override double StandoffMm => 4;
    public override bool DiscreteDots => true;
    public override double MaxFrequencyHz => 280;

    public double ShotVolumeMm3 => ShotVolumePer100Kpa * Params.PressureKpa / 100.0;

    public override void Tick(double dt, bool trigger, GlueSimulator glue)
    {
        bool tempOk = Params.TemperatureC >= MinJetTempC;
        if (!tempOk && !_tempWarned)
        {
            _tempWarned = true;
            Emit("warn", $"阀体温度 {Params.TemperatureC:F0}℃ 未达喷射下限 {MinJetTempC:F0}℃, 禁止喷射 (升温后自动恢复)");
        }
        if (tempOk) _tempWarned = false;

        bool gating = trigger && tempOk;
        if (gating)
        {
            double prev = _phase;
            _phase += Params.FrequencyHz * dt;
            long shots = (long)Math.Floor(_phase) - (long)Math.Floor(prev);
            if (shots > 0) _shotCount += shots;
        }
        else
        {
            _phase = 0;   // 停喷即断, 无拖尾 (喷射无拉丝)
        }

        // 连续化近似: 频率 × 单点胶量 = 等效流量; 3D 端按 discreteDots 做脉动打点动画
        double physics = gating ? Params.FrequencyHz * ShotVolumeMm3 : 0;

        DriveGlue(dt, glue, gating, FinalFlow(physics));
    }

    public override void Reset()
    {
        base.Reset();
        _phase = 0;
    }

    public override object Snapshot() => BaseSnapshot(new
    {
        minJetTempC = MinJetTempC,
        tempOk = Params.TemperatureC >= MinJetTempC,
        shotVolumeMm3 = Math.Round(ShotVolumeMm3, 3),
        shotCount = _shotCount,
        shotsPerSec = EffectiveOpen ? Params.FrequencyHz : 0,
        // 帮助 UI 标注参数语义
        pressureParamMeans = "dot size",
        frequencyParamMeans = "shots/sec",
    });
}

/// <summary>胶阀工厂 + 目录 (hello/state 广播给 UI)</summary>
public static class ValveCatalog
{
    public static IValveSimulator Create(ValveKind kind)
    {
        IValveSimulator v = kind switch
        {
            ValveKind.Syringe => new SyringeValve(),
            ValveKind.Pneumatic => new PneumaticValve(),
            ValveKind.Screw => new ScrewValve(),
            ValveKind.Jet => new JetValve(),
            _ => new SyringeValve(),
        };
        v.SetParams(DefaultParams(kind));   // 换阀恢复该阀默认工艺参数
        return v;
    }

    /// <summary>各阀默认参数 (切换胶阀时恢复, 模拟真实控制器换阀后重设工艺)</summary>
    public static ValveParams DefaultParams(ValveKind kind) => kind switch
    {
        ValveKind.Screw => ValveParams.Default with { PressureKpa = 300 },    // 300 rpm
        ValveKind.Jet => ValveParams.Default with { FrequencyHz = 120, TemperatureC = 40 },
        _ => ValveParams.Default,
    };

    public static IReadOnlyList<ValveKind> All { get; } =
        [ValveKind.Syringe, ValveKind.Pneumatic, ValveKind.Screw, ValveKind.Jet];

    /// <summary>静态目录 (状态包 30Hz 广播, 不能每周期实例化)</summary>
    private static readonly object[] CatalogSnapshot = All.Select(k =>
    {
        var v = Create(k);
        return (object)new
        {
            kind = k.ToString().ToLowerInvariant(),
            v.DisplayName,
            v.EnglishName,
            v.IsContact,
            v.StandoffMm,
            v.DiscreteDots,
            v.MaxFrequencyHz,
        };
    }).ToArray();

    public static IReadOnlyList<object> Catalog => CatalogSnapshot;
}
