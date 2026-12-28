using Avalonia;
using Avalonia.Media;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.Avalonia;

/// <summary>
/// IslandCanvas 的 AI 额度与本地 Token 统计渲染部分（与 Windows WPF 版 AiQuotaPage / IslandCanvas 视觉与功能 100% 对齐）：
/// - 收起态 ai 胶囊：单环或 2~3 层同心嵌套环（外→内按短→长周期）+ 可选工具首字母 + 70%/90% 分级色；
/// - 展开态「额度」页：每页最多 4 列并排（超 4 列支持翻页与滚轮），上半配额进度条+倒计时，下半今日/7日 Token 与估算费用；
/// - 点击任意列进入「模型明细」子页（支持今日 / 7日 / 30日切换）。
/// </summary>
public sealed partial class IslandCanvas
{
    private const int QuotaColsPerPage = 4;

    private IReadOnlyList<QuotaColumnSnapshot> _aiQuotaSnapshots = Array.Empty<QuotaColumnSnapshot>();
    public IReadOnlyList<QuotaColumnSnapshot> AiQuotaSnapshots
    {
        get => _aiQuotaSnapshots;
        set { _aiQuotaSnapshots = value; Dirty = true; }
    }

    private bool _aiShowRemaining;
    public bool AiShowRemaining { get => _aiShowRemaining; set { if (_aiShowRemaining != value) { _aiShowRemaining = value; Dirty = true; } } }

    private bool _aiNestedRings = true;
    public bool AiNestedRings { get => _aiNestedRings; set { if (_aiNestedRings != value) { _aiNestedRings = value; Dirty = true; } } }

    private bool _aiRingLetters = true;
    public bool AiRingLetters { get => _aiRingLetters; set { if (_aiRingLetters != value) { _aiRingLetters = value; Dirty = true; } } }

    private int _aiQuotaWarningPercent = 70;
    public int AiQuotaWarningPercent
    {
        get => _aiQuotaWarningPercent;
        set { int v = Math.Clamp(value, 30, 95); if (_aiQuotaWarningPercent != v) { _aiQuotaWarningPercent = v; Dirty = true; } }
    }

    private int _aiQuotaCriticalPercent = 90;
    public int AiQuotaCriticalPercent
    {
        get => _aiQuotaCriticalPercent;
        set { int v = Math.Clamp(value, 50, 99); if (_aiQuotaCriticalPercent != v) { _aiQuotaCriticalPercent = v; Dirty = true; } }
    }

    private Color QuotaSeverityColor(QuotaWindow? window, double? targetAmount, Color normal, Palette pal)
    {
        if (window is null) return normal;
        return window.ComputeSeverity(targetAmount, _aiQuotaWarningPercent, _aiQuotaCriticalPercent) switch
        {
            QuotaSeverity.Critical => pal.Up,
            QuotaSeverity.Warning => pal.Warning,
            _ => normal,
        };
    }

    public event Action? QuotaRefreshRequested;
    public event Action? QuotaSettingsRequested;

    private int _quotaPageIndex;
    private string? _quotaDetailColId;
    private int _quotaDetailRange = 1; // 0=今日, 1=7日, 2=30日

    private Rect _qRefreshBtn, _qSettingsBtn, _qPrevBtn, _qNextBtn, _qBackBtn;
    private readonly Rect[] _qRangeBtns = new Rect[3];
    private readonly List<(Rect Box, string ColId)> _qCardRects = new();

    public double MeasureAiQuotaWidth()
    {
        var pal = Palette;
        var snaps = _aiQuotaSnapshots;
        if (snaps.Count == 0)
            return RenderKit.Text("AI 额度", 11.5, pal.Text, true).WidthIncludingTrailingWhitespace + 36;

        int n = Math.Min(4, snaps.Count);
        double ringD = _aiNestedRings ? 24 : 18;
        double w = 28;
        for (int i = 0; i < n; i++)
        {
            if (i > 0) w += 12;
            string val = FormatAiCompactReadout(snaps[i], _aiShowRemaining);
            w += ringD + 5 + RenderKit.Text(val, 13, pal.Text, true).WidthIncludingTrailingWhitespace;
        }
        return Math.Max(120, Math.Ceiling(w));
    }

