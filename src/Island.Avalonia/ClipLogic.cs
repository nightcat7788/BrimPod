using System.Text.RegularExpressions;

namespace Island.Avalonia;

/// <summary>
/// 剪贴板纯逻辑（分类 / 保留策略 / 淘汰规则），**零 Avalonia 依赖**，可被 Island.Tests 直接链接。
///
/// 【2026-12-08 P2-6】原这些类型与 Avalonia 剪贴板轮询混在 ClipboardHistory.cs 里，
/// 导致测试工程（WPF，无法引用 Avalonia）链接不进来，macOS 端 13k 行纯逻辑零覆盖。
/// 现拆出本文件：生产代码行为不变，只把可测部分与 UI 依赖分离。
/// </summary>
public enum ClipKind { Text, Link, Code, Color, Image }

/// <summary>一条剪贴板记录。Text 存原文（点一下才能粘回去），Preview 是单行截断。</summary>
public sealed record ClipItem(DateTime At, string Preview, ClipKind Kind = ClipKind.Text, string Text = "")
{
    /// <summary>图片数据（截图剪贴时才有）。只保留 PNG 字节，展示用缩略。</summary>
    public byte[]? Image { get; init; }
    /// <summary>常驻标记：右键「标记常驻」后不按保留策略清除（对齐 BrimDeck 的「常用」）。
    /// 与「常用」分类是两回事 —— 那个是按内容类型自动归类的。</summary>
    public bool Pinned { get; init; }
    /// <summary>原始文本的行数。多行时在预览末尾标「+N 行」（对齐 BrimDeck）。</summary>
    public int Lines { get; init; } = 1;
    /// <summary>图片文件名（落盘时用）。内存态为 null。</summary>
    public string? ImageFile { get; init; }
}

/// <summary>
/// 剪贴板内容分类（纯启发式，无网络调用）。规则顺序：链接 → 颜色 → 代码 → 文本。
/// 图片暂不识别（Avalonia 剪贴板 API 取位图需额外处理，这轮先只管文本）。
/// </summary>
public static class ClipClassifier
{
    // 颜色：#RGB / #RRGGBB / #RRGGBBAA / rgb(r,g,b) / rgba(r,g,b,a)
    private static readonly Regex ColorHex = new(@"^#([0-9A-Fa-f]{3}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$", RegexOptions.Compiled);
    private static readonly Regex ColorRgb = new(@"^rgba?\(\s*\d{1,3}\s*,\s*\d{1,3}\s*,\s*\d{1,3}\s*(,\s*[\d.]+\s*)?\)$", RegexOptions.Compiled);

    // 代码：行首关键字 或 以 ; { } 结尾
    private static readonly Regex CodeKeyword = new(
        @"^\s*(using\s|import\s|from\s+\S+\s+import|package\s|def\s|class\s|function\s|public\s|private\s|protected\s|static\s|const\s|let\s|var\s|fn\s|pub\s|struct\s|enum\s|interface\s|type\s+\w+\s*=|#include|#define|if\s*\(|for\s*\(|while\s*\(|return\s)",
        RegexOptions.Compiled);

    /// <summary>判断文本类型。</summary>
    public static ClipKind Classify(string text)
    {
        string t = text.Trim();
        if (t.Length == 0) return ClipKind.Text;
        if (!t.Contains('\n') && t.Length <= 2048 && IsLink(t)) return ClipKind.Link;
        if (!t.Contains('\n') && (ColorHex.IsMatch(t) || ColorRgb.IsMatch(t))) return ClipKind.Color;
        return LooksLikeCode(t) ? ClipKind.Code : ClipKind.Text;
    }

    /// <summary>单行、无空白、http(s) 且有 host。</summary>
    public static bool IsLink(string text)
        => !text.Any(char.IsWhiteSpace)
        && Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.Host.Length > 0;

    /// <summary>多行：命中行过半才算代码；单行：需带括号或等号（避免把 "return 餐厅" 误判）。</summary>
    private static bool LooksLikeCode(string t)
    {
        var lines = t.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return false;
        if (lines.Length == 1)
        {
            string l = lines[0];
            if (!CodeKeyword.IsMatch(l)) return false;
            return l.Contains('(') || l.Contains('=') || l.EndsWith(';') || l.EndsWith('{');
        }
        int hits = lines.Count(l => CodeKeyword.IsMatch(l) || l.EndsWith(";") || l.EndsWith("{") || l.EndsWith("}"));
        return hits * 2 >= lines.Length;
    }
}

