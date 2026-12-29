using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Island.App.Animation;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.Avalonia;

public sealed partial class IslandCanvas
{
    /// <summary>收起态倒计时按需段宽度：空闲/到期严格返回 0（零占位），仅运行/暂停态按实际文字实测。</summary>
    public double MeasureCountdownBadgeWidth()
    {
        if (!_countdown.IsActive) return 0;
        var ft = RenderKit.Text($"⏱ {_countdown.FormattedRemaining}", 11.5, Palette.Accent, true);
        return Math.Ceiling(Math.Max(70, ft.WidthIncludingTrailingWhitespace + 22));
    }

    private void DrawCollapsedCountdownSegment(DrawingContext dc, Palette pal, Rect seg, double cy)
    {
        _collapsedCountdownRect = seg;
        dc.DrawLine(RenderKit.PenOf(pal.Hairline, 1, 0.55), new Point(seg.X + 1, cy - 8), new Point(seg.X + 1, cy + 8));
        Color tint = _countdown.IsPaused ? pal.Warning : pal.Accent;
        var ft = RenderKit.Text($"⏱ {_countdown.FormattedRemaining}", 11.5, tint, true);
        double tx = seg.X + 8 + Math.Max(0, (seg.Width - 14 - ft.WidthIncludingTrailingWhitespace) / 2);
        double ty = cy - ft.Height / 2 - 2.2;
        dc.DrawText(ft, new Point(tx, ty));

        double barW = Math.Max(20, seg.Width - 18);
        double barX = seg.X + 8 + Math.Max(0, (seg.Width - 14 - barW) / 2);
        double barY = Math.Min(seg.Bottom - 5.5, ty + ft.Height + 1.5);
        dc.DrawRectangle(RenderKit.Faint(pal.Track, 0.85), null, new RoundedRect(SafeRect(barX, barY, barW, 2.5), 1.25));
        double fillW = barW * Math.Clamp(_countdown.Progress, 0, 1);
        if (fillW >= 1.5)
            dc.DrawRectangle(RenderKit.BrushOf(tint), null, new RoundedRect(SafeRect(barX, barY, Math.Max(3, fillW), 2.5), 1.25));
    }

