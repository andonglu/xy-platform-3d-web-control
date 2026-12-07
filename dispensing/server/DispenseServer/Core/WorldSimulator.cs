namespace DispenseServer.Core;

/// <summary>
/// 设备世界模拟 (设备层物理): 料位/夹具/卸料位之间的工件搬运动画、夹紧气缸、
/// 以及到位/夹紧/溢胶传感器信号的产生。
/// 上位机 (或 PLC) 通过 IO 输出点命令: loader_pick 上料 / loader_unload 下料 / clamp_cmd 夹紧;
/// 本类执行动作并把结果写进输入传感器 (part_present / clamp_ok / glue_overflow),
/// 上位机只读传感器 —— 与真实产线的 "PLC 命令执行器 + 传感器反馈" 闭环一致。
/// </summary>
public sealed class WorldSimulator
{
    private readonly IoController _io;

    /// <summary>上下料配方 (料位/卸料位/接近高度/动作时长), world_config 可在线修改</summary>
    public LoadingRecipe Recipe { get; private set; } = new(
        new Pose3D(-110, -110, 0), new Pose3D(110, -110, 0), ApproachMm: 30, LiftMm: 50, ActionDelayMs: 300);

    /// <summary>工件在夹具上的最终位姿 (机器坐标)</summary>
    public Pose3D FixturePose { get; private set; } = new(0, 0, 6);

    public bool PartPresent { get; private set; }
    public bool ClampOk { get; private set; }
    public Pose3D WorkpiecePose { get; private set; } = new(-110, -110, 0);

    /// <summary>夹紧气缸动作时长 s</summary>
    public double ClampDelaySec { get; set; } = 0.3;

    private bool _loading, _unloading;
    private double _phaseTimer;
    private double _clampTimer;

    /// <summary>(level, msg) 世界事件上报</summary>
    public event Action<string, string>? OnEvent;

    public WorldSimulator(IoController io) => _io = io;

    public void Configure(LoadingRecipe recipe, Pose3D fixturePose)
    {
        Recipe = recipe;
        FixturePose = fixturePose;
        OnEvent?.Invoke("ok",
            $"世界参数已配置: 料位 ({recipe.Pick.X:F0},{recipe.Pick.Y:F0}) 卸料位 ({recipe.Unload.X:F0},{recipe.Unload.Y:F0}) 夹具 Z{fixturePose.Z:F0}");
    }

    public void Tick(double dt, GlueSimulator? glue)
    {
        // ---- 夹紧气缸: clamp_cmd 输出 -> ClampOk 输入 (带动作时长) ----
        if (_io.OutClampCmd)
        {
            if (!ClampOk)
            {
                _clampTimer += dt;
                if (_clampTimer >= ClampDelaySec)
                {
                    ClampOk = true;
                    OnEvent?.Invoke("ok", "夹紧到位 (CLAMP_OK)");
                }
            }
        }
        else
        {
            _clampTimer = 0;
            if (ClampOk)
            {
                ClampOk = false;
                OnEvent?.Invoke("ok", "夹具已松开");
            }
        }

        // ---- 上料: loader_pick 请求 -> 工件 料位→夹具 三段动画 ----
        if (_io.OutLoaderPick && !_loading && !_unloading && !PartPresent)
        {
            _loading = true;
            _phaseTimer = 0;
            OnEvent?.Invoke("ok", "上料开始: 工件 料位 → 夹具");
        }
        if (_loading)
        {
            _phaseTimer += dt;
            double duration = Recipe.ActionDelayMs / 1000.0;
            double t = duration <= 0 ? 1 : Math.Clamp(_phaseTimer / duration, 0, 1);
            WorkpiecePose = LoadingPose(t);
            if (t >= 1)
            {
                _loading = false;
                PartPresent = true;
                WorkpiecePose = FixturePose;
                OnEvent?.Invoke("ok", "工件已到位 (PART_PRESENT)");
            }
        }

        // ---- 下料: loader_unload 请求 -> 工件 夹具→卸料位 ----
        if (_io.OutLoaderUnload && !_unloading && !_loading && PartPresent)
        {
            _unloading = true;
            _phaseTimer = 0;
            OnEvent?.Invoke("ok", "下料开始: 工件 夹具 → 卸料位");
        }
        if (_unloading)
        {
            _phaseTimer += dt;
            double duration = Recipe.ActionDelayMs / 1000.0;
            double t = duration <= 0 ? 1 : Math.Clamp(_phaseTimer / duration, 0, 1);
            WorkpiecePose = UnloadingPose(t);
            if (t >= 1)
            {
                _unloading = false;
                PartPresent = false;
                OnEvent?.Invoke("ok", "工件已移出, 夹具空闲");
            }
        }

        // ---- 传感器回写: 世界状态 → IO 输入点 ----
        _io.SetWorldInputs(PartPresent, ClampOk, glue?.Overflowing ?? false);
    }

    private Pose3D LoadingPose(double t)
    {
        var pick = Recipe.Pick;
        var pickUp = pick with { Z = pick.Z + Recipe.LiftMm };
        var approach = FixturePose with { Z = FixturePose.Z + Recipe.ApproachMm };
        if (t < 1.0 / 3) return Lerp(pick, pickUp, t * 3);
        if (t < 2.0 / 3) return Lerp(pickUp, approach, (t - 1.0 / 3) * 3);
        return Lerp(approach, FixturePose, (t - 2.0 / 3) * 3);
    }

    private Pose3D UnloadingPose(double t)
    {
        var lifted = FixturePose with { Z = FixturePose.Z + Recipe.LiftMm };
        return t < 0.5 ? Lerp(FixturePose, lifted, t * 2) : Lerp(lifted, Recipe.Unload, (t - 0.5) * 2);
    }

    private static Pose3D Lerp(Pose3D a, Pose3D b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return new Pose3D(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t,
                          a.Rx + (b.Rx - a.Rx) * t, a.Ry + (b.Ry - a.Ry) * t, a.Rz + (b.Rz - a.Rz) * t);
    }

    public object Snapshot() => new
    {
        partPresent = PartPresent,
        clampOk = ClampOk,
        loading = _loading,
        unloading = _unloading,
        workpiecePose = new
        {
            x = Math.Round(WorkpiecePose.X, 2), y = Math.Round(WorkpiecePose.Y, 2),
            z = Math.Round(WorkpiecePose.Z, 2),
            rx = Math.Round(WorkpiecePose.Rx, 2), ry = Math.Round(WorkpiecePose.Ry, 2),
            rz = Math.Round(WorkpiecePose.Rz, 2),
        },
        pick = new { x = Recipe.Pick.X, y = Recipe.Pick.Y, z = Recipe.Pick.Z },
        unload = new { x = Recipe.Unload.X, y = Recipe.Unload.Y, z = Recipe.Unload.Z },
        fixture = new { x = FixturePose.X, y = FixturePose.Y, z = FixturePose.Z },
    };
}
