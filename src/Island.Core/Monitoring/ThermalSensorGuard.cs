using System;
using System.Collections.Generic;
using System.IO;

namespace Island.Core.Monitoring;

/// <summary>
/// 硬件传感器清洗与筛选纯逻辑（参考 Diorser/LiteMonitor SensorMap）：
/// - 剔除 Intel Core Ultra / Ryzen 的 "Distance to TjMax" 差值传感器，避免误把剩余裕度当真实温度；
/// - 过滤 NaN / 0° / 异常尖峰（≥130°C、非法电压/频率），防止偶发坏值触发误告警；
/// - 多 GPU 优先级评分（独显/在用/有温度 > 空闲核显）。
/// </summary>
public static class ThermalSensorGuard
{
    public static bool IsExcludedTempSensorName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        return name.Contains("TjMax", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Distance", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Limit", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Threshold", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Delta", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsExcludedCpuClockName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        // 【2026-12-08 审查 P3-1】原表达式 `Contains("Bus") || Contains("Effective") == false && Contains("FSB")`
        // 依赖 && 高于 || 的隐式优先级，读起来像「Bus 或（非 Effective 且 FSB）」—— 这正是它的真实语义。
        // 显式括号让意图一目了然，**行为完全不变**：
        //   · 含 "Bus"（如 Bus Speed）→ 排除
        //   · 含 "FSB" 但不含 "Effective" → 排除；含 "Effective" 的 FSB 视为有效主频，保留
        return name.Contains("Bus", StringComparison.OrdinalIgnoreCase)
            || (!name.Contains("Effective", StringComparison.OrdinalIgnoreCase)
                && name.Contains("FSB", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsValidTemp(double? celsius)
        => celsius is { } v && double.IsFinite(v) && v > 0.5 && v < 130.0;

    public static bool IsValidVoltage(double? volts)
        => volts is { } v && double.IsFinite(v) && v >= 0.2 && v <= 2.5;

    public static bool IsValidClockMHz(double? mhz)
        => mhz is { } v && double.IsFinite(v) && v >= 100.0 && v <= 9500.0;

    public static int GpuPriorityScore(bool isDiscrete, bool hasTemp, bool hasActivePower, bool hasActiveLoad)
    {
        int score = 0;
        if (isDiscrete) score += 40;
        if (hasActivePower) score += 25;
        if (hasTemp) score += 20;
        if (hasActiveLoad) score += 10;
        return score;
    }

    /// <summary>
    /// 解析 Win32 STORAGE_TEMPERATURE_DATA_DESCRIPTOR 原始缓冲区（IOCTL_STORAGE_QUERY_PROPERTY）：
    /// Header 24 字节（偏移 12 为 USHORT InfoCount），随后每项 16 字节（偏移 +2 为 SHORT Temperature 摄氏度）。
    /// 多传感器时返回最高有效温度；空/截断/越界缓冲区安全返回 null。
    /// </summary>
    public static double? ParseStorageTemperatureDescriptor(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < 40) return null;
        ushort count = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(12, 2));
        if (count == 0 || count > 16) return null;

        double? best = null;
        for (int i = 0; i < count; i++)
        {
            int offset = 24 + i * 16;
            if (offset + 4 > buffer.Length) break;
            short tempC = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(buffer.Slice(offset + 2, 2));
            if (tempC is > 0 and < 120)
            {
                best = best is { } prev ? Math.Max(prev, tempC) : tempC;
            }
        }
        return best;
    }
}

/// <summary>
/// 硬件探测崩溃防护器（借鉴 BrimDeck）：在打开高风险硬件通道/磁盘句柄前写盘记录（WriteThrough），
/// 探测完成后清除；若上次进程在该句柄上崩溃/断电，下次启动自动将对应目标加入会话级黑名单。
/// </summary>
public sealed class HardwareProbeGuard
{
    private readonly string _stateDir;
    private readonly object _sync = new();
    private readonly HashSet<string> _blocked = new(StringComparer.OrdinalIgnoreCase);

    public HardwareProbeGuard(string? stateDir = null)
    {
        _stateDir = string.IsNullOrWhiteSpace(stateDir) ? DefaultStateDirectory() : stateDir;
        RecoverFromPreviousRun();
    }

    public static string DefaultStateDirectory()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
            local = Path.GetTempPath();
        return Path.Combine(local, "MyIsland", "probe-guard");
    }

