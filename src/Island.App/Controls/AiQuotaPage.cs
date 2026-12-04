using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.App.Controls;

/// <summary>
/// 展开面板「额度」页（Bento 多列卡片 + 悬停高亮 + 点击进入模型明细子页）：
/// - 主视图：顶部汇总胶囊 + 交互悬停按钮；每页最多并排 4 列，带品牌顶光晕、套餐徽章、
///   浅色自适应语义进度条与嵌入式「今日 / 7 日」统计盒，与底部「模型明细 ›」零重叠。
/// - 模型明细子页：分段周期切换 + 逐模型比例占比条 + 行悬停高亮 + 合计底栏。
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

    // 交互热区与悬停状态
    private Rect _refreshBtnRect;
    private Rect _settingsBtnRect;
    private Rect _prevBtnRect;
    private Rect _nextBtnRect;
    private Rect _backBtnRect;
    private readonly Rect[] _rangeBtnRects = new Rect[3];
    private readonly List<(Rect Box, string ColumnId, string Tooltip)> _cardRects = new();
    private readonly List<Rect> _detailRowRects = new();

    private string? _hoverCardId;
    private string? _hoverBtnId;
    private int _hoverDetailRow = -1;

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
        MouseLeave += OnLeave;
    }

    public void ExitDetailView()
    {
        if (_detailColumnId is not null)
        {
            _detailColumnId = null;
            _hoverDetailRow = -1;
            InvalidateVisual();
        }
    }

    private void OnLeave(object sender, MouseEventArgs e)
    {
        if (_hoverCardId is not null || _hoverBtnId is not null || _hoverDetailRow != -1)
        {
            _hoverCardId = null;
            _hoverBtnId = null;
            _hoverDetailRow = -1;
            Cursor = Cursors.Arrow;
            InvalidateVisual();
        }
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        var pt = e.GetPosition(this);
        string? btn = null;
        if (_refreshBtnRect.Contains(pt)) btn = "refresh";
        else if (_settingsBtnRect.Contains(pt)) btn = "settings";
        else if (_prevBtnRect.Contains(pt)) btn = "prev";
        else if (_nextBtnRect.Contains(pt)) btn = "next";
        else if (_detailColumnId is not null && _backBtnRect.Contains(pt)) btn = "back";
        else if (_detailColumnId is not null)
        {
            for (int i = 0; i < 3; i++)
                if (_rangeBtnRects[i].Contains(pt)) { btn = $"range{i}"; break; }
        }

        string? cardId = null;
        string? tip = null;
        int detailRow = -1;
        if (_detailColumnId is null)
        {
            foreach (var (box, id, t) in _cardRects)
            {
                if (box.Contains(pt))
                {
                    cardId = id;
                    tip = t;
                    break;
                }
            }
        }
        else
        {
            for (int i = 0; i < _detailRowRects.Count; i++)
                if (_detailRowRects[i].Contains(pt)) { detailRow = i; break; }
        }

        bool hand = btn is not null || cardId is not null;
        Cursor = hand ? Cursors.Hand : Cursors.Arrow;
        if (!Equals(ToolTip, tip)) ToolTip = tip;

        if (btn != _hoverBtnId || cardId != _hoverCardId || detailRow != _hoverDetailRow)
        {
            _hoverBtnId = btn;
            _hoverCardId = cardId;
            _hoverDetailRow = detailRow;
            InvalidateVisual();
        }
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
                _hoverDetailRow = -1;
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
                _hoverCardId = null;
                InvalidateVisual();
                e.Handled = true;
                return;
            }
        }
    }

    /// <summary>浅色底面下自动压深偏浅的品牌色（如天蓝 #38BDF8），确保文字与进度条具备清晰对比度。</summary>
    private static Color ReadableColor(Color c, Palette pal)
    {
        if (pal.IsDark) return c;
        double lum = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
        if (lum <= 142) return c;
        double k = 136.0 / Math.Max(1, lum);
        return Color.FromRgb(
            (byte)Math.Clamp(c.R * k, 0, 255),
            (byte)Math.Clamp(c.G * k, 0, 255),
            (byte)Math.Clamp(c.B * k, 0, 255));
    }

    protected override void OnRender(DrawingContext dc)
    {
        var pal = Palette ?? Palette.Dark;
        double W = ActualWidth, H = ActualHeight;
        if (W < 120 || H < 100) return;
        double ppd = Ppd;

        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, W, H));
        _cardRects.Clear();
        _detailRowRects.Clear();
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

        // ---- 顶栏：结构化去重总计胶囊 + 翻页 + 刷新 + 配置 ----
        const double headerH = 26;
        double rx = W;
        _settingsBtnRect = DrawPillButton(dc, pal, "配置", rx - 42, 2, 42, 22, false, _hoverBtnId == "settings", ppd);
        rx -= 46;
        bool anyLoading = snaps.Any(s => s.IsLoading);
        _refreshBtnRect = DrawPillButton(dc, pal, anyLoading ? "刷新中" : "刷新", rx - 48, 2, 48, 22, false, _hoverBtnId == "refresh", ppd);
        rx -= 52;

        int totalPages = Math.Max(1, (snaps.Count + ColumnsPerPage - 1) / ColumnsPerPage);
        _pageIndex = Math.Clamp(_pageIndex, 0, totalPages - 1);
        if (totalPages > 1)
        {
            _nextBtnRect = DrawPillButton(dc, pal, "›", rx - 22, 2, 22, 22, false, _hoverBtnId == "next", ppd);
            rx -= 24;
            var pgFt = RenderKit.Text($"{_pageIndex + 1}/{totalPages}", 10, pal.TextDim, true, ppd);
            dc.DrawText(pgFt, new Point(rx - pgFt.Width - 2, (headerH - pgFt.Height) / 2));
            rx -= pgFt.Width + 6;
            _prevBtnRect = DrawPillButton(dc, pal, "‹", rx - 22, 2, 22, 22, false, _hoverBtnId == "prev", ppd);
            rx -= 26;
        }

        // 左侧去重总计胶囊（加粗数字 + 主题色费用，层次分明）
        var totals = QuotaDeduplicator.ComputeUniqueTotals(snaps);
        double maxSumW = Math.Max(120, rx - 6);
        DrawSummaryPill(dc, pal, totals.TodayTokens, totals.TodayCost, totals.WeekTokens, totals.WeekCost, maxSumW, ppd);

        // ---- 空状态 ----
        if (snaps.Count == 0)
        {
            var emptyBox = RenderKit.SafeRect(Math.Max(16, (W - 360) / 2), Math.Max(46, (H - 110) / 2), Math.Min(360, W - 32), 110);
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.SurfaceAlt, pal.IsDark ? 0.65 : 0.85),
                RenderKit.PenOf(pal.Track, 0.85, 0.6), emptyBox, 14, 14);
            var t1 = RenderKit.Text("尚未启用任何 AI 工具列", 13, pal.Text, true, ppd);
            dc.DrawText(t1, new Point(emptyBox.X + (emptyBox.Width - t1.Width) / 2, emptyBox.Y + 32));
            var t2 = RenderKit.Trimmed("点击右上角「配置」自动探测或手动添加 AI 额度与 Token 统计", 10.5, pal.TextDim, emptyBox.Width - 28, false, ppd);
            dc.DrawText(t2, new Point(emptyBox.X + (emptyBox.Width - t2.Width) / 2, emptyBox.Y + 58));
            return;
        }

        // ---- 多列卡片（每页最多 4 列并排） ----
        int start = _pageIndex * ColumnsPerPage;
        int count = Math.Min(ColumnsPerPage, snaps.Count - start);
        const double gap = 9;
        double topY = headerH + 7;
        double cardH = Math.Max(130, H - topY - 2);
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

    private static void DrawSummaryPill(DrawingContext dc, Palette pal, long todayTokens, double todayCost, long weekTokens, double weekCost, double maxW, double ppd)
    {
        var l1 = RenderKit.Text("今日 ", 10, pal.TextDim, false, ppd);
        var v1 = RenderKit.Text(QuotaFormat.FormatTokens(todayTokens), 10.5, pal.Text, true, ppd);
        var c1 = RenderKit.Text($" {QuotaFormat.FormatUsd(todayCost)}", 10, pal.Accent, true, ppd);
        var sep = RenderKit.Text("  │  ", 10, pal.TextTertiary, false, ppd);
        var l2 = RenderKit.Text("7日 ", 10, pal.TextDim, false, ppd);
        var v2 = RenderKit.Text(QuotaFormat.FormatTokens(weekTokens), 10.5, pal.Text, true, ppd);
        var c2 = RenderKit.Text($" {QuotaFormat.FormatUsd(weekCost)}", 10, pal.Accent, true, ppd);

        double fullW = l1.WidthIncludingTrailingWhitespace + v1.WidthIncludingTrailingWhitespace + c1.WidthIncludingTrailingWhitespace
                     + sep.WidthIncludingTrailingWhitespace + l2.WidthIncludingTrailingWhitespace + v2.WidthIncludingTrailingWhitespace + c2.WidthIncludingTrailingWhitespace;
        double pillW = Math.Min(maxW, fullW + 20);
        var pill = RenderKit.SafeRect(0, 2, pillW, 22);
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.SurfaceAlt, pal.IsDark ? 0.72 : 0.88),
            RenderKit.PenOf(pal.Track, 0.8, 0.55), pill, 11, 11);

        if (fullW + 18 <= maxW)
        {
            double x = pill.X + 10;
            void Put(FormattedText ft)
            {
                dc.DrawText(ft, new Point(x, pill.Y + (22 - ft.Height) / 2));
                x += ft.WidthIncludingTrailingWhitespace;
            }
            Put(l1); Put(v1); Put(c1); Put(sep); Put(l2); Put(v2); Put(c2);
        }
        else
        {
            string compact = $"今日 {QuotaFormat.FormatTokens(todayTokens)} ({QuotaFormat.FormatUsd(todayCost)}) · 7日 {QuotaFormat.FormatTokens(weekTokens)}";
            var ft = RenderKit.Trimmed(compact, 10, pal.TextDim, pillW - 16, false, ppd);
            dc.DrawText(ft, new Point(pill.X + 8, pill.Y + (22 - ft.Height) / 2));
        }
    }

    private void DrawColumnCard(DrawingContext dc, Palette pal, QuotaColumnSnapshot snap, Rect box, DateTimeOffset nowUtc, double ppd)
    {
        var rawBrand = ParseHexColor(snap.Config.EffectiveColorHex, pal.Accent);
        var brand = ReadableColor(rawBrand, pal);
        bool showRem = snap.Config.ShowRemaining ?? ShowRemaining;
        bool hover = _hoverCardId == snap.Config.Id;

        // 卡片底板 + 悬停品牌色高亮边框 + 顶部柔和品牌洗色
        dc.DrawRoundedRectangle(
            RenderKit.Faint(pal.SurfaceAlt, hover ? (pal.IsDark ? 0.96 : 1.0) : (pal.IsDark ? 0.82 : 0.92)),
            hover ? RenderKit.PenOf(brand, 1.15, 0.82) : RenderKit.PenOf(pal.Track, 0.85, pal.IsDark ? 0.58 : 0.72),
            box, 12, 12);

        // 顶部柔和品牌光带（38px 高度淡洗色 + 顶部 3px 品牌胶囊条）
        var topWash = RenderKit.SafeRect(box.X + 1, box.Y + 1, Math.Max(8, box.Width - 2), 36);
        dc.DrawRoundedRectangle(RenderKit.Faint(rawBrand, pal.IsDark ? 0.08 : 0.06), null, topWash, 11, 11);
        var topBar = RenderKit.SafeRect(box.X + 12, box.Y + 1, Math.Max(10, box.Width - 24), 2.8);
        dc.DrawRoundedRectangle(RenderKit.BrushOf(brand), null, topBar, 1.4, 1.4);

        double pad = 10;
        double innerW = Math.Max(40, box.Width - pad * 2);
        double y = box.Y + 10;

        // 1. 工具名 + 过期/告警点
        var nameFt = RenderKit.Trimmed(snap.Config.EffectiveName, 12.2, pal.Text, innerW - (snap.IsStale ? 14 : 0), true, ppd);
        dc.DrawText(nameFt, new Point(box.X + pad, y));
        if (snap.IsStale || !string.IsNullOrEmpty(snap.ErrorMessage))
        {
            var dotColor = snap.NextAllowedFetchUtc is not null ? pal.Up : pal.Warning;
            dc.DrawEllipse(RenderKit.BrushOf(dotColor), null, new Point(box.Right - pad - 4, y + nameFt.Height / 2), 3.2, 3.2);
        }
        y += nameFt.Height + 4;

        // 套餐徽章胶囊（Max 5x / Pro / Coding Plan）
        string sub = !string.IsNullOrWhiteSpace(snap.PlanName)
            ? snap.PlanName
            : (!string.IsNullOrWhiteSpace(snap.SourceSubtitle) ? snap.SourceSubtitle : snap.StatusText);
        if (snap.IsStale && snap.UpdatedAtUtc is { } upd)
            sub = $"{sub} · {upd.ToLocalTime():HH:mm}";
        var subFt = RenderKit.Trimmed(sub, 9.2, brand, innerW - 12, true, ppd);
        double subPillW = Math.Min(innerW, subFt.WidthIncludingTrailingWhitespace + 12);
        var subPill = RenderKit.SafeRect(box.X + pad, y, subPillW, 16);
        dc.DrawRoundedRectangle(RenderKit.Faint(rawBrand, pal.IsDark ? 0.16 : 0.11), null, subPill, 8, 8);
        dc.DrawText(subFt, new Point(subPill.X + 6, subPill.Y + (16 - subFt.Height) / 2));
        y += 22;

        // 2. 中间区：配额窗口进度条（底部预留嵌入式 Token 盒 56px + 底部「模型明细 ›」18px + 边距 12px = 86px）
        const double bottomReserve = 86;
        double quotaBottomLimit = box.Bottom - bottomReserve;
        if (snap.Windows.Count > 0)
        {
            int maxWin = Math.Min(4, snap.Windows.Count);
            double avail = Math.Max(42, quotaBottomLimit - y);
            double rowH = Math.Min(42, avail / maxWin);
            for (int i = 0; i < maxWin; i++)
            {
                var w = snap.Windows[i];
                double? dispPct = w.ComputeDisplayPercent(snap.Config.TargetAmount, showRem);
                double? usedPct = w.ComputeUsedPercent(snap.Config.TargetAmount);
                var rawBarColor = usedPct is { } u ? RenderKit.LevelColor(u, rawBrand, pal) : rawBrand;
                var barColor = ReadableColor(rawBarColor, pal);

                // 标题（左）+ 主数值/百分比（右）
                string rightVal = dispPct is { } dp && !w.IsBalance
                    ? $"{dp:0}%{(showRem ? "余" : "")}"
                    : (!string.IsNullOrEmpty(w.ValueText) ? w.ValueText : (dispPct is { } dp2 ? $"{dp2:0}%" : "--"));
                var valFt = RenderKit.Text(rightVal, 10.5, barColor, true, ppd);
                var titleFt = RenderKit.Trimmed(w.Title, 10, pal.TextDim, Math.Max(24, innerW - valFt.Width - 4), false, ppd);
                dc.DrawText(titleFt, new Point(box.X + pad, y));
                dc.DrawText(valFt, new Point(box.Right - pad - valFt.Width, y));

                // 进度条（5.5px 胶囊）
                double barY = y + titleFt.Height + 3;
                var trackRect = RenderKit.SafeRect(box.X + pad, barY, innerW, 5.5);
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, pal.IsDark ? 0.78 : 0.88), null, trackRect, 2.75, 2.75);
                if (dispPct is { } pctVal && pctVal > 0.3)
                {
                    double fillW = Math.Max(5, innerW * Math.Clamp(pctVal / 100.0, 0, 1));
                    dc.DrawRoundedRectangle(RenderKit.BrushOf(barColor), null,
                        RenderKit.SafeRect(box.X + pad, barY, fillW, 5.5), 2.75, 2.75);
                }

                // 重置倒计时 / 副注
                string cd = !string.IsNullOrEmpty(w.ResetText)
                    ? w.ResetText
                    : QuotaFormat.FormatCountdown(w.ResetAt, nowUtc);
                if (string.IsNullOrEmpty(cd) && !string.IsNullOrEmpty(w.SuffixText))
                    cd = w.SuffixText;
                if (!string.IsNullOrEmpty(cd) && rowH >= 31)
                {
                    var cdFt = RenderKit.Trimmed(cd, 8.8, pal.TextTertiary, innerW, false, ppd);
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

        // 3. 嵌入式 Token 统计微盒（结构紧凑，与底部「模型明细 ›」彻底留白分离）
        double statBoxH = 52;
        double statBoxY = box.Bottom - 22 - statBoxH;
        var statBox = RenderKit.SafeRect(box.X + pad, statBoxY, innerW, statBoxH);
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.56 : 0.78),
            RenderKit.PenOf(pal.Track, 0.7, 0.45), statBox, 8, 8);

        double innerX = statBox.X + 7;
        double innerStatW = Math.Max(30, statBox.Width - 14);
        DrawCompactStatLine(dc, pal, "今日", snap.Usage.TodayTotalTokens, snap.Usage.TodayCostUsd, snap.Usage.HasAnyRecord, innerX, statBox.Y + 6, innerStatW, ppd);
        dc.DrawLine(RenderKit.PenOf(pal.Track, 0.6, 0.4),
            new Point(innerX, statBox.Y + statBoxH / 2), new Point(statBox.Right - 7, statBox.Y + statBoxH / 2));
        DrawCompactStatLine(dc, pal, "7日", snap.Usage.WeekTotalTokens, snap.Usage.WeekCostUsd, snap.Usage.HasAnyRecord, innerX, statBox.Y + statBoxH / 2 + 5, innerStatW, ppd);

        // 4. 独立底部详情入口行（悬停高亮为品牌色）
        var footFt = RenderKit.Trimmed("模型明细 ›", 9.2, hover ? brand : pal.TextTertiary, innerW, hover, ppd);
        dc.DrawText(footFt, new Point(box.Right - pad - footFt.Width, box.Bottom - footFt.Height - 5));

        // 记录卡片点击热区与悬停详情提示
        string tip = snap.Config.EffectiveName;
        if (!string.IsNullOrWhiteSpace(snap.SourceSubtitle)) tip += $" ({snap.SourceSubtitle})";
        if (snap.UpdatedAtUtc is { } uAt) tip += $"\n更新于：{uAt.ToLocalTime():HH:mm:ss}";
        if (!string.IsNullOrWhiteSpace(snap.ErrorMessage)) tip += $"\n状态：{snap.ErrorMessage}";
        tip += "\n点击查看按模型拆解的 Token 与费用明细";
        _cardRects.Add((box, snap.Config.Id, tip));
    }

    private static void DrawCompactStatLine(DrawingContext dc, Palette pal, string label, long tokens, double costUsd,
        bool hasAny, double x, double y, double w, double ppd)
    {
        var lblFt = RenderKit.Text(label, 9.2, pal.TextDim, false, ppd);
        dc.DrawText(lblFt, new Point(x, y + 1));

        string tokStr = hasAny ? QuotaFormat.FormatTokens(tokens) : "--";
        string costStr = hasAny && costUsd > 0 ? QuotaFormat.FormatUsd(costUsd) : (hasAny ? "$0" : "");

        double rightEdge = x + w;
        if (!string.IsNullOrEmpty(costStr))
        {
            var costFt = RenderKit.Text(costStr, 9.5, pal.Accent, true, ppd);
            dc.DrawText(costFt, new Point(rightEdge - costFt.Width, y + 1));
            rightEdge -= costFt.Width + 6;
        }
        double tokMaxW = Math.Max(20, rightEdge - (x + lblFt.Width + 4));
        var tokFt = RenderKit.Trimmed(tokStr, 10.5, pal.Text, tokMaxW, true, ppd);
        dc.DrawText(tokFt, new Point(rightEdge - tokFt.Width, y));
    }

    private void DrawModelDetailView(DrawingContext dc, Palette pal, QuotaColumnSnapshot snap, double W, double H, double ppd)
    {
        var rawBrand = ParseHexColor(snap.Config.EffectiveColorHex, pal.Accent);
        var brand = ReadableColor(rawBrand, pal);
        const double headerH = 26;
        _backBtnRect = DrawPillButton(dc, pal, "← 返回", 0, 2, 56, 22, false, _hoverBtnId == "back", ppd);
        var titleFt = RenderKit.Trimmed($"{snap.Config.EffectiveName} · 模型明细", 12, pal.Text, Math.Max(80, W - 260), true, ppd);
        dc.DrawText(titleFt, new Point(64, (headerH - titleFt.Height) / 2));

        // 日期范围切换（今日 / 7日 / 30日）
        string[] labels = { "今日", "7日", "30日" };
        double rx = W;
        _settingsBtnRect = Rect.Empty;
        _refreshBtnRect = DrawPillButton(dc, pal, "刷新", rx - 42, 2, 42, 22, false, _hoverBtnId == "refresh", ppd);
        rx -= 48;
        for (int i = 2; i >= 0; i--)
        {
            _rangeBtnRects[i] = DrawPillButton(dc, pal, labels[i], rx - 38, 2, 38, 22, _detailRange == i, _hoverBtnId == $"range{i}", ppd);
            rx -= 41;
        }

        // 表头与卡片底板
        var card = RenderKit.SafeRect(0, headerH + 7, W, Math.Max(100, H - headerH - 9));
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.SurfaceAlt, pal.IsDark ? 0.82 : 0.92),
            RenderKit.PenOf(pal.Track, 0.85, pal.IsDark ? 0.58 : 0.72), card, 12, 12);

        double pad = 12;
        double y = card.Y + 10;
        double colModelW = card.Width * 0.44;
        double colTokW = card.Width * 0.30;

        dc.DrawText(RenderKit.Text("模型", 10, pal.TextDim, true, ppd), new Point(card.X + pad, y));
        dc.DrawText(RenderKit.Text("Token 用量与占比", 10, pal.TextDim, true, ppd), new Point(card.X + pad + colModelW, y));
        var chFt = RenderKit.Text("估算费用", 10, pal.TextDim, true, ppd);
        dc.DrawText(chFt, new Point(card.Right - pad - chFt.Width, y));
        y += 18;
        dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.6), new Point(card.X + pad, y), new Point(card.Right - pad, y));
        y += 5;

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

        double maxY = card.Bottom - 30;
        const double rowH = 26;
        long sumTok = 0;
        long maxTok = 1;
        double sumCost = 0;
        foreach (var r in rows)
        {
            sumTok += r.Tokens;
            sumCost += r.Cost;
            if (r.Tokens > maxTok) maxTok = r.Tokens;
        }

        for (int i = 0; i < rows.Length; i++)
        {
            if (y + rowH > maxY) break;
            var r = rows[i];
            var rowRect = RenderKit.SafeRect(card.X + 6, y, card.Width - 12, rowH - 2);
            _detailRowRects.Add(rowRect);

            if (i == _hoverDetailRow)
                dc.DrawRoundedRectangle(RenderKit.Faint(brand, pal.IsDark ? 0.12 : 0.08), null, rowRect, 6, 6);
            else if (i % 2 == 1)
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.32 : 0.48), null, rowRect, 6, 6);

            var mFt = RenderKit.Trimmed(r.Model, 10.8, pal.Text, colModelW - 10, false, ppd);
            var tFt = RenderKit.Trimmed(QuotaFormat.FormatTokens(r.Tokens), 10.5, pal.Text, colTokW - 10, true, ppd);
            string costText = r.HasPrice ? QuotaFormat.FormatUsd(r.Cost) : "仅统计";
            var cFt = RenderKit.Text(costText, 10.8, r.HasPrice ? pal.Accent : pal.TextDim, r.HasPrice, ppd);

            dc.DrawText(mFt, new Point(card.X + pad, y + 4));
            dc.DrawText(tFt, new Point(card.X + pad + colModelW, y + 2));

            // 逐模型比例迷你进度条
            double barW = Math.Max(40, colTokW - 16);
            double barX = card.X + pad + colModelW;
            double barY = y + 17;
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, 0.55), null, RenderKit.SafeRect(barX, barY, barW, 3), 1.5, 1.5);
            double fill = Math.Max(4, barW * (r.Tokens / (double)maxTok));
            dc.DrawRoundedRectangle(RenderKit.Faint(brand, 0.85), null, RenderKit.SafeRect(barX, barY, fill, 3), 1.5, 1.5);

            dc.DrawText(cFt, new Point(card.Right - pad - cFt.Width, y + 4));
            y += rowH;
        }

        // 底部合计
        double fy = card.Bottom - 25;
        dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.55), new Point(card.X + pad, fy - 5), new Point(card.Right - pad, fy - 5));
        dc.DrawText(RenderKit.Text($"合计（{rows.Length} 个模型）", 10, pal.TextDim, true, ppd), new Point(card.X + pad, fy));
        dc.DrawText(RenderKit.Text(QuotaFormat.FormatTokens(sumTok), 10.5, pal.Text, true, ppd), new Point(card.X + pad + colModelW, fy));
        var fcFt = RenderKit.Text(QuotaFormat.FormatUsd(sumCost), 10.5, pal.Accent, true, ppd);
        dc.DrawText(fcFt, new Point(card.Right - pad - fcFt.Width, fy));
    }

    private static Rect DrawPillButton(DrawingContext dc, Palette pal, string label, double x, double y, double w, double h, bool active, bool hover, double ppd)
    {
        var rect = RenderKit.SafeRect(x, y, w, h);
        var bg = active
            ? RenderKit.Faint(pal.Accent, pal.IsDark ? 0.28 : 0.18)
            : (hover ? RenderKit.Faint(pal.Text, pal.IsDark ? 0.12 : 0.08) : RenderKit.Faint(pal.SurfaceAlt, 0.88));
        var border = active
            ? RenderKit.PenOf(pal.Accent, 0.95, 0.75)
            : (hover ? RenderKit.PenOf(pal.Accent, 0.85, 0.55) : RenderKit.PenOf(pal.Track, 0.8, 0.6));
        dc.DrawRoundedRectangle(bg, border, rect, 7, 7);
        var ft = RenderKit.Text(label, 10, active || hover ? pal.Text : pal.TextDim, active, ppd);
        dc.DrawText(ft, new Point(rect.X + (rect.Width - ft.Width) / 2, rect.Y + (rect.Height - ft.Height) / 2));
        return rect;
    }

    private static readonly ConcurrentDictionary<string, Color?> _hexColorCache = new(StringComparer.OrdinalIgnoreCase);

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
