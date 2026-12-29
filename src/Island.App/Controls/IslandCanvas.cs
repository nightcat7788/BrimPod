using System.Windows;
using System.Windows.Media;
using Island.App.Animation;
using Island.App.Services;
using Island.App.Themes;
using Island.Core.Monitoring;
using static Island.App.Controls.RenderKit;

namespace Island.App.Controls;

/// <summary>
/// 灵动岛自绘控件（与 macOS 版 Island.Avalonia 视觉对齐）：
/// - 外壳：默认启用 Vibe Island 式「刘海融合造型」（不透明底 + 顶部内凹圆弧 + 凹口描边 + 双耳微高光），
///   关闭时退回不透明纯圆角药丸胶囊；
/// - 时间胶囊（clock）：大号时间 + 基线对齐秒数 │ 日期·星期 │ 矢量天气图标 + 温度 + 城市；
/// - 信息胶囊（combo）：时间 + C/M/G/D 360° 标识环与数字主角百分比 │ 温度组 │ 单行上下行网速；
/// - 仪表盘（dash）：CPU 历史蓝青频谱柱 │ 剪贴板条数 │ 温度组 │ 占用环组 │ 电池 │ 设备电量环 │ 网速；
/// - 同时保留 Windows 端扩展收起视图（pet / monitor / devices / clipboard / window）与音量/高温活动浮条。
/// </summary>
public sealed class IslandCanvas : DpiAwareElement
{
    // ============ 收起态统一四级字号阶梯（与 macOS 版一致） ============
    private const double FontHero = 22;      // 主数值：时间胶囊的大号时间
    private const double FontValue = 13;     // 数值：百分比 / 温度 / 网速 / 日期
    private const double FontBody = 11.5;    // 正文：秒数 / 副标题
    private const double FontLabel = 10;     // 标签：城市名 / 缩写

    private const double ClockPadX = 18;
    private const double ClockColGap = 14;

    private const double ComboPadX = 16;
    private const double CompactIconBox = 12 * 0.9;
    private const double CompactIconGap = 4;
    private const double CompactTempGap = 10;
    private const double TempValueMinW = 22;
    private const double CompactGroupGap = 11;

    private const double DashPadX = 14;
    private const double DashRing = 16;
    private const double DashItemGap = 14;