    /// <summary>
    /// 某个探测目标的 pending 标记文件路径。
    ///
    /// 【2026-12-08 审查 P2-1】原实现所有目标共用一个 pending_probe.txt：
    /// A 探测结束时无条件删除文件，B 若此刻崩溃就留不下痕迹 → 崩溃防护漏记，
    /// 而这个类的存在意义正是「上次崩在哪就别再碰」。
    /// 现改为按目标 ID 分文件，互不干扰。
    /// </summary>
    private string PendingFileFor(string targetId)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(targetId));
        // 用哈希做文件名：目标 ID 可能含路径分隔符等非法字符
        string safe = Convert.ToHexString(hash).ToLowerInvariant()[..24];
        return Path.Combine(_stateDir, $"pending-{safe}.txt");
    }

    private const string PendingPrefix = "pending-";

    /// <summary>检查当前目标是否已被拉黑。</summary>
    public bool IsBlocked(string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return true;
        lock (_sync)
            return _blocked.Contains(targetId.Trim());
    }

    /// <summary>获取当前所有已拉黑目标的只读快照。</summary>
    public IReadOnlyCollection<string> BlockedTargets
    {
        get
        {
            lock (_sync)
                return new List<string>(_blocked);
        }
    }

    /// <summary>
    /// 进入探测前登记（WriteThrough 直写磁盘，防止内核崩溃来不及刷盘）。
    /// 返回 false 表示目标在黑名单内，调用方应跳过探测。
    /// </summary>
    public bool BeginProbe(string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return false;
        string normalized = targetId.Trim();
        lock (_sync)
        {
            if (_blocked.Contains(normalized))
                return false;
            try
            {
                Directory.CreateDirectory(_stateDir);
                string pendingFile = PendingFileFor(normalized);
                using var fs = new FileStream(pendingFile, FileMode.Create, FileAccess.Write, FileShare.Read, 512, FileOptions.WriteThrough);
                using var sw = new StreamWriter(fs);
                sw.WriteLine(normalized);
                sw.Flush();
                fs.Flush(flushToDisk: true);
            }
            catch
            {
                // 磁盘只读/权限不足时不阻塞常规采样
            }
            return true;
        }
    }

    /// <summary>探测安全返回后清除该目标自己的 pending 标记（不影响其它并发目标）。</summary>
    public void EndProbe(string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return;
        string normalized = targetId.Trim();
        lock (_sync)
        {
            try
            {
                string pendingFile = PendingFileFor(normalized);
                if (File.Exists(pendingFile))
                    File.Delete(pendingFile);
            }
            catch { }
        }
    }

    /// <summary>显式将异常目标加入永久黑名单。</summary>
    public void BlockTarget(string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return;
        string normalized = targetId.Trim();
        lock (_sync)
        {
            if (!_blocked.Add(normalized)) return;
            PersistBlocklist();
        }
    }

    private void RecoverFromPreviousRun()
    {
        lock (_sync)
        {
            try
            {
                string blocklistFile = Path.Combine(_stateDir, "blocked_probes.txt");
                if (File.Exists(blocklistFile))
                {
                    foreach (var line in File.ReadAllLines(blocklistFile))
                    {
                        var trimmed = line.Trim();
                        if (!string.IsNullOrEmpty(trimmed))
                            _blocked.Add(trimmed);
                    }
                }

                // 扫描所有 pending-*.txt：残留即代表上次进程在该目标上崩溃/断电
                if (Directory.Exists(_stateDir))
                {
                    foreach (var pf in Directory.EnumerateFiles(_stateDir, PendingPrefix + "*.txt"))
                    {
                        try
                        {
                            var crashed = File.ReadAllText(pf).Trim();
                            if (!string.IsNullOrEmpty(crashed) && _blocked.Add(crashed))
                                PersistBlocklist();
                        }
                        catch { /* 单个文件读不到不影响其它 */ }
                        try { File.Delete(pf); } catch { }
                    }
                }
            }
            catch { }
        }
    }

    private void PersistBlocklist()
    {
        try
        {
            Directory.CreateDirectory(_stateDir);
            string blocklistFile = Path.Combine(_stateDir, "blocked_probes.txt");
            using var fs = new FileStream(blocklistFile, FileMode.Create, FileAccess.Write, FileShare.Read, 1024, FileOptions.WriteThrough);
            using var sw = new StreamWriter(fs);
            foreach (var item in _blocked)
                sw.WriteLine(item);
            sw.Flush();
            fs.Flush(flushToDisk: true);
        }
        catch { }
    }
}

/// <summary>
/// 传感器短暂缺测保持器（借鉴 Argus 3 秒缺测防抖）：
/// 单次采样偶尔读不到温度（如 AMD Ryzen Tctl/CCD 或 IOHID 瞬时抖动）时，在 HoldWindow（默认 3 秒）内
/// 沿用上次有效读数；超过窗口仍缺测则返回 null（界面显示 "—"，绝不伪造 0°）。
/// </summary>
public sealed class ThermalHoldFilter
{
    public static readonly TimeSpan DefaultHoldWindow = TimeSpan.FromSeconds(3);
    private readonly TimeSpan _holdWindow;
    private double? _lastValid;
    private DateTime _lastValidAt = DateTime.MinValue;

    public ThermalHoldFilter(TimeSpan? holdWindow = null)
        => _holdWindow = holdWindow ?? DefaultHoldWindow;

    public double? Update(double? rawCelsius, DateTime nowUtc)
    {
        if (ThermalSensorGuard.IsValidTemp(rawCelsius))
        {
            _lastValid = rawCelsius;
            _lastValidAt = nowUtc;
            return rawCelsius;
        }
        if (_lastValid is not null && nowUtc >= _lastValidAt && nowUtc - _lastValidAt <= _holdWindow)
            return _lastValid;
        _lastValid = null;
        return null;
    }

    public void Reset()
    {
        _lastValid = null;
        _lastValidAt = DateTime.MinValue;
    }
}


