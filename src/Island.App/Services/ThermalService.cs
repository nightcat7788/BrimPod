using System;
using System.Collections.Generic;
using System.Linq;
using Island.Core.Monitoring;
using LibreHardwareMonitor.Hardware;

namespace Island.App.Services;

/// <summary>一次温度/风扇/功耗/真实硬件频率与电压快照（参考 LiteMonitor SensorMap）。</summary>
public sealed record ThermalSnapshot
{
    public double? CpuTemp { get; init; }
    public double? GpuTemp { get; init; }
    public double? SsdTemp { get; init; }     // SSD 温度（LHM 存储传感器，读不到为 null）
    public double? MotherboardTemp { get; init; }
    public double? CpuPower { get; init; }
    public double? PlatformPower { get; init; }
    public double? GpuPower { get; init; }
    public double? CpuClockGHz { get; init; } // LHM 真实核心主频（优先于 PDH 估算频率）
    public double? CpuVoltage { get; init; }  // CPU 核心电压 V
    public double? GpuFanRpm { get; init; }
    public double? CpuFanRpm { get; init; }
    public double? GpuLoad { get; init; }     // LHM GPU 负载兜底（D3D / GPU Core）
    /// <summary>显存（GPU 专用/共享，GB，LHM SmallData 传感器）。</summary>
    public double? GpuMemoryUsedGB { get; init; }
    public double? GpuMemoryTotalGB { get; init; }
    /// <summary>GPU 核心频率 MHz。</summary>
    public double? GpuCoreClockMHz { get; init; }
    /// <summary>探测到的硬件名称摘要（供设置中心诊断显示）。</summary>
    public string CpuHardwareName { get; init; } = "";
    public string GpuHardwareName { get; init; } = "";
    public string MotherboardHardwareName { get; init; } = "";
    public string StorageHardwareName { get; init; } = "";
    public DateTime UpdatedAt { get; init; } = DateTime.Now;
}

/// <summary>
/// 温度/风扇/功耗：LibreHardwareMonitorLib（库引用，非驱动模式）。
/// - GPU（NVML/ADL 用户态）与主板 SuperIO 部分机器无需管理员即可读
/// - CPU MSR 温度需要 PawnIO/管理员，读不到时如实给 null，UI 显示 "--"，绝不伪造
/// 采样节流：仅当有消费者（展开面板或开启显示）时才每 2s 更新一次。
/// </summary>
public sealed class ThermalService : IDisposable
{
    private Computer? _computer;
    private readonly object _gate = new();
    private readonly object _stateGate = new();
    private static HardwareProbeGuard? _probeGuard;
    private static readonly object _storageProbeGate = new();
    private static readonly HashSet<string> VerifiedStorageProbes = new(StringComparer.OrdinalIgnoreCase);
    private static (string Path, int PropId)? _workingStorageIoctl;
    private static HardwareProbeGuard GetProbeGuard()
        => System.Threading.LazyInitializer.EnsureInitialized(ref _probeGuard, static () => new HardwareProbeGuard());
    private ThermalSnapshot _last = new();
    private System.Threading.Timer? _timer;
    private bool _wanted;
    private volatile bool _highFreq;
    private long _lastSampleTick;
    private bool _disposed;
    private double? _cachedMbTemp;
    private double? _cachedCpuFan;
    private readonly HashSet<IHardware> _sleepingSecondaryGpus = new();
    private static readonly bool IsProcessElevated = App.IsElevated();