    private void DrawAiQuotaCompact(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        var snaps = _aiQuotaSnapshots;
        if (snaps.Count == 0)
        {
            var ft = RenderKit.Text("AI 额度", 11.5, pal.TextDim, true);
            dc.DrawText(ft, new Point(r.X + (r.Width - ft.WidthIncludingTrailingWhitespace) / 2, cy - ft.Height / 2));
            return;
        }

        int n = Math.Min(4, snaps.Count);
        double ringD = _aiNestedRings ? 24 : 18;
        double contentW = 0;
        var texts = new FormattedText[n];
        for (int i = 0; i < n; i++)
        {
            var snap = snaps[i];
            var primary = snap.PrimaryWindow;
            var txtCol = primary is not null
                ? QuotaSeverityColor(primary, snap.Config.TargetAmount, pal.Text, pal)
                : pal.TextDim;
            texts[i] = RenderKit.Text(FormatAiCompactReadout(snap, _aiShowRemaining), 13, txtCol, true);
            if (i > 0) contentW += 12;
            contentW += ringD + 5 + texts[i].WidthIncludingTrailingWhitespace;
        }

        double x = r.X + Math.Max(14, (r.Width - contentW) / 2);
        for (int i = 0; i < n; i++)
        {
            if (i > 0) x += 12;
            var snap = snaps[i];
            var brand = ParseHexColor(snap.Config.EffectiveColorHex, pal.Accent);
            bool showRem = snap.Config.ShowRemaining ?? _aiShowRemaining;
            var center = new Point(x + ringD / 2, cy);
            var rings = snap.SelectRingWindows(_aiNestedRings);

            if (_aiNestedRings && rings.Count >= 2)
            {
                double[] dias = { 24, 17, 10.5 };
                double[] thicks = { 2.3, 2.1, 1.8 };
                for (int ri = 0; ri < Math.Min(3, rings.Count); ri++)
                {
                    var w = rings[ri];
                    double? dp = w?.ComputeDisplayPercent(snap.Config.TargetAmount, showRem);
                    var arcCol = QuotaSeverityColor(w, snap.Config.TargetAmount, brand, pal);
                    RenderKit.Ring(dc, center, dias[ri], thicks[ri], dp.HasValue ? dp.Value / 100.0 : 0, pal.Track, arcCol);
                }
            }
            else
            {
                var w = rings.Count > 0 ? rings[0] : null;
                double? dp = w?.ComputeDisplayPercent(snap.Config.TargetAmount, showRem);
                var arcCol = QuotaSeverityColor(w, snap.Config.TargetAmount, brand, pal);
                RenderKit.Ring(dc, center, ringD, 2.4, dp.HasValue ? dp.Value / 100.0 : 0, pal.Track, arcCol);
            }

            if (_aiRingLetters)
            {
                var lft = RenderKit.Text(snap.Config.EffectiveLetter, _aiNestedRings ? 7.5 : 8.5, pal.Text, true);
                dc.DrawText(lft, new Point(center.X - lft.WidthIncludingTrailingWhitespace / 2, center.Y - lft.Height / 2));
            }

            dc.DrawText(texts[i], new Point(x + ringD + 5, cy - texts[i].Height / 2));
            x += ringD + 5 + texts[i].WidthIncludingTrailingWhitespace;
        }
    }

    public bool HandleQuotaPress(Point pos)
    {
        if (!IsExpanded || Page != "quota") return false;
        if (_qRefreshBtn.Contains(pos)) { QuotaRefreshRequested?.Invoke(); return true; }
        if (_qSettingsBtn.Contains(pos))
        {
            if (QuotaSettingsRequested is not null) QuotaSettingsRequested.Invoke();
            else SettingsRequested?.Invoke();
            return true;
        }

        if (_quotaDetailColId is not null)
        {
            if (_qBackBtn.Contains(pos)) { _quotaDetailColId = null; Dirty = true; return true; }
            for (int i = 0; i < 3; i++)
            {
                if (_qRangeBtns[i].Contains(pos)) { _quotaDetailRange = i; Dirty = true; return true; }
            }
            return false;
        }

        int totalPages = Math.Max(1, (_aiQuotaSnapshots.Count + QuotaColsPerPage - 1) / QuotaColsPerPage);
        if (_qPrevBtn.Contains(pos) && _quotaPageIndex > 0) { _quotaPageIndex--; Dirty = true; return true; }
        if (_qNextBtn.Contains(pos) && _quotaPageIndex + 1 < totalPages) { _quotaPageIndex++; Dirty = true; return true; }

        foreach (var (box, id) in _qCardRects)
        {
            if (box.Contains(pos))
            {
                _quotaDetailColId = id;
                _quotaDetailRange = 1;
                Dirty = true;
                return true;
            }
        }
        return false;
    }

