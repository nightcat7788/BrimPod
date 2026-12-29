using System;
using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Island.App.Animation;
using Island.App.Services;
using Island.App.Themes;

namespace Island.App.Controls;

/// <summary>
/// 展开面板「媒体播放」页（Studio 卡片式播放器）：
/// 左侧圆角专辑封面（无封面时自绘高质感黑胶唱片 + 右下播放状态微标）+ 封面主色柔光底晕；
/// 右侧顶部来源胶囊 + 歌名/歌手 + 独立同步歌词微卡片 + 全宽 20 段律动频谱 + 可拖动时间轴 + 居中播控圆钮。
/// </summary>
public sealed class MediaPage : DpiAwareElement
{
    public MediaSnapshot? Media { get; set; }
    public Palette? Palette { get; set; }
    private string _glassReflection = LiquidGlassStyle.Soft;
    public string GlassReflection
    {
        get => _glassReflection;
        set
        {
            string norm = LiquidGlassStyle.Normalize(value);
            if (_glassReflection == norm) return;
            _glassReflection = norm;
            InvalidateVisual();
        }
    }

    public Action? OnPrev;
    public Action? OnPlayPause;
    public Action? OnNext;
    public Action<double>? OnSeek;

    private readonly double[] _bars = new double[16];
    public void SetAudioBars(ReadOnlySpan<double> src)
    {
        int n = Math.Min(_bars.Length, src.Length);
        for (int i = 0; i < n; i++) _bars[i] = src[i];
    }

    private Rect _prevRect, _playRect, _nextRect, _seekRect;
    private int _hoverBtn = -1; // 0=prev, 1=play, 2=next
    private int _activeBtn = -1;
    private Point _btnDownPos;
    private long _btnDownTick;
    private bool _btnDragged;
    private int _hoverLightQx, _hoverLightQy;
    private readonly GlassPress[] _btnPress = { new(), new(), new() };

    private bool _hoverSeek;
    private bool _draggingSeek;
    private double _dragSeekSec;
    private double _lastSeekPointerX;
    private readonly Spring _seekLensSpring = new(0, 26 * 26, 0.80, 0.004);
    private readonly Spring _seekStretchSpring = new(0, 45 * 45, 0.88, 0.004);
    private readonly DispatcherTimer _glassAnimTimer;
    private long _lastGlassTickMs;

    private Rect _cachedCoverRect;
    private RectangleGeometry? _cachedCoverClip;

    private static readonly ConcurrentDictionary<(Color, bool), RadialGradientBrush> _ambientCache = new();
    private static readonly string[] EmptyPlatforms = { "网易云音乐", "QQ 音乐", "Spotify", "浏览器媒体" };

