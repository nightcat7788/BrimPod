using Avalonia;
using Avalonia.Media;
using Island.App.Animation;

namespace Island.Avalonia;

/// <summary>
/// 发光双眼小形象（Avalonia 版，与 Windows 版 PetFace 同源）：
/// 弹簧驱动视线/眼睑/挤压回弹/表情；8 种款式；
/// 情境：高温流汗、磁盘打满晕眩、深夜困倦 Zzz；点击连环反应。
/// </summary>
public sealed class PetFaceAv
{
    // ---- 分配热点缓存（pet 视图用 ImmutableRadialGradientBrush，零合成器引用计数开销）----
    private static readonly Dictionary<uint, global::Avalonia.Media.Immutable.ImmutableRadialGradientBrush> _glowBrushes = new();
    private static readonly Dictionary<(string Style, string MoodKey, int Scale20), StreamGeometry> _mouthGeos = new();
    private static readonly Dictionary<(int W20, int H20), StreamGeometry> _happyArcGeos = new();
    private static readonly StreamGeometry _unitHeart = CreateUnitHeart();
    private static readonly StreamGeometry _unitSparkle = CreateUnitSparkle();
    private static readonly StreamGeometry _unitBolt = CreateUnitBolt();
    private static readonly StreamGeometry _unitCrown = CreateUnitCrown();
    private static readonly StreamGeometry _unitLeaf = CreateUnitLeaf();
    private static readonly StreamGeometry _unitDrop = CreateUnitDrop();
    private static readonly StreamGeometry _unitBowWing = CreateUnitBowWing();
    private static readonly StreamGeometry _unitNote = CreateUnitNote();
    private static global::Avalonia.Media.Immutable.ImmutableRadialGradientBrush GlowBrush(Color glow)
    {
        // alpha 按 8 级量化避免渐变透明度动画撑爆缓存
        byte qa = (byte)(glow.A & 0xF8);
        uint k = (uint)(qa << 24 | glow.R << 16 | glow.G << 8 | glow.B);
        if (_glowBrushes.TryGetValue(k, out var b)) return b;
        var qc = Color.FromArgb(qa, glow.R, glow.G, glow.B);
        b = new global::Avalonia.Media.Immutable.ImmutableRadialGradientBrush(
            new[]
            {
                new global::Avalonia.Media.Immutable.ImmutableGradientStop(0, qc),
                new global::Avalonia.Media.Immutable.ImmutableGradientStop(1, Colors.Transparent),
            },
            center: new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            gradientOrigin: new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            radiusX: new RelativeScalar(0.5, RelativeUnit.Relative),
            radiusY: new RelativeScalar(0.5, RelativeUnit.Relative));
        if (_glowBrushes.Count > 64) _glowBrushes.Clear();
        return _glowBrushes[k] = b;
    }

    private static readonly string[] Moods = { "happy", "wink", "love", "star", "shy", "pout", "squint", "laugh" };
    private static readonly int[] TwoSides = { -1, 1 };
    private static readonly int[] OneSide = { 0 };

    private readonly Spring _ex = new(0, 140, 0.8, 0.01);
    private readonly Spring _ey = new(0, 140, 0.8, 0.01);
    private readonly Spring _lh = new(0, 160, 0.75, 0.003);
    private readonly Spring _rh = new(0, 160, 0.75, 0.003);
    private readonly Spring _tired = new(0, 60, 1.0, 0.003);
    private readonly Spring _wide = new(0, 220, 0.45, 0.003);
    private readonly Spring _morph = new(0, 200, 0.7, 0.003);
    private readonly Spring _blush = new(0, 120, 0.9, 0.003);
    private readonly Spring _squash = new(0, 260, 0.45, 0.003);
    // 所有弹簧一次性建数组，Step 时不再每帧 new[]
    private readonly Spring[] _springs;
    public PetFaceAv() { _springs = new[] { _ex, _ey, _lh, _rh, _tired, _wide, _morph, _blush, _squash }; }

    private string _mood = "default";
    private string _lastMood = "";
    private bool _near;
    private double _lastAttention = Now;
    private double _surpriseUntil = 0;
    private string _reactMood = "surprise";
    private double _blinkAt = Now + 2.5;
    private bool _doubleBlink;
    private double _nextIdleGlance = Now + 2.2;
    private double _idleGlanceUntil;
    private double _idleLookX, _idleLookY;
    private double _nextIdleWink = Now + Random.Shared.NextDouble() * 10 + 5;
    private double _idleWinkUntil;
    private double _t = Now;

    public double Spread { get; set; }
    public string Style { get; set; } = "classic";
    /// <summary>配色主题：vivid（默认每款专属多彩）/ accent（跟随主题色）/ sakura / ice / mint / amber / violet / coral / white。</summary>
    public string ColorTheme { get; set; } = "vivid";
    /// <summary>宿主主题强调色（用于 accent 配色与光晕融合）。</summary>
    public Color AccentColor { get; set; } = Color.FromRgb(0x0A, 0x84, 0xFF);

    /// <summary>可选的小形象配色主题（与 Windows 版 SettingsWindow 100% 对齐）。</summary>
    public static readonly (string Id, string Label)[] ColorThemes =
    {
        ("vivid", "多彩默认（款式专属）"),
        ("accent", "跟随主题色"),
        ("sakura", "樱花粉"),
        ("ice", "冰晶蓝"),
        ("mint", "薄荷绿"),
        ("amber", "琥珀金"),
        ("violet", "霓虹紫"),
        ("coral", "珊瑚橙"),
        ("white", "极简纯白"),
    };

    /// <summary>
    /// 可选的小形象款式（id / 中文名）。菜单、设置项与文档共用这一份，
    /// 避免三处各写一遍走偏。
    /// </summary>
    public static readonly (string Id, string Label)[] Styles =
    {
        ("classic", "经典双眼"),
        ("mono", "独眼"),
        ("cat", "猫咪"),
        ("robot", "机器人"),
        ("pixel", "像素"),
        ("alien", "外星人"),
        ("ghost", "幽灵"),
        ("frog", "青蛙"),
    };

    // 情境（宿主每秒注入）
    public double? CpuTemp { get; set; }
    public double DiskActive { get; set; }
    /// <summary>宠物伙伴引擎驱动的当前心情（非空且非 default 时优先展示；null 时回退到既有悬停/情境逻辑）。</summary>
    public string? CompanionMood { get; set; }
    /// <summary>当前生效的纯矢量小配饰 ID（none / sprout / bow / headphones / sunglasses / crown / halo）。</summary>
    public string EffectiveAccessory { get; set; } = "none";
    /// <summary>悬停轻抚呼噜强度 [0..1]。</summary>
    public double PurrIntensity { get; set; }
    /// <summary>倒计时完成庆祝强度 [0..1]。</summary>
    public double CelebrateIntensity { get; set; }
    /// <summary>剪贴板/输入法好奇探头强度 [0..1]。</summary>
    public double PeekIntensity { get; set; }
    /// <summary>眼睑遮罩色 = 本体表面色（宿主每帧注入，跟随主题）。</summary>
    public Color SurfaceColor { get; set; } = Color.FromRgb(16, 18, 24);
    /// <summary>纯透明桌面悬浮模式：禁用不透明表面色眼睑遮罩块，改用真实裁剪/发光弯月笑眼并叠加柔和深色背光晕。</summary>
    public bool TransparentBackdrop { get; set; }

    private static double Now => Environment.TickCount64 / 1000.0;

    private Point _lastLook = new(double.NaN, double.NaN);

    /// <summary>
    /// 当前是否处于高频交互/眨眼/扫视/弹簧运动中；完全静止慢呼吸时宿主可降至 10fps 省电。
    /// 视线跟随只在指针真的在移动时才算活跃，避免鼠标静止在屏幕中央时常驻 30fps。
    /// </summary>
    public bool IsActiveAnimation(Point look, bool near)
    {
        double now = Now;
        bool lookMoved = Math.Abs(look.X - _lastLook.X) > 0.5 || Math.Abs(look.Y - _lastLook.Y) > 0.5;
        _lastLook = look;
        bool tracking = lookMoved && Math.Abs(look.X) <= 420;
        if (near || tracking || now < _surpriseUntil || now < _idleGlanceUntil || now < _idleWinkUntil)
            return true;
        if (PurrIntensity > 0.01 || CelebrateIntensity > 0.01 || PeekIntensity > 0.01)
            return true;
        string mood = CurrentMood(now, near);
        if (mood is "purr" or "music" or "celebrate" or "charging" or "peek" or "hot" or "dizzy"
            or "laugh" or "love" or "star" or "surprise")
            return true;
        if (string.IsNullOrEmpty(CompanionMood) && (CpuTemp is >= 85 || DiskActive >= 95))
            return true;
        double dur = 0.16 + 0.18 * Easing.Clamp(_tired.Value, 0, 1);
        if (now >= _blinkAt - 0.06 && now < _blinkAt + dur + 0.06)
            return true;
        foreach (var sp in _springs)
            if (!sp.AtRest) return true;
        return false;
    }

