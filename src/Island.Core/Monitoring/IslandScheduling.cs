namespace Island.Core.Monitoring;

/// <summary>
/// 岛体帧调度与按需采样的纯决策函数（无 UI 依赖，可单测）。
/// 宿主每帧把当前状态喂进来，拿到帧间隔与采样需求；状态没变时宿主不重复下发。
/// </summary>
public static class IslandScheduling
{
    /// <summary>
    /// 帧间隔（毫秒）：
    ///   弹簧/临时活动 → 250（此时高刷由 CompositionTarget.Rendering 驱动，计时器只做兜底）；
    ///   媒体律动播放中 → 33；小形象交互/眨眼/视线跟随 → 33，平静慢呼吸（约 1 像素起伏）→ 100；
    ///   收起时间胶囊 → 250（检测跳秒）；其余静止态 → 500（重绘由数据事件驱动）。
    /// </summary>
    public static int FrameIntervalMs(bool busy, bool mediaFrames, bool petFrames, bool petActive,
        bool expanded, string compactView)
    {
        if (busy) return 250;
        if (mediaFrames) return 33;
        if (petFrames) return petActive ? 33 : 100;
        if (!expanded && compactView == "clock") return 250;
        return 500;
    }

    /// <summary>
    /// 采样需求：展开监控页拿全量；收起态按胶囊实际画的内容裁剪。
    /// pet 要磁盘活动（晕眩表情），monitor 胶囊要逐核柱，dash/combo 要 GPU 与磁盘环，
    /// clock / media / devices / clipboard / window 以及展开的非监控页只要轻量项。
    /// </summary>
    public static SamplerDemand SelectDemand(bool expanded, double openProgress, bool monitorPageActive, string compactView)
    {
        if (openProgress > 0.3 && monitorPageActive) return SamplerDemand.MonitorPage;
        if (expanded) return SamplerDemand.Light;
        return compactView switch
        {
            "monitor" => SamplerDemand.Dash | SamplerDemand.Cores,
            "dash" or "combo" => SamplerDemand.Dash,
            "pet" => SamplerDemand.Collapsed,
            _ => SamplerDemand.Light,
        };
    }
}