    public static readonly DependencyProperty PaletteProperty =
        DependencyProperty.Register(nameof(Palette), typeof(Palette), typeof(IslandCanvas),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsExpandedProperty =
        DependencyProperty.Register(nameof(IsExpanded), typeof(bool), typeof(IslandCanvas),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CompactViewProperty =
        DependencyProperty.Register(nameof(CompactView), typeof(string), typeof(IslandCanvas),
            new FrameworkPropertyMetadata("combo", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SnapshotProperty =
        DependencyProperty.Register(nameof(Snapshot), typeof(MonitorSnapshot), typeof(IslandCanvas),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public Palette? Palette { get => (Palette?)GetValue(PaletteProperty); set => SetValue(PaletteProperty, value); }
    public bool IsExpanded { get => (bool)GetValue(IsExpandedProperty); set => SetValue(IsExpandedProperty, value); }
    public string CompactView { get => (string)GetValue(CompactViewProperty); set => SetValue(CompactViewProperty, value); }
    public MonitorSnapshot? Snapshot { get => (MonitorSnapshot?)GetValue(SnapshotProperty); set => SetValue(SnapshotProperty, value); }

    // 宿主注入的形态与装饰参数
    public Rect BodyRect { get; set; }              // 窗口 DIP 坐标
    public double DripRadius { get; set; }
    public double Squash { get; set; } = 1;
    public string Edge { get; set; } = "top";
    public Point LookPoint { get; set; }
    public bool PointerNear { get; set; }
    public bool IsIndicator { get; set; }

    /// <summary>收起态贴顶刘海造型（默认 false = 与 macOS 时间胶囊一致的悬浮纯圆角胶囊；true = 贴顶肩角刘海）。</summary>
    public bool DecorNotch { get; set; } = false;
    /// <summary>液态玻璃反光档位（soft / subtle / crystal / off）。</summary>
    public string GlassReflection { get; set; } = LiquidGlassStyle.Soft;
    /// <summary>环内显示 C/M/G/D 字母标识（关=12×12 矢量图标）。</summary>
    public bool DecorLetters { get; set; } = true;
    /// <summary>信息胶囊数字主角样式（true=17px 粗体数字主角；false=经典同级版）。</summary>
    public bool ComboNumericHero { get; set; } = true;

    /// <summary>CPU 历史序列（0..1，供 dash 频谱柱渲染）。</summary>
    public double[]? CpuHistory { get; set; }
    public int CpuHistoryCount { get; set; }

    /// <summary>当前系统媒体会话快照与实时音频律动频谱（供 media 胶囊渲染）。</summary>
    public MediaSnapshot? Media { get; set; }
    public double[]? AudioBars { get; set; }

    public WeatherInfo? Weather { get; set; }
    public ThermalSnapshot? Thermal { get; set; }
    public (string Proc, string Title)? ActiveWindow { get; set; }
    public bool MicActive { get; set; }
    public ActivityView? Activity { get; set; }
    public CountdownSnapshot Countdown { get; set; }
    public Rect TimerAckRect { get; private set; }
    public Rect TimerRestartRect { get; private set; }
    public IReadOnlyList<ResolvedPluginCard>? PluginCards { get; set; }
    public IReadOnlyList<QuotaColumnSnapshot>? AiQuotaSnapshots { get; set; }
    public bool AiShowRemaining { get; set; }
    public bool AiNestedRings { get; set; } = true;
    public bool AiRingLetters { get; set; } = true;
    public int AiQuotaWarningPercent { get; set; } = 70;
    public int AiQuotaCriticalPercent { get; set; } = 90;

    public HashSet<string>? DashItems { get; set; }
    private bool Want(string key) => DashItems is null || DashItems.Contains(key);

    public HashSet<string>? ComboItems { get; set; }
    private bool WantCombo(string key) => ComboItems is null || ComboItems.Contains(key);

    private readonly PetFace _pet = new();
    public PetFace Pet => _pet;

    /// <summary>伙伴互动引擎不可变快照（由宿主同步注入，热路径零分配）。</summary>
    public PetStateSnapshot PetState { get; set; }
    /// <summary>是否允许在收起态小形象下方显示 1.5s 轻语情绪气泡。</summary>
    public bool PetBubbleEnabled { get; set; } = true;

    /// <summary>情绪气泡激活时胶囊下方/上方所需净空高度（空闲严格返回 0）。</summary>
    public const double PetBubbleClearanceH = 28.0;

    /// <summary>当前是否应显示收起态情绪气泡（严格避让全屏隐藏、非 pet 视图、倒计时完成横幅与 IME/活动浮条）。</summary>
    public bool ShouldShowPetBubble
    {
        get
        {
            if (IsExpanded || IsIndicator || !PetBubbleEnabled) return false;
            if (!string.Equals(CompactView, "pet", StringComparison.Ordinal)) return false;
            if (Countdown.IsFinished) return false;
            if (Activity is { } act && DateTime.Now < act.Until) return false;
            var b = PetState.Bubble;
            return b.Active && !string.IsNullOrWhiteSpace(b.Text);
        }
    }

    /// <summary>测算收起态情绪气泡宽度（不显示时严格返回 0，零占位）。</summary>
    public double MeasurePetBubbleWidth()
    {
        if (!ShouldShowPetBubble) return 0;
        var pal = Palette ?? Palette.Dark;
        string txt = I18n.T(PetState.Bubble.Text);
        var ft = Trimmed(txt, 10.0, pal.Text, 160, true, Ppd);
        return Math.Clamp(Math.Ceiling(ft.WidthIncludingTrailingWhitespace) + 20, 48, 178);
    }

    // ---- 资源色与浅色主题 WCAG 对比度校正（与 macOS 版一致） ----
    private static readonly Color CpuC = Color.FromRgb(0x2E, 0x9B, 0xFF);
    private static readonly Color MemC = Color.FromRgb(0x4F, 0xE3, 0xD7);
    private static readonly Color GpuC = Color.FromRgb(0xF2, 0x72, 0xA8);
    private static readonly Color DiskC = Color.FromRgb(0x5F, 0xD3, 0xA0);
    private static readonly Color BattC = Color.FromRgb(0x3F, 0xB8, 0xFF);
    private static readonly Color NetC = Color.FromRgb(0x6F, 0xB8, 0xFF);
    private static readonly Color DownC = Color.FromRgb(0x60, 0xC0, 0x78);
    private static readonly Color UpC = Color.FromRgb(0xD8, 0x90, 0x78);

    private enum Res { Cpu, Mem, Gpu, Disk, Batt, Net }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Color, Palette), Color> _readableCache = new();

    private static Color ResColor(Res r, Palette pal) => r switch
    {
        Res.Cpu => ReadableCached(CpuC, pal),
        Res.Mem => ReadableCached(MemC, pal),
        Res.Gpu => ReadableCached(GpuC, pal),
        Res.Disk => ReadableCached(DiskC, pal),
        Res.Batt => ReadableCached(BattC, pal),
        _ => ReadableCached(NetC, pal),
    };

    private static Color ReadableCached(Color c, Palette pal)
        => _readableCache.GetOrAdd((c, pal), static k => Readable(k.Item1, k.Item2));

    private static Color Readable(Color c, Palette pal, double min = 3.0)
    {
        if (pal.IsDark) return c;
        double bg = RelativeLuminance(pal.Surface);
        if (ContrastRatio(RelativeLuminance(c), bg) >= min) return c;
        var hsv = ColorToHsv(c);
        for (int i = 1; i <= 12; i++)
        {
            double v = hsv.v * (1 - i * 0.07);
            double s = Math.Min(1, hsv.s + i * 0.03);
            var cand = ColorFromHsv(hsv.h, s, Math.Max(0.08, v));
            if (ContrastRatio(RelativeLuminance(cand), bg) >= min) return cand;
        }
        return ColorFromHsv(hsv.h, Math.Min(1, hsv.s + 0.3), 0.15);
    }

    private static double RelativeLuminance(Color c)
    {
        static double Lin(byte b) { double x = b / 255.0; return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    private static double ContrastRatio(double l1, double l2)
    {
        double a = Math.Max(l1, l2), b = Math.Min(l1, l2);
        return (a + 0.05) / (b + 0.05);
    }

    private static (double h, double s, double v) ColorToHsv(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        double h = 0;
        if (d > 0)
        {
            if (max == r) h = ((g - b) / d) % 6;
            else if (max == g) h = (b - r) / d + 2;
            else h = (r - g) / d + 4;
            h *= 60; if (h < 0) h += 360;
        }
        return (h, max == 0 ? 0 : d / max, max);
    }

    private static Color ColorFromHsv(double h, double s, double v)
    {
        double c = v * s, x = c * (1 - Math.Abs((h / 60) % 2 - 1)), m = v - c;
        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0.0), < 120 => (x, c, 0.0), < 180 => (0.0, c, x),
            < 240 => (0.0, x, c), < 300 => (x, 0.0, c), _ => (c, 0.0, x),
        };
        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round((r + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((g + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((b + m) * 255), 0, 255));
    }

    private static Color Mute(Color c, Color toward, double towardShare)
        => Color.FromRgb(
            (byte)Math.Clamp(Math.Round(c.R + (toward.R - c.R) * towardShare), 0, 255),
            (byte)Math.Clamp(Math.Round(c.G + (toward.G - c.G) * towardShare), 0, 255),
            (byte)Math.Clamp(Math.Round(c.B + (toward.B - c.B) * towardShare), 0, 255));

    // ---------- 主渲染 ----------
    protected override void OnRender(DrawingContext dc)
    {
        var pal = Palette ?? Palette.Dark;
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        if (BodyRect.Width <= 0 || BodyRect.Height <= 0) return;

        var r = BodyRect;
        double squeezed = r.Height * Easing.Clamp(Squash, 0.5, 1.2);
        r = RenderKit.SafeRect(r.X, r.Y + (r.Height - squeezed) / 2, r.Width, squeezed);

        double glassGain = LiquidGlassStyle.GainOf(GlassReflection, pal.SquareCorners);

        // 展开态 / 指示条模式（对齐 macOS DrawExpanded：独立悬浮圆角面板，不带刘海耳翼）
        if (IsExpanded)
        {
            double expCorner = pal.SquareCorners ? 3 : 20;
            dc.DrawRoundedRectangle(Faint(Colors.Black, 0.24), null,
                RenderKit.SafeRect(r.X, r.Y + 2, r.Width, r.Height), expCorner + 1, expCorner + 1);
            dc.DrawRoundedRectangle(BrushOf(pal.Surface), null, r, expCorner, expCorner);
            if (glassGain > 0.02)
            {
                var expSheen = GlassSheenBrush(pal, pal.Accent, glassGain, 0.55);
                if (expSheen is not null)
                    dc.DrawRoundedRectangle(expSheen, null, r, expCorner, expCorner);
            }
            dc.DrawRoundedRectangle(null, GlassRimPen(pal, pal.Accent, glassGain, 1.05), r, expCorner, expCorner);
            return;
        }
        if (IsIndicator)
        {
            double indCorner = pal.SquareCorners ? 2 : r.Height / 2;
            dc.DrawRoundedRectangle(Faint(pal.Surface, 0.92), GlassRimPen(pal, pal.Accent, glassGain, 1.0), r, indCorner, indCorner);
            return;
        }

        double cy = r.Y + r.Height / 2;
        bool notchDrawn = DecorNotch && Edge == "top" && !pal.SquareCorners
            && DrawTopShoulderNotch(dc, pal, r, earR: Math.Min(9, r.Height * 0.27), botR: Math.Min(15, r.Height * 0.44));
        if (!notchDrawn)
        {
            double corner = pal.SquareCorners ? Math.Min(3, r.Height / 2) : r.Height / 2;
            // 柔和底影 + 不透明纯圆角药丸胶囊 + 145° 双峰液态玻璃折光倒角
            if (!pal.SquareCorners)
            {
                dc.DrawRoundedRectangle(Faint(Colors.Black, 0.26), null,
                    RenderKit.SafeRect(r.X, r.Y + 1.5, r.Width, r.Height), corner, corner);
            }
            dc.DrawRoundedRectangle(BrushOf(pal.Surface), null, r, corner, corner);
            if (glassGain > 0.02 && r.Width > 24 && r.Height > 16)
            {
                var pillSheen = GlassSheenBrush(pal, pal.Accent, glassGain, 0.72);
                if (pillSheen is not null)
                    dc.DrawRoundedRectangle(pillSheen, null, r, corner, corner);
            }
            else if (!pal.SquareCorners && r.Width > 24 && r.Height > 16)
            {
                dc.DrawRoundedRectangle(Faint(Colors.White, 0.038), null,
                    RenderKit.SafeRect(r.X + 1, r.Y + 1, Math.Max(4, r.Width - 2), Math.Max(2, r.Height * 0.34)),
                    Math.Max(1, corner - 1), Math.Max(1, corner - 1));
            }
            dc.DrawRoundedRectangle(null, GlassRimPen(pal, pal.Accent, glassGain, 1.05), r, corner, corner);
            if ( DripRadius > 0.2 )
            {
                (double line, double centerU) = Edge switch
                {
                    "top" => (r.Top, r.X + r.Width / 2),
                    "bottom" => (r.Bottom, r.X + r.Width / 2),
                    "left" => (r.Left, r.Y + r.Height / 2),
                    "right" => (r.Right, r.Y + r.Height / 2),
                    _ => (0, 0),
                };
                var drip = LiquidGeometry.Drip(Edge, line, centerU, DripRadius);
                if (drip is not null) dc.DrawGeometry(BrushOf(pal.Surface), null, drip);
            }
        }

        double contentCy = cy;

        // 隐私绿点（麦克风使用中）
        if (MicActive)
        {
            double dotX = r.Right - r.Height * 0.38, dotY = r.Y + r.Height * 0.28;
            dc.DrawEllipse(BrushOf(Color.FromRgb(0x3F, 0xC1, 0x5E)), null, new Point(dotX, dotY), 3.2, 3.2);
            dc.DrawEllipse(null, PenOf(Color.FromRgb(0x3F, 0xC1, 0x5E), 1.1, 0.45), new Point(dotX, dotY), 5.0, 5.0);
        }

        TimerAckRect = Rect.Empty;
        TimerRestartRect = Rect.Empty;
        if (Activity is { } act && DateTime.Now < act.Until)
        {
            DrawActivity(dc, pal, r, contentCy, act);
        }
        else
        {
            DrawCompact(dc, pal, r, contentCy);
            if (ShouldShowPetBubble)
                DrawCollapsedPetBubble(dc, pal, r);
        }
    }

    private void DrawCollapsedPetBubble(DrawingContext dc, Palette pal, Rect bodyRect)
    {
        var bubble = PetState.Bubble;
        if (!bubble.Active || string.IsNullOrWhiteSpace(bubble.Text)) return;

        double alpha = Math.Clamp(bubble.RemainingSeconds / 0.25, 0.0, 1.0);
        if (alpha <= 0.02) return;

        double ppd = Ppd;
        string translated = I18n.T(bubble.Text);
        var txtCol = Color.FromArgb((byte)(255 * alpha), pal.Text.R, pal.Text.G, pal.Text.B);
        var ft = Trimmed(translated, 10.0, txtCol, 158, true, ppd);
        double bw = Math.Clamp(Math.Ceiling(ft.WidthIncludingTrailingWhitespace) + 18, 46, 176);
        const double bh = 20.0;
        const double gap = 5.0;

        double bx = bodyRect.X + (bodyRect.Width - bw) * 0.5;
        if (ActualWidth > bw + 4)
            bx = Math.Clamp(bx, 2.0, ActualWidth - bw - 2.0);
        double by = Edge == "bottom"
            ? bodyRect.Top - gap - bh
            : bodyRect.Bottom + gap;
        if (ActualHeight > bh + 4)
            by = Math.Clamp(by, 2.0, ActualHeight - bh - 2.0);

        var rect = RenderKit.SafeRect(bx, by, bw, bh);
        double rad = pal.SquareCorners ? 3 : bh * 0.5;

        if (!pal.SquareCorners)
        {
            dc.DrawRoundedRectangle(Faint(Colors.Black, 0.22 * alpha), null,
                RenderKit.SafeRect(rect.X, rect.Y + 1.2, rect.Width, rect.Height), rad, rad);
        }
        dc.DrawRoundedRectangle(Faint(pal.Surface, 0.94 * alpha),
            PenOf(pal.Accent, 0.85, 0.52 * alpha), rect, rad, rad);
        dc.DrawText(ft, new Point(
            rect.X + (rect.Width - ft.WidthIncludingTrailingWhitespace) * 0.5,
            rect.Y + (rect.Height - ft.Height) * 0.5 - 0.3));
    }

    // 贴顶刘海几何缓存：同一 BodyRect/圆角参数下零 StreamGeometry 分配（pet 30fps / combo 1Hz 热路径）
    private Rect _notchCachedRect;
    private double _notchCachedEarR, _notchCachedBotR;
    private StreamGeometry? _notchFillGeo;
    private StreamGeometry? _notchRimGeo;

    /// <summary>
    /// 真 MacBook 刘海贴顶造型（完全对齐 compact-notch.png / monitor.png 参考图）：
    /// 顶边与屏幕上沿严丝合缝齐平，左右上角以反相圆弧耳翼（Shoulder Fillets）向外顺滑过渡至屏幕顶边，
    /// 下方左右大圆角闭合，侧边与底边勾勒极淡 Rim 轮廓线（顶边不描线，与屏幕黑边融为一体）。
    /// </summary>
    private bool DrawTopShoulderNotch(DrawingContext dc, Palette pal, Rect r, double earR, double botR)
    {
        if (r.Width < 44 || r.Height < 22) return false;
        earR = Math.Clamp(earR, 4, Math.Min(16, r.Height * 0.4));
        botR = Math.Clamp(botR, 6, Math.Min(26, Math.Min(r.Width / 2 - 2, r.Height - earR - 2)));

        if (_notchFillGeo is null || _notchRimGeo is null
            || Math.Abs(r.X - _notchCachedRect.X) > 0.05
            || Math.Abs(r.Y - _notchCachedRect.Y) > 0.05
            || Math.Abs(r.Width - _notchCachedRect.Width) > 0.05
            || Math.Abs(r.Height - _notchCachedRect.Height) > 0.05
            || Math.Abs(earR - _notchCachedEarR) > 0.05
            || Math.Abs(botR - _notchCachedBotR) > 0.05)
        {
            var fillGeo = new StreamGeometry();
            using (var ctx = fillGeo.Open())
            {
                ctx.BeginFigure(new Point(r.X - earR, r.Y), true, true);
                ctx.LineTo(new Point(r.Right + earR, r.Y), false, false);
                // 右上反圆角耳翼：圆心在 (r.Right + earR, r.Y + earR)，从顶点逆时针转 90° 到左点 (r.Right, r.Y + earR)
                ctx.ArcTo(new Point(r.Right, r.Y + earR), new Size(earR, earR),
                    0, false, SweepDirection.Counterclockwise, false, false);
                ctx.LineTo(new Point(r.Right, r.Bottom - botR), false, false);
                ctx.ArcTo(new Point(r.Right - botR, r.Bottom), new Size(botR, botR),
                    0, false, SweepDirection.Clockwise, false, false);
                ctx.LineTo(new Point(r.X + botR, r.Bottom), false, false);
                ctx.ArcTo(new Point(r.X, r.Bottom - botR), new Size(botR, botR),
                    0, false, SweepDirection.Clockwise, false, false);
                ctx.LineTo(new Point(r.X, r.Y + earR), false, false);
                // 左上反圆角耳翼：圆心在 (r.X - earR, r.Y + earR)，从右点逆时针转 90° 回到顶点 (r.X - earR, r.Y)
                ctx.ArcTo(new Point(r.X - earR, r.Y), new Size(earR, earR),
                    0, false, SweepDirection.Counterclockwise, false, false);
            }
            fillGeo.Freeze();

            // 仅沿左耳翼 → 左壁 → 底边 → 右壁 → 右耳翼描 1px 淡轮廓线（顶边 y=r.Y 不描边以融入屏幕顶框）
            var rimGeo = new StreamGeometry();
            using (var rctx = rimGeo.Open())
            {
                rctx.BeginFigure(new Point(r.X - earR, r.Y + 0.5), false, false);
                rctx.ArcTo(new Point(r.X, r.Y + earR), new Size(earR, earR),
                    0, false, SweepDirection.Clockwise, true, false);
                rctx.LineTo(new Point(r.X, r.Bottom - botR), true, false);
                rctx.ArcTo(new Point(r.X + botR, r.Bottom), new Size(botR, botR),
                    0, false, SweepDirection.Counterclockwise, true, false);
                rctx.LineTo(new Point(r.Right - botR, r.Bottom), true, false);
                rctx.ArcTo(new Point(r.Right, r.Bottom - botR), new Size(botR, botR),
                    0, false, SweepDirection.Counterclockwise, true, false);
                rctx.LineTo(new Point(r.Right, r.Y + earR), true, false);
                rctx.ArcTo(new Point(r.Right + earR, r.Y + 0.5), new Size(earR, earR),
                    0, false, SweepDirection.Clockwise, true, false);
            }
            rimGeo.Freeze();

            _notchCachedRect = r;
            _notchCachedEarR = earR;
            _notchCachedBotR = botR;
            _notchFillGeo = fillGeo;
            _notchRimGeo = rimGeo;
        }

        dc.DrawGeometry(BrushOf(pal.Surface), null, _notchFillGeo);
        dc.DrawGeometry(null, PenOf(pal.Rim, 1.0, 0.55), _notchRimGeo);
        return true;
    }

    private const double ActivityLeft = 38, ActivityRight = 14, ActivityGap = 6;
    private const double ActivityTitleSize = 11.5, ActivityBodySize = 10.5;

    // 与实际绘制使用相同的字体、DPI 和单行格式，避免中文标点或较长的来源标签挤掉短译文。
    internal double MeasureActivityWidth(string title, string subtitle, double minimum)
    {
        const double maximum = 440;
        var pal = Palette ?? Palette.Dark;
        var heading = Trimmed(title, ActivityTitleSize, pal.Text, maximum, true, Ppd);
        var body = Trimmed(subtitle, ActivityBodySize, pal.TextDim, maximum, false, Ppd);
        double width = ActivityLeft + heading.WidthIncludingTrailingWhitespace + ActivityGap
            + body.WidthIncludingTrailingWhitespace + ActivityRight;
        return Math.Clamp(Math.Ceiling(width) + 2, minimum, maximum);
    }

    private void DrawActivity(DrawingContext dc, Palette pal, Rect r, double cy, ActivityView act)
    {
        double ppd = Ppd;
        Color tint = act.Kind switch
        {
            "temp" or "battery" => pal.Up,
            "quota" => pal.Warning,
            "music" => act.CustomTint ?? pal.Accent,
            "ime" or "caps" or "timer_done" => act.CustomTint ?? pal.Accent,
            _ => pal.Accent,
        };

        // 左侧彩色圆章 + 图标/短标
        Point badgeC = new(r.X + 20, cy);
        dc.DrawEllipse(Faint(tint, pal.IsDark ? 0.24 : 0.16), PenOf(tint, 0.8, 0.45), badgeC, 12, 12);
        string badgeGlyph = !string.IsNullOrEmpty(act.BadgeGlyph)
            ? act.BadgeGlyph
            : act.Kind switch
            {
                "volume" => act.Muted ? "✕" : "♪",
                "music" => "♫",
                "translation" => "译",
                "notification" => "讯",
                "battery" => "!",
                "temp" => "!",
                "quota" => "◈",
                "ime" => I18n.T("中"),
                "caps" => "A",
                "timer_done" => "⏱",
                _ => "●",
            };
        var gFt = Text(badgeGlyph, 10.5, tint, true, ppd, translate: false);
        dc.DrawText(gFt, new Point(badgeC.X - gFt.Width / 2, cy - gFt.Height / 2));

        double leftX = r.X + ActivityLeft;

        // 倒计时到期交互横幅：左标题 + 右「知道了」与「再来一次」双按钮
        if (act.Kind == "timer_done")
        {
            Color activeTxt = (tint.R * 299 + tint.G * 587 + tint.B * 114) / 1000 > 155
                ? Color.FromRgb(0x14, 0x18, 0x20) : Colors.White;
            var restartFt = Text("再来一次", 9.8, activeTxt, true, ppd);
            var ackFt = Text("知道了", 9.8, pal.Text, true, ppd);
            double btnH = Math.Clamp(r.Height - 12, 20, 24);
            double restartW = Math.Max(54, restartFt.WidthIncludingTrailingWhitespace + 14);
            double ackW = Math.Max(46, ackFt.WidthIncludingTrailingWhitespace + 14);
            double restartX = r.Right - 10 - restartW;
            double ackX = restartX - 6 - ackW;
            double btnY = cy - btnH / 2;
            double btnRad = pal.SquareCorners ? 3 : btnH / 2;

            TimerRestartRect = RenderKit.SafeRect(restartX, btnY, restartW, btnH);
            TimerAckRect = RenderKit.SafeRect(ackX, btnY, ackW, btnH);

            dc.DrawRoundedRectangle(Faint(pal.SurfaceAlt, pal.IsDark ? 0.92 : 0.96),
                PenOf(pal.Track, 0.85, 0.7), TimerAckRect, btnRad, btnRad);
            dc.DrawText(ackFt, new Point(TimerAckRect.X + (TimerAckRect.Width - ackFt.Width) / 2, cy - ackFt.Height / 2));

            dc.DrawRoundedRectangle(BrushOf(tint), null, TimerRestartRect, btnRad, btnRad);
            dc.DrawText(restartFt, new Point(TimerRestartRect.X + (TimerRestartRect.Width - restartFt.Width) / 2, cy - restartFt.Height / 2));

            double titleAvail = Math.Max(36, ackX - leftX - 6);
            var doneFt = Trimmed(act.Label, ActivityTitleSize, pal.Text, titleAvail, true, ppd);
            dc.DrawText(doneFt, new Point(leftX, cy - doneFt.Height / 2));
            return;
        }

        // 曲目、译文、输入法/大写锁和通知共用标题与正文布局。
        if (!string.IsNullOrWhiteSpace(act.Subtitle))
        {
            double avail = Math.Max(40, r.Right - ActivityRight - leftX);
            var titleFt = Trimmed(act.Label, ActivityTitleSize, pal.Text, avail * 0.62, true, ppd);
            dc.DrawText(titleFt, new Point(leftX, cy - titleFt.Height / 2));
            double subX = leftX + titleFt.WidthIncludingTrailingWhitespace + ActivityGap;
            double subAvail = Math.Max(0, r.Right - ActivityRight - subX);
            if (subAvail > 24)
            {
                var subFt = Trimmed(act.Subtitle!, ActivityBodySize, pal.TextDim, subAvail, false, ppd);
                dc.DrawText(subFt, new Point(subX, cy - subFt.Height / 2));
            }
            return;
        }

        string label = act.Kind == "volume" ? (act.Muted ? "静音" : "音量") : act.Label;
        var lblFt = Text(label, 10.5, pal.TextDim, true, ppd);
        dc.DrawText(lblFt, new Point(leftX, cy - lblFt.Height / 2));

        var pct = Text(act.RightText ?? $"{Math.Round(act.Value * 100)}%", 11.5, act.Muted ? pal.TextDim : pal.Text, true, ppd);
        double rightX = r.Right - 14 - pct.Width;
        dc.DrawText(pct, new Point(rightX, cy - pct.Height / 2));

        double barX = leftX + lblFt.WidthIncludingTrailingWhitespace + 8;
        double barW = Math.Max(0, rightX - 8 - barX);
        if (barW >= 24)
        {
            var enter = Easing.EaseOut((DateTime.Now - act.Start).TotalSeconds / 0.26);
            double filled = act.Muted ? 0 : Math.Min(Math.Max(4, barW * Math.Clamp(act.Value, 0, 1) * enter), barW);
            dc.DrawRoundedRectangle(Faint(pal.Track, pal.IsDark ? 0.85 : 0.9), null, RenderKit.SafeRect(barX, cy - 2.75, barW, 5.5), 2.75, 2.75);
            if (filled > 0.5)
                dc.DrawRoundedRectangle(BrushOf(tint), null, RenderKit.SafeRect(barX, cy - 2.75, filled, 5.5), 2.75, 2.75);
        }
    }

    public double CompactContentWidth { get; private set; }
    public bool HasMeasuredCompact { get; private set; }
    public void ResetCompactMeasure() => HasMeasuredCompact = false;

    /// <summary>倒计时活跃态（Running/Paused/Finished）收起胶囊附加徽章宽度；Idle 严格返回 0（零占位）。</summary>
    public double MeasureCountdownBadgeWidth()
    {
        if (Countdown.State == CountdownState.Idle) return 0;
        var pal = Palette ?? Palette.Dark;
        string txt = FormatCountdownCapsuleText(Countdown);
        var ft = RenderKit.Text(txt, 11.5, pal.Text, true, Ppd, translate: false);
        return Math.Ceiling(ft.WidthIncludingTrailingWhitespace + 22);
    }

    private static string FormatCountdownCapsuleText(CountdownSnapshot snap) => snap.State switch
    {
        CountdownState.Paused => $"⏸ {snap.FormattedRemaining}",
        CountdownState.Finished => "⏱ 00:00",
        _ => $"⏱ {snap.FormattedRemaining}",
    };

    /// <summary>按当前状态直接测算收起视图所需胶囊宽度（DIP），首帧即可精确到位。</summary>
    public double MeasureCompactWidth(string view)
    {
        var pal = Palette ?? Palette.Dark;
        double ppd = Ppd;
        double baseW = view switch
        {
            "clock" => LayoutClock(pal, ppd).CapsuleW,
            "combo" => LayoutCombo(pal, ppd).CapsuleW,
            "dash" => LayoutDash(pal, ppd).CapsuleW,
            "ai" => MeasureAiQuotaWidth(pal, ppd),
            "media" => MeasureMediaWidth(pal, ppd),
            "pet" => DecorNotch && Edge == "top" ? 82 : 80,
            _ => HasMeasuredCompact ? CompactContentWidth : 0,
        };
        double cdW = MeasureCountdownBadgeWidth();
        return baseW > 0 ? baseW + cdW : baseW;
    }

    private void DrawCompact(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        double cdW = MeasureCountdownBadgeWidth();
        Rect contentRect = cdW > 0 && r.Width > cdW + 44
            ? RenderKit.SafeRect(r.X, r.Y, r.Width - cdW, r.Height)
            : r;
        double cx = contentRect.X + contentRect.Width / 2;
        double w;
        switch (CompactView)
        {
            case "pet":
                _pet.SurfaceColor = pal.Surface;
                _pet.AccentColor = pal.Accent;
                _pet.CompanionMood = string.IsNullOrEmpty(PetState.EffectiveMood) ? null : PetState.EffectiveMood;
                _pet.EffectiveAccessory = string.IsNullOrEmpty(PetState.EffectiveAccessory) ? "none" : PetState.EffectiveAccessory;
                _pet.PurrIntensity = PetState.PurrIntensity;
                _pet.CelebrateIntensity = PetState.CelebrateIntensity;
                _pet.PeekIntensity = PetState.PeekIntensity;
                // 按胶囊高度自适应缩放小形象（30–32px 精致迷你胶囊对应 ~0.68–0.72 比例，避免猫耳/天线/配饰顶边裁切）
                double petScale = Math.Clamp(contentRect.Height / 44.0, 0.64, 0.82);
                double petCy = cy + (DecorNotch && Edge == "top" ? 1.2 : 0.6);
                _pet.Draw(dc, cx, petCy, petScale, 1, LookPoint, PointerNear);
                w = DecorNotch && Edge == "top" ? 82 : 80;
                break;
            case "clock":
                w = DrawClock(dc, pal, contentRect, cy);
                break;
            case "combo":
                w = DrawCombo(dc, pal, contentRect, cy);
                break;
            case "dash":
                w = DrawDash(dc, pal, contentRect, cy);
                break;
            case "ai":
                w = DrawAiQuota(dc, pal, contentRect, cy);
                break;
            case "media":
                w = DrawMedia(dc, pal, contentRect, cy);
                break;
            case "monitor":
                w = DrawMonitor(dc, pal, contentRect, cy, Snapshot);
                break;
            case "devices":
                w = DrawDevices(dc, pal, contentRect, cy);
                break;
            case "clipboard":
                w = DrawClipboardHint(dc, pal, contentRect, cy);
                break;
            case "window":
                w = DrawActiveWindow(dc, pal, contentRect, cy);
                break;
            default:
                w = 110;
                break;
        }
        if (cdW > 0 && r.Width > cdW + 44)
        {
            DrawCountdownBadge(dc, pal, RenderKit.SafeRect(contentRect.Right, r.Y, cdW, r.Height), cy);
        }
        if (w > 0)
        {
            CompactContentWidth = Math.Max(110, w + cdW);
            HasMeasuredCompact = true;
        }
    }

    private void DrawCountdownBadge(DrawingContext dc, Palette pal, Rect slot, double cy)
    {
        double ppd = Ppd;
        var snap = Countdown;
        // 分隔细线
        dc.DrawLine(PenOf(pal.Track, 0.9, 0.65),
            new Point(slot.X + 2, cy - Math.Min(9, slot.Height * 0.28)),
            new Point(slot.X + 2, cy + Math.Min(9, slot.Height * 0.28)));

        Color tint = snap.IsFinished ? pal.Warning
            : snap.IsPaused ? pal.TextDim
            : pal.Accent;
        string txt = FormatCountdownCapsuleText(snap);
        var ft = RenderKit.Text(txt, 11.2, tint, true, ppd, translate: false);
        double textX = slot.X + 9;
        double textY = cy - ft.Height / 2 - 2.0;
        dc.DrawText(ft, new Point(textX, textY));

        // 细进度条（紧贴倒计时文字下方）
        double barW = Math.Max(20, slot.Width - 18);
        double barY = Math.Min(slot.Bottom - 5.5, textY + ft.Height + 1.2);
        var trackRect = RenderKit.SafeRect(textX, barY, barW, 2.5);
        dc.DrawRoundedRectangle(Faint(pal.Track, pal.IsDark ? 0.85 : 0.90), null, trackRect, 1.25, 1.25);
        double fillW = barW * Math.Clamp(snap.Progress, 0.0, 1.0);
        if (fillW > 0.8)
        {
            dc.DrawRoundedRectangle(BrushOf(tint), null,
                RenderKit.SafeRect(textX, barY, Math.Max(2.5, fillW), 2.5), 1.25, 1.25);
        }
    }

    private double MeasureAiQuotaWidth(Palette pal, double ppd)
    {
        var snaps = AiQuotaSnapshots;
        if (snaps is null || snaps.Count == 0)
            return RenderKit.Text("AI 额度", FontBody, pal.Text, true, ppd).Width + 36;

        int n = Math.Min(4, snaps.Count);
        double ringD = AiNestedRings ? 24 : 18;
        double w = 28; // 左右留白
        for (int i = 0; i < n; i++)
        {
            if (i > 0) w += 12;
            string val = FormatCompactAiReadout(snaps[i], AiShowRemaining);
            w += ringD + 5 + RenderKit.Text(val, FontValue, pal.Text, true, ppd).Width;
        }
        return Math.Max(120, Math.Ceiling(w));
    }

    private static Color QuotaSeverityColor(QuotaSeverity sev, Color normal, Palette pal) => sev switch
    {
        QuotaSeverity.Critical => pal.Up,
        QuotaSeverity.Warning => pal.Warning,
        _ => normal,
    };

    private double DrawAiQuota(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        double ppd = Ppd;
        var snaps = AiQuotaSnapshots;
        if (snaps is null || snaps.Count == 0)
        {
            var ft = RenderKit.Text("AI 额度", FontBody, pal.TextDim, true, ppd);
            dc.DrawText(ft, new Point(r.X + (r.Width - ft.Width) / 2, cy - ft.Height / 2));
            return ft.Width + 36;
        }

        int n = Math.Min(4, snaps.Count);
        double ringD = AiNestedRings ? 24 : 18;
        double contentW = 0;
        var texts = new FormattedText[n];
        for (int i = 0; i < n; i++)
        {
            var snap = snaps[i];
            var brand = AiQuotaPage.ParseHexColor(snap.Config.EffectiveColorHex, pal.Accent);
            var primary = snap.PrimaryWindow;
            var txtCol = primary is not null
                ? QuotaSeverityColor(primary.ComputeSeverity(snap.Config.TargetAmount, AiQuotaWarningPercent, AiQuotaCriticalPercent), pal.Text, pal)
                : pal.TextDim;
            texts[i] = RenderKit.Text(FormatCompactAiReadout(snap, AiShowRemaining), FontValue, txtCol, true, ppd);
            if (i > 0) contentW += 12;
            contentW += ringD + 5 + texts[i].Width;
        }

        double x = r.X + Math.Max(14, (r.Width - contentW) / 2);
        for (int i = 0; i < n; i++)
        {
            if (i > 0) x += 12;
            var snap = snaps[i];
            var brand = AiQuotaPage.ParseHexColor(snap.Config.EffectiveColorHex, pal.Accent);
            bool showRem = snap.Config.ShowRemaining ?? AiShowRemaining;
            var center = new Point(x + ringD / 2, cy);
            var rings = snap.SelectRingWindows(AiNestedRings);

            if (AiNestedRings && rings.Count >= 2)
            {
                double[] dias = { 24, 17, 10.5 };
                double[] thicks = { 2.3, 2.1, 1.8 };
                for (int ri = 0; ri < Math.Min(3, rings.Count); ri++)
                {
                    var w = rings[ri];
                    double? dp = w?.ComputeDisplayPercent(snap.Config.TargetAmount, showRem);
                    var arcCol = w is not null
                        ? QuotaSeverityColor(w.ComputeSeverity(snap.Config.TargetAmount, AiQuotaWarningPercent, AiQuotaCriticalPercent), brand, pal)
                        : brand;
                    RenderKit.Ring(dc, center, dias[ri], thicks[ri], dp.HasValue ? dp.Value / 100.0 : 0, pal.Track, arcCol);
                }
            }
            else
            {
                var w = rings.Count > 0 ? rings[0] : null;
                double? dp = w?.ComputeDisplayPercent(snap.Config.TargetAmount, showRem);
                var arcCol = w is not null
                    ? QuotaSeverityColor(w.ComputeSeverity(snap.Config.TargetAmount, AiQuotaWarningPercent, AiQuotaCriticalPercent), brand, pal)
                    : brand;
                RenderKit.Ring(dc, center, ringD, 2.4, dp.HasValue ? dp.Value / 100.0 : 0, pal.Track, arcCol);
            }

            if (AiRingLetters)
            {
                var lft = RenderKit.Text(snap.Config.EffectiveLetter, AiNestedRings ? 7.5 : 8.5, pal.Text, true, ppd);
                dc.DrawText(lft, new Point(center.X - lft.Width / 2, center.Y - lft.Height / 2));
            }

            dc.DrawText(texts[i], new Point(x + ringD + 5, cy - texts[i].Height / 2));
            x += ringD + 5 + texts[i].Width;
        }

        return Math.Max(120, Math.Ceiling(contentW + 28));
    }

    private static string FormatCompactAiReadout(QuotaColumnSnapshot snap, bool globalShowRemaining)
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

    private void DrawGaugeCenter(DrawingContext dc, Glyph icon, Res res, double x, double cy, double dial, Color color, double ppd)
    {
        if (DecorLetters)
        {
            string letter = res switch
            {
                Res.Cpu => "C", Res.Mem => "M", Res.Gpu => "G",
                Res.Disk => "D", Res.Batt => "B", Res.Net => "N", _ => "?",
            };
            var t = Text(letter, dial * 0.50, color, true, ppd);
            dc.DrawText(t, new Point(x + (dial - t.Width) / 2, cy - t.Height / 2));
        }
        else
        {
            DrawIcon(dc, icon, x + (dial - 12 * 0.62) / 2, cy, color, 0.62);
        }
    }

    // ============ 1. 时间胶囊（clock，与 macOS 版完全同款） ============
    //   [ 21:24 35  │  11月27日·周五  │  ☀ 18° 北京 ]

    private sealed class ClockLayout
    {
        public FormattedText Hour = null!, Colon = null!, Minute = null!, Sec = null!;
        public FormattedText DateTop = null!, DateBottom = null!;
        public double HourSlotW, ColonW, MinuteSlotW, SecPillW;
        public double SecProgress;
        public bool ColonBright;
        public Glyph? Icon;
        public Color IconColor;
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
        public double ContentW => LeftW + ClockColGap + DateW
            + (HasWeather ? ClockColGap + WeatherW : 0)
            + (HasBattery ? ClockColGap + BattW : 0);
        public double CapsuleW => ContentW + ClockPadX * 2;
    }

    private static string TimePeriodLabel(int hour) => hour switch
    {
        < 5 or >= 23 => "深夜",
        < 7 => "清晨",
        < 11 => "上午",
        < 13 => "中午",
        < 17 => "下午",
        < 19 => "傍晚",
        _ => "晚上",
    };

    private ClockLayout LayoutClock(Palette pal, double ppd)
    {
        var now = DateTime.Now;
        bool colonBright = (now.Second & 1) == 0;
        var hourTxt = Text(now.ToString("HH"), FontHero, pal.Text, true, ppd);
        var colonTxt = Text(":", FontHero, colonBright ? pal.Text : Mute(pal.TextDim, pal.Text, 0.25), true, ppd);
        var minTxt = Text(now.ToString("mm"), FontHero, pal.Text, true, ppd);
        var secTxt = Text(now.ToString("ss"), FontLabel, pal.Accent, true, ppd);

        double digitPairW = Text("00", FontHero, pal.Text, true, ppd).WidthIncludingTrailingWhitespace;
        double secPairW = Text("00", FontLabel, pal.Accent, true, ppd).WidthIncludingTrailingWhitespace;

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
            DateTop = Text($"{WeekdayShort(now.DayOfWeek)} · {TimePeriodLabel(now.Hour)}", 9.5, pal.TextDim, true, ppd),
            DateBottom = Text(now.ToString("M月d日"), 11.5, pal.Text, true, ppd),
        };

        if (Weather is { IsStale: false } w)
        {
            l.HasWeather = true;
            l.Icon = WeatherGlyph(w.Condition);
            l.IconColor = WeatherColor(w.Condition, pal);
            l.Temp = Text($"{Math.Round(w.Temp)}°", 12.5, pal.Text, true, ppd);
            if (!string.IsNullOrWhiteSpace(w.City))
            {
                var full = Text(w.City, 9.5, pal.TextDim, false, ppd);
                l.City = full.WidthIncludingTrailingWhitespace <= 104
                    ? full
                    : Trimmed(w.City, 9.5, pal.TextDim, 104, false, ppd);
            }
        }

        // 笔记本/带电池机型：在时间胶囊右端显示环形电量与百分比（台式机无电池时自动隐藏）
        var batDev = DeviceService.Snapshot.FirstOrDefault(d => d.Kind == "battery");
        double? bp = batDev?.Percent ?? Snapshot?.BatteryPercent;
        bool charging = (batDev?.Charging ?? false) || (batDev?.PluggedIn ?? false) || (Snapshot?.BatteryCharging ?? false);
        if (bp is { } bpVal)
        {
            l.HasBattery = true;
            int pct = (int)Math.Round(Math.Clamp(bpVal, 0, 100));
            l.BattShare = pct / 100.0;
            l.BattColor = charging ? DownC : pct <= 20 ? pal.Up : pct <= 40 ? pal.Warning : ResColor(Res.Batt, pal);
            string label = charging ? $"{pct}%⚡" : $"{pct}%";
            l.BattText = Text(label, 12, pct <= 20 && !charging ? pal.Up : pal.Text, true, ppd);
        }
        return l;
    }

    private double DrawClock(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        if (r.Width < 40 || r.Height < 20) return 0;
        double ppd = Ppd;
        var L = LayoutClock(pal, ppd);
        double x = r.X + (r.Width - L.ContentW) / 2;
        double mid = cy;

        // ① 15px 实时秒进环 + 中心呼吸圆点
        var ringCenter = new Point(x + ClockLayout.RingSize / 2, mid);
        RenderKit.Ring(dc, ringCenter, ClockLayout.RingSize, 2.0, Math.Max(0.03, L.SecProgress), pal.Track, pal.Accent);
        dc.DrawEllipse(Faint(pal.Accent, L.ColonBright ? 0.95 : 0.45), null, ringCenter, 2.0, 2.0);
        x += ClockLayout.RingSize + ClockLayout.RingGap;

        // ② 大号等宽时间 + 呼吸冒号 + 秒数微胶囊
        double timeTop = mid - L.Hour.Height / 2;
        double hOff = (L.HourSlotW - L.Hour.WidthIncludingTrailingWhitespace) / 2;
        double mOff = (L.MinuteSlotW - L.Minute.WidthIncludingTrailingWhitespace) / 2;
        dc.DrawText(L.Hour, new Point(x + hOff, timeTop));
        dc.DrawText(L.Colon, new Point(x + L.HourSlotW, timeTop - 1));
        dc.DrawText(L.Minute, new Point(x + L.HourSlotW + L.ColonW + mOff, timeTop));

        double pillX = x + L.TimeBlockW + ClockLayout.SecGap;
        var pillRect = RenderKit.SafeRect(pillX, mid - ClockLayout.SecPillH / 2 + 1, L.SecPillW, ClockLayout.SecPillH);
        dc.DrawRoundedRectangle(Faint(pal.Accent, 0.14), PenOf(pal.Accent, 0.8, 0.32), pillRect, 6, 6);
        dc.DrawText(L.Sec, new Point(
            pillRect.X + (pillRect.Width - L.Sec.WidthIncludingTrailingWhitespace) / 2,
            pillRect.Y + (pillRect.Height - L.Sec.Height) / 2));
        x = pillX + L.SecPillW;

        void Divider(double px)
            => dc.DrawLine(PenOf(pal.Hairline, 1, 0.38), new Point(px, mid - 7), new Point(px, mid + 7));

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

        // ⑤ 环形本机电池（仅带电池机型出现）
        if (L.HasBattery && L.BattText is not null)
        {
            Divider(x + ClockColGap / 2);
            x += ClockColGap;
            RenderKit.Ring(dc, new Point(x + ClockLayout.BattRingSize / 2, mid), ClockLayout.BattRingSize, 2.0, L.BattShare, pal.Track, L.BattColor);
            x += ClockLayout.BattRingSize + ClockLayout.BattGap;
            dc.DrawText(L.BattText, new Point(x, mid - L.BattText.Height / 2));
        }
        return L.CapsuleW;
    }

    private static string WeekdayShort(DayOfWeek d) => d switch
    {
        DayOfWeek.Monday => "周一", DayOfWeek.Tuesday => "周二", DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四", DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六", DayOfWeek.Sunday => "周日",
        _ => "",
    };

    private static Glyph WeatherGlyph(string? condition)
    {
        string c = condition ?? "";
        if (c.Contains('雷')) return Glyph.Bolt;
        if (c.Contains('雨')) return Glyph.Rain;
        if (c.Contains('雪')) return Glyph.Snow;
        if (c.Contains('雾') || c.Contains('霾')) return Glyph.Fog;
        if (c.Contains('云') || c.Contains('阴')) return Glyph.Cloud;
        return Glyph.Sun;
    }

    private static Color WeatherColor(string? condition, Palette pal)
    {
        string c = condition ?? "";
        if (c.Contains('雷')) return Color.FromRgb(0xC9, 0xA6, 0xFF);
        if (c.Contains('雨')) return Color.FromRgb(0x6F, 0xB8, 0xFF);
        if (c.Contains('雪')) return Color.FromRgb(0xA8, 0xE6, 0xF0);
        if (c.Contains('雾') || c.Contains('霾')) return pal.TextDim;
        if (c.Contains('云') || c.Contains('阴')) return Color.FromRgb(0x9F, 0xB4, 0xD0);
        return Color.FromRgb(0xFF, 0xC4, 0x6B);
    }

    // ============ 2. 信息胶囊（combo，1:1 对齐 Mac 实机悬浮药丸胶囊） ============
    //   [ 03:08  (C) 3%  (M) 18%  (G) 15%  │  (C) 29°  (G) 30°  (D) 54%  │  ↓ 6.1K  ↑ 120.5K ]

    private static readonly Color NetDownArrowC = Color.FromRgb(0x2F, 0xD0, 0x6B);
    private static readonly Color NetUpArrowC = Color.FromRgb(0xFF, 0x3B, 0x5C);

    /// <summary>温度分级配色：≤60° 绿色 / 60°–90° 黄色 / ≥90° 红色。</summary>
    private static Color ComboTempColor(double temp, Palette pal)
        => ReadableCached(RenderKit.ThermalColor(temp), pal);

    private struct ComboStyle
    {
        public double FigureFont;
        public double Dial;
        public double DialGap;
        public double GaugeGap;
        public double ClockGap;
        public bool ClockStrong;
        public bool FigureResColor;
    }

    private ComboStyle CurrentComboStyle => ComboNumericHero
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

    private sealed class ComboLayout
    {
        public FormattedText? Clock;
        public double ClockSlotW;
        public FormattedText? NetDownArrow, NetDownVal, NetUpArrow, NetUpVal;
        public double NetDownValSlotW, NetUpValSlotW;
        // 左组（使用率环：C% / M% / G%）
        public readonly List<(Glyph Icon, Res Res, double Share, Color RingColor, FormattedText Figure, double FigureSlotW)> LeftRings = new();
        // 中组（温度环 + 硬盘/电池环：C° / G° / D% / B%）
        public readonly List<(Glyph Icon, Res Res, double Share, Color RingColor, FormattedText Figure, double FigureSlotW)> MidRings = new();
        public ComboStyle Style;

        public const double NetArrowGap = 4;
        public const double NetPairGap = 8;

        private double MeasureGroup(List<(Glyph Icon, Res Res, double Share, Color RingColor, FormattedText Figure, double FigureSlotW)> list)
        {
            if (list.Count == 0) return 0;
            double total = 0;
            for (int i = 0; i < list.Count; i++)
                total += Style.Dial + Style.DialGap + list[i].FigureSlotW + Style.GaugeGap;
            return total - Style.GaugeGap;
        }

        public double LeftRingsW => MeasureGroup(LeftRings);
        public double MidRingsW => MeasureGroup(MidRings);

        public double NetW => (NetDownArrow is not null && NetDownVal is not null && NetUpArrow is not null && NetUpVal is not null)
            ? NetDownArrow.WidthIncludingTrailingWhitespace + NetArrowGap + NetDownValSlotW
              + NetPairGap
              + NetUpArrow.WidthIncludingTrailingWhitespace + NetArrowGap + NetUpValSlotW
            : 0;

        public double ContentW
        {
            get
            {
                double w = 0;
                bool hasLeft = false;
                if (Clock is not null)
                {
                    w += ClockSlotW;
                    hasLeft = true;
                }
                if (LeftRings.Count > 0)
                {
                    if (hasLeft) w += Style.ClockGap;
                    w += LeftRingsW;
                    hasLeft = true;
                }
                if (MidRings.Count > 0)
                {
                    if (hasLeft) w += CompactGroupGap * 2;
                    w += MidRingsW;
                    hasLeft = true;
                }
                if (NetW > 0)
                {
                    if (hasLeft) w += CompactGroupGap * 2;
                    w += NetW;
                }
                return Math.Max(84, w);
            }
        }

        public double CapsuleW => ContentW + ComboPadX * 2;
    }

    private ComboLayout LayoutCombo(Palette pal, double ppd)
    {
        var snap = Snapshot;
        var style = CurrentComboStyle;
        var l = new ComboLayout { Style = style };

        if (WantCombo("clock"))
        {
            var cColor = style.ClockStrong ? pal.Text : pal.TextDim;
            l.Clock = Text(DateTime.Now.ToString("HH:mm"), FontValue, cColor, style.ClockStrong, ppd);
            l.ClockSlotW = Math.Max(l.Clock.WidthIncludingTrailingWhitespace,
                Text("00:00", FontValue, cColor, style.ClockStrong, ppd).WidthIncludingTrailingWhitespace);
        }

        double minPctSlot = Math.Ceiling(Text("9%", style.FigureFont, pal.Text, true, ppd).WidthIncludingTrailingWhitespace);
        double minTempSlot = Math.Ceiling(Text("88°", style.FigureFont, pal.Text, true, ppd).WidthIncludingTrailingWhitespace);

        void AddUsageRing(List<(Glyph, Res, double, Color, FormattedText, double)> target, Glyph icon, Res res, double usage)
        {
            Color rc = ResColor(res, pal);
            Color figC = style.FigureResColor ? rc : LevelColor(usage, pal.Text, pal);
            var fig = Text($"{Math.Round(usage)}%", style.FigureFont, figC, true, ppd);
            double share = usage > 0 ? Math.Max(usage / 100.0, 0.05) : 0;
            target.Add((icon, res, share, rc, fig, Math.Max(fig.WidthIncludingTrailingWhitespace, minPctSlot)));
        }

        void AddTempRing(Glyph icon, Res res, double? temp)
        {
            if (temp is not { } tv || tv <= 0) return;
            Color tc = ComboTempColor(tv, pal);
            var fig = Text($"{Math.Round(tv)}°", style.FigureFont, tc, true, ppd);
            double share = Math.Clamp(tv / 100.0, 0.06, 1.0);
            l.MidRings.Add((icon, res, share, tc, fig, Math.Max(fig.WidthIncludingTrailingWhitespace, minTempSlot)));
        }

        // ① 左组：CPU / 内存 / GPU / 硬盘 占用环（C% / M% / G% / D%）
        if (WantCombo("dials"))
        {
            double gpuPct = Math.Max(snap?.GpuUsage ?? 0, Thermal?.GpuLoad ?? 0);
            AddUsageRing(l.LeftRings, Glyph.Cpu, Res.Cpu, snap?.CpuUsage ?? 0);
            AddUsageRing(l.LeftRings, Glyph.Mem, Res.Mem, snap?.MemoryUsagePercent ?? 0);
            AddUsageRing(l.LeftRings, Glyph.Gpu, Res.Gpu, gpuPct);
        }
        if (WantCombo("disk"))
        {
            AddUsageRing(l.LeftRings, Glyph.Disk, Res.Disk, snap?.DiskUsagePercent ?? 0);
        }

        // ② 中组：温度环（CPU° / GPU° / 硬盘°）+ 电池状态环（B% / 充电⚡）
        double? cpuT = Thermal?.CpuTemp ?? snap?.CpuTemp;
        double? gpuT = Thermal?.GpuTemp ?? snap?.GpuTemp;
        double? ssdT = Thermal?.SsdTemp ?? snap?.SsdTemp;

        if (WantCombo("cputemp")) AddTempRing(Glyph.Cpu, Res.Cpu, cpuT);
        if (WantCombo("gputemp")) AddTempRing(Glyph.Gpu, Res.Gpu, gpuT);
        if (WantCombo("ssdtemp")) AddTempRing(Glyph.Ssd, Res.Disk, ssdT);
        if (WantCombo("battery"))
        {
            var devs = DeviceService.Snapshot;
            DeviceInfo? bat = null;
            DeviceInfo? primaryWireless = null;
            for (int i = 0; i < devs.Count; i++)
            {
                var d = devs[i];
                if (bat is null && d.Kind == "battery") bat = d;
                else if (primaryWireless is null && d.Kind != "battery") primaryWireless = d;
            }
            double? bp = bat?.Percent ?? snap?.BatteryPercent;
            bool charging = (bat?.Charging ?? false) || (bat?.PluggedIn ?? false) || (snap?.BatteryCharging ?? false);

            // 台式机无内置电池时，自动展示首个无线外设（耳机/鼠标/键盘等）电量
            if (bp is not null) primaryWireless = null;
            if (bp is { } bpVal)
            {
                int pct = (int)Math.Round(Math.Clamp(bpVal, 0, 100));
                Color rc = charging
                    ? ReadableCached(RenderKit.ThermalCoolColor, pal)
                    : pct <= 20 ? pal.Up
                    : pct <= 40 ? pal.Warning
                    : ResColor(Res.Batt, pal);
                Color figC = charging
                    ? ReadableCached(RenderKit.ThermalCoolColor, pal)
                    : pct <= 20 ? pal.Up
                    : (style.FigureResColor ? rc : pal.Text);
                string label = charging ? $"{pct}%⚡" : $"{pct}%";
                var fig = Text(label, style.FigureFont, figC, true, ppd);
                l.MidRings.Add((Glyph.Battery, Res.Batt, Math.Clamp(pct / 100.0, 0.05, 1.0), rc, fig,
                    Math.Max(fig.WidthIncludingTrailingWhitespace, minPctSlot)));
            }
            else if (primaryWireless is { } pw)
            {
                bool pwChg = pw.Charging || pw.PluggedIn;
                int pct = pw.Percent >= 0 ? Math.Clamp(pw.Percent, 0, 100) : 100;
                Color rc = pwChg
                    ? ReadableCached(RenderKit.ThermalCoolColor, pal)
                    : pct <= 20 ? pal.Up
                    : pct <= 40 ? pal.Warning
                    : ResColor(Res.Batt, pal);
                Color figC = pwChg
                    ? ReadableCached(RenderKit.ThermalCoolColor, pal)
                    : pct <= 20 ? pal.Up
                    : (style.FigureResColor ? rc : pal.Text);
                string label = pw.Percent < 0 ? "⚡" : (pwChg ? $"{pct}%⚡" : $"{pct}%");
                var fig = Text(label, style.FigureFont, figC, true, ppd);
                l.MidRings.Add((Glyph.Battery, Res.Batt, Math.Clamp(pct / 100.0, 0.05, 1.0), rc, fig,
                    Math.Max(fig.WidthIncludingTrailingWhitespace, minPctSlot)));
            }
        }

        // ③ 右组：彩色箭头（绿↓ / 红↑）+ 粗体纯白速率数字（6.1K / 120.5K）
        if (WantCombo("net"))
        {
            string dn = MonitorSnapshot.FormatSpeedFixed(snap?.DownloadSpeed ?? 0).Trim();
            string up = MonitorSnapshot.FormatSpeedFixed(snap?.UploadSpeed ?? 0).Trim();
            double minSpeedSlot = Math.Ceiling(Text("999.9K", style.FigureFont, pal.Text, true, ppd).WidthIncludingTrailingWhitespace);
            l.NetDownArrow = Text("↓", style.FigureFont, ReadableCached(NetDownArrowC, pal), true, ppd);
            l.NetDownVal = Text(dn, style.FigureFont, pal.Text, true, ppd);
            l.NetDownValSlotW = Math.Max(l.NetDownVal.WidthIncludingTrailingWhitespace, minSpeedSlot);
            l.NetUpArrow = Text("↑", style.FigureFont, ReadableCached(NetUpArrowC, pal), true, ppd);
            l.NetUpVal = Text(up, style.FigureFont, pal.Text, true, ppd);
            l.NetUpValSlotW = Math.Max(l.NetUpVal.WidthIncludingTrailingWhitespace, minSpeedSlot);
        }

        return l;
    }

    private double DrawCombo(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        if (r.Width < 40 || r.Height < 20) return 0;
        double ppd = Ppd;
        var L = LayoutCombo(pal, ppd);
        double x = r.X + (r.Width - L.ContentW) / 2;

        void Divider()
            => dc.DrawLine(PenOf(pal.Hairline, 1, 0.78),
                new Point(x + CompactGroupGap, cy - 9), new Point(x + CompactGroupGap, cy + 9));
        void Gap() { Divider(); x += CompactGroupGap * 2; }

        void DrawRingGroup(List<(Glyph Icon, Res Res, double Share, Color RingColor, FormattedText Figure, double FigureSlotW)> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var g = list[i];
                RenderKit.Ring(dc, new Point(x + L.Style.Dial / 2, cy), L.Style.Dial,
                    2.3, g.Share, pal.Track, g.RingColor);
                DrawGaugeCenter(dc, g.Icon, g.Res, x, cy, L.Style.Dial, g.RingColor, ppd);
                x += L.Style.Dial + L.Style.DialGap;
                dc.DrawText(g.Figure, new Point(x, cy - g.Figure.Height / 2));
                x += g.FigureSlotW;
                if (i < list.Count - 1) x += L.Style.GaugeGap;
            }
        }

        bool hasLeft = false;
        if (L.Clock is not null)
        {
            dc.DrawText(L.Clock, new Point(x, cy - L.Clock.Height / 2));
            x += L.ClockSlotW;
            hasLeft = true;
        }

        if (L.LeftRings.Count > 0)
        {
            if (hasLeft) x += L.Style.ClockGap;
            DrawRingGroup(L.LeftRings);
            hasLeft = true;
        }

        if (L.MidRings.Count > 0)
        {
            if (hasLeft) Gap();
            DrawRingGroup(L.MidRings);
            hasLeft = true;
        }

        if (L.NetDownArrow is not null && L.NetDownVal is not null && L.NetUpArrow is not null && L.NetUpVal is not null)
        {
            if (hasLeft) Gap();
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

        return L.CapsuleW;
    }

    // ============ 3. 单排仪表盘（dash，与 macOS 版 LayoutDash 一致） ============

    private sealed class DashLayout
    {
        public double[]? Spectrum;
        public int SpectrumCount;
        public int ClipCount;
        public FormattedText? ClipText;
        public readonly List<(Glyph Icon, Res Res, bool Ok, FormattedText Text)> Temps = new();
        public readonly List<(Glyph Icon, Res Res, double Share, FormattedText Text)> Usage = new();
        public (Glyph Icon, double Share, Color Color, FormattedText Text)? Battery;
        public readonly List<Color> WirelessRings = new();
        public readonly List<double> WirelessShares = new();
        public FormattedText? NetDown, NetUp;
        public FormattedText? PluginText;

        public const double SpectrumW = 46;
        public const double SpectrumH = 20;
        public const double NetGap = 10;

        public double ClipW => ClipText is null ? 0 : 13 + Math.Max(ClipText.WidthIncludingTrailingWhitespace, 16);
        public double TempW
        {
            get
            {
                if (Temps.Count == 0) return 0;
                double sum = 0;
                for (int i = 0; i < Temps.Count; i++)
                    sum += CompactIconBox + CompactIconGap + Math.Max(Temps[i].Text.WidthIncludingTrailingWhitespace, TempValueMinW) + CompactTempGap;
                return sum - CompactTempGap;
            }
        }
        public double UsageW
        {
            get
            {
                if (Usage.Count == 0) return 0;
                double sum = 0;
                for (int i = 0; i < Usage.Count; i++)
                    sum += DashRing + 5 + Math.Max(Usage[i].Text.WidthIncludingTrailingWhitespace, 34) + DashItemGap;
                return sum - DashItemGap;
            }
        }
        public double BattW => Battery is { } b ? DashRing + 5 + Math.Max(b.Text.WidthIncludingTrailingWhitespace, 34) : 0;
        public double DevW => WirelessShares.Count == 0 ? 0 : WirelessShares.Count * (14 + 6) - 6;
        public double NetW => (NetDown is not null && NetUp is not null)
            ? NetDown.WidthIncludingTrailingWhitespace + NetGap + NetUp.WidthIncludingTrailingWhitespace : 0;
        public double PluginW => PluginText is null ? 0 : Math.Min(120, PluginText.WidthIncludingTrailingWhitespace);

        public double ContentW
        {
            get
            {
                double w = 0;
                int groups = 0;
                if (SpectrumCount > 1) { w += SpectrumW; groups++; }
                if (ClipCount > 0 && ClipText is not null) { w += ClipW; groups++; }
                if (Temps.Count > 0) { w += TempW; groups++; }
                if (Usage.Count > 0) { w += UsageW; groups++; }
                if (Battery is not null) { w += BattW; groups++; }
                if (WirelessShares.Count > 0) { w += DevW; groups++; }
                if (NetDown is not null && NetUp is not null) { w += NetW; groups++; }
                if (PluginText is not null) { w += PluginW; groups++; }
                if (groups == 0) return 84;
                return w + (groups - 1) * CompactGroupGap * 2;
            }
        }

        public double CapsuleW => ContentW + DashPadX * 2;
    }

    private readonly double[] _dashSpectrumScratch = new double[12];
    private Rect _cachedMediaCoverBox;
    private RectangleGeometry? _cachedMediaCoverClip;

    private DashLayout LayoutDash(Palette pal, double ppd)
    {
        var snap = Snapshot;
        var l = new DashLayout();

        // ⓪ CPU 频谱柱（对应 cores 开关，复用固定缓冲避免每帧 new double[n]）
        if (Want("cores") && CpuHistory is { Length: > 0 } hist && CpuHistoryCount > 1)
        {
            int n = Math.Min(_dashSpectrumScratch.Length, Math.Min(CpuHistoryCount, hist.Length));
            Array.Copy(hist, hist.Length - n, _dashSpectrumScratch, 0, n);
            l.Spectrum = _dashSpectrumScratch;
            l.SpectrumCount = n;
        }

        int clipCount = ClipboardService.Count;
        if (clipCount > 0 && DashItems is null)
        {
            l.ClipCount = clipCount;
            l.ClipText = Text($"{clipCount}", FontValue, pal.Text, true, ppd);
        }

        // ① 温度组
        void AddDashTemp(bool want, Glyph icon, Res res, double? val, bool omitWhenNull = false)
        {
            if (!want) return;
            if (omitWhenNull && val is null) return;
            bool ok = val is { } v0 && v0 > 0;
            double tv = val ?? 0;
            Color c = !ok ? pal.TextTertiary : ComboTempColor(tv, pal);
            l.Temps.Add((icon, res, ok, Text(ok ? $"{Math.Round(tv)}°" : "--", FontValue, c, true, ppd)));
        }

        AddDashTemp(Want("cputemp"), Glyph.Cpu, Res.Cpu, Thermal?.CpuTemp ?? snap?.CpuTemp);
        AddDashTemp(Want("gputemp"), Glyph.Gpu, Res.Gpu, Thermal?.GpuTemp ?? snap?.GpuTemp);
        AddDashTemp(Want("ssd"), Glyph.Ssd, Res.Disk, Thermal?.SsdTemp ?? snap?.SsdTemp, omitWhenNull: DashItems is null);

        // ② 占用组（环包图标/字母）
        if (Want("mem"))
        {
            double mv = snap?.MemoryUsagePercent ?? 0;
            l.Usage.Add((Glyph.Mem, Res.Mem, mv / 100.0, Text($"{mv:F0}%", FontValue, ResColor(Res.Mem, pal), true, ppd)));
        }
        if (Want("gpu") && (snap is null || snap.GpuUsage > 0 || DashItems is not null))
        {
            double gv = snap?.GpuUsage ?? 0;
            l.Usage.Add((Glyph.Gpu, Res.Gpu, gv / 100.0, Text($"{gv:F0}%", FontValue, ResColor(Res.Gpu, pal), true, ppd)));
        }
        if (Want("disk"))
        {
            double dv = snap?.DiskUsagePercent ?? 0;
            l.Usage.Add((Glyph.Disk, Res.Disk, dv / 100.0, Text($"{dv:F0}%", FontValue, ResColor(Res.Disk, pal), true, ppd)));
        }

        // ③ 电池与无线外设电量环（DeviceService 优先，首帧回退 MonitorSnapshot.BatteryPercent）
        if (Want("battery"))
        {
            var devs = DeviceService.Snapshot;
            var bat = devs.FirstOrDefault(d => d.Kind == "battery");
            double? bp = bat?.Percent ?? snap?.BatteryPercent;
            bool charging = (bat?.Charging ?? false) || (bat?.PluggedIn ?? false) || (snap?.BatteryCharging ?? false);
            if (bp is { } bpVal)
            {
                int pct = (int)Math.Round(Math.Clamp(bpVal, 0, 100));
                Color bc = pct <= 20 && !charging ? pal.Up : pct <= 40 && !charging ? pal.Warning : charging ? DownC : ResColor(Res.Batt, pal);
                l.Battery = (Glyph.Battery, pct / 100.0, bc, Text($"{pct}%", FontValue, ReadableCached(bc, pal), true, ppd));
            }
            foreach (var dev in devs.Where(d => d.Kind != "battery").Take(4))
            {
                Color dc2 = dev.Charging ? DownC : dev.Percent is >= 0 and <= 20 ? pal.Up : dev.Percent is >= 0 and <= 40 ? pal.Warning : ResColor(Res.Batt, pal);
                l.WirelessShares.Add(dev.Percent >= 0 ? dev.Percent / 100.0 : (dev.Charging ? 1.0 : 0.05));
                l.WirelessRings.Add(dc2);
            }
        }

        // ④ 单行网速
        if (Want("net"))
        {
            l.NetDown = Text("↓" + MonitorSnapshot.FormatSpeedFixed(snap?.DownloadSpeed ?? 0), FontValue, pal.Down, false, ppd);
            l.NetUp = Text("↑" + MonitorSnapshot.FormatSpeedFixed(snap?.UploadSpeed ?? 0), FontValue, pal.Up, false, ppd);
        }

        // ⑤ JSON 只读插件积木（仅当存在合法插件卡片时显示，无插件零开销）
        if (PluginCards is { Count: > 0 })
        {
            string? pluginLabel = FormatFirstPluginSummary(PluginCards);
            if (!string.IsNullOrEmpty(pluginLabel))
                l.PluginText = Trimmed(pluginLabel, FontBody, pal.Accent, 120, true, ppd);
        }

        return l;
    }

    private static string? FormatFirstPluginSummary(IReadOnlyList<ResolvedPluginCard> cards)
    {
        foreach (var c in cards)
        {
            if (!string.IsNullOrEmpty(c.Error)) continue;
            foreach (var b in c.IslandBlocks)
            {
                switch (b.Kind)
                {
                    case PluginBlockKind.Metric when !string.IsNullOrWhiteSpace(b.Label):
                        return $"{b.Label} {b.Text}";
                    case PluginBlockKind.Text when !string.IsNullOrWhiteSpace(b.Text):
                        return b.Text;
                    case PluginBlockKind.Progress when !string.IsNullOrWhiteSpace(b.Label):
                        return $"{b.Label} {Math.Clamp((int)Math.Round(b.Value * 100), 0, 100)}%";
                }
            }
        }
        return null;
    }

    private double DrawDash(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        if (r.Width < 40 || r.Height < 20) return 0;
        double ppd = Ppd;
        var L = LayoutDash(pal, ppd);
        double x = r.X + (r.Width - L.ContentW) / 2;

        void Divider()
            => dc.DrawLine(PenOf(pal.Hairline, 1, 0.8),
                new Point(x + CompactGroupGap, cy - 9), new Point(x + CompactGroupGap, cy + 9));
        void Gap() { Divider(); x += CompactGroupGap * 2; }

        bool hasLeft = false;

        if (L.SpectrumCount > 1 && L.Spectrum is not null)
        {
            RenderKit.Spectrum(dc, RenderKit.SafeRect(x, cy - 10, DashLayout.SpectrumW, DashLayout.SpectrumH),
                L.Spectrum, L.SpectrumCount, ResColor(Res.Cpu, pal), ResColor(Res.Mem, pal));
            x += DashLayout.SpectrumW;
            hasLeft = true;
        }

        if (L.ClipCount > 0 && L.ClipText is not null)
        {
            if (hasLeft) Gap();
            DrawIcon(dc, Glyph.ClipBox, x, cy, pal.TextDim, 0.95);
            x += 13;
            Baseline(dc, L.ClipText, x, Math.Round(cy + FontValue * 0.36));
            x += Math.Max(L.ClipText.WidthIncludingTrailingWhitespace, 16);
            hasLeft = true;
        }

        if (L.Temps.Count > 0)
        {
            if (hasLeft) Gap();
            for (int i = 0; i < L.Temps.Count; i++)
            {
                var t = L.Temps[i];
                DrawIcon(dc, t.Icon, x, cy, t.Ok ? ResColor(t.Res, pal) : pal.TextTertiary, 0.9);
                x += CompactIconBox + CompactIconGap;
                Baseline(dc, t.Text, x, Math.Round(cy + FontValue * 0.36));
                x += Math.Max(t.Text.WidthIncludingTrailingWhitespace, TempValueMinW);
                if (i < L.Temps.Count - 1) x += CompactTempGap;
            }
            hasLeft = true;
        }

        if (L.Usage.Count > 0)
        {
            if (hasLeft) Gap();
            for (int i = 0; i < L.Usage.Count; i++)
            {
                var u = L.Usage[i];
                var c = ResColor(u.Res, pal);
                RenderKit.Ring(dc, new Point(x + DashRing / 2, cy), DashRing, 2.2, u.Share, pal.Track, c);
                DrawGaugeCenter(dc, u.Icon, u.Res, x, cy, DashRing, c, ppd);
                x += DashRing + 5;
                Baseline(dc, u.Text, x, Math.Round(cy + FontValue * 0.36));
                x += Math.Max(u.Text.WidthIncludingTrailingWhitespace, 34);
                if (i < L.Usage.Count - 1) x += DashItemGap;
            }
            hasLeft = true;
        }

        if (L.Battery is { } b)
        {
            if (hasLeft) Gap();
            RenderKit.Ring(dc, new Point(x + DashRing / 2, cy), DashRing, 2.2, b.Share, pal.Track, b.Color);
            DrawGaugeCenter(dc, b.Icon, Res.Batt, x, cy, DashRing, b.Color, ppd);
            x += DashRing + 5;
            Baseline(dc, b.Text, x, Math.Round(cy + FontValue * 0.36));
            x += Math.Max(b.Text.WidthIncludingTrailingWhitespace, 34);
            hasLeft = true;
        }

        if (L.WirelessShares.Count > 0)
        {
            if (hasLeft) Gap();
            for (int i = 0; i < L.WirelessShares.Count; i++)
            {
                RenderKit.Ring(dc, new Point(x + 7, cy), 14, 2.0, L.WirelessShares[i], pal.Track, L.WirelessRings[i]);
                x += 14 + 6;
            }
            x -= 6;
            hasLeft = true;
        }

        if (L.NetDown is not null && L.NetUp is not null)
        {
            if (hasLeft) Gap();
            Baseline(dc, L.NetDown, x, Math.Round(cy + FontValue * 0.36));
            x += L.NetDown.WidthIncludingTrailingWhitespace + DashLayout.NetGap;
            Baseline(dc, L.NetUp, x, Math.Round(cy + FontValue * 0.36));
            x += L.NetUp.WidthIncludingTrailingWhitespace;
            hasLeft = true;
        }

        if (L.PluginText is not null)
        {
            if (hasLeft) Gap();
            Baseline(dc, L.PluginText, x, Math.Round(cy + FontBody * 0.36));
        }

        return L.CapsuleW;
    }

    // ============ 4. 媒体律动胶囊（media，对齐 BrimDeck compact-notch.png：左圆角封面 + 歌名 + 右封面同色律动柱） ============

    private double MeasureMediaWidth(Palette pal, double ppd)
    {
        var m = Media;
        if (m is null || !m.HasMedia)
            return Text("暂无正在播放的媒体", FontBody, pal.TextDim, false, ppd).WidthIncludingTrailingWhitespace + 68;
        string label = m.IsPlaying && !string.IsNullOrWhiteSpace(m.LyricCurrent)
            ? $"♪ {m.LyricCurrent}"
            : (string.IsNullOrEmpty(m.Artist) ? m.Title : $"{m.Title} · {m.Artist}");
        var full = Text(label, FontBody, pal.Text, true, ppd, translate: false);
        double textW = Math.Min(230, full.WidthIncludingTrailingWhitespace);
        // 左封面 28 + 间距 10 + 文本 + 间距 12 + 5 根律动柱(24) + 左右内边距 28
        return 14 + 28 + 10 + textW + 12 + 24 + 14;
    }

    private double DrawMedia(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        if (r.Width < 40 || r.Height < 20) return 0;
        double ppd = Ppd;
        var m = Media;
        Color accent = m?.AccentColor ?? pal.Accent;
        double x = r.X + 14;

        // 左：28×28 圆角封面或唱片矢量（复用冻结裁剪几何，避免 30fps 律动时每帧 new RectangleGeometry）
        var coverBox = RenderKit.SafeRect(x, cy - 14, 28, 28);
        if (m?.Cover is not null)
        {
            if (_cachedMediaCoverClip is null || _cachedMediaCoverBox != coverBox)
            {
                var clip = new RectangleGeometry(coverBox, 7, 7);
                clip.Freeze();
                _cachedMediaCoverClip = clip;
                _cachedMediaCoverBox = coverBox;
            }
            dc.PushClip(_cachedMediaCoverClip);
            dc.DrawImage(m.Cover, coverBox);
            dc.Pop();
            dc.DrawRoundedRectangle(null, PenOf(pal.Rim, 0.8, 0.5), coverBox, 7, 7);
        }
        else
        {
            dc.DrawRoundedRectangle(BrushOf(pal.SurfaceAlt), PenOf(pal.Rim, 0.8, 0.5), coverBox, 7, 7);
            Point dc0 = new(x + 14, cy);
            dc.DrawEllipse(Faint(accent, 0.22), PenOf(accent, 1.2, 0.8), dc0, 8.5, 8.5);
            dc.DrawEllipse(BrushOf(accent), null, dc0, 2.8, 2.8);
        }
        x += 28 + 10;

        if (m is null || !m.HasMedia)
        {
            var idle = Text("暂无正在播放的媒体", FontBody, pal.TextDim, false, ppd);
            dc.DrawText(idle, new Point(x, cy - idle.Height / 2));
            return x - r.X + idle.WidthIncludingTrailingWhitespace + 14;
        }

        // 右：5 根圆头实时音频律动柱（封面主色，与 compact-notch.png 完全一致）
        const int barCount = 5;
        const double barW = 3.2, barGap = 2.0, barMaxH = 18;
        double waveTotalW = barCount * barW + (barCount - 1) * barGap;
        double waveX = r.Right - 14 - waveTotalW;
        var bars = AudioBars;
        for (int i = 0; i < barCount; i++)
        {
            int srcIdx = bars is { Length: > 0 } ? Math.Min(bars.Length - 1, i * (bars.Length / barCount)) : 0;
            double v = m.IsPlaying && bars is { Length: > 0 }
                ? Math.Clamp(bars[srcIdx], 0.18, 1.0)
                : (0.22 + (i % 2) * 0.12);
            double bh = Math.Max(4, v * barMaxH);
            double bx = waveX + i * (barW + barGap);
            dc.DrawRoundedRectangle(BrushOf(accent), null,
                RenderKit.SafeRect(bx, cy - bh / 2, barW, bh), barW / 2, barW / 2);
        }

        // 中：实时歌词（优先）或 歌曲标题 · 歌手
        double availTextW = Math.Max(40, waveX - 12 - x);
        bool showLyric = m.IsPlaying && !string.IsNullOrWhiteSpace(m.LyricCurrent);
        string label = showLyric
            ? $"♪ {m.LyricCurrent}"
            : (string.IsNullOrEmpty(m.Artist) ? m.Title : $"{m.Title} · {m.Artist}");
        var fg = showLyric ? accent : pal.Text;
        var txt = Text(label, FontBody, fg, true, ppd, translate: false);
        if (txt.WidthIncludingTrailingWhitespace > availTextW)
            txt = Trimmed(label, FontBody, fg, availTextW, true, ppd);
        dc.DrawText(txt, new Point(x, cy - txt.Height / 2));

        return MeasureMediaWidth(pal, ppd);
    }

    // ============ 5. Windows 扩展收起视图（monitor / devices / clipboard / window） ============

    private double DrawMonitor(DrawingContext dc, Palette pal, Rect r, double cy, MonitorSnapshot? snap)
    {
        if (snap is null || r.Width < 40 || r.Height < 20) return 0;
        double ppd = Ppd;
        double x = r.X + 14;

        var cores = snap.CoreUsages;
        if (cores is { Length: > 0 })
        {
            int n = Math.Min(16, cores.Length);
            double bw = 2.6, gap = 2, maxH = Math.Max(0, Math.Min(22, r.Height - 20));
            for (int i = 0; i < n; i++)
            {
                double v = Easing.Clamp(cores[i] / 100.0, 0, 1);
                dc.DrawRoundedRectangle(BrushOf(pal.Track), null,
                    RenderKit.SafeRect(x + i * (bw + gap), cy - maxH / 2, bw, maxH), 1.2, 1.2);
                double h = 1.6 + v * (maxH - 1.6);
                var c = LevelColor(v * 100, ResColor(Res.Cpu, pal), pal);
                dc.DrawRoundedRectangle(BrushOf(c), null,
                    RenderKit.SafeRect(x + i * (bw + gap), cy + maxH / 2 - h, bw, h), 1.2, 1.2);
            }
            x += n * (bw + gap) + 14;
        }

        const double dialSize = 20, dialFont = 12.5;
        x += DrawDialGauge(dc, pal, x, cy, ppd, snap.CpuUsage, ResColor(Res.Cpu, pal), "C", dialSize, dialFont) + 14;
        x += DrawDialGauge(dc, pal, x, cy, ppd, snap.MemoryUsagePercent, ResColor(Res.Mem, pal), "M", dialSize, dialFont) + 14;
        if (snap.GpuUsage > 0)
            x += DrawDialGauge(dc, pal, x, cy, ppd, snap.GpuUsage, ResColor(Res.Gpu, pal), "G", dialSize, dialFont) + 14;
        x += DrawDialGauge(dc, pal, x, cy, ppd, snap.DiskUsagePercent, ResColor(Res.Disk, pal), "D", dialSize, dialFont) + 14;

        var down = Text("↓" + MonitorSnapshot.FormatSpeedFixed(snap.DownloadSpeed), 11.5, pal.Down, true, ppd);
        var up = Text("↑" + MonitorSnapshot.FormatSpeedFixed(snap.UploadSpeed), 11.5, pal.Up, true, ppd);
        double bl = Math.Round(cy + 11.5 * 0.36);
        Baseline(dc, down, x, bl); x += down.WidthIncludingTrailingWhitespace + 8;
        Baseline(dc, up, x, bl); x += up.WidthIncludingTrailingWhitespace;
        return x - r.X + 14;
    }

    private static double DrawDialGauge(DrawingContext dc, Palette pal, double x, double yc, double ppd,
        double usage, Color arc, string letter, double dialSize, double font)
    {
        RenderKit.Ring(dc, new Point(x + dialSize / 2, yc), dialSize, Math.Max(1.8, dialSize * 0.13),
            usage / 100.0, pal.Track, arc);
        var lt = Text(letter, dialSize * 0.48, arc, true, ppd);
        dc.DrawText(lt, new Point(x + (dialSize - lt.Width) / 2, yc - lt.Height / 2));
        double at = x + dialSize + 5;
        var color = LevelColor(usage, pal.Text, pal);
        Baseline(dc, Text($"{Math.Round(usage)}%", font, color, true, ppd), at, Math.Round(yc + font * 0.36));
        double slot = Math.Ceiling(Text("100%", font, pal.Text, true, ppd).WidthIncludingTrailingWhitespace);
        return dialSize + 5 + slot;
    }

    private double DrawDevices(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        if (r.Width < 40 || r.Height < 20) return 0;
        double ppd = Ppd;
        double x = r.X + 16;

        int files = FileTrayService.Count;
        if (files > 0)
        {
            var fi = Text("文", 11, pal.Accent, true, ppd);
            dc.DrawText(fi, new Point(x, cy - fi.Height / 2));
            x += fi.Width + 4;
            var fc = Text($"{files}", 13, pal.Text, true, ppd);
            dc.DrawText(fc, new Point(x, cy - fc.Height / 2));
            x += fc.Width + 20;
        }

        var devices = DeviceService.Snapshot;
        if (devices.Count == 0 && files == 0)
        {
            var empty = Text("未检测到无线设备电量（蓝牙/HID）", 11, pal.TextDim, ppd: ppd);
            dc.DrawText(empty, new Point(x, cy - empty.Height / 2));
            return empty.Width + 32;
        }

        foreach (var d in devices.Take(5))
        {
            var color = d.Charging ? DownC : d.Percent is >= 0 and <= 20 ? pal.Up : d.Percent is >= 0 and <= 40 ? pal.Warning : pal.Text;
            var glyph = Text(DeviceService.Glyph(d.Kind), 11, pal.TextDim, true, ppd);
            dc.DrawText(glyph, new Point(x, cy - glyph.Height / 2));
            x += glyph.Width + 5;
            string pctStr = d.Percent >= 0 ? $"{d.Percent}%" : (d.Charging ? "充电" : "--");
            var pct = Text(pctStr, 13, color, true, ppd);
            dc.DrawText(pct, new Point(x, cy - pct.Height / 2));
            x += pct.Width;
            if (d.Charging)
            {
                var bolt = Text("⚡", 9, DownC, ppd: ppd);
                dc.DrawText(bolt, new Point(x + 1, cy - pct.Height / 2 - 2));
                x += bolt.Width + 2;
            }
            x += 18;
        }
        return x - r.X - 18 + 16;
    }

    private double DrawClipboardHint(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        double ppd = Ppd;
        var last = ClipboardService.LastPreview;
        double x = r.X + 16;
        DrawIcon(dc, Glyph.ClipBox, x, cy, pal.Accent, 1.0);
        x += 18;
        bool isEmpty = string.IsNullOrEmpty(last);
        string preview = isEmpty ? "剪贴板为空" : last!;
        var previewColor = isEmpty ? pal.TextDim : pal.Text;
        var t = Text(preview, 11.5, previewColor, ppd: ppd, translate: isEmpty);
        const double maxPreview = 260;
        if (t.Width > maxPreview)
            t = Trimmed(preview, 11.5, previewColor, maxPreview, false, ppd);
        dc.DrawText(t, new Point(x, cy - t.Height / 2));
        x += t.Width;
        double countBlock = 0;
        int count = ClipboardService.Count;
        if (count > 0)
        {
            var n = Text($"{count} 条", 10, pal.TextDim, ppd: ppd);
            dc.DrawText(n, new Point(r.Right - 14 - n.Width, cy - n.Height / 2));
            countBlock = n.Width + 14;
        }
        return x - r.X + (countBlock > 0 ? 12 + countBlock : 14);
    }

    private double DrawActiveWindow(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        if (r.Width < 40 || r.Height < 20) return 0;
        double ppd = Ppd;
        double x = r.X + 16;
        dc.DrawEllipse(BrushOf(pal.Accent), null, new Point(x + 4, cy), 4, 4);
        x += 16;

        var (proc, title) = ActiveWindow ?? ("", "");
        bool isDesktop = string.IsNullOrEmpty(proc);
        string procText = isDesktop ? "桌面" : proc;
        var p = Text(procText, 11.5, pal.Accent, true, ppd, translate: isDesktop);
        dc.DrawText(p, new Point(x, cy - p.Height / 2));
        x += p.Width + 10;

        const double maxTitle = 300;
        string tt = string.IsNullOrEmpty(title) ? "" : title;
        var t = Text(tt, 11, pal.TextDim, ppd: ppd, translate: false);
        if (t.Width > maxTitle)
            t = Trimmed(tt, 11, pal.TextDim, maxTitle, false, ppd);
        if (!string.IsNullOrEmpty(tt))
            dc.DrawText(t, new Point(x, cy - t.Height / 2));
        return x - r.X + (string.IsNullOrEmpty(tt) ? 0 : t.Width) + 16;
    }

    // ============ 5. 12×12 矢量图标库（与 macOS 版 BuildIcon/DrawIcon 一致，缓存冻结零分配） ============

    private enum Glyph
    {
        Cpu, Gpu, Mem, Battery, Disk, Ssd,
        Sun, Cloud, Rain, Snow, Fog, Bolt, ClipBox,
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Glyph, (StreamGeometry Stroke, bool HasStroke, StreamGeometry Fill, bool HasFill)> _iconGeos = new();

    private static double DrawIcon(DrawingContext dc, Glyph g, double x, double cy, Color color, double scale = 1.0)
    {
        var geos = _iconGeos.GetOrAdd(g, BuildIcon);
        dc.PushTransform(RenderKit.MatrixTransformOf(scale, x, cy - 6 * scale));
        try
        {
            if (geos.HasStroke)
                dc.DrawGeometry(null, PenOf(color, 1.3 * scale), geos.Stroke);
            if (geos.HasFill)
                dc.DrawGeometry(BrushOf(color), null, geos.Fill);
        }
        finally
        {
            dc.Pop();
        }
        return 12 * scale;
    }

    private static (StreamGeometry Stroke, bool HasStroke, StreamGeometry Fill, bool HasFill) BuildIcon(Glyph g)
    {
        var stroke = new StreamGeometry();
        var fills = new StreamGeometry();
        bool hasStroke = false, hasFill = false;

        using (var sctx = stroke.Open())
        using (var fctx = fills.Open())
        {
            void Seg(double ax, double ay, double bx, double by)
            {
                hasStroke = true;
                sctx.BeginFigure(new Point(ax, ay), false, false);
                sctx.LineTo(new Point(bx, by), true, false);
            }
            void PolyLine(bool closed, params (double x, double y)[] pts)
            {
                if (pts.Length < 2) return;
                hasStroke = true;
                sctx.BeginFigure(new Point(pts[0].x, pts[0].y), false, closed);
                for (int i = 1; i < pts.Length; i++)
                    sctx.LineTo(new Point(pts[i].x, pts[i].y), true, false);
            }
            void Box(double x, double y, double w, double h, double r = 0)
            {
                hasStroke = true;
                if (r <= 0)
                {
                    sctx.BeginFigure(new Point(x, y), false, true);
                    sctx.LineTo(new Point(x + w, y), true, false);
                    sctx.LineTo(new Point(x + w, y + h), true, false);
                    sctx.LineTo(new Point(x, y + h), true, false);
                }
                else
                {
                    var rr = new Rect(x, y, w, h);
                    sctx.BeginFigure(new Point(rr.X + r, rr.Y), false, true);
                    sctx.LineTo(new Point(rr.Right - r, rr.Y), true, false);
                    sctx.ArcTo(new Point(rr.Right, rr.Y + r), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
                    sctx.LineTo(new Point(rr.Right, rr.Bottom - r), true, false);
                    sctx.ArcTo(new Point(rr.Right - r, rr.Bottom), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
                    sctx.LineTo(new Point(rr.X + r, rr.Bottom), true, false);
                    sctx.ArcTo(new Point(rr.X, rr.Bottom - r), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
                    sctx.LineTo(new Point(rr.X, rr.Y + r), true, false);
                    sctx.ArcTo(new Point(rr.X + r, rr.Y), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
                }
            }
            void FRect(double x, double y, double w, double h)
            {
                hasFill = true;
                fctx.BeginFigure(new Point(x, y), true, true);
                fctx.LineTo(new Point(x + w, y), false, false);
                fctx.LineTo(new Point(x + w, y + h), false, false);
                fctx.LineTo(new Point(x, y + h), false, false);
            }
            void FPoly(params (double x, double y)[] pts)
            {
                if (pts.Length == 0) return;
                hasFill = true;
                fctx.BeginFigure(new Point(pts[0].x, pts[0].y), true, true);
                for (int i = 1; i < pts.Length; i++)
                    fctx.LineTo(new Point(pts[i].x, pts[i].y), false, false);
            }
            void FEllipse(double cx, double cy, double rx, double ry)
            {
                hasFill = true;
                fctx.BeginFigure(new Point(cx + rx, cy), true, true);
                fctx.ArcTo(new Point(cx - rx, cy), new Size(rx, ry), 0, true, SweepDirection.Clockwise, false, false);
                fctx.ArcTo(new Point(cx + rx, cy), new Size(rx, ry), 0, true, SweepDirection.Clockwise, false, false);
            }

            switch (g)
            {
                case Glyph.Cpu:
                    Box(3, 3, 6, 6);
                    FEllipse(6, 6, 1.4, 1.4);
                    foreach (var (ax, ay, bx, by) in new[]
                    {
                        (5.0, 1.0, 5.0, 3.0), (7.0, 1.0, 7.0, 3.0), (5.0, 9.0, 5.0, 11.0), (7.0, 9.0, 7.0, 11.0),
                        (1.0, 5.0, 3.0, 5.0), (1.0, 7.0, 3.0, 7.0), (9.0, 5.0, 11.0, 5.0), (9.0, 7.0, 11.0, 7.0),
                    })
                        Seg(ax, ay, bx, by);
                    break;
                case Glyph.Gpu:
                    Box(2.2, 2.2, 7.6, 7.6, 1.4);
                    FRect(3.8, 3.8, 4.4, 4.4);
                    FEllipse(6, 6, 1.1, 1.1);
                    break;
                case Glyph.Mem:
                    Box(1, 4, 10, 4);
                    for (int i = 0; i < 4; i++) Seg(2.5 + i * 2.2, 8, 2.5 + i * 2.2, 10);
                    break;
                case Glyph.Battery:
                    Box(1, 3, 9, 6);
                    FRect(10, 5, 1.5, 2);
                    FRect(2.2, 4.2, 4, 3.6);
                    break;
                case Glyph.Disk:
                    Box(1, 3, 10, 6);
                    Seg(1, 6, 11, 6);
                    break;
                case Glyph.Ssd:
                    Box(0.8, 3, 10.4, 6, 1);
                    FRect(2, 4.2, 2.4, 3.6);
                    FRect(5.1, 4.2, 2.4, 3.6);
                    Seg(8.9, 4.4, 8.9, 7.6);
                    Seg(10.3, 4.4, 10.3, 7.6);
                    break;
                case Glyph.Sun:
                {
                    var pts = new (double, double)[14];
                    for (int i = 0; i < 14; i++)
                    {
                        double a = i * Math.PI * 2 / 14;
                        pts[i] = (6 + Math.Cos(a) * 2.6, 6 + Math.Sin(a) * 2.6);
                    }
                    FPoly(pts);
                    for (int i = 0; i < 8; i++)
                    {
                        double a = i * Math.PI / 4;
                        double c1 = Math.Cos(a), s1 = Math.Sin(a);
                        Seg(6 + c1 * 4.2, 6 + s1 * 4.2, 6 + c1 * 5.6, 6 + s1 * 5.6);
                    }
                    break;
                }
                case Glyph.Cloud:
                    FPoly((3.2, 5.2), (5.0, 5.2), (5.6, 4.4), (7.0, 4.4), (7.8, 5.3), (9.4, 5.3), (9.4, 8.4), (3.2, 8.4));
                    break;
                case Glyph.Rain:
                    FPoly((3.2, 6.0), (5.0, 6.0), (5.6, 5.2), (7.0, 5.2), (7.8, 6.1), (9.4, 6.1), (9.4, 8.6), (3.2, 8.6));
                    for (int i = 0; i < 3; i++) { double rx = 4.2 + i * 2.0; Seg(rx, 9.4, rx - 0.8, 11.2); }
                    break;
                case Glyph.Snow:
                    FPoly((3.2, 6.0), (5.0, 6.0), (5.6, 5.2), (7.0, 5.2), (7.8, 6.1), (9.4, 6.1), (9.4, 8.6), (3.2, 8.6));
                    FRect(3.2, 10.2, 0.8, 1.0);
                    FRect(5.7, 10.8, 0.8, 0.8);
                    FRect(8.2, 10.2, 0.8, 1.0);
                    break;
                case Glyph.Fog:
                    FPoly((3.2, 6.8), (5.0, 6.8), (5.6, 6.0), (7.0, 6.0), (7.8, 6.9), (9.4, 6.9), (9.4, 8.8), (3.2, 8.8));
                    for (int i = 0; i < 3; i++) { double yy = 9.6 + i * 0.8; Seg(3.2, yy, 9.2, yy); }
                    break;
                case Glyph.Bolt:
                    PolyLine(true, (7.2, 1.0), (3.4, 6.8), (6.2, 6.8), (4.8, 11.0), (8.6, 5.2), (5.8, 5.2));
                    break;
                case Glyph.ClipBox:
                    Box(1.6, 3.2, 8.8, 7.6, 1.2);
                    PolyLine(false, (4.2, 3.2), (4.2, 1.8), (7.8, 1.8), (7.8, 3.2));
                    break;
            }
        }
        stroke.Freeze();
        fills.Freeze();
        return (stroke, hasStroke, fills, hasFill);
    }
}

/// <summary>收起态灵动瞬态通知（音量调节 / 切歌 / 高温 / 外设低电 / AI 额度告警 / 输入法与大写锁 / 倒计时到期）。</summary>
public sealed record ActivityView
{
    public string Kind { get; init; } = "volume";
    public string Label { get; init; } = "音量";
    public string? BadgeGlyph { get; init; }
    public string? Subtitle { get; init; }
    public string? RightText { get; init; }
    public Color? CustomTint { get; init; }
    public double RequiredWidth { get; init; } = 228;
    public double Value { get; set; }
    public bool Muted { get; set; }
    public DateTime Start { get; set; } = DateTime.Now;
    public DateTime Until { get; set; } = DateTime.Now.AddSeconds(1.8);
}