    public void React(string kind = "surprise")
    {
        double now = Now;
        _lastAttention = now;
        switch (kind)
        {
            case "surprise":
                _reactMood = now < _surpriseUntil
                    ? _reactMood switch { "surprise" => "laugh", "laugh" => "love", "love" => "star", _ => "surprise" }
                    : "surprise";
                _surpriseUntil = now + 1.4;
                _wide.Kick(9);
                _squash.Kick(-7.5);
                break;
            case "purr":
                _squash.Kick(-4.8);
                break;
            case "feed":
                _wide.Kick(5.5);
                _squash.Kick(-6.5);
                break;
            case "play":
                _wide.Kick(8.0);
                _squash.Kick(-7.0);
                break;
            case "peek":
                _wide.Kick(4.2);
                _squash.Kick(-3.0);
                break;
        }
    }

    private void PickMood()
    {
        int idx = Random.Shared.Next(Moods.Length - 1);
        string pick = Moods[idx];
        if (pick == _lastMood) pick = Moods[^1];
        _mood = pick;
        _lastMood = pick;
    }

    private string CurrentMood(double now, bool near)
    {
        if (!string.IsNullOrEmpty(CompanionMood))
        {
            if (CompanionMood != "default") return CompanionMood;
            if (now < _surpriseUntil) return _reactMood;
            if (near) return _mood;
            if (now < _idleWinkUntil) return "wink";
            return "default";
        }
        if (now < _surpriseUntil) return _reactMood;
        if (near) return _mood;
        if (CpuTemp is >= 85) return "hot";
        if (DiskActive >= 95) return "dizzy";
        if ((DateTime.Now.Hour >= 23 || DateTime.Now.Hour < 6) && now - _lastAttention > 30) return "sleepy";
        if (now < _idleWinkUntil) return "wink";
        return "default";
    }

    private double Step(Point look, bool near)
    {
        double now = Now;
        double dt = Math.Clamp(now - _t, 0.001, 0.05);
        _t = now;
        if (near && !_near)
        {
            PickMood();
            _squash.Kick(-4.2);
        }
        else if (!near && _near) _mood = "default";
        _near = near;
        if (near) _lastAttention = now;

        // 安静时偶尔做一次短促扫视，然后自然回到正前方，避免一直机械地左右摆动。
        if (!near && now >= _nextIdleGlance)
        {
            _idleLookX = Random.Shared.NextDouble() * 1.2 - 0.6;
            _idleLookY = Random.Shared.NextDouble() * 0.56 - 0.28;
            _idleGlanceUntil = now + 0.22 + Random.Shared.NextDouble() * 0.28;
            _nextIdleGlance = now + 3.0 + Random.Shared.NextDouble() * 4.0;
        }
        if (!near && now >= _nextIdleWink)
        {
            _idleWinkUntil = now + 0.42;
            _nextIdleWink = now + 11.0 + Random.Shared.NextDouble() * 15.0;
        }

        string m = CurrentMood(now, near);

        double tx, ty;
        if (!near && Math.Abs(look.X) > 420)
        {
            // 扫视期间保持落点，结束后回正；静止时不再往 _ex/_ey 弹簧持续喂正弦波，
            // 让弹簧真正落定（AtRest=true），使待机小形象顺畅降到 10fps 省电。
            bool glancing = now < _idleGlanceUntil;
            tx = glancing ? _idleLookX : 0;
            ty = glancing ? _idleLookY : 0;
        }
        else { tx = Easing.Clamp(look.X / 90, -1, 1); ty = Easing.Clamp(look.Y / 60, -1, 1); }
        if (m == "shy") { tx = tx * 0.3 + 0.5; ty = 0.75; }

        _ex.To(tx); _ey.To(ty);
        _lh.To(m switch
        {
            "purr" or "happy" or "laugh" => 1.0,
            "celebrate" => 0.9,
            "charging" => 0.65,
            "music" => 0.55,
            "shy" => 0.55,
            _ => 0,
        });
        _rh.To(m switch
        {
            "purr" or "happy" or "laugh" or "wink" => 1.0,
            "celebrate" => 0.9,
            "charging" => 0.65,
            "music" => 0.55,
            "shy" => 0.55,
            _ => 0,
        });
        _tired.To(m switch
        {
            "sleepy" => 0.72,
            "low_battery" => 0.65,
            "default" when now - _lastAttention > 60 => 0.55,
            _ => 0,
        });
        _wide.To(m switch
        {
            "surprise" => 0.35,
            "star" => 0.3,
            "peek" => 0.28,
            "celebrate" => 0.24,
            "focus" => 0.08,
            _ => 0,
        });
        _morph.To(m is "love" or "squint" or "pout" ? 1 : 0);
        _blush.To(m switch
        {
            "shy" => 1,
            "purr" => 0.95,
            "love" => 0.8,
            "celebrate" => 0.7,
            "laugh" => 0.6,
            "happy" or "wink" => 0.5,
            "charging" => 0.45,
            "music" => 0.35,
            _ => 0,
        });
        _squash.To(0);
        foreach (var sp in _springs) sp.Step(dt);

        double dur = 0.16 + 0.18 * _tired.Value;
        bool canBlink = m is "default" or "pout" or "shy" or "star" or "focus" or "music" or "peek" or "low_battery";
        if (now >= _blinkAt + dur)
        {
            if (!_doubleBlink && canBlink && Random.Shared.NextDouble() < 0.22)
            {
                _doubleBlink = true;
                _blinkAt = now + 0.14;
            }
            else
            {
                _doubleBlink = false;
                double gap = 2.4 + (Math.Sin(now * 12.9898) * 0.5 + 0.5) * 3.2;
                _blinkAt = now + gap * (_tired.Value > 0.3 ? 1.6 : 1.0);
            }
        }
        if (canBlink && _blinkAt <= now && now < _blinkAt + dur)
            return Math.Sin((now - _blinkAt) / dur * Math.PI);
        return 0;
    }