/// <summary>剪贴板保留策略（纯逻辑，无 Avalonia 依赖）。</summary>
public static class ClipRetention
{
    /// <summary>保留策略的可选值。</summary>
    public static readonly string[] RetentionOptions = { "session", "1d", "7d", "30d" };

    /// <summary>保留期 → 天数；session（不落盘）返回 0。</summary>
    public static int RetentionDays(string retention) => retention switch
    {
        "1d" => 1,
        "7d" => 7,
        "30d" => 30,
        _ => 0,
    };

    /// <summary>
    /// 保留策略的显示标签（设置项用）。走 I18n，4 语言实时切换时不再残留简体中文。
    /// 【2026-12-08 审查 P2-4】原实现直接返回中文字面量。
    /// </summary>
    public static string RetentionLabel(string retention) => retention switch
    {
        "1d" => Island.Core.Monitoring.I18n.T("保留 1 天"),
        "7d" => Island.Core.Monitoring.I18n.T("保留 7 天"),
        "30d" => Island.Core.Monitoring.I18n.T("保留 30 天"),
        _ => Island.Core.Monitoring.I18n.T("退出时清除（纯内存）"),
    };

    /// <summary>默认内存字节预算上限（32 MB）：防止连续高分屏截图在常驻进程中无限囤积原始 PNG 字节。</summary>
    public const long DefaultMaxTotalBytes = 32L * 1024 * 1024;

    /// <summary>
    /// 条数与内存字节上限淘汰：<b>常驻（Pinned）项永不参与</b>，上限只约束非 Pinned 项。
    ///
    /// 【2026-12-08 审查 P1-4】原实现在「全是常驻项」时无条件删末尾，
    /// 把用户明确标记「★ 常驻不淘汰」的条目删掉了，与 UI 文案直接矛盾。
    /// 现改为：非 Pinned 删完后若仍超限，说明全是常驻项 —— 尊重用户选择，保留全部；
    /// 同时对非 Pinned 大图增加总字节上限淘汰（至少保留最新 1 条），避免连续截图撑爆常驻内存。
    /// </summary>
    /// <param name="items">待裁剪列表（就地修改，需调用方自行加锁）。</param>
    /// <param name="maxCount">非 Pinned 项的条数上限。</param>
    /// <param name="maxBytes">总内存字节预算（0 或负数表示不限字节）。</param>
    public static void TrimExcess(List<ClipItem> items, int maxCount, long maxBytes = DefaultMaxTotalBytes)
    {
        int pinnedCount = 0;
        long pinnedBytes = 0;
        long total = 0;
        for (int i = 0; i < items.Count; i++)
        {
            long b = ItemBytes(items[i]);
            total += b;
            if (items[i].Pinned)
            {
                pinnedCount++;
                pinnedBytes += b;
            }
        }

        // 当常驻条目已满或接近上限时，仍为非常驻新复制保留滑动缓冲窗口，且绝不误删 index 0（最新复制项）
        int effectiveMaxCount = Math.Max(maxCount, pinnedCount + Math.Max(1, Math.Min(10, maxCount / 2)));
        for (int idx = items.Count - 1; idx >= 1 && items.Count > effectiveMaxCount; idx--)
        {
            if (!items[idx].Pinned)
            {
                total -= ItemBytes(items[idx]);
                items.RemoveAt(idx);
            }
        }

        if (maxBytes <= 0 || items.Count <= 1) return;
        long effectiveMaxBytes = Math.Max(maxBytes, pinnedBytes + Math.Max(1, maxBytes / 2));
        for (int idx = items.Count - 1; idx >= 1 && total > effectiveMaxBytes; idx--)
        {
            if (items[idx].Pinned) continue;
            total -= ItemBytes(items[idx]);
            items.RemoveAt(idx);
        }
    }

    private static long ItemBytes(ClipItem it)
        => (it.Text?.Length ?? 0) * 2L + (it.Image?.Length ?? 0);

    /// <summary>按保留期清理过期条目（常驻项跳过）。返回被清掉的条数。</summary>
    public static int ApplyRetention(List<ClipItem> items, string retention, DateTime now)
    {
        int days = RetentionDays(retention);
        if (days <= 0) return 0;
        var cut = now.AddDays(-days);
        return items.RemoveAll(it => !it.Pinned && it.At < cut);
    }
}
