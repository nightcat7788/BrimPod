using System.IO;
namespace Island.Core.Monitoring;

/// <summary>一次系统监控采样的不可变快照。UI 只消费快照，不碰采集线程。</summary>
public sealed record MonitorSnapshot
{
    public DateTime Timestamp { get; init; } = DateTime.Now;

    public double CpuUsage { get; init; }
    public double[]? CoreUsages { get; init; }
    public double CpuFrequencyGHz { get; init; }

    public double MemoryUsagePercent { get; init; }
    public double MemoryUsedGB { get; init; }
    public double MemoryTotalGB { get; init; }

    public double GpuUsage { get; init; }
    public string GpuName { get; init; } = "";

    /// <summary>磁盘活动时间百分比（PDH PhysicalDisk(_Total)\% Disk Time，LiteMonitor 同款）。</summary>
    public double DiskUsagePercent { get; init; }
    /// <summary>磁盘读/写速度（字节/秒）。</summary>
    public double DiskReadSpeed { get; init; }
    public double DiskWriteSpeed { get; init; }
    /// <summary>系统盘已用/总空间 GB（30 秒采样一次）。</summary>
    public double DriveUsedGB { get; init; }
    public double DriveTotalGB { get; init; }
    public string DriveName { get; init; } = "C:";

    /// <summary>每块物理盘一行的读数（PDH PhysicalDisk 实例，最多 4 块；空数组=无实例）。</summary>
    public DiskStat[]? Disks { get; init; }

    /// <summary>CPU 占用最高的进程 Top5（3 秒一采；首采为空数组）。</summary>
    public TopProcess[]? TopProcesses { get; init; }
    /// <summary>内存占用最高的进程 Top5（BrimDeck 进程榜的内存档）。</summary>
    public TopProcess[]? TopProcessesByMem { get; init; }

    /// <summary>本机电池电量 %（无电池/台式机为 null，30 秒一采）。</summary>
    public double? BatteryPercent { get; init; }
    /// <summary>是否充电中。<b>仅用于显示</b>（「充电中」文字 / 颜色），不要拿它判断「是否在用电池」。</summary>
    public bool BatteryCharging { get; init; }
    /// <summary>
    /// 是否接着外部电源（接电源但电量满/被优化充电暂停时也为 true）。
    ///
    /// 【为什么单独加这个字段】<see cref="BatteryCharging"/> 只表示「正在充电」。
    /// MacBook 接着电源充到 80% 后会暂停（IOKit：<c>ExternalConnected=Yes</c>、<c>IsCharging=No</c>），
    /// 此时 <see cref="BatteryCharging"/> 是 false——若拿它判断低电告警，接电源的机器也会被当成放电中而误报。
    /// 告警判定用本字段；显示仍用 <see cref="BatteryCharging"/>，两者语义不能合并。
    /// 默认 true：取不到值时**倾向于不告警**（宁可漏报也不误报）。
    /// </summary>
    public bool BatteryOnExternalPower { get; init; } = true;

    /// <summary>CPU/GPU/SSD 温度 ℃（Avalonia 版由 ThermalService 合并注入；WPF 版走独立 ThermalSnapshot）。</summary>
    public double? CpuTemp { get; init; }
    public double? GpuTemp { get; init; }
    public double? SsdTemp { get; init; }
    /// <summary>主板温度 ℃。</summary>
    public double? MotherboardTemp { get; init; }
    /// <summary>显存已用/总量 GB。</summary>
    public double? GpuMemoryUsedGB { get; init; }
    public double? GpuMemoryTotalGB { get; init; }
    /// <summary>GPU 核心频率 MHz。</summary>
    public double? GpuCoreClockMHz { get; init; }

    /// <summary>
    /// 系统热状态档位（macOS 专用：NSProcessInfo.thermalState）。
    /// ""= 不适用（Windows / 读取失败）；"正常"/"偏高"/"较高"/"过高"。
    /// 温度数值在 macOS 无 root 不可读（2026-11-23 实测），UI 用它替代 "--" 提供热信息，
    /// serious 以上按过热配色。
    /// </summary>
    public string ThermalState { get; init; } = "";

    /// <summary>下行速度（字节/秒）。</summary>
    public double DownloadSpeed { get; init; }
    /// <summary>上行速度（字节/秒）。</summary>
    public double UploadSpeed { get; init; }