    /// <summary>按当前配色主题与款式解析一套协调的彩色方案（自动适配深浅底面对比度，与 Windows v1.3.3 对齐）。</summary>
    private (Color Eye, Color Glow, Color Accent, Color Secondary, Color Cheek) ResolveColors(double alpha)
    {
        static Color A(byte a, byte r, byte g, byte b) => Color.FromArgb(a, r, g, b);
        byte aFull = (byte)(255 * alpha);
        bool lightBg = !TransparentBackdrop
            && (0.299 * SurfaceColor.R + 0.587 * SurfaceColor.G + 0.114 * SurfaceColor.B) > 145;
        byte aGlow = (byte)((lightBg ? 58 : 105) * alpha);
        var defaultCheek = A(aFull, 255, (byte)(lightBg ? 96 : 114), (byte)(lightBg ? 142 : 158));

        if (lightBg)
        {
            if (ColorTheme == "white")
                return (A(aFull, 38, 48, 72), A(aGlow, 90, 128, 195),
                        A(aFull, 56, 72, 108), A(aFull, 110, 134, 182), defaultCheek);

            if (ColorTheme == "accent")
            {
                var ac = AccentColor;
                var deep = Color.FromArgb(aFull, (byte)(ac.R * 0.78), (byte)(ac.G * 0.78), (byte)(ac.B * 0.78));
                return (deep, A(aGlow, ac.R, ac.G, ac.B), A(aFull, ac.R, ac.G, ac.B), deep, defaultCheek);
            }

            if (ColorTheme != "vivid")
            {
                return ColorTheme switch
                {
                    "sakura" => (A(aFull, 214, 48, 118), A(aGlow, 245, 98, 158), A(aFull, 232, 74, 140), A(aFull, 196, 36, 104), A(aFull, 242, 86, 138)),
                    "ice"    => (A(aFull, 12, 128, 204), A(aGlow, 52, 168, 240), A(aFull, 24, 148, 224), A(aFull, 64, 174, 236), defaultCheek),
                    "mint"   => (A(aFull, 14, 146, 94),  A(aGlow, 42, 192, 132), A(aFull, 24, 168, 108), A(aFull, 56, 192, 136), defaultCheek),
                    "amber"  => (A(aFull, 196, 108, 12), A(aGlow, 240, 162, 42), A(aFull, 220, 132, 24), A(aFull, 228, 78, 126), defaultCheek),
                    "violet" => (A(aFull, 118, 62, 222), A(aGlow, 158, 102, 245), A(aFull, 136, 82, 236), A(aFull, 218, 84, 166), defaultCheek),
                    "coral"  => (A(aFull, 216, 72, 46),  A(aGlow, 245, 116, 84), A(aFull, 232, 92, 62),  A(aFull, 236, 148, 56), defaultCheek),
                    _        => (A(aFull, 38, 48, 72),   A(aGlow, 80, 140, 220), A(aFull, 52, 126, 218), A(aFull, 228, 86, 136), defaultCheek),
                };
            }

            return Style switch
            {
                "cat"   => (A(aFull, 62, 44, 34),    A(aGlow, 236, 152, 48), A(aFull, 224, 134, 24), A(aFull, 234, 78, 140), A(aFull, 246, 98, 146)),
                "robot" => (A(aFull, 10, 140, 196),  A(aGlow, 36, 174, 235), A(aFull, 18, 168, 108), A(aFull, 24, 118, 212), defaultCheek),
                "alien" => (A(aFull, 20, 158, 84),   A(aGlow, 48, 196, 112), A(aFull, 84, 184, 24),  A(aFull, 22, 156, 208), defaultCheek),
                "frog"  => (A(aFull, 255, 255, 255), A(aGlow, 52, 184, 86),  A(aFull, 34, 168, 72),  A(aFull, 24, 142, 58),  A(aFull, 244, 98, 132)),
                "ghost" => (A(aFull, 136, 94, 232),  A(aGlow, 156, 114, 245), A(aFull, 120, 78, 222), A(aFull, 236, 92, 158), A(aFull, 248, 112, 166)),
                "pixel" => (A(aFull, 10, 142, 198),  A(aGlow, 138, 88, 235), A(aFull, 132, 76, 224), A(aFull, 228, 86, 132), defaultCheek),
                "mono"  => (A(aFull, 14, 136, 208),  A(aGlow, 54, 164, 238), A(aFull, 28, 148, 222), A(aFull, 92, 184, 238), defaultCheek),
                _       => (A(aFull, 38, 48, 72),    A(aGlow, 72, 142, 232), A(aFull, 44, 132, 228), A(aFull, 236, 96, 148), defaultCheek),
            };
        }

        if (ColorTheme == "white")
            return (A(aFull, 240, 244, 255), A((byte)(90 * alpha), 120, 180, 255),
                    A(aFull, 240, 244, 255), A(aFull, 180, 210, 255), defaultCheek);

        if (ColorTheme == "accent")
        {
            var ac = AccentColor;
            var bright = Color.FromArgb(aFull,
                (byte)Math.Min(255, ac.R + (255 - ac.R) * 0.45),
                (byte)Math.Min(255, ac.G + (255 - ac.G) * 0.45),
                (byte)Math.Min(255, ac.B + (255 - ac.B) * 0.45));
            return (bright, A(aGlow, ac.R, ac.G, ac.B), A(aFull, ac.R, ac.G, ac.B), bright, defaultCheek);
        }

        if (ColorTheme != "vivid")
        {
            return ColorTheme switch
            {
                "sakura" => (A(aFull, 255, 222, 236), A(aGlow, 255, 110, 170), A(aFull, 255, 128, 182), A(aFull, 255, 182, 212), A(aFull, 255, 102, 152)),
                "ice"    => (A(aFull, 165, 232, 255), A(aGlow, 60, 180, 255),  A(aFull, 86, 212, 255),  A(aFull, 195, 242, 255), A(aFull, 255, 130, 175)),
                "mint"   => (A(aFull, 156, 250, 206), A(aGlow, 52, 224, 148),  A(aFull, 82, 240, 164),  A(aFull, 190, 255, 224), A(aFull, 255, 140, 165)),
                "amber"  => (A(aFull, 255, 232, 164), A(aGlow, 255, 182, 56),  A(aFull, 255, 194, 78),  A(aFull, 255, 140, 178), A(aFull, 255, 128, 138)),
                "violet" => (A(aFull, 220, 196, 255), A(aGlow, 172, 114, 255), A(aFull, 188, 138, 255), A(aFull, 255, 150, 212), A(aFull, 255, 120, 185)),
                "coral"  => (A(aFull, 255, 208, 188), A(aGlow, 255, 126, 92),  A(aFull, 255, 142, 104), A(aFull, 255, 198, 128), A(aFull, 255, 112, 136)),
                _        => (A(aFull, 240, 244, 255), A(aGlow, 120, 180, 255), A(aFull, 120, 195, 255), A(aFull, 255, 135, 175), defaultCheek),
            };
        }

        return Style switch
        {
            "cat"   => (A(aFull, 255, 243, 218), A(aGlow, 255, 178, 82),  A(aFull, 255, 188, 92),  A(aFull, 255, 132, 182), A(aFull, 255, 126, 168)),
            "robot" => (A(aFull, 102, 224, 255), A(aGlow, 48, 188, 255),  A(aFull, 82, 245, 176),  A(aFull, 74, 168, 255),  A(aFull, 255, 130, 168)),
            "alien" => (A(aFull, 122, 245, 174), A(aGlow, 56, 224, 132),  A(aFull, 154, 255, 112), A(aFull, 110, 230, 255), A(aFull, 255, 138, 166)),
            "frog"  => (A(aFull, 246, 252, 246), A(aGlow, 72, 218, 108),  A(aFull, 84, 224, 114),  A(aFull, 60, 194, 92),   A(aFull, 255, 132, 158)),
            "ghost" => (A(aFull, 222, 206, 255), A(aGlow, 168, 126, 255), A(aFull, 198, 164, 255), A(aFull, 255, 146, 196), A(aFull, 255, 132, 182)),
            "pixel" => (A(aFull, 108, 232, 255), A(aGlow, 156, 112, 255), A(aFull, 188, 142, 255), A(aFull, 255, 142, 168), A(aFull, 255, 124, 168)),
            "mono"  => (A(aFull, 154, 232, 255), A(aGlow, 68, 176, 255),  A(aFull, 92, 196, 255),  A(aFull, 180, 240, 255), A(aFull, 255, 130, 170)),
            _       => (A(aFull, 240, 244, 255), A(aGlow, 120, 180, 255), A(aFull, 120, 195, 255), A(aFull, 255, 135, 175), defaultCheek),
        };
    }

