using System.Windows;
using System.Windows.Media;
using Island.App.Controls;
using Island.Core.Monitoring;

namespace Island.App.Animation;

/// <summary>
/// 原创发光双眼小形象。弹簧状态机与配色解析统一委托给共享核心 <see cref="PetFaceCoreState"/> / <see cref="PetFacePalette"/>，
/// 本类专注 WPF <see cref="DrawingContext"/> 矢量渲染与冻结几何缓存。
/// </summary>
public sealed class PetFace
{
    private static readonly Dictionary<uint, RadialGradientBrush> _glowBrushes = new();
    private static readonly Dictionary<(string Style, string MoodKey, int Scale20), StreamGeometry> _mouthGeos = new();
    private static readonly Dictionary<int, StreamGeometry> _heartGeos = new();
    private static readonly Dictionary<int, StreamGeometry> _sparkleGeos = new();
    private static readonly Dictionary<int, StreamGeometry> _boltGeos = new();
    private static readonly Dictionary<int, StreamGeometry> _crownGeos = new();
    private static readonly Dictionary<int, StreamGeometry> _bowGeos = new();
    private static readonly Dictionary<(int EarOff4, int Arch4), StreamGeometry> _headphoneBandGeos = new();
    private static readonly Dictionary<(int HalfW4, int Lift4), StreamGeometry> _happyArcGeos = new();
    private static readonly Dictionary<(int W4, int S20, int Twitch4), (StreamGeometry Outer, StreamGeometry Inner)> _catEarGeos = new();
    private static readonly Dictionary<(int Dir, int K4), StreamGeometry> _squintGeos = new();
    private static readonly Dictionary<int, StreamGeometry> _sweatTipGeos = new();
    private static readonly Dictionary<(int W4, int H4, int S20, int Phase8), StreamGeometry> _ghostBodyGeos = new();
    private static readonly Dictionary<(int Kind, int S20), StreamGeometry> _ghostMouthGeos = new();

    private static RadialGradientBrush GlowBrush(Color glow)
    {
        byte qa = (byte)(glow.A & 0xF8);
        uint k = (uint)(qa << 24 | glow.R << 16 | glow.G << 8 | glow.B);
        if (_glowBrushes.TryGetValue(k, out var b)) return b;
        b = new RadialGradientBrush(Color.FromArgb(qa, glow.R, glow.G, glow.B), Colors.Transparent)
        {
            Center = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
        };
        b.Freeze();
        if (_glowBrushes.Count > 64) _glowBrushes.Clear();
        return _glowBrushes[k] = b;
    }

    private static readonly int[] TwoSides = { -1, 1 };
    private static readonly int[] OneSide = { 0 };

    private readonly PetFaceCoreState _core = new();
    private double _robotSignalUntil;

    public double Spread { get; set; } // 被按压时两眼额外分开

    /// <summary>款式：classic/mono/cat/robot/pixel/alien/ghost/frog。</summary>
    public string Style { get; set; } = "classic";
    /// <summary>配色主题：vivid（默认每款专属多彩）/ accent（跟随主题色）/ sakura / ice / mint / amber / violet / coral / white。</summary>
    public string ColorTheme { get; set; } = "vivid";
    /// <summary>宿主主题强调色（用于 accent 配色与光晕融合）。</summary>
    public Color AccentColor { get; set; } = Color.FromRgb(0x0A, 0x84, 0xFF);

    // ---------- 情境感知（拓麻歌子式：对系统状态有反应；宿主每秒注入，纯读取零采集） ----------
    /// <summary>CPU 温度 ℃（≥85 流汗）。</summary>
    public double? CpuTemp { get; set; }
    /// <summary>磁盘活动时间 %（≥95 晕眩）。</summary>
    public double DiskActive { get; set; }
    /// <summary>眼睑遮罩色 = 本体表面色（宿主每帧注入，跟随主题）。</summary>
    public Color SurfaceColor { get; set; } = Color.FromRgb(16, 18, 24);
    /// <summary>透明背景模式（桌面独立悬浮小宠专用）：禁用不透明眼睑色块，改用真裁剪/发光月牙弧并叠加柔和暗色背光晕。</summary>
    public bool TransparentBackdrop { get; set; }

    // ---------- 伙伴互动引擎状态注入 ----------
    /// <summary>由 PetCompanionEngine 决定的权威心情（null/空时退回原本地悬停/温度判断）。</summary>
    public string? CompanionMood
    {
        get => _core.CompanionMood;
        set => _core.CompanionMood = value;
    }
    /// <summary>当前生效矢量配饰（none/sprout/bow/headphones/sunglasses/crown/halo）。</summary>
    public string EffectiveAccessory { get; set; } = "none";
    /// <summary>轻抚呼噜强度（0..1）。</summary>
    public double PurrIntensity
    {
        get => _core.PurrIntensity;
        set => _core.PurrIntensity = value;
    }
    /// <summary>倒计时完成庆祝强度（0..1）。</summary>
    public double CelebrateIntensity
    {
        get => _core.CelebrateIntensity;
        set => _core.CelebrateIntensity = value;
    }
    /// <summary>复制/输入法好奇探头强度（0..1）。</summary>
    public double PeekIntensity
    {
        get => _core.PeekIntensity;
        set => _core.PeekIntensity = value;
    }

    /// <summary>当前是否处于高频交互/眨眼/扫视/弹簧运动中；完全静止慢呼吸时宿主可降至 10fps 省电。</summary>
    public bool IsActiveAnimation(Point look, bool near)
        => _core.IsActiveAnimation(look.X, look.Y, near, CpuTemp, DiskActive, isWinTightTracking: true);

    public void React(string kind = "surprise")
    {
        _core.React(kind);
        if (kind is not ("purr" or "feed" or "play"))
            _robotSignalUntil = _core.NowSeconds + 1.4;
    }

    /// <summary>按当前配色主题与款式解析一套协调的彩色方案（委托共享核心 <see cref="PetFacePalette"/>）。</summary>
    private (Color Eye, Color Glow, Color Accent, Color Secondary, Color Cheek) ResolveColors(double alpha)
    {
        var c = PetFacePalette.Resolve(
            Style,
            ColorTheme,
            RenderKit.ToRgba(SurfaceColor),
            RenderKit.ToRgba(AccentColor),
            alpha,
            TransparentBackdrop);
        return (
            RenderKit.ToWpf(c.Eye),
            RenderKit.ToWpf(c.Glow),
            RenderKit.ToWpf(c.Accent),
            RenderKit.ToWpf(c.Secondary),
            RenderKit.ToWpf(c.Cheek));
    }

