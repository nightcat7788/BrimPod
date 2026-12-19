using System;
using System.Runtime.Versioning;

namespace Island.Native;

/// <summary>
/// 通过 PDH 的 "GPU Engine" 计数器聚合 GPU 3D 使用率（纯系统 API，无需驱动）。
/// 首次构造会枚举计数器实例，代价略高，只在启动时做一次。
/// 不同显卡/驱动计数器名称可能不同，读不到时优雅返回 0，不让采样崩掉。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class CounterSampleCache : IDisposable
{
    private PdhWildcardQuery? _engines;
    private string _name = "";

    public string Name => _name;

    public CounterSampleCache()
    {
        try
        {
            var query = new PdhWildcardQuery();
            // 先只查 3D 引擎：PDH 接受部分通配符，实例数从 540+ 降到约 150，一轮读取约 0.67 ms → 0.36 ms
            // （2026-12-15 交错对照实测；取值口径不变：非 3D 实例本来就会被过滤掉）。
            // 系统不接受部分通配符时回落到全量通配符，行为与旧版一致。
            if (query.Open(@"\GPU Engine(*engtype_3D)\Utilization Percentage")
                || query.Open(@"\GPU Engine(*)\Utilization Percentage"))
            {
                _engines = query;
                _name = GuessGpuName();
                return;
            }
            query.Dispose();
        }
        catch { /* 没有 GPU Engine 计数器（如旧 WDDM 驱动）→ 返回 0，不再调 PerformanceCounterCategory 触发 24MB Perflib 注册表加载 */ }

        _name = GuessGpuName();
    }

    public double ReadGpuUsage()
    {
        return _engines is not null ? _engines.ReadMaxByAdapter("engtype_3D", 100) : 0;
    }

    public void Dispose()
    {
        _engines?.Dispose();
        _engines = null;
    }

    private static string GuessGpuName()
    {
        string? fallback = null;
        // 优先直读显卡驱动类注册表（~0.05ms、零 WMI COM 进程与内存加载开销）
        try
        {
            using var cls = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}", writable: false);
            if (cls is not null)
            {
                foreach (string subName in cls.GetSubKeyNames())
                {
                    if (subName.Length != 4 || !char.IsDigit(subName[0])) continue;
                    using var sub = cls.OpenSubKey(subName, writable: false);
                    string? n = (sub?.GetValue("DriverDesc") as string)?.Trim();
                    if (string.IsNullOrEmpty(n)) continue;
                    if (IsFilteredDisplayAdapter(n)) continue;
                    if (IsLikelyDiscreteGpu(n)) return n;
                    fallback ??= n;
                }
                if (!string.IsNullOrEmpty(fallback)) return fallback;
            }
        }
        catch { }

        try
        {
            using var search = new System.Management.ManagementObjectSearcher(
                "SELECT Name FROM Win32_VideoController");
            using var results = search.Get();
            foreach (System.Management.ManagementBaseObject obj in results)
            {
                using (obj)
                {
                    string? n = obj["Name"]?.ToString()?.Trim();
                    if (string.IsNullOrEmpty(n) || IsFilteredDisplayAdapter(n)) continue;

                    // 双显卡笔记本优先返回独立显卡名（与 ReadGpuUsage 取最忙显卡口径对齐）
                    if (IsLikelyDiscreteGpu(n))
                        return n;
                    fallback ??= n;
                }
            }
        }
        catch { /* WMI 不可用就用默认名 */ }
        return fallback ?? "GPU";
    }

    private static bool IsFilteredDisplayAdapter(string n)
        => n.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Basic Display", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Remote Display", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Indirect", StringComparison.OrdinalIgnoreCase);

    private static bool IsLikelyDiscreteGpu(string name)
    {
        if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            || name.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
            || name.Contains("RTX", StringComparison.OrdinalIgnoreCase)
            || name.Contains("GTX", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Quadro", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Intel(R) Arc", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }
}