    public void Draw(DrawingContext dc, double cx, double cy, double s, double alpha, Point look, bool near)
    {
        if (alpha <= 0.01) return;
        s = double.IsFinite(s) ? Math.Max(0.05, s) : 1.0;
        double blink = Step(look, near);
        double now = Now;
        string m = CurrentMood(now, _near);
        double tired = Easing.Clamp(_tired.Value, 0, 1);
        double wide = Easing.Clamp(_wide.Value, -0.3, 1);
        double morph = Easing.Clamp(_morph.Value, 0, 1);
        double sq = Easing.Clamp(_squash.Value, -0.45, 0.55);
        double scaleX = 1.0 - sq * 0.14;
        double scaleY = 1.0 + sq * 0.16;

        double breathRate = m is "sleepy" or "low_battery" ? 1.1 : 2.2;
        double breath = Math.Sin(now * breathRate);
        double breathY = breath * (m == "sleepy" ? 0.9 : 0.55) * s;
        double bounce = m switch
        {
            "laugh" => Math.Sin(now * 16) * 1.6 * s,
            "celebrate" => -Math.Abs(Math.Sin(now * 8.5)) * 1.75 * s,
            "music" => Math.Sin(now * 6.5) * 1.1 * s,
            "purr" => -0.55 * s,
            "peek" => -0.65 * s,
            "low_battery" => 0.75 * s,
            _ => 0,
        };
        double jitterX = m switch
        {
            "hot" => Math.Sin(now * 28) * 0.35 * s,
            "purr" => Math.Sin(now * 34) * 0.52 * s * Math.Max(0.45, PurrIntensity),
            "music" => Math.Sin(now * 3.25) * 0.85 * s,
            "peek" => Math.Sin(now * 5.0) * 1.05 * s * Math.Max(0.4, PeekIntensity),
            _ => 0,
        };
        double faceX = cx + jitterX;
        double faceY = cy + breathY + bounce;
        double headParallax = _ex.Value * 2.2 * s;

        double baseW = 11 * s * scaleX * (1 + breath * 0.006);
        double baseH = 15 * s * scaleY * (1 + breath * 0.012);
        double gap = 15 * s * scaleX;
        var (eyeColor, glow, petAccent, _, cheekColor) = ResolveColors(alpha);
        var pink = Color.FromArgb((byte)(255 * alpha), 255, 92, 138);
        bool lightBg = !TransparentBackdrop
            && (0.299 * SurfaceColor.R + 0.587 * SurfaceColor.G + 0.114 * SurfaceColor.B) > 145;
        Point leftC = default, rightC = default;
        int cCount = 0;

        var sides = Style == "mono" ? OneSide : TwoSides;
        double eyeW = baseW * (Style == "mono" ? 1.5 : 1);
        double eyeH = baseH * (Style == "mono" ? 1.15 : 1);

        // 纯透明桌面悬浮模式：在宠物后方铺一层柔和羽化暗影光晕，让发光双眼与配饰在浅色/深色壁纸上都清晰可读且无硬边底块
        if (TransparentBackdrop)
        {
            double haloRx = Math.Max(22 * s, (Style == "mono" ? eyeW * 1.45 : (gap * 0.5 + eyeW + Spread * s * 0.5) * 1.38));
            double haloRy = Math.Max(18 * s, baseH * 1.45);
            var ambientDark = GlowBrush(Color.FromArgb((byte)(108 * alpha), 12, 16, 26));
            dc.DrawEllipse(ambientDark, null, new Point(faceX, faceY + 1.2 * s), haloRx, haloRy);
        }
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

        // 幽灵：半圆脑袋 + 流动波浪底边，支持漂浮、眨眼与全套表情/情境/配饰
        if (Style == "ghost")
        {
            DrawGhost(dc, faceX, faceY, baseW, baseH, s, alpha, eyeColor, petAccent, cheekColor, pink, lightBg, m, blink, _ex.Value, _ey.Value, now);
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
            if (now < _surpriseUntil || m == "hot")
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
            double sway = (_ex.Value * 0.9 + Math.Sin(now * 2.4) * 0.45) * s;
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

        // 像素风：彩色刘海（保留视差）
        if (Style == "pixel")
        {
            var brow = RenderKit.BrushOf(Color.FromArgb((byte)(235 * alpha), petAccent.R, petAccent.G, petAccent.B));
            for (int i = 0; i < 5; i++)
            {
                double bx = faceX + headParallax - baseW * 0.95 + i * baseW * 0.48;
                double bh = (i == 1 || i == 2 || i == 3) ? 4.2 * s : 2.4 * s;
                dc.DrawRectangle(brow, null, new RoundedRect(
                    new Rect(bx, faceY - baseH * 0.86 - bh, baseW * 0.44, bh), 0.6 * s));
            }
        }

        double earTwitch = (Style == "cat" && (near || m is "surprise" or "happy" or "laugh"))
            ? Math.Sin(now * 10) * 0.9 * s * (0.4 + Math.Min(1, Math.Abs(wide)))
            : 0;

        foreach (int side in sides)
        {
            double rx = faceX + side * (gap / 2 + baseW / 2 + Spread * s / 2) + _ex.Value * 5 * s;
            double ry = faceY + _ey.Value * 3 * s;
            if (cCount == 0) leftC = new Point(rx, ry);
            else rightC = new Point(rx, ry);
            cCount++;

            // 2.5D 转头景深：看向的一侧眼睛略放大，另一侧略微透视收窄
            double curious = 1 + 0.20 * Math.Max(0, _ex.Value * side) - 0.07 * Math.Max(0, -_ex.Value * side);
            double w = eyeW * (1 + 0.12 * wide) * (1 + 0.25 * blink);
            double h = eyeH * curious * (1 + 0.18 * wide) * (1 - 0.88 * blink);
            var eyeRect = IslandCanvas.SafeRect(rx - w / 2, ry - h / 2, w, Math.Max(1.6 * s, h));

            // 光晕（像素风跳过渐变光晕）
            if (Style != "pixel")
            {
                var glowBrush = GlowBrush(glow);
                dc.DrawEllipse(glowBrush, null,
                    new Point(eyeRect.X + w / 2, eyeRect.Y + h / 2), w * 0.95, h * 0.75 + 3 * s);
            }

            // 猫咪耳朵（悬停/开心/惊讶时微抖，带视差）
            if (Style == "cat")
            {
                double earShift = -_ex.Value * 1.4 * s;
                var ear = new StreamGeometry();
                using (var ctx = ear.Open())
                {
                    ctx.BeginFigure(new Point(rx - w * 0.55 + earShift, eyeRect.Top + 2 * s), true);
                    ctx.LineTo(new Point(rx - w * 0.08 + earShift, eyeRect.Top + 1 * s));
                    ctx.LineTo(new Point(rx - w * 0.34 + earShift + side * earTwitch, eyeRect.Top - 6 * s - Math.Abs(earTwitch) * 0.5));
                    ctx.EndFigure(true);
                }
                dc.DrawGeometry(RenderKit.BrushOf(eyeColor), null, ear);
            }

            // 爱心眼（双跳心跳律动）
            if (m == "love" && morph > 0.05)
            {
                double beat = Math.Pow(Math.Max(0, Math.Sin(now * 4.5)), 4) * 0.14 + Math.Pow(Math.Max(0, Math.Sin(now * 4.5 - 0.55)), 6) * 0.09;
                DrawHeart(dc, RenderKit.BrushOf(pink), rx, ry, 15 * s * (1 + beat) * (0.6 + 0.4 * morph));
                continue;
            }
            if (m == "squint" && morph > 0.05)
            {
                int d = -side; double k = 5.5 * s * morph;
                var seg = new StreamGeometry();
                using (var ctx = seg.Open())
                {
                    ctx.BeginFigure(new Point(rx - d * k, ry - k), false);
                    ctx.LineTo(new Point(rx + d * k, ry));
                    ctx.LineTo(new Point(rx - d * k, ry + k));
                    ctx.EndFigure(false);
                }
                dc.DrawGeometry(null, RenderKit.PenOf(eyeColor, 2.6 * s), seg);
                continue;
            }
            // 晕眩：旋转 × 形眼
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

            // 纯透明桌面模式：绝不画不透明 SurfaceColor 眼睑补丁，开心/wink 直接画发光弯月弧 ^，困倦直接自顶向下裁剪眼高
            double happy = side < 0 ? _lh.Value : _rh.Value;
            if (TransparentBackdrop)
            {
                if (happy > 0.35)
                {
                    double arcW = Math.Max(3.6 * s, w * 0.88);
                    double arcH = Math.Max(2.2 * s, eyeRect.Height * 0.42 * Math.Min(1.0, happy));
                    var arcGeo = GetHappyArcGeometry(arcW, arcH);
                    double stroke = Math.Max(1.9 * s, 2.55 * s);
                    using (dc.PushTransform(Matrix.CreateTranslation(rx, ry + 0.8 * s)))
                    {
                        dc.DrawGeometry(null, RenderKit.PenOf(glow, stroke * 1.9, 0.45 * alpha), arcGeo);
                        dc.DrawGeometry(null, RenderKit.PenOf(eyeColor, stroke), arcGeo);
                    }
                    continue;
                }
                if (tired > 0.01)
                {
                    double drop = eyeRect.Height * 0.50 * tired;
                    double clippedH = Math.Max(1.8 * s, eyeRect.Height - drop);
                    double actualDrop = eyeRect.Height - clippedH;
                    eyeRect = IslandCanvas.SafeRect(eyeRect.X, eyeRect.Y + actualDrop, eyeRect.Width, clippedH);
                }
                if (happy > 0.01)
                {
                    double lift = eyeRect.Height * 0.32 * happy;
                    double liftedH = Math.Max(1.8 * s, eyeRect.Height - lift);
                    eyeRect = IslandCanvas.SafeRect(eyeRect.X, eyeRect.Y, eyeRect.Width, liftedH);
                }
            }

            // 眼睛主体（直接画 RoundedRect，避免每帧新建 StreamGeometry）
            double rad = Math.Min(w, eyeRect.Height) * radFactor;
            dc.DrawRectangle(RenderKit.BrushOf(eyeColor), null, new RoundedRect(eyeRect, rad));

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
                double px = rx + _ex.Value * w * 0.16;
                double py = ry + _ey.Value * eyeRect.Height * 0.14;
                double pr = Math.Max(1.2 * s, w * 0.18);
                dc.DrawEllipse(RenderKit.BrushOf(Color.FromArgb((byte)(235 * alpha), 28, 32, 42)), null,
                    new Point(px, py), pr, pr);
                dc.DrawEllipse(RenderKit.BrushOf(Color.FromArgb((byte)(230 * alpha), 255, 255, 255)), null,
                    new Point(px - pr * 0.35, py - pr * 0.35), Math.Max(0.6 * s, pr * 0.32), Math.Max(0.6 * s, pr * 0.32));
            }
            // 独眼/外星人：高光微眸随视线微移，增加灵动感
            else if (Style is "mono" or "alien" && eyeRect.Height > 5 * s)
            {
                double hx = rx + _ex.Value * w * 0.14 - w * 0.14;
                double hy = ry + _ey.Value * eyeRect.Height * 0.12 - eyeRect.Height * 0.18;
                dc.DrawEllipse(RenderKit.BrushOf(Color.FromArgb((byte)(150 * alpha), 160, 215, 255)), null,
                    new Point(hx, hy), Math.Max(1.0 * s, w * 0.11), Math.Max(1.0 * s, w * 0.11));
            }

            // 眼睑：非透明底托模式用表面色自上/自下遮罩；透明桌面模式已通过上方裁剪与弯月弧完成，零遮罩块
            if (!TransparentBackdrop)
            {
                var lidBrush = RenderKit.BrushOf(Color.FromArgb((byte)(240 * alpha), SurfaceColor.R, SurfaceColor.G, SurfaceColor.B));
                if (tired > 0.01)
                {
                    double lidH = eyeRect.Height * 0.52 * tired;
                    if (lidH > 0.5)
                        dc.DrawRectangle(lidBrush, null,
                            new RoundedRect(IslandCanvas.SafeRect(eyeRect.X - 1, eyeRect.Y - 1, w + 2, lidH + 1), 2));
                }
                if (happy > 0.01)
                {
                    double cheekH = eyeRect.Height * 0.44 * happy;
                    if (cheekH > 0.5)
                        dc.DrawRectangle(lidBrush, null,
                            new RoundedRect(IslandCanvas.SafeRect(eyeRect.X - 1, eyeRect.Bottom - cheekH, w + 2, cheekH + 1), w * 0.46));
                }
            }

            // 星星眼：双星交替闪烁动画
            if (m == "star" && eyeRect.Height > 6 * s)
            {
                double tw1 = 0.8 + 0.28 * Math.Sin(now * 9.0);
                double tw2 = 0.8 + 0.28 * Math.Cos(now * 9.0);
                DrawSparkle(dc, RenderKit.BrushOf(Color.FromArgb((byte)(220 * alpha), 20, 20, 26)),
                    rx + 1.4 * s, ry - 2.2 * s, 3.4 * s * tw1);
                DrawSparkle(dc, RenderKit.BrushOf(Color.FromArgb((byte)(200 * alpha), 20, 20, 26)),
                    rx - 2.2 * s, ry + 3.0 * s, 1.7 * s * tw2);
            }
        }

        Point lastC = cCount > 1 ? rightC : leftC;
        if (cCount > 0)
        {
            double headTop = Math.Min(leftC.Y, lastC.Y) - eyeH * 0.56;
            double headSpan = Style == "mono" ? eyeW * 1.25 : Math.Max(eyeW * 1.8, (lastC.X - leftC.X) + eyeW * 0.95);
            DrawAccessory(dc, faceX + headParallax, headTop, leftC, lastC, headSpan, eyeW, eyeH, s, alpha, petAccent, lightBg, now, isMono: Style == "mono");
            DrawContextEffects(dc, leftC, lastC, s, alpha, eyeColor, petAccent, pink, lightBg, m, now);
        }

        // 腮红
        double bl = Easing.Clamp(_blush.Value, 0, 1);
        if (bl > 0.02 && cCount > 0)
        {
            var blushBrush = RenderKit.BrushOf(Color.FromArgb((byte)(150 * bl * alpha), cheekColor.R, cheekColor.G, cheekColor.B));
            dc.DrawEllipse(blushBrush, null, new Point(leftC.X - 7.5 * s, leftC.Y + baseH * 0.55), 4.4 * s, 2.4 * s);
            if (cCount > 1)
                dc.DrawEllipse(blushBrush, null, new Point(rightC.X + 7.5 * s, rightC.Y + baseH * 0.55), 4.4 * s, 2.4 * s);
        }

        // 动态嘴型
        double mx = faceX + _ex.Value * 3.8 * s, my = faceY + baseH * 0.66 + _ey.Value * 3 * s;
        DrawMouth(dc, mx, my, s, eyeColor, m, now);

        // 猫咪胡须
        if (Style == "cat")
        {
            var wp = RenderKit.PenOf(eyeColor, 1.1 * s, 0.67 * alpha);
            foreach (int side in TwoSides)
            {
                double wx = faceX + side * (gap / 2 + baseW + 3 * s);
                dc.DrawLine(wp, new Point(wx, my - 2.5 * s), new Point(wx + side * 6 * s, my - 4 * s));
                dc.DrawLine(wp, new Point(wx, my + 0.5 * s), new Point(wx + side * 6 * s, my + 1.5 * s));
            }
        }
    }