    public bool ScrollQuotaPage(double deltaY)
    {
        if (!IsExpanded || Page != "quota" || _quotaDetailColId is not null) return false;
        int totalPages = Math.Max(1, (_aiQuotaSnapshots.Count + QuotaColsPerPage - 1) / QuotaColsPerPage);
        if (totalPages <= 1) return false;
        int next = Math.Clamp(_quotaPageIndex + (deltaY < 0 ? 1 : -1), 0, totalPages - 1);
        if (next == _quotaPageIndex) return false;
        _quotaPageIndex = next;
        Dirty = true;
        return true;
    }

    private void DrawQuotaPage(DrawingContext dc, Palette pal, Rect r, double contentY)
    {
        _qCardRects.Clear();
        _qPrevBtn = default;
        _qNextBtn = default;
        _qBackBtn = default;

        double left = r.X + 16;
        double width = Math.Max(120, r.Width - 32);
        double height = Math.Max(120, r.Bottom - contentY - 14);
        var snaps = _aiQuotaSnapshots;

        if (_quotaDetailColId is not null)
        {
            var detailSnap = snaps.FirstOrDefault(s => s.Config.Id == _quotaDetailColId);
            if (detailSnap is not null)
            {
                DrawQuotaModelDetail(dc, pal, detailSnap, left, contentY, width, height);
                return;
            }
            _quotaDetailColId = null;
        }

        const double hdrH = 24;
        double rx = left + width;
        _qSettingsBtn = DrawQuotaPill(dc, pal, "配置", rx - 42, contentY + 1, 42, 22, false);
        rx -= 46;
        bool loading = snaps.Any(s => s.IsLoading);
        _qRefreshBtn = DrawQuotaPill(dc, pal, loading ? "刷新中" : "刷新", rx - 48, contentY + 1, 48, 22, false);
        rx -= 52;

        int totalPages = Math.Max(1, (snaps.Count + QuotaColsPerPage - 1) / QuotaColsPerPage);
        _quotaPageIndex = Math.Clamp(_quotaPageIndex, 0, totalPages - 1);
        if (totalPages > 1)
        {
            _qNextBtn = DrawQuotaPill(dc, pal, "›", rx - 22, contentY + 1, 22, 22, false);
            rx -= 24;
            var pgFt = RenderKit.Text($"{_quotaPageIndex + 1}/{totalPages}", 10, pal.TextDim);
            dc.DrawText(pgFt, new Point(rx - pgFt.WidthIncludingTrailingWhitespace - 2, contentY + (hdrH - pgFt.Height) / 2));
            rx -= pgFt.WidthIncludingTrailingWhitespace + 6;
            _qPrevBtn = DrawQuotaPill(dc, pal, "‹", rx - 22, contentY + 1, 22, 22, false);
            rx -= 26;
        }

        // 结构化去重总计胶囊（对齐 Windows v1.3.5 与 I18n 动态翻译正则）
        var totals = QuotaDeduplicator.ComputeUniqueTotals(snaps);
        string summaryStr = I18n.T($"今日 {QuotaFormat.FormatTokens(totals.TodayTokens)} ({QuotaFormat.FormatUsd(totals.TodayCost)}) · 7日 {QuotaFormat.FormatTokens(totals.WeekTokens)} ({QuotaFormat.FormatUsd(totals.WeekCost)})");
        var sumFt = RenderKit.Trimmed(summaryStr, 10.2, pal.Text, Math.Max(110, rx - left - 24), true);
        var sumPill = SafeRect(left, contentY + 1, Math.Min(Math.Max(110, rx - left - 6), sumFt.WidthIncludingTrailingWhitespace + 20), 22);
        dc.DrawRectangle(RenderKit.Faint(pal.Elevated, 0.85), RenderKit.PenOf(pal.Rim, 0.8, 0.55), new RoundedRect(sumPill, 11));
        dc.DrawText(sumFt, new Point(sumPill.X + 10, sumPill.Y + (22 - sumFt.Height) / 2));

        if (snaps.Count == 0)
        {
            var emptyFt = RenderKit.Text("尚未启用任何 AI 工具列，点击右上角「配置」添加或自动探测", 11.5, pal.TextDim);
            dc.DrawText(emptyFt, new Point(left + (width - emptyFt.WidthIncludingTrailingWhitespace) / 2, contentY + height / 2 - emptyFt.Height / 2));
            return;
        }

        int start = _quotaPageIndex * QuotaColsPerPage;
        int count = Math.Min(QuotaColsPerPage, snaps.Count - start);
        const double gap = 8;
        double topY = contentY + hdrH + 8;
        double cardH = Math.Max(120, height - hdrH - 10);
        double cardW = (width - gap * (count - 1)) / count;
        var nowUtc = DateTimeOffset.UtcNow;

        for (int i = 0; i < count; i++)
        {
            var snap = snaps[start + i];
            var box = SafeRect(left + i * (cardW + gap), topY, cardW, cardH);
            DrawQuotaColumnCard(dc, pal, snap, box, nowUtc);
        }
    }