    public void Draw(DrawingContext dc, double cx, double cy, double s, double alpha, Point look, bool near)
    {
        double blink = _core.Step(look.X, look.Y, near, CpuTemp, DiskActive);
        double now = _core.NowSeconds;
        string m = _core.CurrentMood(now, _core.IsNear, CpuTemp, DiskActive);
        double tired = Easing.Clamp(_core.Tired.Value, 0, 1);
        double wide = Easing.Clamp(_core.Wide.Value, -0.3, 1);
        double morph = Easing.Clamp(_core.Morph.Value, 0, 1);
        double sq = Easing.Clamp(_core.Squash.Value, -0.45, 0.55);
        double scaleX = 1.0 - sq * 0.14;
        double scaleY = 1.0 + sq * 0.16;

        double breathRate = m is "sleepy" or "low_battery" ? 1.1 : m == "focus" ? 1.5 : 2.2;
        double breath = Math.Sin(now * breathRate);
        double breathY = breath * (m == "sleepy" ? 0.9 : 0.55) * s;
        double bounce = m switch
        {
            "laugh" => Math.Sin(now * 16) * 1.6 * s,
            "celebrate" => -Math.Abs(Math.Sin(now * 10.5)) * 2.1 * s * Math.Max(0.5, CelebrateIntensity),
            "music" => Math.Sin(now * 6.4) * 1.15 * s,
            "purr" => Math.Sin(now * 7.5) * 0.45 * s * Math.Max(0.4, PurrIntensity),
            "peek" => -0.65 * s * Math.Max(0.45, PeekIntensity),
            _ => 0,
        };
        double jitterX = m switch
        {
            "hot" => Math.Sin(now * 28) * 0.35 * s,
            "purr" => Math.Sin(now * 34) * 0.42 * s * Math.Max(0.4, PurrIntensity),
            "music" => Math.Sin(now * 3.2) * 0.55 * s,
            "peek" => Math.Sin(now * 3.2) * 1.1 * s * Math.Max(0.45, PeekIntensity),
            _ => 0,
        };
        double faceX = cx + jitterX;
        double faceY = cy + breathY + bounce;
        double headParallax = _core.Ex.Value * 2.2 * s;

        double baseW = 11 * s * scaleX * (1 + breath * 0.006);
        double baseH = 15 * s * scaleY * (1 + breath * 0.012);
        double gap = 15 * s * scaleX;
        var (eyeColor, glow, petAccent, petSecondary, cheekColor) = ResolveColors(alpha);
        var pink = Color.FromArgb((byte)(255 * alpha), 255, 92, 138);
        bool lightBg = PetFacePalette.IsLightBackdrop(RenderKit.ToRgba(SurfaceColor), TransparentBackdrop);
        Point leftC = default, rightC = default;
        int cCount = 0;

        // 透明悬浮桌面模式：在宠物后方铺一层柔和暗色径向背光，确保纯白壁纸下明亮双眼与配饰依旧立体清晰
        if (TransparentBackdrop)
        {
            double haloRx = (Style == "mono" ? 19.5 : Style == "ghost" ? 23.0 : 26.5) * s;
            double haloRy = 20.5 * s;
            var shadowHalo = Color.FromArgb((byte)(108 * alpha), 12, 16, 26);
            dc.DrawEllipse(GlowBrush(shadowHalo), null, new Point(faceX, faceY + 1.2 * s), haloRx, haloRy);
        }

        // 专注态：极柔和的呼吸强调光环（10fps 依然顺滑清晰）
        if (m == "focus")
        {
            double focusPulse = 0.55 + 0.45 * Math.Sin(now * 2.0);
            var ringCol = Color.FromArgb((byte)((lightBg ? 95 : 110) * alpha * focusPulse),
                AccentColor.R, AccentColor.G, AccentColor.B);
            double ringRx = (Style == "mono" ? 13.5 : Style == "ghost" ? 15.5 : 18.5) * s;
            double ringRy = 12.2 * s;
            dc.DrawEllipse(null, RenderKit.PenOf(ringCol, 1.15 * s), new Point(faceX, faceY), ringRx, ringRy);
        }

        var sides = Style == "mono" ? OneSide : TwoSides;
        double eyeW = baseW * (Style == "mono" ? 1.5 : 1);
        double eyeH = baseH * (Style == "mono" ? 1.15 : 1);
        double radFactor = Style switch
        {
            "robot" => 0.18,
            "cat" => 0.5,
            "mono" => 0.46,
            "pixel" => 0,
            "alien" => 0.5,
            "frog" => 0.5,
            _ => 0.42,
        };

        if (Style == "ghost")
        {
            DrawGhost(dc, faceX, faceY, baseW, baseH, s, alpha, eyeColor, glow, cheekColor, pink, petAccent, lightBg, m, blink, _core.Ex.Value, _core.Ey.Value, now);
            return;
        }

        // 机器人天线（顶灯呼吸闪烁；高温或点击时发散信号波，高温改橙红快闪）
        if (Style == "robot")
        {
            var antPen = RenderKit.PenOf(petAccent, 1.3 * s);
            double ax = faceX + headParallax;
            double at = faceY - baseH * 0.72;
            double tipY = at - 6.5 * s;
            dc.DrawLine(antPen, new Point(ax, at), new Point(ax, at - 5 * s));
            double pulse = m == "hot" ? 0.5 + 0.5 * Math.Sin(now * 10) : 0.65 + 0.35 * Math.Sin(now * 3.2);
            var tipGlow = m == "hot"
                ? Color.FromArgb((byte)(170 * alpha * pulse), 255, 110, 80)
                : Color.FromArgb((byte)(145 * alpha * pulse), petAccent.R, petAccent.G, petAccent.B);
            var tipCore = m == "hot" ? Color.FromArgb((byte)(255 * alpha), 255, 140, 100) : petAccent;
            dc.DrawEllipse(RenderKit.BrushOf(tipGlow), null, new Point(ax, tipY), 3.0 * s, 3.0 * s);
            dc.DrawEllipse(RenderKit.BrushOf(tipCore), null, new Point(ax, tipY), 1.35 * s, 1.35 * s);
            if (now < _robotSignalUntil || m == "hot")
            {
                double waveT = (now * 2.2) % 1.0;
                double wr = (2.8 + waveT * 5.2) * s;
                var wColor = m == "hot"
                    ? Color.FromArgb((byte)(170 * alpha * (1 - waveT)), 255, 120, 80)
                    : Color.FromArgb((byte)(165 * alpha * (1 - waveT)), petAccent.R, petAccent.G, petAccent.B);
                dc.DrawEllipse(null, RenderKit.PenOf(wColor, 1.1 * s), new Point(ax, tipY), wr, wr * 0.65);
            }
        }

        // 外星人触角：随视线轻微摆动 + 顶端荧光微光
        if (Style == "alien")
        {
            var apen = RenderKit.PenOf(petAccent, 1.15 * s);
            double sway = (_core.Ex.Value * 0.9 + Math.Sin(now * 2.4) * 0.45) * s;
            double pulse = 0.7 + 0.3 * Math.Sin(now * 3.6);
            foreach (int sd in TwoSides)
            {
                double ax = faceX + headParallax + sd * baseW * 0.42;
                double ay = faceY - baseH * 0.62;
                var tip = new Point(ax + sd * 2.2 * s + sway, ay - 4.4 * s);
                dc.DrawLine(apen, new Point(ax, ay), tip);
                dc.DrawEllipse(RenderKit.BrushOf(Color.FromArgb((byte)(135 * alpha * pulse), petAccent.R, petAccent.G, petAccent.B)),
                    null, new Point(tip.X, tip.Y - 0.8 * s), 2.5 * s, 2.5 * s);
                dc.DrawEllipse(RenderKit.BrushOf(petAccent), null, new Point(tip.X, tip.Y - 0.8 * s), 1.35 * s, 1.35 * s);
            }
        }

        // 像素风：彩色双色调刘海
        if (Style == "pixel")
        {
            var brow = RenderKit.BrushOf(Color.FromArgb((byte)(235 * alpha), petAccent.R, petAccent.G, petAccent.B));
            for (int i = 0; i < 5; i++)
            {
                double bx = faceX + headParallax - baseW * 0.95 + i * baseW * 0.48;
                double bh = (i == 1 || i == 2 || i == 3) ? 4.2 * s : 2.4 * s;
                dc.DrawRoundedRectangle(brow, null,
                    RenderKit.SafeRect(bx, faceY - baseH * 0.86 - bh, baseW * 0.44, bh), 0.6 * s, 0.6 * s);
            }
        }

        double earTwitch = (Style == "cat" && (near || m is "surprise" or "happy" or "laugh"))
            ? Math.Sin(now * 10) * 0.9 * s * (0.4 + Math.Min(1, Math.Abs(wide)))
            : 0;

        foreach (int side in sides)
        {
            double rx = faceX + side * (gap / 2 + baseW / 2 + Spread * s / 2) + _core.Ex.Value * 5 * s;
            double ry = faceY + _core.Ey.Value * 3 * s;
            if (cCount == 0) leftC = new Point(rx, ry);
            else rightC = new Point(rx, ry);
            cCount++;

            double curious = 1 + 0.20 * Math.Max(0, _core.Ex.Value * side) - 0.07 * Math.Max(0, -_core.Ex.Value * side);
            double w = eyeW * (1 + 0.12 * wide) * (1 + 0.25 * blink);
            double h = eyeH * curious * (1 + 0.18 * wide) * (1 - 0.88 * blink);
            var eyeRect = RenderKit.SafeRect(rx - w / 2, ry - h / 2, w, Math.Max(1.6 * s, h));

            // 光晕（像素款不要光晕——点阵屏没有渐变；缓存画刷避免每帧 GC）
            if (Style != "pixel")
            {
                dc.DrawEllipse(GlowBrush(glow), null,
                    new Point(eyeRect.X + w / 2, eyeRect.Y + h / 2), w * 0.95, h * 0.75 + 3 * s);
            }

            // 青蛙：绿色圆润眼眶顶弧（色彩点睛）
            if (Style == "frog")
            {
                dc.DrawEllipse(RenderKit.BrushOf(petAccent), null,
                    new Point(rx, ry - 0.8 * s), w * 0.64, Math.Max(2.2 * s, h * 0.58));
            }

            // 猫咪耳朵（暖金外耳 + 樱花粉内耳三角，悬停/开心/惊讶时微抖带视差；冻结几何量化缓存）
            if (Style == "cat")
            {
                double earShift = -_core.Ex.Value * 1.4 * s;
                DrawCatEarGeometry(dc, RenderKit.BrushOf(petAccent), RenderKit.BrushOf(petSecondary),
                    rx + earShift, eyeRect.Top, w, s, side * earTwitch);
            }

            if (m == "love" && morph > 0.05)
            {
                double beat = Math.Pow(Math.Max(0, Math.Sin(now * 4.5)), 4) * 0.14 + Math.Pow(Math.Max(0, Math.Sin(now * 4.5 - 0.55)), 6) * 0.09;
                DrawHeart(dc, RenderKit.BrushOf(pink), rx, ry, 15 * s * (1 + beat) * (0.6 + 0.4 * morph));
                continue;
            }
            if (m == "squint" && morph > 0.05)
            {
                DrawSquintChevron(dc, RenderKit.PenOf(eyeColor, 2.6 * s), rx, ry, -side, 5.5 * s * morph);
                continue;
            }
            // 晕眩（磁盘打满）：旋转 × 形眼
            if (m == "dizzy")
            {
                var xp = RenderKit.PenOf(eyeColor, 2.2 * s);
                double ang = now * 5.0 * side;
                double r = Math.Min(w, Math.Max(1.6 * s, h)) * 0.34;
                double c1 = Math.Cos(ang + Math.PI * 0.25) * r, s1 = Math.Sin(ang + Math.PI * 0.25) * r;
                double c2 = Math.Cos(ang + Math.PI * 0.75) * r, s2 = Math.Sin(ang + Math.PI * 0.75) * r;
                dc.DrawLine(xp, new Point(rx - c1, ry - s1), new Point(rx + c1, ry + s1));
                dc.DrawLine(xp, new Point(rx - c2, ry - s2), new Point(rx + c2, ry + s2));
                continue;
            }

            double happy = side < 0 ? _core.Lh.Value : _core.Rh.Value;
            if (TransparentBackdrop && happy > 0.35)
            {
                double halfW = Math.Max(2.4 * s, w * 0.44);
                double lift = Math.Max(2.6 * s, eyeRect.Height * (0.48 + 0.14 * happy));
                double baseY = ry + Math.Min(eyeRect.Height * 0.18, 2.4 * s);
                DrawHappyArcGeometry(dc, RenderKit.PenOf(eyeColor, 2.6 * s), rx, baseY, halfW, lift);
                continue;
            }

            if (TransparentBackdrop)
            {
                if (tired > 0.01)
                {
                    double shrink = eyeRect.Height * 0.52 * tired;
                    double newH = Math.Max(1.8 * s, eyeRect.Height - shrink);
                    double shiftY = eyeRect.Height - newH;
                    eyeRect = RenderKit.SafeRect(eyeRect.X, eyeRect.Y + shiftY, eyeRect.Width, newH);
                }
                if (happy > 0.01)
                {
                    double trim = eyeRect.Height * 0.25 * happy;
                    double newH = Math.Max(1.8 * s, eyeRect.Height - trim);
                    eyeRect = RenderKit.SafeRect(eyeRect.X, eyeRect.Y, eyeRect.Width, newH);
                }
            }

            // 眼睛主体（直接画 RoundedRectangle）
            double rad = Math.Min(w, eyeRect.Height) * radFactor;
            dc.DrawRoundedRectangle(RenderKit.BrushOf(eyeColor), null, eyeRect, rad, rad);

            // 机器人：屏幕微扫描线
            if (Style == "robot" && eyeRect.Height > 5 * s)
            {
                double scanY = eyeRect.Y + ((now * 14 * s) % eyeRect.Height);
                dc.DrawLine(RenderKit.PenOf(Color.FromArgb((byte)(70 * alpha), 80, 140, 220), 0.9 * s),
                    new Point(eyeRect.X + 1.2 * s, scanY), new Point(eyeRect.Right - 1.2 * s, scanY));
            }

            // 青蛙：跟随视线的瞳孔 + 高光点
            if (Style == "frog" && eyeRect.Height > 3.5 * s)
            {
                double px = rx + _core.Ex.Value * w * 0.16;
                double py = ry + _core.Ey.Value * eyeRect.Height * 0.14;
                double pr = Math.Max(1.2 * s, w * 0.18);
                dc.DrawEllipse(RenderKit.BrushOf(Color.FromArgb((byte)(235 * alpha), 28, 32, 42)), null,
                    new Point(px, py), pr, pr);
                dc.DrawEllipse(RenderKit.BrushOf(Color.FromArgb((byte)(230 * alpha), 255, 255, 255)), null,
                    new Point(px - pr * 0.35, py - pr * 0.35), Math.Max(0.6 * s, pr * 0.32), Math.Max(0.6 * s, pr * 0.32));
            }
            else if (Style is "mono" or "alien" && eyeRect.Height > 5 * s)
            {
                double hx = rx + _core.Ex.Value * w * 0.14 - w * 0.14;
                double hy = ry + _core.Ey.Value * eyeRect.Height * 0.12 - eyeRect.Height * 0.18;
                dc.DrawEllipse(RenderKit.BrushOf(Color.FromArgb((byte)(150 * alpha), 160, 215, 255)), null,
                    new Point(hx, hy), Math.Max(1.0 * s, w * 0.11), Math.Max(1.0 * s, w * 0.11));
            }

            // 眼睑：困倦从上往下盖，开心/wink 从下往上顶出弯弯笑眼（透明桌面模式严禁画不透明 SurfaceColor 补丁块）
            if (!TransparentBackdrop)
            {
                var lidBrush = RenderKit.BrushOf(Color.FromArgb((byte)(240 * alpha), SurfaceColor.R, SurfaceColor.G, SurfaceColor.B));
                if (tired > 0.01)
                {
                    double lidH = eyeRect.Height * 0.52 * tired;
                    if (lidH > 0.5)
                        dc.DrawRoundedRectangle(lidBrush, null,
                            RenderKit.SafeRect(eyeRect.X - 1, eyeRect.Y - 1, w + 2, lidH + 1), 2, 2);
                }
                if (happy > 0.01)
                {
                    double cheekH = eyeRect.Height * 0.44 * happy;
                    if (cheekH > 0.5)
                        dc.DrawRoundedRectangle(lidBrush, null,
                            RenderKit.SafeRect(eyeRect.X - 1, eyeRect.Bottom - cheekH, w + 2, cheekH + 1), w * 0.46, w * 0.46);
                }
            }

            if (m == "star" && eyeRect.Height > 6 * s)
            {
                double tw1 = 0.8 + 0.28 * Math.Sin(now * 9.0);
                double tw2 = 0.8 + 0.28 * Math.Cos(now * 9.0);
                DrawSparkle(dc, RenderKit.BrushOf(Color.FromArgb((byte)(220 * alpha), 20, 20, 26)),
                    rx + 1.4 * s, ry - 2.2 * s, 3.4 * s * tw1);
                DrawSparkle(dc, RenderKit.BrushOf(Color.FromArgb((byte)(200 * alpha), 20, 20, 26)),
                    rx - 2.2 * s, ry + 3.0 * s, 1.7 * s * tw2);
            }
            else if (m == "charging" && eyeRect.Height > 5 * s)
            {
                double gl = 0.72 + 0.28 * Math.Sin(now * 7.5);
                dc.DrawEllipse(RenderKit.BrushOf(Color.FromArgb((byte)(210 * alpha * gl), 255, 248, 180)), null,
                    new Point(rx + 1.2 * s, ry - 1.8 * s), 1.7 * s, 1.7 * s);
            }

            // 专注态：眼睛上方极细专注眉弧
            if (m == "focus")
            {
                var browPen = RenderKit.PenOf(Color.FromArgb((byte)(175 * alpha), AccentColor.R, AccentColor.G, AccentColor.B), 1.15 * s);
                double by = eyeRect.Top - 2.2 * s;
                double tilt = side == 0 ? 0 : side * 1.1 * s;
                dc.DrawLine(browPen, new Point(rx - w * 0.38, by - tilt * 0.4), new Point(rx + w * 0.38, by + tilt * 0.4));
            }
        }

        Point lastC = cCount > 1 ? rightC : leftC;
        if (cCount > 0) DrawContextEffects(dc, leftC, lastC, s, alpha, eyeColor, pink, AccentColor, lightBg, m, now);

        // 矢量配饰（头顶/眼部随 headParallax 同步，深浅主题自适应，30-32 DIP 胶囊不裁切）
        if (cCount > 0 && !string.IsNullOrEmpty(EffectiveAccessory) && EffectiveAccessory != "none")
        {
            double eyeMidY = faceY + _core.Ey.Value * 3 * s;
            double eyeSpan = Style == "mono" ? eyeW * 1.15 : (gap + baseW);
            double headTopY = faceY - baseH * 0.56;
            DrawAccessory(dc, EffectiveAccessory, faceX + headParallax, headTopY, eyeMidY, eyeSpan, s, alpha, petAccent, lightBg, now, isMono: Style == "mono");
        }

        // 腮红（猫咪/青蛙/经典多彩自带淡柔常驻红晕，互动时加深）
        double baseBlush = ColorTheme == "white" ? 0.0 : (Style is "cat" or "frog" ? 0.42 : 0.16);
        double bl = Math.Max(baseBlush, Easing.Clamp(_core.Blush.Value, 0, 1));
        if (bl > 0.02 && cCount > 0)
        {
            var blushBrush = RenderKit.BrushOf(Color.FromArgb((byte)(155 * bl * alpha), cheekColor.R, cheekColor.G, cheekColor.B));
            dc.DrawEllipse(blushBrush, null, new Point(leftC.X - 7.5 * s, leftC.Y + baseH * 0.55), 4.4 * s, 2.4 * s);
            if (cCount > 1)
                dc.DrawEllipse(blushBrush, null, new Point(rightC.X + 7.5 * s, rightC.Y + baseH * 0.55), 4.4 * s, 2.4 * s);
        }

        // 动态嘴型（多彩模式用柔和点睛色；猫咪加粉嫩小鼻尖）
        double mx = faceX + _core.Ex.Value * 3.8 * s, my = faceY + baseH * 0.66 + _core.Ey.Value * 3 * s;
        if (Style == "cat")
        {
            dc.DrawEllipse(RenderKit.BrushOf(petSecondary), null, new Point(mx, my - 2.3 * s), 1.55 * s, 1.15 * s);
        }
        Color mouthColor = ColorTheme == "white" ? eyeColor
            : Style == "frog" ? petAccent
            : Style == "cat" ? petSecondary
            : eyeColor;
        DrawMouth(dc, mx, my, s, mouthColor, m, now);

        // 猫咪胡须（嘴角两侧各两根，随暖金点睛色）
        if (Style == "cat")
        {
            var wp = RenderKit.PenOf(petAccent, 1.1 * s, 0.72 * alpha);
            foreach (int side in TwoSides)
            {
                double wx = faceX + side * (gap / 2 + baseW + 3 * s);
                dc.DrawLine(wp, new Point(wx, my - 2.5 * s), new Point(wx + side * 6 * s, my - 4 * s));
                dc.DrawLine(wp, new Point(wx, my + 0.5 * s), new Point(wx + side * 6 * s, my + 1.5 * s));
            }
        }
    }

