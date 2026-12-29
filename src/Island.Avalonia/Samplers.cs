using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Island.Core.Monitoring;

namespace Island.Avalonia;

/// <summary>平台采样器：产出与 Windows 版相同的 MonitorSnapshot。</summary>
public interface ISampler : IDisposable
{
    event Action<MonitorSnapshot>? Snapshot;
    void Start();

    /// <summary>告诉采样器 UI 当前需要哪些读数（按需采样）；不要求的项不读。</summary>
    void SetDemand(SamplerDemand demand) { }

    /// <summary>动态调整后台采样周期（毫秒）。</summary>
    void SetInterval(int intervalMs) { }

    /// <summary>清空网络流量统计并立即落盘。</summary>
    void ResetTrafficStats() { }
}

public static class Samplers
{
    public static ISampler Create(int intervalMs) =>
        OperatingSystem.IsMacOS() ? new MacSampler(intervalMs) : new NullSampler();
}

internal sealed class NullSampler : ISampler
{
    public event Action<MonitorSnapshot>? Snapshot;
    public void Start() => Snapshot?.Invoke(new MonitorSnapshot { Status = ReadingStatus.Empty });
    public void Dispose() { }
}

/// <summary>
/// macOS 采样器：
/// - CPU：mach host_statistics(HOST_CPU_LOAD_INFO) 差分（32 位 ticks；与 GetSystemTimes 同原理）
/// - 内存：host_statistics64(HOST_VM_INFO64) + sysctlbyname("hw.memsize")
/// - 网速：.NET NetworkInterface（跨平台，与 Windows 版同口径）
/// - 磁盘：statfs(Data 卷)，无子进程
/// GPU/温度：Apple Silicon 需要 IOReport/SMC（受限），GPU 走 ioreg AGXAccelerator；温度走 IOHID + SMC 探针。
/// </summary>
public sealed class MacSampler : ISampler
{
    private sealed record GpuSampleCache(double Usage, double? MemGB);
    private sealed record TempsBox(Temps Value);

