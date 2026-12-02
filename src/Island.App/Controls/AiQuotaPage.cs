using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.App.Controls;

/// <summary>
/// 展开面板「额度」页（BrimDeck 式多列卡片 + 点击列进入模型明细子页）：
/// - 主视图：每页最多并排 4 列（&gt;4 列支持左右翻页或滚轮横翻），上半部分显示套餐/多窗口进度条/重置倒计时，
///   下半部分显示今日与 7 日 Token 总量与估算费用；顶部显示去重后的总计与手动刷新/配置按钮。
/// - 模型明细子页：点击任意列进入，按模型展示今日 / 7 日 / 30 日 Token 与费用拆解。
/// 全部画刷与排版复用 RenderKit 冻结缓存，渲染路径零 GC 压力。
/// </summary>
public sealed class AiQuotaPage : FrameworkElement
{
    private const int ColumnsPerPage = 4;
    private static readonly Typeface HintTypeface =
        new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    public Palette? Palette { get; set; }
    public bool ShowRemaining { get; set; }
    public IReadOnlyList<QuotaColumnSnapshot> Snapshots { get; set; } = Array.Empty<QuotaColumnSnapshot>();

    public event Action? RefreshRequested;
    public event Action? SettingsRequested;

    private int _pageIndex;
    private string? _detailColumnId;
    private int _detailRange; // 0=今日, 1=7日, 2=30日

    // 交互热区（绘制时记录，点击时命中）
    private Rect _refreshBtnRect;
    private Rect _settingsBtnRect;
    private Rect _prevBtnRect;
    private Rect _nextBtnRect;
    private Rect _backBtnRect;
    private readonly Rect[] _rangeBtnRects = new Rect[3];
    private readonly List<(Rect Box, string ColumnId, string Tooltip)> _cardRects = new();