    private static void DrawContextEffects(DrawingContext dc, Point lp, Point rp, double s, double alpha,
        Color eyeColor, Color pink, Color accentColor, bool lightBg, string m, double now)
    {
        if (m == "hot")
        {
            double fall = (now % 1.6) / 1.6;
            double dropX = rp.X + 8 * s, dropY = rp.Y - 12 * s + fall * 9 * s;
            var dropColor = Color.FromArgb((byte)(220 * alpha * (1 - fall * 0.4)), 130, 205, 255);
            var dropBrush = RenderKit.BrushOf(dropColor);
            dc.DrawEllipse(dropBrush, null, new Point(dropX, dropY), 2.2 * s, 2.4 * s);
            DrawSweatTipGeometry(dc, dropBrush, dropX, dropY, s);
        }
        else if (m == "sleepy")
        {
            for (int i = 0; i < 3; i++)
            {
                double zt = ((now / 2.4) + i * 0.33) % 1;
                double zx = rp.X + 12 * s + i * 5.5 * s + Math.Sin(now * 2 + i) * 1.2 * s;
                double zy = rp.Y - 12 * s - zt * 12 * s;
                double fontSize = Math.Round((6 + 4 * zt) * s * 2) / 2;
                byte a = (byte)(Math.Round(200 * alpha * (1 - zt * 0.5) / 16.0) * 16);
                var zt2 = RenderKit.Text("z", fontSize, Color.FromArgb(a, eyeColor.R, eyeColor.G, eyeColor.B), true, 1, translate: false);
                dc.DrawText(zt2, new Point(zx, zy));
            }
        }
        else if (m == "dizzy")
        {
            double midX = (lp.X + rp.X) * 0.5, topY = Math.Min(lp.Y, rp.Y) - 12.5 * s;
            for (int i = 0; i < 2; i++)
            {
                double a = now * 4.5 + i * Math.PI;
                double sx = midX + Math.Cos(a) * 10 * s;
                double sy = topY + Math.Sin(a) * 2.2 * s;
                DrawSparkle(dc, RenderKit.BrushOf(Color.FromArgb((byte)(210 * alpha), 255, 224, 120)),
                    sx, sy, 2.2 * s);
            }
        }
        else if (m == "love")
        {
            double t1 = (now * 0.9) % 1.0;
            double hx = rp.X + 9 * s + Math.Sin(now * 4) * 1.4 * s;
            double hy = rp.Y - 4 * s - t1 * 11 * s;
            var hc = Color.FromArgb((byte)(190 * alpha * (1 - t1)), pink.R, pink.G, pink.B);
            DrawHeart(dc, RenderKit.BrushOf(hc), hx, hy, (3.6 - 0.8 * t1) * s);
        }
        else if (m == "purr")
        {
            for (int i = 0; i < 2; i++)
            {
                double pt = ((now * 0.85) + i * 0.5) % 1.0;
                double baseX = i == 0 ? rp.X + 8.5 * s : lp.X - 8.5 * s;
                double hx = baseX + Math.Sin(now * 4.2 + i * 2.1) * 1.5 * s;
                double hy = Math.Min(lp.Y, rp.Y) - 2.0 * s - pt * 10.5 * s;
                var hc = Color.FromArgb((byte)(215 * alpha * (1 - pt * 0.85)), pink.R, pink.G, pink.B);
                DrawHeart(dc, RenderKit.BrushOf(hc), hx, hy, (3.8 - 0.9 * pt) * s);
            }
        }
        else if (m == "music")
        {
            var noteBase = lightBg ? Color.FromRgb(26, 122, 224) : Color.FromRgb(126, 214, 255);
            for (int i = 0; i < 2; i++)
            {
                double mt = ((now * 0.72) + i * 0.5) % 1.0;
                double nx = rp.X + (9.5 + i * 5.0) * s + Math.Sin(now * 3.8 + i * 1.8) * 1.6 * s;
                double ny = rp.Y - 7.5 * s - mt * 9.5 * s;
                double fs = Math.Max(5.5, Math.Round((7.5 + 1.5 * (1 - mt)) * s * 2) / 2);
                byte a = (byte)(Math.Round(225 * alpha * (1 - mt * 0.85) / 16.0) * 16);
                var noteFt = RenderKit.Text("♪", fs, Color.FromArgb(a, noteBase.R, noteBase.G, noteBase.B), true, 1, translate: false);
                dc.DrawText(noteFt, new Point(nx, ny));
            }
        }
        else if (m == "celebrate")
        {
            double midX = (lp.X + rp.X) * 0.5;
            double midY = (lp.Y + rp.Y) * 0.5 - 3.5 * s;
            ReadOnlySpan<Color> confetti = stackalloc Color[]
            {
                Color.FromRgb(255, 212, 74),
                Color.FromRgb(255, 108, 158),
                Color.FromRgb(82, 218, 255),
                Color.FromRgb(84, 232, 148),
            };
            for (int i = 0; i < 4; i++)
            {
                double ang = now * 3.6 + i * (Math.PI * 0.5);
                double rx = midX + Math.Cos(ang) * 15.5 * s;
                double ry = midY + Math.Sin(ang) * 8.2 * s;
                double tw = 0.75 + 0.30 * Math.Sin(now * 9.0 + i * 1.4);
                var cc = confetti[i];
                var col = Color.FromArgb((byte)(235 * alpha), cc.R, cc.G, cc.B);
                DrawSparkle(dc, RenderKit.BrushOf(col), rx, ry, 2.5 * s * tw);
            }
        }
        else if (m == "low_battery")
        {
            double pulse = 0.55 + 0.45 * Math.Sin(now * 3.2);
            var amber = lightBg ? Color.FromRgb(208, 118, 12) : Color.FromRgb(255, 178, 52);
            var pen = RenderKit.PenOf(Color.FromArgb((byte)(220 * alpha * pulse), amber.R, amber.G, amber.B), 1.0 * s);
            double bx = rp.X + 8.5 * s;
            double by = rp.Y - 4.0 * s;
            double bw = 8.4 * s, bh = 4.6 * s;
            dc.DrawRoundedRectangle(null, pen, RenderKit.SafeRect(bx, by, bw, bh), 1.1 * s, 1.1 * s);
            dc.DrawRoundedRectangle(RenderKit.BrushOf(Color.FromArgb((byte)(220 * alpha * pulse), amber.R, amber.G, amber.B)), null,
                RenderKit.SafeRect(bx + bw + 0.5 * s, by + bh * 0.28, 1.3 * s, bh * 0.44), 0.5 * s, 0.5 * s);
            dc.DrawRoundedRectangle(RenderKit.BrushOf(Color.FromArgb((byte)(235 * alpha * pulse), 255, 92, 68)), null,
                RenderKit.SafeRect(bx + 1.1 * s, by + 1.1 * s, Math.Max(1.4 * s, bw * 0.24), Math.Max(1.2 * s, bh - 2.2 * s)), 0.5 * s, 0.5 * s);
        }
        else if (m == "charging")
        {
            double pulse = 0.72 + 0.28 * Math.Sin(now * 6.5);
            double bx = rp.X + 11.5 * s;
            double by = rp.Y - 2.5 * s;
            var boltCol = lightBg ? Color.FromRgb(22, 162, 82) : Color.FromRgb(102, 245, 152);
            var glowCol = Color.FromArgb((byte)(110 * alpha * pulse), boltCol.R, boltCol.G, boltCol.B);
            dc.DrawEllipse(RenderKit.BrushOf(glowCol), null, new Point(bx, by), 4.4 * s, 4.4 * s);
            DrawBolt(dc, RenderKit.BrushOf(Color.FromArgb((byte)(245 * alpha), boltCol.R, boltCol.G, boltCol.B)), bx, by, 4.6 * s);
        }
        else if (m == "peek")
        {
            double tw = 0.65 + 0.35 * Math.Sin(now * 7.0);
            var sc = Color.FromArgb((byte)(215 * alpha * tw), accentColor.R, accentColor.G, accentColor.B);
            DrawSparkle(dc, RenderKit.BrushOf(sc), rp.X + 9.5 * s, rp.Y - 7.5 * s, 2.0 * s * tw);
        }
        else if (m == "star")
        {
            double tw = 0.6 + 0.4 * Math.Sin(now * 8);
            var sc = Color.FromArgb((byte)(195 * alpha * tw), 255, 235, 145);
            DrawSparkle(dc, RenderKit.BrushOf(sc), rp.X + 10 * s, rp.Y - 8 * s, 2.2 * s * tw);
        }
    }