    /// <summary>倒计时到期 Live Activity 横幅（挂于胶囊正下方，提供「知道了」与「再来一次」点击热区）。</summary>
    private double DrawCountdownFinishedBanner(DrawingContext dc, Palette pal, Rect r, double y)
    {
        var titleFt = RenderKit.Text("⏱ " + I18n.T("计时结束"), 11, pal.Text, true);
        var ackFt = RenderKit.Text("知道了", 10, pal.Text, true);
        var restartFt = RenderKit.Text("再来一次", 10, pal.Surface, true);

        double ackW = Math.Max(52, ackFt.WidthIncludingTrailingWhitespace + 16);
        double restartW = Math.Max(60, restartFt.WidthIncludingTrailingWhitespace + 16);
        const double btnH = 22, gap = 6, padX = 12, h = 34;
        double totalW = padX + titleFt.WidthIncludingTrailingWhitespace + 10 + ackW + gap + restartW + padX;
        double x = r.X + (r.Width - totalW) / 2;
        var box = SafeRect(x, y, totalW, h);
        _collapsedBannerRect = box;

        double rad = pal.SquareCorners ? 4 : h / 2;
        dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.96), RenderKit.PenOf(pal.Accent, 1.1, 0.85), new RoundedRect(box, rad));

        double cx = box.X + padX;
        dc.DrawText(titleFt, new Point(cx, box.Y + (h - titleFt.Height) / 2));
        cx += titleFt.WidthIncludingTrailingWhitespace + 10;

        double btnY = box.Y + (h - btnH) / 2;
        double btnRad = pal.SquareCorners ? 3 : btnH / 2;
        _bannerAckBtn = SafeRect(cx, btnY, ackW, btnH);
        dc.DrawRectangle(RenderKit.Faint(pal.Elevated, 0.95), RenderKit.PenOf(pal.Rim, 0.9, 0.7), new RoundedRect(_bannerAckBtn, btnRad));
        dc.DrawText(ackFt, new Point(_bannerAckBtn.X + (ackW - ackFt.WidthIncludingTrailingWhitespace) / 2,
            _bannerAckBtn.Y + (btnH - ackFt.Height) / 2 - 0.3));
        cx += ackW + gap;

        _bannerRestartBtn = SafeRect(cx, btnY, restartW, btnH);
        dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(_bannerRestartBtn, btnRad));
        dc.DrawText(restartFt, new Point(_bannerRestartBtn.X + (restartW - restartFt.WidthIncludingTrailingWhitespace) / 2,
            _bannerRestartBtn.Y + (btnH - restartFt.Height) / 2 - 0.3));

        return h;
    }

    /// <summary>1.5s Live Activity 瞬态轻提示浮条（输入法切换 / Caps Lock / AI 额度告警）。</summary>
    private double DrawTransientToast(DrawingContext dc, Palette pal, Rect r, double y, TransientToastEvent toast)
    {
        Color tint = toast.IsCritical ? pal.Up : (toast.Highlight ? pal.Accent : pal.TextDim);
        var badgeFt = RenderKit.Text(toast.Badge, 10, toast.Highlight || toast.IsCritical ? pal.Surface : pal.Text, true);
        var labelFt = RenderKit.Trimmed(toast.Label, 10.5, pal.Text, 180, true);

        const double h = 24, padX = 8;
        double badgeW = Math.Max(22, badgeFt.WidthIncludingTrailingWhitespace + 10);
        bool showLabel = !string.IsNullOrWhiteSpace(toast.Label)
            && !string.Equals(toast.Label, toast.Badge, StringComparison.OrdinalIgnoreCase);
        double totalW = padX + badgeW + (showLabel ? 7 + labelFt.WidthIncludingTrailingWhitespace : 0) + padX;
        double x = r.X + (r.Width - totalW) / 2;
        var box = SafeRect(x, y, totalW, h);
        double rad = pal.SquareCorners ? 4 : h / 2;

        dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.95), RenderKit.PenOf(tint, 1.0, 0.7), new RoundedRect(box, rad));

        var badgeRect = SafeRect(box.X + padX - 2, box.Y + 3, badgeW, h - 6);
        dc.DrawRectangle(toast.Highlight || toast.IsCritical ? RenderKit.BrushOf(tint) : RenderKit.Faint(pal.Elevated, 0.95),
            null, new RoundedRect(badgeRect, pal.SquareCorners ? 2 : (h - 6) / 2));
        dc.DrawText(badgeFt, new Point(badgeRect.X + (badgeW - badgeFt.WidthIncludingTrailingWhitespace) / 2,
            badgeRect.Y + (badgeRect.Height - badgeFt.Height) / 2 - 0.3));

        if (showLabel)
        {
            dc.DrawText(labelFt, new Point(badgeRect.Right + 6, box.Y + (h - labelFt.Height) / 2 - 0.2));
        }
        return h;
    }

    /// <summary>
    /// 在胶囊**正下方**挂一枚告警徽标（红底 + 数值）。温度 "95°"、电量 "18%"。
    ///
    /// 【为什么在下方】两个候选位置都被排除：
    ///   · 胶囊上方：收起态 <c>BodyRect.Y = 0</c> 且窗口贴屏幕顶边，上方零空间，画了也在屏幕外；
    ///   · 胶囊内部：各视图高仅 32–46px 且内容实测撑满，任何叠加都会遮住网速 / 波形。
    /// 窗口高 600，胶囊下方全是透明区——挂在下沿外侧既可见又不遮挡，也不改变胶囊宽度。
    /// </summary>
    private void DrawAlertBadge(DrawingContext dc, Palette pal, Rect r, double y)
    {
        var ev = _alert!;
        string value = Core.Monitoring.AlertEvaluator.FormatValue(ev.Kind, ev.Value);
        if (string.IsNullOrEmpty(value)) return;
        string text = string.IsNullOrWhiteSpace(ev.Label) ? value : $"{I18n.TryUi(ev.Label)} · {value}";

        double fontSize = 10.5;
        var ft = RenderKit.Trimmed(text, fontSize, Colors.White, 220, strong: true);
        double padX = 6, h = fontSize + 8;
        double w = Math.Max(h, ft.Width + padX * 2);
        // 居中挂在胶囊下沿外侧（留间隙，与胶囊之间有一道「悬浮」感）
        double x = r.X + (r.Width - w) / 2;

        var bg = new RoundedRect(SafeRect(x, y, w, h), h / 2);
        // 高温与低电都用 pal.Up（现有语义：红 = 过高 / 低电量告警）
        dc.DrawRectangle(RenderKit.BrushOf(pal.Up), RenderKit.PenOf(pal.Surface, 1, 0.6), bg);
        dc.DrawText(ft, new Point(x + (w - ft.Width) / 2, y + (h - ft.Height) / 2));
    }

    /// <summary>1.5s 收起态小形象轻语情绪气泡（空闲或存在告警/IME轻提示/倒计时到期横幅时零占位零绘制）。</summary>
    private static void DrawCollapsedPetBubble(DrawingContext dc, Palette pal, Rect r, double y, PetBubbleSnapshot bubble)
    {
        string text = I18n.T(bubble.Text);
        if (string.IsNullOrWhiteSpace(text)) return;

        double fade = Math.Clamp(bubble.RemainingSeconds / 0.28, 0.0, 1.0);
        if (fade <= 0.02) return;

        var ft = RenderKit.Trimmed(text, 10.2, pal.Text, 176, true);
        const double h = 23, padX = 10;
        double w = Math.Max(44, ft.WidthIncludingTrailingWhitespace + padX * 2);
        double x = r.X + (r.Width - w) / 2;
        var box = SafeRect(x, y, w, h);
        double rad = pal.SquareCorners ? 4 : h / 2;

        using (dc.PushOpacity(fade))
        {
            dc.DrawRectangle(
                RenderKit.Faint(pal.Surface, 0.96),
                RenderKit.PenOf(pal.Accent, 0.95, 0.72),
                new RoundedRect(box, rad));
            dc.DrawText(ft, new Point(
                box.X + (box.Width - ft.WidthIncludingTrailingWhitespace) / 2,
                box.Y + (box.Height - ft.Height) / 2 - 0.3));
        }
    }

    // ============ 收起态装饰（参考 Vibe Island 刘海岛）============
    // 现存两元素：刘海造型 / 字母标识环。均可独立开关。
    // 左侧状态环与右侧柱状指示已于第五十七轮移除。

    /// <summary>
    /// 环中心：DecorLetters 开 → 画资源字母 C/M/G/D/B/N（参考图同款）；关 → 画矢量图标（原样）。
    /// </summary>
    private void DrawGaugeCenter(DrawingContext dc, Palette pal, Glyph icon, Res res,
        double x, double cy, double dial, Color color)
    {
        if (_decorLetters)
        {
            string letter = res switch
            {
                Res.Cpu => "C", Res.Mem => "M", Res.Gpu => "G", Res.Disk => "D",
                Res.Batt => "B", Res.Net => "N", _ => "?",
            };
            var t = RenderKit.Text(letter, dial * 0.52, color, true);
            dc.DrawText(t, new Point(x + (dial - t.Width) / 2, cy - t.Height / 2));
        }
        else
        {
            DrawIcon(dc, icon, x + (dial - 12 * 0.6) / 2, cy, color, 0.6);
        }
    }

    /// <summary>
    /// 刘海融合造型：两端上扬 + 顶部中间凹口（露出后方刘海）的胶囊形。
    /// 用 StreamGeometry 画一条闭合路径；凹口是向内的圆弧，宽度取窗口 1/3 且限幅，
    /// 太窄会像缺口、太宽会把两端"耳朵"吃掉。渲染不依赖窗口高度变化（#100 再定夺高度）。
    /// 返回 false 表示窗口太窄画不了，调用方退回普通圆角。
    /// </summary>
    private Rect _cachedNotchRect;
    private StreamGeometry? _cachedNotchBody;
    private StreamGeometry? _cachedNotchLine;

    private bool DrawNotchBody(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        if (r.Width < 120 || r.Height < 26) return false;
        double h = r.Height, corner = h / 2;
        double notchW = Math.Clamp(r.Width * 0.32, 96, 150);
        double notchDepth = Math.Min(15, h * 0.34);
        double cx = r.X + r.Width / 2;
        double nl = cx - notchW / 2, nr = cx + notchW / 2;

        if (_cachedNotchBody is null || _cachedNotchLine is null || _cachedNotchRect != r)
        {
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                // 从左上角圆角起点出发，沿顶边 → 凹口 → 右端 → 底边 → 左端闭合。
                ctx.BeginFigure(new Point(r.X + corner, r.Y), true);
                ctx.LineTo(new Point(nl, r.Y));
                ctx.ArcTo(new Point(nr, r.Y), new Size(notchW / 2, notchDepth),
                    0, false, SweepDirection.Clockwise);
                ctx.LineTo(new Point(r.Right - corner, r.Y));
                ctx.ArcTo(new Point(r.Right, cy), new Size(corner, corner), 0, false, SweepDirection.Clockwise);
                ctx.ArcTo(new Point(r.Right - corner, r.Bottom), new Size(corner, corner), 0, false, SweepDirection.Clockwise);
                ctx.LineTo(new Point(r.X + corner, r.Bottom));
                ctx.ArcTo(new Point(r.X, cy), new Size(corner, corner), 0, false, SweepDirection.Clockwise);
                ctx.ArcTo(new Point(r.X + corner, r.Y), new Size(corner, corner), 0, false, SweepDirection.Clockwise);
                ctx.EndFigure(true);
            }
            var notchLine = new StreamGeometry();
            using (var nx = notchLine.Open())
            {
                nx.BeginFigure(new Point(nl, r.Y + 0.5), false);
                nx.ArcTo(new Point(nr, r.Y + 0.5), new Size(notchW / 2, notchDepth),
                    0, false, SweepDirection.Clockwise);
                nx.EndFigure(false);
            }
            _cachedNotchRect = r;
            _cachedNotchBody = g;
            _cachedNotchLine = notchLine;
        }
        dc.DrawGeometry(RenderKit.Faint(pal.Surface, 1.0), RenderKit.PenOf(pal.Rim, 1.2, 0.85), _cachedNotchBody);
        dc.DrawGeometry(null, RenderKit.PenOf(pal.TextDim, 1, 0.7), _cachedNotchLine);
        // 高光只画在两端"耳朵"上，不盖住凹口（原来整条高光矩形会把凹口糊平）
        double ear = (r.Width - notchW) / 2 - corner;
        if (ear > 4)
        {
            dc.DrawRectangle(RenderKit.Faint(Colors.White, 0.035), null,
                new RoundedRect(SafeRect(r.X + 1, r.Y + 1, ear, r.Height * 0.34), corner - 1));
            dc.DrawRectangle(RenderKit.Faint(Colors.White, 0.035), null,
                new RoundedRect(SafeRect(r.Right - 1 - ear, r.Y + 1, ear, r.Height * 0.34), corner - 1));
        }
        return true;
    }

    // ============ 信息胶囊（combo）布局 ============
    // 和时钟一样：测量与绘制**共用** LayoutCombo 算出的数字。之前两边各写一遍公式，
    // 和时钟出框是同一种病（宽度测量靠手算魔数：24 / 30 / 58 …，和实际绘制对不上）。
    private const double ComboPadX = 16;       // 胶囊左右内边距（与实机截图及 Windows 版一致）
    // 收起态三个视图共用同一套图标槽尺寸与组间距 —— 风格统一的基础。
    private const double CompactIconBox = 12 * 0.9, CompactIconGap = 4, CompactTempGap = 10;
    /// <summary>温度数值的最小占位宽度。</summary>
    private const double TempValueMinW = 21;
    /// <summary>收起态分组之间的分隔留白（dash / combo 共用）。</summary>
    private const double CompactGroupGap = 11;

    private static readonly Color ThermalCoolC = Color.FromRgb(0x2F, 0xD0, 0x6B);
    private static readonly Color ThermalWarmC = Color.FromRgb(0xF5, 0xC2, 0x42);
    private static readonly Color ThermalHotC = Color.FromRgb(0xFF, 0x45, 0x3A);
    private static readonly Color NetDownArrowC = Color.FromRgb(0x2F, 0xD0, 0x6B);
    private static readonly Color NetUpArrowC = Color.FromRgb(0xFF, 0x3B, 0x5C);

    /// <summary>温度分级配色：≤60° 绿色 / 60°–90° 黄色 / ≥90° 红色。</summary>
    private static Color ComboTempColor(double temp, Palette pal)
    {
        Color raw = temp >= 90 ? ThermalHotC : temp > 60 ? ThermalWarmC : ThermalCoolC;
        return ReadableCached(raw, pal);
    }

    private struct ComboStyle
    {
        public double FigureFont;    // 占用/温度字号
        public double Dial;          // 字母环直径
        public double DialGap;       // 环 → 数值
        public double GaugeGap;      // 环组之间
        public double ClockGap;      // 时间后留白
        public bool ClockStrong;     // 时间是否粗体
        public bool FigureResColor;  // 占用数值是否用资源色
    }

    private ComboStyle CurrentComboStyle => _comboNumericHero
        ? new ComboStyle
        {
            FigureFont = 13.5, Dial = 22, DialGap = 5, GaugeGap = 10, ClockGap = 12,
            ClockStrong = false, FigureResColor = false,
        }
        : new ComboStyle
        {
            FigureFont = FontValue, Dial = 20, DialGap = 4, GaugeGap = 10, ClockGap = 12,
            ClockStrong = true, FigureResColor = true,
        };

    /// <summary>信息胶囊的版式（1:1 对齐实机截图：03:08 [C]% [M]% [G]% │ [C]° [G]° [D]% │ ↓ 6.1K ↑ 120.5K）。</summary>
    private sealed class ComboLayout
    {
        public FormattedText Clock = null!;
        public FormattedText NetDownArrow = null!, NetDownVal = null!, NetUpArrow = null!, NetUpVal = null!;
        public double NetDownValSlotW, NetUpValSlotW;
        public readonly List<(Glyph Icon, Res Res, double Share, Color RingColor, FormattedText Figure, double FigureSlotW)> LeftRings = new();
        public readonly List<(Glyph Icon, Res Res, double Share, Color RingColor, FormattedText Figure, double FigureSlotW)> MidRings = new();
        public ComboStyle Style;

        public const double NetArrowGap = 4;
        public const double NetPairGap = 8;

        public double ClockW => Clock.WidthIncludingTrailingWhitespace;
        public double ClockGap => Style.ClockGap;
        public double DialGap => Style.DialGap;
        public double GaugeGap => Style.GaugeGap;
        public double Dial => Style.Dial;

        private double MeasureGroup(List<(Glyph Icon, Res Res, double Share, Color RingColor, FormattedText Figure, double FigureSlotW)> list)
            => list.Count == 0 ? 0
                : list.Sum(g => Dial + DialGap + g.FigureSlotW + GaugeGap) - GaugeGap;

        public double LeftRingsW => MeasureGroup(LeftRings);
        public double MidRingsW => MeasureGroup(MidRings);

        public double NetW => NetDownArrow.WidthIncludingTrailingWhitespace + NetArrowGap + NetDownValSlotW
            + NetPairGap
            + NetUpArrow.WidthIncludingTrailingWhitespace + NetArrowGap + NetUpValSlotW;

        public double ContentW => ClockW
            + (LeftRings.Count > 0 ? ClockGap + LeftRingsW : 0)
            + (MidRings.Count > 0 ? CompactGroupGap * 2 + MidRingsW : 0)
            + CompactGroupGap * 2 + NetW;
        public double CapsuleW => ContentW + ComboPadX * 2;
    }

    private ComboLayout LayoutCombo(Palette pal)
    {
        var snap = Snapshot;
        var style = CurrentComboStyle;
        var l = new ComboLayout { Style = style };
        l.Clock = RenderKit.Text(DateTime.Now.ToString("HH:mm"), FontValue,
            style.ClockStrong ? pal.Text : pal.TextDim, style.ClockStrong);

        double minPctSlot = Math.Ceiling(RenderKit.Text("9%", style.FigureFont, pal.Text, true).WidthIncludingTrailingWhitespace);
        double minTempSlot = Math.Ceiling(RenderKit.Text("88°", style.FigureFont, pal.Text, true).WidthIncludingTrailingWhitespace);
        double minSpeedSlot = Math.Ceiling(RenderKit.Text("99.9K", style.FigureFont, pal.Text, true).WidthIncludingTrailingWhitespace);

        string dn = MonitorSnapshot.FormatSpeedFixed(snap?.DownloadSpeed ?? 0).Trim();
        string up = MonitorSnapshot.FormatSpeedFixed(snap?.UploadSpeed ?? 0).Trim();
        l.NetDownArrow = RenderKit.Text("↓", style.FigureFont, ReadableCached(NetDownArrowC, pal), true);
        l.NetDownVal = RenderKit.Text(dn, style.FigureFont, pal.Text, true);
        l.NetDownValSlotW = Math.Max(l.NetDownVal.WidthIncludingTrailingWhitespace, minSpeedSlot);
        l.NetUpArrow = RenderKit.Text("↑", style.FigureFont, ReadableCached(NetUpArrowC, pal), true);
        l.NetUpVal = RenderKit.Text(up, style.FigureFont, pal.Text, true);
        l.NetUpValSlotW = Math.Max(l.NetUpVal.WidthIncludingTrailingWhitespace, minSpeedSlot);

        if (snap is not null)
        {
            void AddUsageRing(List<(Glyph, Res, double, Color, FormattedText, double)> target, Glyph icon, Res res, double usage)
            {
                Color rc = ResColor(res, pal);
                Color figC = style.FigureResColor ? rc : RenderKit.LevelColor(usage, pal.Text, pal);
                var fig = RenderKit.Text($"{Math.Round(usage)}%", style.FigureFont, figC, true);
                double share = usage > 0 ? Math.Max(usage / 100.0, 0.05) : 0;
                target.Add((icon, res, share, rc, fig, Math.Max(fig.WidthIncludingTrailingWhitespace, minPctSlot)));
            }

            void AddTempRing(Glyph icon, Res res, double? temp)
            {
                if (temp is not { } tv || tv <= 0) return;
                Color tc = ComboTempColor(tv, pal);
                var fig = RenderKit.Text($"{Math.Round(tv)}°", style.FigureFont, tc, true);
                l.MidRings.Add((icon, res, Math.Clamp(tv / 100.0, 0.06, 1.0), tc, fig,
                    Math.Max(fig.WidthIncludingTrailingWhitespace, minTempSlot)));
            }

            // ① 左组：CPU / 内存 / GPU / 硬盘 占用环（C% / M% / G% / D%）
            AddUsageRing(l.LeftRings, Glyph.Cpu, Res.Cpu, snap.CpuUsage);
            AddUsageRing(l.LeftRings, Glyph.Mem, Res.Mem, snap.MemoryUsagePercent);
            AddUsageRing(l.LeftRings, Glyph.Gpu, Res.Gpu, snap.GpuUsage);
            AddUsageRing(l.LeftRings, Glyph.Disk, Res.Disk, snap.DiskUsagePercent);

            // ② 中组：CPU 温度环 + GPU 温度环 + 硬盘温度环 + 电池状态环（C° / G° / D° / B%⚡）
            AddTempRing(Glyph.Cpu, Res.Cpu, snap.CpuTemp);
            AddTempRing(Glyph.Gpu, Res.Gpu, snap.GpuTemp);
            AddTempRing(Glyph.Ssd, Res.Disk, snap.SsdTemp);
            if (snap.BatteryPercent is { } bpVal)
            {
                int pct = (int)Math.Round(Math.Clamp(bpVal, 0, 100));
                bool charging = snap.BatteryCharging;
                Color rc = charging
                    ? ReadableCached(ThermalCoolC, pal)
                    : pct <= 20 ? pal.Up
                    : pct <= 40 ? pal.Warning
                    : ResColor(Res.Batt, pal);
                Color figC = charging
                    ? ReadableCached(ThermalCoolC, pal)
                    : pct <= 20 ? pal.Up
                    : (style.FigureResColor ? rc : pal.Text);
                string label = charging ? $"{pct}%⚡" : $"{pct}%";
                var fig = RenderKit.Text(label, style.FigureFont, figC, true);
                l.MidRings.Add((Glyph.Battery, Res.Batt, Math.Clamp(pct / 100.0, 0.05, 1.0), rc, fig,
                    Math.Max(fig.WidthIncludingTrailingWhitespace, minPctSlot)));
            }
        }
        return l;
    }

    /// <summary>信息胶囊所需宽度（宿主用它设置窗口大小）。</summary>
    public double MeasureComboWidth() => LayoutCombo(Palette).CapsuleW;

    /// <summary>信息胶囊：03:08 [C]% [M]% [G]% │ [C]° [G]° [D]% │ ↓ 6.1K ↑ 120.5K（与 Windows 版 1:1 像素对齐）。</summary>
    private void DrawCombo(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        var L = LayoutCombo(pal);
        if (Snapshot is null) return;
        double x = r.X + (r.Width - L.ContentW) / 2;

        void Divider()
            => dc.DrawLine(RenderKit.PenOf(pal.Hairline, 1, 0.78),
                new Point(x + CompactGroupGap, cy - 9), new Point(x + CompactGroupGap, cy + 9));
        void Gap() { Divider(); x += CompactGroupGap * 2; }

        void DrawRingGroup(List<(Glyph Icon, Res Res, double Share, Color RingColor, FormattedText Figure, double FigureSlotW)> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var g = list[i];
                RenderKit.Ring(dc, new Point(x + L.Dial / 2, cy), L.Dial, 2.3, g.Share, pal.Track, g.RingColor);
                DrawGaugeCenter(dc, pal, g.Icon, g.Res, x, cy, L.Dial, g.RingColor);
                x += L.Dial + L.DialGap;
                dc.DrawText(g.Figure, new Point(x, cy - g.Figure.Height / 2));
                x += g.FigureSlotW;
                if (i < list.Count - 1) x += L.GaugeGap;
            }
        }

        // ① 时间
        dc.DrawText(L.Clock, new Point(x, cy - L.Clock.Height / 2));
        x += L.ClockW;

        // ② 左组（C% / M% / G%）
        if (L.LeftRings.Count > 0)
        {
            x += L.ClockGap;
            DrawRingGroup(L.LeftRings);
        }

        // ③ 中组（C° / G° / D%）
        if (L.MidRings.Count > 0)
        {
            Gap();
            DrawRingGroup(L.MidRings);
        }

        // ④ 右组（绿↓ / 红↑ + 纯白速率）
        Gap();
        dc.DrawText(L.NetDownArrow, new Point(x, cy - L.NetDownArrow.Height / 2));
        x += L.NetDownArrow.WidthIncludingTrailingWhitespace + ComboLayout.NetArrowGap;
        double dnOffset = L.NetDownValSlotW - L.NetDownVal.WidthIncludingTrailingWhitespace;
        dc.DrawText(L.NetDownVal, new Point(x + dnOffset, cy - L.NetDownVal.Height / 2));
        x += L.NetDownValSlotW + ComboLayout.NetPairGap;

        dc.DrawText(L.NetUpArrow, new Point(x, cy - L.NetUpArrow.Height / 2));
        x += L.NetUpArrow.WidthIncludingTrailingWhitespace + ComboLayout.NetArrowGap;
        double upOffset = L.NetUpValSlotW - L.NetUpVal.WidthIncludingTrailingWhitespace;
        dc.DrawText(L.NetUpVal, new Point(x + upOffset, cy - L.NetUpVal.Height / 2));
    }

    // ==================== 收起态 ====================
    // ============ 仪表盘（dash）布局 ============
    // 和时钟 / 信息胶囊一样：测量与绘制共用 LayoutDash 算出的数字。
    // 每项 = 小环（资源色）包同色图标 + 同色数值（对齐 BrimDeck「环 / 图标 / 数字三处同色」）。
    private const double DashPadX = 14;
    private const double DashRing = 16;        // 环直径
    private const double DashItemGap = 14;     // 项与项之间
    // 与 combo 共用同一套（CompactIconBox / CompactIconGap / CompactTempGap / CompactGroupGap）——统一后只有一处定义
    private const double DashIconBox = CompactIconBox, DashIconGap = CompactIconGap, DashTempGap = CompactTempGap;

    private sealed class DashLayout
    {
        public readonly List<(Glyph Icon, Res Res, bool Ok, FormattedText Text)> Temps = new();   // 温度组
        public readonly List<(Glyph Icon, Res Res, double Share, FormattedText Text)> Usage = new();  // 占用组（环包图标）
        public (Glyph Icon, double Share, Color Color, FormattedText Text)? Battery;
        public FormattedText NetDown = null!, NetUp = null!;
        /// <summary>渐变频谱柱（CPU 历史，对齐 BrimDeck 收起形态的柱状图）。</summary>
        public double[] Spectrum = Array.Empty<double>();
        public int SpectrumCount;
        /// <summary>剪贴板条数（对齐 BrimDeck 的收件箱图标 + 数字）。</summary>
        public int ClipCount;
        /// <summary>设备电量（收起态显示电量环，对齐 BrimDeck）。</summary>
        public IReadOnlyList<DeviceBattery.Device> Devices = Array.Empty<DeviceBattery.Device>();

        public double TempW => Temps.Sum(t => DashIconBox + DashIconGap + Math.Max(t.Text.WidthIncludingTrailingWhitespace, TempValueMinW) + DashTempGap) - (Temps.Count > 0 ? DashTempGap : 0);
        public double UsageW => Usage.Sum(u => DashRing + 5 + Math.Max(u.Text.WidthIncludingTrailingWhitespace, 34) + DashItemGap) - (Usage.Count > 0 ? DashItemGap : 0);
        public double BattW => Battery is { } b ? DashRing + 5 + Math.Max(b.Text.WidthIncludingTrailingWhitespace, 34) : 0;
        public const double NetGap = 10;
        public double NetW => NetDown.WidthIncludingTrailingWhitespace + NetGap + NetUp.WidthIncludingTrailingWhitespace;

        public double ContentW
        {
            get
            {
                double w = NetW; int groups = 1;
                if (SpectrumCount > 1) { w += SpectrumW; groups++; }
                if (ClipCount > 0) { w += ClipW; groups++; }
                if (Temps.Count > 0) { w += TempW; groups++; }
                if (Usage.Count > 0) { w += UsageW; groups++; }
                if (Battery is not null) { w += BattW; groups++; }
                if (Devices.Count > 0) { w += DevW; groups++; }
                return w + (groups - 1) * CompactGroupGap * 2;
            }
        }

        /// <summary>频谱柱宽度（10 根柱 + 间距）。</summary>
        public const double SpectrumW = 46;
        public const double SpectrumH = 20;
        /// <summary>剪贴板图标 + 数字宽度。</summary>
        public double ClipW => 12 + 4 + 16;
        /// <summary>设备电量环宽度（每个 14px 环 + 间距）。</summary>
        public double DevW => Devices.Count * (14 + 6) - 6;
        public double CapsuleW => ContentW + DashPadX * 2;
    }

    private DashLayout LayoutDash(Palette pal)
    {
        var snap = Snapshot;
        var l = new DashLayout();
        if (snap is null) return l;
        var st = snap.Status;
        bool Known(Core.Monitoring.Reading<double> r) => r.HasValue || r.Reason == "首个采样周期";

        // ① 温度组：图标 + 数值，颜色用对应资源色（过热才转警告/告警）
        foreach (var (icon, res, t) in new[] { (Glyph.Cpu, Res.Cpu, snap.CpuTemp), (Glyph.Gpu, Res.Gpu, snap.GpuTemp), (Glyph.Ssd, Res.Disk, snap.SsdTemp) })
        {
            if (res == Res.Disk && snap.SsdTemp is null && !st.Disk.HasValue) continue;
            bool ok = t is { } tv0 && tv0 > 0;
            double tv = t ?? 0;
            Color c = !ok ? pal.TextTertiary : tv >= RenderKit.CritPct ? pal.Up : tv >= RenderKit.WarnPct ? pal.Warning : ResColor(res, pal);
            l.Temps.Add((icon, res, ok, RenderKit.Text(ok ? $"{Math.Round(tv)}°" : "--", FontValue, c, true)));
        }
        // ② 占用组：环包图标
        if (Known(st.Memory)) l.Usage.Add((Glyph.Mem, Res.Mem, snap.MemoryUsagePercent / 100, RenderKit.Text($"{snap.MemoryUsagePercent:F0}%", FontValue, ResColor(Res.Mem, pal), true)));
        if (snap.GpuUsage > 0) l.Usage.Add((Glyph.Gpu, Res.Gpu, snap.GpuUsage / 100, RenderKit.Text($"{snap.GpuUsage:F0}%", FontValue, ResColor(Res.Gpu, pal), true)));
        if (st.Disk.HasValue) l.Usage.Add((Glyph.Disk, Res.Disk, snap.DiskUsagePercent / 100, RenderKit.Text($"{snap.DiskUsagePercent:F0}%", FontValue, ResColor(Res.Disk, pal), true)));
        // ③ 电池：低电量红、偏低橙、充电绿、否则蓝
        if (snap.BatteryPercent is { } bp)
        {
            Color bc = bp <= 20 ? pal.Up : bp <= 40 ? pal.Warning : snap.BatteryCharging ? DownC : ResColor(Res.Batt, pal);
            l.Battery = (Glyph.Battery, (double)bp / 100, bc, RenderKit.Text($"{Math.Round(bp)}%", FontValue, ReadableCached(bc, pal), true));
        }
        // ④ 网速
        l.NetDown = RenderKit.Text("↓" + Core.Monitoring.MonitorSnapshot.FormatSpeedFixed(snap.DownloadSpeed), FontValue, pal.Down);
        l.NetUp = RenderKit.Text("↑" + Core.Monitoring.MonitorSnapshot.FormatSpeedFixed(snap.UploadSpeed), FontValue, pal.Up);
        // ⑤ 渐变频谱柱：CPU 历史（对齐 BrimDeck 收起形态的柱状图）
        var spec = new double[20];
        int n = _history.Series(HistoryBuffer.Kind.Cpu, spec.Length, spec, 100);
        l.Spectrum = spec; l.SpectrumCount = n;
        // ⑥ 剪贴板条数
        l.ClipCount = Clips.Count;
        // ⑦ 设备电量（收起态显示电量环）
        l.Devices = Devices;
        return l;
    }

    /// <summary>
    /// 仪表盘收起胶囊：温度组 │ 占用组（环包图标）│ 电池 │ 网速。
    /// 环 / 图标 / 数字三处同色（对齐 BrimDeck），颜色独立于主题。
    /// </summary>
    private void DrawDash(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        var L = LayoutDash(pal);
        if (Snapshot is null) return;
        // 胶囊背景由外层统一画（不透明 + 描边 + 全圆角），这里不再重复画一层
        // —— 重复画会因透明度不同（0.94 vs 1.0）让 dash/combo 比 clock 略透，风格不统一。
        double x = r.X + (r.Width - L.ContentW) / 2;      // 内容居中
        double top = cy - 7;

        void Divider()
            => dc.DrawLine(RenderKit.PenOf(pal.Hairline, 1, 0.8), new Point(x + CompactGroupGap / 2, cy - 9), new Point(x + CompactGroupGap / 2, cy + 9));
        void Gap() { x += CompactGroupGap; Divider(); x += CompactGroupGap; }

        // ⓪ 渐变频谱柱（CPU 历史，蓝→青渐变）+ 剪贴板条数 + 设备电量环
        //    对齐 BrimDeck 收起形态：左侧柱状图、中间图标环、右侧读数。
        if (L.SpectrumCount > 1)
        {
            RenderKit.Spectrum(dc, new Rect(x, cy - 11, DashLayout.SpectrumW, DashLayout.SpectrumH),
                L.Spectrum, L.SpectrumCount, ResColor(Res.Cpu, pal), ResColor(Res.Mem, pal));
            x += DashLayout.SpectrumW;
            Gap();
        }
        if (L.ClipCount > 0)
        {
            DrawIcon(dc, Glyph.ClipBox, x, cy, pal.TextDim, 0.95);
            x += 13;
            dc.DrawText(RenderKit.Text($"{L.ClipCount}", FontValue, pal.Text, true), new Point(x, top));
            x += Math.Max(RenderKit.Text($"{L.ClipCount}", FontValue, pal.Text, true).WidthIncludingTrailingWhitespace, 16);
            Gap();
        }

        // ① 温度组
        for (int i = 0; i < L.Temps.Count; i++)
        {
            var t = L.Temps[i];
            DrawIcon(dc, t.Icon, x, cy, t.Ok ? ResColor(t.Res, pal) : pal.TextTertiary, 0.9);
            x += DashIconBox + DashIconGap;
            dc.DrawText(t.Text, new Point(x, top));
            x += Math.Max(t.Text.WidthIncludingTrailingWhitespace, TempValueMinW);   // 同 combo：只留最小槽位
            if (i < L.Temps.Count - 1) x += DashTempGap;
        }
        if (L.Temps.Count > 0) Gap();

        // ② 占用组：环包图标
        for (int i = 0; i < L.Usage.Count; i++)
        {
            var u = L.Usage[i];
            var c = ResColor(u.Res, pal);
            RenderKit.Ring(dc, new Point(x + DashRing / 2, cy), DashRing, 2.2, u.Share, pal.Track, c);
            DrawGaugeCenter(dc, pal, u.Icon, u.Res, x, cy, DashRing, c);
            x += DashRing + 5;
            dc.DrawText(u.Text, new Point(x, top));
            x += Math.Max(u.Text.WidthIncludingTrailingWhitespace, 34);
            if (i < L.Usage.Count - 1) x += DashItemGap;
        }
        if (L.Usage.Count > 0) Gap();

        // ③ 电池
        if (L.Battery is { } b)
        {
            RenderKit.Ring(dc, new Point(x + DashRing / 2, cy), DashRing, 2.2, b.Share, pal.Track, b.Color);
            DrawGaugeCenter(dc, pal, b.Icon, Res.Batt, x, cy, DashRing, b.Color);
            x += DashRing + 5;
            dc.DrawText(b.Text, new Point(x, top));
            x += Math.Max(b.Text.WidthIncludingTrailingWhitespace, 34);
            Gap();
        }

        // 设备电量环（对齐 BrimDeck 收起形态：鼠标/键盘/耳机/手柄各一个电量环）
        for (int i = 0; i < L.Devices.Count; i++)
        {
            var dev = L.Devices[i];
            Color dc2 = dev.Charging ? DownC : dev.Percent <= 20 ? pal.Up : dev.Percent <= 40 ? pal.Warning : ResColor(Res.Batt, pal);
            RenderKit.Ring(dc, new Point(x + 7, cy), 14, 2, dev.Percent / 100.0, pal.Track, dc2);
            x += 14 + 6;
        }
        if (L.Devices.Count > 0) Gap();

        // ④ 网速：一行，下载在前。方向语义色保留。
        RenderKit.Baseline(dc, L.NetDown, x, Math.Round(cy + FontValue * 0.36));
        x += L.NetDown.WidthIncludingTrailingWhitespace + DashLayout.NetGap;
        RenderKit.Baseline(dc, L.NetUp, x, Math.Round(cy + FontValue * 0.36));
    }

    /// <summary>时间胶囊：温度 / 网络 / 系统三组合并为一行，图标 + 数值同时显示。</summary>
    /// <summary>
    /// 时钟视图 = 信息胶囊：时间（大）+ 日期 + 天气。
    /// 简约——不塞系统监控读数（那些在展开后的监控页）。布局：
    ///   [ 14:32 | 11月24日 星期二 33 | ☂ 18° 北京 ]
    /// </summary>
    // ============ 收起态字号阶梯 ============
    // 之前三个收起视图各定各的，一共用了 9 种字号（9.5 / 10 / 11 / 11.5 / 12.5 / 15 / 22 …），
    // 一个 46px 高的胶囊里塞 4 种层级，看着"奇奇怪怪"（2026-11-24 用户反馈）。
    // 统一成 4 级，**所有收起视图只用这四个**：
    private const double FontHero = 22;      // 主数值：时钟的时间
    private const double FontValue = 13;     // 数值：百分比 / 温度 / 网速 / 日期
    private const double FontBody = 11.5;    // 正文：天气、副标题
    private const double FontLabel = 10;     // 标签：城市、单位缩写

    // ============ 时钟胶囊布局 ============
    // 测量和绘制**共用**下面这套 Layout 计算量出来的数字。
    // 之前测量（MeasureClockWidth）和绘制（DrawClock）各写一遍公式，三处对不上
    // （秒间距 3 vs 6、天气图标前少算 8px），合计少算 11px，城市名被顶出胶囊外
    // （2026-11-24 用户截图："Tokyo" 出框）。
    private const double ClockPadX = 18;      // 胶囊左右内边距
    private const double ClockColGap = 14;    // 三个分区的间距（分隔线居中）

    /// <summary>时钟胶囊各段的文本与槽宽（测量与绘制共用，保证零抖动与精确居中）。</summary>
    private sealed class ClockLayout
    {
        public FormattedText Hour = null!, Colon = null!, Minute = null!, Sec = null!;
        public FormattedText DateTop = null!, DateBottom = null!;
        public double HourSlotW, ColonW, MinuteSlotW, SecPillW;
        public double SecProgress;
        public bool ColonBright;
        public Glyph? Icon; public Color IconColor;
        public FormattedText? Temp, City;
        public bool HasWeather;
        public FormattedText? BattText;
        public Color BattColor;
        public double BattShare;
        public bool HasBattery;

        public const double RingSize = 15;
        public const double RingGap = 8;
        public const double SecGap = 6;
        public const double SecPillPadX = 4.5;
        public const double SecPillH = 17;
        public const double IconW = 15;
        public const double IconGap = 7;
        public const double BattRingSize = 15;
        public const double BattGap = 6;

        public double TimeBlockW => HourSlotW + ColonW + MinuteSlotW;
        public double LeftW => RingSize + RingGap + TimeBlockW + SecGap + SecPillW;
        public double DateW => Math.Max(DateTop.WidthIncludingTrailingWhitespace, DateBottom.WidthIncludingTrailingWhitespace);
        public double WeatherTextW => Math.Max(
            Temp?.WidthIncludingTrailingWhitespace ?? 0,
            City?.WidthIncludingTrailingWhitespace ?? 0);
        public double WeatherW => HasWeather ? IconW + IconGap + WeatherTextW : 0;
        public double BattW => HasBattery && BattText is not null
            ? BattRingSize + BattGap + BattText.WidthIncludingTrailingWhitespace : 0;

        /// <summary>内容总宽 = 秒进环+时间+秒徽章 + 双行日期 + 双行天气 + 环形电池。</summary>
        public double ContentW => LeftW + ClockColGap + DateW
            + (HasWeather ? ClockColGap + WeatherW : 0)
            + (HasBattery ? ClockColGap + BattW : 0);
        /// <summary>胶囊宽度 = 内容 + 左右内边距。</summary>
        public double CapsuleW => ContentW + ClockPadX * 2;
    }

    private static string TimePeriodLabel(int hour) => CompactDisplayHelpers.TimePeriodLabel(hour);

    /// <summary>把颜色往基准色混（降低饱和度）：委托共享 <see cref="ColorMath.Mute"/>。</summary>
    private static Color Mute(Color c, Color toward, double towardShare)
        => RenderKit.ToAv(ColorMath.Mute(RenderKit.ToRgba(c), RenderKit.ToRgba(toward), towardShare));

    /// <summary>城市名的最大宽度：超过就尾部省略。</summary>
    private const double ClockCityMaxW = 104;

    /// <summary>
    /// 排出时钟胶囊的版式（Apple Watch / Standby 风格层次）：
    /// 左侧 15px 秒进环 + 锁定等宽槽的 HH:mm（呼吸冒号）+ 秒数微胶囊 │ 双行星期时段/月日 │ 彩色天气图标+温度/城市 │ 环形电池。
    /// </summary>
    private ClockLayout LayoutClock(Palette pal)
    {
        var now = DateTime.Now;
        var (wGlyph, wColor, weatherText, temp, city) = WeatherParts(pal);
        bool colonBright = (now.Second & 1) == 0;
        var hourTxt = RenderKit.Text(now.ToString("HH"), FontHero, pal.Text, true);
        var colonTxt = RenderKit.Text(":", FontHero, colonBright ? pal.Text : Mute(pal.TextDim, pal.Text, 0.25), true);
        var minTxt = RenderKit.Text(now.ToString("mm"), FontHero, pal.Text, true);
        var secTxt = RenderKit.Text(now.ToString("ss"), FontLabel, pal.Accent, true);

        double digitPairW = RenderKit.Text("00", FontHero, pal.Text, true).WidthIncludingTrailingWhitespace;
        double secPairW = RenderKit.Text("00", FontLabel, pal.Accent, true).WidthIncludingTrailingWhitespace;

        var l = new ClockLayout
        {
            Hour = hourTxt,
            Colon = colonTxt,
            Minute = minTxt,
            Sec = secTxt,
            HourSlotW = Math.Max(hourTxt.WidthIncludingTrailingWhitespace, digitPairW),
            ColonW = colonTxt.WidthIncludingTrailingWhitespace,
            MinuteSlotW = Math.Max(minTxt.WidthIncludingTrailingWhitespace, digitPairW),
            SecPillW = Math.Max(secTxt.WidthIncludingTrailingWhitespace, secPairW) + ClockLayout.SecPillPadX * 2,
            SecProgress = now.Second / 60.0,
            ColonBright = colonBright,
            DateTop = RenderKit.Text($"{I18n.T(WeekdayShort(now.DayOfWeek))} · {I18n.T(TimePeriodLabel(now.Hour))}", 9.5, pal.TextDim, true),
            DateBottom = RenderKit.Text(now.ToString("M月d日"), 11.5, pal.Text, true),
            Icon = wGlyph,
            IconColor = wColor,
            HasWeather = weatherText is not null && wGlyph is not null,
        };
        if (l.HasWeather)
        {
            if (temp is { } tp) l.Temp = RenderKit.Text($"{Math.Round(tp)}°", 12.5, pal.Text, true);
            if (city is { Length: > 0 } cs)
            {
                var full = RenderKit.Text(cs, 9.5, pal.TextDim);
                l.City = full.WidthIncludingTrailingWhitespace <= ClockCityMaxW
                    ? full
                    : RenderKit.Trimmed(cs, 9.5, pal.TextDim, ClockCityMaxW, false);
            }
        }
        if (Snapshot?.BatteryPercent is { } bpVal)
        {
            l.HasBattery = true;
            int pct = (int)Math.Round(Math.Clamp(bpVal, 0, 100));
            bool chg = Snapshot.BatteryCharging;
            l.BattShare = pct / 100.0;
            l.BattColor = chg ? DownC : pct <= 20 ? pal.Up : pct <= 40 ? pal.Warning : ResColor(Res.Batt, pal);
            string label = chg ? $"{pct}%⚡" : $"{pct}%";
            l.BattText = RenderKit.Text(label, 12, pct <= 20 && !chg ? pal.Up : pal.Text, true);
        }
        return l;
    }

    /// <summary>时钟胶囊所需宽度（宿主用它设置窗口大小）。</summary>
    public double MeasureClockWidth() => LayoutClock(Palette).CapsuleW;
    /// <summary>时间胶囊：秒进环 + 呼吸冒号时间 + 秒数微胶囊 │ 双行日期 │ 彩色天气 │ 环形电池。</summary>
    private void DrawClock(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        var L = LayoutClock(pal);
        double x = r.X + (r.Width - L.ContentW) / 2;
        double mid = cy;

        // ① 15px 实时秒进环（随秒数平滑填充，中心小圆点呼吸）
        var ringCenter = new Point(x + ClockLayout.RingSize / 2, mid);
        RenderKit.Ring(dc, ringCenter, ClockLayout.RingSize, 2.0, Math.Max(0.03, L.SecProgress), pal.Track, pal.Accent);
        dc.DrawEllipse(RenderKit.Faint(pal.Accent, L.ColonBright ? 0.95 : 0.45), null, ringCenter, 2.0, 2.0);
        x += ClockLayout.RingSize + ClockLayout.RingGap;

        // ② 主时间（等宽槽防抖）+ 呼吸冒号 + 秒数微胶囊
        double timeTop = mid - L.Hour.Height / 2;
        double hOff = (L.HourSlotW - L.Hour.WidthIncludingTrailingWhitespace) / 2;
        double mOff = (L.MinuteSlotW - L.Minute.WidthIncludingTrailingWhitespace) / 2;
        dc.DrawText(L.Hour, new Point(x + hOff, timeTop));
        dc.DrawText(L.Colon, new Point(x + L.HourSlotW, timeTop - 1));
        dc.DrawText(L.Minute, new Point(x + L.HourSlotW + L.ColonW + mOff, timeTop));

        double pillX = x + L.TimeBlockW + ClockLayout.SecGap;
        var pillRect = SafeRect(pillX, mid - ClockLayout.SecPillH / 2 + 1, L.SecPillW, ClockLayout.SecPillH);
        dc.DrawRectangle(RenderKit.Faint(pal.Accent, 0.14), RenderKit.PenOf(pal.Accent, 0.8, 0.32), new RoundedRect(pillRect, 6));
        dc.DrawText(L.Sec, new Point(
            pillRect.X + (pillRect.Width - L.Sec.WidthIncludingTrailingWhitespace) / 2,
            pillRect.Y + (pillRect.Height - L.Sec.Height) / 2));
        x = pillX + L.SecPillW;

        void Divider(double px)
            => dc.DrawLine(RenderKit.PenOf(pal.Hairline, 1, 0.38), new Point(px, mid - 7), new Point(px, mid + 7));

        // ③ 双行日期（上：星期·时段，下：月日）
        Divider(x + ClockColGap / 2);
        x += ClockColGap;
        double dateStackH = L.DateTop.Height + 1 + L.DateBottom.Height;
        double dateY = mid - dateStackH / 2;
        dc.DrawText(L.DateTop, new Point(x, dateY));
        dc.DrawText(L.DateBottom, new Point(x, dateY + L.DateTop.Height + 1));
        x += L.DateW;

        // ④ 天气：亮色矢量图标 + 双行温度/城市
        if (L.HasWeather && L.Icon is { } g)
        {
            Divider(x + ClockColGap / 2);
            x += ClockColGap;
            DrawIcon(dc, g, x, mid, Mute(L.IconColor, pal.Text, 0.22), ClockLayout.IconW / 12.0);
            x += ClockLayout.IconW + ClockLayout.IconGap;
            if (L.Temp is not null && L.City is not null)
            {
                double wh = L.Temp.Height + 0.5 + L.City.Height;
                double wy = mid - wh / 2;
                dc.DrawText(L.Temp, new Point(x, wy));
                dc.DrawText(L.City, new Point(x, wy + L.Temp.Height + 0.5));
            }
            else if (L.Temp is not null)
            {
                dc.DrawText(L.Temp, new Point(x, mid - L.Temp.Height / 2));
            }
            else if (L.City is not null)
            {
                dc.DrawText(L.City, new Point(x, mid - L.City.Height / 2));
            }
            x += L.WeatherTextW;
        }

        // ⑤ 环形本机电池（带电池机型显示）
        if (L.HasBattery && L.BattText is not null)
        {
            Divider(x + ClockColGap / 2);
            x += ClockColGap;
            RenderKit.Ring(dc, new Point(x + ClockLayout.BattRingSize / 2, mid), ClockLayout.BattRingSize, 2.0, L.BattShare, pal.Track, L.BattColor);
            x += ClockLayout.BattRingSize + ClockLayout.BattGap;
            dc.DrawText(L.BattText, new Point(x, mid - L.BattText.Height / 2));
        }
    }

    /// <summary>媒体律动收起胶囊（对齐 Windows 版 DrawMedia：圆角唱片 + 实时歌词/歌名 + 5 根律动柱）。</summary>
    public double MeasureMediaWidth()
    {
        var m = Media;
        if (!m.HasMedia)
            return RenderKit.Text("暂无正在播放的媒体", FontBody, Palette.TextDim).WidthIncludingTrailingWhitespace + 68;
        string label = m.IsPlaying && !string.IsNullOrWhiteSpace(m.LyricCurrent)
            ? $"♪ {m.LyricCurrent}"
            : (string.IsNullOrEmpty(m.Artist) ? m.Title : $"{m.Title} · {m.Artist}");
        double textW = Math.Min(230, RenderKit.Trimmed(label, FontBody, Palette.Text, 230, true).WidthIncludingTrailingWhitespace);
        return 14 + 28 + 10 + textW + 12 + 24 + 14;
    }

    private void DrawMedia(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        var m = Media;
        double x = r.X + 14;
        var cover = SafeRect(x, cy - 14, 28, 28);
        dc.DrawRectangle(RenderKit.BrushOf(pal.Elevated), RenderKit.PenOf(pal.Rim, 0.8, 0.5), new RoundedRect(cover, 7));
        var miniArt = ResolveMediaArtwork(m.ArtworkBytes);
        if (miniArt is not null)
        {
            using (dc.PushClip(new RoundedRect(cover, 7)))
                dc.DrawImage(miniArt, cover);
            dc.DrawRectangle(null, RenderKit.PenOf(pal.Rim, 0.8, 0.5), new RoundedRect(cover, 7));
        }
        else
        {
            var center = new Point(x + 14, cy);
            dc.DrawEllipse(RenderKit.Faint(pal.Accent, 0.22), RenderKit.PenOf(pal.Accent, 1.2, 0.8), center, 8.5, 8.5);
            dc.DrawEllipse(RenderKit.BrushOf(pal.Accent), null, center, 2.8, 2.8);
        }
        x += 28 + 10;

        if (!m.HasMedia)
        {
            var idle = RenderKit.Text("暂无正在播放的媒体", FontBody, pal.TextDim);
            dc.DrawText(idle, new Point(x, cy - idle.Height / 2));
            return;
        }

        const int barCount = 5;
        const double barW = 3.2, barGap = 2.0, barMaxH = 18;
        double waveTotalW = barCount * barW + (barCount - 1) * barGap;
        double waveX = r.Right - 14 - waveTotalW;
        var bars = AudioBars;
        for (int i = 0; i < barCount; i++)
        {
            double v = m.IsPlaying && bars is { Length: > 0 }
                ? Math.Clamp(bars[(i * 3) % bars.Length], 0.18, 1.0)
                : (0.22 + (i % 2) * 0.12);
            double bh = Math.Max(4, v * barMaxH);
            dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null,
                new RoundedRect(SafeRect(waveX + i * (barW + barGap), cy - bh / 2, barW, bh), barW / 2));
        }

        double availW = Math.Max(40, waveX - 12 - x);
        bool showLyric = m.IsPlaying && !string.IsNullOrWhiteSpace(m.LyricCurrent);
        string label = showLyric
            ? $"♪ {m.LyricCurrent}"
            : (string.IsNullOrEmpty(m.Artist) ? m.Title : $"{m.Title} · {m.Artist}");
        var txt = RenderKit.Trimmed(label, FontBody, showLyric ? pal.Accent : pal.Text, availW, true);
        dc.DrawText(txt, new Point(x, cy - txt.Height / 2));
    }

    /// <summary>星期两字缩写（委托共享 <see cref="CompactDisplayHelpers.WeekdayShort"/>）。</summary>
    private static string WeekdayShort(DayOfWeek d) => CompactDisplayHelpers.WeekdayShort(d);

    /// <summary>dash 胶囊所需宽度（宿主用它设置窗口大小）。</summary>
    public double MeasureDashWidth() => LayoutDash(Palette).CapsuleW;

    /// <summary>天气的绘制部分（图标/颜色/文字/温度/城市）。</summary>
    private (Glyph? glyph, Color color, string? text, double? temp, string? city) WeatherParts(Palette pal)
    {
        var w = Weather;
        if (w is null) return (null, pal.TextDim, null, null, null);
        return (WeatherGlyph(w.Condition), WeatherColor(w.Condition, pal), w.Condition, w.Temp, w.City);
    }

    /// <summary>天气现象 → 图标（委托共享 <see cref="CompactDisplayHelpers.WeatherGlyph"/>）。</summary>
    private static Glyph WeatherGlyph(string condition) => CompactDisplayHelpers.WeatherGlyph(condition) switch
    {
        WeatherGlyphKind.Bolt => Glyph.Bolt,
        WeatherGlyphKind.Rain => Glyph.Rain,
        WeatherGlyphKind.Snow => Glyph.Snow,
        WeatherGlyphKind.Fog => Glyph.Fog,
        WeatherGlyphKind.Cloud => Glyph.Cloud,
        _ => Glyph.Sun,
    };

    /// <summary>天气的语义色（委托共享 <see cref="CompactDisplayHelpers.WeatherColor"/>）。</summary>
    private static Color WeatherColor(string condition, Palette pal)
        => RenderKit.ToAv(CompactDisplayHelpers.WeatherColor(condition, RenderKit.ToRgba(pal.TextDim)));
}
