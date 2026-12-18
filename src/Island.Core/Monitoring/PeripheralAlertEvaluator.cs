namespace Island.Core.Monitoring;

/// <summary>外设低电提醒级别。</summary>
public enum PeripheralAlertLevel
{
    None,
    Low,
    Critical,
    Emergency,
}

/// <summary>
/// 每台外设独立的低电告警锁存器。
/// 行为参考 BatteryHub 的分级提醒语义，本实现为独立 C# 策略：
/// 首次达到设备阈值提醒一次，随后可在 10% / 5% 各提醒一次；
/// 充电或电量恢复到阈值上方 10 个百分点后重新布防。
/// 无效、休眠或断连读数不改变锁存状态，避免 transient missing report 造成重复提醒。
/// </summary>
public sealed class PeripheralAlertEvaluator
{
    private sealed class Latch
    {
        public bool Low;
        public bool Critical;
        public bool Emergency;
        public void Reset() => Low = Critical = Emergency = false;
    }

    private readonly Dictionary<string, Latch> _devices = new(StringComparer.OrdinalIgnoreCase);

    public PeripheralAlertLevel Evaluate(
        string deviceKey,
        int percent,
        bool charging,
        int threshold = 20,
        bool tiered = true,
        bool connected = true,
        bool asleep = false)
    {
        if (string.IsNullOrWhiteSpace(deviceKey)) return PeripheralAlertLevel.None;
        string key = deviceKey.Trim();

        // 阈值 0/负数表示关闭该设备提醒；重新开启后允许再次提醒。
        if (threshold <= 0)
        {
            _devices.Remove(key);
            return PeripheralAlertLevel.None;
        }
        threshold = Math.Min(threshold, 100);

        // 缺测不是恢复，也不是一次新的低电事件：保留原锁存状态。
        if (!connected || asleep || percent is < 0 or > 100) return PeripheralAlertLevel.None;

        var state = _devices.TryGetValue(key, out var existing) ? existing : new Latch();
        _devices[key] = state;

        if (charging || percent > threshold + 10)
        {
            state.Reset();
            return PeripheralAlertLevel.None;
        }

        // 分段局部恢复（例如从 5% 补电或换电池到 25% 虽未超过 threshold+10，也应重新布防 10% 与 5% 严重/紧急档位）
        if (percent > 10) state.Emergency = false;
        if (percent > Math.Min(threshold, 15)) state.Critical = false;

        if (tiered && percent <= 5 && !state.Emergency)
        {
            state.Low = state.Critical = state.Emergency = true;
            return PeripheralAlertLevel.Emergency;
        }
        if (tiered && threshold > 10 && percent <= 10 && !state.Critical)
        {
            state.Low = state.Critical = true;
            return PeripheralAlertLevel.Critical;
        }
        if (percent <= threshold && !state.Low)
        {
            state.Low = true;
            return PeripheralAlertLevel.Low;
        }
        return PeripheralAlertLevel.None;
    }

    /// <summary>关闭全局提醒或重置当前会话。</summary>
    public void Reset() => _devices.Clear();
}
