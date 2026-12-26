using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Island.App.Animation;
using Island.App.Themes;

namespace Island.App.Controls;

/// <summary>
/// 共享渲染层（参考 BrimDeck MonitorDraw）：收起态 IslandCanvas 与展开页 MonitorPage 共用。
/// - FormattedText/Brush/Pen 按内容缓存并 Freeze，重绘只画不建（文本排版是重绘最贵部分）；
/// - 读数数字按"最宽样本"预留宽度；不同字号读数按基线对齐；
/// - 270° 开口表盘（系统读数）与满环（配额）区分；走势图 Catmull-Rom 平滑 + 16% 填充；
/// - 读数分级配色：≥70% Warning、≥90% Critical（Up），正常保持本色。
/// </summary>
internal static class RenderKit
{
    // ---------- 读数分级（BrimDeck AppPresets：warning 70 / critical 90） ----------
    public const double WarnPct = 70, CritPct = 90;

    /// <summary>温度分级色常量（≤60° 绿 / 60°–90° 黄 / ≥90° 红）。</summary>
    public static readonly Color ThermalCoolColor = Color.FromRgb(0x2F, 0xD0, 0x6B);
    public static readonly Color ThermalWarmColor = Color.FromRgb(0xF5, 0xC2, 0x42);
    public static readonly Color ThermalHotColor = Color.FromRgb(0xFF, 0x45, 0x3A);

    /// <summary>读数级别色：正常保持本色，超阈值取 Warning/Critical。</summary>
    public static Color LevelColor(double pct, Color normal, Palette pal)
        => pct >= CritPct ? pal.Up : pct >= WarnPct ? pal.Warning : normal;

    /// <summary>温度分级纯函数：≤60° 绿色 / >60° 且 &lt;90° 黄色 / ≥90° 红色。</summary>
    public static Color ThermalColor(double celsius)
        => celsius >= 90 ? ThermalHotColor
            : celsius > 60 ? ThermalWarmColor
            : ThermalCoolColor;

    // ---------- 矩形夹紧：渲染链路的最后一道防线 ----------
    /// <summary>
    /// 构造一个宽高非负、数值有限的 Rect。WPF 的 Rect 构造器对负宽高/NaN/Inf 直接抛 ArgumentException，
    /// 而渲染链路上任何一处 NaN（弹簧值、快照值、窗口尺寸）都会让整窗以未处理异常崩掉
    /// （2026-11-23 首帧 Arrange 即崩，crash.log：宽度和高度必须为非负值），
    /// 因此所有渲染用矩形统一从这里出，坏值只会被削平，不会再把进程带走。
    /// </summary>
    public static Rect SafeRect(double x, double y, double w, double h)
        => new(Fin(x), Fin(y), Size(w), Size(h));

    private static double Fin(double v) => double.IsFinite(v) ? v : 0;
    private static double Size(double v) => double.IsFinite(v) ? (v < 0 ? 0 : v) : 0;

    // ---------- 缓存：全部 Freeze，每帧零分配 ----------
    // 用 ConcurrentDictionary：这几个缓存以前是普通 Dictionary，将来谁在后台线程调
    // BrushOf/Faint/PenOf/Text 就会撞 "A concurrent update was performed on this collection"。
    // 现在没有后台线程调用点，但换成并发字典零成本，也和 _icons/_wallpaperAccents 保持一致。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, SolidColorBrush> _brushes = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(uint Color, int OpacityPct), SolidColorBrush> _faints = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(uint Color, int OpacityPct, double Thickness), Pen> _pens = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Text, double Size, bool Strong, uint Color, double Ppd), FormattedText> _texts = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Text, double Size, bool Strong, uint Color, double Ppd, int WidthInt), FormattedText> _trimmedTexts = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int Radius10, int SharePct), StreamGeometry> _ringGeos = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int X2, int Y2), TranslateTransform> _translates = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int Scale100, int X2, int Y2), MatrixTransform> _matrices = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(bool IsDark, uint Rim, uint Tint, int GainPct), LinearGradientBrush> _glassRimBrushes = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(bool IsDark, uint Rim, uint Tint, int GainPct, double Thickness), Pen> _glassRimPens = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(bool IsDark, uint Tint, int GainPct), LinearGradientBrush> _glassSheens = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(uint Tint, int Qx, int Qy, int AlphaPct), RadialGradientBrush> _glassTouchGlows = new();

