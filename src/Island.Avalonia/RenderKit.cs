using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Island.App.Animation;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.Avalonia;

/// <summary>
/// Avalonia 版渲染助手（与 Windows 版 RenderKit 同源）：文本/画刷/画笔按内容缓存，
/// 270° 开口表盘、Catmull-Rom 平滑走势、70/90 分级配色。
/// </summary>
internal static class RenderKit
{
    public const double WarnPct = 70, CritPct = 90;

    public static Color LevelColor(double pct, Color normal, Palette pal)
        => pct >= CritPct ? pal.Up : pct >= WarnPct ? pal.Warning : normal;

    // ---- 资源缓存：全部用 Immutable 类型 ----
    // Avalonia 的 RenderDataDrawingContext.AddResource 对 IImmutableBrush/ImmutablePen 直接 return，
    // 对可变对象走 AddRefOnCompositor（每帧每个绘制节点都做引用计数+资源登记）。改不可变后这段开销归零。
    // 缓存不再"满了整表 Clear"（那会造成偶发集中重建卡一下）：读数文本的键空间有限（值 0~100 × 几种字号），
    // 让它自然涨到几千条也才几 MB；真要上限就 LRU 式淘汰最旧的一批。
    private static readonly Dictionary<uint, ImmutableSolidColorBrush> _brushes = new();
    private static readonly Dictionary<(uint Color, int OpacityPct), ImmutableSolidColorBrush> _faints = new();
    private static readonly Dictionary<(uint Color, int OpacityPct, double Thickness), ImmutablePen> _pens = new();
    private static readonly Dictionary<(string Text, double Size, bool Strong, uint Color), FormattedText> _texts = new();
    private static readonly Dictionary<(string Text, double Size, bool Strong, uint Color, int Width), FormattedText> _trimmed = new();
    private static readonly Dictionary<(string Text, double Size, bool Strong, uint Color, int Width), FormattedText> _monoTrimmed = new();
    private static readonly Dictionary<(bool IsDark, uint Rim, uint Tint, int GainPct, double Thickness), ImmutablePen> _glassRimPens = new();
    private static readonly Dictionary<(bool IsDark, uint Tint, int GainPct), ImmutableLinearGradientBrush> _glassSheens = new();
    private const int CacheSoftLimit = 4096;

    private static uint Key(Color c)
    {
        byte a = c.A >= 252 ? (byte)255 : (byte)(c.A & 0xF8);
        return (uint)((a << 24) | (c.R << 16) | (c.G << 8) | c.B);
    }

    private static void Trim<TKey, TValue>(Dictionary<TKey, TValue> d) where TKey : notnull where TValue : class
    {
        if (d.Count < CacheSoftLimit) return;
        // 淘汰插入顺序最旧的 1/4（Dictionary 在无删除时保持插入序，这里是近似 LRU）
        int n = d.Count / 4; var keys = new List<TKey>(n);
        foreach (var k in d.Keys) { keys.Add(k); if (keys.Count >= n) break; }
        foreach (var k in keys) d.Remove(k);
    }