    /// <summary>绘制 6 款纯矢量小配饰（sprout / bow / headphones / sunglasses / crown / halo），全 8 款形象贴合且深浅主题自适应。</summary>
    private void DrawAccessory(
        DrawingContext dc, double headX, double headTop, Point lp, Point rp,
        double headSpan, double eyeW, double eyeH, double s, double alpha,
        Color petAccent, bool lightBg, double now, bool isMono)
    {
        string acc = EffectiveAccessory;
        if (string.IsNullOrEmpty(acc) || acc == "none") return;

        byte aFull = (byte)(255 * alpha);
        switch (acc)
        {
            case "sprout":
            {
                double sway = Math.Sin(now * 2.6) * 0.75 * s;
                var stemColor = lightBg ? Color.FromArgb(aFull, 26, 148, 72) : Color.FromArgb(aFull, 92, 232, 134);
                var leafColor = lightBg ? Color.FromArgb(aFull, 34, 172, 86) : Color.FromArgb(aFull, 118, 245, 148);
                double baseY = headTop + 0.6 * s;
                double tipX = headX + sway;
                double tipY = headTop - 4.4 * s;
                dc.DrawLine(RenderKit.PenOf(stemColor, 1.35 * s), new Point(headX, baseY), new Point(tipX, tipY));
                using (dc.PushTransform(Matrix.CreateScale(-3.4 * s, 2.3 * s) * Matrix.CreateRotation(-0.35) * Matrix.CreateTranslation(tipX - 0.5 * s, tipY + 0.4 * s)))
                    dc.DrawGeometry(RenderKit.BrushOf(leafColor), null, _unitLeaf);
                using (dc.PushTransform(Matrix.CreateScale(3.4 * s, 2.3 * s) * Matrix.CreateRotation(0.35) * Matrix.CreateTranslation(tipX + 0.5 * s, tipY + 0.4 * s)))
                    dc.DrawGeometry(RenderKit.BrushOf(leafColor), null, _unitLeaf);
                break;
            }
            case "bow":
            {
                double bx = headX + Math.Min(headSpan * 0.34, 9.5 * s);
                double by = headTop + 0.2 * s;
                var bowCol = lightBg ? Color.FromArgb(aFull, 226, 68, 128) : Color.FromArgb(aFull, 255, 114, 166);
                var knotCol = lightBg ? Color.FromArgb(aFull, 198, 42, 102) : Color.FromArgb(aFull, 255, 174, 206);
                using (dc.PushTransform(Matrix.CreateScale(-4.2 * s, 3.1 * s) * Matrix.CreateRotation(-0.18) * Matrix.CreateTranslation(bx, by)))
                    dc.DrawGeometry(RenderKit.BrushOf(bowCol), null, _unitBowWing);
                using (dc.PushTransform(Matrix.CreateScale(4.2 * s, 3.1 * s) * Matrix.CreateRotation(0.18) * Matrix.CreateTranslation(bx, by)))
                    dc.DrawGeometry(RenderKit.BrushOf(bowCol), null, _unitBowWing);
                dc.DrawEllipse(RenderKit.BrushOf(knotCol), null, new Point(bx, by), 1.45 * s, 1.45 * s);
                break;
            }
            case "headphones":
            {
                double halfW = Math.Max(headSpan * 0.52, 11.5 * s);
                double earY = (lp.Y + rp.Y) * 0.5;
                double topY = headTop - 2.6 * s;
                var bandCol = lightBg ? Color.FromArgb(aFull, 44, 54, 78) : Color.FromArgb(aFull, 224, 232, 248);
                var cupCol = lightBg ? Color.FromArgb(aFull, 34, 42, 64) : Color.FromArgb(aFull, 58, 68, 92);
                var accentCol = Color.FromArgb(aFull, petAccent.R, petAccent.G, petAccent.B);
                var bandPen = RenderKit.PenOf(bandCol, 1.9 * s);
                // 头梁上横弧（用三段折线/椭圆顶部避免每帧分配 StreamGeometry）
                double leftX = headX - halfW;
                double rightX = headX + halfW;
                dc.DrawLine(bandPen, new Point(leftX + 1.5 * s, earY - 2.5 * s), new Point(leftX + 3.2 * s, topY + 1.4 * s));
                dc.DrawLine(bandPen, new Point(leftX + 3.2 * s, topY + 1.4 * s), new Point(headX, topY));
                dc.DrawLine(bandPen, new Point(headX, topY), new Point(rightX - 3.2 * s, topY + 1.4 * s));
                dc.DrawLine(bandPen, new Point(rightX - 3.2 * s, topY + 1.4 * s), new Point(rightX - 1.5 * s, earY - 2.5 * s));
                // 左右耳罩 + 主题强调细环
                double cw = 3.4 * s, ch = Math.Clamp(eyeH * 0.62, 5.2 * s, 9.2 * s);
                var lCup = IslandCanvas.SafeRect(leftX - cw * 0.35, earY - ch * 0.5, cw, ch);
                var rCup = IslandCanvas.SafeRect(rightX - cw * 0.65, earY - ch * 0.5, cw, ch);
                dc.DrawRectangle(RenderKit.BrushOf(cupCol), RenderKit.PenOf(accentCol, 0.95 * s), new RoundedRect(lCup, 1.6 * s));
                dc.DrawRectangle(RenderKit.BrushOf(cupCol), RenderKit.PenOf(accentCol, 0.95 * s), new RoundedRect(rCup, 1.6 * s));
                break;
            }
            case "sunglasses":
            {
                var frameCol = lightBg ? Color.FromArgb(aFull, 24, 28, 38) : Color.FromArgb(aFull, 232, 238, 250);
                var lensCol = Color.FromArgb((byte)(220 * alpha), 18, 22, 32);
                var glarePen = RenderKit.PenOf(Color.FromArgb((byte)(165 * alpha), 255, 255, 255), 0.95 * s);
                var framePen = RenderKit.PenOf(frameCol, 1.15 * s);
                double lh = Math.Clamp(eyeH * 0.58, 4.4 * s, 8.8 * s);
                if (isMono)
                {
                    double lw = Math.Max(eyeW * 1.16, 11.5 * s);
                    var visor = IslandCanvas.SafeRect(lp.X - lw * 0.5, lp.Y - lh * 0.52, lw, lh);
                    dc.DrawRectangle(RenderKit.BrushOf(lensCol), framePen, new RoundedRect(visor, 2.2 * s));
                    dc.DrawLine(glarePen, new Point(visor.X + 2.2 * s, visor.Bottom - 1.5 * s), new Point(visor.X + 4.8 * s, visor.Y + 1.3 * s));
                }
                else
                {
                    double lw = Math.Max(eyeW * 0.92, 7.6 * s);
                    var lRect = IslandCanvas.SafeRect(lp.X - lw * 0.5, lp.Y - lh * 0.52, lw, lh);
                    var rRect = IslandCanvas.SafeRect(rp.X - lw * 0.5, rp.Y - lh * 0.52, lw, lh);
                    dc.DrawRectangle(RenderKit.BrushOf(lensCol), framePen, new RoundedRect(lRect, 2.0 * s));
                    dc.DrawRectangle(RenderKit.BrushOf(lensCol), framePen, new RoundedRect(rRect, 2.0 * s));
                    dc.DrawLine(framePen, new Point(lRect.Right, lRect.Y + lh * 0.34), new Point(rRect.Left, rRect.Y + lh * 0.34));
                    dc.DrawLine(glarePen, new Point(lRect.X + 1.6 * s, lRect.Bottom - 1.4 * s), new Point(lRect.X + 3.8 * s, lRect.Y + 1.2 * s));
                    dc.DrawLine(glarePen, new Point(rRect.X + 1.6 * s, rRect.Bottom - 1.4 * s), new Point(rRect.X + 3.8 * s, rRect.Y + 1.2 * s));
                }
                break;
            }
            case "crown":
            {
                double cy0 = headTop - 0.6 * s;
                var gold = lightBg ? Color.FromArgb(aFull, 224, 158, 18) : Color.FromArgb(aFull, 255, 206, 68);
                var rim = lightBg ? Color.FromArgb(aFull, 168, 108, 8) : Color.FromArgb(aFull, 255, 236, 152);
                using (dc.PushTransform(Matrix.CreateScale(5.6 * s, 4.8 * s) * Matrix.CreateTranslation(headX, cy0)))
                    dc.DrawGeometry(RenderKit.BrushOf(gold), RenderKit.PenOf(rim, 0.14), _unitCrown);
                // 中央红宝石与两侧蓝宝石小点
                dc.DrawEllipse(RenderKit.BrushOf(Color.FromArgb(aFull, 255, 86, 118)), null, new Point(headX, cy0 - 1.45 * s), 0.85 * s, 0.85 * s);
                dc.DrawEllipse(RenderKit.BrushOf(Color.FromArgb(aFull, 86, 196, 255)), null, new Point(headX - 2.6 * s, cy0 - 1.2 * s), 0.65 * s, 0.65 * s);
                dc.DrawEllipse(RenderKit.BrushOf(Color.FromArgb(aFull, 86, 196, 255)), null, new Point(headX + 2.6 * s, cy0 - 1.2 * s), 0.65 * s, 0.65 * s);
                break;
            }
            case "halo":
            {
                double bob = Math.Sin(now * 3.0) * 0.55 * s;
                double hy = headTop - 4.0 * s + bob;
                double rx = Math.Clamp(headSpan * 0.34, 6.2 * s, 10.5 * s);
                double ry = 2.0 * s;
                var glowCol = Color.FromArgb((byte)((lightBg ? 90 : 120) * alpha), 255, 214, 92);
                var ringCol = lightBg ? Color.FromArgb(aFull, 218, 152, 16) : Color.FromArgb(aFull, 255, 234, 138);
                dc.DrawEllipse(null, RenderKit.PenOf(glowCol, 3.0 * s), new Point(headX, hy), rx, ry);
                dc.DrawEllipse(null, RenderKit.PenOf(ringCol, 1.35 * s), new Point(headX, hy), rx, ry);
                break;
            }
        }
    }

