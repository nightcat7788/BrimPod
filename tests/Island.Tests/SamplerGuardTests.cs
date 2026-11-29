using Island.Core.Monitoring;

namespace Island.Tests;

/// <summary>macOS 采样防重入门禁：慢采样期间的其他计时器回调必须被跳过。</summary>
internal static class SamplerGuardTests
{
    public static void Run(Action<string, bool> check)
    {
        var guard = new SamplerReentrancyGuard();
        check("首个采样可以进入", guard.TryEnter());

        var contenders = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => guard.TryEnter()))
            .ToArray();
        Task.WaitAll(contenders);
        check("在途采样期间所有并发回调都被拒绝", contenders.All(t => !t.Result));

        guard.Exit();
        check("采样结束后下一轮可以进入", guard.TryEnter());
        guard.Exit();

        // 按需采样门禁：轻量态与胶囊态绝不偷偷拉起逐核/进程榜/频率等高开销采样器
        check("Light 轻量态不请求 GPU/磁盘/逐核/进程榜",
            (SamplerDemand.Light & (SamplerDemand.Gpu | SamplerDemand.Disk | SamplerDemand.Cores | SamplerDemand.Processes | SamplerDemand.CpuFrequency)) == 0);
        check("Collapsed 含磁盘（小形象晕眩表情与 macOS 收起态依赖）但不含逐核/进程榜",
            SamplerDemand.Collapsed.HasFlag(SamplerDemand.Disk)
            && !SamplerDemand.Collapsed.HasFlag(SamplerDemand.Cores)
            && !SamplerDemand.Collapsed.HasFlag(SamplerDemand.Processes));
        check("Dash/Combo 胶囊态请求 GPU 与磁盘但不请求逐核与进程榜",
            SamplerDemand.Dash.HasFlag(SamplerDemand.Gpu)
            && SamplerDemand.Dash.HasFlag(SamplerDemand.Disk)
            && !SamplerDemand.Dash.HasFlag(SamplerDemand.Cores)
            && !SamplerDemand.Dash.HasFlag(SamplerDemand.Processes));
        check("MonitorPage 展开页完整包含 GPU/磁盘/逐核/进程榜/频率",
            SamplerDemand.MonitorPage.HasFlag(SamplerDemand.Gpu)
            && SamplerDemand.MonitorPage.HasFlag(SamplerDemand.Disk)
            && SamplerDemand.MonitorPage.HasFlag(SamplerDemand.Cores)
            && SamplerDemand.MonitorPage.HasFlag(SamplerDemand.Processes)
            && SamplerDemand.MonitorPage.HasFlag(SamplerDemand.CpuFrequency));
    }
}