    private static RadialGradientBrush AmbientAura(Color accent, bool isDark)
    {
        var qAccent = Color.FromRgb((byte)(accent.R & 0xF8), (byte)(accent.G & 0xF8), (byte)(accent.B & 0xF8));
        if (_ambientCache.Count > 64) _ambientCache.Clear();
        return _ambientCache.GetOrAdd((qAccent, isDark), static k =>
        {
            var (c, dark) = k;
            byte a0 = (byte)(dark ? 42 : 28);
            byte a1 = (byte)(dark ? 12 : 8);
            var b = new RadialGradientBrush
            {
                Center = new Point(0.22, 0.5),
                GradientOrigin = new Point(0.22, 0.5),
                RadiusX = 0.52,
                RadiusY = 0.78,
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(a0, c.R, c.G, c.B), 0.0),
                    new GradientStop(Color.FromArgb(a1, c.R, c.G, c.B), 0.58),
                    new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0),
                },
            };
            b.Freeze();
            return b;
        });
    }

    /// <summary>浅色底面下自动压深偏亮的主色，保证文字与频谱清晰可读。</summary>
    private static Color ReadableAccent(Color c, Palette pal)
    {
        if (pal.IsDark) return c;
        double lum = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
        if (lum <= 145) return c;
        double k = 140.0 / Math.Max(1, lum);
        return Color.FromRgb(
            (byte)Math.Clamp(c.R * k, 0, 255),
            (byte)Math.Clamp(c.G * k, 0, 255),
            (byte)Math.Clamp(c.B * k, 0, 255));
    }

    public MediaPage()
    {
        Cursor = Cursors.Arrow;
        _glassAnimTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _glassAnimTimer.Tick += OnGlassAnimTick;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible && _glassAnimTimer.IsEnabled)
            {
                _glassAnimTimer.Stop();
                for (int i = 0; i < _btnPress.Length; i++) _btnPress[i].Reset();
                _seekLensSpring.Snap(0);
                _seekStretchSpring.Snap(0);
                _activeBtn = -1;
            }
        };
    }

    private bool IsReducedGlass => _glassReflection == LiquidGlassStyle.Off || (Palette?.SquareCorners ?? false);

    private void WakeGlassAnim()
    {
        if (_glassAnimTimer.IsEnabled) return;
        _lastGlassTickMs = Environment.TickCount64;
        _glassAnimTimer.Start();
    }

    private void OnGlassAnimTick(object? sender, EventArgs e)
    {
        long now = Environment.TickCount64;
        double dt = Math.Clamp((now - _lastGlassTickMs) * 0.001, 1.0 / 240.0, 0.05);
        _lastGlassTickMs = now;
        bool reduced = IsReducedGlass;

        if (_draggingSeek)
            _seekStretchSpring.To(_seekStretchSpring.Target * 0.80, 45 * 45, 0.88);

        bool moving = _activeBtn >= 0 || _draggingSeek;
        for (int i = 0; i < _btnPress.Length; i++)
        {
            if (!_btnPress[i].AtRest || _activeBtn == i)
            {
                _btnPress[i].Step(dt, reduced);
                moving = moving || !_btnPress[i].AtRest;
            }
        }
        if (!_seekLensSpring.AtRest)
        {
            _seekLensSpring.Step(dt);
            moving = moving || !_seekLensSpring.AtRest;
        }
        if (!_seekStretchSpring.AtRest)
        {
            _seekStretchSpring.Step(dt);
            moving = moving || !_seekStretchSpring.AtRest;
        }

        InvalidateVisual();
        if (!moving)
            _glassAnimTimer.Stop();
    }

    private Rect ButtonRectOf(int idx) => idx switch { 0 => _prevRect, 1 => _playRect, 2 => _nextRect, _ => default };

    private bool UpdateHoverLight(Point p, int btnIdx)
    {
        var r = ButtonRectOf(btnIdx);
        if (r.Width <= 1 || r.Height <= 1) return false;
        double lx = Math.Clamp((p.X - (r.X + r.Width * 0.5)) / (r.Width * 0.5), -1.0, 1.0);
        double ly = Math.Clamp((p.Y - (r.Y + r.Height * 0.5)) / (r.Height * 0.5), -1.0, 1.0);
        int qx = Math.Clamp((int)Math.Round(lx * 2.5), -3, 3);
        int qy = Math.Clamp((int)Math.Round(ly * 2.5), -3, 3);
        if (qx == _hoverLightQx && qy == _hoverLightQy) return false;
        _hoverLightQx = qx;
        _hoverLightQy = qy;
        return true;
    }

    private Rect SeekHitBox() => _seekRect.Width > 10
        ? new Rect(_seekRect.X - 4, _seekRect.Y - 8, _seekRect.Width + 8, _seekRect.Height + 16)
        : default;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        if (_activeBtn >= 0)
        {
            double dx = p.X - _btnDownPos.X;
            double dy = p.Y - _btnDownPos.Y;
            if (dx * dx + dy * dy >= 16.0) _btnDragged = true;
            _btnPress[_activeBtn].Move(dx, dy, _activeBtn == 1 ? 44.0 : 36.0, IsReducedGlass);
            UpdateHoverLight(p, _activeBtn);
            WakeGlassAnim();
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (_draggingSeek && Media is { DurationSec: > 0.5 } ms && _seekRect.Width > 10)
        {
            double frac = Math.Clamp((p.X - _seekRect.X) / _seekRect.Width, 0, 1);
            _dragSeekSec = frac * ms.DurationSec;
            double stretch = Math.Clamp(Math.Abs(p.X - _lastSeekPointerX) / 11.0, 0.0, 1.0);
            _lastSeekPointerX = p.X;
            if (!IsReducedGlass)
            {
                _seekStretchSpring.To(stretch, 55 * 55, 0.90);
                WakeGlassAnim();
            }
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        int hit = _prevRect.Contains(p) ? 0 : _playRect.Contains(p) ? 1 : _nextRect.Contains(p) ? 2 : -1;
        bool onSeek = SeekHitBox().Contains(p);
        bool lightChanged = hit >= 0 && !IsReducedGlass && UpdateHoverLight(p, hit);
        if (hit != _hoverBtn || onSeek != _hoverSeek || lightChanged)
        {
            _hoverBtn = hit;
            if (onSeek != _hoverSeek)
            {
                _hoverSeek = onSeek;
                if (IsReducedGlass) _seekLensSpring.Snap(onSeek ? 1.0 : 0.0);
                else { _seekLensSpring.To(onSeek ? 1.0 : 0.0, 26 * 26, 0.80); WakeGlassAnim(); }
            }
            Cursor = (hit >= 0 || onSeek) ? Cursors.Hand : Cursors.Arrow;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_activeBtn < 0 && !_draggingSeek && (_hoverBtn != -1 || _hoverSeek))
        {
            _hoverBtn = -1;
            _hoverSeek = false;
            if (IsReducedGlass) _seekLensSpring.Snap(0.0);
            else { _seekLensSpring.To(0.0, 24 * 24, 0.78); WakeGlassAnim(); }
            Cursor = Cursors.Arrow;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var p = e.GetPosition(this);
        if (Media is { DurationSec: > 0.5 } ms && SeekHitBox().Contains(p))
        {
            _draggingSeek = true;
            _lastSeekPointerX = p.X;
            CaptureMouse();
            double frac = Math.Clamp((p.X - _seekRect.X) / _seekRect.Width, 0, 1);
            _dragSeekSec = frac * ms.DurationSec;
            if (IsReducedGlass) _seekLensSpring.Snap(1.0);
            else { _seekLensSpring.To(1.0, 28 * 28, 0.78); WakeGlassAnim(); }
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        int hit = _prevRect.Contains(p) ? 0 : _playRect.Contains(p) ? 1 : _nextRect.Contains(p) ? 2 : -1;
        if (hit >= 0)
        {
            _activeBtn = hit;
            _hoverBtn = hit;
            _btnDownPos = p;
            _btnDownTick = Environment.TickCount64;
            _btnDragged = false;
            UpdateHoverLight(p, hit);
            _btnPress[hit].Touch(IsReducedGlass);
            CaptureMouse();
            WakeGlassAnim();
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var p = e.GetPosition(this);
        if (_activeBtn >= 0)
        {
            int btn = _activeBtn;
            _activeBtn = -1;
            ReleaseMouseCapture();
            bool quickTap = !_btnDragged && (Environment.TickCount64 - _btnDownTick) < 250;
            _btnPress[btn].Lift(quickTap, IsReducedGlass);
            WakeGlassAnim();

            // 按住微拖超出 22px 安全边界后松手可取消触发（对齐 Qyin Liquid Glass 手势规范）
            var cancelZone = ButtonRectOf(btn);
            cancelZone.Inflate(22, 22);
            if (cancelZone.Contains(p))
            {
                if (btn == 0) OnPrev?.Invoke();
                else if (btn == 1) OnPlayPause?.Invoke();
                else if (btn == 2) OnNext?.Invoke();
            }
            _hoverBtn = _prevRect.Contains(p) ? 0 : _playRect.Contains(p) ? 1 : _nextRect.Contains(p) ? 2 : -1;
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (_draggingSeek)
        {
            _draggingSeek = false;
            ReleaseMouseCapture();
            bool stillOver = SeekHitBox().Contains(p);
            _hoverSeek = stillOver;
            if (IsReducedGlass) { _seekLensSpring.Snap(stillOver ? 1.0 : 0.0); _seekStretchSpring.Snap(0); }
            else
            {
                _seekLensSpring.To(stillOver ? 1.0 : 0.0, 24 * 24, 0.78);
                _seekStretchSpring.To(0.0, 28 * 28, 0.82);
                WakeGlassAnim();
            }
            if (Media is { DurationSec: > 0.5 } ms && _seekRect.Width > 10)
            {
                double frac = Math.Clamp((p.X - _seekRect.X) / _seekRect.Width, 0, 1);
                OnSeek?.Invoke(frac * ms.DurationSec);
            }
            InvalidateVisual();
            e.Handled = true;
            return;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var pal = Palette ?? Palette.Dark;
        double W = ActualWidth, H = ActualHeight;
        if (W < 120 || H < 100) return;
        double ppd = Ppd;

        // 透明底保障鼠标移动事件全区域命中
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, W, H));

        var m = Media;
        Color rawAccent = m?.AccentColor ?? pal.Accent;
        Color accent = ReadableAccent(rawAccent, pal);
        double glassGain = LiquidGlassStyle.GainOf(_glassReflection, pal.SquareCorners);

        // 外层 Studio Bento 卡片底板 + 封面主色柔光氛围晕染 + 145° 封面环境色玻璃折光描边
        var cardRect = RenderKit.SafeRect(2, 4, W - 4, H - 8);
        dc.DrawRoundedRectangle(
            RenderKit.Faint(pal.SurfaceAlt, pal.IsDark ? 0.62 : 0.82),
            RenderKit.GlassRimPen(pal, rawAccent, glassGain * 0.85, 0.9),
            cardRect, 14, 14);
        if (m is { HasMedia: true })
        {
            dc.DrawRoundedRectangle(AmbientAura(rawAccent, pal.IsDark), null, cardRect, 14, 14);
        }

        double coverSize = Math.Clamp(Math.Min(142, H - 56), 108, 142);
        double leftX = cardRect.X + 18;
        double coverY = cardRect.Y + (cardRect.Height - coverSize) / 2;
        var coverBox = RenderKit.SafeRect(leftX, coverY, coverSize, coverSize);

        // 1. 左侧专辑封面 / 高质感黑胶唱片
        dc.DrawRoundedRectangle(RenderKit.Faint(rawAccent, pal.IsDark ? 0.16 : 0.12), null,
            RenderKit.SafeRect(leftX - 3, coverY - 3, coverSize + 6, coverSize + 6), 19, 19);
        if (m?.Cover is not null)
        {
            if (_cachedCoverClip is null || _cachedCoverRect != coverBox)
            {
                _cachedCoverRect = coverBox;
                var clip = new RectangleGeometry(coverBox, 15, 15);
                clip.Freeze();
                _cachedCoverClip = clip;
            }
            dc.PushClip(_cachedCoverClip);
            dc.DrawImage(m.Cover, coverBox);
            dc.Pop();
            dc.DrawRoundedRectangle(null, RenderKit.GlassRimPen(pal, rawAccent, Math.Max(0.35, glassGain), 1.05), coverBox, 15, 15);
        }
        else
        {
            // 黑胶唱片套壳（深浅主题均保持深炭黑黑胶质感，彻底避免浅色发灰）
            Color sleeveBg = pal.IsDark ? Color.FromRgb(0x16, 0x1A, 0x24) : Color.FromRgb(0x1F, 0x26, 0x35);
            dc.DrawRoundedRectangle(RenderKit.BrushOf(sleeveBg), RenderKit.PenOf(pal.Rim, 1, 0.45), coverBox, 15, 15);
            Point discC = new(leftX + coverSize / 2, coverY + coverSize / 2);
            double discR = coverSize * 0.37;
            dc.DrawEllipse(RenderKit.BrushOf(Color.FromRgb(0x0E, 0x11, 0x18)),
                RenderKit.PenOf(Color.FromArgb(60, 255, 255, 255), 1.0), discC, discR, discR);
            dc.DrawEllipse(null, RenderKit.PenOf(Color.FromArgb(26, 255, 255, 255), 0.9), discC, discR * 0.78, discR * 0.78);
            dc.DrawEllipse(null, RenderKit.PenOf(Color.FromArgb(20, 255, 255, 255), 0.8), discC, discR * 0.56, discR * 0.56);
            dc.DrawEllipse(RenderKit.Faint(rawAccent, 0.92), null, discC, discR * 0.30, discR * 0.30);
            dc.DrawEllipse(RenderKit.BrushOf(Color.FromRgb(0x12, 0x16, 0x20)), null, discC, 4.2, 4.2);
            dc.DrawEllipse(RenderKit.Faint(Colors.White, 0.55), null, discC, 1.6, 1.6);
        }

        // 封面右下角状态微标
        if (m is { HasMedia: true })
        {
            string badgeTxt = m.IsPlaying ? "播放中" : "已暂停";
            var bFt = RenderKit.Text(badgeTxt, 8.5, Colors.White, true, ppd);
            double bw = bFt.WidthIncludingTrailingWhitespace + 16;
            double bh = 16;
            var badgeRect = RenderKit.SafeRect(coverBox.Right - bw - 6, coverBox.Bottom - bh - 6, bw, bh);
            dc.DrawRoundedRectangle(RenderKit.Faint(Colors.Black, 0.62), null, badgeRect, 8, 8);
            Color dotC = m.IsPlaying ? Color.FromRgb(0x3F, 0xC1, 0x5E) : Color.FromRgb(0x94, 0xA3, 0xB8);
            dc.DrawEllipse(RenderKit.BrushOf(dotC), null, new Point(badgeRect.X + 7, badgeRect.Y + bh / 2), 2.4, 2.4);
            dc.DrawText(bFt, new Point(badgeRect.X + 12, badgeRect.Y + (bh - bFt.Height) / 2));
        }

        // 2. 右侧信息与控制区
        double rx = leftX + coverSize + 20;
        double rw = Math.Max(140, cardRect.Right - rx - 18);

        if (m is null || !m.HasMedia)
        {
            double ey = cardRect.Y + (cardRect.Height - 96) / 2;
            var emptyTitle = RenderKit.Text("暂无正在播放的媒体", 15.5, pal.Text, true, ppd);
            dc.DrawText(emptyTitle, new Point(rx, ey));
            ey += emptyTitle.Height + 6;

            var emptySub = RenderKit.Trimmed("播放音乐或视频时将自动提取封面主色与实时音频律动", 11, pal.TextDim, rw, false, ppd);
            dc.DrawText(emptySub, new Point(rx, ey));
            ey += emptySub.Height + 14;

            // 支持的播放器小徽章行
            double px = rx;
            foreach (string appName in EmptyPlatforms)
            {
                var pt = RenderKit.Text(appName, 9.5, pal.TextTertiary, false, ppd);
                double pw = pt.WidthIncludingTrailingWhitespace + 14;
                if (px + pw > rx + rw) break;
                var pr = RenderKit.SafeRect(px, ey, pw, 20);
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.65 : 0.9),
                    RenderKit.PenOf(pal.Track, 0.75, 0.6), pr, 10, 10);
                dc.DrawText(pt, new Point(px + 7, ey + (20 - pt.Height) / 2));
                px += pw + 6;
            }
            _prevRect = _playRect = _nextRect = _seekRect = default;
            return;
        }

        // 固定底部区高度，保证控制钮与时间轴永不和上方歌词/频谱碰撞
        double ctrlCenterY = cardRect.Bottom - 28;
        double seekY = ctrlCenterY - 40;
        double y = cardRect.Y + 14;

        // 顶行：来源应用胶囊 + 右侧迷你实时状态提示
        if (!string.IsNullOrEmpty(m.SourceApp))
        {
            var appTxt = RenderKit.Text(m.SourceApp, 9.5, accent, true, ppd);
            var pill = RenderKit.SafeRect(rx, y, appTxt.WidthIncludingTrailingWhitespace + 14, 18);
            dc.DrawRoundedRectangle(RenderKit.Faint(rawAccent, pal.IsDark ? 0.18 : 0.14),
                RenderKit.PenOf(accent, 0.7, 0.35), pill, 9, 9);
            dc.DrawText(appTxt, new Point(rx + 7, y + (18 - appTxt.Height) / 2));
            y += 22;
        }

        // 歌曲名 + 歌手/专辑
        var titleTxt = RenderKit.Trimmed(m.Title, 16.5, pal.Text, rw, true, ppd);
        dc.DrawText(titleTxt, new Point(rx, y));
        y += titleTxt.Height + 2;

        string sub = string.IsNullOrEmpty(m.Artist)
            ? (string.IsNullOrEmpty(m.Album) ? "正在播放" : m.Album)
            : (string.IsNullOrEmpty(m.Album) ? m.Artist : $"{m.Artist} · {m.Album}");
        var subTxt = RenderKit.Trimmed(sub, 11.5, pal.TextDim, rw, false, ppd);
        dc.DrawText(subTxt, new Point(rx, y));
        y += subTxt.Height + 8;

        // 同步歌词独立微卡片（带左侧主色竖条，与上下元素清晰分层）
        bool hasLyric = !string.IsNullOrWhiteSpace(m.LyricCurrent);
        if (hasLyric)
        {
            string second = !string.IsNullOrWhiteSpace(m.LyricTrans) ? m.LyricTrans : m.LyricNext;
            bool hasSecond = !string.IsNullOrWhiteSpace(second);
            double lCardH = hasSecond ? 40 : 24;
            var lRect = RenderKit.SafeRect(rx, y, rw, lCardH);
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.56 : 0.82),
                RenderKit.PenOf(pal.Track, 0.7, 0.45), lRect, 8, 8);
            dc.DrawRoundedRectangle(RenderKit.BrushOf(accent), null,
                RenderKit.SafeRect(lRect.X + 4, lRect.Y + 5, 2.5, lCardH - 10), 1.25, 1.25);

            var lyricTxt = RenderKit.Trimmed(m.LyricCurrent, 11.2, accent, rw - 18, true, ppd);
            dc.DrawText(lyricTxt, new Point(lRect.X + 12, lRect.Y + (hasSecond ? 4 : (lCardH - lyricTxt.Height) / 2)));
            if (hasSecond)
            {
                var nextTxt = RenderKit.Trimmed(second, 9.8, pal.TextTertiary, rw - 18, false, ppd);
                dc.DrawText(nextTxt, new Point(lRect.X + 12, lRect.Y + 21));
            }
            y += lCardH + 8;
        }

        // 全宽均衡音频律动频谱柱（24 根均布铺满 rw，告别旧版右侧半截空白）
        double availSpecH = Math.Max(14, Math.Min(hasLyric ? 22 : 34, seekY - y - 10));
        if (availSpecH >= 14)
        {
            const int nVisual = 24;
            const double gap = 3.0;
            double bw = Math.Max(2.5, (rw - gap * (nVisual - 1)) / nVisual);
            double specY = seekY - availSpecH - 10;
            var trackBrush = RenderKit.Faint(pal.Track, pal.IsDark ? 0.34 : 0.45);
            for (int i = 0; i < nVisual; i++)
            {
                // 将 16 路采样平滑插值映射到 24 根视觉频谱柱
                double pos = i * (_bars.Length - 1.0) / (nVisual - 1.0);
                int idx0 = (int)pos;
                int idx1 = Math.Min(_bars.Length - 1, idx0 + 1);
                double t = pos - idx0;
                double raw = _bars[idx0] * (1 - t) + _bars[idx1] * t;
                double v = m.IsPlaying ? Math.Clamp(raw, 0.10, 1.0) : 0.12;
                double bh = Math.Max(3, v * availSpecH);
                double bx = rx + i * (bw + gap);
                dc.DrawRoundedRectangle(trackBrush, null,
                    RenderKit.SafeRect(bx, specY, bw, availSpecH), bw / 2, bw / 2);
                double op = 0.65 + 0.35 * v;
                dc.DrawRoundedRectangle(RenderKit.Faint(accent, op), null,
                    RenderKit.SafeRect(bx, specY + availSpecH - bh, bw, bh), bw / 2, bw / 2);
            }
        }

        // 可点击拖动的时间轴进度条 + 透明看清轨道的液态玻璃滑块镜片（参考 Qyin slider 镜片规范）
        bool reduced = IsReducedGlass;
        double displayPos = _draggingSeek ? _dragSeekSec : m.PositionSec;
        double frac = m.DurationSec > 0.5 ? Math.Clamp(displayPos / m.DurationSec, 0, 1) : 0;
        double lensA = reduced ? (_hoverSeek || _draggingSeek ? 1.0 : 0.0) : Easing.Clamp(_seekLensSpring.Value, 0.0, 1.2);
        double barH = 4.5 + 1.5 * Math.Clamp(lensA, 0.0, 1.0);
        _seekRect = RenderKit.SafeRect(rx, seekY, rw, barH);
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, pal.IsDark ? 0.85 : 0.9), null, _seekRect, barH / 2, barH / 2);
        if (frac > 0.004)
        {
            dc.DrawRoundedRectangle(RenderKit.BrushOf(accent), null,
                RenderKit.SafeRect(rx, seekY, Math.Max(5, rw * frac), barH), barH / 2, barH / 2);
        }
        if (m.DurationSec > 0.5)
        {
            double thumbX = rx + rw * frac;
            double thumbY = seekY + barH / 2;
            if (glassGain > 0.02 && lensA > 0.04)
            {
                double stretch = Easing.Clamp(_seekStretchSpring.Value, 0.0, 1.0);
                double tw = (6.5 + 14.5 * lensA) * (1.0 + 0.22 * stretch);
                double th = (6.5 + 7.0 * lensA) * (1.0 - 0.09 * stretch);
                var thumbRect = RenderKit.SafeRect(thumbX - tw * 0.5, thumbY - th * 0.5, tw, th);
                // 中央保持低遮挡透光（0.24~0.34），让已播/未播轨道交界透过玻璃镜片依然清晰可辨
                RenderKit.DrawGlassLens(
                    dc,
                    thumbRect,
                    cornerRadius: Math.Min(tw, th) * 0.5,
                    pal: pal,
                    bodyColor: Colors.White,
                    bodyOpacity: (pal.IsDark ? 0.24 : 0.52) + 0.08 * Math.Clamp(lensA, 0, 1),
                    tint: rawAccent,
                    gain: Math.Min(1.15, glassGain * 1.15),
                    pressure: Math.Clamp(lensA, 0.0, 1.0),
                    lightX: _draggingSeek ? 0.25 : 0.0,
                    lightY: -0.35,
                    rimThickness: 1.15);
            }
            else if (_hoverSeek || _draggingSeek)
            {
                dc.DrawEllipse(RenderKit.Faint(accent, 0.28), null, new Point(thumbX, thumbY), 7.5, 7.5);
                dc.DrawEllipse(RenderKit.BrushOf(Colors.White), RenderKit.PenOf(accent, 1.5), new Point(thumbX, thumbY), 4.5, 4.5);
            }
            else
            {
                dc.DrawEllipse(RenderKit.BrushOf(accent), null, new Point(thumbX, thumbY), 3.2, 3.2);
            }
        }
        var posT = RenderKit.Text(FormatTime(displayPos), 9.8, pal.TextTertiary, false, ppd);
        var durT = RenderKit.Text(m.DurationSec > 0.5 ? FormatTime(m.DurationSec) : "--:--", 9.8, pal.TextTertiary, false, ppd);
        dc.DrawText(posT, new Point(rx, seekY + 8));
        dc.DrawText(durT, new Point(rx + rw - durT.WidthIncludingTrailingWhitespace, seekY + 8));

        // 播放控制圆钮（居中排布：上一曲 / 播放暂停 / 下一曲，融合封面环境色的可微拖回弹液态玻璃镜片）
        double center = rx + rw / 2;
        Point prevC = new(center - 54, ctrlCenterY);
        Point playC = new(center, ctrlCenterY);
        Point nextC = new(center + 54, ctrlCenterY);

        // 固定命中区（对齐 Qyin interaction.md：镜片随手偏移变形，但基础命中框固定不抖）
        _prevRect = RenderKit.SafeRect(prevC.X - 18, prevC.Y - 18, 36, 36);
        _playRect = RenderKit.SafeRect(playC.X - 22, playC.Y - 22, 44, 44);
        _nextRect = RenderKit.SafeRect(nextC.X - 18, nextC.Y - 18, 36, 36);

        if (glassGain <= 0.02)
        {
            var secBg = RenderKit.Faint(pal.Surface, pal.IsDark ? 0.72 : 0.95);
            var secHover = RenderKit.Faint(pal.Text, pal.IsDark ? 0.14 : 0.08);
            var secPen = RenderKit.PenOf(pal.Track, 0.9, 0.65);

            dc.DrawEllipse(_hoverBtn == 0 ? secHover : secBg, secPen, prevC, 16.5, 16.5);
            DrawSkipGlyph(dc, prevC, forward: false, pal.Text, 1.0);

            dc.DrawEllipse(RenderKit.Faint(accent, _hoverBtn == 1 ? 0.30 : 0.18), null, playC, 23, 23);
            dc.DrawEllipse(RenderKit.BrushOf(accent), null, playC, 19.5, 19.5);
            DrawPlayPauseGlyph(dc, playC, m.IsPlaying, Colors.White, 1.0);

            dc.DrawEllipse(_hoverBtn == 2 ? secHover : secBg, secPen, nextC, 16.5, 16.5);
            DrawSkipGlyph(dc, nextC, forward: true, pal.Text, 1.0);
            return;
        }

        double curLx = _hoverLightQx * 0.35;
        double curLy = _hoverLightQy * 0.35;

        void DrawSecondaryGlassBtn(int idx, Point baseCenter, bool forward)
        {
            var g = _btnPress[idx].Geometry(primary: false, reduced);
            bool hovered = _hoverBtn == idx || _activeBtn == idx;
            Point drawC = new(baseCenter.X + g.OffsetX * 36.0, baseCenter.Y + g.OffsetY * 36.0);
            double w = 33.0 * g.ScaleX;
            double h = 33.0 * g.ScaleY;
            var box = RenderKit.SafeRect(drawC.X - w * 0.5, drawC.Y - h * 0.5, w, h);
            Color secTint = Color.FromRgb(
                (byte)((pal.Surface.R * 5 + rawAccent.R * 2) / 7),
                (byte)((pal.Surface.G * 5 + rawAccent.G * 2) / 7),
                (byte)((pal.Surface.B * 5 + rawAccent.B * 2) / 7));
            RenderKit.DrawGlassLens(
                dc,
                box,
                cornerRadius: Math.Min(w, h) * 0.5,
                pal: pal,
                bodyColor: secTint,
                bodyOpacity: (pal.IsDark ? 0.76 : 0.88) + 0.08 * g.Pressure,
                tint: rawAccent,
                gain: glassGain,
                pressure: Math.Max(hovered ? 0.38 : 0.06, g.Pressure),
                lightX: hovered ? curLx : -0.35,
                lightY: hovered ? curLy : -0.35,
                rimThickness: 1.05);
            DrawSkipGlyph(dc, drawC, forward, pal.Text, g.GlyphScale);
        }

        DrawSecondaryGlassBtn(0, prevC, forward: false);

        // 主播控钮：吸收封面主色柔光外环 + 晶莹高反光液态主镜片 + 纯白等比联动图标
        {
            var g = _btnPress[1].Geometry(primary: true, reduced);
            bool hovered = _hoverBtn == 1 || _activeBtn == 1;
            Point drawC = new(playC.X + g.OffsetX * 44.0, playC.Y + g.OffsetY * 44.0);
            double w = 39.0 * g.ScaleX;
            double h = 39.0 * g.ScaleY;
            var haloRect = RenderKit.SafeRect(drawC.X - w * 0.5 - 3.5, drawC.Y - h * 0.5 - 3.5, w + 7.0, h + 7.0);
            dc.DrawRoundedRectangle(RenderKit.Faint(rawAccent, (hovered ? 0.28 : 0.17) + 0.10 * g.Pressure),
                null, haloRect, Math.Min(haloRect.Width, haloRect.Height) * 0.5, Math.Min(haloRect.Width, haloRect.Height) * 0.5);

            var box = RenderKit.SafeRect(drawC.X - w * 0.5, drawC.Y - h * 0.5, w, h);
            RenderKit.DrawGlassLens(
                dc,
                box,
                cornerRadius: Math.Min(w, h) * 0.5,
                pal: pal,
                bodyColor: accent,
                bodyOpacity: 0.88,
                tint: Colors.White,
                gain: Math.Min(1.15, glassGain * 1.25),
                pressure: Math.Max(hovered ? 0.45 : 0.16, g.Pressure),
                lightX: hovered ? curLx : -0.35,
                lightY: hovered ? curLy : -0.35,
                rimThickness: 1.20);
            DrawPlayPauseGlyph(dc, drawC, m.IsPlaying, Colors.White, g.GlyphScale);
        }

        DrawSecondaryGlassBtn(2, nextC, forward: true);
    }

    private static readonly StreamGeometry CachedPlayGlyph = BuildTriangle(-3.6, -6.6, 6.8, 0, -3.6, 6.6);
    private static readonly StreamGeometry CachedSkipNextGlyph = BuildTriangle(-4.8, -5.0, 2.4, 0, -4.8, 5.0);
    private static readonly StreamGeometry CachedSkipPrevGlyph = BuildTriangle(4.8, -5.0, -2.4, 0, 4.8, 5.0);

    private static StreamGeometry BuildTriangle(double x1, double y1, double x2, double y2, double x3, double y3)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(x1, y1), true, true);
            ctx.LineTo(new Point(x2, y2), false, false);
            ctx.LineTo(new Point(x3, y3), false, false);
        }
        g.Freeze();
        return g;
    }

    private static void DrawPlayPauseGlyph(DrawingContext dc, Point c, bool playing, Color color, double scale)
    {
        var brush = RenderKit.BrushOf(color);
        dc.PushTransform(RenderKit.MatrixTransformOf(scale, c.X, c.Y));
        if (playing)
        {
            dc.DrawRoundedRectangle(brush, null, RenderKit.SafeRect(-5.2, -6.2, 3.4, 12.4), 1.2, 1.2);
            dc.DrawRoundedRectangle(brush, null, RenderKit.SafeRect(1.8, -6.2, 3.4, 12.4), 1.2, 1.2);
        }
        else
        {
            dc.DrawGeometry(brush, null, CachedPlayGlyph);
        }
        dc.Pop();
    }

    private static void DrawSkipGlyph(DrawingContext dc, Point c, bool forward, Color color, double scale)
    {
        var brush = RenderKit.BrushOf(color);
        dc.PushTransform(RenderKit.MatrixTransformOf(scale, c.X, c.Y));
        dc.DrawGeometry(brush, null, forward ? CachedSkipNextGlyph : CachedSkipPrevGlyph);
        dc.DrawRoundedRectangle(brush, null,
            RenderKit.SafeRect(forward ? 3.0 : -5.0, -5.0, 2.0, 10.0), 0.8, 0.8);
        dc.Pop();
    }

    private static string FormatTime(double sec)
    {
        if (!double.IsFinite(sec) || sec < 0) sec = 0;
        var ts = TimeSpan.FromSeconds(sec);
        return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes}:{ts.Seconds:D2}";
    }
}