    private void DrawMouth(DrawingContext dc, double mx, double my, double s, Color eyeColor, string m, double now)
    {
        var pen = RenderKit.PenOf(eyeColor, 1.8 * s);
        if (m == "surprise")
        {
            dc.DrawEllipse(null, pen, new Point(mx, my + 1.2 * s), 2.2 * s, 2.6 * s);
            return;
        }
        if (m == "sleepy")
        {
            double yawn = 0.5 + 0.5 * Math.Sin(now * 1.6);
            dc.DrawEllipse(null, pen, new Point(mx, my + 1.2 * s), 1.6 * s, (1.0 + 1.4 * yawn) * s);
            return;
        }
        string moodKey = m switch
        {
            "pout" or "low_battery" => "pout",
            "hot" or "dizzy" => "wave",
            "laugh" or "celebrate" => "laugh",
            _ when Style == "cat" && m is "default" or "happy" or "shy" or "wink" or "purr" or "music" => "cat",
            _ when Style == "frog" && m is "default" or "shy" or "focus" => "frog",
            _ => "smile",
        };
        int s20 = Math.Max(1, (int)Math.Round(s * 20));
        double qs = s20 * 0.05;
        var mk = (Style, moodKey, s20);
        if (!_mouthGeos.TryGetValue(mk, out var mouth))
        {
            if (_mouthGeos.Count > 64) _mouthGeos.Clear();
            mouth = new StreamGeometry();
            using (var ctx = mouth.Open())
            {
                double mw = Style == "frog" ? 13 * qs : 7 * qs;
                switch (moodKey)
                {
                    case "pout":
                        ctx.BeginFigure(new Point(-mw * 0.45, 2 * qs), false, false);
                        ctx.QuadraticBezierTo(new Point(0, -2.2 * qs), new Point(mw * 0.45, 2 * qs), true, false);
                        break;
                    case "wave":
                        ctx.BeginFigure(new Point(-mw * 0.5, 0.5 * qs), false, false);
                        ctx.QuadraticBezierTo(new Point(-mw * 0.25, -1.5 * qs), new Point(0, 0.5 * qs), true, false);
                        ctx.QuadraticBezierTo(new Point(mw * 0.25, 2.5 * qs), new Point(mw * 0.5, 0.5 * qs), true, false);
                        break;
                    case "cat":
                        ctx.BeginFigure(new Point(-mw * 0.52, -0.3 * qs), false, false);
                        ctx.QuadraticBezierTo(new Point(-mw * 0.26, 3.2 * qs), new Point(0, 0.2 * qs), true, false);
                        ctx.QuadraticBezierTo(new Point(mw * 0.26, 3.2 * qs), new Point(mw * 0.52, -0.3 * qs), true, false);
                        break;
                    case "frog":
                        ctx.BeginFigure(new Point(-mw / 2, 0), false, false);
                        ctx.LineTo(new Point(mw / 2, 0), true, false);
                        break;
                    default:
                        double depth = moodKey == "laugh" ? 7.8 * qs : 4.2 * qs;
                        ctx.BeginFigure(new Point(-mw / 2, 0), false, false);
                        ctx.QuadraticBezierTo(new Point(0, depth), new Point(mw / 2, 0), true, false);
                        break;
                }
            }
            mouth.Freeze();
            _mouthGeos[mk] = mouth;
        }
        dc.PushTransform(RenderKit.TranslateOf(mx, my));
        dc.DrawGeometry(null, pen, mouth);
        dc.Pop();
    }

