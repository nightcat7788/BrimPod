using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using static Island.Native.NativeMethods;

namespace Island.Native;

public enum ForegroundKind
{
    Desktop,
    Maximized,
    Borderless,
    Fullscreen,
    Other,
}

/// <summary>前台窗口状态的快照，用来决定岛屿是否隐藏 / 缩小成指示条。</summary>
public sealed record ScreenContext
{
    public ForegroundKind Kind { get; init; }
    public bool Exclusive { get; init; }
    public string ProcessName { get; init; } = "";
    /// <summary>前台窗口标题（活动窗口视图用）。</summary>
    public string Title { get; init; } = "";
    public IntPtr Handle { get; init; }

    /// <summary>前台是否处于会被游戏/视频打扰的状态：独占全屏或无边框全屏。</summary>
    public bool IsDistracting =>
        Exclusive || Kind == ForegroundKind.Fullscreen || Kind == ForegroundKind.Borderless;
}

/// <summary>检测前台窗口是否全屏/最大化，参考 BrimDeck/WindowsHost.Detect。</summary>
public static class ForegroundDetector
{
    public static ScreenContext Detect()
    {
        IntPtr hwnd = GetForegroundWindow();
        var ctx = new ScreenContext { Handle = hwnd };

        bool exclusive = SHQueryUserNotificationState(out int qns) == 0 && IsExclusiveState(qns);

        ForegroundKind kind = ForegroundKind.Other;
        string proc = "";
        string title = "";

        if (hwnd != IntPtr.Zero)
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != 0) proc = TryGetProcessName(pid);

            string className = GetClass(hwnd);
            title = GetTitle(hwnd);

            bool hasBounds = false;
            RECT frame = default;
            if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out frame, Marshal.SizeOf<RECT>()) == 0)
                hasBounds = true;
            else if (GetWindowRect(hwnd, out frame))
                hasBounds = true;

            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            bool hasMonitor = monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref mi)
                              && mi.rcMonitor.Right > mi.rcMonitor.Left
                              && mi.rcMonitor.Bottom > mi.rcMonitor.Top;

            bool fillsMonitor = false;
            bool coversTaskbar = false;
            if (hasBounds && hasMonitor)
            {
                RECT m = mi.rcMonitor;
                RECT w = mi.rcWork;
                fillsMonitor = frame.Left <= m.Left + 2 && frame.Top <= m.Top + 2 &&
                               frame.Right >= m.Right - 2 && frame.Bottom >= m.Bottom - 2;
                // 若当前显示器存在可见任务栏（工作区小于整屏），而前景窗口仍铺满整屏，说明它覆盖了任务栏（真全屏/游戏）
                bool hasTaskbarInset = w.Left > m.Left || w.Top > m.Top || w.Right < m.Right || w.Bottom < m.Bottom;
                coversTaskbar = hasTaskbarInset && fillsMonitor;
            }

            uint style = (uint)GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            bool hasCaption = (style & WS_CAPTION) == WS_CAPTION;
            bool zoomed = IsZoomed(hwnd);
            kind = ClassifyWindow(className, proc, title, exclusive, fillsMonitor, zoomed, hasCaption, coversTaskbar);
        }
        else if (exclusive)
        {
            kind = ForegroundKind.Fullscreen;
        }

        return ctx with { Kind = kind, Exclusive = exclusive, ProcessName = proc, Title = title };
    }

    // QUNS_BUSY 在退出 F11 后仍可能持续返回。普通忙碌状态由前台窗口实际覆盖范围判断。
    internal static bool IsExclusiveState(int state)
        => state is QUNS_RUNNING_D3D_FULL_SCREEN or QUNS_PRESENTATION_MODE;

    /// <summary>纯分类逻辑（供单测验证桌面/全屏游戏与视频/最大化判定）。</summary>
    internal static ForegroundKind ClassifyWindow(
        string className, string processName, string title,
        bool exclusive, bool fillsMonitor, bool zoomed,
        bool hasCaption = true, bool coversTaskbar = false)
    {
        if (IsShellDesktopWindow(className, processName, title))
            return ForegroundKind.Desktop;
        if (exclusive)
            return ForegroundKind.Fullscreen;
        // 非桌面窗口铺满整块显示器，满足以下任一即视为无边框全屏（触发避让隐藏）：
        // 1. 非 Zoomed（浏览器 F11 / HTML5 全屏视频 / 常规无边框游戏）；
        // 2. 无标题栏样式（部分游戏以 WS_POPUP + SW_MAXIMIZE 启动无边框全屏，IsZoomed 也为 true）；
        // 3. 覆盖了可见任务栏（普通最大化窗口止步于 rcWork，不会压住非自动隐藏任务栏）。
        if (fillsMonitor && (!zoomed || !hasCaption || coversTaskbar))
            return ForegroundKind.Borderless;
        if (zoomed)
            return ForegroundKind.Maximized;
        return ForegroundKind.Other;
    }

    private static bool IsShellDesktopWindow(string className, string processName, string title)
    {
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            return true;
        return processName.Equals("explorer", StringComparison.OrdinalIgnoreCase)
               && (string.IsNullOrEmpty(title) || title == "Program Manager");
    }

    private static string GetTitle(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        int len = GetWindowText(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : "";
    }

    private static string GetClass(IntPtr hwnd)
    {
        var sb = new StringBuilder(128);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : "";
    }

    private static string TryGetProcessName(uint pid)
    {
        string path = NativeMethods.QueryProcessImagePath((int)pid);
        if (path.Length > 0) return Path.GetFileNameWithoutExtension(path);
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch { return ""; }
    }
}