    private void DrawContextEffects(DrawingContext dc, Point lp, Point rp, double s, double alpha,
        Color eyeColor, Color petAccent, Color pink, bool lightBg, string m, double now)
    {
        if (m == "hot")
        {
            double fall = (now % 1.6) / 1.6;
            double dropX = rp.X + 8 * s, dropY = rp.Y - 10 * s + fall * 8.5 * s;
            var dropColor = Color.FromArgb((byte)(220 * alpha * (1 - fall * 0.4)), 130, 205, 255);
            using (dc.PushTransform(Matrix.CreateScale(2.3 * s, 2.8 * s) * Matrix.CreateTranslation(dropX, dropY)))
                dc.DrawGeometry(RenderKit.BrushOf(dropColor), null, _unitDrop);
        }
        else if (m == "sleepy")
        {
            for (int i = 0; i < 3; i++)
            {
                double zt = ((now / 2.4) + i * 0.33) % 1;
                double zx = rp.X + 12 * s + i * 5.5 * s + Math.Sin(now * 2 + i) * 1.2 * s;
                double zy = rp.Y - 12 * s - zt * 12 * s;
                double zSize = Math.Round((6 + 4 * zt) * s * 2) / 2;
                var zt2 = RenderKit.Text("z", Math.Max(6, zSize), eyeColor, true);
                using (dc.PushOpacity(Math.Clamp(0.78 * alpha * (1 - zt * 0.5), 0, 1)))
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
        else if (m == "star")
        {
            double tw = 0.6 + 0.4 * Math.Sin(now * 8);
            var sc = Color.FromArgb((byte)(195 * alpha * tw), 255, 235, 145);
            DrawSparkle(dc, RenderKit.BrushOf(sc), rp.X + 10 * s, rp.Y - 8 * s, 2.2 * s * tw);
        }
        else if (m == "purr")
        {
            // 双漂浮小爱心 + 柔和暖光
            double boost = Math.Max(0.45, PurrIntensity);
            for (int i = 0; i < 2; i++)
            {
                double pt = ((now * 0.95) + i * 0.5) % 1.0;
                double hx = (i == 0 ? rp.X + 9.5 * s : lp.X - 9.5 * s) + Math.Sin(now * 5 + i * 2) * 1.3 * s;
                double hy = Math.Min(lp.Y, rp.Y) - 2 * s - pt * 10.5 * s;
                var hc = Color.FromArgb((byte)(215 * alpha * boost * (1 - pt * 0.85)), pink.R, pink.G, pink.B);
                DrawHeart(dc, RenderKit.BrushOf(hc), hx, hy, (3.5 - 0.7 * pt) * s);
            }
        }
        else if (m == "music")
        {
            // 漂浮矢量八分音符 ♪
            var noteCol = Color.FromArgb((byte)(225 * alpha), petAccent.R, petAccent.G, petAccent.B);
            for (int i = 0; i < 2; i++)
            {
                double mt = ((now * 0.65) + i * 0.5) % 1.0;
                double nx = (i == 0 ? rp.X + 10 * s : lp.X - 10.5 * s) + Math.Sin(now * 4.5 + i * 2.1) * 1.8 * s;
                double ny = Math.Min(lp.Y, rp.Y) - 1 * s - mt * 10 * s;
                byte na = (byte)(225 * alpha * Math.Sin(mt * Math.PI));
                if (na < 8) continue;
                var nc = Color.FromArgb(na, noteCol.R, noteCol.G, noteCol.B);
                using (dc.PushTransform(Matrix.CreateScale(3.6 * s, 3.6 * s) * Matrix.CreateTranslation(nx, ny)))
                    dc.DrawGeometry(RenderKit.BrushOf(nc), null, _unitNote);
            }
        }
        else if (m == "focus")
        {
            // 专注微光瞄准弧（低调不刺眼，静默陪伴）
            double pulse = 0.55 + 0.25 * Math.Sin(now * 2.2);
            double midX = (lp.X + rp.X) * 0.5, midY = (lp.Y + rp.Y) * 0.5;
            double radX = Math.Max(13 * s, (rp.X - lp.X) * 0.5 + 11 * s);
            double radY = 10.5 * s;
            var ringPen = RenderKit.PenOf(Color.FromArgb((byte)((lightBg ? 115 : 130) * alpha * pulse), petAccent.R, petAccent.G, petAccent.B), 1.0 * s);
            dc.DrawEllipse(null, ringPen, new Point(midX, midY), radX, radY);
        }
        else if (m == "celebrate")
        {
            // 彩星撒花（4 颗彩色四角星交替绽放）
            double midX = (lp.X + rp.X) * 0.5, midY = Math.Min(lp.Y, rp.Y) - 5 * s;
            Color c0 = Color.FromArgb((byte)(235 * alpha), 255, 206, 68);
            Color c1 = Color.FromArgb((byte)(235 * alpha), 255, 108, 158);
            Color c2 = Color.FromArgb((byte)(235 * alpha), 92, 224, 255);
            Color c3 = Color.FromArgb((byte)(235 * alpha), 116, 240, 152);
            for (int i = 0; i < 4; i++)
            {
                double ct = ((now * 1.15) + i * 0.25) % 1.0;
                double ang = -Math.PI * 0.85 + i * (Math.PI * 0.56) + Math.Sin(now * 3 + i) * 0.15;
                double dist = (7.5 + ct * 9.0) * s;
                double sx = midX + Math.Cos(ang) * dist;
                double sy = midY + Math.Sin(ang) * dist * 0.65;
                Color sc = i switch { 0 => c0, 1 => c1, 2 => c2, _ => c3 };
                byte sa = (byte)(sc.A * (1.0 - ct * 0.75));
                DrawSparkle(dc, RenderKit.BrushOf(Color.FromArgb(sa, sc.R, sc.G, sc.B)), sx, sy, (2.6 - 0.8 * ct) * s);
            }
        }
        else if (m == "low_battery")
        {
            // 右上角闪烁低电量小图标
            double blink = 0.5 + 0.5 * Math.Sin(now * 4.5);
            byte ba = (byte)((120 + 135 * blink) * alpha);
            var red = Color.FromArgb(ba, 255, 82, 82);
            double bx = rp.X + 7.5 * s, by = rp.Y - 9.5 * s;
            dc.DrawRectangle(null, RenderKit.PenOf(red, 1.05 * s), new RoundedRect(IslandCanvas.SafeRect(bx, by, 7.2 * s, 4.2 * s), 1.0 * s));
            dc.DrawRectangle(RenderKit.BrushOf(red), null, IslandCanvas.SafeRect(bx + 7.4 * s, by + 1.1 * s, 1.1 * s, 2.0 * s));
            dc.DrawRectangle(RenderKit.BrushOf(red), null, IslandCanvas.SafeRect(bx + 1.1 * s, by + 1.0 * s, 1.8 * s, 2.2 * s));
        }
        else if (m == "charging")
        {
            // 右上角充能闪电 + 柔和绿光
            double pulse = 0.72 + 0.28 * Math.Sin(now * 7.0);
            var boltCol = lightBg
                ? Color.FromArgb((byte)(240 * alpha * pulse), 22, 168, 92)
                : Color.FromArgb((byte)(250 * alpha * pulse), 92, 248, 152);
            double bx = rp.X + 9.5 * s, by = rp.Y - 6.5 * s;
            dc.DrawEllipse(RenderKit.BrushOf(Color.FromArgb((byte)(65 * alpha * pulse), boltCol.R, boltCol.G, boltCol.B)),
                null, new Point(bx, by), 4.6 * s, 4.6 * s);
            using (dc.PushTransform(Matrix.CreateScale(3.6 * s, 4.2 * s) * Matrix.CreateTranslation(bx, by)))
                dc.DrawGeometry(RenderKit.BrushOf(boltCol), null, _unitBolt);
        }
        else if (m == "peek")
        {
            // 好奇探头小闪星/叹号提示
            double pop = Math.Max(0.4, PeekIntensity);
            double px = rp.X + 9.5 * s, py = rp.Y - 8.5 * s;
            var pc = Color.FromArgb((byte)(230 * alpha * pop), petAccent.R, petAccent.G, petAccent.B);
            DrawSparkle(dc, RenderKit.BrushOf(pc), px, py, 2.4 * s);
            dc.DrawEllipse(RenderKit.BrushOf(pc), null, new Point(px + 2.8 * s, py + 3.2 * s), 1.0 * s, 1.0 * s);
        }
    }

    private void DrawMouth(DrawingContext dc, double mx, double my, double s, Color eyeColor, string m, double now)
    {
        var pen = RenderKit.PenOf(eyeColor, 1.8 * s);
        if (m is "surprise" or "peek")
        {
            double rx = m == "peek" ? 1.8 * s : 2.2 * s;
            double ry = m == "peek" ? 2.1 * s : 2.6 * s;
            dc.DrawEllipse(null, pen, new Point(mx, my + 1.2 * s), rx, ry);
            return;
        }
        if (m == "music")
        {
            double hum = 0.8 + 0.35 * Math.Sin(now * 6.5);
            dc.DrawEllipse(null, pen, new Point(mx, my + 1.0 * s), 1.5 * s * hum, 1.8 * s * hum);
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
            "purr" => "cat",
            "focus" => "focus",
            _ when Style == "cat" && m is "default" or "happy" or "shy" or "wink" or "charging" => "cat",
            _ when Style == "frog" && m is "default" or "shy" => "frog",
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
                        ctx.BeginFigure(new Point(-mw * 0.45, 2 * qs), false);
                        ctx.QuadraticBezierTo(new Point(0, -2.2 * qs), new Point(mw * 0.45, 2 * qs));
                        break;
                    case "wave":
                        ctx.BeginFigure(new Point(-mw * 0.5, 0.5 * qs), false);
                        ctx.QuadraticBezierTo(new Point(-mw * 0.25, -1.5 * qs), new Point(0, 0.5 * qs));
                        ctx.QuadraticBezierTo(new Point(mw * 0.25, 2.5 * qs), new Point(mw * 0.5, 0.5 * qs));
                        break;
                    case "cat":
                        // 猫咪/呼噜经典 ω 嘴型
                        ctx.BeginFigure(new Point(-mw * 0.52, -0.3 * qs), false);
                        ctx.QuadraticBezierTo(new Point(-mw * 0.26, 3.2 * qs), new Point(0, 0.2 * qs));
                        ctx.QuadraticBezierTo(new Point(mw * 0.26, 3.2 * qs), new Point(mw * 0.52, -0.3 * qs));
                        break;
                    case "frog":
                        ctx.BeginFigure(new Point(-mw / 2, 0), false);
                        ctx.LineTo(new Point(mw / 2, 0));
                        break;
                    case "focus":
                        ctx.BeginFigure(new Point(-mw * 0.34, 0.6 * qs), false);
                        ctx.LineTo(new Point(mw * 0.34, 0.6 * qs));
                        break;
                    default:
                        double depth = moodKey == "laugh" ? 7.8 * qs : 4.2 * qs;
                        ctx.BeginFigure(new Point(-mw / 2, 0), false);
                        ctx.QuadraticBezierTo(new Point(0, depth), new Point(mw / 2, 0));
                        break;
                }
                ctx.EndFigure(false);
            }
            _mouthGeos[mk] = mouth;
        }
        using (dc.PushTransform(Matrix.CreateTranslation(mx, my)))
            dc.DrawGeometry(null, pen, mouth);
    }