    private void DrawGhost(DrawingContext dc, double cx, double cy, double baseW, double baseH,
        double s, double alpha, Color bodyColor, Color glow, Color cheekColor, Color pink, Color petAccent, bool lightBg, string mood, double blink, double ex, double ey, double now)
    {
        double w = baseW * 2.05, h = baseH * 1.15;
        double floatY = Math.Sin(now * 2.5) * 1.4 * s;
        double top = cy - h * 0.62 + floatY;
        double by = top + h * 0.62;

        // 梦幻外发光晕
        dc.DrawEllipse(GlowBrush(glow), null, new Point(cx, cy + floatY), w * 0.78, h * 0.85);

        int phase8 = ((int)Math.Floor((now * 4.5) / (Math.PI * 2.0) * 8.0) % 8 + 8) % 8;
        DrawGhostBodyGeometry(dc, RenderKit.BrushOf(Color.FromArgb((byte)(238 * alpha), bodyColor.R, bodyColor.G, bodyColor.B)),
            cx, by, w, h, s, phase8);

        // 幽灵粉嫩常驻小腮红
        if (ColorTheme != "white")
        {
            var gBlush = RenderKit.BrushOf(Color.FromArgb((byte)(135 * alpha), cheekColor.R, cheekColor.G, cheekColor.B));
            dc.DrawEllipse(gBlush, null, new Point(cx - w * 0.29 + ex * 1.8 * s, top + h * 0.56 + ey * 1.2 * s), 2.4 * s, 1.4 * s);
            dc.DrawEllipse(gBlush, null, new Point(cx + w * 0.29 + ex * 1.8 * s, top + h * 0.56 + ey * 1.2 * s), 2.4 * s, 1.4 * s);
        }

        double wide = Easing.Clamp(_core.Wide.Value, -0.3, 1);
        double erX = 2.2 * s * (1 + 0.15 * wide) * (1 + 0.2 * blink);
        double erY = Math.Max(0.8 * s, 2.2 * s * (1 + 0.2 * wide) * (1 - 0.85 * blink));
        double exo = ex * 3 * s, eyo = ey * 2.2 * s;
        // 幽灵眼/嘴墨色：根据幽灵身体明度自动选深墨色或纯白，确保浅色主题下深色幽灵也清晰可爱
        bool darkGhostBody = (0.299 * bodyColor.R + 0.587 * bodyColor.G + 0.114 * bodyColor.B) < 155;
        var darkInk = darkGhostBody
            ? Color.FromArgb((byte)(245 * alpha), 255, 255, 255)
            : Color.FromArgb((byte)(235 * alpha), 40, 46, 62);
        var inkPen = RenderKit.PenOf(darkInk, 1.3 * s);
        Point firstEye = default, lastEye = default;
        int idx = 0;
        foreach (int sd in TwoSides)
        {
            double rx = cx + sd * baseW * 0.48 + exo;
            double ry = top + h * 0.34 + eyo;
            if (idx++ == 0) firstEye = new Point(rx, ry);
            lastEye = new Point(rx, ry);
            if (mood is "sleepy" or "low_battery")
            {
                dc.DrawLine(inkPen, new Point(rx - erX, ry), new Point(rx + erX, ry));
            }
            else if (mood is "purr" or "celebrate")
            {
                DrawHappyArcGeometry(dc, inkPen, rx, ry + 0.4 * s, erX, erY * 1.2 + 0.4 * s);
            }
            else if (mood == "dizzy")
            {
                double ang = now * 5.0 * sd;
                double r = erX * 1.15;
                double c1 = Math.Cos(ang + Math.PI * 0.25) * r, s1 = Math.Sin(ang + Math.PI * 0.25) * r;
                double c2 = Math.Cos(ang + Math.PI * 0.75) * r, s2 = Math.Sin(ang + Math.PI * 0.75) * r;
                dc.DrawLine(inkPen, new Point(rx - c1, ry - s1), new Point(rx + c1, ry + s1));
                dc.DrawLine(inkPen, new Point(rx - c2, ry - s2), new Point(rx + c2, ry + s2));
            }
            else if (mood == "love")
            {
                double beat = Math.Pow(Math.Max(0, Math.Sin(now * 4.5)), 4) * 0.14;
                DrawHeart(dc, RenderKit.BrushOf(pink), rx, ry, 5.2 * s * (1 + beat));
            }
            else if (mood == "star")
            {
                double tw = 0.85 + 0.25 * Math.Sin(now * 9.0);
                DrawSparkle(dc, RenderKit.BrushOf(darkInk), rx, ry, 2.8 * s * tw);
            }
            else if (mood == "squint")
            {
                int d = -sd; double k = 2.0 * s;
                dc.DrawLine(inkPen, new Point(rx - d * k, ry - k), new Point(rx + d * k, ry));
                dc.DrawLine(inkPen, new Point(rx + d * k, ry), new Point(rx - d * k, ry + k));
            }
            else
            {
                dc.DrawEllipse(RenderKit.BrushOf(darkInk), null, new Point(rx, ry), erX, erY);
            }
        }

        double bl = Easing.Clamp(_core.Blush.Value, 0, 1);
        if (bl > 0.02)
        {
            var blushBrush = RenderKit.BrushOf(Color.FromArgb((byte)(150 * bl * alpha), 255, 124, 162));
            dc.DrawEllipse(blushBrush, null, new Point(cx - baseW * 0.65 + exo, top + h * 0.48 + eyo), 2.8 * s, 1.5 * s);
            dc.DrawEllipse(blushBrush, null, new Point(cx + baseW * 0.65 + exo, top + h * 0.48 + eyo), 2.8 * s, 1.5 * s);
        }

        if (mood == "surprise")
        {
            dc.DrawEllipse(null, inkPen, new Point(cx + exo, top + h * 0.50 + eyo), 1.6 * s, 2.0 * s);
        }
        else
        {
            int mouthKind = mood is "pout" or "low_battery" ? -1 : mood is "laugh" or "celebrate" ? 1 : 0;
            DrawGhostMouthGeometry(dc, inkPen, cx + exo, top + h * 0.49 + eyo, s, mouthKind);
        }

        DrawContextEffects(dc, firstEye, new Point(lastEye.X + 4 * s, lastEye.Y), s, alpha, bodyColor, pink, AccentColor, lightBg, mood, now);

        if (!string.IsNullOrEmpty(EffectiveAccessory) && EffectiveAccessory != "none")
        {
            double eyeMidY = top + h * 0.34 + eyo;
            DrawAccessory(dc, EffectiveAccessory, cx + ex * 2.2 * s, top + 0.5 * s, eyeMidY, baseW * 1.55, s, alpha, petAccent, lightBg, now, isMono: false);
        }
    }