    private static readonly string[] CpuTempNames = { "Core (Tctl/Tdie)", "Tctl/Tdie", "Tctl", "Tdie", "CPU Die", "CPU Package", "Core Average", "Package", "Core Max", "P-Core", "CCD1" };
    private static readonly string[] CpuPowerNames = { "CPU Package", "Package", "Core + SoC", "Cores" };
    private static readonly string[] CpuPlatformPowerNames = { "CPU Platform", "Platform" };
    private static readonly string[] CpuCoreVoltNames = { "CPU Core", "Vcore", "Core (SVI" };
    private static readonly string[] GpuTempNames = { "GPU Core", "GPU Hot Spot", "GPU VR", "GPU" };
    private static readonly string[] GpuPowerNames = { "GPU Package", "GPU Chip Power", "GPU Core", "GPU Power" };
    private static readonly string[] GpuMemUsedNames = { "GPU Memory Used", "D3D Dedicated Memory Used", "D3D Shared Memory Used" };
    private static readonly string[] GpuMemTotalNames = { "GPU Memory Total", "D3D Dedicated Memory Total", "D3D Shared Memory Total" };
    private static readonly string[] GpuClockNames = { "GPU Core" };
    private static readonly string[] GpuLoadNames = { "GPU Core", "D3D 3D" };
    private static readonly string[] SsdTempNames = { "Composite Temperature", "Temperature", "Drive Temperature", "NAND", "Temperature 1" };
    private static readonly string[] MbFanNames = { "CPU", "CPU #1", "Fan #1" };

    public event Action<ThermalSnapshot>? Updated;
    public ThermalSnapshot Current => _last;

    /// <summary>展开面板时启用全频采样（2s + 主板 SuperIO）；收起态自动降频至 5s 且跳过主板 LPC 轮询以降低 CPU 占用。</summary>
    public void SetHighFrequency(bool highFreq)
    {
        lock (_stateGate)
        {
            if (_highFreq == highFreq) return;
            _highFreq = highFreq;
            if (_timer is not null && _wanted && !_disposed)
            {
                int period = highFreq ? 2000 : 5000;
                _timer.Change(highFreq ? 0 : period, period);
            }
        }
    }