    /// <summary>本次会话累计下载（字节）。</summary>
    public long SessionDownload { get; init; }
    /// <summary>本次会话累计上传（字节）。</summary>
    public long SessionUpload { get; init; }
    /// <summary>今日累计下载（字节，跨天归零）。</summary>
    public long TodayDownload { get; init; }
    /// <summary>今日累计上传（字节，跨天归零）。</summary>
    public long TodayUpload { get; init; }
    /// <summary>当前活跃连接类型：wifi / ethernet / ""。</summary>
    public string LinkType { get; init; } = "";

    /// <summary>网络流量统计快照（历史趋势 + 物理网卡分项 + 应用流量榜）。</summary>
    public TrafficStatsSnapshot? TrafficStats { get; init; }

    /// <summary>系统运行时长（小时，TickCount64）。</summary>
    public double UptimeHours { get; init; }
    /// <summary>进程数（PDH System\Processes）。</summary>
    public int ProcessCount { get; init; }
    /// <summary>线程数（PDH System\Threads）。</summary>
    public int ThreadCount { get; init; }
    /// <summary>已提交内存 GB（commit charge，pagefile 口径）。</summary>
    public double CommitGB { get; init; }
    /// <summary>提交上限 GB。</summary>
    public double CommitLimitGB { get; init; }

    /// <summary>网络延迟 ms（ping 223.5.5.5；-1 = 未知/离线）。</summary>
    public long PingMs { get; init; } = -1;

    /// <summary>各读数的可用性与读不到的原因（Reading&lt;T&gt; 三态）。老代码仍可直接读数值字段。</summary>
    public ReadingStatus Status { get; init; } = ReadingStatus.Empty;

    public string SessionText =>
        $"今日 ↓{FormatBytes(TodayDownload)} ↑{FormatBytes(TodayUpload)} · 会话 ↓{FormatBytes(SessionDownload)} ↑{FormatBytes(SessionUpload)}";

    /// <summary>系统开机时长人性化格式（对齐 LiteMonitor：如 "19时 36分" / "1天 4时 12分" / "42分"）。</summary>
    public static string FormatUptime(double hours)
    {
        if (!double.IsFinite(hours) || hours <= 0) return "0分";
        int totalMinutes = (int)Math.Floor(hours * 60.0 + 1e-6);
        int days = totalMinutes / (24 * 60);
        int remH = (totalMinutes % (24 * 60)) / 60;
        int remM = totalMinutes % 60;
        if (days > 0) return $"{days}天 {remH}时 {remM}分";
        if (remH > 0) return $"{remH}时 {remM}分";
        return $"{remM}分";
    }

    public static string FormatBytes(double bytes)
    {
        if (!double.IsFinite(bytes) || bytes <= 0) return "0 B";
        if (Math.Round(bytes, 0) < 1024) return $"{Math.Round(bytes, 0):F0} B";
        string[] units = { "KB", "MB", "GB", "TB" };
        double v = bytes / 1024;
        int i = 0;
        while (i < units.Length - 1 && (v >= 1024 || Math.Round(v, 1) >= 1024))
        {
            v /= 1024;
            i++;
        }
        return $"{v:F1} {units[i]}";
    }

    public override string ToString() =>
        $"CPU {CpuUsage:F0}% | MEM {MemoryUsagePercent:F0}% | ↓{FormatSpeed(DownloadSpeed)} ↑{FormatSpeed(UploadSpeed)}";

    /// <summary>
    /// 网速格式化：4.7 MB/s。
    ///
    /// 关键：单位进位基于**显示值**（四舍五入后）判断，否则 1048575.9 B/s 会显示成
    /// "1024.0 KB/s"——看着像 1MB/s，实际小 1000 倍（原实现 scale-then-round 的经典 bug）。
    ///
    /// 算法：先按 1024 逐级缩小求出候选单位；若候选值四舍五入后仍然 ≥1024
    /// （如 1023.99995 → 1024.0），说明该进位了，再进一级。
    /// </summary>
    public static string FormatSpeed(double bytesPerSec)
    {
        if (double.IsNaN(bytesPerSec) || double.IsInfinity(bytesPerSec) || bytesPerSec < 1) return "0 B/s";
        string[] units = { "B/s", "KB/s", "MB/s", "GB/s", "TB/s" };
        double v = bytesPerSec;
        int i = 0;
        while (i < units.Length - 1)
        {
            double next = v / 1024;
            if (next < 1)
            {
                // 下一级不足 1，本来该停；但当前值若四舍五入后正好 1024（如 1023.99995），
                // 显示会是 "1024.0 KB/s" —— 看着像 1MB/s 但小 1000 倍，必须再进一级。
                if (Math.Round(v, 1) >= 1024) { v = next; i++; }
                break;
            }
            v = next; i++;
            if (Math.Round(v, 1) < 1024) break;          // 四舍五入后不到 1024，单位对了
        }
        return $"{v:F1} {units[i]}";
    }

