namespace Island.Core.Monitoring;

/// <summary>避让窗口右上角控制按钮的计算结果（DIP）。</summary>
public readonly record struct ButtonAvoidResult(double OffsetX, double OffsetY);

/// <summary>任务栏空隙停靠计算结果（DIP）。</summary>
public readonly record struct TaskbarSlotResult(bool DockedInTaskbar, double Left, double Top, bool FallbackToWorkArea);

/// <summary>
/// 窗口策略纯函数（Windows / macOS 共用，零 UI 依赖，可直接单测）：
/// 1. 全屏 / 最大化隐藏应用白名单匹配；
/// 2. 顶部胶囊避让前景最大化/贴顶窗口右上角控制按钮；
/// 3. 底部任务栏左右空隙停靠与空间不足自动退回工作区。
/// </summary>
public static class WindowPolicy
{
    /// <summary>窗口右上角控制按钮默认保留宽度（最小化 + 最大化 + 关闭 + 边缘留白）。</summary>
    public const double DefaultWindowButtonsWidth = 148.0;

    /// <summary>窗口隐藏和暂停划词翻译共用同一全屏判断，临时告警不改变它。</summary>
    public static bool HideForFullscreen(bool hideFullscreen, bool isDistracting, string? processName, string? whitelist)
        => hideFullscreen && isDistracting && !MatchesProcessWhitelist(processName, whitelist);

    /// <summary>按进程名匹配逗号/分号/换行分隔的白名单（自动剥离路径与 .exe 后缀，忽略大小写）。</summary>
    public static bool MatchesProcessWhitelist(string? processName, string? whitelistRaw)
    {
        if (string.IsNullOrWhiteSpace(processName) || string.IsNullOrWhiteSpace(whitelistRaw))
            return false;
        string target = NormalizeProcessToken(processName);
        if (target.Length == 0) return false;

        foreach (string part in whitelistRaw.Split(new[] { ',', ';', '\r', '\n', '\t' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string entry = NormalizeProcessToken(part);
            if (entry.Length > 0 && string.Equals(target, entry, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static string NormalizeProcessToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim().Trim('"');
        int slash = Math.Max(s.LastIndexOf('\\'), s.LastIndexOf('/'));
        if (slash >= 0 && slash + 1 < s.Length) s = s[(slash + 1)..];
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];
        return s.Trim();
    }

    /// <summary>
    /// 判断前景窗口是否应参与顶部胶囊避让：仅针对同屏贴顶且位于右上角（最大化或紧贴工作区右缘）的真实窗口，
    /// 避免居中胶囊因普通浮窗/左半屏窗口的关闭按钮靠近屏幕中部而左右漂移或下沉。
    /// </summary>
    public static bool IsButtonAvoidCandidate(
        bool isMaximized,
        double windowTop,
        double windowRight,
        double windowWidth,
        double workTop,
        double workRight)
        => windowWidth > 200
           && windowTop <= workTop + 18
           && (isMaximized || windowRight >= workRight - 24);

    /// <summary>
    /// 顶部收起态胶囊自动避让前景窗口右上角关闭/最大化/最小化按钮。
    /// 若胶囊与按钮区在纵向和横向重叠：先尝试向左挪出按钮区，放不下则下移到标题栏下方。
    /// 前景窗口未靠近顶部或无重叠时返回 (0, 0) 自动归位。
    /// </summary>
    public static ButtonAvoidResult ComputeButtonAvoidOffset(
        double capsuleLeft,
        double capsuleWidth,
        double capsuleTop,
        double capsuleHeight,
        double workLeft,
        double workRight,
        double windowRight,
        double windowTop,
        bool windowNearTop,
        double buttonsWidth = DefaultWindowButtonsWidth,
        double margin = 6.0)
    {
        if (!windowNearTop || capsuleWidth <= 0 || capsuleHeight <= 0 || workRight <= workLeft)
            return default;

        double capRight = capsuleLeft + capsuleWidth;
        double capBottom = capsuleTop + capsuleHeight;

        double btnLeft = windowRight - Math.Max(48, buttonsWidth);
        double btnRight = windowRight;
        double btnTop = windowTop;
        double btnBottom = windowTop + 42.0;

        bool overlapX = capRight > btnLeft - margin && capsuleLeft < btnRight;
        bool overlapY = capBottom > btnTop && capsuleTop < btnBottom;
        if (!overlapX || !overlapY)
            return default;

        // 优先向左避开按钮区（不遮挡标题栏右上角关闭键）
        double shiftLeftX = (btnLeft - margin) - capRight;
        if (capsuleLeft + shiftLeftX >= workLeft + margin)
            return new ButtonAvoidResult(shiftLeftX, 0);

        // 左侧空间不足时，下移到标题栏下方并尽量靠右
        double shiftDownY = Math.Max(0, btnBottom + 4.0 - capsuleTop);
        return new ButtonAvoidResult(0, shiftDownY);
    }

    /// <summary>
    /// 计算底部任务栏左/右空隙停靠位置。
    /// 若指定空隙宽度足够（>= capsuleWidth + 8），直接垂直居中嵌入任务栏；
    /// 否则自动退回同侧工作区上沿（空间恢复后再次调用即可回到任务栏）。
    /// </summary>
    public static TaskbarSlotResult ComputeTaskbarSlot(
        string side,
        double capsuleWidth,
        double capsuleHeight,
        double gapLeft,
        double gapRight,
        double taskbarTop,
        double taskbarHeight,
        double workLeft,
        double workRight,
        double workBottom,
        double margin = 6.0)
    {
        bool rightSide = !string.Equals(side, "left", StringComparison.OrdinalIgnoreCase);
        double usableGap = gapRight - gapLeft;
        double needW = capsuleWidth + 8.0;
        if (usableGap >= needW && taskbarHeight >= 24.0)
        {
            double x = rightSide
                ? Math.Max(gapLeft + 4.0, gapRight - capsuleWidth - 4.0)
                : Math.Min(gapRight - capsuleWidth - 4.0, gapLeft + 4.0);
            double y = taskbarTop + (taskbarHeight - capsuleHeight) / 2.0;
            return new TaskbarSlotResult(true, x, y, false);
        }

        // 空间不足：自动退回同侧工作区底边上方
        double fx = rightSide
            ? Math.Max(workLeft + margin, workRight - capsuleWidth - margin)
            : Math.Min(workRight - capsuleWidth - margin, workLeft + margin);
        double fy = workBottom - capsuleHeight - margin;
        return new TaskbarSlotResult(false, fx, fy, true);
    }
}
