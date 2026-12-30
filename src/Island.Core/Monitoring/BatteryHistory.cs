using System.IO;
using System.Text;
using System.Text.Json;

namespace Island.Core.Monitoring;

/// <summary>一次真实观察到的设备电量；不包含估算续航或推算数据。</summary>
public sealed record BatterySample(string DeviceKey, DateTimeOffset TimestampUtc, int Percent, bool Charging);

/// <summary>一个时间窗口内的首末读数与极值。</summary>
public sealed record BatteryHistorySummary
{
    public static readonly BatteryHistorySummary Empty = new();
    public int Count { get; init; }
    public int FirstPercent { get; init; } = -1;
    public int LastPercent { get; init; } = -1;
    public int LowestPercent { get; init; } = -1;
    public int HighestPercent { get; init; } = -1;
    public DateTimeOffset FirstTimestampUtc { get; init; }
    public DateTimeOffset LastTimestampUtc { get; init; }
    public int ChangePercent => Count > 0 ? LastPercent - FirstPercent : 0;
}

/// <summary>
/// 有界、本地的电量历史策略。普通读数最多 30 分钟记一点；充电状态变化最多 60 秒记一点。
/// 默认保留 30 天、最多 16000 点。行为参考 BatteryHub，但使用独立 C# 实现。
/// </summary>
public sealed class BatteryHistoryStore
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    public static readonly TimeSpan RegularInterval = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan StateChangeInterval = TimeSpan.FromMinutes(1);
    public const int MaxSamples = 16000;
    public const int MaxKeyChars = 256;

    private static readonly DateTimeOffset MinTimestamp = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset MaxTimestamp = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };
    private readonly List<BatterySample> _samples = new();

    public int Count => _samples.Count;

    public static bool IsValid(BatterySample? sample)
        => sample is not null
            && !string.IsNullOrWhiteSpace(sample.DeviceKey)
            && sample.DeviceKey.Length <= MaxKeyChars
            && !sample.DeviceKey.Contains('\0')
            && sample.TimestampUtc >= MinTimestamp && sample.TimestampUtc <= MaxTimestamp
            && sample.Percent is >= 0 and <= 100;

    public bool Record(BatterySample sample)
    {
        if (!IsValid(sample)) return false;

        // 修剪上界绝不能让旧样本带着时钟倒退：否则旧样本会先把所有较新的有效记录
        // 当成“未来数据”删掉，再通过下面的乱序检查。正常新样本仍会推进保留窗口。
        DateTimeOffset pruneReference = sample.TimestampUtc;
        foreach (var existing in _samples)
            if (existing.TimestampUtc > pruneReference) pruneReference = existing.TimestampUtc;
        Prune(pruneReference);

        for (int i = _samples.Count - 1; i >= 0; i--)
        {
            var previous = _samples[i];
            if (!KeyEquals(previous.DeviceKey, sample.DeviceKey)) continue;
            TimeSpan elapsed = sample.TimestampUtc - previous.TimestampUtc;
            if (elapsed < TimeSpan.Zero) return false;
            if (elapsed < StateChangeInterval) return false;
            if (elapsed < RegularInterval && sample.Charging == previous.Charging) return false;
            break;
        }

        _samples.Add(sample);
        Prune(pruneReference);
        return true;
    }

    public void Prune(DateTimeOffset nowUtc)
    {
        DateTimeOffset oldest = nowUtc - Retention;
        DateTimeOffset newest = nowUtc + TimeSpan.FromHours(1);
        _samples.RemoveAll(s => !IsValid(s) || s.TimestampUtc < oldest || s.TimestampUtc > newest);
        if (_samples.Count <= MaxSamples) return;
        _samples.Sort(static (a, b) => a.TimestampUtc.CompareTo(b.TimestampUtc));
        _samples.RemoveRange(0, _samples.Count - MaxSamples);
    }

    public BatteryHistorySummary Summarize(string deviceKey, DateTimeOffset sinceUtc, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(deviceKey) || sinceUtc > nowUtc) return BatteryHistorySummary.Empty;
        BatterySample? first = null, last = null;
        int count = 0, lowest = 101, highest = -1;
        foreach (var sample in _samples)
        {
            if (!KeyEquals(sample.DeviceKey, deviceKey)
                || sample.TimestampUtc < sinceUtc || sample.TimestampUtc > nowUtc) continue;
            count++;
            lowest = Math.Min(lowest, sample.Percent);
            highest = Math.Max(highest, sample.Percent);
            if (first is null || sample.TimestampUtc < first.TimestampUtc) first = sample;
            if (last is null || sample.TimestampUtc >= last.TimestampUtc) last = sample;
        }
        if (count == 0 || first is null || last is null) return BatteryHistorySummary.Empty;
        return new BatteryHistorySummary
        {
            Count = count,
            FirstPercent = first.Percent,
            LastPercent = last.Percent,
            LowestPercent = lowest,
            HighestPercent = highest,
            FirstTimestampUtc = first.TimestampUtc,
            LastTimestampUtc = last.TimestampUtc,
        };
    }

    public void Load(IEnumerable<BatterySample> samples, DateTimeOffset nowUtc)
    {
        _samples.Clear();
        foreach (var sample in samples)
            if (IsValid(sample)) _samples.Add(sample);
        _samples.Sort(static (a, b) => a.TimestampUtc.CompareTo(b.TimestampUtc));
        Prune(nowUtc);
    }

    public static BatteryHistoryStore Load(string filePath, DateTimeOffset nowUtc)
    {
        var store = new BatteryHistoryStore();
        try
        {
            if (!File.Exists(filePath)) return store;
            var samples = JsonSerializer.Deserialize<List<BatterySample>>(File.ReadAllText(filePath, Encoding.UTF8));
            if (samples is not null) store.Load(samples, nowUtc);
        }
        catch { /* 损坏的历史文件不阻断监控；下一轮记录会重建有效数据。 */ }
        return store;
    }

    public BatterySample[] SnapshotSamples() => _samples.ToArray();

    public bool Save(string filePath) => SaveSamples(_samples, filePath);

    public static bool SaveSamples(IReadOnlyCollection<BatterySample> samples, string filePath)
    {
        string tmp = $"{filePath}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, JsonSerializer.Serialize(samples, JsonOpts), new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            File.Move(tmp, filePath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private static bool KeyEquals(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 主进程共享的电量历史入口。Record/Preload 可在采样后台线程执行；
/// UI 的 Summarize 在尚未预载时返回空摘要，绝不在渲染线程同步读盘。
/// </summary>
public static class BatteryHistoryService
{
    private static readonly object Gate = new();
    private static readonly object SaveGate = new();
    private static BatteryHistoryStore? _store;
    private static bool _enabled = true;
    private static long _snapshotVersion;

    public static string DefaultFilePath()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) local = Path.GetTempPath();
        return Path.Combine(local, "MyIsland", "battery-history.json");
    }

    public static void SetEnabled(bool enabled)
    {
        lock (Gate) _enabled = enabled;
    }

    public static void Preload()
    {
        var loaded = BatteryHistoryStore.Load(DefaultFilePath(), DateTimeOffset.UtcNow);
        lock (Gate)
        {
            _store ??= loaded;
        }
    }

    public static void Record(string deviceKey, int percent, bool charging, DateTimeOffset? timestampUtc = null)
    {
        BatterySample[]? toSave = null;
        long ver = 0;
        lock (Gate)
        {
            if (!_enabled) return;
            EnsureLoadedLocked();
            var sample = new BatterySample(deviceKey, timestampUtc ?? DateTimeOffset.UtcNow, percent, charging);
            if (_store!.Record(sample))
            {
                ver = ++_snapshotVersion;
                toSave = _store.SnapshotSamples();
            }
        }

        // JSON 序列化与磁盘写入全部放在内存锁 Gate 之外，避免磁盘/杀软抖动阻塞 UI 渲染线程 Summarize
        if (toSave is not null)
        {
            lock (SaveGate)
            {
                if (ver >= Interlocked.Read(ref _snapshotVersion))
                    BatteryHistoryStore.SaveSamples(toSave, DefaultFilePath());
            }
        }
    }

    public static BatteryHistorySummary Summarize(string deviceKey, TimeSpan window, DateTimeOffset? nowUtc = null)
    {
        lock (Gate)
        {
            if (_store is null) return BatteryHistorySummary.Empty;
            var now = nowUtc ?? DateTimeOffset.UtcNow;
            return _store.Summarize(deviceKey, now - window, now);
        }
    }

    private static void EnsureLoadedLocked()
        => _store ??= BatteryHistoryStore.Load(DefaultFilePath(), DateTimeOffset.UtcNow);
}