    /// <summary>
    /// 幽灵款：半圆脑袋 + 三段流动波浪底边 + 悬浮漂浮 + 完整眨眼/表情/情境/配饰联动。
    /// </summary>
    private void DrawGhost(DrawingContext dc, double cx, double cy, double baseW, double baseH,
        double s, double alpha, Color eyeColor, Color petAccent, Color cheekColor, Color pink, bool lightBg,
        string mood, double blink, double ex, double ey, double now)
    {
        double w = baseW * 2.05, h = baseH * 1.15;
        double floatY = Math.Sin(now * 2.5) * 1.4 * s;
        double top = cy - h * 0.62 + floatY;
        double by = top + h * 0.62;

        // 身体：上半圆 + 3 段动态起伏波浪底边
        var body = new StreamGeometry();
        using (var c = body.Open())
        {
            c.BeginFigure(new Point(cx - w / 2, by), true);
            c.ArcTo(new Point(cx + w / 2, by), new Size(w / 2, h * 0.62), 0, false, SweepDirection.Clockwise);
            double seg = w / 3.0;
            for (int i = 0; i < 3; i++)
            {
                double xEnd = cx + w / 2 - (i + 1) * seg;
                double waveY = by + Math.Sin(now * 4.5 + i * 1.6) * 1.1 * s;
                c.ArcTo(new Point(xEnd, i == 2 ? by : waveY), new Size(seg / 2, seg * 0.42), 0, false, SweepDirection.Clockwise);
            }
            c.EndFigure(true);
        }
        dc.DrawGeometry(RenderKit.BrushOf(Color.FromArgb((byte)(235 * alpha), eyeColor.R, eyeColor.G, eyeColor.B)), null, body);

        // 两只小圆眼（支持眨眼压扁 + 爱心/晕眩/困倦/眯眼/星星/呼噜/低电）
        double wide = Easing.Clamp(_wide.Value, -0.3, 1);
        double erX = 2.2 * s * (1 + 0.15 * wide) * (1 + 0.2 * blink);
        double erY = Math.Max(0.8 * s, 2.2 * s * (1 + 0.2 * wide) * (1 - 0.85 * blink));
        double exo = ex * 3 * s, eyo = ey * 2.2 * s;
        var darkInk = Color.FromArgb((byte)(235 * alpha), 40, 46, 62);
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
                dc.DrawLine(inkPen, new Point(rx - erX, ry + 0.6 * s), new Point(rx, ry - 1.1 * s));
                dc.DrawLine(inkPen, new Point(rx, ry - 1.1 * s), new Point(rx + erX, ry + 0.6 * s));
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

        // 腮红
        double bl = Easing.Clamp(_blush.Value, 0, 1);
        if (bl > 0.02)
        {
            var blushBrush = RenderKit.BrushOf(Color.FromArgb((byte)(150 * bl * alpha), cheekColor.R, cheekColor.G, cheekColor.B));
            dc.DrawEllipse(blushBrush, null, new Point(cx - baseW * 0.65 + exo, top + h * 0.48 + eyo), 2.8 * s, 1.5 * s);
            dc.DrawEllipse(blushBrush, null, new Point(cx + baseW * 0.65 + exo, top + h * 0.48 + eyo), 2.8 * s, 1.5 * s);
        }

        // 小嘴
        if (mood is "surprise" or "peek" or "music")
        {
            dc.DrawEllipse(null, inkPen, new Point(cx + exo, top + h * 0.50 + eyo), 1.5 * s, 1.8 * s);
        }
        else if (mood == "focus")
        {
            double my = top + h * 0.50 + eyo;
            dc.DrawLine(inkPen, new Point(cx + exo - 1.5 * s, my), new Point(cx + exo + 1.5 * s, my));
        }
        else
        {
            double my = top + h * 0.49 + eyo;
            double mw = 3.4 * s;
            if (mood is "pout" or "low_battery")
            {
                dc.DrawLine(inkPen, new Point(cx + exo - mw * 0.45, my + 0.8 * s), new Point(cx + exo, my - 0.8 * s));
                dc.DrawLine(inkPen, new Point(cx + exo, my - 0.8 * s), new Point(cx + exo + mw * 0.45, my + 0.8 * s));
            }
            else
            {
                double depth = mood is "laugh" or "celebrate" ? 2.4 * s : 1.5 * s;
                dc.DrawLine(inkPen, new Point(cx + exo - mw * 0.5, my), new Point(cx + exo, my + depth));
                dc.DrawLine(inkPen, new Point(cx + exo, my + depth), new Point(cx + exo + mw * 0.5, my));
            }
        }

        DrawAccessory(dc, cx + ex * 2.0 * s, top + 0.4 * s, firstEye, lastEye, w * 0.96, 5.2 * s, 5.2 * s, s, alpha, petAccent, lightBg, now, isMono: false);
        DrawContextEffects(dc, firstEye, new Point(lastEye.X + 4 * s, lastEye.Y), s, alpha, eyeColor, petAccent, pink, lightBg, mood, now);
    }

