namespace Island.Core.Monitoring;

/// <summary>告警类型。</summary>
public enum AlertKind
{
    /// <summary>CPU 或 GPU 温度达到阈值。</summary>
    HighTemperature,
    /// <summary>未接电源且电量降到阈值。</summary>
    LowBattery,
}

/// <summary>一次需要展示的告警。</summary>
/// <param name="Kind">告警类型。</param>
/// <param name="Value">触发值：温度为摄氏度，电量为百分比。</param>
/// <param name="At">判定时刻（本地时间）。</param>
/// <param name="Label">可选的设备名或告警来源；空值保持原有纯数值徽标。</param>
public sealed record AlertEvent(AlertKind Kind, double Value, DateTime At, string? Label = null);

/// <summary>
/// 温度 / 电量告警的判定逻辑（纯函数 + 可防抖状态），Windows 与 macOS 共用。
///
/// 【背景】此前这段逻辑只存在于 Windows 版（<c>IslandWindow.xaml.cs</c> 的 <c>CheckAlerts</c>），
/// macOS 版完全没有告警能力——而 MacBook 长期高负载很常见，温度数据也已经由
/// <c>island-thermal</c> 采到了。判定规则抽到这里，两端共用同一份语义，且可被单元测试覆盖。
///
/// 判定规则（与 Windows 版历史行为逐条对齐）：
/// <list type="bullet">
///   <item>低电：未接外部电源且电量 ≤ 阈值，<b>每 5 分钟</b>最多提醒一次</item>
///   <item>高温：CPU 优先于 GPU——两者都超阈值时只报 CPU；<b>每 60 秒</b>最多提醒一次</item>
///   <item>读数不可用（null）时绝不告警——宁可不报，也不能拿 0° 或 0% 吓人</item>
///   <item>非有限值（NaN / Infinity）一律视为不可用</item>
/// </list>
/// 两类告警各自独立防抖，互不影响。
/// </summary>
public sealed class AlertEvaluator
{
    /// <summary>低电告警的最小间隔。</summary>
    public static readonly TimeSpan BatteryCooldown = TimeSpan.FromMinutes(5);
    /// <summary>高温告警的最小间隔。</summary>
    public static readonly TimeSpan TemperatureCooldown = TimeSpan.FromSeconds(60);

    /// <summary>高温进度条占满对应的温度（用于把温度映射成 0..1 的填充比例）。</summary>
    public const double TemperatureFullScale = 110.0;

    private DateTime _lastTempAlert = DateTime.MinValue;
    private DateTime _lastBatteryAlert = DateTime.MinValue;

    /// <summary>
    /// 评估一次采样，返回本次应展示的告警；没有需要展示的返回 null。
    /// 会更新内部防抖状态：返回非 null 的那次调用才计入冷却。
    /// </summary>
    /// <param name="cpuTemp">CPU 温度（°C），不可用传 null。</param>
    /// <param name="gpuTemp">GPU 温度（°C），不可用传 null。</param>
    /// <param name="batteryPercent">电量百分比，不可用传 null。</param>
    /// <param name="batteryOnExternalPower">是否接着外部电源。接电源即不告警——注意「正在充电」与「接电源」是两回事，见 <see cref="MonitorSnapshot.BatteryOnExternalPower"/>。</param>
    /// <param name="tempEnabled">高温告警开关。</param>
    /// <param name="tempThreshold">高温阈值（°C）。</param>
    /// <param name="batteryEnabled">低电告警开关。</param>
    /// <param name="batteryThreshold">低电阈值（%）。</param>
    /// <param name="now">当前本地时间。</param>
    public AlertEvent? Evaluate(
        double? cpuTemp, double? gpuTemp,
        double? batteryPercent, bool batteryOnExternalPower,
        bool tempEnabled, double tempThreshold,
        bool batteryEnabled, double batteryThreshold,
        DateTime now)
    {
        // 防系统时钟回拨 / 夏令时切换导致 now < _last*Alert，避免冷却期被意外拉长数十分钟
        if (_lastBatteryAlert != DateTime.MinValue && now < _lastBatteryAlert)
            _lastBatteryAlert = now - BatteryCooldown;
        if (_lastTempAlert != DateTime.MinValue && now < _lastTempAlert)
            _lastTempAlert = now - TemperatureCooldown;

        // 1. 低电量优先（与 Windows 版顺序一致：命中即返回）
        if (batteryEnabled)
        {
            var low = EvaluateLowBattery(batteryPercent, batteryOnExternalPower, batteryThreshold, now);
            if (low is not null && now - _lastBatteryAlert >= BatteryCooldown)
            {
                _lastBatteryAlert = now;
                return low;
            }
        }

        // 2. 高温
        if (tempEnabled)
        {
            var hot = EvaluateHighTemperature(cpuTemp, gpuTemp, tempThreshold, now);
            if (hot is not null && now - _lastTempAlert >= TemperatureCooldown)
            {
                _lastTempAlert = now;
                return hot;
            }
        }

        return null;
    }

    /// <summary>
    /// 纯判定：电量是否达到低电条件（不看防抖）。接着外部电源、读数不可用或非有限值时返回 null。
    /// </summary>
    /// <remarks>
    /// 参数是「是否接外部电源」而非「是否正在充电」：MacBook 接电源充到 80% 后会暂停充电，
    /// 此时「正在充电」为 false 但机器确实在用外接电——若按前者判断会误报低电。
    /// </remarks>
    public static AlertEvent? EvaluateLowBattery(double? percent, bool onExternalPower, double threshold, DateTime? now = null)
    {
        if (!IsValidReading(percent)) return null;
        if (onExternalPower) return null;
        double p = percent!.Value;
        if (p > threshold) return null;
        return new AlertEvent(AlertKind.LowBattery, p, now ?? DateTime.UtcNow);
    }

    /// <summary>
    /// 纯判定：是否有温度达到阈值（不看防抖）。CPU 优先于 GPU；读数不可用或非有限值时返回 null。
    /// </summary>
    public static AlertEvent? EvaluateHighTemperature(double? cpuTemp, double? gpuTemp, double threshold, DateTime? now = null)
    {
        // CPU 优先：两者都超阈值时只报 CPU（沿用 Windows 版历史行为）
        if (IsValidReading(cpuTemp) && cpuTemp!.Value >= threshold)
            return new AlertEvent(AlertKind.HighTemperature, cpuTemp.Value, now ?? DateTime.UtcNow);
        if (IsValidReading(gpuTemp) && gpuTemp!.Value >= threshold)
            return new AlertEvent(AlertKind.HighTemperature, gpuTemp.Value, now ?? DateTime.UtcNow);
        return null;
    }

    /// <summary>把告警值映射为 0..1 的填充比例（用于进度条 / 环）。</summary>
    public static double FillRatio(AlertKind kind, double value)
    {
        if (!double.IsFinite(value)) return 0;
        return kind switch
        {
            AlertKind.HighTemperature => Math.Clamp(value / TemperatureFullScale, 0, 1),
            AlertKind.LowBattery => Math.Clamp(value / 100.0, 0.04, 1.0),
            _ => 0,
        };
    }

    /// <summary>告警值的显示文本：温度 "95°"，电量 "18%"。</summary>
    public static string FormatValue(AlertKind kind, double value)
    {
        if (!double.IsFinite(value)) return "";
        return kind switch
        {
            AlertKind.HighTemperature => $"{Math.Round(value)}°",
            AlertKind.LowBattery => $"{Math.Round(value)}%",
            _ => "",
        };
    }

    private static bool IsValidReading(double? v)
        => v is { } x && double.IsFinite(x);
}