    private readonly System.Timers.Timer _timer;
    private uint _lastCpuUser, _lastCpuSystem, _lastCpuIdle, _lastCpuNice;
    private bool _cpuInit;
    private readonly Dictionary<string, (long In, long Out)> _nicPrev = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long In, long Out)> _nicCurrent = new(StringComparer.Ordinal);
    private readonly List<AdapterTrafficDelta> _adapterDeltasBuf = new(4);
    private readonly NetworkTrafficLedger _trafficLedger = new();
    private readonly NettopTrafficTracker _nettopTracker = new();
    private bool _ledgerLoaded;
    private long _nettopCheckedTick;
    private int _nettopRunning;
    private string _linkType = "";
    private long _lastNetTick;
    private double _smoothDown, _smoothUp;
    private bool _netInit;
    private MonitorSnapshot? _lastSnapshot;

    public event Action<MonitorSnapshot>? Snapshot;

    private readonly SamplerReentrancyGuard _sampleGuard = new();
    private volatile bool _disposed;

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    public MacSampler(int intervalMs)
    {
        _timer = new System.Timers.Timer(Math.Clamp(intervalMs, 250, 10000));
        _timer.Elapsed += (_, _) => Sample();
    }

    public void SetInterval(int intervalMs)
    {
        if (!_disposed) _timer.Interval = Math.Clamp(intervalMs, 250, 10000);
    }

    public void Start()
    {
        if (_disposed) return;
        _timer.Start();
        // 首帧也离开 UI 线程；探针超时可能超过一秒，不能阻塞窗口启动。
        _ = Task.Run(Sample);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Dispose();
        _trafficLedger.Save(force: true);
    }

    public void ResetTrafficStats()
    {
        if (_disposed) return;
        _trafficLedger.Reset();
        _nettopTracker.Reset();
        var prev = Volatile.Read(ref _lastSnapshot);
        if (prev is not null)
        {
            var emptyStats = _trafficLedger.BuildSnapshot(
                _nettopTracker.CurrentApps,
                appTrafficNeedsAdmin: false,
                appTrafficReady: _nettopTracker.IsReady);
            var updated = prev with
            {
                SessionDownload = emptyStats.SessionDown,
                SessionUpload = emptyStats.SessionUp,
                TodayDownload = emptyStats.TodayDown,
                TodayUpload = emptyStats.TodayUp,
                TrafficStats = emptyStats,
            };
            Volatile.Write(ref _lastSnapshot, updated);
            if (!_disposed) Snapshot?.Invoke(updated);
        }
    }

    private volatile SamplerDemand _demand = SamplerDemand.Collapsed;
    public void SetDemand(SamplerDemand demand) => _demand = demand;

    private void Sample()
    {
        if (_disposed || !_sampleGuard.TryEnter()) return;
        try { SampleCore(); }
        catch (Exception ex)
        {
            // 单次失败保留下一轮，并留下可诊断日志。
            Console.Error.WriteLine($"[sampler] {ex.GetType().Name}: {ex.Message}");
        }
        finally { _sampleGuard.Exit(); }
    }

    private void SampleCore()
    {
        if (_disposed) return;
        if (!_ledgerLoaded)
        {
            _ledgerLoaded = true;
            _trafficLedger.Load();
        }
        SamplerDemand d = _demand;
        if (d == SamplerDemand.None) return;

        Reading<double> cpu = d.HasFlag(SamplerDemand.Cpu) ? SampleCpu() : Reading<double>.NotRequested;
        Reading<double> memPct = Reading<double>.NotRequested; double memUsed = 0, memTotal = 0;
        if (d.HasFlag(SamplerDemand.Memory)) (memPct, memUsed, memTotal) = SampleMemory();
        Reading<double> down = Reading<double>.NotRequested, up = Reading<double>.NotRequested;
        if (d.HasFlag(SamplerDemand.Network)) (down, up) = ReadNetwork();
        Reading<double> batt = d.HasFlag(SamplerDemand.Battery) ? SampleBattery() : Reading<double>.NotRequested;
        if (d.HasFlag(SamplerDemand.Processes))
        {
            SampleTopProcesses();
            TriggerNettopAppsAsync();
        }
        bool expandedMonitor = d.HasFlag(SamplerDemand.Processes);
        var (gpu, gpuMem) = d.HasFlag(SamplerDemand.Gpu) ? SampleGpuIoregCached(expandedMonitor ? 2 : 4) : (0, (double?)null);
        double freq = d.HasFlag(SamplerDemand.CpuFrequency) ? SampleCpuFreq() : 0;
        var temps = d.HasFlag(SamplerDemand.Temperatures) ? SampleTempsCached(expandedMonitor ? 3 : 6) : Temps.NotRequested;
        string thermalState = d.HasFlag(SamplerDemand.Temperatures) ? SampleThermalState() : _thermalState;
        Reading<double> disk = d.HasFlag(SamplerDemand.Disk) ? SampleDisk() : Reading<double>.NotRequested;
        var trafficStats = _trafficLedger.BuildSnapshot(
            _nettopTracker.CurrentApps,
            appTrafficNeedsAdmin: false,
            appTrafficReady: _nettopTracker.IsReady);

        var snap = new MonitorSnapshot
        {
            CpuUsage = cpu.GetValueOrDefault(0),
            CpuFrequencyGHz = freq,
            MemoryUsagePercent = memPct.GetValueOrDefault(0),
            MemoryUsedGB = memUsed,
            MemoryTotalGB = memTotal,
            DiskUsagePercent = disk.GetValueOrDefault(0),
            DriveUsedGB = _driveUsedGB,
            DriveTotalGB = _driveTotalGB,
            GpuUsage = gpu,
            GpuName = gpu > 0 || gpuMem is not null ? "Apple GPU" : "",
            GpuMemoryUsedGB = gpuMem,
            CpuTemp = temps.Cpu.TryGet(out var ct) ? ct : null,
            GpuTemp = temps.Gpu.TryGet(out var gt) ? gt : null,
            SsdTemp = temps.Ssd.TryGet(out var stt) ? stt : null,
            ThermalState = thermalState,
            BatteryPercent = batt.TryGet(out var bp) ? bp : null,
            BatteryCharging = _battCharging,
            BatteryOnExternalPower = _battOnExternalPower,
            TopProcesses = d.HasFlag(SamplerDemand.Processes) ? _topProcesses : null,
            TopProcessesByMem = d.HasFlag(SamplerDemand.Processes) ? _topProcessesByMem : null,
            DownloadSpeed = down.GetValueOrDefault(0),
            UploadSpeed = up.GetValueOrDefault(0),
            SessionDownload = trafficStats.SessionDown,
            SessionUpload = trafficStats.SessionUp,
            TodayDownload = trafficStats.TodayDown,
            TodayUpload = trafficStats.TodayUp,
            LinkType = _linkType,
            TrafficStats = trafficStats,
            UptimeHours = Environment.TickCount64 / 3_600_000.0,
            Status = new ReadingStatus
            {
                Cpu = cpu, Memory = memPct, Disk = disk, NetDown = down, NetUp = up,
                CpuTemp = temps.Cpu, GpuTemp = temps.Gpu, SsdTemp = temps.Ssd, Battery = batt,
                Gpu = d.HasFlag(SamplerDemand.Gpu) ? Reading<double>.Of(gpu) : Reading<double>.NotRequested,
            },
        };
        Volatile.Write(ref _lastSnapshot, snap);
        if (!_disposed) Snapshot?.Invoke(snap);
    }

    private readonly record struct Temps(Reading<double> Cpu, Reading<double> Gpu, Reading<double> Ssd)
    {
        public static readonly Temps NotRequested = new(Reading<double>.NotRequested, Reading<double>.NotRequested, Reading<double>.NotRequested);
    }

    // ---------- 温度数值（IOHID 温度传感器；随包 island-thermal 探针，无 root） ----------
    // macOS 27.2 实测：SMC/IOReport/PMU UserClient 全部关闭，但 IOHID 温度传感器通道可用
    // （macmon/Stats 同款）。采用常驻 --serve 模式：首次扫描缓存 SMC 浮点键，后续每轮仅
    // 经 stdin/stdout 问答（<2ms，~10 次内核调用），彻底消除每 3s fork/exec 与 2000+ SMC 键遍历。
    private TempsBox _tempsBox = new(Temps.NotRequested);
    private long _tempCheckedTick = long.MinValue / 2;
    private int _tempRunning;
    private string? _thermalProbePath;
    private string _tempError = "";
    // 收起态每 6s 才采一次温度，保持窗口必须大于采样周期（对齐 Windows 6.5s）
    private readonly ThermalHoldFilter _cpuHold = new(TimeSpan.FromSeconds(7.5));
    private readonly ThermalHoldFilter _gpuHold = new(TimeSpan.FromSeconds(7.5));
    private readonly ThermalHoldFilter _ssdHold = new(TimeSpan.FromSeconds(7.5));

    private string? QueryThermalDaemon(string probePath)
    {
        var r = Island.Core.Monitoring.ProcessRunner.Run(probePath, "", timeoutMs: 2500);
        return r.TimedOut ? null : r.Output.Trim();
    }

    /// <summary>
    /// 非阻塞温度缓存读取（&lt;1ms）：到节流间隔后在独立后台任务拉起 island-thermal，
    /// 绝不阻塞 1s Mach CPU/RAM/Net 主采样节拍。
    /// </summary>
    private Temps SampleTempsCached(double intervalSec = 3)
    {
        long nowTick = Environment.TickCount64;
        if (nowTick - Volatile.Read(ref _tempCheckedTick) >= (long)(intervalSec * 1000)
            && Interlocked.CompareExchange(ref _tempRunning, 1, 0) == 0)
        {
            Volatile.Write(ref _tempCheckedTick, nowTick);
            _ = Task.Run(() =>
            {
                try { RunThermalProbeOnce(); }
                finally { Volatile.Write(ref _tempRunning, 0); }
            });
        }
        return Volatile.Read(ref _tempsBox).Value;
    }

    private void RunThermalProbeOnce()
    {
        if (_disposed) return;
        try
        {
            if (_thermalProbePath is null)
            {
                _thermalProbePath = LocateThermalProbe();
                if (_thermalProbePath is null)
                {
                    _tempError = "温度探针缺失（island-thermal）";
                    Volatile.Write(ref _tempCheckedTick, Environment.TickCount64);
                    Volatile.Write(ref _tempsBox, new TempsBox(UnavailableTemps(_tempError)));
                    return;
                }
            }
            string line = QueryThermalDaemon(_thermalProbePath) ?? "";
            // 解析 "CPU=48.4 GPU=60.1 SSD=32.0"，并经过 7.5 秒短暂缺测保持防闪烁
            var nowUtc = DateTime.UtcNow;
            double? cpu = _cpuHold.Update(ParseTempField(line, "CPU="), nowUtc);
            double? gpu = _gpuHold.Update(ParseTempField(line, "GPU="), nowUtc);
            double? ssd = _ssdHold.Update(ParseTempField(line, "SSD="), nowUtc);
            if (cpu is not null || gpu is not null || ssd is not null)
            {
                Volatile.Write(ref _tempsBox, new TempsBox(new Temps(
                    cpu is { } c ? Reading<double>.Of(c) : Reading<double>.Unavailable("传感器无 CPU 读数"),
                    gpu is { } g ? Reading<double>.Of(g) : Reading<double>.Unavailable("传感器无 GPU 读数"),
                    ssd is { } s ? Reading<double>.Of(s) : Reading<double>.Unavailable("传感器无 SSD 读数"))));
                Volatile.Write(ref _tempCheckedTick, Environment.TickCount64);
            }
            else
            {
                _tempError = string.IsNullOrEmpty(line) ? "探针无输出" : "输出无法解析";
                Volatile.Write(ref _tempsBox, new TempsBox(UnavailableTemps(_tempError)));
            }
        }
        catch (Exception ex)
        {
            _tempError = ex.Message;
            Volatile.Write(ref _tempsBox, new TempsBox(UnavailableTemps(ex.Message)));
        }
    }

    private static Temps UnavailableTemps(string why) => new(
        Reading<double>.Unavailable(why), Reading<double>.Unavailable(why), Reading<double>.Unavailable(why));

    private static double? ParseTempField(string line, string key)
    {
        int i = line.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return null;
        i += key.Length;
        int end = i;
        while (end < line.Length && (char.IsDigit(line[end]) || line[end] == '.' || line[end] == '-')) end++;
        return end > i && double.TryParse(line.AsSpan(i, end - i),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
            out double v) ? v : null;
    }

    private static string? LocateThermalProbe()
    {
        // 探针随 publish 输出到应用目录（与 Island.Avalonia 可执行文件同级）
        string? baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrEmpty(baseDir))
        {
            string candidate = Path.Combine(baseDir, "island-thermal");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    // ---------- 热状态档位（NSProcessInfo.thermalState：官方公开 API，无 root） ----------
    // 温度数值在 macOS 无 root 不可读（SMC/IOReport/PMU UserClient/IOHID 全部实测关闭），
    // 但热压力档位是 Apple 官方暴露的降频信号 —— 对"该不该降负载"比绝对温度更直接。
    // 通过 Objective-C runtime 直接调 [[NSProcessInfo processInfo] thermalState]：
    // 无子进程、无 root、无私有 API。实测（macOS 27.2）返回 0=Nominal。
    // 注意 objc_msgSend 是可变参数函数，必须按返回类型分别声明 P/Invoke 签名。
    private string _thermalState = "";
    private long _thermalCheckedTick = long.MinValue / 2;

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_getClass")]
    private static extern IntPtr ObjcGetClass(string name);
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName")]
    private static extern IntPtr SelRegisterName(string name);
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr ObjcMsgPtr(IntPtr receiver, IntPtr selector);
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern long ObjcMsgLong(IntPtr receiver, IntPtr selector);

    private string SampleThermalState()
    {
        long nowTick = Environment.TickCount64;
        if (nowTick - _thermalCheckedTick < 15_000) return _thermalState;
        _thermalCheckedTick = nowTick;
        try
        {
            var cls = ObjcGetClass("NSProcessInfo");
            if (cls == IntPtr.Zero) return _thermalState;
            var procInfo = ObjcMsgPtr(cls, SelRegisterName("processInfo"));
            if (procInfo == IntPtr.Zero) return _thermalState;
            long state = ObjcMsgLong(procInfo, SelRegisterName("thermalState"));
            _thermalState = state switch
            {
                0 => "正常", 1 => "偏高", 2 => "较高", 3 => "过高",
                _ => "",
            };
        }
        catch { /* 非 macOS 或 runtime 不可用：保持空串，UI 显示 "--" */ }
        return _thermalState;
    }

    // ---------- CPU 频率：sysctlbyname("hw.cpufrequency")（无子进程；Apple Silicon 常读不到→隐藏） ----------
    private double _cpuFreqGHz;
    private long _freqCheckedTick = long.MinValue / 2;

    [DllImport("libSystem.dylib", EntryPoint = "sysctlbyname")]
    private static extern int SysctlByName([MarshalAs(UnmanagedType.LPUTF8Str)] string name, IntPtr oldp, ref nuint oldlenp, IntPtr newp, nuint newlen);

    private double SampleCpuFreq()
    {
        long nowTick = Environment.TickCount64;
        if (nowTick - _freqCheckedTick < 10_000) return _cpuFreqGHz;
        _freqCheckedTick = nowTick;
        try
        {
            IntPtr buf = Marshal.AllocHGlobal(8);
            try
            {
                Marshal.WriteInt64(buf, 0);
                nuint len = 8;
                if (SysctlByName("hw.cpufrequency", buf, ref len, IntPtr.Zero, 0) == 0)
                {
                    long hz = Marshal.ReadInt64(buf);
                    if (hz > 1_000_000_000L) _cpuFreqGHz = hz / 1e9;
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { /* 读不到就保持 0，画布自动隐藏频率位 */ }
        return _cpuFreqGHz;
    }

    // ---------- GPU：ioreg AGXAccelerator PerformanceStatistics（后台异步节流，主循环 <1ms 读缓存） ----------
    private long _gpuCheckedTick = long.MinValue / 2;
    private int _gpuRunning;
    private GpuSampleCache _gpuCache = new(0, null);

    private (double usage, double? memGB) SampleGpuIoregCached(double intervalSec = 2)
    {
        long nowTick = Environment.TickCount64;
        if (nowTick - Volatile.Read(ref _gpuCheckedTick) >= (long)(intervalSec * 1000)
            && Interlocked.CompareExchange(ref _gpuRunning, 1, 0) == 0)
        {
            Volatile.Write(ref _gpuCheckedTick, nowTick);
            _ = Task.Run(() =>
            {
                try { RunGpuIoregOnce(); }
                finally { Volatile.Write(ref _gpuRunning, 0); }
            });
        }
        var c = Volatile.Read(ref _gpuCache);
        return (c.Usage, c.MemGB);
    }

    private void RunGpuIoregOnce()
    {
        if (_disposed) return;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("ioreg", "-r -c AGXAccelerator -l")
            {
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return;
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();   // 排空 stderr，防管道阻塞
            bool exited = p.WaitForExit(2000);
            if (!exited)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                p.WaitForExit(500);
            }
            string output = outTask.Wait(1000) ? outTask.Result : "";
            errTask.Wait(100);
            long? util = FindIoregNumber(output, "Device Utilization %");
            long? alloc = FindIoregNumber(output, "Alloc system memory");
            long? inUse = FindIoregNumber(output, "In use system memory");
            bool any = util is not null || alloc is not null || inUse is not null;
            if (any)
            {
                var prev = Volatile.Read(ref _gpuCache);
                double usage = util is { } u ? u : prev.Usage;
                double? memGb = inUse is { } used ? used / 1073741824.0
                    : alloc is { } a ? a / 1073741824.0
                    : prev.MemGB;
                Volatile.Write(ref _gpuCache, new GpuSampleCache(usage, memGb));
            }
        }
        catch { /* ioreg 不可用（非 Apple Silicon / 权限变化）：保留上次 */ }
    }

    /// <summary>从 ioreg 的 PerformanceStatistics 文本里取 "key"=value（取第一次出现）。</summary>
    private static long? FindIoregNumber(string hay, string key)
    {
        int i = hay.IndexOf($"\"{key}\"=", StringComparison.Ordinal);
        if (i < 0) return null;
        int start = i + key.Length + 3;
        int end = start;
        while (end < hay.Length && (char.IsDigit(hay[end]))) end++;
        return end > start && long.TryParse(hay[start..end], out long v) ? v : null;
    }

    // ---------- 高占用进程（TotalProcessorTime 差分，跨平台 .NET API，3 秒一采） ----------
    private long _procCheckedTick;
    // 进程身份：PID 会被系统复用，差分时必须校验"还是不是同一个进程"
    //（主工程 SystemMonitor.IsSameProcess 同款：进程名 + 启动时间 —— 2026-11-23 复审 N-4 对齐）
    private Dictionary<int, (string Name, TimeSpan Cpu, DateTime Start)> _procPrev = new();
    private TopProcess[] _topProcesses = Array.Empty<TopProcess>();

    private TopProcess[] _topProcessesByMem = Array.Empty<TopProcess>();

    private readonly HashSet<int> _inaccessiblePids = new();

    private void SampleTopProcesses()
    {
        long nowTick = Environment.TickCount64;
        bool first = _procCheckedTick == 0;
        if (!first && nowTick - _procCheckedTick < 3_000) return;
        double wall = first ? 0 : (nowTick - _procCheckedTick) / 1000.0;
        _procCheckedTick = nowTick;

        var prev = _procPrev;
        var next = new Dictionary<int, (string, TimeSpan, DateTime)>(256);
        var tops = new List<(TopProcess Item, int Pid)>(64);
        var byMem = new List<(TopProcess Item, int Pid)>(256);
        var pidMap = new Dictionary<int, System.Diagnostics.Process>(256);
        var activePids = new HashSet<int>(256);
        int coresN = Math.Max(1, Environment.ProcessorCount);

        try
        {
            foreach (var proc in System.Diagnostics.Process.GetProcesses())
            {
                int pid = proc.Id;
                pidMap[pid] = proc;
                activePids.Add(pid);
                if (_inaccessiblePids.Contains(pid)) continue;
                try
                {
                    string name = proc.ProcessName;
                    if (name is "Idle" or "System" or "kernel_task" or "launchd") continue;
                    long ws;
                    try { ws = proc.WorkingSet64; }
                    catch
                    {
                        _inaccessiblePids.Add(pid);
                        continue;
                    }
                    DateTime start = DateTime.MinValue;
                    try { start = proc.StartTime; } catch { }
                    double pct = 0;
                    try
                    {
                        var cpu = proc.TotalProcessorTime;
                        next[pid] = (name, cpu, start);
                        if (wall > 0.5 && prev.TryGetValue(pid, out var old) && IsSameProcess(old, name, start))
                        {
                            pct = Math.Clamp((cpu - old.Cpu).TotalSeconds / wall / coresN * 100, 0, 100);
                            if (pct >= 0.01)
                            {
                                tops.Add((new TopProcess { Name = name, CpuPercent = pct, MemoryMB = ws / 1048576.0 }, pid));
                            }
                        }
                    }
                    catch { /* 无权限读 CPU 时间：仍允许参与内存榜 */ }

                    if (ws > 0)
                        byMem.Add((new TopProcess { Name = name, CpuPercent = pct, MemoryMB = ws / 1048576.0 }, pid));
                }
                catch { /* 进程已退出 */ }
            }

            _procPrev = next;
            // 每轮按当前活跃 PID 集合裁剪，立即回收已退出进程并防止 PID 复用误拉黑
            _inaccessiblePids.IntersectWith(activePids);

            // 先按指标降序排序再去重（确保同名多进程保留占用最高的那条），最后仅对前 5 名取 ExePath 图标路径
            TopProcess[] DedupWithIcons(IEnumerable<(TopProcess Item, int Pid)> src, Func<TopProcess, double> key)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var winners = new List<TopProcess>(5);
                foreach (var (item, pid) in src.OrderByDescending(x => key(x.Item)))
                {
                    if (!seen.Add(item.Name)) continue;
                    string exe = "";
                    if (pidMap.TryGetValue(pid, out var p))
                    {
                        try { exe = p.MainModule?.FileName ?? ""; } catch { }
                    }
                    winners.Add(exe.Length > 0 ? item with { ExePath = exe } : item);
                    if (winners.Count >= 5) break;
                }
                return winners.ToArray();
            }

            _topProcesses = tops.Count > 0 ? DedupWithIcons(tops, t => t.CpuPercent) : Array.Empty<TopProcess>();
            _topProcessesByMem = byMem.Count > 0 ? DedupWithIcons(byMem, t => t.MemoryMB) : Array.Empty<TopProcess>();
        }
        finally
        {
            foreach (var p in pidMap.Values) p.Dispose();
        }
    }

    /// <summary>
    /// PID 会被系统复用：同一个 PID 前后可能是两个毫不相干的进程，
    /// 不校验身份就做差分会把"新进程的累计 CPU"当成"本轮增量"算出假峰值。
    /// 身份 = 进程名 + 启动时间（取不到启动时间时退化为只看进程名）。
    /// </summary>
    private static bool IsSameProcess((string Name, TimeSpan Cpu, DateTime Start) old, string name, DateTime start)
    {
        if (!old.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return false;
        if (old.Start == DateTime.MinValue || start == DateTime.MinValue) return true;
        return old.Start == start;
    }

    // ---------- 电池：IOKit IOPSCopyPowerSourcesInfo（30 秒一采；台式 Mac 无电池给 null） ----------
    private long _battCheckedTick = long.MinValue / 2;
    private Reading<double> _batt = Reading<double>.NotRequested;
    private bool _battCharging;
    /// <summary>接着外部电源（与「正在充电」是两回事：满电/优化充电暂停时仍为 true）。供低电告警判定。</summary>
    private bool _battOnExternalPower = true;

    private Reading<double> SampleBattery()
    {
        long nowTick = Environment.TickCount64;
        if (nowTick - _battCheckedTick >= 30_000)
        {
            _battCheckedTick = nowTick;
            try
            {
                var (pct, charging, onExternal) = ReadBatteryIOKit();
                _battCharging = charging;
                _battOnExternalPower = onExternal;
                // null = 这台机器没有内置电池（台式 Mac），不是错误
                _batt = pct is { } p ? Reading<double>.Of(p) : Reading<double>.Unavailable("无内置电池");
            }
            catch (Exception ex) { _batt = Reading<double>.Unavailable(ex.Message); }
        }
        return _batt;
    }

    /// <summary>
    /// 判断电池是否处于外部供电状态（IOKit <c>Power Source State</c> 为 <c>"AC Power"</c> 或正在充电）。
    /// 抽取为纯函数供自测与单测直接验证。
    /// </summary>
    internal static bool IsExternalPowerState(bool charging, string? powerSourceState)
        => charging || string.Equals(powerSourceState, "AC Power", StringComparison.Ordinal);

    /// <summary>
    /// 读内置电池。返回 (电量%, 是否正在充电, 是否接着外部电源)。
    /// 后两者语义不同：接电源但满电/优化充电暂停时 charging=false、onExternalPower=true。
    /// 低电告警必须看 onExternalPower——否则接着电源的机器也会被当成放电中（2026-12-08 实测踩到）。
    /// </summary>
    private static (double? pct, bool charging, bool onExternalPower) ReadBatteryIOKit()
    {
        IntPtr blob = IOPSCopyPowerSourcesInfo();
        if (blob == IntPtr.Zero) return (null, false, true);
        IntPtr list = IntPtr.Zero;
        try
        {
            list = IOPSCopyPowerSourcesList(blob);
            if (list == IntPtr.Zero) return (null, false, true);
            nint n = CFArrayGetCount(list);
            for (nint i = 0; i < n; i++)
            {
                IntPtr ps = CFArrayGetValueAtIndex(list, i);
                if (ps == IntPtr.Zero) continue;
                IntPtr desc = IOPSGetPowerSourceDescription(blob, ps);
                if (desc == IntPtr.Zero) continue;
                if (CfString(CfDictGet(desc, "Type")) != "InternalBattery") continue;
                long cur = CfNumber(CfDictGet(desc, "Current Capacity"));
                long max = CfNumber(CfDictGet(desc, "Max Capacity"));
                bool charging = CfBool(CfDictGet(desc, "Is Charging"));
                string? powerSourceState = CfString(CfDictGet(desc, "Power Source State"));
                // 优先读取标准 IOKit Power Source State ("AC Power")，并保留旧字段兜底
                bool onExternal = IsExternalPowerState(charging, powerSourceState)
                               || CfBool(CfDictGet(desc, "External Connected"))
                               || CfBool(CfDictGet(desc, "ExternalChargeCapable"));
                if (max <= 0) return (null, false, onExternal);
                return (Math.Clamp(cur * 100.0 / max, 0, 100), charging, onExternal);
            }
            // 无内置电池（台式 Mac）：视为接电源，绝不触发低电告警
            return (null, false, true);
        }
        finally
        {
            if (list != IntPtr.Zero) CFRelease(list);
            CFRelease(blob);
        }
    }

    private static IntPtr CfDictGet(IntPtr dict, string key)
    {
        IntPtr k = CFStringCreateWithCString(IntPtr.Zero, key, 0x08000100);
        try { return dict == IntPtr.Zero || k == IntPtr.Zero ? IntPtr.Zero : CFDictionaryGetValue(dict, k); }
        finally { if (k != IntPtr.Zero) CFRelease(k); }
    }

    private static long CfNumber(IntPtr num)
        => num != IntPtr.Zero && CFNumberGetValue(num, 4 /*kCFNumberSInt64Type*/, out long v) ? v : 0;

    private static bool CfBool(IntPtr b) => b != IntPtr.Zero && CFBooleanGetValue(b);

    private static string? CfString(IntPtr s)
    {
        if (s == IntPtr.Zero) return null;
        var buf = new byte[256];
        if (!CFStringGetCString(s, buf, buf.Length, 0x08000100)) return null;
        int nul = Array.IndexOf(buf, (byte)0);
        return System.Text.Encoding.UTF8.GetString(buf, 0, nul >= 0 ? nul : buf.Length);
    }

    [DllImport("/System/Library/Frameworks/IOKit.framework/IOKit")]
    private static extern IntPtr IOPSCopyPowerSourcesInfo();
    [DllImport("/System/Library/Frameworks/IOKit.framework/IOKit")]
    private static extern IntPtr IOPSCopyPowerSourcesList(IntPtr blob);
    [DllImport("/System/Library/Frameworks/IOKit.framework/IOKit")]
    private static extern IntPtr IOPSGetPowerSourceDescription(IntPtr blob, IntPtr ps);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern nint CFArrayGetCount(IntPtr array);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, nint idx);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFDictionaryGetValue(IntPtr dict, IntPtr key);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFStringCreateWithCString(IntPtr alloc, [MarshalAs(UnmanagedType.LPUTF8Str)] string cStr, uint encoding);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFStringGetCString(IntPtr str, byte[] buffer, nint bufferSize, uint encoding);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFNumberGetValue(IntPtr number, nint theType, out long valuePtr);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFBooleanGetValue(IntPtr boolean);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr cf);

    // 缓存 mach_host_self() 句柄、页大小与总内存字节数：避免每秒重复 sysctl 与非托管堆分配
    private static readonly uint HostPort = mach_host_self();
    private static readonly uint CachedPageSize = InitPageSize();
    private static readonly ulong CachedMemSize = InitMemSize();
    private static uint InitPageSize()
    {
        try { return host_page_size(HostPort, out uint ps) == 0 && ps > 0 ? ps : 16384u; }
        catch { return 16384u; }
    }
    private static ulong InitMemSize()
    {
        try
        {
            IntPtr len = (IntPtr)8;
            return sysctlbyname("hw.memsize", out ulong m, ref len, IntPtr.Zero, (IntPtr)0) == 0 ? m : 0;
        }
        catch { return 0; }
    }

    // ---------- CPU：host_statistics(HOST_CPU_LOAD_INFO=3)，4×u32（stackalloc 零堆分配） ----------
    private unsafe Reading<double> SampleCpu()
    {
        try
        {
            uint* buf = stackalloc uint[4];
            int count = 4;   // HOST_CPU_LOAD_INFO_COUNT
            int kr = host_statistics(HostPort, 3, (IntPtr)buf, ref count);
            if (kr != 0) return Reading<double>.Unavailable($"host_statistics 失败（kr={kr}）");
            uint user = buf[0];
            uint system = buf[1];
            uint idle = buf[2];
            uint nice = buf[3];
            if (!_cpuInit)
            {
                _lastCpuUser = user; _lastCpuSystem = system; _lastCpuIdle = idle; _lastCpuNice = nice;
                _cpuInit = true;
                return Reading<double>.Unavailable("首个采样周期");
            }
            // 无符号 32 位自然回绕差分：避免长运行后计数器溢出导致负值
            ulong dUser = unchecked(user - _lastCpuUser);
            ulong dSys = unchecked(system - _lastCpuSystem);
            ulong dIdle = unchecked(idle - _lastCpuIdle);
            ulong dNice = unchecked(nice - _lastCpuNice);
            _lastCpuUser = user; _lastCpuSystem = system; _lastCpuIdle = idle; _lastCpuNice = nice;
            ulong total = dUser + dSys + dIdle + dNice;
            if (total == 0) return Reading<double>.Unavailable("计数器无变化");
            return Reading<double>.Of(Math.Clamp((total - dIdle) * 100.0 / total, 0, 100));
        }
        catch (Exception ex) { return Reading<double>.Unavailable(ex.Message); }
    }

    // ---------- 内存：HOST_VM_INFO64=4（vm_statistics64_data_t，stackalloc 零堆分配） ----------
    private unsafe (Reading<double> pct, double used, double total) SampleMemory()
    {
        try
        {
            uint* buf = stackalloc uint[64];
            int count = 64;   // 256 / 4：足够覆盖 160 字节的 vm_statistics64_data_t
            int kr = host_statistics64(HostPort, 4, (IntPtr)buf, ref count);
            if (kr != 0) return (Reading<double>.Unavailable($"host_statistics64 失败（kr={kr}）"), 0, 0);
            uint pageSize = CachedPageSize;
            ulong active = buf[1];      // active_count (offset 4)
            ulong wire = buf[3];        // wire_count (offset 12)
            ulong compressed = buf[32]; // compressor_page_count (offset 128，对齐活动监视器压缩内存口径)
            double usedGb = (active + wire + compressed) * (double)pageSize / 1073741824.0;

            ulong memsize = CachedMemSize;
            double totalGb = memsize / 1073741824.0;
            if (totalGb <= 0) return (Reading<double>.Unavailable("hw.memsize 读取失败"), usedGb, 0);
            double pct = Math.Clamp(usedGb / totalGb * 100, 0, 100);
            return (Reading<double>.Of(pct), usedGb, totalGb);
        }
        catch (Exception ex) { return (Reading<double>.Unavailable(ex.Message), 0, 0); }
    }

    // ---------- 网速与物理网卡分项：.NET NetworkInterface 差分（与 Windows 版同口径） ----------
    private (Reading<double> down, Reading<double> up) ReadNetwork()
    {
        long deltaIn = 0, deltaOut = 0;
        string detectedLink = "";
        _nicCurrent.Clear();
        _adapterDeltasBuf.Clear();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                string n = nic.Name;
                if (n.StartsWith("utun", StringComparison.OrdinalIgnoreCase)
                    || n.StartsWith("llw", StringComparison.OrdinalIgnoreCase)
                    || n.StartsWith("awdl", StringComparison.OrdinalIgnoreCase)
                    || n.StartsWith("bridge", StringComparison.OrdinalIgnoreCase)
                    || n.StartsWith("gif", StringComparison.OrdinalIgnoreCase)
                    || n.StartsWith("stf", StringComparison.OrdinalIgnoreCase)
                    || n.StartsWith("anpi", StringComparison.OrdinalIgnoreCase)
                    || n.StartsWith("ap", StringComparison.OrdinalIgnoreCase)
                    || n.StartsWith("lo", StringComparison.OrdinalIgnoreCase)) continue;

                var stats = nic.GetIPStatistics();
                string kind = ClassifyMacAdapterKind(nic);
                if (kind == "wifi") detectedLink = "wifi";
                else if (detectedLink.Length == 0 && kind == "ethernet") detectedLink = "ethernet";

                _nicCurrent[nic.Id] = (stats.BytesReceived, stats.BytesSent);
                long dIn = 0, dOut = 0;
                if (_nicPrev.TryGetValue(nic.Id, out var prev))
                {
                    if (stats.BytesReceived > prev.In) dIn = stats.BytesReceived - prev.In;
                    if (stats.BytesSent > prev.Out) dOut = stats.BytesSent - prev.Out;
                }
                deltaIn += dIn;
                deltaOut += dOut;
                _adapterDeltasBuf.Add(new AdapterTrafficDelta(nic.Id, nic.Name, kind, true, dIn, dOut));
            }
        }
        catch (Exception ex)
        {
            return (Reading<double>.Unavailable(ex.Message), Reading<double>.Unavailable(ex.Message));
        }

        _linkType = detectedLink;
        _nicPrev.Clear();
        foreach (var kv in _nicCurrent) _nicPrev[kv.Key] = kv.Value;

        long nowTick = Environment.TickCount64;
        if (!_netInit)
        {
            _lastNetTick = nowTick;
            _netInit = true;
            return (Reading<double>.Unavailable("首个采样周期"), Reading<double>.Unavailable("首个采样周期"));
        }

        double sec = (nowTick - _lastNetTick) / 1000.0;
        _lastNetTick = nowTick;
        if (sec <= 0.05 || sec > 30.0)
        {
            _smoothDown = _smoothUp = 0;
            return (Reading<double>.Unavailable("时间间隔无效"), Reading<double>.Unavailable("时间间隔无效"));
        }

        double rawDown = deltaIn / sec, rawUp = deltaOut / sec;
        _smoothDown = _smoothDown * 0.6 + rawDown * 0.4;
        _smoothUp = _smoothUp * 0.6 + rawUp * 0.4;
        _trafficLedger.Record(deltaIn, deltaOut, _smoothDown, _smoothUp, _adapterDeltasBuf);
        return (Reading<double>.Of(_smoothDown), Reading<double>.Of(_smoothUp));
    }

    private static string ClassifyMacAdapterKind(NetworkInterface nic)
    {
        if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
            || nic.Description.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase)
            || nic.Description.Contains("AirPort", StringComparison.OrdinalIgnoreCase))
            return "wifi";
        if (nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet
            or NetworkInterfaceType.GigabitEthernet
            or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.FastEthernetFx
            or NetworkInterfaceType.Ethernet3Megabit)
            return "ethernet";
        return "other";
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, (string Name, DateTime Start, string Path)> _macExePathCache = new();

    /// <summary>按需应用流量榜（独立后台线程 3 秒节流运行 nettop，绝不阻塞 1s Mach 主循环）。</summary>
    private void TriggerNettopAppsAsync()
    {
        long nowTick = Environment.TickCount64;
        long prevTick = Volatile.Read(ref _nettopCheckedTick);
        if (prevTick != 0 && nowTick - prevTick < 3_000) return;
        if (Interlocked.CompareExchange(ref _nettopRunning, 1, 0) != 0) return;
        double elapsedSec = prevTick == 0 ? 0 : (nowTick - prevTick) / 1000.0;
        Volatile.Write(ref _nettopCheckedTick, nowTick);

        _ = Task.Run(() =>
        {
            try
            {
                if (_disposed) return;
                var r = ProcessRunner.Run("nettop", "-P -x -L 1 -J bytes_in,bytes_out", timeoutMs: 2500);
                if (!_disposed && !r.TimedOut && !string.IsNullOrWhiteSpace(r.Output))
                    _nettopTracker.Update(r.Output, elapsedSec, ResolveMacExePath);
            }
            catch
            {
                // nettop 不可用或超时：保留上次快照，不阻断其它监控采样
            }
            finally
            {
                Volatile.Write(ref _nettopRunning, 0);
            }
        });
    }

    private string ResolveMacExePath(int pid)
    {
        if (pid <= 0) return "";
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            string name = p.ProcessName;
            DateTime start = DateTime.MinValue;
            try { start = p.StartTime; } catch { }

            if (_macExePathCache.TryGetValue(pid, out var cached)
                && string.Equals(cached.Name, name, StringComparison.OrdinalIgnoreCase)
                && (cached.Start == DateTime.MinValue || start == DateTime.MinValue || cached.Start == start))
            {
                return cached.Path;
            }

            if (_macExePathCache.Count > 512) _macExePathCache.Clear();
            string path = "";
            try { path = p.MainModule?.FileName ?? ""; } catch { }
            _macExePathCache[pid] = (name, start, path);
            return path;
        }
        catch
        {
            _macExePathCache.TryRemove(pid, out _);
            return "";
        }
    }

    // ---------- libSystem P/Invoke ----------
    [DllImport("libSystem.dylib")] private static extern uint mach_host_self();
    [DllImport("libSystem.dylib")] private static extern int host_statistics64(uint host, int flavor, IntPtr info, ref int count);
    [DllImport("libSystem.dylib")] private static extern int host_statistics(uint host, int flavor, IntPtr info, ref int count);

    private long _diskCheckedTick = long.MinValue / 2;
    private Reading<double> _disk = Reading<double>.NotRequested;
    private double _driveUsedGB, _driveTotalGB;

    /// <summary>根卷用量百分比与容量（GB）；30 秒一采，兼容 arm64 / x64。</summary>
    private Reading<double> SampleDisk()
    {
        long nowTick = Environment.TickCount64;
        if (nowTick - _diskCheckedTick < 30_000) return _disk;
        _diskCheckedTick = nowTick;
        try
        {
            string mount = Directory.Exists("/System/Volumes/Data") ? "/System/Volumes/Data" : "/";
            var di = new DriveInfo(mount);
            long totalBytes = di.TotalSize;
            long freeBytes = di.TotalFreeSpace;
            if (totalBytes <= 0) { _disk = Reading<double>.Unavailable("磁盘容量返回 0"); return _disk; }
            long usedBytes = totalBytes >= freeBytes ? totalBytes - freeBytes : 0;
            _driveTotalGB = totalBytes / 1073741824.0;
            _driveUsedGB = usedBytes / 1073741824.0;
            _disk = Reading<double>.Of(Math.Clamp(usedBytes * 100.0 / totalBytes, 0, 100));
        }
        catch (Exception ex) { _disk = Reading<double>.Unavailable(ex.Message); }
        return _disk;
    }
    [DllImport("libSystem.dylib")] private static extern int host_page_size(uint host, out uint pageSize);
    [DllImport("libSystem.dylib")] private static extern int sysctlbyname([MarshalAs(UnmanagedType.LPUTF8Str)] string name, out ulong oldp, ref IntPtr oldlenp, IntPtr newp, IntPtr newlen);
}