    private static void DrawAccessory(DrawingContext dc, string accessory, double ax, double headTopY,
        double eyeMidY, double eyeSpan, double s, double alpha, Color petAccent, bool lightBg, double now, bool isMono)
    {
        static Color A(byte a, Color c) => Color.FromArgb(a, c.R, c.G, c.B);
        byte aFull = (byte)(245 * alpha);

        switch (accessory)
        {
            case "sprout":
            {
                var stemCol = lightBg ? Color.FromRgb(26, 146, 70) : Color.FromRgb(74, 224, 118);
                var leafCol = lightBg ? Color.FromRgb(36, 172, 84) : Color.FromRgb(108, 244, 138);
                double sway = Math.Sin(now * 2.8) * 0.7 * s;
                double baseY = headTopY + 0.5 * s;
                double tipX = ax + sway;
                double tipY = baseY - 5.2 * s;
                dc.DrawLine(RenderKit.PenOf(A(aFull, stemCol), 1.35 * s), new Point(ax, baseY), new Point(tipX, tipY));
                dc.DrawEllipse(RenderKit.BrushOf(A(aFull, leafCol)), null, new Point(tipX - 2.6 * s, tipY - 0.3 * s), 2.6 * s, 1.45 * s);
                dc.DrawEllipse(RenderKit.BrushOf(A(aFull, stemCol)), null, new Point(tipX + 2.4 * s, tipY - 0.9 * s), 2.3 * s, 1.35 * s);
                break;
            }

            case "bow":
            {
                var bowCol = lightBg ? Color.FromRgb(224, 64, 118) : Color.FromRgb(255, 108, 158);
                var knotCol = lightBg ? Color.FromRgb(192, 42, 92) : Color.FromRgb(255, 166, 198);
                double bx = ax + (isMono ? 4.2 : 6.4) * s;
                double by = headTopY - 1.2 * s;
                DrawBowGeometry(dc, RenderKit.BrushOf(A(aFull, bowCol)), bx, by, s);
                dc.DrawEllipse(RenderKit.BrushOf(A(aFull, knotCol)), null, new Point(bx, by), 1.65 * s, 1.65 * s);
                break;
            }

            case "headphones":
            {
                var bandCol = lightBg ? Color.FromRgb(42, 52, 74) : Color.FromRgb(210, 224, 246);
                var cupCol = lightBg ? Color.FromRgb(32, 42, 62) : Color.FromRgb(56, 66, 88);
                var rimCol = A(aFull, petAccent);
                double earOff = Math.Max(10.5 * s, eyeSpan * 0.5 + 3.2 * s);
                double anchorY = eyeMidY - 1.2 * s;
                double bandTop = Math.Min(headTopY - 3.6 * s, eyeMidY - 9.5 * s);
                double archH = Math.Max(4.0 * s, anchorY - (bandTop - 4.2 * s));
                DrawHeadphoneBandGeometry(dc, RenderKit.PenOf(A(aFull, bandCol), 1.65 * s), ax, anchorY, earOff, archH);

                double cw = 3.2 * s, ch = 7.4 * s;
                foreach (int sd in TwoSides)
                {
                    double ex = ax + sd * earOff;
                    var cup = RenderKit.SafeRect(ex - cw * 0.5, eyeMidY - ch * 0.5, cw, ch);
                    dc.DrawRoundedRectangle(RenderKit.BrushOf(A(aFull, cupCol)), RenderKit.PenOf(rimCol, 0.95 * s), cup, 1.5 * s, 1.5 * s);
                }
                break;
            }

            case "sunglasses":
            {
                var lensCol = lightBg ? Color.FromRgb(24, 30, 44) : Color.FromRgb(16, 20, 30);
                var frameCol = lightBg ? Color.FromRgb(58, 68, 92) : Color.FromRgb(185, 205, 235);
                var glintPen = RenderKit.PenOf(Color.FromArgb((byte)(155 * alpha), 255, 255, 255), 0.9 * s);
                if (isMono)
                {
                    double vw = Math.Max(15 * s, eyeSpan * 1.08), vh = 7.2 * s;
                    var vr = RenderKit.SafeRect(ax - vw * 0.5, eyeMidY - vh * 0.5, vw, vh);
                    dc.DrawRoundedRectangle(RenderKit.BrushOf(A((byte)(232 * alpha), lensCol)), RenderKit.PenOf(A(aFull, frameCol), 1.05 * s), vr, 2.2 * s, 2.2 * s);
                    dc.DrawLine(glintPen, new Point(vr.X + 2.4 * s, vr.Bottom - 1.8 * s), new Point(vr.X + 5.6 * s, vr.Y + 1.6 * s));
                }
                else
                {
                    double lw = Math.Max(9.6 * s, eyeSpan * 0.44);
                    double lh = 6.8 * s;
                    double off = Math.Max(5.8 * s, eyeSpan * 0.28);
                    var framePen = RenderKit.PenOf(A(aFull, frameCol), 1.0 * s);
                    var lensBrush = RenderKit.BrushOf(A((byte)(232 * alpha), lensCol));
                    var lRect = RenderKit.SafeRect(ax - off - lw * 0.5, eyeMidY - lh * 0.5, lw, lh);
                    var rRect = RenderKit.SafeRect(ax + off - lw * 0.5, eyeMidY - lh * 0.5, lw, lh);
                    dc.DrawLine(framePen, new Point(lRect.Right - 0.5 * s, eyeMidY - 0.8 * s), new Point(rRect.Left + 0.5 * s, eyeMidY - 0.8 * s));
                    dc.DrawRoundedRectangle(lensBrush, framePen, lRect, 2.0 * s, 2.0 * s);
                    dc.DrawRoundedRectangle(lensBrush, framePen, rRect, 2.0 * s, 2.0 * s);
                    dc.DrawLine(glintPen, new Point(lRect.X + 1.8 * s, lRect.Bottom - 1.8 * s), new Point(lRect.X + 4.4 * s, lRect.Y + 1.5 * s));
                    dc.DrawLine(glintPen, new Point(rRect.X + 1.8 * s, rRect.Bottom - 1.8 * s), new Point(rRect.X + 4.4 * s, rRect.Y + 1.5 * s));
                }
                break;
            }

            case "crown":
            {
                var gold = lightBg ? Color.FromRgb(226, 158, 18) : Color.FromRgb(255, 212, 74);
                var rim = lightBg ? Color.FromRgb(166, 104, 8) : Color.FromRgb(245, 168, 32);
                double cy = headTopY - 0.6 * s;
                DrawCrownGeometry(dc, RenderKit.BrushOf(A(aFull, gold)), RenderKit.PenOf(A(aFull, rim), 0.85 * s), ax, cy, s);
                dc.DrawEllipse(RenderKit.BrushOf(Color.FromArgb(aFull, 255, 86, 132)), null, new Point(ax, cy - 1.8 * s), 1.15 * s, 1.15 * s);
                break;
            }

            case "halo":
            {
                double hoverY = headTopY - 4.4 * s + Math.Sin(now * 3.0) * 0.55 * s;
                var gold = lightBg ? Color.FromRgb(224, 154, 16) : Color.FromRgb(255, 224, 108);
                dc.DrawEllipse(null, RenderKit.PenOf(Color.FromArgb((byte)(95 * alpha), gold.R, gold.G, gold.B), 3.0 * s),
                    new Point(ax, hoverY), 7.2 * s, 1.95 * s);
                dc.DrawEllipse(null, RenderKit.PenOf(A(aFull, gold), 1.35 * s),
                    new Point(ax, hoverY), 7.2 * s, 1.95 * s);
                break;
            }
        }
    }

