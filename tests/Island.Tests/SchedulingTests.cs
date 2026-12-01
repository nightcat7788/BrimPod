using Island.Core.Monitoring;

namespace Island.Tests;

/// <summary>帧调度与按需采样决策：防止"静止态又被拉回高帧率 / 收起态又采全量"的回归。</summary>
internal static class SchedulingTests
{
    public static void Run(Action<string, bool> check)
    {
        check("弹簧/活动中帧间隔 250ms（高刷由 Rendering 驱动）",
            IslandScheduling.FrameIntervalMs(true, true, true, true, false, "pet") == 250);
        check("媒体律动播放中 33ms",
            IslandScheduling.FrameIntervalMs(false, true, false, false, false, "media") == 33);
        check("小形象交互 33ms、平静慢呼吸 100ms",
            IslandScheduling.FrameIntervalMs(false, false, true, true, false, "pet") == 33
            && IslandScheduling.FrameIntervalMs(false, false, true, false, false, "pet") == 100);
        check("收起时间胶囊 250ms 检测跳秒",
            IslandScheduling.FrameIntervalMs(false, false, false, false, false, "clock") == 250);
        check("combo/dash 静止态与展开静止态 500ms",
            IslandScheduling.FrameIntervalMs(false, false, false, false, false, "combo") == 500
            && IslandScheduling.FrameIntervalMs(false, false, false, false, false, "dash") == 500
            && IslandScheduling.FrameIntervalMs(false, false, false, false, true, "clock") == 500);

        check("展开监控页（openP>0.3）请求全量",
            IslandScheduling.SelectDemand(true, 0.8, true, "combo") == SamplerDemand.MonitorPage);
        check("展开动画初期（openP≤0.3）不提前拉起全量",
            IslandScheduling.SelectDemand(true, 0.2, true, "combo") != SamplerDemand.MonitorPage);
        check("展开非监控页只要轻量项",
            IslandScheduling.SelectDemand(true, 1.0, false, "combo") == SamplerDemand.Light);
        check("收起 pet 带磁盘（晕眩表情）",
            IslandScheduling.SelectDemand(false, 0, false, "pet").HasFlag(SamplerDemand.Disk));
        check("收起 monitor 胶囊带逐核",
            IslandScheduling.SelectDemand(false, 0, false, "monitor").HasFlag(SamplerDemand.Cores));
        check("收起 combo/dash 带 GPU 与磁盘、不带进程榜",
            IslandScheduling.SelectDemand(false, 0, false, "combo") == SamplerDemand.Dash
            && !SamplerDemand.Dash.HasFlag(SamplerDemand.Processes));
        check("收起 clock/media 只要轻量项",
            IslandScheduling.SelectDemand(false, 0, false, "clock") == SamplerDemand.Light
            && IslandScheduling.SelectDemand(false, 0, false, "media") == SamplerDemand.Light);
    }
}