    /// <summary>冻结位移变换缓存（按 0.5 DIP 量化，避免 Ring / 矢量图标每帧分配新 DependencyObject）。</summary>
    public static TranslateTransform TranslateOf(double x, double y)
    {
        int x2 = (int)Math.Round(Fin(x) * 2);
        int y2 = (int)Math.Round(Fin(y) * 2);
        var k = (x2, y2);
        if (_translates.TryGetValue(k, out var t)) return t;
        if (_translates.Count > 256) _translates.Clear();
        t = new TranslateTransform(x2 * 0.5, y2 * 0.5);
        t.Freeze();
        return _translates[k] = t;
    }

    /// <summary>冻结等比缩放+位移矩阵缓存（按 0.01 倍率与 0.5 DIP 量化，供 60-144fps 胶囊图标零分配绘制）。</summary>
    public static MatrixTransform MatrixTransformOf(double scale, double x, double y)
    {
        int s100 = (int)Math.Round(Fin(scale) * 100);
        int x2 = (int)Math.Round(Fin(x) * 2);
        int y2 = (int)Math.Round(Fin(y) * 2);
        var k = (s100, x2, y2);
        if (_matrices.TryGetValue(k, out var m)) return m;
        if (_matrices.Count > 256) _matrices.Clear();
        double s = s100 * 0.01;
        m = new MatrixTransform(s, 0, 0, s, x2 * 0.5, y2 * 0.5);
        m.Freeze();
        return _matrices[k] = m;
    }

    private static uint Key(Color c)
    {
        byte a = c.A >= 252 ? (byte)255 : (byte)(c.A & 0xF8);
        return (uint)((a << 24) | (c.R << 16) | (c.G << 8) | c.B);
    }