    /// <summary>
    /// 定宽网速（胶囊用）：固定 6 字符，永不因数值变化改变宽度。
    ///
    /// 为什么需要：胶囊里每个读数后面跟着一串元素，宽度一变整排就抖。
    /// 原实现靠"占位样本 + 实际宽度取大"来凑，输出长度在 4~10 字符间跳变时仍会抖，
    /// 而且占位字符串是手写的、和格式规则脱钩。
    ///
    /// 形态：数值固定 5 字符（含小数点，不足左补空格），单位固定 1 字符。
    ///   " 1.5M"  "  12K"  " 999B"  "1.00G"
    /// </summary>
    public static string FormatSpeedFixed(double bytesPerSec)
    {
        if (double.IsNaN(bytesPerSec) || double.IsInfinity(bytesPerSec) || bytesPerSec < 1) return "  0.0B";
        string[] units = { "B", "K", "M", "G", "T" };
        double v = bytesPerSec;
        int i = 0;
        while (i < units.Length - 1)
        {
            double next = v / 1024;
            if (next < 1)
            {
                if (Math.Round(v, 1) >= 1024) { v = next; i++; }
                break;
            }
            v = next; i++;
            if (Math.Round(v, 1) < 1024) break;
        }
        double shown = Math.Min(Math.Round(v, 1), 999.9);
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{shown,5:F1}{units[i]}");
    }
}

/// <summary>一块物理盘的读数快照（活动% + 读/写速度 + 空间）。</summary>
public sealed record DiskStat
{
    public string Name { get; init; } = "";       // "C:" / "D:"（表盘字母取其首字符）
    public double ActivePercent { get; init; }    // 活动时间 %（0..100）
    public double ReadSpeed { get; init; }        // 字节/秒
    public double WriteSpeed { get; init; }
    public double UsedGB { get; init; }
    public double TotalGB { get; init; }
}

/// <summary>一个高占用进程（CPU% 全机口径 + 内存 MB + 可执行文件路径）。</summary>
public sealed record TopProcess
{
    public string Name { get; init; } = "";
    public double CpuPercent { get; init; }       // 0..100（已按核心数归一）
    public double MemoryMB { get; init; }
    /// <summary>可执行文件路径（图标提取用；无权限时为空）。</summary>
    public string ExePath { get; init; } = "";
}

/// <summary>
/// 进程榜悬停行序冻结器（借鉴 Argus）：
/// 指针停在进程榜上时保持已有行位置不跳动、同时每行 CPU/内存数值继续实时更新；
/// 指针移开或切换排序维度后立即恢复按新快照排序。
/// </summary>
public sealed class ProcessOrderFreezer
{
    private readonly List<string> _frozenKeys = new(8);
    private string _lastSortKey = "";

    private static string KeyOf(TopProcess p)
        => string.IsNullOrEmpty(p.ExePath) ? p.Name : $"{p.Name}\0{p.ExePath}";

    public TopProcess[] Apply(TopProcess[]? incoming, bool frozen, string sortKey)
    {
        if (incoming is null || incoming.Length == 0)
        {
            if (!frozen) Reset();
            return Array.Empty<TopProcess>();
        }

        if (!frozen || !string.Equals(_lastSortKey, sortKey, StringComparison.Ordinal) || _frozenKeys.Count == 0)
        {
            _lastSortKey = sortKey;
            _frozenKeys.Clear();
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in incoming)
                if (keys.Add(KeyOf(p))) _frozenKeys.Add(KeyOf(p));
            return incoming;
        }

        var freshByKey = new Dictionary<string, TopProcess>(incoming.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var p in incoming)
            freshByKey[KeyOf(p)] = p;

        var result = new List<TopProcess>(incoming.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 只保留仍存在于最新快照中的旧行；已退出/掉出榜单的进程不能用旧值补齐。
        foreach (string key in _frozenKeys)
        {
            if (freshByKey.TryGetValue(key, out var updated))
            {
                result.Add(updated);
                seen.Add(key);
            }
        }
        // 新进入榜单的进程追加到尾部，不能被旧缓存挤掉。
        foreach (var p in incoming)
            if (seen.Add(KeyOf(p))) result.Add(p);
        // 新行也成为下一轮冻结顺序的一部分；消失的旧行则自然淘汰。
        _frozenKeys.Clear();
        foreach (var p in result) _frozenKeys.Add(KeyOf(p));
        return result.ToArray();
    }

