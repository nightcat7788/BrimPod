using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace Island.App.Services;

/// <summary>
/// 系统控制：亮度（WMI MonitorBrightness，外接显示器不支持则忽略）/
/// WLAN 开关（WlanFree…走 WMI MSNdis 或 netsh——不读 SSID 不触发位置）/蓝牙开关（WinRT Radio）。
///wisland 同款约束：不读 Wi-Fi 名称（netsh show interfaces 在 Win11 24H2 触发位置访问）。
/// </summary>
public static class ControlService
{
    // ---------- 亮度与多显示器 DDC/CI 控制（对齐 LunarCN 串行总线与防抖管线） ----------
    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, ref uint count);
    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count, [Out] PHYSICAL_MONITOR[] monitors);
    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(IntPtr monitor, ref uint min, ref uint cur, ref uint max);
    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(IntPtr monitor, uint value);
    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorContrast(IntPtr monitor, ref uint min, ref uint cur, ref uint max);
    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorContrast(IntPtr monitor, uint value);
    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr monitor, byte bVCPCode, IntPtr pvct, out uint pdwCurrentValue, out uint pdwMaximumValue);
    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetVCPFeature(IntPtr monitor, byte bVCPCode, uint dwNewValue);
    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint count, [Out] PHYSICAL_MONITOR[] monitors);
    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);

    private const byte VcpColorTempPreset = 0x14;
    private const byte VcpRedGain = 0x16;
    private const byte VcpGreenGain = 0x18;
    private const byte VcpBlueGain = 0x1A;
    private const byte VcpAudioSpeakerVolume = 0x62;
    private const byte VcpAudioMute = 0x8D;

    public enum DisplayControlKind { Brightness, Contrast, Volume, Mute, Red, Green, Blue, ColorTempPreset }

    public sealed record DisplayScreenInfo
    {
        public string Key { get; init; } = "";
        public string Name { get; init; } = "";
        public bool Builtin { get; init; }
        public int? Brightness { get; init; }
        public int? Contrast { get; init; }
        public int? Volume { get; init; }
        public int? Mute { get; init; }
        public int? Red { get; init; }
        public int? Green { get; init; }
        public int? Blue { get; init; }
        public int? ColorTempPreset { get; init; }
    }

    public sealed record DisplayPref
    {
        public int Min { get; init; } = 0;
        public int Max { get; init; } = 100;
        public bool FollowBuiltin { get; init; }
        public int? PresetBrightness { get; init; }
        public int? PresetContrast { get; init; }
        public int? PresetVolume { get; init; }
    }

    private static readonly Dictionary<string, (int Min, int Max)> _brightnessRanges = new(StringComparer.Ordinal);
    private static int _lastAutoFollowBuiltin = -1;

    public static Dictionary<string, DisplayPref> ParseDisplayPrefs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(StringComparer.Ordinal);
        try
        {
            var dict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, DisplayPref>>(json);
            return dict is not null
                ? new Dictionary<string, DisplayPref>(dict, StringComparer.Ordinal)
                : new Dictionary<string, DisplayPref>(StringComparer.Ordinal);
        }
        catch { return new(StringComparer.Ordinal); }
    }

    public static string SerializeDisplayPrefs(IReadOnlyDictionary<string, DisplayPref> prefs)
    {
        try { return System.Text.Json.JsonSerializer.Serialize(prefs); }
        catch { return ""; }
    }

    public static void SetBrightnessRange(string screenKey, int min, int max)
    {
        min = Math.Clamp(min, 0, 90);
        max = Math.Clamp(max, min + 10, 100);
        lock (_writeGate) _brightnessRanges[screenKey] = (min, max);
    }

    public static (int Min, int Max) GetBrightnessRange(string screenKey)
    {
        lock (_writeGate)
            return _brightnessRanges.TryGetValue(screenKey, out var r) ? r : (0, 100);
    }

    public static void SyncDisplayRanges(IReadOnlyDictionary<string, DisplayPref> prefs)
    {
        lock (_writeGate)
        {
            _brightnessRanges.Clear();
            foreach (var (k, v) in prefs)
                _brightnessRanges[k] = (Math.Clamp(v.Min, 0, 90), Math.Clamp(v.Max, Math.Clamp(v.Min, 0, 90) + 10, 100));
        }
    }

    /// <summary>外接屏自动跟随内建屏亮度（按每屏设定的亮度范围线性映射并去重写入）。</summary>
    public static void SyncExternalFollowBrightness(IReadOnlyDictionary<string, DisplayPref> prefs, bool force = false)
    {
        var targets = prefs.Where(kv => kv.Value.FollowBuiltin && kv.Key.StartsWith("ddc:", StringComparison.Ordinal)).ToList();
        if (targets.Count == 0) return;
        if (!TryGetWmiBrightness(out uint builtinPct)) return;
        int cur = (int)builtinPct;
        if (!force && cur == Volatile.Read(ref _lastAutoFollowBuiltin)) return;
        Volatile.Write(ref _lastAutoFollowBuiltin, cur);
        foreach (var (key, pref) in targets)
        {
            int min = Math.Clamp(pref.Min, 0, 90);
            int max = Math.Clamp(pref.Max, min + 10, 100);
            int mapped = (int)Math.Round(min + (max - min) * (cur / 100.0));
            QueueDisplayWrite(key, DisplayControlKind.Brightness, mapped);
        }
    }

    /// <summary>重置外接屏 RGB 三通道增益为 100/100/100（对齐 macOS 屏幕页重置颜色）。</summary>
    public static void ResetDisplayColor(string screenKey)
    {
        QueueDisplayWrite(screenKey, DisplayControlKind.Red, 100);
        QueueDisplayWrite(screenKey, DisplayControlKind.Green, 100);
        QueueDisplayWrite(screenKey, DisplayControlKind.Blue, 100);
    }

    /// <summary>安全切换内置笔记本屏幕开关（仅在检测到外接屏时允许关闭，调用系统 DisplaySwitch.exe）。</summary>
    public static bool SwitchBuiltinDisplay(bool turnOff)
    {
        try
        {
            string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string tool = System.IO.Path.Combine(sys32, "DisplaySwitch.exe");
            if (!System.IO.File.Exists(tool)) tool = "DisplaySwitch.exe";
            var psi = new System.Diagnostics.ProcessStartInfo(tool, turnOff ? "/external" : "/extend")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            return p is not null;
        }
        catch { return false; }
    }

    // I2C / DDC 总线串行锁 + 最新目标合并队列（拖动滑杆零阻塞，后台串行写入硬件）
    private static readonly System.Threading.SemaphoreSlim _ddcGate = new(1, 1);
    private static readonly object _writeGate = new();
    private static readonly Dictionary<(string Key, DisplayControlKind Kind), int> _pendingWrites = new();
    private static bool _writeDraining;

    /// <summary>枚举全部可控显示器（笔记本内建屏 WMI + 外接屏 DDC/CI 亮度/对比度/音量）。</summary>
    public static List<DisplayScreenInfo> ListDisplays()
    {
        var result = new List<DisplayScreenInfo>();
        _ddcGate.Wait();
        try
        {
            bool hasBuiltin = TryGetWmiBrightness(out uint wmiPct);
            if (hasBuiltin)
            {
                result.Add(new DisplayScreenInfo
                {
                    Key = "wmi:builtin",
                    Name = "内置显示器（系统调光）",
                    Builtin = true,
                    Brightness = (int)wmiPct,
                });
            }

            var hMonitors = new List<IntPtr>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
                (IntPtr hMon, IntPtr hdcMon, ref Island.Native.NativeMethods.RECT rectMon, IntPtr dataMon) =>
                {
                    hMonitors.Add(hMon);
                    return true;
                }, IntPtr.Zero);

            int extIdx = 0;
            for (int m = 0; m < hMonitors.Count; m++)
            {
                uint count = 0;
                if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitors[m], ref count) || count == 0)
                    continue;
                var mons = new PHYSICAL_MONITOR[count];
                if (!GetPhysicalMonitorsFromHMONITOR(hMonitors[m], count, mons))
                    continue;
                try
                {
                    for (uint i = 0; i < count; i++)
                    {
                        IntPtr hp = mons[i].hPhysicalMonitor;
                        string desc = string.IsNullOrWhiteSpace(mons[i].desc) ? $"显示器 {extIdx + 1}" : mons[i].desc.Trim();
                        // 若已有 WMI 内建屏且该物理句柄不支持任何 DDC 项，跳过重复内建屏条目
                        int? bri = ReadDdcBrightness(hp);
                        int? con = ReadDdcContrast(hp);
                        int? vol = ReadDdcVolume(hp);
                        if (hasBuiltin && bri is null && con is null && vol is null)
                            continue;

                        int? mute = ReadDdcRaw(hp, VcpAudioMute);
                        int? red = ReadDdcPercent(hp, VcpRedGain);
                        int? green = ReadDdcPercent(hp, VcpGreenGain);
                        int? blue = ReadDdcPercent(hp, VcpBlueGain);
                        int? colorPreset = ReadDdcRaw(hp, VcpColorTempPreset);

                        extIdx++;
                        result.Add(new DisplayScreenInfo
                        {
                            Key = $"ddc:{m}:{i}",
                            Name = desc,
                            Builtin = false,
                            Brightness = bri,
                            Contrast = con,
                            Volume = vol,
                            Mute = mute,
                            Red = red,
                            Green = green,
                            Blue = blue,
                            ColorTempPreset = colorPreset,
                        });
                    }
                }
                finally
                {
                    DestroyPhysicalMonitors(count, mons);
                }
            }
        }
        catch { }
        finally
        {
            _ddcGate.Release();
        }
        return result;
    }

    /// <summary>无级滑杆实时合并写入：UI 线程立即返回，后台按最新目标值串行写硬件（亮度自动受范围钳制）。</summary>
    public static void QueueDisplayWrite(string screenKey, DisplayControlKind kind, int value)
    {
        int clamped = kind switch
        {
            DisplayControlKind.Brightness => ClampBrightnessToRange(screenKey, value),
            DisplayControlKind.Mute or DisplayControlKind.ColorTempPreset => Math.Clamp(value, 0, 255),
            _ => Math.Clamp(value, 0, 100),
        };
        lock (_writeGate)
        {
            _pendingWrites[(screenKey, kind)] = clamped;
            if (_writeDraining) return;
            _writeDraining = true;
        }
        _ = Task.Run(DrainDisplayWritesAsync);
    }

    private static int ClampBrightnessToRange(string screenKey, int value)
    {
        var (min, max) = GetBrightnessRange(screenKey);
        return Math.Clamp(value, min, max);
    }

    private static async Task DrainDisplayWritesAsync()
    {
        while (true)
        {
            KeyValuePair<(string Key, DisplayControlKind Kind), int> next;
            lock (_writeGate)
            {
                if (_pendingWrites.Count == 0)
                {
                    _writeDraining = false;
                    return;
                }
                next = _pendingWrites.First();
                _pendingWrites.Remove(next.Key);
            }

            await _ddcGate.WaitAsync().ConfigureAwait(false);
            try
            {
                ApplyDisplayWriteCore(next.Key.Key, next.Key.Kind, (uint)next.Value);
                // DDC/CI 规范要求两次写指令之间至少留 40ms 总线恢复窗口
                await Task.Delay(45).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                _ddcGate.Release();
            }
        }
    }

    private static void ApplyDisplayWriteCore(string screenKey, DisplayControlKind kind, uint pct)
    {
        if (screenKey == "wmi:builtin")
        {
            if (kind == DisplayControlKind.Brightness) TrySetWmiBrightness(pct);
            return;
        }
        if (!screenKey.StartsWith("ddc:", StringComparison.Ordinal)) return;
        string[] parts = screenKey.Split(':');
        if (parts.Length != 3 || !int.TryParse(parts[1], out int monIdx) || !uint.TryParse(parts[2], out uint subIdx))
            return;

        var hMonitors = new List<IntPtr>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            (IntPtr hMon, IntPtr hdcMon, ref Island.Native.NativeMethods.RECT rectMon, IntPtr dataMon) =>
            {
                hMonitors.Add(hMon);
                return true;
            }, IntPtr.Zero);
        if (monIdx < 0 || monIdx >= hMonitors.Count) return;

        uint count = 0;
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitors[monIdx], ref count) || subIdx >= count)
            return;
        var mons = new PHYSICAL_MONITOR[count];
        if (!GetPhysicalMonitorsFromHMONITOR(hMonitors[monIdx], count, mons))
            return;
        try
        {
            IntPtr hp = mons[subIdx].hPhysicalMonitor;
            switch (kind)
            {
                case DisplayControlKind.Brightness:
                {
                    uint min = 0, cur = 0, max = 100;
                    if (GetMonitorBrightness(hp, ref min, ref cur, ref max) && max > min)
                        SetMonitorBrightness(hp, (uint)(min + ((ulong)(max - min) * pct) / 100UL));
                    break;
                }
                case DisplayControlKind.Contrast:
                {
                    uint min = 0, cur = 0, max = 100;
                    if (GetMonitorContrast(hp, ref min, ref cur, ref max) && max > min)
                        SetMonitorContrast(hp, (uint)(min + ((ulong)(max - min) * pct) / 100UL));
                    break;
                }
                case DisplayControlKind.Volume:
                {
                    if (GetVCPFeatureAndVCPFeatureReply(hp, VcpAudioSpeakerVolume, IntPtr.Zero, out _, out uint max) && max > 0)
                        SetVCPFeature(hp, VcpAudioSpeakerVolume, (uint)(((ulong)max * pct) / 100UL));
                    break;
                }
                case DisplayControlKind.Mute:
                    SetVCPFeature(hp, VcpAudioMute, pct);
                    break;
                case DisplayControlKind.Red:
                    WriteDdcPercent(hp, VcpRedGain, pct);
                    break;
                case DisplayControlKind.Green:
                    WriteDdcPercent(hp, VcpGreenGain, pct);
                    break;
                case DisplayControlKind.Blue:
                    WriteDdcPercent(hp, VcpBlueGain, pct);
                    break;
                case DisplayControlKind.ColorTempPreset:
                    SetVCPFeature(hp, VcpColorTempPreset, pct);
                    break;
            }
        }
        finally
        {
            DestroyPhysicalMonitors(count, mons);
        }
    }

    private static void WriteDdcPercent(IntPtr hp, byte vcp, uint pct)
    {
        if (GetVCPFeatureAndVCPFeatureReply(hp, vcp, IntPtr.Zero, out _, out uint max) && max > 0)
            SetVCPFeature(hp, vcp, (uint)(((ulong)max * pct) / 100UL));
        else
            SetVCPFeature(hp, vcp, pct);
    }

    private static int? ReadDdcPercent(IntPtr hp, byte vcp)
    {
        try
        {
            if (!GetVCPFeatureAndVCPFeatureReply(hp, vcp, IntPtr.Zero, out uint cur, out uint max) || max == 0)
                return null;
            return (int)Math.Min(100UL, ((ulong)cur * 100UL) / max);
        }
        catch { return null; }
    }

    private static int? ReadDdcRaw(IntPtr hp, byte vcp)
    {
        try
        {
            if (!GetVCPFeatureAndVCPFeatureReply(hp, vcp, IntPtr.Zero, out uint cur, out _))
                return null;
            return (int)cur;
        }
        catch { return null; }
    }

    private static int? ReadDdcBrightness(IntPtr hp)
    {
        try
        {
            uint min = 0, cur = 0, max = 0;
            if (!GetMonitorBrightness(hp, ref min, ref cur, ref max) || max <= min || cur < min) return null;
            return (int)Math.Min(100UL, ((ulong)(cur - min) * 100UL) / (max - min));
        }
        catch { return null; }
    }

    private static int? ReadDdcContrast(IntPtr hp)
    {
        try
        {
            uint min = 0, cur = 0, max = 0;
            if (!GetMonitorContrast(hp, ref min, ref cur, ref max) || max <= min || cur < min) return null;
            return (int)Math.Min(100UL, ((ulong)(cur - min) * 100UL) / (max - min));
        }
        catch { return null; }
    }

    private static int? ReadDdcVolume(IntPtr hp)
    {
        try
        {
            if (!GetVCPFeatureAndVCPFeatureReply(hp, VcpAudioSpeakerVolume, IntPtr.Zero, out uint cur, out uint max) || max == 0)
                return null;
            return (int)Math.Min(100UL, ((ulong)cur * 100UL) / max);
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR { public IntPtr hPhysicalMonitor; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string desc; }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref Island.Native.NativeMethods.RECT rect, IntPtr data);

    private static bool TryGetWmiBrightness(out uint percent)
    {
        percent = 0;
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                "root\\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            using var results = searcher.Get();
            foreach (System.Management.ManagementBaseObject obj in results)
            {
                using (obj)
                {
                    if (obj["CurrentBrightness"] is not null)
                    {
                        uint v = Convert.ToUInt32(obj["CurrentBrightness"]);
                        if (v <= 100) { percent = v; return true; }
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private static bool TrySetWmiBrightness(uint percent)
    {
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                "root\\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            using var results = searcher.Get();
            foreach (System.Management.ManagementObject obj in results)
            {
                using (obj)
                {
                    obj.InvokeMethod("WmiSetBrightness", new object[] { 1u, (byte)Math.Min(100u, percent) });
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    // ---------- WLAN 开关（netsh，仅开关不读名称） ----------
    // 接口名不能硬编码：本机无线接口实测叫 "WLAN"，写死 "Wi-Fi" 会让 netsh 报"找不到接口"，
    // 磁贴点了只弹 UAC 不生效，用户反复点反复弹。所以先枚举网卡找出无线适配器的真实名字再操作。

    /// <summary>当前在用的无线适配器名（NetworkInterfaceType == Wireless80211）。
    /// 本机可能同时挂着多个无线适配器（"本地连接* 2" 这类是历史残留、状态 Down），
    /// 必须挑状态为 Up 的那个，否则 netsh 会切到没人用的残留网卡上，界面状态也不会变。
    /// 一个都没有时返回 null。</summary>
    public static string? GetWirelessAdapterName()
    {
        try
        {
            string? fallback = null;
            foreach (var nic in GetNetworkAdapters())
            {
                if (nic.Type != System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211) continue;
                if (nic.Status == System.Net.NetworkInformation.OperationalStatus.Up) return nic.Name;
                fallback ??= nic.Name;
            }
            return fallback;
        }
        catch { }
        return null;
    }

    /// <summary>
    /// 一次 netsh 查询的结果：适配器管理状态（开/关）与连接状态（连/未连）。
    /// 两者都可能为 null（这一列读不到）；外层 null 表示 netsh 整体失败/超时。
    /// </summary>
    private readonly record struct WlanSnapshot(bool? AdapterEnabled, bool? Connected);

    /// <summary>无线状态缓存：UI 每次刷新要读两个值，不缓存就是两次 netsh 进程。</summary>
    private static WlanSnapshot? _wlanCache;
    private static long _wlanCacheAtTick = -WlanCacheMs;
    private static readonly object _wlanGate = new();
    private const int WlanCacheMs = 1000;

    /// <summary>
    /// 无线适配器开关状态（true=已启用 / false=已禁用 / null=读不到）。
    /// 失败时不再编造：netsh 超时/失败、找不到无线接口一律 null
    /// （旧代码两条失败路径一边返回 false 一边返回 true，界面随机显示开/关）。
    /// </summary>
    public static bool? WlanAdapterEnabled => GetWlanState().AdapterEnabled;

    /// <summary>一次拿到两个状态（UI 刷新用，省一次 netsh 进程）。</summary>
    public static (bool? AdapterEnabled, bool? Connected) GetWlanState()
    {
        var snap = ReadWlanState();
        return (snap?.AdapterEnabled, snap?.Connected);
    }

    /// <summary>
    /// 读无线状态（1 秒内复用上一次结果）。
    /// netsh 超时/失败/找不到无线接口 → null（未知），不再编造 true/false。
    /// </summary>
    private static WlanSnapshot? ReadWlanState()
    {
        long nowTick = Environment.TickCount64;
        lock (_wlanGate)
        {
            if (_wlanCache.HasValue && (nowTick - _wlanCacheAtTick) < WlanCacheMs)
                return _wlanCache;
        }
        var snap = QueryWlanState();
        lock (_wlanGate)
        {
            _wlanCache = snap;
            _wlanCacheAtTick = Environment.TickCount64;
        }
        return snap;
    }

    /// <summary>真正跑一次 netsh 并解析（失败返回 null = 未知）。</summary>
    private static WlanSnapshot? QueryWlanState()
    {
        try
        {
            string? outp = RunNetsh("interface show interface");
            var parsed = ParseWlanInterfaceStatus(outp, GetWirelessAdapterName());
            return parsed is { } p ? new WlanSnapshot(p.AdapterEnabled, p.Connected) : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// 纯文本解析 <c>netsh interface show interface</c> 输出（无系统进程调用，供运行期与单元测试共用）。
    /// netsh 的列顺序随语言/版本不同（中文：接口名在最前；英文：接口名在最后），
    /// 按词定位接口名后再从其余词中提取管理状态与连接状态；找不到接口行时返回 null。
    /// </summary>
    internal static (bool? AdapterEnabled, bool? Connected)? ParseWlanInterfaceStatus(string? output, string? nicName = null)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        string? nic = string.IsNullOrWhiteSpace(nicName) ? null : nicName.Trim();
        foreach (var raw in output.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            string[] tokens = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) continue;
            if (nic is not null)
            {
                int idx = Array.FindIndex(tokens,
                    t => string.Equals(t, nic, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    var s = ParseState(tokens.Where((_, i) => i != idx));
                    return (s.AdapterEnabled, s.Connected);
                }
                // 接口名里带空格时按整行包含匹配（名字本身不会是状态词，混进去不影响判断）
                if (line.Contains(nic, StringComparison.OrdinalIgnoreCase))
                {
                    var s = ParseState(tokens);
                    return (s.AdapterEnabled, s.Connected);
                }
                continue;
            }
            // 兜底：按关键字找无线网卡（老办法）
            if (!line.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("WLAN", StringComparison.OrdinalIgnoreCase)) continue;
            var fallback = ParseState(tokens);
            return (fallback.AdapterEnabled, fallback.Connected);
        }
        return null;
    }

    /// <summary>从一行 tokens 里分别取"管理状态"和"连接状态"。</summary>
    private static WlanSnapshot ParseState(IEnumerable<string> tokens)
    {
        var list = tokens.ToList();
        return new WlanSnapshot(StateEnabled(list), StateConnected(list));
    }

    /// <summary>开关 WLAN（netsh，需管理员，保留原有提权流程）。
    /// 返回 (是否成功, 提示文案)：找不到无线适配器时不做任何操作，只给提示。</summary>
    public static (bool Ok, string Message) SetWlan(bool enable)
    {
        try
        {
            string? nic = GetWirelessAdapterName();
            if (string.IsNullOrWhiteSpace(nic) || nic.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0)
                return (false, "未找到无线适配器，无法开关无线网络");

            string netsh = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "netsh.exe");
            var psi = new System.Diagnostics.ProcessStartInfo(netsh,
                $"interface set interface name=\"{nic}\" {(enable ? "enable" : "disable")}")
            { UseShellExecute = true, Verb = "runas", CreateNoWindow = true };   // 需管理员
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null || !p.WaitForExit(4000) || p.ExitCode != 0)
                return (false, "开关无线网络失败");
            lock (_wlanGate) { _wlanCache = null; _wlanCacheAtTick = Environment.TickCount64 - WlanCacheMs; }
            return (true, enable ? $"已请求开启无线网络（{nic}）" : $"已请求关闭无线网络（{nic}）");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (false, "需要管理员权限才能开关无线网络");   // 用户取消了 UAC
        }
        catch { return (false, "开关无线网络失败"); }
    }

    /// <summary>判断 netsh 接口的"管理状态"（已启用/已禁用、Enabled/Disabled）：
    /// 这才是 netsh set interface enable/disable 改的那个字段——
    /// 无线开着但没连上热点时，状态列是"已断开"而管理状态仍是"已启用"。
    /// 没有这一列时退回连接状态；两列都读不到 → null（未知），不再返回 false 编造"已关闭"。
    /// </summary>
    private static bool? StateEnabled(IEnumerable<string> tokens)
    {
        bool? admin = null, state = null;
        foreach (string t in tokens)
        {
            switch (t.ToLowerInvariant())
            {
                case "已启用": case "enabled": admin = true; break;
                case "已禁用": case "disabled": admin = false; break;
                case "已连接": case "connected": case "up": state = true; break;
                case "已断开": case "已断开连接": case "disconnected": case "down": state = false; break;
            }
        }
        if (admin.HasValue) return admin;
        return state;
    }

    /// <summary>
    /// 判断 netsh 接口的"连接状态"列（已连接 / 已断开连接；Connected / Disconnected）。
    /// ⚠️ 必须整词匹配："disconnected" 里也含 "connected"，
    /// 用 Contains 会把"未连接"判成"已连接"——这正是旧代码把管理状态当连接状态显示的根因。
    /// 读不到这一列 → null（未知）。
    /// </summary>
    private static bool? StateConnected(IEnumerable<string> tokens)
    {
        bool? conn = null;
        foreach (string t in tokens)
        {
            switch (t.ToLowerInvariant())
            {
                case "已断开连接": case "已断开": case "disconnected": case "down": conn = false; break;
                case "已连接": case "connected": case "up": conn = true; break;
            }
        }
        return conn;
    }

    /// <summary>跑一条 netsh 命令并取回输出（带超时）；超时/失败返回 null。</summary>
    private static string? RunNetsh(string args, int timeoutMs = 3000)
    {
        string netsh = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "netsh.exe");
        var r = Island.Core.Monitoring.ProcessRunner.Run(netsh, args, timeoutMs, useLocalCodePage: true);
        return r.TimedOut || r.Output.Length == 0 ? null : r.Output;
    }

    // ---------- 蓝牙服务（服务级：bthserv，直调 advapi32 SCM 免除 ServiceController 包依赖） ----------
    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint dwAccess);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool StartServiceW(IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);
    [DllImport("advapi32.dll", EntryPoint = "ControlService", SetLastError = true)]
    private static extern bool ControlWin32Service(IntPtr hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    private const uint ScManagerConnect = 0x0001, ServiceQueryStatus = 0x0004, ServiceStart = 0x0010, ServiceStop = 0x0020;
    private const uint ServiceStopped = 1, ServiceRunning = 4, ServiceControlStop = 1;

    public static bool BluetoothEnabled
    {
        get
        {
            IntPtr scm = OpenSCManagerW(null, null, ScManagerConnect);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, "bthserv", ServiceQueryStatus);
                if (svc == IntPtr.Zero) return false;
                try { return QueryServiceStatus(svc, out var st) && st.dwCurrentState == ServiceRunning; }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }
    }

    public static (bool Ok, string Message) SetBluetooth(bool enable)
    {
        IntPtr scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
            return (false, "开关蓝牙服务失败：无法连接服务管理器");
        try
        {
            IntPtr svc = OpenServiceW(scm, "bthserv", ServiceQueryStatus | (enable ? ServiceStart : ServiceStop));
            if (svc == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                return err == 5
                    ? (false, "需要管理员权限才能开关蓝牙服务（可改用系统设置）")
                    : (false, $"开关蓝牙服务失败（错误码 {err}）");
            }
            try
            {
                bool running = QueryServiceStatus(svc, out var st) && st.dwCurrentState == ServiceRunning;
                if (enable && !running)
                {
                    if (!StartServiceW(svc, 0, IntPtr.Zero))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err == 5) return (false, "需要管理员权限才能开关蓝牙服务（可改用系统设置）");
                        if (err != 1056) return (false, $"启动蓝牙服务失败（错误码 {err}）");
                    }
                    WaitForServiceState(svc, ServiceRunning, 3000);
                    return (true, "蓝牙服务已启动");
                }
                if (!enable && running)
                {
                    if (!ControlWin32Service(svc, ServiceControlStop, out _))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err == 5) return (false, "需要管理员权限才能开关蓝牙服务（可改用系统设置）");
                        if (err != 1062) return (false, $"停止蓝牙服务失败（错误码 {err}）");
                    }
                    WaitForServiceState(svc, ServiceStopped, 3000);
                    return (true, "蓝牙服务已停止");
                }
                return (true, enable ? "蓝牙服务已在运行" : "蓝牙服务已停止");
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private static void WaitForServiceState(IntPtr svc, uint targetState, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (QueryServiceStatus(svc, out var st) && st.dwCurrentState == targetState) return;
            System.Threading.Thread.Sleep(100);
        }
    }

    public static void OpenBluetoothSettings() =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        { FileName = "ms-settings:bluetooth", UseShellExecute = true });

    // ---------- 锁屏 / 睡眠 ----------
    [DllImport("user32.dll")] private static extern bool LockWorkStation();
    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    /// <summary>立即锁屏。</summary>
    public static void Lock()
    {
        try { LockWorkStation(); } catch { }
    }

    /// <summary>立即睡眠（非强制临界挂起，允许应用正常处理挂起通知）。</summary>
    public static void Sleep()
    {
        try { SetSuspendState(false, false, false); } catch { }
    }

    // ---------- 系统深色模式（HKCU 个人化，免管理员） ----------
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd, uint Msg, IntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    /// <summary>系统应用是否为浅色模式。</summary>
    public static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(PersonalizeKey, false);
            return key?.GetValue("AppsUseLightTheme") is int v && v == 1;
        }
        catch { return false; }
    }

    /// <summary>设置系统深/浅色模式并广播主题切换消息（即时生效，无需重启）。</summary>
    public static void SetSystemLightTheme(bool light)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(PersonalizeKey, true);
            if (key is null) return;
            int val = light ? 1 : 0;
            key.SetValue("AppsUseLightTheme", val, Microsoft.Win32.RegistryValueKind.DWord);
            key.SetValue("SystemUsesLightTheme", val, Microsoft.Win32.RegistryValueKind.DWord);
            SendMessageTimeoutW(new IntPtr(0xFFFF), 0x001A /*WM_SETTINGCHANGE*/,
                IntPtr.Zero, "ImmersiveColorSet", 0x0002 /*SMTO_ABORTIFHUNG*/, 200, out _);
        }
        catch { }
    }

    // ---------- 夜灯（夜间模式）：CloudStore Bond CompactBinary 记录，免管理员 ----------
    private const string NightLightKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\default$windows.data.bluelightreduction.bluelightreductionstate\windows.data.bluelightreduction.bluelightreductionstate";

    /// <summary>夜灯当前状态（null = 读不到/不支持）。</summary>
    public static bool? GetNightLightOn()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(NightLightKeyPath, false);
            if (key?.GetValue("Data") is byte[] data && data.Length >= 23)
            {
                if (data[18] == 0x15 && data.Length >= 25 && data[23] == 0x10 && data[24] == 0x00)
                    return true;
                if (data[18] == 0x13)
                    return false;
            }
        }
        catch { }
        return null;
    }

    /// <summary>设置夜灯开关（遵循 CloudStore Bond 变长结构：开=0x15 含 0x10 0x00，关=0x13）。</summary>
    public static bool SetNightLight(bool on)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(NightLightKeyPath, true);
            if (key?.GetValue("Data") is not byte[] data || data.Length < 23) return false;
            bool? cur = data[18] == 0x15 ? true : data[18] == 0x13 ? false : null;
            if (cur is null) return false;
            if (cur.Value == on) return true;

            byte[] updated;
            if (on)
            {
                // OFF(41B, 0x13) -> ON(43B, 0x15): 在偏移 23 插入 { 0x10, 0x00 }
                updated = new byte[data.Length + 2];
                Array.Copy(data, 0, updated, 0, 23);
                updated[18] = 0x15;
                updated[23] = 0x10;
                updated[24] = 0x00;
                Array.Copy(data, 23, updated, 25, data.Length - 23);
            }
            else
            {
                if (data.Length < 25 || data[23] != 0x10 || data[24] != 0x00) return false;
                // ON(43B, 0x15) -> OFF(41B, 0x13): 移除偏移 23..24 的 { 0x10, 0x00 }
                updated = new byte[data.Length - 2];
                Array.Copy(data, 0, updated, 0, 23);
                updated[18] = 0x13;
                Array.Copy(data, 25, updated, 23, data.Length - 25);
            }

            // 递增偏移 10..14 的 CloudStore 7-bit Bond varint 版本戳，绝不翻转末字节的 0x80 续位标志位
            IncrementCloudStoreVarint(updated.AsSpan(), 10, 5);
            key.SetValue("Data", updated, Microsoft.Win32.RegistryValueKind.Binary);
            return true;
        }
        catch { return false; }
    }

    internal static void IncrementCloudStoreVarint(Span<byte> buffer, int start = 10, int maxBytes = 5)
    {
        int end = Math.Min(buffer.Length, start + maxBytes);
        for (int i = start; i < end; i++)
        {
            byte b = buffer[i];
            int cont = b & 0x80;
            int low = b & 0x7F;
            if (low < 0x7F)
            {
                buffer[i] = (byte)(cont | (low + 1));
                return;
            }
            if (cont != 0)
            {
                buffer[i] = 0x80;
                continue;
            }
            // 已到达 varint 终止字节（bit 7 == 0）且低 7 位全满：回绕为 1，严禁置位 0x80 吞噬后续字段标签
            buffer[i] = 0x01;
            return;
        }
    }

    // ---------- 系统设置快捷链接 ----------
    /// <summary>打开指定系统设置页（ms-settings: 协议）。</summary>
    // ---------- 电源计划（YASB PowerPlan 同款：powercfg 枚举/切换，免管理员） ----------

    /// <summary>所有电源计划（Guid + 名称）+ 当前激活项索引。</summary>
    public static (List<(string Id, string Name)> Plans, int ActiveIndex) GetPowerPlans()
    {
        var plans = new List<(string Id, string Name)>();
        int active = -1;
        var r = Island.Core.Monitoring.ProcessRunner.Run("powercfg.exe", "/LIST", timeoutMs: 3000, useLocalCodePage: true);
        if (r.Output.Length == 0) return (plans, active);
        var re = new System.Text.RegularExpressions.Regex(
            @"GUID:\s*([0-9a-fA-F-]{36})\s*\(([^)]*)\)\s*(\*)?");
        foreach (System.Text.RegularExpressions.Match m in re.Matches(r.Output))
        {
            plans.Add((m.Groups[1].Value, m.Groups[2].Value.Trim()));
            if (m.Groups[3].Success && m.Groups[3].Value == "*")
                active = plans.Count - 1;
        }
        return (plans, active);
    }

    public static bool SetPowerPlan(string guid)
    {
        if (!Guid.TryParse(guid, out var parsed)) return false;
        var r = Island.Core.Monitoring.ProcessRunner.Run("powercfg.exe", $"/SETACTIVE {parsed:D}", timeoutMs: 3000);
        return !r.TimedOut && r.ExitCode == 0;
    }
    // ---------- 内存清理（LiteMonitor 同款：本进程 GC + 尽量清空各进程工作集） ----------

    /// <summary>立即清理内存（async 版，不阻塞 UI）：返回释放的可用内存增量（MB，可能为 0）。
    /// 宿主可改调 async 版本。</summary>
    public static Task<long> CleanMemoryAsync() => Task.Run(RunMemoryCleanup);

    private static int _cleaning;

    /// <summary>
    /// 后台定时温和自瘦身：保留高频冻结画刷/几何缓存，仅做非阻塞优化回收与工作集修剪，避免周期触发双次阻塞式 LOH 压缩突刺与缓存重建风暴。
    /// </summary>
    public static void TrimSelfIdle()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            IntPtr self = new IntPtr(-1);
            EmptyWorkingSet(self);
            SetProcessWorkingSetSizeEx(self, new IntPtr(-1), new IntPtr(-1), 0);
        }
        catch { }
    }

    /// <summary>
    /// 深度自瘦身（用户手动点击「清理内存」时调用）：修剪瞬态渲染缓存 + 压缩 LOH/Gen2 GC + 收缩本进程工作集。
    /// </summary>
    public static void TrimSelfWorkingSet()
    {
        try
        {
            Island.App.Controls.RenderKit.TrimCaches();
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            // 使用当前进程伪句柄 (-1)，避免 Process.GetCurrentProcess().Handle 分配未释放的内核句柄
            IntPtr self = new IntPtr(-1);
            EmptyWorkingSet(self);
            SetProcessWorkingSetSizeEx(self, new IntPtr(-1), new IntPtr(-1), 0);
        }
        catch { }
    }

    private const uint ProcessSetQuotaAndQueryLimited = 0x0100 | 0x1000;

    /// <summary>真正的清理动作（跑在后台线程）：并发防重入 + 自瘦身 + 仅以最小权限 (0x1100) 收缩用户进程工作集，严禁 PROCESS_ALL_ACCESS 触发游戏反作弊。</summary>
    private static long RunMemoryCleanup()
    {
        if (System.Threading.Interlocked.CompareExchange(ref _cleaning, 1, 0) != 0)
            return 0;
        try
        {
            long before = AvailableMB();
            TrimSelfWorkingSet();
            int selfId = Environment.ProcessId;
            foreach (var p in System.Diagnostics.Process.GetProcesses())
            {
                int pid;
                try { pid = p.Id; }
                catch { continue; }
                finally { p.Dispose(); }

                if (pid <= 4 || pid == selfId) continue;
                IntPtr hProc = Island.Native.NativeMethods.OpenProcess(ProcessSetQuotaAndQueryLimited, false, (uint)pid);
                if (hProc == IntPtr.Zero) continue;
                try { EmptyWorkingSet(hProc); }
                catch { }
                finally { Island.Native.NativeMethods.CloseHandle(hProc); }
            }
            return Math.Max(0, AvailableMB() - before);
        }
        finally
        {
            System.Threading.Volatile.Write(ref _cleaning, 0);
        }
    }

    /// <summary>零分配 Win32 GlobalMemoryStatusEx 读取当前可用物理内存（MB），替代高开销的 PerformanceCounter。</summary>
    private static long AvailableMB()
        => Island.Native.NativeMethods.TryGetMemoryStatus(out var ms)
            ? (long)(ms.ullAvailPhys / (1024UL * 1024UL))
            : 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(
        IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize, uint flags);

    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    // ---------- 网卡枚举（设置中心手动选网卡用） ----------

    /// <summary>本机物理网卡列表（含接口类型与状态：WLAN 开关靠它认出当前在用的无线适配器）。</summary>
    public static List<(string Id, string Name, System.Net.NetworkInformation.NetworkInterfaceType Type, System.Net.NetworkInformation.OperationalStatus Status)> GetNetworkAdapters()
    {
        var list = new List<(string, string, System.Net.NetworkInformation.NetworkInterfaceType, System.Net.NetworkInformation.OperationalStatus)>
        {
            ("", "自动（聚合所有物理网卡）",
                System.Net.NetworkInformation.NetworkInterfaceType.Unknown,
                System.Net.NetworkInformation.OperationalStatus.Unknown)
        };
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                    or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                list.Add((nic.Id, nic.Name, nic.NetworkInterfaceType, nic.OperationalStatus));
            }
        }
        catch { }
        return list;
    }

    public static void OpenSettings(string page)
    {
        try
        {
            string uri = page switch
            {
                "network" => "ms-settings:network",
                "sound" => "ms-settings:sound",
                "display" => "ms-settings:display",
                "power" => "ms-settings:powersleep",
                "nightlight" => "ms-settings:nightlight",
                _ => "ms-settings:",
            };
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            { FileName = uri, UseShellExecute = true });
        }
        catch { }
    }
}
