using Island.Core.Monitoring;

namespace Island.Tests;

/// <summary>
/// 温度 / 电量告警判定（2026-12-08 抽到 Island.Core，Windows 与 macOS 共用）。
///
/// 这些断言锁定的是 Windows 版的历史行为——抽取逻辑时逐条对照过，
/// 任何一条失败都意味着两端的行为被悄悄改动了。
/// </summary>
internal static class AlertEvaluatorTests
{
    public static void Run(Action<string, bool> check)
    {
        var t0 = new DateTime(2026, 12, 8, 12, 0, 0);

        // ---------- 纯判定：高温 ----------
        check("高温：CPU 达阈值即告警",
            AlertEvaluator.EvaluateHighTemperature(90, null, 90) is { Kind: AlertKind.HighTemperature, Value: 90 });
        check("高温：阈值下方不告警（89.9 < 90）",
            AlertEvaluator.EvaluateHighTemperature(89.9, 89.9, 90) is null);
        check("高温：CPU 与 GPU 同时超阈值时只报 CPU（沿用历史优先级）",
            AlertEvaluator.EvaluateHighTemperature(95, 98, 90) is { Value: 95 });
        check("高温：CPU 不可用时回落到 GPU",
            AlertEvaluator.EvaluateHighTemperature(null, 97, 90) is { Value: 97 });
        check("高温：读数不可用绝不告警（null / NaN / Infinity）",
            AlertEvaluator.EvaluateHighTemperature(null, null, 90) is null
            && AlertEvaluator.EvaluateHighTemperature(double.NaN, double.NaN, 90) is null
            && AlertEvaluator.EvaluateHighTemperature(double.PositiveInfinity, null, 90) is null);
        check("高温：恰好等于阈值也算告警（>= 语义）",
            AlertEvaluator.EvaluateHighTemperature(100, null, 100) is not null);

        // ---------- 纯判定：低电 ----------
        check("低电：未充电且 ≤ 阈值即告警",
            AlertEvaluator.EvaluateLowBattery(15, onExternalPower: false, threshold: 20) is { Kind: AlertKind.LowBattery, Value: 15 });
        check("低电：阈值上方不告警",
            AlertEvaluator.EvaluateLowBattery(21, onExternalPower: false, threshold: 20) is null);
        check("低电：接着外部电源不告警（即便电量很低）",
            AlertEvaluator.EvaluateLowBattery(8, onExternalPower: true, threshold: 20) is null);
        // 回归：MacBook 接电源充到 80% 后优化充电暂停 →「正在充电」为 false 但仍在用外接电。
        // 判定必须看「接电源」而不是「正在充电」，否则这种状态会被误报低电。
        check("低电回归：接电源但暂停充电（IsCharging=No）不得误报",
            AlertEvaluator.EvaluateLowBattery(15, onExternalPower: true, threshold: 20) is null);
        check("低电：恰好等于阈值也算告警",
            AlertEvaluator.EvaluateLowBattery(20, onExternalPower: false, threshold: 20) is not null);
        check("低电：读数不可用绝不告警",
            AlertEvaluator.EvaluateLowBattery(null, false, 20) is null
            && AlertEvaluator.EvaluateLowBattery(double.NaN, false, 20) is null);

        // ---------- 防抖 ----------
        var ev = new AlertEvaluator();
        var first = ev.Evaluate(95, null, 100, false, true, 90, true, 20, t0);
        check("防抖：首次高温立即告警", first is { Kind: AlertKind.HighTemperature });

        var tooSoon = ev.Evaluate(96, null, 100, false, true, 90, true, 20, t0.AddSeconds(30));
        check("防抖：60 秒内再次高温不再告警", tooSoon is null);

        var later = ev.Evaluate(97, null, 100, false, true, 90, true, 20, t0.AddSeconds(60));
        check("防抖：满 60 秒后再次告警", later is { Kind: AlertKind.HighTemperature });

        // 两类告警各自独立防抖：刚报过高温不应压掉低电
        var ev2 = new AlertEvaluator();
        ev2.Evaluate(95, null, 100, false, true, 90, true, 20, t0);
        var battery = ev2.Evaluate(null, null, 15, false, true, 90, true, 20, t0.AddSeconds(1));
        check("防抖：高温与低电互不影响（刚报高温，1 秒后低电仍告警）",
            battery is { Kind: AlertKind.LowBattery, Value: 15 });

        var ev3 = new AlertEvaluator();
        ev3.Evaluate(null, null, 15, false, true, 90, true, 20, t0);
        check("防抖：低电 5 分钟内不再告警",
            ev3.Evaluate(null, null, 14, false, true, 90, true, 20, t0.AddMinutes(4)) is null);
        check("防抖：低电满 5 分钟后再次告警",
            ev3.Evaluate(null, null, 14, false, true, 90, true, 20, t0.AddMinutes(5)) is { Kind: AlertKind.LowBattery });

        // 冷却期内「命中但未展示」不计入冷却：否则会无限顺延
        var ev4 = new AlertEvaluator();
        ev4.Evaluate(95, null, 100, false, true, 90, true, 20, t0);
        ev4.Evaluate(96, null, 100, false, true, 90, true, 20, t0.AddSeconds(30));   // 被冷却挡掉
        check("防抖：被冷却挡掉的那次不重置计时（仍以首次为准）",
            ev4.Evaluate(97, null, 100, false, true, 90, true, 20, t0.AddSeconds(60)) is not null);

        // ---------- 开关 ----------
        check("开关：高温告警关闭时不告警",
            new AlertEvaluator().Evaluate(99, null, 100, false, false, 90, true, 20, t0) is null);
        check("开关：低电告警关闭时不告警",
            new AlertEvaluator().Evaluate(null, null, 5, false, true, 90, false, 20, t0) is null);

        // ---------- 顺序：低电优先于高温（与 Windows 版一致） ----------
        check("顺序：低电与高温同时命中时先报低电",
            new AlertEvaluator().Evaluate(95, null, 15, false, true, 90, true, 20, t0) is { Kind: AlertKind.LowBattery });

        // ---------- 展示辅助 ----------
        check("填充比例：温度按 110° 占满，电量按 100% 占满且下限 4%",
            Math.Abs(AlertEvaluator.FillRatio(AlertKind.HighTemperature, 55) - 0.5) < 1e-9
            && Math.Abs(AlertEvaluator.FillRatio(AlertKind.LowBattery, 50) - 0.5) < 1e-9
            && Math.Abs(AlertEvaluator.FillRatio(AlertKind.LowBattery, 1) - 0.04) < 1e-9
            && AlertEvaluator.FillRatio(AlertKind.HighTemperature, 500) == 1.0);
        check("填充比例：非有限值返回 0 而不是 NaN",
            AlertEvaluator.FillRatio(AlertKind.HighTemperature, double.NaN) == 0);
        check("显示文本：温度带 ° 电量带 %",
            AlertEvaluator.FormatValue(AlertKind.HighTemperature, 94.6) == "95°"
            && AlertEvaluator.FormatValue(AlertKind.LowBattery, 18.2) == "18%");

        var evClockBack = new AlertEvaluator();
        var atFirst = evClockBack.Evaluate(95, null, 100, false, true, 90, true, 20, t0);
        var afterJumpBack = evClockBack.Evaluate(96, null, 100, false, true, 90, true, 20, t0.AddHours(-2));
        check("防抖：系统时钟向后回跳不会导致高温告警永久静默且返回传入时间戳",
            atFirst is { At: var firstAt } && firstAt == t0
            && afterJumpBack is { Kind: AlertKind.HighTemperature, At: var jumpAt } && jumpAt == t0.AddHours(-2));
    }
}