    public void Reset()
    {
        _frozenKeys.Clear();
        _lastSortKey = "";
    }
}

/// <summary>单日网络流量统计点（按日期升序）。</summary>
public sealed record DailyTrafficPoint
{
    public string Date { get; init; } = ""; // "yyyy-MM-dd"，按日期升序
    public long DownBytes { get; init; }
    public long UpBytes { get; init; }
}

/// <summary>单个物理网卡的网络流量分项统计。</summary>
public sealed record AdapterTrafficStat
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "other"; // "wifi" | "ethernet" | "other"
    public bool IsUp { get; init; }
    public long SessionDown { get; init; }
    public long SessionUp { get; init; }
    public long TodayDown { get; init; }
    public long TodayUp { get; init; }
    public long Days7Down { get; init; }
    public long Days7Up { get; init; }
    public long Days30Down { get; init; }
    public long Days30Up { get; init; }
}

/// <summary>单个应用的网络流量或活跃连接数统计。</summary>
public sealed record AppTrafficStat
{
    public int Pid { get; init; }
    public string Name { get; init; } = "";
    public string ExePath { get; init; } = "";
    public double DownSpeed { get; init; }
    public double UpSpeed { get; init; }
    public long SessionDown { get; init; }
    public long SessionUp { get; init; }
    public int ActiveConnections { get; init; }
}

/// <summary>网络流量统计子视图消费的不可变快照。</summary>
public sealed record TrafficStatsSnapshot
{
    public static readonly TrafficStatsSnapshot Empty = new();
    public long SessionDown { get; init; }
    public long SessionUp { get; init; }
    public long TodayDown { get; init; }
    public long TodayUp { get; init; }
    public long Days7Down { get; init; }
    public long Days7Up { get; init; }
    public long Days30Down { get; init; }
    public long Days30Up { get; init; }
    public double PeakDownSpeed { get; init; }
    public double PeakUpSpeed { get; init; }
    public DailyTrafficPoint[] DailyHistory { get; init; } = Array.Empty<DailyTrafficPoint>();
    public AdapterTrafficStat[] Adapters { get; init; } = Array.Empty<AdapterTrafficStat>();
    public AppTrafficStat[] TopApps { get; init; } = Array.Empty<AppTrafficStat>();
    public bool AppTrafficNeedsAdmin { get; init; }
    public bool AppTrafficReady { get; init; }
}

/// <summary>
/// 应用流量榜悬停行序冻结器（对齐 <see cref="ProcessOrderFreezer"/>）：
/// 指针停在榜单上时保持已有行位置不跳动、同时实时刷新各行数值；
/// 指针移开或切换「实时 / 累计」排序维度后立即按新快照排序。
/// </summary>
public sealed class AppTrafficOrderFreezer
{
    private readonly List<string> _frozenKeys = new(16);
    private string _lastSortKey = "";

    private static string KeyOf(AppTrafficStat app)
        => !string.IsNullOrEmpty(app.ExePath)
            ? $"{app.Name}\0{app.ExePath}"
            : !string.IsNullOrEmpty(app.Name)
                ? app.Name
                : $"pid:{app.Pid}";

    public AppTrafficStat[] Apply(AppTrafficStat[]? incoming, bool frozen, string sortKey)
    {
        if (incoming is null || incoming.Length == 0)
        {
            if (!frozen) Reset();
            return Array.Empty<AppTrafficStat>();
        }

        if (!frozen || !string.Equals(_lastSortKey, sortKey, StringComparison.Ordinal) || _frozenKeys.Count == 0)
        {
            _lastSortKey = sortKey;
            _frozenKeys.Clear();
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in incoming)
                if (keys.Add(KeyOf(app))) _frozenKeys.Add(KeyOf(app));
            return incoming;
        }

        var freshByKey = new Dictionary<string, AppTrafficStat>(incoming.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var app in incoming)
            freshByKey[KeyOf(app)] = app;

        var result = new List<AppTrafficStat>(incoming.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in _frozenKeys)
        {
            if (freshByKey.TryGetValue(key, out var updated))
            {
                result.Add(updated);
                seen.Add(key);
            }
        }
        foreach (var app in incoming)
            if (seen.Add(KeyOf(app))) result.Add(app);

        _frozenKeys.Clear();
        foreach (var app in result) _frozenKeys.Add(KeyOf(app));
        return result.ToArray();
    }

    public void Reset()
    {
        _frozenKeys.Clear();
        _lastSortKey = "";
    }
}