    private double _cachedPpd;
    private double Ppd
    {
        get
        {
            if (_cachedPpd > 0) return _cachedPpd;
            try
            {
                double v = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                if (double.IsFinite(v) && v > 0) { _cachedPpd = v; return v; }
            }
            catch { }
            return 1.0;
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (double.IsFinite(newDpi.PixelsPerDip) && newDpi.PixelsPerDip > 0)
            _cachedPpd = newDpi.PixelsPerDip;
    }

    public AiQuotaPage()
    {
        Cursor = Cursors.Arrow;
        MouseLeftButtonUp += OnClick;
        MouseWheel += OnWheel;
        MouseMove += OnMove;
    }

    public void ExitDetailView()
    {
        if (_detailColumnId is not null)
        {
            _detailColumnId = null;
            InvalidateVisual();
        }
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        var pt = e.GetPosition(this);
        bool hand = _refreshBtnRect.Contains(pt) || _settingsBtnRect.Contains(pt)
            || _prevBtnRect.Contains(pt) || _nextBtnRect.Contains(pt)
            || (_detailColumnId is not null && (_backBtnRect.Contains(pt) || _rangeBtnRects.Any(r => r.Contains(pt))));

        string? tip = null;
        if (_detailColumnId is null)
        {
            foreach (var (box, _, t) in _cardRects)
            {
                if (box.Contains(pt))
                {
                    hand = true;
                    tip = t;
                    break;
                }
            }
        }
        Cursor = hand ? Cursors.Hand : Cursors.Arrow;
        if (!Equals(ToolTip, tip)) ToolTip = tip;
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (_detailColumnId is not null) return;
        int totalPages = Math.Max(1, (Snapshots.Count + ColumnsPerPage - 1) / ColumnsPerPage);
        if (totalPages <= 1) return;
        _pageIndex = Math.Clamp(_pageIndex + (e.Delta < 0 ? 1 : -1), 0, totalPages - 1);
        InvalidateVisual();
        e.Handled = true;
    }

    private void OnClick(object sender, MouseButtonEventArgs e)
    {
        var pt = e.GetPosition(this);
        if (_refreshBtnRect.Contains(pt))
        {
            RefreshRequested?.Invoke();
            e.Handled = true;
            return;
        }
        if (_settingsBtnRect.Contains(pt))
        {
            SettingsRequested?.Invoke();
            e.Handled = true;
            return;
        }

        if (_detailColumnId is not null)
        {
            if (_backBtnRect.Contains(pt))
            {
                _detailColumnId = null;
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            for (int i = 0; i < 3; i++)
            {
                if (_rangeBtnRects[i].Contains(pt))
                {
                    _detailRange = i;
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
            }
            return;
        }

        int totalPages = Math.Max(1, (Snapshots.Count + ColumnsPerPage - 1) / ColumnsPerPage);
        if (_prevBtnRect.Contains(pt) && _pageIndex > 0)
        {
            _pageIndex--;
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (_nextBtnRect.Contains(pt) && _pageIndex + 1 < totalPages)
        {
            _pageIndex++;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        foreach (var (box, id, _) in _cardRects)
        {
            if (box.Contains(pt))
            {
                _detailColumnId = id;
                _detailRange = 1; // 默认 7 日模型明细
                InvalidateVisual();
                e.Handled = true;
                return;
            }
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var pal = Palette ?? Palette.Dark;
        double W = ActualWidth, H = ActualHeight;
        if (W < 120 || H < 100) return;
        double ppd = Ppd;

        _cardRects.Clear();
        _prevBtnRect = Rect.Empty;
        _nextBtnRect = Rect.Empty;
        _backBtnRect = Rect.Empty;

        var snaps = Snapshots;
        if (_detailColumnId is not null)
        {
            var detailSnap = snaps.FirstOrDefault(s => s.Config.Id == _detailColumnId);
            if (detailSnap is not null)
            {
                DrawModelDetailView(dc, pal, detailSnap, W, H, ppd);
                return;
            }
            _detailColumnId = null;
        }

        // ---- 顶栏：去重总计 + 翻页 + 刷新 + 配置 ----
        const double headerH = 26;
        var totals = QuotaDeduplicator.ComputeUniqueTotals(snaps);
        string summaryStr = $"今日 {QuotaFormat.FormatTokens(totals.TodayTokens)} ({QuotaFormat.FormatUsd(totals.TodayCost)})  ·  7日 {QuotaFormat.FormatTokens(totals.WeekTokens)} ({QuotaFormat.FormatUsd(totals.WeekCost)})";
        var sumFt = RenderKit.Trimmed(summaryStr, 10.5, pal.TextDim, Math.Max(120, W - 190), false, ppd);
        dc.DrawText(sumFt, new Point(2, (headerH - sumFt.Height) / 2));

        double rx = W;
        // 配置按钮
        _settingsBtnRect = DrawPillButton(dc, pal, "配置", rx - 42, 2, 42, 22, false, ppd);
        rx -= 46;
        // 刷新按钮
        bool anyLoading = snaps.Any(s => s.IsLoading);
        _refreshBtnRect = DrawPillButton(dc, pal, anyLoading ? "刷新中" : "刷新", rx - 48, 2, 48, 22, false, ppd);
        rx -= 52;

        int totalPages = Math.Max(1, (snaps.Count + ColumnsPerPage - 1) / ColumnsPerPage);
        _pageIndex = Math.Clamp(_pageIndex, 0, totalPages - 1);
        if (totalPages > 1)
        {
            _nextBtnRect = DrawPillButton(dc, pal, "›", rx - 22, 2, 22, 22, false, ppd);
            rx -= 24;
            var pgFt = RenderKit.Text($"{_pageIndex + 1}/{totalPages}", 10, pal.TextDim, ppd: ppd);
            dc.DrawText(pgFt, new Point(rx - pgFt.Width - 2, (headerH - pgFt.Height) / 2));
            rx -= pgFt.Width + 6;
            _prevBtnRect = DrawPillButton(dc, pal, "‹", rx - 22, 2, 22, 22, false, ppd);
        }

        // ---- 空状态 ----
        if (snaps.Count == 0)
        {
            var emptyFt = RenderKit.Text("尚未启用任何 AI 工具列，点击右上角「配置」添加或自动探测", 11.5, pal.TextDim, ppd: ppd);
            dc.DrawText(emptyFt, new Point((W - emptyFt.Width) / 2, H / 2 - emptyFt.Height / 2));
            return;
        }

        // ---- 多列卡片（每页最多 4 列并排） ----
        int start = _pageIndex * ColumnsPerPage;
        int count = Math.Min(ColumnsPerPage, snaps.Count - start);
        const double gap = 8;
        double topY = headerH + 6;
        double cardH = Math.Max(120, H - topY - 2);
        double cardW = (W - gap * (count - 1)) / count;
        var nowUtc = DateTimeOffset.UtcNow;

        for (int i = 0; i < count; i++)
        {
            var snap = snaps[start + i];
            double x = i * (cardW + gap);
            var box = RenderKit.SafeRect(x, topY, cardW, cardH);
            DrawColumnCard(dc, pal, snap, box, nowUtc, ppd);
        }
    }

    private void DrawColumnCard(DrawingContext dc, Palette pal, QuotaColumnSnapshot snap, Rect box, DateTimeOffset nowUtc, double ppd)
    {
        var brand = ParseHexColor(snap.Config.EffectiveColorHex, pal.Accent);
        bool showRem = snap.Config.ShowRemaining ?? ShowRemaining;

        // 卡片底板与顶部品牌色条
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.SurfaceAlt, 0.92), RenderKit.PenOf(pal.Track, 0.8, 0.55), box, 11, 11);
        var topBar = RenderKit.SafeRect(box.X + 10, box.Y + 1, Math.Max(10, box.Width - 20), 2.5);
        dc.DrawRoundedRectangle(RenderKit.BrushOf(brand), null, topBar, 1.2, 1.2);

        double pad = 9;
        double innerW = Math.Max(40, box.Width - pad * 2);
        double y = box.Y + 9;

        // 1. 工具名 + 套餐徽章
        var nameFt = RenderKit.Trimmed(snap.Config.EffectiveName, 12, pal.Text, innerW - (snap.IsStale ? 14 : 0), true, ppd);
        dc.DrawText(nameFt, new Point(box.X + pad, y));
        if (snap.IsStale || !string.IsNullOrEmpty(snap.ErrorMessage))
        {
            var dotColor = snap.NextAllowedFetchUtc is not null ? pal.Up : pal.Warning;
            dc.DrawEllipse(RenderKit.BrushOf(dotColor), null, new Point(box.Right - pad - 4, y + nameFt.Height / 2), 3.2, 3.2);
        }
        y += nameFt.Height + 2;

        string sub = !string.IsNullOrWhiteSpace(snap.PlanName)
            ? snap.PlanName
            : (!string.IsNullOrWhiteSpace(snap.SourceSubtitle) ? snap.SourceSubtitle : snap.StatusText);
        if (snap.IsStale && snap.UpdatedAtUtc is { } upd)
            sub = $"{sub} · 旧 {upd.ToLocalTime():HH:mm}";
        var subFt = RenderKit.Trimmed(sub, 9.5, pal.TextDim, innerW, false, ppd);
        dc.DrawText(subFt, new Point(box.X + pad, y));
        y += subFt.Height + 8;

        // 2. 上半部分：配额窗口进度条（最多展示 3 条）
        double bottomSectionH = 92;
        double quotaBottomLimit = box.Bottom - bottomSectionH;
        if (snap.Windows.Count > 0)
        {
            int maxWin = Math.Min(4, snap.Windows.Count);
            double avail = Math.Max(40, quotaBottomLimit - y);
            double rowH = Math.Min(42, avail / maxWin);
            for (int i = 0; i < maxWin; i++)
            {
                var w = snap.Windows[i];
                double? dispPct = w.ComputeDisplayPercent(snap.Config.TargetAmount, showRem);
                double? usedPct = w.ComputeUsedPercent(snap.Config.TargetAmount);
                var barColor = usedPct is { } u ? RenderKit.LevelColor(u, brand, pal) : brand;

                // 标题（左）+ 主数值/百分比（右）
                string rightVal = dispPct is { } dp && !w.IsBalance
                    ? $"{dp:0}%{(showRem ? "余" : "")}"
                    : (!string.IsNullOrEmpty(w.ValueText) ? w.ValueText : (dispPct is { } dp2 ? $"{dp2:0}%" : "--"));
                var valFt = RenderKit.Text(rightVal, 10.5, barColor, true, ppd);
                var titleFt = RenderKit.Trimmed(w.Title, 10, pal.TextDim, Math.Max(24, innerW - valFt.Width - 4), false, ppd);
                dc.DrawText(titleFt, new Point(box.X + pad, y));
                dc.DrawText(valFt, new Point(box.Right - pad - valFt.Width, y));

                // 进度条
                double barY = y + titleFt.Height + 3;
                var trackRect = RenderKit.SafeRect(box.X + pad, barY, innerW, 5);
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, 0.85), null, trackRect, 2.5, 2.5);
                if (dispPct is { } pctVal && pctVal > 0.3)
                {
                    double fillW = Math.Max(4, innerW * Math.Clamp(pctVal / 100.0, 0, 1));
                    dc.DrawRoundedRectangle(RenderKit.BrushOf(barColor), null,
                        RenderKit.SafeRect(box.X + pad, barY, fillW, 5), 2.5, 2.5);
                }

                // 重置倒计时 / 副注
                string cd = !string.IsNullOrEmpty(w.ResetText)
                    ? w.ResetText
                    : QuotaFormat.FormatCountdown(w.ResetAt, nowUtc);
                if (string.IsNullOrEmpty(cd) && !string.IsNullOrEmpty(w.SuffixText))
                    cd = w.SuffixText;
                if (!string.IsNullOrEmpty(cd) && rowH >= 32)
                {
                    var cdFt = RenderKit.Trimmed(cd, 9, pal.TextDim, innerW, false, ppd);
                    dc.DrawText(cdFt, new Point(box.X + pad, barY + 7));
                }
                y += rowH;
            }
        }
        else
        {
            string hint = snap.IsLoading ? "正在读取额度…" : (snap.ErrorMessage ?? snap.StatusText);
            if (string.IsNullOrWhiteSpace(hint)) hint = "暂无配额数据";
            var hintFt = new FormattedText(hint, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                HintTypeface, 10, RenderKit.BrushOf(snap.RequiresAuth ? pal.Warning : pal.TextDim), ppd)
            { MaxTextWidth = innerW, MaxLineCount = 4, Trimming = TextTrimming.CharacterEllipsis };
            dc.DrawText(hintFt, new Point(box.X + pad, y + 6));
        }

        // 3. 分割线
        double divY = box.Bottom - bottomSectionH + 4;
        dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.65),
            new Point(box.X + pad, divY), new Point(box.Right - pad, divY));

        // 4. 下半部分：今日与 7 日 Token 用量 + 估算费用
        double sy = divY + 8;
        DrawUsageStatRow(dc, pal, "今日", snap.Usage.TodayTotalTokens, snap.Usage.TodayCostUsd, snap.Usage.HasAnyRecord, box.X + pad, sy, innerW, ppd);
        sy += 29;
        DrawUsageStatRow(dc, pal, "7 日", snap.Usage.WeekTotalTokens, snap.Usage.WeekCostUsd, snap.Usage.HasAnyRecord, box.X + pad, sy, innerW, ppd);

        // 底部详情提示
        var footFt = RenderKit.Trimmed("模型明细 ›", 9, pal.TextDim, innerW, false, ppd);
        dc.DrawText(footFt, new Point(box.Right - pad - footFt.Width, box.Bottom - footFt.Height - 6));

        // 记录卡片点击热区与悬停详情提示
        string tip = snap.Config.EffectiveName;
        if (!string.IsNullOrWhiteSpace(snap.SourceSubtitle)) tip += $" ({snap.SourceSubtitle})";
        if (snap.UpdatedAtUtc is { } uAt) tip += $"\n更新于：{uAt.ToLocalTime():HH:mm:ss}";
        if (!string.IsNullOrWhiteSpace(snap.ErrorMessage)) tip += $"\n状态：{snap.ErrorMessage}";
        tip += "\n点击查看按模型拆解的 Token 与费用明细";
        _cardRects.Add((box, snap.Config.Id, tip));
    }