    public static ImmutableSolidColorBrush BrushOf(Color c)
    {
        byte a = c.A >= 252 ? (byte)255 : (byte)(c.A & 0xF8);
        uint k = (uint)((a << 24) | (c.R << 16) | (c.G << 8) | c.B);
        if (_brushes.TryGetValue(k, out var b)) return b;
        Trim(_brushes);
        return _brushes[k] = new ImmutableSolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B), 1.0, null);
    }

    public static ImmutableSolidColorBrush Faint(Color c, double opacity)
    {
        int qPct = Math.Clamp((int)Math.Round(opacity * 50) * 2, 0, 100);
        var k = (Key(c), qPct);
        if (_faints.TryGetValue(k, out var b)) return b;
        Trim(_faints);
        return _faints[k] = new ImmutableSolidColorBrush(c, qPct * 0.01, null);
    }

    public static ImmutablePen PenOf(Color c, double thickness, double opacity = 1)
    {
        int qPct = Math.Clamp((int)Math.Round(opacity * 50) * 2, 0, 100);
        double qTh = Math.Round(thickness * 20) * 0.05;
        var k = (Key(c), qPct, qTh);
        if (_pens.TryGetValue(k, out var p)) return p;
        Trim(_pens);
        // ImmutablePen：LineCap 固定 Round（全项目统一）；签名 (brush, thickness, dashStyle, lineCap, lineJoin, miterLimit)
        p = new ImmutablePen(Faint(c, qPct * 0.01), qTh, null, PenLineCap.Round, PenLineJoin.Round);
        return _pens[k] = p;
    }

    private static readonly Typeface _regular = new("Segoe UI, PingFang SC, PingFang TC, Hiragino Sans, Helvetica Neue, sans-serif");
    private static readonly Typeface _strong = new("Segoe UI, PingFang SC, PingFang TC, Hiragino Sans, Helvetica Neue, sans-serif",
        FontStyle.Normal, FontWeight.SemiBold);
    // 等宽字体：代码条目用（BrimDeck 剪贴板同款）。macOS 首选 Menlo，
    // 第二个 SF Mono，Windows 侧回落 Consolas —— 三平台都能拿到等宽字形。
    private static readonly Typeface _mono = new("Menlo, SF Mono, Consolas, Monaco, monospace");
    private static readonly Typeface _monoStrong = new("Menlo, SF Mono, Consolas, Monaco, monospace",
        FontStyle.Normal, FontWeight.SemiBold);
    private static int _lastI18nVer = -1;

    private static void SyncLanguageCache()
    {
        int v = Island.Core.Monitoring.I18n.Version;
        if (v == _lastI18nVer) return;
        _lastI18nVer = v;
        _texts.Clear();
        _trimmed.Clear();
    }

    public static FormattedText Text(string s, double size, Color color, bool strong = false)
    {
        SyncLanguageCache();
        s = Island.Core.Monitoring.I18n.T(s);
        var k = (s, size, strong, Key(color));
        if (_texts.TryGetValue(k, out var t)) return t;
        Trim(_texts);
        t = new FormattedText(s,
            System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            strong ? _strong : _regular, size, BrushOf(color));
        return _texts[k] = t;
    }

    /// <summary>裁剪文本也走缓存：键带宽度，安全翻译界面文案且不改动用户剪贴板/歌名内容。</summary>
    public static FormattedText Trimmed(string s, double size, Color color, double width, bool strong)
    {
        SyncLanguageCache();
        s = Island.Core.Monitoring.I18n.TryUi(s);
        var k = (s, size, strong, Key(color), (int)Math.Round(width));
        if (_trimmed.TryGetValue(k, out var t)) return t;
        Trim(_trimmed);
        t = new FormattedText(s, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            strong ? _strong : _regular, size, BrushOf(color))
        { MaxTextWidth = Math.Max(1, width), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
        return _trimmed[k] = t;
    }

    /// <summary>等宽 + 单行裁剪（代码条目在窄带里的显示）。</summary>
    public static FormattedText MonoTrimmed(string s, double size, Color color, double width, bool strong)
    {
        var k = (s, size, strong, Key(color), (int)Math.Round(width));
        if (_monoTrimmed.TryGetValue(k, out var t)) return t;
        Trim(_monoTrimmed);
        t = new FormattedText(s, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            strong ? _monoStrong : _mono, size, BrushOf(color))
        { MaxTextWidth = Math.Max(1, width), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
        return _monoTrimmed[k] = t;
    }

    // ---- 位图缓存：应用图标（PNG 字节 → Avalonia Bitmap）----
    // 快路径按 byte[] 引用直查（ConditionalWeakTable），O(1) 零哈希零分配；
    // 仅在首次遇到新数组时回退 SHA-256 去重解码。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], Bitmap> _bitmapByRef = new();
    private static readonly Dictionary<string, Bitmap> _bitmaps = new();
    private static readonly object _bitmapGate = new();

    /// <summary>
    /// 把 PNG 字节解码成可绘制的 Bitmap（带缓存）。同一份字节只解码一次。
    /// 解码失败返回 null（调用方显示首字母兜底）。
    /// </summary>
    public static Bitmap? Bitmap(byte[]? png)
    {
        if (png is null || png.Length == 0) return null;
        if (_bitmapByRef.TryGetValue(png, out var fastHit)) return fastHit;
        string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png));
        lock (_bitmapGate)
        {
            if (_bitmaps.TryGetValue(key, out var hit))
            {
                _bitmapByRef.AddOrUpdate(png, hit);
                return hit;
            }
            try
            {
                using var ms = new MemoryStream(png);
                var bmp = new Bitmap(ms);
                if (_bitmaps.Count >= 256)
                {
                    // 先清空引用快查弱表再 Dispose 被淘汰位图，防止 AppIconCache 长生命周期 byte[] 命中已释放的 Bitmap 抛 ObjectDisposedException
                    _bitmapByRef.Clear();
                    foreach (var oldKey in _bitmaps.Keys.Take(64).ToList())
                    {
                        if (_bitmaps.Remove(oldKey, out var oldBmp))
                        {
                            try { oldBmp.Dispose(); } catch { }
                        }
                    }
                }
                _bitmaps[key] = bmp;
                _bitmapByRef.AddOrUpdate(png, bmp);
                return bmp;
            }
            catch { return null; }
        }
    }

    public static void DisposeBitmaps()
    {
        lock (_bitmapGate)
        {
            _bitmapByRef.Clear();
            foreach (var bmp in _bitmaps.Values)
            {
                try { bmp.Dispose(); } catch { }
            }
            _bitmaps.Clear();
        }
    }

    /// <summary>在矩形内等比缩放绘制位图（居中）。</summary>
    public static void DrawBitmap(DrawingContext dc, Bitmap bmp, Rect box)
    {
        if (bmp.PixelSize.Width <= 0 || bmp.PixelSize.Height <= 0) return;
        double sx = box.Width / bmp.PixelSize.Width, sy = box.Height / bmp.PixelSize.Height;
        double s = Math.Min(sx, sy);
        double w = bmp.PixelSize.Width * s, h = bmp.PixelSize.Height * s;
        // ⚠ 矩阵顺序：Avalonia 行向量约定下 A*B = 先 A 后 B。
        //   写成 Translation * Scale 会把平移量也缩放（图标被拉到左上方，几乎看不见）——
        //   和 DrawIcon 之前那个坑同源。正确：Scale * Translation = 先缩放再平移到位。
        using (dc.PushTransform(Matrix.CreateScale(s, s) * Matrix.CreateTranslation(box.X + (box.Width - w) / 2, box.Y + (box.Height - h) / 2)))
            dc.DrawImage(bmp, new Rect(0, 0, bmp.PixelSize.Width, bmp.PixelSize.Height));
    }

    public static void Baseline(DrawingContext dc, FormattedText t, double x, double baseline)
        => dc.DrawText(t, new Point(x, baseline - t.Baseline));

    // 缓存以原点为圆心的 360° 进度弧几何（按量化百分比 + 半径 0.1px 桶），消除 120Hz 动画每帧 StreamGeometry 分配
    private static readonly Dictionary<(int pct, int r10), StreamGeometry> _ringArcs = new();

    /// <summary>
    /// 360° 圆环（对齐 BrimDeck 收起态的"环包图标"）：底环 + 按占比的彩色弧，开口从正上方顺时针。
    /// 和 <see cref="Dial"/>（270° 表盘 + 字母）不同，这个环里放图标、环外放数字。
    /// </summary>
    public static void Ring(DrawingContext dc, Point center, double diameter, double thickness,
        double share, Color track, Color arc)
    {
        double radius = diameter / 2 - thickness / 2;
        if (radius <= 0.5) return;
        // 底环：整圈
        dc.DrawEllipse(null, PenOf(track, thickness, 0.9), center, radius, radius);
        double f = double.IsNaN(share) ? 0 : Math.Clamp(share, 0, 1);
        if (f > 0.004)
        {
            int pct = Math.Clamp((int)Math.Round(f * 200), 1, 200);
            int r10 = (int)Math.Round(radius * 10);
            var key = (pct, r10);
            if (!_ringArcs.TryGetValue(key, out var geo))
            {
                if (_ringArcs.Count >= 512) _ringArcs.Clear();
                geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    double r = r10 / 10.0;
                    Point At(double a) => new(r * Math.Sin(a), -r * Math.Cos(a));
                    double sweep = (pct / 200.0) * 2 * Math.PI;
                    if (sweep <= Math.PI)
                    {
                        ctx.BeginFigure(At(0), false);
                        ctx.ArcTo(At(sweep), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    }
                    else
                    {
                        ctx.BeginFigure(At(0), false);
                        ctx.ArcTo(At(Math.PI), new Size(r, r), 0, false, SweepDirection.Clockwise);
                        ctx.ArcTo(At(sweep), new Size(r, r), 0, sweep - Math.PI > Math.PI, SweepDirection.Clockwise);
                    }
                    ctx.EndFigure(false);
                }
                _ringArcs[key] = geo;
            }
            using (dc.PushTransform(Matrix.CreateTranslation(center.X, center.Y)))
                dc.DrawGeometry(null, PenOf(arc, thickness), geo);
        }
    }

    private static readonly Dictionary<(int W4, int H4, int Count, ulong Hash), (StreamGeometry Fill, StreamGeometry Line)> _sparklines = new();

    /// <summary>
    /// 历史曲线：把 <paramref name="values"/>（已归一 0..1）画成一条折线，下方到基线之间填充半透明的同色。
    /// 按量化尺寸与采样点指纹缓存几何，数据未变时每帧零 StreamGeometry 分配。
    /// </summary>
    public static void Sparkline(DrawingContext dc, Rect box, ReadOnlySpan<double> values, int count, Color color)
    {
        if (count < 2 || box.Width < 4 || box.Height < 2) return;
        int w4 = Math.Max(4, (int)Math.Round(box.Width * 4));
        int h4 = Math.Max(2, (int)Math.Round(box.Height * 4));
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < count; i++)
        {
            double v = double.IsFinite(values[i]) ? Math.Clamp(values[i], 0, 1) : 0;
            h ^= (byte)Math.Round(v * 255.0);
            h *= 1099511628211UL;
        }
        var key = (w4, h4, count, h);
        if (!_sparklines.TryGetValue(key, out var pair))
        {
            if (_sparklines.Count >= 64) _sparklines.Clear();
            double bw = w4 * 0.25, bh = h4 * 0.25;
            double dx = bw / (count - 1);
            double y0 = bh - (double.IsFinite(values[0]) ? Math.Clamp(values[0], 0, 1) : 0) * bh;

            var fill = new StreamGeometry();
            using (var ctx = fill.Open())
            {
                ctx.BeginFigure(new Point(0, y0), true);
                for (int i = 1; i < count; i++)
                {
                    double v = double.IsFinite(values[i]) ? Math.Clamp(values[i], 0, 1) : 0;
                    ctx.LineTo(new Point(i * dx, bh - v * bh));
                }
                ctx.LineTo(new Point(bw, bh));
                ctx.LineTo(new Point(0, bh));
                ctx.EndFigure(true);
            }

            var line = new StreamGeometry();
            using (var ctx = line.Open())
            {
                ctx.BeginFigure(new Point(0, y0), false);
                for (int i = 1; i < count; i++)
                {
                    double v = double.IsFinite(values[i]) ? Math.Clamp(values[i], 0, 1) : 0;
                    ctx.LineTo(new Point(i * dx, bh - v * bh));
                }
                ctx.EndFigure(false);
            }

            pair = (fill, line);
            _sparklines[key] = pair;
        }

        using (dc.PushTransform(Matrix.CreateTranslation(box.X, box.Y)))
        {
            dc.DrawGeometry(Faint(color, 0.16), null, pair.Fill);
            dc.DrawGeometry(null, PenOf(color, 1.4), pair.Line);
        }
    }

    /// <summary>
    /// 渐变频谱柱（对齐 BrimDeck 收起形态里的柱状图）：一排竖条，高度按 values，
    /// 颜色从左到右由蓝渐变到青。
    /// </summary>
    public static void Spectrum(DrawingContext dc, Rect box, ReadOnlySpan<double> values, int count,
        Color from, Color to)
    {
        if (count < 2 || box.Width < 4 || box.Height < 2) return;
        // 柱子要够宽，低值时也看得见（之前 1.6px 宽 + 最小 2px 高，
        // 在 CPU 长期低位时看起来像一串虚线而不是柱状图）。
        double bw = Math.Max(2.4, Math.Min(4.0, box.Width / count * 0.7));
        double gap = count > 1 ? Math.Max(0, (box.Width - bw * count) / (count - 1)) : 0;
        for (int i = 0; i < count; i++)
        {
            double v = Math.Clamp(values[i], 0, 1);
            double h = Math.Max(3, v * box.Height);   // 最小 3px，保证低值时也看得见
            double x = box.X + i * (bw + gap);
            double t = count > 1 ? (double)i / (count - 1) : 0;
            var c = Color.FromRgb(
                (byte)(from.R + (to.R - from.R) * t),
                (byte)(from.G + (to.G - from.G) * t),
                (byte)(from.B + (to.B - from.B) * t));
            dc.DrawRectangle(BrushOf(c), null, new RoundedRect(new Rect(x, box.Bottom - h, bw, h), 1));
        }
    }

    public static RgbaColor ToRgba(Color c) => new(c.A, c.R, c.G, c.B);
    public static Color ToAv(RgbaColor c) => Color.FromArgb(c.A, c.R, c.G, c.B);

    public static Color MixColor(Color a, Color b, double t)
        => ToAv(ColorMath.MixColor(ToRgba(a), ToRgba(b), t));

    public static Color WithAlpha(Color c, double alpha)
        => ToAv(ColorMath.WithAlpha(ToRgba(c), alpha));

    public static Color Readable(Color c, Palette pal, double minContrast = 3.0)
        => ToAv(ColorMath.Readable(ToRgba(c), ToRgba(pal.Surface), pal.IsDark, minContrast));

    /// <summary>145° 斜向五段双峰液态玻璃折光不可变画笔（与 Windows 版同源，参考 Qyin Liquid Glass 2.0 layered, MIT）。</summary>
    public static ImmutablePen GlassRimPen(Palette pal, Color? tint, double gain, double thickness = 1.0, double opacity = 1.0)
    {
        double eff = pal.SquareCorners ? 0.0 : Math.Clamp(gain, 0.0, 1.2) * Math.Clamp(opacity, 0.0, 1.0);
        if (eff < 0.02)
            return PenOf(pal.Rim, thickness, (pal.IsDark ? 0.48 : 0.65) * Math.Clamp(opacity, 0.0, 1.0));

        Color tc = tint ?? pal.Accent;
        int qGain = Math.Clamp((int)Math.Round(eff * 25) * 4, 4, 120);
        double qTh = Math.Round(Math.Max(0.2, thickness) * 20) * 0.05;
        var key = (pal.IsDark, Key(pal.Rim), Key(tc), qGain, qTh);
        if (_glassRimPens.TryGetValue(key, out var cached)) return cached;
        Trim(_glassRimPens);

        double g = Math.Min(1.0, qGain * 0.01);
        IReadOnlyList<ImmutableGradientStop> stops;
        if (pal.IsDark)
        {
            Color glint = MixColor(Colors.White, tc, 0.16);
            Color sky = MixColor(Colors.White, tc, 0.42);
            Color tail = MixColor(Colors.White, tc, 0.28);
            stops = new[]
            {
                new ImmutableGradientStop(0.00, WithAlpha(glint, 96 + 142 * g)),
                new ImmutableGradientStop(0.28, WithAlpha(sky, 48 + 76 * g)),
                new ImmutableGradientStop(0.53, WithAlpha(pal.Rim, 86 + 34 * g)),
                new ImmutableGradientStop(0.76, WithAlpha(sky, 44 + 74 * g)),
                new ImmutableGradientStop(1.00, WithAlpha(tail, 84 + 122 * g)),
            };
        }
        else
        {
            Color topEdge = MixColor(Colors.White, tc, 0.20);
            Color waist = MixColor(pal.Rim, Colors.Black, 0.12);
            Color caustic = MixColor(pal.Rim, tc, 0.38);
            stops = new[]
            {
                new ImmutableGradientStop(0.00, WithAlpha(topEdge, 195 + 55 * g)),
                new ImmutableGradientStop(0.30, WithAlpha(caustic, 118 + 52 * g)),
                new ImmutableGradientStop(0.54, WithAlpha(waist, 165 + 45 * g)),
                new ImmutableGradientStop(0.78, WithAlpha(caustic, 125 + 60 * g)),
                new ImmutableGradientStop(1.00, WithAlpha(topEdge, 180 + 65 * g)),
            };
        }
        var brush = new ImmutableLinearGradientBrush(
            stops,
            opacity: 1.0,
            transform: null,
            transformOrigin: null,
            spreadMethod: GradientSpreadMethod.Pad,
            startPoint: new RelativePoint(0.10, 0.03, RelativeUnit.Relative),
            endPoint: new RelativePoint(0.90, 0.97, RelativeUnit.Relative));
        var pen = new ImmutablePen(brush, qTh, null, PenLineCap.Round, PenLineJoin.Round);
        return _glassRimPens[key] = pen;
    }

    /// <summary>中央留清的 145° 玻璃表层不可变微光泽画刷。</summary>
    public static ImmutableLinearGradientBrush? GlassSheenBrush(Palette pal, Color? tint, double gain, double intensity = 1.0)
    {
        double eff = pal.SquareCorners ? 0.0 : Math.Clamp(gain * intensity, 0.0, 1.2);
        if (eff < 0.02) return null;

        Color tc = tint ?? pal.Accent;
        int qGain = Math.Clamp((int)Math.Round(eff * 20) * 5, 5, 120);
        var key = (pal.IsDark, Key(tc), qGain);
        if (_glassSheens.TryGetValue(key, out var sheen)) return sheen;
        Trim(_glassSheens);

        double g = Math.Min(1.15, qGain * 0.01);
        Color head = pal.IsDark ? MixColor(Colors.White, tc, 0.14) : Colors.White;
        Color tail = MixColor(tc, Colors.White, pal.IsDark ? 0.35 : 0.55);
        var stops = new[]
        {
            new ImmutableGradientStop(0.00, WithAlpha(head, (pal.IsDark ? 34 : 112) * g)),
            new ImmutableGradientStop(0.36, WithAlpha(head, 0)),
            new ImmutableGradientStop(0.72, WithAlpha(tail, 0)),
            new ImmutableGradientStop(1.00, WithAlpha(tail, (pal.IsDark ? 24 : 36) * g)),
        };
        sheen = new ImmutableLinearGradientBrush(
            stops,
            opacity: 1.0,
            transform: null,
            transformOrigin: null,
            spreadMethod: GradientSpreadMethod.Pad,
            startPoint: new RelativePoint(0.14, 0.0, RelativeUnit.Relative),
            endPoint: new RelativePoint(0.86, 1.0, RelativeUnit.Relative));
        return _glassSheens[key] = sheen;
    }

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
        double rimThickness = 1.0)
    {
        if (rect.Width <= 0.5 || rect.Height <= 0.5) return;
        double r = pal.SquareCorners ? Math.Min(3.0, Math.Min(rect.Width, rect.Height) / 2) : cornerRadius;
        var rr = new RoundedRect(rect, r);
        Color tc = tint ?? pal.Accent;
        double effGain = pal.SquareCorners ? 0.0 : Math.Clamp(gain, 0.0, 1.2);

        if (bodyOpacity > 0.005)
            dc.DrawRectangle(Faint(bodyColor, bodyOpacity), null, rr);

        if (effGain > 0.02)
        {
            var sheen = GlassSheenBrush(pal, tc, effGain, 0.85 + 0.35 * Math.Clamp(pressure, 0, 1));
            if (sheen is not null)
                dc.DrawRectangle(sheen, null, rr);
        }

        dc.DrawRectangle(null, GlassRimPen(pal, tc, effGain * (1.0 + 0.28 * Math.Clamp(pressure, 0, 1)), rimThickness), rr);
    }
}