    private static StreamGeometry GetHappyArcGeometry(double width, double height)
    {
        int w20 = Math.Max(1, (int)Math.Round(width * 20));
        int h20 = Math.Max(1, (int)Math.Round(height * 20));
        var key = (w20, h20);
        if (_happyArcGeos.TryGetValue(key, out var g)) return g;
        if (_happyArcGeos.Count > 64) _happyArcGeos.Clear();
        double hw = w20 * 0.025;
        double hh = h20 * 0.05;
        g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(-hw, hh * 0.35), false);
            ctx.QuadraticBezierTo(new Point(0, -hh * 0.95), new Point(hw, hh * 0.35));
            ctx.EndFigure(false);
        }
        return _happyArcGeos[key] = g;
    }

    private static StreamGeometry CreateUnitBolt()
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(0.18, -1.0), true);
            c.LineTo(new Point(-0.52, 0.08));
            c.LineTo(new Point(0.02, 0.08));
            c.LineTo(new Point(-0.20, 1.0));
            c.LineTo(new Point(0.55, -0.14));
            c.LineTo(new Point(0.02, -0.14));
            c.EndFigure(true);
        }
        return g;
    }

    private static StreamGeometry CreateUnitCrown()
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(-0.85, 0), true);
            c.LineTo(new Point(-1.0, -0.82));
            c.LineTo(new Point(-0.42, -0.40));
            c.LineTo(new Point(0, -1.0));
            c.LineTo(new Point(0.42, -0.40));
            c.LineTo(new Point(1.0, -0.82));
            c.LineTo(new Point(0.85, 0));
            c.EndFigure(true);
        }
        return g;
    }

    private static StreamGeometry CreateUnitLeaf()
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(0, 0), true);
            c.QuadraticBezierTo(new Point(0.55, -0.78), new Point(1.0, -0.15));
            c.QuadraticBezierTo(new Point(0.45, 0.35), new Point(0, 0));
            c.EndFigure(true);
        }
        return g;
    }

    private static StreamGeometry CreateUnitDrop()
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(0, -1.0), true);
            c.CubicBezierTo(new Point(0.75, -0.05), new Point(0.95, 0.95), new Point(0, 0.95));
            c.CubicBezierTo(new Point(-0.95, 0.95), new Point(-0.75, -0.05), new Point(0, -1.0));
            c.EndFigure(true);
        }
        return g;
    }

    private static StreamGeometry CreateUnitBowWing()
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(0, 0), true);
            c.LineTo(new Point(1.0, -0.68));
            c.QuadraticBezierTo(new Point(1.12, 0), new Point(1.0, 0.68));
            c.LineTo(new Point(0, 0));
            c.EndFigure(true);
        }
        return g;
    }

    private static StreamGeometry CreateUnitNote()
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            // 音符圆头
            c.BeginFigure(new Point(-0.55, 0.55), true);
            c.CubicBezierTo(new Point(-0.55, 0.15), new Point(0.15, 0.10), new Point(0.15, 0.45));
            c.CubicBezierTo(new Point(0.15, 0.85), new Point(-0.55, 0.95), new Point(-0.55, 0.55));
            c.EndFigure(true);
            // 符干 + 符尾
            c.BeginFigure(new Point(0.02, 0.42), true);
            c.LineTo(new Point(0.02, -0.95));
            c.LineTo(new Point(0.22, -0.95));
            c.QuadraticBezierTo(new Point(0.82, -0.62), new Point(0.70, -0.10));
            c.QuadraticBezierTo(new Point(0.55, -0.45), new Point(0.22, -0.58));
            c.LineTo(new Point(0.22, 0.42));
            c.EndFigure(true);
        }
        return g;
    }

    private static void DrawHeart(DrawingContext dc, IBrush brush, double cx, double cy, double size)
    {
        using (dc.PushTransform(Matrix.CreateScale(size, size) * Matrix.CreateTranslation(cx, cy)))
            dc.DrawGeometry(brush, null, _unitHeart);
    }

    private static void DrawSparkle(DrawingContext dc, IBrush brush, double cx, double cy, double r)
    {
        using (dc.PushTransform(Matrix.CreateScale(r, r) * Matrix.CreateTranslation(cx, cy)))
            dc.DrawGeometry(brush, null, _unitSparkle);
    }

    private static StreamGeometry CreateUnitHeart()
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(0, 0.42), true);
            c.CubicBezierTo(new Point(-0.9, -0.05), new Point(-0.45, -0.75), new Point(0, -0.28));
            c.CubicBezierTo(new Point(0.45, -0.75), new Point(0.9, -0.05), new Point(0, 0.42));
            c.EndFigure(true);
        }
        return g;
    }

    private static StreamGeometry CreateUnitSparkle()
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(0, -1), true);
            c.QuadraticBezierTo(new Point(0, 0), new Point(1, 0));
            c.QuadraticBezierTo(new Point(0, 0), new Point(0, 1));
            c.QuadraticBezierTo(new Point(0, 0), new Point(-1, 0));
            c.QuadraticBezierTo(new Point(0, 0), new Point(0, -1));
            c.EndFigure(true);
        }
        return g;
    }
}