    private void DrawQuotaColumnCard(DrawingContext dc, Palette pal, QuotaColumnSnapshot snap, Rect box, DateTimeOffset nowUtc)
    {
        var brand = ParseHexColor(snap.Config.EffectiveColorHex, pal.Accent);
        bool showRem = snap.Config.ShowRemaining ?? _aiShowRemaining;

        dc.DrawRectangle(RenderKit.Faint(pal.Elevated, 0.90), RenderKit.PenOf(pal.Rim, 0.85, 0.6), new RoundedRect(box, 12));
        dc.DrawRectangle(RenderKit.Faint(brand, pal.IsDark ? 0.08 : 0.06), null,
            new RoundedRect(SafeRect(box.X + 1, box.Y + 1, Math.Max(8, box.Width - 2), 36), 11));
        dc.DrawRectangle(RenderKit.BrushOf(brand), null,
            new RoundedRect(SafeRect(box.X + 12, box.Y + 1, Math.Max(10, box.Width - 24), 2.8), 1.4));

        double pad = 10;
        double innerW = Math.Max(40, box.Width - pad * 2);
        double y = box.Y + 10;

        bool hasBadgeDot = snap.IsStale || !string.IsNullOrEmpty(snap.ErrorMessage);
        var nameFt = RenderKit.Trimmed(snap.Config.EffectiveName, 12, pal.Text, innerW - (hasBadgeDot ? 14 : 0), true);
        dc.DrawText(nameFt, new Point(box.X + pad, y));
        if (hasBadgeDot)
        {
            var dotCol = snap.NextAllowedFetchUtc is not null ? pal.Up : pal.Warning;
            dc.DrawEllipse(RenderKit.BrushOf(dotCol), null, new Point(box.Right - pad - 4, y + nameFt.Height / 2), 3.2, 3.2);
        }
        y += nameFt.Height + 4;

        // 套餐徽章胶囊（对齐 Windows v1.3.5）
        string sub = !string.IsNullOrWhiteSpace(snap.PlanName)
            ? I18n.T(snap.PlanName)
            : I18n.T(!string.IsNullOrWhiteSpace(snap.SourceSubtitle) ? snap.SourceSubtitle : snap.StatusText);
        if (snap.IsStale && snap.UpdatedAtUtc is { } upd)
            sub = $"{sub} · {upd.ToLocalTime():HH:mm}";
        var subFt = RenderKit.Trimmed(sub, 9.2, brand, innerW - 12, true);
        double subPillW = Math.Min(innerW, subFt.WidthIncludingTrailingWhitespace + 12);
        var subPill = SafeRect(box.X + pad, y, subPillW, 16);
        dc.DrawRectangle(RenderKit.Faint(brand, pal.IsDark ? 0.16 : 0.11), null, new RoundedRect(subPill, 8));
        dc.DrawText(subFt, new Point(subPill.X + 6, subPill.Y + (16 - subFt.Height) / 2));
        y += 22;

        const double bottomReserve = 86;
        double quotaBottom = box.Bottom - bottomReserve;
        if (snap.Windows.Count > 0)
        {
            int maxWin = Math.Min(4, snap.Windows.Count);
            double rowH = Math.Min(42, Math.Max(40, quotaBottom - y) / maxWin);
            for (int i = 0; i < maxWin; i++)
            {
                var w = snap.Windows[i];
                double? dispPct = w.ComputeDisplayPercent(snap.Config.TargetAmount, showRem);
                var barColor = QuotaSeverityColor(w, snap.Config.TargetAmount, brand, pal);

                string rightVal = dispPct is { } dp && !w.IsBalance
                    ? $"{dp:0}%{(showRem ? "余" : "")}"
                    : (!string.IsNullOrEmpty(w.ValueText) ? w.ValueText : "--");
                var valFt = RenderKit.Text(rightVal, 10.5, barColor, true);
                var titleFt = RenderKit.Trimmed(I18n.T(w.Title), 10, pal.TextDim, Math.Max(24, innerW - valFt.WidthIncludingTrailingWhitespace - 4), false);
                dc.DrawText(titleFt, new Point(box.X + pad, y));
                dc.DrawText(valFt, new Point(box.Right - pad - valFt.WidthIncludingTrailingWhitespace, y));

                double barY = y + titleFt.Height + 3;
                dc.DrawRectangle(RenderKit.Faint(pal.Track, 0.85), null,
                    new RoundedRect(SafeRect(box.X + pad, barY, innerW, 5.5), 2.75));
                if (dispPct is { } pctVal && pctVal > 0.3)
                {
                    double fillW = Math.Max(5, innerW * Math.Clamp(pctVal / 100.0, 0, 1));
                    dc.DrawRectangle(RenderKit.BrushOf(barColor), null,
                        new RoundedRect(SafeRect(box.X + pad, barY, fillW, 5.5), 2.75));
                }

                string cd = !string.IsNullOrEmpty(w.ResetText) ? w.ResetText : QuotaFormat.FormatCountdown(w.ResetAt, nowUtc);
                if (string.IsNullOrEmpty(cd)) cd = w.SuffixText;
                if (!string.IsNullOrEmpty(cd) && rowH >= 31)
                {
                    var cdFt = RenderKit.Trimmed(I18n.T(cd), 8.8, pal.TextTertiary, innerW, false);
                    dc.DrawText(cdFt, new Point(box.X + pad, barY + 7));
                }
                y += rowH;
            }
        }
        else
        {
            string hint = snap.IsLoading ? "正在读取额度…" : (snap.ErrorMessage ?? snap.StatusText);
            if (string.IsNullOrWhiteSpace(hint)) hint = "暂无配额数据";
            var hintFt = RenderKit.Trimmed(I18n.T(hint), 10, snap.RequiresAuth ? pal.Warning : pal.TextDim, innerW, false);
            dc.DrawText(hintFt, new Point(box.X + pad, y + 6));
        }

        // 嵌入式 Token 统计微盒（消除与底部「模型明细 ›」贴边拥挤）
        double statH = 52;
        double statY = box.Bottom - 22 - statH;
        var statBox = SafeRect(box.X + pad, statY, innerW, statH);
        dc.DrawRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.56 : 0.78),
            RenderKit.PenOf(pal.Rim, 0.7, 0.45), new RoundedRect(statBox, 8));

        double sx = statBox.X + 7;
        double sw = Math.Max(30, statBox.Width - 14);
        DrawQuotaStatRow(dc, pal, "今日", snap.Usage.TodayTotalTokens, snap.Usage.TodayCostUsd, snap.Usage.HasAnyRecord, sx, statBox.Y + 6, sw);
        dc.DrawLine(RenderKit.PenOf(pal.Rim, 0.6, 0.4), new Point(sx, statBox.Y + statH / 2), new Point(statBox.Right - 7, statBox.Y + statH / 2));
        DrawQuotaStatRow(dc, pal, "7日", snap.Usage.WeekTotalTokens, snap.Usage.WeekCostUsd, snap.Usage.HasAnyRecord, sx, statBox.Y + statH / 2 + 5, sw);

        var footFt = RenderKit.Text("模型明细 ›", 9.2, pal.TextTertiary);
        dc.DrawText(footFt, new Point(box.Right - pad - footFt.WidthIncludingTrailingWhitespace, box.Bottom - footFt.Height - 5));

        _qCardRects.Add((box, snap.Config.Id));
    }

    private static void DrawQuotaStatRow(DrawingContext dc, Palette pal, string label, long tokens, double costUsd, bool hasAny, double x, double y, double w)
    {
        var lblFt = RenderKit.Text(label, 9.2, pal.TextDim);
        dc.DrawText(lblFt, new Point(x, y + 1));
        string tokStr = hasAny ? QuotaFormat.FormatTokens(tokens) : "--";
        string costStr = hasAny && costUsd > 0 ? QuotaFormat.FormatUsd(costUsd) : (hasAny ? "$0" : "");
        double rightEdge = x + w;
        if (!string.IsNullOrEmpty(costStr))
        {
            var cFt = RenderKit.Text(costStr, 9.5, pal.Accent, true);
            dc.DrawText(cFt, new Point(rightEdge - cFt.WidthIncludingTrailingWhitespace, y + 1));
            rightEdge -= cFt.WidthIncludingTrailingWhitespace + 6;
        }
        double tokMaxW = Math.Max(20, rightEdge - (x + lblFt.WidthIncludingTrailingWhitespace + 4));
        var tokFt = RenderKit.Trimmed(tokStr, 10.5, pal.Text, tokMaxW, true);
        dc.DrawText(tokFt, new Point(rightEdge - tokFt.WidthIncludingTrailingWhitespace, y));
    }

    private void DrawQuotaModelDetail(DrawingContext dc, Palette pal, QuotaColumnSnapshot snap, double left, double top, double width, double height)
    {
        const double hdrH = 24;
        _qBackBtn = DrawQuotaPill(dc, pal, "← 返回", left, top + 1, 56, 22, false);
        string effectiveName = I18n.TryUi(snap.Config.EffectiveName);
        string detailTitle = I18n.T($"{effectiveName} · 模型明细");
        if (I18n.Current != AppLanguage.ZhCn && detailTitle.EndsWith(" · 模型明细", StringComparison.Ordinal))
            detailTitle = $"{effectiveName} · {I18n.T("模型明细")}";
        var titleFt = RenderKit.Trimmed(detailTitle, 12, pal.Text, Math.Max(80, width - 250), true);
        dc.DrawText(titleFt, new Point(left + 64, top + (hdrH - titleFt.Height) / 2));

        double rx = left + width;
        _qSettingsBtn = default;
        _qRefreshBtn = DrawQuotaPill(dc, pal, "刷新", rx - 42, top + 1, 42, 22, false);
        rx -= 48;
        string[] labels = { "今日", "7日", "30日" };
        for (int i = 2; i >= 0; i--)
        {
            _qRangeBtns[i] = DrawQuotaPill(dc, pal, labels[i], rx - 38, top + 1, 38, 22, _quotaDetailRange == i);
            rx -= 41;
        }

        var card = SafeRect(left, top + hdrH + 8, width, Math.Max(100, height - hdrH - 10));
        dc.DrawRectangle(RenderKit.Faint(pal.Elevated, 0.92), RenderKit.PenOf(pal.Rim, 0.8, 0.55), new RoundedRect(card, 11));

        double pad = 12;
        double y = card.Y + 10;
        double colModelW = card.Width * 0.44;
        double colTokW = card.Width * 0.30;

        dc.DrawText(RenderKit.Text("模型", 10, pal.TextDim, true), new Point(card.X + pad, y));
        dc.DrawText(RenderKit.Text("Token 用量", 10, pal.TextDim, true), new Point(card.X + pad + colModelW, y));
        var chFt = RenderKit.Text("估算费用", 10, pal.TextDim, true);
        dc.DrawText(chFt, new Point(card.Right - pad - chFt.WidthIncludingTrailingWhitespace, y));
        y += 18;
        dc.DrawLine(RenderKit.PenOf(pal.Rim, 0.8, 0.6), new Point(card.X + pad, y), new Point(card.Right - pad, y));
        y += 6;

        var rows = snap.Usage.Models
            .Select(m => (
                m.Model,
                Tokens: _quotaDetailRange == 0 ? m.TodayTokens : (_quotaDetailRange == 1 ? m.WeekTokens : m.MonthTokens),
                Cost: _quotaDetailRange == 0 ? m.TodayCostUsd : (_quotaDetailRange == 1 ? m.WeekCostUsd : m.MonthCostUsd),
                m.HasPricing))
            .Where(r => r.Tokens > 0)
            .OrderByDescending(r => r.Tokens)
            .ToArray();

        if (rows.Length == 0)
        {
            var emptyFt = RenderKit.Text("当前时间范围内暂无该工具的本地会话 Token 记录", 11, pal.TextDim);
            dc.DrawText(emptyFt, new Point(card.X + (card.Width - emptyFt.WidthIncludingTrailingWhitespace) / 2, card.Y + card.Height / 2 - emptyFt.Height / 2));
            return;
        }

        double maxY = card.Bottom - 28;
        long sumTok = 0, maxTok = 1;
        double sumCost = 0;
        foreach (var r in rows) { sumTok += r.Tokens; sumCost += r.Cost; if (r.Tokens > maxTok) maxTok = r.Tokens; }
        var brand = ParseHexColor(snap.Config.EffectiveColorHex, pal.Accent);

        for (int i = 0; i < rows.Length; i++)
        {
            if (y + 26 > maxY) break;
            var r = rows[i];
            if (i % 2 == 1)
                dc.DrawRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.32 : 0.48), null,
                    new RoundedRect(SafeRect(card.X + 6, y, card.Width - 12, 24), 6));
            dc.DrawText(RenderKit.Trimmed(r.Model, 10.8, pal.Text, colModelW - 10, false), new Point(card.X + pad, y + 4));
            dc.DrawText(RenderKit.Trimmed(QuotaFormat.FormatTokens(r.Tokens), 10.5, pal.Text, colTokW - 10, true), new Point(card.X + pad + colModelW, y + 2));

            double barW = Math.Max(40, colTokW - 16);
            double barX = card.X + pad + colModelW;
            dc.DrawRectangle(RenderKit.Faint(pal.Track, 0.55), null, new RoundedRect(SafeRect(barX, y + 17, barW, 3), 1.5));
            dc.DrawRectangle(RenderKit.Faint(brand, 0.85), null,
                new RoundedRect(SafeRect(barX, y + 17, Math.Max(4, barW * (r.Tokens / (double)maxTok)), 3), 1.5));

            string cText = r.HasPricing ? QuotaFormat.FormatUsd(r.Cost) : "仅统计";
            var cFt = RenderKit.Text(cText, 10.8, r.HasPricing ? pal.Accent : pal.TextDim, r.HasPricing);
            dc.DrawText(cFt, new Point(card.Right - pad - cFt.WidthIncludingTrailingWhitespace, y + 4));
            y += 26;
        }

        double fy = card.Bottom - 24;
        dc.DrawLine(RenderKit.PenOf(pal.Rim, 0.8, 0.5), new Point(card.X + pad, fy - 4), new Point(card.Right - pad, fy - 4));
        dc.DrawText(RenderKit.Text(I18n.T($"合计（{rows.Length} 个模型）"), 10, pal.TextDim, true), new Point(card.X + pad, fy));
        dc.DrawText(RenderKit.Text(QuotaFormat.FormatTokens(sumTok), 10.5, pal.Text, true), new Point(card.X + pad + colModelW, fy));
        var fcFt = RenderKit.Text(QuotaFormat.FormatUsd(sumCost), 10.5, pal.Accent, true);
        dc.DrawText(fcFt, new Point(card.Right - pad - fcFt.WidthIncludingTrailingWhitespace, fy));
    }

    private static Rect DrawQuotaPill(DrawingContext dc, Palette pal, string label, double x, double y, double w, double h, bool active)
    {
        var rect = SafeRect(x, y, w, h);
        var bg = active ? RenderKit.Faint(pal.Accent, 0.28) : RenderKit.Faint(pal.Elevated, 0.85);
        var pen = active ? RenderKit.PenOf(pal.Accent, 0.9, 0.7) : RenderKit.PenOf(pal.Rim, 0.8, 0.6);
        dc.DrawRectangle(bg, pen, new RoundedRect(rect, 6));
        var ft = RenderKit.Text(label, 10, active ? pal.Text : pal.TextDim, active);
        dc.DrawText(ft, new Point(rect.X + (rect.Width - ft.WidthIncludingTrailingWhitespace) / 2, rect.Y + (rect.Height - ft.Height) / 2));
        return rect;
    }

    private static string FormatAiCompactReadout(QuotaColumnSnapshot snap, bool globalShowRemaining)
    {
        bool showRem = snap.Config.ShowRemaining ?? globalShowRemaining;
        var primary = snap.PrimaryWindow;
        if (primary is not null)
        {
            double? dp = primary.ComputeDisplayPercent(snap.Config.TargetAmount, showRem);
            if (dp is { } pct && !primary.IsBalance) return $"{pct:0}%";
            if (!string.IsNullOrEmpty(primary.ValueText)) return primary.ValueText;
        }
        if (snap.Usage.HasAnyRecord) return QuotaFormat.FormatTokens(snap.Usage.TodayTotalTokens);
        return "--";
    }

    private static Color ParseHexColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        return Color.TryParse(hex, out var c) ? c : fallback;
    }
}
