namespace Island.App.Services;

/// <summary>
/// 按设置选择 WPF 的渲染模式。必须在创建任何窗口之前调用（App 启动时紧跟在加载设置之后）。
/// 默认走软件渲染：硬件渲染下分层窗口每帧都要先从显卡回读再 UpdateLayeredWindow，小窗口固定约 3 ms/帧，
/// 还会把显卡驱动整套加载进进程。整机对比（PERF.md 2026-12-15）：收起态 CPU 52.7 → 36.0 ms/s，
/// 私有内存约 122 → 53 MB。个别机器上如果展开面板不够流畅，把 settings.json 的 SoftwareRender
/// 设为 false 即可退回硬件渲染（重启生效）。
/// </summary>
internal static class RenderModeSetting
{
    public static void Apply(Settings settings)
    {
        if (settings.SoftwareRender)
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
    }
}
