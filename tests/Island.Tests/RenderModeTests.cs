using System.Windows.Interop;
using Island.App.Services;

namespace Island.Tests;

/// <summary>
/// WPF 渲染模式开关：默认软件渲染（PERF.md 2026-12-15 整机对比），关掉后不碰 WPF 的出厂值。
/// ProcessRenderMode 是进程级静态量，每段断言前先复位成 WPF 的默认值。
/// </summary>
internal static class RenderModeTests
{
    public static void Run(Action<string, bool> check)
    {
        System.Windows.Media.RenderOptions.ProcessRenderMode = RenderMode.Default;
        RenderModeSetting.Apply(new Settings { SoftwareRender = true });
        check("SoftwareRender=true 时切到软件渲染",
            System.Windows.Media.RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly);

        System.Windows.Media.RenderOptions.ProcessRenderMode = RenderMode.Default;
        RenderModeSetting.Apply(new Settings { SoftwareRender = false });
        check("SoftwareRender=false 时保持 WPF 默认的硬件渲染",
            System.Windows.Media.RenderOptions.ProcessRenderMode == RenderMode.Default);

        System.Windows.Media.RenderOptions.ProcessRenderMode = RenderMode.Default;
        RenderModeSetting.Apply(new Settings { SoftwareRender = false }, forceSoftware: true);
        check("forceSoftware=true（渲染线程自愈重启）强制回退软件渲染",
            System.Windows.Media.RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly);
    }
}