    public static SolidColorBrush BrushOf(Color c)
    {
        byte a = c.A >= 252 ? (byte)255 : (byte)(c.A & 0xF8);
        uint k = (uint)((a << 24) | (c.R << 16) | (c.G << 8) | c.B);
        if (_brushes.TryGetValue(k, out var b)) return b;
        if (_brushes.Count > 512) _brushes.Clear();
        b = new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B)); b.Freeze();
        return _brushes[k] = b;
    }

    /// <summary>带不透明度的画刷（压层/轨道/填充用，按 2% 步进量化杜绝连续动画冲刷缓存）。</summary>
    public static SolidColorBrush Faint(Color c, double opacity)
    {
        int qPct = Math.Clamp((int)Math.Round(opacity * 50) * 2, 0, 100);
        var k = (Key(c), qPct);
        if (_faints.TryGetValue(k, out var b)) return b;
        if (_faints.Count > 512) _faints.Clear();
        b = new SolidColorBrush(c) { Opacity = qPct * 0.01 }; b.Freeze();
        return _faints[k] = b;
    }

    public static Pen PenOf(Color c, double thickness, double opacity = 1)
    {
        int qPct = Math.Clamp((int)Math.Round(opacity * 50) * 2, 0, 100);
        double qTh = Math.Round(thickness * 20) * 0.05;
        var k = (Key(c), qPct, qTh);
        if (_pens.TryGetValue(k, out var p)) return p;
        if (_pens.Count > 256) _pens.Clear();
        p = new Pen(Faint(c, qPct * 0.01), qTh) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        p.Freeze();
        return _pens[k] = p;
    }

    private static readonly FontFamily UiFontFamily = new("Segoe UI, Microsoft YaHei UI, Yu Gothic UI, Microsoft JhengHei UI");
    private static readonly Typeface NormalTypeface = new(UiFontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface StrongTypeface = new(UiFontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static int _lastI18nVer = -1;

    private static void SyncLanguageCache()
    {
        int v = Island.Core.Monitoring.I18n.Version;
        if (v == _lastI18nVer) return;
        _lastI18nVer = v;
        _texts.Clear();
        _trimmedTexts.Clear();
    }

    /// <summary>缓存的文本排版：同一字符串/字号/字重/颜色/DPI 只排版一次，语言切换时自动刷新。</summary>
    public static FormattedText Text(string s, double size, Color color, bool strong = false, double ppd = 1, bool translate = true)
    {
        SyncLanguageCache();
        if (translate) s = Island.Core.Monitoring.I18n.T(s);
        double safeSize = double.IsFinite(size) ? Math.Max(1, size) : 1;
        double safePpd = double.IsFinite(ppd) && ppd > 0 ? ppd : 1;
        var k = (s, safeSize, strong, Key(color), safePpd);
        if (_texts.TryGetValue(k, out var t)) return t;
        if (_texts.Count > 512) _texts.Clear();
        t = new FormattedText(s,
            System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            strong ? StrongTypeface : NormalTypeface,
            safeSize, BrushOf(color), safePpd);
        return _texts[k] = t;
    }

    /// <summary>限宽省略文本（按内容与整数宽度缓存，安全匹配界面词条而不触碰用户剪贴板/歌名原文）。</summary>
    public static FormattedText Trimmed(string s, double size, Color color, double width, bool strong, double ppd)
    {
        SyncLanguageCache();
        s = Island.Core.Monitoring.I18n.TryUi(s);
        double safeSize = double.IsFinite(size) ? Math.Max(1, size) : 1;
        double safePpd = double.IsFinite(ppd) && ppd > 0 ? ppd : 1;
        int safeW = (int)Math.Max(1, Math.Round(double.IsFinite(width) ? width : 1));
        var k = (s, safeSize, strong, Key(color), safePpd, safeW);
        if (_trimmedTexts.TryGetValue(k, out var t)) return t;
        if (_trimmedTexts.Count > 128) _trimmedTexts.Clear();
        t = new FormattedText(s, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            strong ? StrongTypeface : NormalTypeface,
            safeSize, BrushOf(color), safePpd)
        { MaxTextWidth = safeW, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
        return _trimmedTexts[k] = t;
    }

    /// <summary>按基线放置文本：同一行不同字号的读数坐在同一条基线上。</summary>
    public static void Baseline(DrawingContext dc, FormattedText t, double x, double baseline)
        => dc.DrawText(t, new Point(x, baseline - t.Baseline));

    // ---------- 360° 圆环与渐变频谱柱（对齐 macOS 版收起态胶囊） ----------

    /// <summary>
    /// 360° 闭合圆环（对齐 macOS 版收起态「环包字母/图标」）：整圈底环 + 从正上方顺时针推进的彩色弧。
    /// 弧线几何以原点为中心按 (半径, 百分步进) 缓存并 Freeze，热路径零 StreamGeometry 分配。
    /// </summary>
    public static void Ring(DrawingContext dc, Point center, double diameter, double thickness,
        double share, Color track, Color arc)
    {
        double safeDia = double.IsFinite(diameter) ? Math.Max(1.0, diameter) : 1.0;
        double safeTh = double.IsFinite(thickness) ? Math.Max(0.2, thickness) : 0.2;
        double radius = Math.Max(0.5, safeDia / 2 - safeTh / 2);
        dc.DrawEllipse(null, PenOf(track, safeTh, 0.9), center, radius, radius);
        double f = double.IsFinite(share) ? Math.Clamp(share, 0, 1) : 0;
        if (f > 0.004)
        {
            int r10 = (int)Math.Round(radius * 10);
            int pct = Math.Clamp((int)Math.Round(f * 100), 1, 100);
            var geo = GetRingGeo(r10, pct);
            dc.PushTransform(TranslateOf(center.X, center.Y));
            dc.DrawGeometry(null, PenOf(arc, safeTh), geo);
            dc.Pop();
        }
    }

    private static StreamGeometry GetRingGeo(int r10, int pct)
    {
        var k = (r10, pct);
        if (_ringGeos.TryGetValue(k, out var cached)) return cached;
        if (_ringGeos.Count > 512) _ringGeos.Clear();
        double radius = r10 / 10.0;
        double sweep = (pct / 100.0) * 2 * Math.PI;
        Point At(double a) => new(radius * Math.Sin(a), -radius * Math.Cos(a));
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            if (sweep <= Math.PI)
            {
                ctx.BeginFigure(At(0), false, false);
                ctx.ArcTo(At(sweep), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            }
            else
            {
                ctx.BeginFigure(At(0), false, false);
                ctx.ArcTo(At(Math.PI), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
                double rem = sweep >= 2 * Math.PI - 0.001 ? 2 * Math.PI - 0.001 : sweep;
                ctx.ArcTo(At(rem), new Size(radius, radius), 0, rem - Math.PI > Math.PI, SweepDirection.Clockwise, true, false);
            }
        }
        geo.Freeze();
        return _ringGeos[k] = geo;
    }

    /// <summary>渐变频谱柱（对齐 macOS 版 dash 收起态的 CPU 历史蓝→青柱状图）。</summary>
    public static void Spectrum(DrawingContext dc, Rect box, ReadOnlySpan<double> values, int count,
        Color from, Color to)
    {
        if (count < 2 || box.Width < 4 || box.Height < 2) return;
        double bw = Math.Max(2.4, Math.Min(4.0, box.Width / count * 0.7));
        double gap = count > 1 ? Math.Max(0, (box.Width - bw * count) / (count - 1)) : 0;
        for (int i = 0; i < count; i++)
        {
            double v = double.IsFinite(values[i]) ? Math.Clamp(values[i], 0, 1) : 0;
            double h = Math.Max(3, v * box.Height);
            double x = box.X + i * (bw + gap);
            double t = count > 1 ? (double)i / (count - 1) : 0;
            var c = Color.FromRgb(
                ToByte((from.R + (to.R - from.R) * t) / 255.0),
                ToByte((from.G + (to.G - from.G) * t) / 255.0),
                ToByte((from.B + (to.B - from.B) * t) / 255.0));
            dc.DrawRoundedRectangle(BrushOf(c), null, SafeRect(x, box.Bottom - h, bw, h), 1, 1);
        }
    }

    // ---------- 取色（BrimDeck MusicVisuals.Accent 移植：饱和度加权平均 + HSL 亮度钳制） ----------
    /// <summary>从图片提取主彩色（16×16 降采样，灰色像素权重 0.12）。无彩色返回 null。</summary>
    public static Color? DominantColor(BitmapSource? source, bool dark)
    {
        if (source is null) return null;
        try
        {
            var scaled = new TransformedBitmap(source,
                new ScaleTransform(16d / source.PixelWidth, 16d / source.PixelHeight));
            var bitmap = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
            var pixels = new byte[16 * 16 * 4];
            bitmap.CopyPixels(pixels, 64, 0);
            double r = 0, g = 0, b = 0, weight = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                double max = Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2]));
                double min = Math.Min(pixels[i], Math.Min(pixels[i + 1], pixels[i + 2]));
                double w = Math.Max(.12, (max - min) / 255d) * pixels[i + 3] / 255d;
                b += pixels[i] * w; g += pixels[i + 1] * w; r += pixels[i + 2] * w; weight += w;
            }
            if (weight == 0) return null;
            r /= weight * 255; g /= weight * 255; b /= weight * 255;
            double maxC = Math.Max(r, Math.Max(g, b)), minC = Math.Min(r, Math.Min(g, b));
            double light = (maxC + minC) / 2, delta = maxC - minC;
            double saturation = delta == 0 ? 0 : delta / (1 - Math.Abs(2 * light - 1));
            double hue = delta == 0 ? 0 : maxC == r ? ((g - b) / delta + (g < b ? 6 : 0)) / 6
                : maxC == g ? ((b - r) / delta + 2) / 6 : ((r - g) / delta + 4) / 6;
            saturation = Math.Max(.35, saturation);
            light = dark ? Math.Clamp(light, .62, .78) : Math.Clamp(light, .30, .42);
            double chroma = (1 - Math.Abs(2 * light - 1)) * saturation;
            double x = chroma * (1 - Math.Abs(hue * 6 % 2 - 1)), m = light - chroma / 2;
            (r, g, b) = (hue * 6) switch
            {
                < 1 => (chroma, x, 0d), < 2 => (x, chroma, 0d), < 3 => (0d, chroma, x),
                < 4 => (0d, x, chroma), < 5 => (x, 0d, chroma), _ => (chroma, 0d, x),
            };
            return Color.FromRgb(ToByte(r + m), ToByte(g + m), ToByte(b + m));
        }
        catch { return null; }
    }

    /// <summary>0..1 → 字节：先夹到 [0,1] 再乘 255 并夹到 0..255。
    /// 不夹的话 (r+m) 能到 1.28，(byte)326 会回绕成 50，颜色直接错乱。</summary>
    private static byte ToByte(double v)
    {
        if (!double.IsFinite(v)) return 0;
        double s = Math.Clamp(v, 0, 1) * 255.0;
        return (byte)Math.Clamp(s, 0, 255);
    }

    // 壁纸主色缓存：解码 16×16 位图 + 取色要 30–150ms，同一张壁纸不重复解码。
    // 键里带上壁纸文件的修改时间：换了壁纸（路径不变）会自动失效重算。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Color?> _wallpaperAccents = new();

    /// <summary>桌面壁纸主色（macOS 式壁纸取色；纯色壁纸/读不到返回 null）。</summary>
    public static Color? WallpaperAccent(bool dark)
    {
        try
        {
            string? path = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Control Panel\Desktop", "Wallpaper", null) as string;
            if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)) return null;
            long stamp = System.IO.File.GetLastWriteTimeUtc(path).Ticks;
            string key = path + "|" + stamp + "|" + (dark ? "d" : "l");
            return _wallpaperAccents.GetOrAdd(key, _ => DecodeWallpaperAccent(path, dark));
        }
        catch { return null; }
    }

    /// <summary>解码壁纸位图并取主色（只由 WallpaperAccent 调用，结果进缓存）。</summary>
    private static Color? DecodeWallpaperAccent(string path, bool dark)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 32;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return DominantColor(bmp, dark);
        }
        catch { return null; }
    }

    // ---------- 平滑走势图（Catmull-Rom + 16% 填充，右缘最新；支持几何缓存供展开页悬停零分配复用） ----------
    public static (StreamGeometry? Line, StreamGeometry? Under) BuildSparkGeometries(Rect area, double[]? data, int n = 36)
    {
        if (data is null || data.Length < 3 || area.Width < 8 || area.Height < 4) return (null, null);
        int count = Math.Min(n, data.Length);
        int start = data.Length - count;
        double step = area.Width / (count - 1);
        Span<Point> pts = count <= 64 ? stackalloc Point[count] : new Point[count];
        for (int i = 0; i < count; i++)
            pts[i] = new Point(area.Right - (count - 1 - i) * step,
                area.Bottom - 1 - Easing.Clamp(data[start + i], 0, 1) * (area.Height - 2));
        var line = new StreamGeometry();
        var under = new StreamGeometry();
        using (var ctx = line.Open()) Curve(ctx, pts, false, area.Bottom);
        using (var ctx = under.Open()) Curve(ctx, pts, true, area.Bottom);
        line.Freeze(); under.Freeze();
        return (line, under);
    }

    public static void DrawSparkCached(DrawingContext dc, (StreamGeometry? Line, StreamGeometry? Under) geos, Color color)
    {
        if (geos.Under is not null) dc.DrawGeometry(Faint(color, 0.16), null, geos.Under);
        if (geos.Line is not null) dc.DrawGeometry(null, PenOf(color, 1.2, 0.9), geos.Line);
    }

    /// <summary>Catmull-Rom 过点转三次贝塞尔；closed 时向底部闭合供填充，且曲线不许越过底边。</summary>
    private static void Curve(StreamGeometryContext ctx, ReadOnlySpan<Point> p, bool closed, double bottom)
    {
        ctx.BeginFigure(closed ? new Point(p[0].X, bottom) : p[0], closed, closed);
        if (closed) ctx.LineTo(p[0], false, false);
        for (int i = 0; i < p.Length - 1; i++)
        {
            Point a = p[Math.Max(0, i - 1)], b = p[i], c = p[i + 1], d = p[Math.Min(p.Length - 1, i + 2)];
            var c1 = new Point(b.X + (c.X - a.X) / 6, b.Y + (c.Y - a.Y) / 6);
            var c2 = new Point(c.X - (d.X - b.X) / 6, c.Y - (d.Y - b.Y) / 6);
            c1.Y = Math.Min(c1.Y, bottom); c2.Y = Math.Min(c2.Y, bottom);
            ctx.BezierTo(c1, c2, c, true, true);
        }
        if (closed) ctx.LineTo(new Point(p[^1].X, bottom), false, false);
    }

    // ---------- 应用图标（SHGetFileInfo 小图标 + 异步后台加载 + 缓存；进程榜零 UI 磁盘阻塞） ----------
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ImageSource?> _icons = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _iconLoading = new();

    public static ImageSource? AppIcon(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_icons.TryGetValue(path, out var cached)) return cached;
        if (_icons.Count > 128) _icons.Clear();
        if (_iconLoading.TryAdd(path, 0))
        {
            string p = path;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try { _icons[p] = LoadIcon(p); }
                finally { _iconLoading.TryRemove(p, out _); }
            });
        }
        return null;
    }

    /// <summary>修剪瞬态文本排版与进程图标缓存（保留体积极小的画刷/画笔热缓存），供内存清理与定期瘦身调用。</summary>
    public static void TrimCaches()
    {
        _texts.Clear();
        _trimmedTexts.Clear();
        _icons.Clear();
        if (_translates.Count > 128) _translates.Clear();
        if (_matrices.Count > 128) _matrices.Clear();
        if (_ringGeos.Count > 256) _ringGeos.Clear();
        if (_wallpaperAccents.Count > 8) _wallpaperAccents.Clear();
    }

    private static ImageSource? LoadIcon(string path)
    {
        var fi = new SHFILEINFO();
        try
        {
            IntPtr r = SHGetFileInfo(path, 0, ref fi, (uint)System.Runtime.InteropServices.Marshal.SizeOf<SHFILEINFO>(),
                SHGFI_ICON | SHGFI_SMALLICON);
            if (r == IntPtr.Zero || fi.hIcon == IntPtr.Zero) return null;
            var src = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                fi.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch { return null; }
        finally
        {
            if (fi.hIcon != IntPtr.Zero) Island.Native.NativeMethods.DestroyIcon(fi.hIcon);
        }
    }

    private static Color MixColor(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return Color.FromArgb(
            (byte)Math.Clamp(Math.Round(a.A + (b.A - a.A) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.R + (b.R - a.R) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.G + (b.G - a.G) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.B + (b.B - a.B) * t), 0, 255));
    }

    private static Color WithAlpha(Color c, double alpha)
        => Color.FromArgb((byte)Math.Clamp(Math.Round(alpha), 0, 255), c.R, c.G, c.B);

    /// <summary>
    /// 145° 斜向五段双峰液态玻璃折光画刷（参考 Qyin Liquid Glass 2.0 layered 光学路径, MIT）：
    /// 左上迎光主高光 → 柔和环境色肩部 → 中腰暗部保留真实轮廓 → 右下背光次级反光。全部 Freeze 缓存零每帧分配。
    /// </summary>
    public static Brush GlassRimBrush(Palette pal, Color? tint, double gain, double opacity = 1.0)
    {
        double eff = pal.SquareCorners ? 0.0 : Math.Clamp(gain, 0.0, 1.2) * Math.Clamp(opacity, 0.0, 1.0);
        if (eff < 0.02)
            return Faint(pal.Rim, (pal.IsDark ? 0.52 : 0.68) * Math.Clamp(opacity, 0.0, 1.0));

        Color tc = tint ?? pal.Accent;
        int qGain = Math.Clamp((int)Math.Round(eff * 25) * 4, 4, 120);
        var key = (pal.IsDark, Key(pal.Rim), Key(tc), qGain);
        if (_glassRimBrushes.TryGetValue(key, out var cached)) return cached;
        if (_glassRimBrushes.Count > 128) _glassRimBrushes.Clear();

        double g = qGain * 0.01;
        var brush = new LinearGradientBrush { StartPoint = new Point(0.10, 0.03), EndPoint = new Point(0.90, 0.97) };
        if (pal.IsDark)
        {
            Color glint = MixColor(Colors.White, tc, 0.16);
            Color sky = MixColor(Colors.White, tc, 0.42);
            Color tail = MixColor(Colors.White, tc, 0.28);
            brush.GradientStops.Add(new GradientStop(WithAlpha(glint, 96 + 142 * Math.Min(1.0, g)), 0.00));
            brush.GradientStops.Add(new GradientStop(WithAlpha(sky, 48 + 76 * Math.Min(1.0, g)), 0.28));
            brush.GradientStops.Add(new GradientStop(WithAlpha(pal.Rim, 86 + 34 * Math.Min(1.0, g)), 0.53));
            brush.GradientStops.Add(new GradientStop(WithAlpha(sky, 44 + 74 * Math.Min(1.0, g)), 0.76));
            brush.GradientStops.Add(new GradientStop(WithAlpha(tail, 84 + 122 * Math.Min(1.0, g)), 1.00));
        }
        else
        {
            // 浅色底面：左上高光提亮 + 中腰浅暗边 + 右下环境色折光，防止纯白描边在浅灰底上消失
            Color topEdge = MixColor(Colors.White, tc, 0.20);
            Color waist = MixColor(pal.Rim, Colors.Black, 0.12);
            Color caustic = MixColor(pal.Rim, tc, 0.38);
            brush.GradientStops.Add(new GradientStop(WithAlpha(topEdge, 195 + 55 * Math.Min(1.0, g)), 0.00));
            brush.GradientStops.Add(new GradientStop(WithAlpha(caustic, 118 + 52 * Math.Min(1.0, g)), 0.30));
            brush.GradientStops.Add(new GradientStop(WithAlpha(waist, 165 + 45 * Math.Min(1.0, g)), 0.54));
            brush.GradientStops.Add(new GradientStop(WithAlpha(caustic, 125 + 60 * Math.Min(1.0, g)), 0.78));
            brush.GradientStops.Add(new GradientStop(WithAlpha(topEdge, 180 + 65 * Math.Min(1.0, g)), 1.00));
        }
        brush.Freeze();
        return _glassRimBrushes[key] = brush;
    }

    /// <summary>缓存并冻结的 145° 液态玻璃折光描边画笔。</summary>
    public static Pen GlassRimPen(Palette pal, Color? tint, double gain, double thickness = 1.0, double opacity = 1.0)
    {
        double eff = pal.SquareCorners ? 0.0 : Math.Clamp(gain, 0.0, 1.2) * Math.Clamp(opacity, 0.0, 1.0);
        if (eff < 0.02)
            return PenOf(pal.Rim, thickness, (pal.IsDark ? 0.52 : 0.68) * Math.Clamp(opacity, 0.0, 1.0));

        Color tc = tint ?? pal.Accent;
        int qGain = Math.Clamp((int)Math.Round(eff * 25) * 4, 4, 120);
        double qTh = Math.Round(Math.Max(0.2, thickness) * 20) * 0.05;
        var key = (pal.IsDark, Key(pal.Rim), Key(tc), qGain, qTh);
        if (_glassRimPens.TryGetValue(key, out var pen)) return pen;
        if (_glassRimPens.Count > 128) _glassRimPens.Clear();

        pen = new Pen(GlassRimBrush(pal, tc, qGain * 0.01, 1.0), qTh)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        pen.Freeze();
        return _glassRimPens[key] = pen;
    }

    /// <summary>中央留清的 145° 玻璃表层微光泽（中心段全透明以保障文字与读数 100% 锐利可读）。</summary>
    public static LinearGradientBrush? GlassSheenBrush(Palette pal, Color? tint, double gain, double intensity = 1.0)
    {
        double eff = pal.SquareCorners ? 0.0 : Math.Clamp(gain * intensity, 0.0, 1.2);
        if (eff < 0.02) return null;

        Color tc = tint ?? pal.Accent;
        int qGain = Math.Clamp((int)Math.Round(eff * 20) * 5, 5, 120);
        var key = (pal.IsDark, Key(tc), qGain);
        if (_glassSheens.TryGetValue(key, out var sheen)) return sheen;
        if (_glassSheens.Count > 128) _glassSheens.Clear();

        double g = Math.Min(1.15, qGain * 0.01);
        Color head = pal.IsDark ? MixColor(Colors.White, tc, 0.14) : Colors.White;
        Color tail = MixColor(tc, Colors.White, pal.IsDark ? 0.35 : 0.55);
        sheen = new LinearGradientBrush { StartPoint = new Point(0.14, 0.0), EndPoint = new Point(0.86, 1.0) };
        sheen.GradientStops.Add(new GradientStop(WithAlpha(head, (pal.IsDark ? 34 : 112) * g), 0.00));
        sheen.GradientStops.Add(new GradientStop(WithAlpha(head, 0), 0.36));
        sheen.GradientStops.Add(new GradientStop(WithAlpha(tail, 0), 0.72));
        sheen.GradientStops.Add(new GradientStop(WithAlpha(tail, (pal.IsDark ? 24 : 36) * g), 1.00));
        sheen.Freeze();
        return _glassSheens[key] = sheen;
    }

    /// <summary>5×5 网格量化的触点追光径向画刷（悬停/按下微拖时跟随指针局部提亮，零堆分配）。</summary>
    public static RadialGradientBrush? GlassTouchGlow(Color tint, double lightX, double lightY, double alpha)
    {
        int qAlpha = Math.Clamp((int)Math.Round(alpha * 20) * 5, 0, 100);
        if (qAlpha < 5) return null;
        int qx = Math.Clamp((int)Math.Round(Fin(lightX) * 2.5), -3, 3);
        int qy = Math.Clamp((int)Math.Round(Fin(lightY) * 2.5), -3, 3);
        var key = (Key(tint), qx, qy, qAlpha);
        if (_glassTouchGlows.TryGetValue(key, out var glow)) return glow;
        if (_glassTouchGlows.Count > 160) _glassTouchGlows.Clear();

        Point center = new(0.5 + qx * 0.15, 0.5 + qy * 0.15);
        Color core = MixColor(Colors.White, tint, 0.22);
        byte a0 = (byte)Math.Clamp(Math.Round(96.0 * qAlpha * 0.01), 0, 140);
        glow = new RadialGradientBrush
        {
            Center = center,
            GradientOrigin = center,
            RadiusX = 0.72,
            RadiusY = 0.78,
            GradientStops =
            {
                new GradientStop(Color.FromArgb(a0, core.R, core.G, core.B), 0.0),
                new GradientStop(Color.FromArgb((byte)(a0 / 3), tint.R, tint.G, tint.B), 0.52),
                new GradientStop(Color.FromArgb(0, tint.R, tint.G, tint.B), 1.0),
            },
        };
        glow.Freeze();
        return _glassTouchGlows[key] = glow;
    }

    /// <summary>绘制完整分层液态玻璃胶囊/圆钮镜片（含柔和底影、底色、表层微光、触点追光与 145° 双峰折光描边）。</summary>
    public static void DrawGlassLens(
        DrawingContext dc,
        Rect rect,
        double cornerRadius,
        Palette pal,
        Color bodyColor,
        double bodyOpacity,
        Color? tint,
        double gain,
        double pressure = 0.0,
        double lightX = 0.0,
        double lightY = 0.0,
        double rimThickness = 1.0,
        bool drawShadow = true)
    {
        if (rect.Width <= 0.5 || rect.Height <= 0.5) return;
        double r = pal.SquareCorners ? Math.Min(3.0, Math.Min(rect.Width, rect.Height) / 2) : cornerRadius;
        Color tc = tint ?? pal.Accent;
        double effGain = pal.SquareCorners ? 0.0 : Math.Clamp(gain, 0.0, 1.2);

        if (drawShadow && !pal.SquareCorners)
        {
            double shAlpha = (pal.IsDark ? 0.22 : 0.10) + 0.08 * Math.Clamp(pressure, 0, 1);
            dc.DrawRoundedRectangle(Faint(Colors.Black, shAlpha), null,
                SafeRect(rect.X, rect.Y + 1.2 + 0.8 * Math.Clamp(pressure, 0, 1), rect.Width, rect.Height), r, r);
        }

        if (bodyOpacity > 0.005)
            dc.DrawRoundedRectangle(Faint(bodyColor, bodyOpacity), null, rect, r, r);

        if (effGain > 0.02)
        {
            var sheen = GlassSheenBrush(pal, tc, effGain, 0.85 + 0.35 * Math.Clamp(pressure, 0, 1));
            if (sheen is not null)
                dc.DrawRoundedRectangle(sheen, null, rect, r, r);

            if (pressure > 0.02)
            {
                var glow = GlassTouchGlow(tc, lightX, lightY, effGain * Math.Clamp(pressure, 0, 1));
                if (glow is not null)
                    dc.DrawRoundedRectangle(glow, null, rect, r, r);
            }
        }

        var rimPen = GlassRimPen(pal, tc, effGain * (1.0 + 0.28 * Math.Clamp(pressure, 0, 1)), rimThickness);
        dc.DrawRoundedRectangle(null, rimPen, rect, r, r);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi,
        uint cbFileInfo, uint uFlags);

    private const uint SHGFI_ICON = 0x100, SHGFI_SMALLICON = 0x1;
}

/// <summary>共享 Per-Monitor DPI 缓存基类，避免各高频自绘控件重复维护 VisualTreeHelper.GetDpi 与 OnDpiChanged。</summary>
public abstract class DpiAwareElement : FrameworkElement
{
    private double _cachedPpd;

    protected double Ppd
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
}