    /// <summary>生成已识别硬件与实时温度诊断摘要（供设置中心实时核验）。</summary>
    public string GetHardwareSummary()
    {
        var s = _last;
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(s.CpuHardwareName))
        {
            string extra = s.CpuTemp is { } ct
                ? (s.CpuClockGHz is { } ck ? $"{ct:F1}°C · {ck:F2}GHz" : $"{ct:F1}°C")
                : (s.CpuClockGHz is { } ck2 ? $"{ck2:F2}GHz" : "");
            parts.Add(extra.Length > 0 ? $"{s.CpuHardwareName} ({extra})" : s.CpuHardwareName);
        }
        if (!string.IsNullOrWhiteSpace(s.GpuHardwareName))
        {
            string extra = s.GpuTemp is { } gt
                ? (s.GpuMemoryTotalGB is { } vt && vt > 0.5 ? $"{gt:F0}°C · {vt:F0}GB" : $"{gt:F0}°C")
                : "";
            parts.Add(extra.Length > 0 ? $"{s.GpuHardwareName} ({extra})" : s.GpuHardwareName);
        }
        if (!string.IsNullOrWhiteSpace(s.MotherboardHardwareName))
            parts.Add(s.MotherboardTemp is { } mt ? $"{s.MotherboardHardwareName} ({mt:F0}°C)" : s.MotherboardHardwareName);
        if (!string.IsNullOrWhiteSpace(s.StorageHardwareName))
            parts.Add(s.SsdTemp is { } st ? $"{s.StorageHardwareName} ({st:F0}°C)" : s.StorageHardwareName);
        else if (s.SsdTemp is { } stOnly)
            parts.Add($"NVMe SSD ({stOnly:F0}°C)");
        return parts.Count > 0 ? "已识别硬件：" + string.Join(" · ", parts) : "等待首次硬件传感器采样…";
    }

    /// <summary>
    /// 睡眠/休眠唤醒恢复（参考 LiteMonitor #277/#512/#555）：
    /// 唤醒后显卡/主板/PawnIO 句柄可能失效导致温度冻结或归零，延迟 2 秒重建 LHM Computer 并重新预热。
    /// </summary>
    public void NotifySystemResume()
    {
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try { await System.Threading.Tasks.Task.Delay(2000).ConfigureAwait(false); } catch { return; }
            lock (_gate)
            {
                bool shouldRun;
                lock (_stateGate) { shouldRun = !_disposed && _wanted; if (_disposed) return; }
                try { _computer?.Close(); } catch { }
                _computer = null;
                _sleepingSecondaryGpus.Clear();
                _cachedSsdTemp = null;
                _cpuHold.Reset();
                _gpuHold.Reset();
                _ssdHold.Reset();
                _mbHold.Reset();
                _sampleCount = 0;
                if (shouldRun && EnsureComputerOpenLocked()) SampleCore();
            }
        });
    }

    /// <summary>UI 声明需要温度数据（快速非阻塞，Computer.Open 全部在后台采样线程执行，绝不卡 UI 线程）。</summary>
    public void SetWanted(bool wanted)
    {
        lock (_stateGate)
        {
            if (_disposed || _wanted == wanted) return;
            _wanted = wanted;
            if (wanted)
            {
                _idleCloseTimer?.Dispose();
                _idleCloseTimer = null;
                int period = _highFreq ? 2000 : 5000;
                long elapsed = _lastSampleTick == 0 ? period : Environment.TickCount64 - _lastSampleTick;
                int due = elapsed >= period ? 0 : (int)(period - elapsed);
                _timer ??= new System.Threading.Timer(_ => Sample(), null, due, period);
            }
            else
            {
                _timer?.Dispose();
                _timer = null;
                // 持续不需要温度（pet/clock 等视图）超过 5 分钟：关掉 LHM Computer 释放传感器对象与驱动句柄，
                // 下次需要时再打开（Open 约 1–3 秒，在后台采样线程里做，不卡 UI）
                _idleCloseTimer?.Dispose();
                _idleCloseTimer = new System.Threading.Timer(_ => CloseIfIdle(), null, IdleCloseMs, System.Threading.Timeout.Infinite);
            }
        }
    }

    private System.Threading.Timer? _idleCloseTimer;
    private const int IdleCloseMs = 5 * 60 * 1000;

    private void CloseIfIdle()
    {
        // 锁顺序与 Sample 一致：先 _gate 再 _stateGate
        lock (_gate)
        {
            lock (_stateGate)
            {
                if (_wanted || _disposed) return;
                _idleCloseTimer?.Dispose();
                _idleCloseTimer = null;
            }
            if (_computer is null) return;
            try { _computer.Close(); } catch { }
            _computer = null;
            _sleepingSecondaryGpus.Clear();
        }
    }

    private bool EnsureComputerOpenLocked()
    {
        if (_computer is not null) return true;
        try
        {
            _computer = new Computer
            {
                IsCpuEnabled = true,
                IsGpuEnabled = true,
                IsMemoryEnabled = false,
                IsMotherboardEnabled = true,
                IsStorageEnabled = true,
                IsControllerEnabled = false,
                IsNetworkEnabled = false,
                IsPsuEnabled = false,
            };
            _computer.Open();
            // 参考 LiteMonitor HardwareMonitor：Open 后执行一次预热 Update，激活部分延迟初始化的 Intel Arc / 独显传感器
            foreach (IHardware hw in _computer.Hardware)
            {
                try
                {
                    hw.Update();
                    foreach (IHardware sub in hw.SubHardware)
                    {
                        try { sub.Update(); } catch { }
                    }
                }
                catch { }
            }
            if (_computer is not null)
            {
                lock (_stateGate)
                {
                    if (_disposed)
                    {
                        try { _computer.Close(); } catch { }
                        _computer = null;
                        return false;
                    }
                }
            }
            return true;
        }
        catch
        {
            _computer = null;
            return false;
        }
    }

    private int _sampling;

    private void Sample()
    {
        if (Interlocked.CompareExchange(ref _sampling, 1, 0) != 0) return;
        try
        {
            lock (_gate)
            {
                lock (_stateGate)
                {
                    if (_disposed || !_wanted) return;
                }
                if (!EnsureComputerOpenLocked()) return;
                SampleCore();
            }
        }
        finally
        {
            Volatile.Write(ref _sampling, 0);
        }
    }

    private void SampleCore()
    {
        try
        {
            double? cpuTemp = null, gpuTemp = null, mbTemp = null, cpuPower = null, platformPower = null,
                    cpuClockMHz = null, cpuVoltage = null,
                    gpuFan = null, cpuFan = null, gpuPower = null, gpuLoad = null, ssdTemp = null,
                    gpuMemUsed = null, gpuMemTotal = null, gpuClock = null;
            string cpuHwName = "", gpuHwName = "", mbHwName = "", storageHwName = "";
            int bestGpuScore = -1;

                // 首次采样：把发现的硬件/传感器全写进诊断日志（定位"没有温度"）。
                // 诊断文本只在首次构建——此前每 2 秒拼完全部传感器再丢弃，纯浪费
                bool dump = !_dumped;
                // SSD 温度变化慢：首帧立采，之后每 5 轮（约 10–15s）更新一次，减少不必要的 SMART 轮询
                bool sampleStorage = dump || (_sampleCount % 5 == 0);
                // 主板 SuperIO 芯片 LPC 轮询开销高：仅首帧诊断与展开面板时采样，收起态胶囊不展示主板/风扇，直接复用缓存
                bool sampleMotherboard = dump || _highFreq;
                _sampleCount++;
                _lastSampleTick = Environment.TickCount64;
                System.Text.StringBuilder? diag = dump ? new System.Text.StringBuilder() : null;
                foreach (IHardware hw in _computer!.Hardware)
                {
                    if (hw.HardwareType == HardwareType.Storage && !sampleStorage)
                    {
                        if (string.IsNullOrEmpty(storageHwName)) storageHwName = hw.Name;
                        ssdTemp ??= _cachedSsdTemp;
                        continue;
                    }
                    if (hw.HardwareType == HardwareType.Motherboard && !sampleMotherboard)
                    {
                        if (string.IsNullOrEmpty(mbHwName)) mbHwName = hw.Name;
                        mbTemp ??= _cachedMbTemp;
                        cpuFan ??= _cachedCpuFan;
                        continue;
                    }
                    // 双显卡笔记本省电：收起态下对已确认处于休眠/低优先级的次级独显降频至每 6 轮（~30s）探测一次，
                    // 防止每 5s 调 NVAPI/ADL 阻止 Optimus/Enduro 独显进入 D3cold 深度休眠；展开监控页时恢复每 2s 全量刷新。
                    bool isGpu = hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;
                    if (isGpu && !dump && !_highFreq && _sleepingSecondaryGpus.Contains(hw) && (_sampleCount % 6 != 0))
                        continue;

                    try
                    {
                        hw.Update();
                        if (!isGpu || _highFreq || dump)
                        {
                            foreach (IHardware sub in hw.SubHardware)
                            {
                                try { sub.Update(); } catch { }
                            }
                        }
                    }
                    catch { continue; }
                    diag?.AppendLine($"[{hw.HardwareType}] {hw.Name}");
                    if (dump)
                    {
                        foreach (ISensor s in hw.Sensors)
                            if (s.Value.HasValue)
                                diag!.AppendLine($"    {s.SensorType} {s.Name} = {Math.Round(s.Value.Value,1)}");
                        foreach (IHardware sub in hw.SubHardware)
                            foreach (ISensor s in sub.Sensors)
                                if (s.Value.HasValue)
                                    diag!.AppendLine($"    [sub {sub.Name}] {s.SensorType} {s.Name} = {Math.Round(s.Value.Value,1)}");
                    }

                    if (hw.HardwareType == HardwareType.Cpu)
                    {
                        if (string.IsNullOrEmpty(cpuHwName)) cpuHwName = hw.Name;
                        // 统一通过 LHM 0.9.6 + PawnIO 签名驱动读取：覆盖 AMD Ryzen (Tctl/Tdie/CCD) 与 Intel (CPU Package/Core Average/P-Core)，
                        // 显式排除 Distance to TjMax 差值传感器（参考 LiteMonitor SensorMap）
                        cpuTemp ??= Pick(hw, SensorType.Temperature, CpuTempNames)
                            ?? FirstOf(hw, SensorType.Temperature);
                        cpuPower = Pick(hw, SensorType.Power, CpuPowerNames) ?? cpuPower;
                        platformPower = Pick(hw, SensorType.Power, CpuPlatformPowerNames) ?? platformPower;
                        cpuFan ??= FirstOf(hw, SensorType.Fan);

                        // 真实 CPU 核心主频（取 P-Core / Core 有效主频最高值，排除 Bus Speed）
                        double maxClk = 0;
                        foreach (ISensor s in hw.Sensors)
                        {
                            if (s.SensorType != SensorType.Clock || !s.Value.HasValue) continue;
                            if (ThermalSensorGuard.IsExcludedCpuClockName(s.Name)) continue;
                            double cv = s.Value.Value;
                            if (ThermalSensorGuard.IsValidClockMHz(cv) && cv > maxClk) maxClk = cv;
                        }
                        if (maxClk > 0) cpuClockMHz = maxClk;

                        // CPU 核心电压（优先 CPU Core/Vcore，否则取有效核心电压均值）
                        double? directV = Pick(hw, SensorType.Voltage, CpuCoreVoltNames);
                        if (ThermalSensorGuard.IsValidVoltage(directV))
                        {
                            cpuVoltage = directV;
                        }
                        else
                        {
                            double sumV = 0; int cntV = 0;
                            foreach (ISensor s in hw.Sensors)
                            {
                                if (s.SensorType == SensorType.Voltage && s.Value.HasValue && ThermalSensorGuard.IsValidVoltage(s.Value.Value))
                                {
                                    sumV += s.Value.Value;
                                    cntV++;
                                }
                            }
                            if (cntV > 0) cpuVoltage = sumV / cntV;
                        }
                    }
                    else if (hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
                    {
                        var t = Pick(hw, SensorType.Temperature, GpuTempNames);
                        var p = Pick(hw, SensorType.Power, GpuPowerNames);
                        var f = _highFreq ? FirstOf(hw, SensorType.Fan) : null;
                        var memU = _highFreq ? Pick(hw, SensorType.SmallData, GpuMemUsedNames) : null;
                        var memT = _highFreq ? Pick(hw, SensorType.SmallData, GpuMemTotalNames) : null;
                        var clk = _highFreq ? Pick(hw, SensorType.Clock, GpuClockNames) : null;
                        double? ld = Pick(hw, SensorType.Load, GpuLoadNames);
                        if (ld is null && _highFreq)
                        {
                            double maxD3d = -1;
                            foreach (ISensor s in hw.Sensors)
                            {
                                if (s.SensorType == SensorType.Load && s.Value.HasValue
                                    && s.Name.Contains("D3D", StringComparison.OrdinalIgnoreCase)
                                    && s.Value.Value >= 0 && s.Value.Value <= 100
                                    && s.Value.Value > maxD3d)
                                    maxD3d = s.Value.Value;
                            }
                            if (maxD3d >= 0) ld = maxD3d;
                        }

                        // 多 GPU 综合优先级评分（参考 LiteMonitor SensorMap）：独显/在用功耗/有温度/高负载优先
                        bool isDiscrete = hw.HardwareType is HardwareType.GpuNvidia
                            || (hw.HardwareType == HardwareType.GpuAmd && !hw.Name.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase));
                        bool activePower = p is not null && p > 0.5;
                        bool activeLoad = ld is not null && ld > 1.0;
                        int score = ThermalSensorGuard.GpuPriorityScore(
                            isDiscrete,
                            t is not null,
                            activePower,
                            activeLoad);
                        if (!activePower && !activeLoad && (t is null || bestGpuScore > score))
                            _sleepingSecondaryGpus.Add(hw);
                        else
                            _sleepingSecondaryGpus.Remove(hw);

                        if (score > bestGpuScore)
                        {
                            bestGpuScore = score;
                            gpuHwName = hw.Name;
                            gpuTemp = t;
                            gpuPower = p;
                            gpuFan = f;
                            gpuMemUsed = memU;
                            gpuMemTotal = memT;
                            gpuClock = clk;
                            gpuLoad = ld;
                        }
                    }
                    else if (hw.HardwareType == HardwareType.Storage)
                    {
                        if (string.IsNullOrEmpty(storageHwName)) storageHwName = hw.Name;
                        // SSD/NVMe 温度：优先 Composite/主温度，多盘取较高或首个有效读数
                        var st = Pick(hw, SensorType.Temperature, SsdTempNames)
                            ?? FirstOf(hw, SensorType.Temperature);
                        if (st is { } sv)
                            ssdTemp = ssdTemp is { } prev ? Math.Max(prev, sv) : sv;
                    }
                    else if (hw.HardwareType == HardwareType.Motherboard)
                    {
                        if (string.IsNullOrEmpty(mbHwName)) mbHwName = hw.Name;
                        foreach (IHardware sub in hw.SubHardware)
                        {
                            mbTemp ??= FirstOf(sub, SensorType.Temperature);
                            cpuFan ??= Pick(sub, SensorType.Fan, MbFanNames);
                        }
                        _cachedMbTemp = mbTemp;
                        _cachedCpuFan = cpuFan;
                    }
                }
                if (dump)
                {
                    _dumped = true;
                    DeviceService.Log($"PawnIO: {PawnIoDetector.Probe().Summary}\n{diag}");
                }

            if (sampleStorage)
            {
                ssdTemp ??= ReadStorageTempIoctlFallback();
            }
            else
            {
                ssdTemp ??= _cachedSsdTemp;
            }

            // root\WMI\MSAcpi_ThermalZoneTemperature 在 Windows 上严格要求管理员权限：
            // 非提权进程调用必耗时 ~335ms 加载 WMI COM 后返回 AccessDenied，故仅在提权态下作兜底探测。
            if (cpuTemp is null && IsProcessElevated)
            {
                cpuTemp = ReadWmiThermal();
            }

            // 短暂缺测保持（窗口 6.5 秒 > 收起态 5s 采样周期）：单次瞬时抖动沿用上次有效值，连续两拍缺测才回落 null（显示 "—"）
            var nowUtc = DateTime.UtcNow;
            cpuTemp = _cpuHold.Update(cpuTemp, nowUtc);
            gpuTemp = _gpuHold.Update(gpuTemp, nowUtc);
            ssdTemp = _ssdHold.Update(ssdTemp, nowUtc);
            mbTemp = _mbHold.Update(mbTemp, nowUtc);
            if (sampleStorage) _cachedSsdTemp = ssdTemp;

            _last = new ThermalSnapshot
            {
                CpuTemp = cpuTemp, GpuTemp = gpuTemp, MotherboardTemp = mbTemp,
                CpuPower = cpuPower, PlatformPower = platformPower,
                CpuClockGHz = cpuClockMHz is { } cm ? cm / 1000.0 : null,
                CpuVoltage = cpuVoltage,
                GpuFanRpm = gpuFan, CpuFanRpm = cpuFan,
                GpuPower = gpuPower, GpuLoad = gpuLoad, SsdTemp = ssdTemp,
                // LHM 显存/时钟单位是 MB/MHz，统一转 GB/MHz
                GpuMemoryUsedGB = gpuMemUsed / 1024.0,
                GpuMemoryTotalGB = gpuMemTotal / 1024.0,
                GpuCoreClockMHz = gpuClock,
                CpuHardwareName = cpuHwName,
                GpuHardwareName = gpuHwName,
                MotherboardHardwareName = mbHwName,
                StorageHardwareName = storageHwName,
            };
            Updated?.Invoke(_last);
        }
        catch { /* 单次采样失败保留上次 */ }
    }

    /// <summary>
    /// WMI 热区兜底（很多笔记本不支持）。
    /// 加失败冷却：探测失败（类不存在/无权限/无有效值）后 5 分钟内不再试，
    /// 避免每 2 秒失败一次反复激活 WMI provider 烧 CPU；成功一次就恢复正常探测。
    /// </summary>
    private double? ReadWmiThermal()
    {
        lock (_wmiGate)
        {
            if (DateTime.Now < _wmiNextTry) return null;   // 冷却中：直接跳过，不再碰 WMI
            double? v = ReadWmiThermalCore();
            // 失败则进入冷却；成功则清掉冷却（下次可正常探测）
            _wmiNextTry = v is null ? DateTime.Now + WmiCooldown : DateTime.MinValue;
            return v;
        }
    }

    private static double? ReadWmiThermalCore()
    {
        if (!OperatingSystem.IsWindows()) return null;
        return ReadWmiThermalWindows();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static double? ReadWmiThermalWindows()
    {
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                "root\\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            using var results = searcher.Get();
            foreach (System.Management.ManagementBaseObject obj in results)
            {
                using (obj)
                {
                    var raw = Convert.ToDouble(obj["CurrentTemperature"]);
                    double c = raw / 10.0 - 273.15;
                    if (c is > 0 and < 120) return c;
                }
            }
        }
        catch { /* 无权限/不支持：返回 null 显示 -- */ }
        return null;
    }

    private bool _dumped;
    private int _sampleCount;
    private double? _cachedSsdTemp;

    /// <summary>
    /// WMI 热区兜底的失败冷却时长。
    /// 本机 root\WMI\MSAcpi_ThermalZoneTemperature 并不存在，单次探测实测 335ms；
    /// 不冷却就会每 2 秒失败一次，反复激活 WMI provider 持续烧 CPU。
    /// </summary>
    private static readonly TimeSpan WmiCooldown = TimeSpan.FromMinutes(5);

    /// <summary>WMI 冷却状态的锁：探测可能在采样线程上进行，冷却时间戳要线程安全地读写。</summary>
    private readonly object _wmiGate = new();
    private static readonly TimeSpan HoldWindow = TimeSpan.FromSeconds(6.5);
    private readonly ThermalHoldFilter _cpuHold = new(HoldWindow);
    private readonly ThermalHoldFilter _gpuHold = new(HoldWindow);
    private readonly ThermalHoldFilter _ssdHold = new(HoldWindow);
    private readonly ThermalHoldFilter _mbHold = new(HoldWindow);

    /// <summary>下次允许再试 WMI 兜底的时间；DateTime.MinValue = 不在冷却期。</summary>
    private DateTime _wmiNextTry = DateTime.MinValue;
    private DateTime _storageIoctlNextTry = DateTime.MinValue;

    private double? ReadStorageTempIoctlFallback()
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (DateTime.Now < _storageIoctlNextTry) return null;
        double? v = ReadStorageTempIoctlWindows();
        _storageIoctlNextTry = v is null ? DateTime.Now + WmiCooldown : DateTime.MinValue;
        return v;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode,
        byte[] lpInBuffer, int nInBufferSize, byte[] lpOutBuffer, int nOutBufferSize,
        out int lpBytesReturned, IntPtr lpOverlapped);

    private static bool CloseHandle(IntPtr hObject) => Island.Native.NativeMethods.CloseHandle(hObject);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static double? ReadStorageTempIoctlWindows()
    {
        const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        const uint FILE_SHARE_READ_WRITE = 0x3;
        const uint OPEN_EXISTING = 3;
        byte[] query = new byte[12];
        byte[] output = new byte[512];

        (string Path, int PropId)? cached;
        lock (_storageProbeGate) cached = _workingStorageIoctl;
        if (cached is { } c)
        {
            // 本次会话已安全验证过的驱动目标直读 IOCTL（~0.04ms），免除每 10s 一次的 WriteThrough + FlushFileBuffers 磁盘落盘
            IntPtr hc = IntPtr.Zero;
            try
            {
                hc = CreateFileW(c.Path, 0, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (hc != IntPtr.Zero && hc != new IntPtr(-1))
                {
                    BitConverter.TryWriteBytes(query.AsSpan(0, 4), c.PropId);
                    if (DeviceIoControl(hc, IOCTL_STORAGE_QUERY_PROPERTY, query, query.Length, output, output.Length, out int ret, IntPtr.Zero)
                        && ret >= 40)
                    {
                        var parsed = ThermalSensorGuard.ParseStorageTemperatureDescriptor(output.AsSpan(0, ret));
                        if (parsed is not null) return parsed;
                    }
                }
            }
            catch { }
            finally
            {
                if (hc != IntPtr.Zero && hc != new IntPtr(-1)) CloseHandle(hc);
            }
            lock (_storageProbeGate) _workingStorageIoctl = null;
        }

        string sysDrive = (System.IO.Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\").TrimEnd('\\');
        string[] targets = [$"\\\\.\\{sysDrive}", @"\\.\PhysicalDrive0", @"\\.\PhysicalDrive1"];
        var guard = GetProbeGuard();

        foreach (string path in targets)
        {
            string probeId = $"storage:{path}";
            bool alreadyVerified;
            lock (_storageProbeGate) alreadyVerified = VerifiedStorageProbes.Contains(probeId);
            if (!alreadyVerified && !guard.BeginProbe(probeId))
                continue;
            IntPtr h = IntPtr.Zero;
            bool completedCleanly = false;
            try
            {
                h = CreateFileW(path, 0, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (h == IntPtr.Zero || h == new IntPtr(-1)) { completedCleanly = true; continue; }
                foreach (int propId in new[] { 50 /* StorageDeviceTemperatureProperty */, 49 /* StorageAdapterTemperatureProperty */ })
                {
                    BitConverter.TryWriteBytes(query.AsSpan(0, 4), propId);
                    if (DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, query, query.Length, output, output.Length, out int ret, IntPtr.Zero)
                        && ret >= 40)
                    {
                        var parsed = ThermalSensorGuard.ParseStorageTemperatureDescriptor(output.AsSpan(0, ret));
                        if (parsed is not null)
                        {
                            completedCleanly = true;
                            lock (_storageProbeGate)
                            {
                                VerifiedStorageProbes.Add(probeId);
                                _workingStorageIoctl = (path, propId);
                            }
                            return parsed;
                        }
                    }
                }
                completedCleanly = true;
            }
            catch { }
            finally
            {
                if (h != IntPtr.Zero && h != new IntPtr(-1)) CloseHandle(h);
                if (!alreadyVerified)
                {
                    guard.EndProbe(probeId);
                    if (completedCleanly)
                    {
                        lock (_storageProbeGate) VerifiedStorageProbes.Add(probeId);
                    }
                }
            }
        }
        return null;
    }

    /// <summary>
    /// 读数是否可信：
    /// - 风扇/功耗类接受 0：风扇停转 0 RPM、GPU 空闲 0 W 都是真实读数，
    ///   以前一律按 &gt; 0.01 过滤，会把合法的 0 当成"读不到"显示 "--"；
    /// - 其它传感器（温度等）保持原阈值：负值/近零值是无效读数。
    /// 无论哪种都必须 HasValue —— 没有读数与读数为 0 是两回事。
    /// </summary>
    private static bool IsValidReading(SensorType type, double? value, string? sensorName = null)
    {
        if (!value.HasValue || !double.IsFinite(value.Value)) return false;
        if (type == SensorType.Temperature)
            return !ThermalSensorGuard.IsExcludedTempSensorName(sensorName)
                && ThermalSensorGuard.IsValidTemp(value.Value);
        if (type == SensorType.Voltage)
            return ThermalSensorGuard.IsValidVoltage(value.Value);
        if (type == SensorType.Clock)
            return ThermalSensorGuard.IsValidClockMHz(value.Value);
        if (type is SensorType.Fan or SensorType.Power or SensorType.Load) return value.Value >= 0;
        return value.Value > 0.01;
    }

    private static double? Pick(IHardware hw, SensorType type, ReadOnlySpan<string> names)
    {
        ISensor[] sensors = hw.Sensors;
        for (int ni = 0; ni < names.Length; ni++)
        {
            string n = names[ni];
            for (int si = 0; si < sensors.Length; si++)
            {
                ISensor s = sensors[si];
                if (s.SensorType == type
                    && s.Name.Contains(n, StringComparison.OrdinalIgnoreCase)
                    && IsValidReading(type, s.Value, s.Name))
                    return s.Value;
            }
        }
        return null;
    }

    private static double? FirstOf(IHardware hw, SensorType type)
    {
        ISensor[] sensors = hw.Sensors;
        for (int i = 0; i < sensors.Length; i++)
        {
            ISensor s = sensors[i];
            if (s.SensorType == type && IsValidReading(type, s.Value, s.Name))
                return s.Value;
        }
        return null;
    }

    public void Dispose()
    {
        lock (_stateGate)
        {
            if (_disposed) return;
            _disposed = true;
            _wanted = false;
            _timer?.Dispose();
            _timer = null;
            _idleCloseTimer?.Dispose();
            _idleCloseTimer = null;
        }
        // 若后台 LHM Open() 正在持锁，不在 UI 线程死等数秒；立即放行并交给后台收尾关闭
        if (System.Threading.Monitor.TryEnter(_gate, 50))
        {
            try
            {
                try { _computer?.Close(); } catch { }
                _computer = null;
            }
            finally { System.Threading.Monitor.Exit(_gate); }
        }
        else
        {
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                lock (_gate)
                {
                    try { _computer?.Close(); } catch { }
                    _computer = null;
                }
            });
        }
    }
}