    private static void DrawBolt(DrawingContext dc, Brush brush, double cx, double cy, double size)
    {
        int q = Math.Max(1, (int)Math.Round(size * 4));
        if (!_boltGeos.TryGetValue(q, out var g))
        {
            if (_boltGeos.Count > 64) _boltGeos.Clear();
            double r = q * 0.25;
            g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(r * 0.18, -r), true, true);
                c.LineTo(new Point(-r * 0.62, r * 0.08), true, false);
                c.LineTo(new Point(-r * 0.02, r * 0.08), true, false);
                c.LineTo(new Point(-r * 0.24, r), true, false);
                c.LineTo(new Point(r * 0.62, -r * 0.10), true, false);
                c.LineTo(new Point(r * 0.04, -r * 0.10), true, false);
            }
            g.Freeze();
            _boltGeos[q] = g;
        }
        dc.PushTransform(RenderKit.TranslateOf(cx, cy));
        dc.DrawGeometry(brush, null, g);
        dc.Pop();
    }

    private static void DrawCrownGeometry(DrawingContext dc, Brush fill, Pen stroke, double cx, double baseY, double s)
    {
        int q = Math.Max(1, (int)Math.Round(s * 20));
        if (!_crownGeos.TryGetValue(q, out var g))
        {
            if (_crownGeos.Count > 64) _crownGeos.Clear();
            double qs = q * 0.05;
            g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(-5.2 * qs, 0), true, true);
                c.LineTo(new Point(-5.8 * qs, -4.4 * qs), true, false);
                c.LineTo(new Point(-2.4 * qs, -2.0 * qs), true, false);
                c.LineTo(new Point(0, -5.4 * qs), true, false);
                c.LineTo(new Point(2.4 * qs, -2.0 * qs), true, false);
                c.LineTo(new Point(5.8 * qs, -4.4 * qs), true, false);
                c.LineTo(new Point(5.2 * qs, 0), true, false);
            }
            g.Freeze();
            _crownGeos[q] = g;
        }
        dc.PushTransform(RenderKit.TranslateOf(cx, baseY));
        dc.DrawGeometry(fill, stroke, g);
        dc.Pop();
    }

    private static void DrawBowGeometry(DrawingContext dc, Brush fill, double cx, double cy, double s)
    {
        int q = Math.Max(1, (int)Math.Round(s * 20));
        if (!_bowGeos.TryGetValue(q, out var g))
        {
            if (_bowGeos.Count > 64) _bowGeos.Clear();
            double qs = q * 0.05;
            g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(0, 0), true, true);
                c.LineTo(new Point(-4.6 * qs, -2.8 * qs), true, false);
                c.LineTo(new Point(-4.6 * qs, 2.8 * qs), true, false);
                c.BeginFigure(new Point(0, 0), true, true);
                c.LineTo(new Point(4.6 * qs, -2.8 * qs), true, false);
                c.LineTo(new Point(4.6 * qs, 2.8 * qs), true, false);
            }
            g.Freeze();
            _bowGeos[q] = g;
        }
        dc.PushTransform(RenderKit.TranslateOf(cx, cy));
        dc.DrawGeometry(fill, null, g);
        dc.Pop();
    }

    private static void DrawHappyArcGeometry(DrawingContext dc, Pen stroke, double cx, double baseY, double halfW, double lift)
    {
        int hw4 = Math.Max(4, (int)Math.Round(halfW * 4));
        int l4 = Math.Max(4, (int)Math.Round(lift * 4));
        var k = (hw4, l4);
        if (!_happyArcGeos.TryGetValue(k, out var g))
        {
            if (_happyArcGeos.Count > 64) _happyArcGeos.Clear();
            double hw = hw4 * 0.25;
            double lf = l4 * 0.25;
            g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(-hw, 0), false, false);
                c.QuadraticBezierTo(new Point(0, -lf), new Point(hw, 0), true, false);
            }
            g.Freeze();
            _happyArcGeos[k] = g;
        }
        dc.PushTransform(RenderKit.TranslateOf(cx, baseY));
        dc.DrawGeometry(null, stroke, g);
        dc.Pop();
    }

    private static void DrawHeadphoneBandGeometry(DrawingContext dc, Pen stroke, double cx, double anchorY, double earOff, double archH)
    {
        int eo4 = Math.Max(4, (int)Math.Round(earOff * 4));
        int ah4 = Math.Max(4, (int)Math.Round(archH * 4));
        var k = (eo4, ah4);
        if (!_headphoneBandGeos.TryGetValue(k, out var g))
        {
            if (_headphoneBandGeos.Count > 64) _headphoneBandGeos.Clear();
            double eo = eo4 * 0.25;
            double ah = ah4 * 0.25;
            g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(-eo, 0), false, false);
                c.QuadraticBezierTo(new Point(0, -ah), new Point(eo, 0), true, false);
            }
            g.Freeze();
            _headphoneBandGeos[k] = g;
        }
        dc.PushTransform(RenderKit.TranslateOf(cx, anchorY));
        dc.DrawGeometry(null, stroke, g);
        dc.Pop();
    }

    private static void DrawHeart(DrawingContext dc, Brush brush, double cx, double cy, double size)
    {
        int q = Math.Max(1, (int)Math.Round(size * 4));
        if (!_heartGeos.TryGetValue(q, out var g))
        {
            if (_heartGeos.Count > 64) _heartGeos.Clear();
            double w = q * 0.25;
            g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(0, w * 0.42), true, true);
                c.BezierTo(new Point(-w * 0.9, -w * 0.05), new Point(-w * 0.45, -w * 0.75), new Point(0, -w * 0.28), true, false);
                c.BezierTo(new Point(w * 0.45, -w * 0.75), new Point(w * 0.9, -w * 0.05), new Point(0, w * 0.42), true, false);
            }
            g.Freeze();
            _heartGeos[q] = g;
        }
        dc.PushTransform(RenderKit.TranslateOf(cx, cy));
        dc.DrawGeometry(brush, null, g);
        dc.Pop();
    }

    private static void DrawSparkle(DrawingContext dc, Brush brush, double cx, double cy, double r)
    {
        int q = Math.Max(1, (int)Math.Round(r * 4));
        if (!_sparkleGeos.TryGetValue(q, out var g))
        {
            if (_sparkleGeos.Count > 64) _sparkleGeos.Clear();
            double qr = q * 0.25;
            g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(0, -qr), true, true);
                c.QuadraticBezierTo(new Point(0, 0), new Point(qr, 0), true, false);
                c.QuadraticBezierTo(new Point(0, 0), new Point(0, qr), true, false);
                c.QuadraticBezierTo(new Point(0, 0), new Point(-qr, 0), true, false);
                c.QuadraticBezierTo(new Point(0, 0), new Point(0, -qr), true, false);
            }
            g.Freeze();
            _sparkleGeos[q] = g;
        }
        dc.PushTransform(RenderKit.TranslateOf(cx, cy));
        dc.DrawGeometry(brush, null, g);
        dc.Pop();
    }

    private static void DrawCatEarGeometry(DrawingContext dc, Brush outerBrush, Brush innerBrush,
        double anchorX, double anchorY, double w, double s, double twitch)
    {
        int w4 = Math.Max(4, (int)Math.Round(w * 4));
        int s20 = Math.Max(1, (int)Math.Round(s * 20));
        int t4 = (int)Math.Round(twitch * 4);
        var key = (w4, s20, t4);
        if (!_catEarGeos.TryGetValue(key, out var pair))
        {
            if (_catEarGeos.Count > 64) _catEarGeos.Clear();
            double qw = w4 * 0.25;
            double qs = s20 * 0.05;
            double qt = t4 * 0.25;
            double eBaseL = -qw * 0.55;
            double eBaseR = -qw * 0.06;
            double eTipX = -qw * 0.32 + qt;
            double eTipY = -6.2 * qs - Math.Abs(qt) * 0.5;

            var outer = new StreamGeometry();
            using (var ctx = outer.Open())
            {
                ctx.BeginFigure(new Point(eBaseL, 2 * qs), true, true);
                ctx.LineTo(new Point(eBaseR, 1 * qs), true, false);
                ctx.LineTo(new Point(eTipX, eTipY), true, false);
            }
            outer.Freeze();

            var inner = new StreamGeometry();
            using (var ictx = inner.Open())
            {
                ictx.BeginFigure(new Point(eBaseL + (eBaseR - eBaseL) * 0.24, 0.9 * qs), true, true);
                ictx.LineTo(new Point(eBaseR - (eBaseR - eBaseL) * 0.20, 0.4 * qs), true, false);
                ictx.LineTo(new Point(eTipX, eTipY + 2.4 * qs), true, false);
            }
            inner.Freeze();
            pair = (outer, inner);
            _catEarGeos[key] = pair;
        }
        dc.PushTransform(RenderKit.TranslateOf(anchorX, anchorY));
        dc.DrawGeometry(outerBrush, null, pair.Outer);
        dc.DrawGeometry(innerBrush, null, pair.Inner);
        dc.Pop();
    }

    private static void DrawSquintChevron(DrawingContext dc, Pen stroke, double rx, double ry, int dir, double k)
    {
        int d = dir < 0 ? -1 : 1;
        int k4 = Math.Max(2, (int)Math.Round(k * 4));
        var key = (d, k4);
        if (!_squintGeos.TryGetValue(key, out var g))
        {
            if (_squintGeos.Count > 64) _squintGeos.Clear();
            double qk = k4 * 0.25;
            g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(-d * qk, -qk), false, false);
                ctx.LineTo(new Point(d * qk, 0), true, false);
                ctx.LineTo(new Point(-d * qk, qk), true, false);
            }
            g.Freeze();
            _squintGeos[key] = g;
        }
        dc.PushTransform(RenderKit.TranslateOf(rx, ry));
        dc.DrawGeometry(null, stroke, g);
        dc.Pop();
    }

    private static void DrawSweatTipGeometry(DrawingContext dc, Brush brush, double dropX, double dropY, double s)
    {
        int s20 = Math.Max(1, (int)Math.Round(s * 20));
        if (!_sweatTipGeos.TryGetValue(s20, out var g))
        {
            if (_sweatTipGeos.Count > 64) _sweatTipGeos.Clear();
            double qs = s20 * 0.05;
            g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(0, -5 * qs), true, true);
                ctx.LineTo(new Point(-1.9 * qs, -0.8 * qs), true, false);
                ctx.LineTo(new Point(1.9 * qs, -0.8 * qs), true, false);
            }
            g.Freeze();
            _sweatTipGeos[s20] = g;
        }
        dc.PushTransform(RenderKit.TranslateOf(dropX, dropY));
        dc.DrawGeometry(brush, null, g);
        dc.Pop();
    }

    private static void DrawGhostBodyGeometry(DrawingContext dc, Brush brush, double cx, double by,
        double w, double h, double s, int phase8)
    {
        int w4 = Math.Max(4, (int)Math.Round(w * 4));
        int h4 = Math.Max(4, (int)Math.Round(h * 4));
        int s20 = Math.Max(1, (int)Math.Round(s * 20));
        var key = (w4, h4, s20, phase8);
        if (!_ghostBodyGeos.TryGetValue(key, out var g))
        {
            if (_ghostBodyGeos.Count > 64) _ghostBodyGeos.Clear();
            double qw = w4 * 0.25;
            double qh = h4 * 0.25;
            double qs = s20 * 0.05;
            double phaseRad = phase8 * (Math.PI * 2.0 / 8.0);
            g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(-qw / 2, 0), true, true);
                c.ArcTo(new Point(qw / 2, 0), new Size(qw / 2, qh * 0.62), 0, false, SweepDirection.Clockwise, true, false);
                double seg = qw / 3.0;
                for (int i = 0; i < 3; i++)
                {
                    double xEnd = qw / 2 - (i + 1) * seg;
                    double waveY = Math.Sin(phaseRad + i * 1.6) * 1.1 * qs;
                    c.ArcTo(new Point(xEnd, i == 2 ? 0 : waveY), new Size(seg / 2, seg * 0.42), 0, false, SweepDirection.Clockwise, true, false);
                }
            }
            g.Freeze();
            _ghostBodyGeos[key] = g;
        }
        dc.PushTransform(RenderKit.TranslateOf(cx, by));
        dc.DrawGeometry(brush, null, g);
        dc.Pop();
    }

    private static void DrawGhostMouthGeometry(DrawingContext dc, Pen stroke, double mx, double my, double s, int kind)
    {
        int s20 = Math.Max(1, (int)Math.Round(s * 20));
        var key = (kind, s20);
        if (!_ghostMouthGeos.TryGetValue(key, out var g))
        {
            if (_ghostMouthGeos.Count > 64) _ghostMouthGeos.Clear();
            double qs = s20 * 0.05;
            double mw = 3.4 * qs;
            double depth = kind < 0 ? -2.2 : kind > 0 ? 4.2 : 2.6;
            g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(-mw / 2, 0), false, false);
                c.QuadraticBezierTo(new Point(0, depth * qs), new Point(mw / 2, 0), true, false);
            }
            g.Freeze();
            _ghostMouthGeos[key] = g;
        }
        dc.PushTransform(RenderKit.TranslateOf(mx, my));
        dc.DrawGeometry(null, stroke, g);
        dc.Pop();
    }
}