    private static void DrawUsageStatRow(DrawingContext dc, Palette pal, string label, long tokens, double costUsd,
        bool hasAny, double x, double y, double w, double ppd)
    {
        var lblFt = RenderKit.Text(label, 9.5, pal.TextDim, ppd: ppd);
        dc.DrawText(lblFt, new Point(x, y));

        string tokStr = hasAny ? QuotaFormat.FormatTokens(tokens) : "--";
        string costStr = hasAny && costUsd > 0 ? QuotaFormat.FormatUsd(costUsd) : (hasAny ? "$0" : "");

        var tokFt = RenderKit.Text(tokStr, 11.5, pal.Text, true, ppd);
        dc.DrawText(tokFt, new Point(x, y + lblFt.Height));

        if (!string.IsNullOrEmpty(costStr))
        {
            var costFt = RenderKit.Text(costStr, 10, pal.Accent, false, ppd);
            dc.DrawText(costFt, new Point(x + w - costFt.Width, y + lblFt.Height + 1));
        }
    }

    private void DrawModelDetailView(DrawingContext dc, Palette pal, QuotaColumnSnapshot snap, double W, double H, double ppd)
    {
        const double headerH = 26;
        _backBtnRect = DrawPillButton(dc, pal, "← 返回", 0, 2, 56, 22, false, ppd);
        var titleFt = RenderKit.Trimmed($"{snap.Config.EffectiveName} · 模型明细", 12, pal.Text, Math.Max(80, W - 260), true, ppd);
        dc.DrawText(titleFt, new Point(64, (headerH - titleFt.Height) / 2));

        // 日期范围切换（今日 / 7日 / 30日）
        string[] labels = { "今日", "7日", "30日" };
        double rx = W;
        _settingsBtnRect = Rect.Empty;
        _refreshBtnRect = DrawPillButton(dc, pal, "刷新", rx - 42, 2, 42, 22, false, ppd);
        rx -= 48;
        for (int i = 2; i >= 0; i--)
        {
            _rangeBtnRects[i] = DrawPillButton(dc, pal, labels[i], rx - 38, 2, 38, 22, _detailRange == i, ppd);
            rx -= 41;
        }

        // 表头与卡片底板
        var card = RenderKit.SafeRect(0, headerH + 6, W, Math.Max(100, H - headerH - 8));
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.SurfaceAlt, 0.92), RenderKit.PenOf(pal.Track, 0.8, 0.55), card, 11, 11);

        double pad = 12;
        double y = card.Y + 10;
        double colModelW = card.Width * 0.44;
        double colTokW = card.Width * 0.30;

        dc.DrawText(RenderKit.Text("模型", 10, pal.TextDim, true, ppd), new Point(card.X + pad, y));
        dc.DrawText(RenderKit.Text("Token 用量", 10, pal.TextDim, true, ppd), new Point(card.X + pad + colModelW, y));
        var chFt = RenderKit.Text("估算费用", 10, pal.TextDim, true, ppd);
        dc.DrawText(chFt, new Point(card.Right - pad - chFt.Width, y));
        y += 18;
        dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.6), new Point(card.X + pad, y), new Point(card.Right - pad, y));
        y += 6;

        var rows = snap.Usage.Models
            .Select(m => (
                Model: m.Model,
                Tokens: _detailRange == 0 ? m.TodayTokens : (_detailRange == 1 ? m.WeekTokens : m.MonthTokens),
                Cost: _detailRange == 0 ? m.TodayCostUsd : (_detailRange == 1 ? m.WeekCostUsd : m.MonthCostUsd),
                HasPrice: m.HasPricing))
            .Where(r => r.Tokens > 0)
            .OrderByDescending(r => r.Tokens)
            .ToArray();

        if (rows.Length == 0)
        {
            var emptyFt = RenderKit.Text("当前时间范围内暂无该工具的本地会话 Token 记录", 11, pal.TextDim, ppd: ppd);
            dc.DrawText(emptyFt, new Point(card.X + (card.Width - emptyFt.Width) / 2, card.Y + card.Height / 2 - emptyFt.Height / 2));
            return;
        }

        double maxY = card.Bottom - 28;
        const double rowH = 24;
        long sumTok = 0;
        double sumCost = 0;
        foreach (var r in rows) { sumTok += r.Tokens; sumCost += r.Cost; }

        foreach (var r in rows)
        {
            if (y + rowH > maxY) break;
            var mFt = RenderKit.Trimmed(r.Model, 11, pal.Text, colModelW - 8, false, ppd);
            var tFt = RenderKit.Trimmed(QuotaFormat.FormatTokens(r.Tokens), 11, pal.Text, colTokW - 8, true, ppd);
            string costText = r.HasPrice ? QuotaFormat.FormatUsd(r.Cost) : "仅统计";
            var cFt = RenderKit.Text(costText, 11, r.HasPrice ? pal.Accent : pal.TextDim, r.HasPrice, ppd);

            dc.DrawText(mFt, new Point(card.X + pad, y + 3));
            dc.DrawText(tFt, new Point(card.X + pad + colModelW, y + 3));
            dc.DrawText(cFt, new Point(card.Right - pad - cFt.Width, y + 3));
            y += rowH;
        }

        // 底部合计
        double fy = card.Bottom - 24;
        dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.5), new Point(card.X + pad, fy - 4), new Point(card.Right - pad, fy - 4));
        dc.DrawText(RenderKit.Text($"合计（{rows.Length} 个模型）", 10, pal.TextDim, true, ppd), new Point(card.X + pad, fy));
        dc.DrawText(RenderKit.Text(QuotaFormat.FormatTokens(sumTok), 10.5, pal.Text, true, ppd), new Point(card.X + pad + colModelW, fy));
        var fcFt = RenderKit.Text(QuotaFormat.FormatUsd(sumCost), 10.5, pal.Accent, true, ppd);
        dc.DrawText(fcFt, new Point(card.Right - pad - fcFt.Width, fy));
    }

    private static Rect DrawPillButton(DrawingContext dc, Palette pal, string label, double x, double y, double w, double h, bool active, double ppd)
    {
        var rect = RenderKit.SafeRect(x, y, w, h);
        var bg = active ? RenderKit.Faint(pal.Accent, 0.28) : RenderKit.Faint(pal.SurfaceAlt, 0.85);
        var border = active ? RenderKit.PenOf(pal.Accent, 0.9, 0.7) : RenderKit.PenOf(pal.Track, 0.8, 0.6);
        dc.DrawRoundedRectangle(bg, border, rect, 6, 6);
        var ft = RenderKit.Text(label, 10, active ? pal.Text : pal.TextDim, active, ppd);
        dc.DrawText(ft, new Point(rect.X + (rect.Width - ft.Width) / 2, rect.Y + (rect.Height - ft.Height) / 2));
        return rect;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Color?> _hexColorCache = new(StringComparer.OrdinalIgnoreCase);

    internal static Color ParseHexColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        var parsed = _hexColorCache.GetOrAdd(hex, static h =>
        {
            try { return ColorConverter.ConvertFromString(h) is Color c ? c : null; }
            catch { return null; }
        });
        return parsed ?? fallback;
    }
}
