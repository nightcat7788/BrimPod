namespace Island.Core.Monitoring;

/// <summary>
/// 采样需求位标志（借鉴 BrimDeck ExpandedDemand）：UI 当前实际画了什么，采样器才读什么。
/// 收起态胶囊只有 CPU/内存/网速/磁盘/温度/电量，就不读进程榜、GPU；屏幕页/剪贴板页
/// 看不到监控页，也不读进程榜。"没选中的不读"省掉的是子进程、IOKit 查询和 DDC 总线占用。
/// </summary>
[Flags]
public enum SamplerDemand : int
{
    None = 0,
    Cpu = 1,
    Memory = 2,
    Network = 4,
    Disk = 8,
    Temperatures = 16,
    Battery = 32,
    Gpu = 64,
    Processes = 128,
    CpuFrequency = 256,
    Uptime = 512,
    Cores = 1024,

    /// <summary>收起态胶囊显示的全部项（与 macOS 版共用，含磁盘：小形象"晕眩"表情要读磁盘活动）。</summary>
    Collapsed = Cpu | Memory | Network | Disk | Temperatures | Battery,
    /// <summary>Windows 轻量态（clock / media / devices 等不画磁盘的视图）：再省掉 PDH 磁盘计数器。</summary>
    Light = Cpu | Memory | Network | Temperatures | Battery,
    /// <summary>信息胶囊（combo）额外需要 GPU 与磁盘——它要画 GPU/磁盘表盘。
    /// GPU 采样要起 ioreg/PDH，所以只在用户真的切到 combo 视图时才读。</summary>
    Combo = Cpu | Memory | Network | Disk | Temperatures | Battery | Gpu,
    /// <summary>仪表盘（dash）：占用组里有 GPU 与磁盘占用率，所以也需要 GPU/磁盘采样。</summary>
    Dash = Cpu | Memory | Network | Disk | Temperatures | Battery | Gpu,
    /// <summary>展开到监控页时的全部项。</summary>
    MonitorPage = Collapsed | Disk | Gpu | Processes | CpuFrequency | Uptime | Cores,
}

/// <summary>
/// 采样器防重入门禁。System.Timers.Timer 可在线程池并发触发，慢采样必须跳过而不是叠加。
/// 测试工程链接本文件，可直接验证并发入口只有一个。
/// </summary>
internal sealed class SamplerReentrancyGuard
{
    private int _active;

    public bool TryEnter() => Interlocked.CompareExchange(ref _active, 1, 0) == 0;
    public void Exit() => Interlocked.Exchange(ref _active, 0);
}
