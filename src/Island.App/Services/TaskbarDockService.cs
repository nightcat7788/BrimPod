using System;
using System.Windows;
using static Island.Native.NativeMethods;

namespace Island.App.Services;

/// <summary>主屏底部任务栏左右空隙几何快照（物理像素转换至 DIP）。</summary>
public readonly record struct TaskbarGaps(
    Rect TaskbarRect,
    Rect LeftGap,
    Rect RightGap,
    bool HasTaskbar);

/// <summary>
/// 零注入纯 Win32 任务栏空隙探测器：
/// 仅读取 Shell_TrayWnd 与 TrayNotifyWnd / ReBarWindow32 / Start / Widgets 矩形，
/// 不向 explorer.exe 注入 DLL，不修改任务栏窗口列表。
/// </summary>
public static class TaskbarDockService
{
    private static long _cacheTick;
    private static double _cacheScale;
    private static TaskbarGaps _cachedGaps;

    public static TaskbarGaps DetectPrimaryGaps(double dpiScale, bool force = false)
    {
        double scale = Math.Max(0.5, dpiScale);
        long nowTick = Environment.TickCount64;
        if (!force && Math.Abs(scale - _cacheScale) < 0.01 && nowTick - _cacheTick < 500)
            return _cachedGaps;

        var result = DetectPrimaryGapsCore(scale);
        _cacheScale = scale;
        _cacheTick = nowTick;
        _cachedGaps = result;
        return result;
    }

    private static TaskbarGaps DetectPrimaryGapsCore(double scale)
    {
        IntPtr tray = FindWindow("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero || !GetWindowRect(tray, out RECT tr))
            return default;

        double tbL = tr.Left / scale;
        double tbT = tr.Top / scale;
        double tbR = tr.Right / scale;
        double tbB = tr.Bottom / scale;
        double tbW = tbR - tbL;
        double tbH = tbB - tbT;
        if (tbW < 300 || tbH < 24 || tbH > 120)
            return default;

        var tbRect = new Rect(tbL, tbT, tbW, tbH);

        // 右侧系统托盘区左边界
        double rightStop = tbR - 12;
        IntPtr notify = FindWindowEx(tray, IntPtr.Zero, "TrayNotifyWnd", null);
        if (notify != IntPtr.Zero && GetWindowRect(notify, out RECT nr) && nr.Left > tr.Left)
            rightStop = Math.Min(rightStop, (nr.Left / scale) - 6);

        // 左侧开始/小组件边界（Win11 居中任务栏时左侧通常有大片空白）
        double leftStart = tbL + 8;
        IntPtr startBtn = FindWindowEx(tray, IntPtr.Zero, "Start", null);
        if (startBtn != IntPtr.Zero && GetWindowRect(startBtn, out RECT sr) && sr.Right > tr.Left)
            leftStart = Math.Max(leftStart, (sr.Right / scale) + 6);

        // 任务栏图标容器（ReBarWindow32 / MSTaskSwWClass）：Win11 上可能宽于实际图标， conservative 取可用侧空隙
        double midLeft = tbL + tbW * 0.25;
        double midRight = tbR - tbW * 0.25;
        IntPtr rebar = FindWindowEx(tray, IntPtr.Zero, "ReBarWindow32", null);
        if (rebar != IntPtr.Zero && GetWindowRect(rebar, out RECT rr) && rr.Right > rr.Left)
        {
            double rebarL = rr.Left / scale;
            double rebarR = rr.Right / scale;
            // Win10 左对齐任务栏：ReBar 占据左侧直到托盘；Win11 居中任务栏左侧留有小组件/空白
            if (rebarL - leftStart >= 140)
            {
                midLeft = rebarL - 6;
            }
            if (rightStop - rebarR >= 140)
            {
                midRight = rebarR + 6;
            }
            else if (rebarR - rebarL < tbW * 0.55)
            {
                // 保守兜底：在居中或图标较少时留出右托盘旁紧凑空隙（不压住托盘）
                midRight = Math.Max(tbL + tbW * 0.62, rightStop - 220);
            }
        }

        // Win11 小组件区：避开最左 160px
        double safeLeftStart = Math.Max(leftStart, tbL + 168);
        var leftGap = midLeft > safeLeftStart + 30
            ? new Rect(safeLeftStart, tbT, midLeft - safeLeftStart, tbH)
            : Rect.Empty;
        var rightGap = rightStop > midRight + 30
            ? new Rect(midRight, tbT, rightStop - midRight, tbH)
            : Rect.Empty;

        return new TaskbarGaps(tbRect, leftGap, rightGap, true);
    }

    /// <summary>检测物理光标是否落入任务栏左/右空隙附近（用于拖拽吸附预览）。</summary>
    public static string? HitTestSide(Point cursorDip, double dpiScale, out TaskbarGaps gaps, bool force = false)
    {
        gaps = DetectPrimaryGaps(dpiScale, force);
        if (!gaps.HasTaskbar) return null;
        if (cursorDip.Y < gaps.TaskbarRect.Top - 12 || cursorDip.Y > gaps.TaskbarRect.Bottom + 4)
            return null;

        if (!gaps.LeftGap.IsEmpty && cursorDip.X >= gaps.LeftGap.Left - 24 && cursorDip.X <= gaps.LeftGap.Right + 24)
            return "left";
        if (!gaps.RightGap.IsEmpty && cursorDip.X >= gaps.RightGap.Left - 24 && cursorDip.X <= gaps.RightGap.Right + 24)
            return "right";
        return null;
    }
}
