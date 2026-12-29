using System;
using Island.App.Animation;

namespace Island.Core.Monitoring;

/// <summary>纯平台无关 ARGB/RGBA 颜色值（零 WPF / Avalonia 依赖）。</summary>
public readonly record struct RgbaColor(byte A, byte R, byte G, byte B)
{
    public static RgbaColor FromRgb(byte r, byte g, byte b) => new(255, r, g, b);
    public static RgbaColor FromArgb(byte a, byte r, byte g, byte b) => new(a, r, g, b);
    public static RgbaColor FromArgb(uint argb) => new(
        (byte)(argb >> 24),
        (byte)(argb >> 16),
        (byte)(argb >> 8),
        (byte)argb);

    public uint ToArgb() => ((uint)A << 24) | ((uint)R << 16) | ((uint)G << 8) | B;
    public RgbaColor WithAlpha(byte a) => new(a, R, G, B);
}

/// <summary>小形象渲染所需的一组协调色值（眼、光晕、主强调、次强调、腮红）。</summary>
public readonly record struct PetFaceColors(
    RgbaColor Eye,
    RgbaColor Glow,
    RgbaColor Accent,
    RgbaColor Secondary,
    RgbaColor Cheek);

/// <summary>
/// 小形象、桌面悬浮宠、液态玻璃与剪贴板保留策略的跨平台设置目录单一事实来源。
/// 所有中文标签均为 <see cref="I18n"/> 已登记词条，供双端菜单与设置中心直接消费。
/// </summary>
public static class PetUiCatalog
{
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

    public static readonly (string Id, string Label)[] DesktopPetSizes =
    {
        ("small", "小号"),
        ("medium", "中号"),
        ("large", "大号"),
    };

    public static readonly (string Id, string Label)[] GlassReflections =
    {
        ("soft", "自然融合（默认）"),
        ("subtle", "低调微光"),
        ("crystal", "晶莹通透"),
        ("off", "关闭（经典纯色）"),
    };

    public static readonly (string Id, string Label)[] ClipRetentions =
    {
        ("session", "退出时清除（纯内存）"),
        ("1d", "保留 1 天"),
        ("7d", "保留 7 天"),
        ("30d", "保留 30 天"),
    };
}

/// <summary>
/// 小形象跨平台配色解析器（8 款式 × 9 配色主题 × 浅底/深底/透明桌面悬浮 100% 对齐）。
/// </summary>
public static class PetFacePalette
{
    public static bool IsLightBackdrop(RgbaColor surfaceColor, bool transparentBackdrop)
        => !transparentBackdrop
           && (0.299 * surfaceColor.R + 0.587 * surfaceColor.G + 0.114 * surfaceColor.B) > 145.0;

    public static PetFaceColors Resolve(
        string style,
        string colorTheme,
        RgbaColor surfaceColor,
        RgbaColor accentColor,
        double alpha,
        bool transparentBackdrop)
    {
        static RgbaColor A(byte a, byte r, byte g, byte b) => new(a, r, g, b);
        double clampedAlpha = Easing.Clamp(alpha, 0.0, 1.0);
        byte aFull = (byte)Math.Clamp(Math.Round(255.0 * clampedAlpha), 0, 255);
        bool lightBg = IsLightBackdrop(surfaceColor, transparentBackdrop);
        byte aGlow = (byte)Math.Clamp(Math.Round((lightBg ? 58.0 : 105.0) * clampedAlpha), 0, 255);
        var defaultCheek = A(aFull, 255, (byte)(lightBg ? 96 : 114), (byte)(lightBg ? 142 : 158));

        if (lightBg)
        {
            if (colorTheme == "white")
                return new PetFaceColors(
                    A(aFull, 38, 48, 72), A(aGlow, 90, 128, 195),
                    A(aFull, 56, 72, 108), A(aFull, 110, 134, 182), defaultCheek);

            if (colorTheme == "accent")
            {
                var deep = A(aFull,
                    (byte)(accentColor.R * 0.78),
                    (byte)(accentColor.G * 0.78),
                    (byte)(accentColor.B * 0.78));
                return new PetFaceColors(
                    deep, A(aGlow, accentColor.R, accentColor.G, accentColor.B),
                    A(aFull, accentColor.R, accentColor.G, accentColor.B), deep, defaultCheek);
            }

            if (colorTheme != "vivid")
            {
                return colorTheme switch
                {
                    "sakura" => new PetFaceColors(A(aFull, 214, 48, 118), A(aGlow, 245, 98, 158), A(aFull, 232, 74, 140), A(aFull, 196, 36, 104), A(aFull, 242, 86, 138)),
                    "ice"    => new PetFaceColors(A(aFull, 12, 128, 204), A(aGlow, 52, 168, 240), A(aFull, 24, 148, 224), A(aFull, 64, 174, 236), defaultCheek),
                    "mint"   => new PetFaceColors(A(aFull, 14, 146, 94),  A(aGlow, 42, 192, 132), A(aFull, 24, 168, 108), A(aFull, 56, 192, 136), defaultCheek),
                    "amber"  => new PetFaceColors(A(aFull, 196, 108, 12), A(aGlow, 240, 162, 42), A(aFull, 220, 132, 24), A(aFull, 228, 78, 126), defaultCheek),
                    "violet" => new PetFaceColors(A(aFull, 118, 62, 222), A(aGlow, 158, 102, 245), A(aFull, 136, 82, 236), A(aFull, 218, 84, 166), defaultCheek),
                    "coral"  => new PetFaceColors(A(aFull, 216, 72, 46),  A(aGlow, 245, 116, 84), A(aFull, 232, 92, 62),  A(aFull, 236, 148, 56), defaultCheek),
                    _        => new PetFaceColors(A(aFull, 38, 48, 72),   A(aGlow, 80, 140, 220), A(aFull, 52, 126, 218), A(aFull, 228, 86, 136), defaultCheek),
                };
            }

            return style switch
            {
                "cat"   => new PetFaceColors(A(aFull, 62, 44, 34),    A(aGlow, 236, 152, 48), A(aFull, 224, 134, 24), A(aFull, 234, 78, 140), A(aFull, 246, 98, 146)),
                "robot" => new PetFaceColors(A(aFull, 10, 140, 196),  A(aGlow, 36, 174, 235), A(aFull, 18, 168, 108), A(aFull, 24, 118, 212), defaultCheek),
                "alien" => new PetFaceColors(A(aFull, 20, 158, 84),   A(aGlow, 48, 196, 112), A(aFull, 84, 184, 24),  A(aFull, 22, 156, 208), defaultCheek),
                "frog"  => new PetFaceColors(A(aFull, 255, 255, 255), A(aGlow, 52, 184, 86),  A(aFull, 34, 168, 72),  A(aFull, 24, 142, 58),  A(aFull, 244, 98, 132)),
                "ghost" => new PetFaceColors(A(aFull, 136, 94, 232),  A(aGlow, 156, 114, 245), A(aFull, 120, 78, 222), A(aFull, 236, 92, 158), A(aFull, 248, 112, 166)),
                "pixel" => new PetFaceColors(A(aFull, 10, 142, 198),  A(aGlow, 138, 88, 235), A(aFull, 132, 76, 224), A(aFull, 228, 86, 132), defaultCheek),
                "mono"  => new PetFaceColors(A(aFull, 14, 136, 208),  A(aGlow, 54, 164, 238), A(aFull, 28, 148, 222), A(aFull, 92, 184, 238), defaultCheek),
                _       => new PetFaceColors(A(aFull, 38, 48, 72),    A(aGlow, 72, 142, 232), A(aFull, 44, 132, 228), A(aFull, 236, 96, 148), defaultCheek),
            };
        }

        if (colorTheme == "white")
            return new PetFaceColors(
                A(aFull, 240, 244, 255), A((byte)Math.Clamp(Math.Round(90.0 * clampedAlpha), 0, 255), 120, 180, 255),
                A(aFull, 240, 244, 255), A(aFull, 180, 210, 255), defaultCheek);

        if (colorTheme == "accent")
        {
            var bright = A(aFull,
                (byte)Math.Min(255, accentColor.R + (255 - accentColor.R) * 0.45),
                (byte)Math.Min(255, accentColor.G + (255 - accentColor.G) * 0.45),
                (byte)Math.Min(255, accentColor.B + (255 - accentColor.B) * 0.45));
            return new PetFaceColors(
                bright, A(aGlow, accentColor.R, accentColor.G, accentColor.B),
                A(aFull, accentColor.R, accentColor.G, accentColor.B), bright, defaultCheek);
        }

        if (colorTheme != "vivid")
        {
            return colorTheme switch
            {
                "sakura" => new PetFaceColors(A(aFull, 255, 222, 236), A(aGlow, 255, 110, 170), A(aFull, 255, 128, 182), A(aFull, 255, 182, 212), A(aFull, 255, 102, 152)),
                "ice"    => new PetFaceColors(A(aFull, 165, 232, 255), A(aGlow, 60, 180, 255),  A(aFull, 86, 212, 255),  A(aFull, 195, 242, 255), A(aFull, 255, 130, 175)),
                "mint"   => new PetFaceColors(A(aFull, 156, 250, 206), A(aGlow, 52, 224, 148),  A(aFull, 82, 240, 164),  A(aFull, 190, 255, 224), A(aFull, 255, 140, 165)),
                "amber"  => new PetFaceColors(A(aFull, 255, 232, 164), A(aGlow, 255, 182, 56),  A(aFull, 255, 194, 78),  A(aFull, 255, 140, 178), A(aFull, 255, 128, 138)),
                "violet" => new PetFaceColors(A(aFull, 220, 196, 255), A(aGlow, 172, 114, 255), A(aFull, 188, 138, 255), A(aFull, 255, 150, 212), A(aFull, 255, 120, 185)),
                "coral"  => new PetFaceColors(A(aFull, 255, 208, 188), A(aGlow, 255, 126, 92),  A(aFull, 255, 142, 104), A(aFull, 255, 198, 128), A(aFull, 255, 112, 136)),
                _        => new PetFaceColors(A(aFull, 240, 244, 255), A(aGlow, 120, 180, 255), A(aFull, 120, 195, 255), A(aFull, 255, 135, 175), defaultCheek),
            };
        }

        return style switch
        {
            "cat"   => new PetFaceColors(A(aFull, 255, 243, 218), A(aGlow, 255, 178, 82),  A(aFull, 255, 188, 92),  A(aFull, 255, 132, 182), A(aFull, 255, 126, 168)),
            "robot" => new PetFaceColors(A(aFull, 102, 224, 255), A(aGlow, 48, 188, 255),  A(aFull, 82, 245, 176),  A(aFull, 74, 168, 255),  A(aFull, 255, 130, 168)),
            "alien" => new PetFaceColors(A(aFull, 122, 245, 174), A(aGlow, 56, 224, 132),  A(aFull, 154, 255, 112), A(aFull, 110, 230, 255), A(aFull, 255, 138, 166)),
            "frog"  => new PetFaceColors(A(aFull, 246, 252, 246), A(aGlow, 72, 218, 108),  A(aFull, 84, 224, 114),  A(aFull, 60, 194, 92),   A(aFull, 255, 132, 158)),
            "ghost" => new PetFaceColors(A(aFull, 222, 206, 255), A(aGlow, 168, 126, 255), A(aFull, 198, 164, 255), A(aFull, 255, 146, 196), A(aFull, 255, 132, 182)),
            "pixel" => new PetFaceColors(A(aFull, 108, 232, 255), A(aGlow, 156, 112, 255), A(aFull, 188, 142, 255), A(aFull, 255, 142, 168), A(aFull, 255, 124, 168)),
            "mono"  => new PetFaceColors(A(aFull, 154, 232, 255), A(aGlow, 68, 176, 255),  A(aFull, 92, 198, 255),  A(aFull, 190, 244, 255), A(aFull, 255, 124, 168)),
            _       => new PetFaceColors(A(aFull, 232, 245, 255), A(aGlow, 78, 172, 255),  A(aFull, 110, 200, 255), A(aFull, 255, 144, 178), A(aFull, 255, 124, 166)),
        };
    }
}

/// <summary>
/// 小形象跨平台弹簧状态机（零 UI 依赖）：统一驱动视线、眼睑、开心月牙、困倦、瞪眼、形变、腮红、挤压回弹与眨眼节奏。
/// 静止平静态不往视线弹簧喂正弦波，确保弹簧彻底落定（<see cref="Spring.AtRest"/>=true）使宿主平滑降回 10fps 省电。
/// </summary>
public sealed class PetFaceCoreState
{
    private static readonly string[] HoverMoods = { "happy", "wink", "love", "star", "shy", "pout", "squint", "laugh" };

    public Spring Ex { get; } = new(0, 140, 0.8, 0.01);
    public Spring Ey { get; } = new(0, 140, 0.8, 0.01);
    public Spring Lh { get; } = new(0, 160, 0.75, 0.003);
    public Spring Rh { get; } = new(0, 160, 0.75, 0.003);
    public Spring Tired { get; } = new(0, 60, 1.0, 0.003);
    public Spring Wide { get; } = new(0, 220, 0.45, 0.003);
    public Spring Morph { get; } = new(0, 200, 0.7, 0.003);
    public Spring Blush { get; } = new(0, 120, 0.9, 0.003);
    public Spring Squash { get; } = new(0, 260, 0.45, 0.003);

    private readonly Spring[] _springs;
    private readonly Func<double> _clock;
    private readonly Func<int> _localHour;

    private string _mood = "default";
    private string _lastMood = "";
    private bool _near;
    private double _lastAttention;
    private double _surpriseUntil;
    private string _reactMood = "surprise";
    private double _blinkAt;
    private bool _doubleBlink;
    private double _nextIdleGlance;
    private double _idleGlanceUntil;
    private double _idleLookX;
    private double _idleLookY;
    private double _nextIdleWink;
    private double _idleWinkUntil;
    private double _t;
    private double _lastLookX = double.NaN;
    private double _lastLookY = double.NaN;

    public string? CompanionMood { get; set; }
    public double PurrIntensity { get; set; }
    public double CelebrateIntensity { get; set; }
    public double PeekIntensity { get; set; }
    public bool IsNear => _near;
    public double NowSeconds => _clock();

    public PetFaceCoreState(Func<double>? clockSeconds = null, Func<int>? localHourProvider = null)
    {
        _clock = clockSeconds ?? (() => Environment.TickCount64 / 1000.0);
        _localHour = localHourProvider ?? (() => DateTime.Now.Hour);
        _springs = new[] { Ex, Ey, Lh, Rh, Tired, Wide, Morph, Blush, Squash };

        double now = _clock();
        _t = now;
        _lastAttention = now;
        _blinkAt = now + 2.5;
        _nextIdleGlance = now + 2.2;
        _nextIdleWink = now + Random.Shared.NextDouble() * 10.0 + 5.0;
    }

    public string CurrentMood(bool near, double? cpuTemp = null, double diskActive = 0)
        => CurrentMood(_clock(), near, cpuTemp, diskActive);

    public string CurrentMood(double now, bool near, double? cpuTemp = null, double diskActive = 0)
    {
        if (!string.IsNullOrWhiteSpace(CompanionMood))
        {
            if (!string.Equals(CompanionMood, "default", StringComparison.Ordinal))
                return CompanionMood!;
            if (now < _surpriseUntil) return _reactMood;
            if (near) return _mood;
            if (now < _idleWinkUntil) return "wink";
            return "default";
        }
        if (now < _surpriseUntil) return _reactMood;
        if (near) return _mood;
        if (cpuTemp is >= 85) return "hot";
        if (diskActive >= 95) return "dizzy";
        int hour = _localHour();
        if ((hour >= 23 || hour < 6) && now - _lastAttention > 30.0) return "sleepy";
        if (now < _idleWinkUntil) return "wink";
        return "default";
    }

    public bool IsActiveAnimation(
        double lookX,
        double lookY,
        bool near,
        double? cpuTemp = null,
        double diskActive = 0,
        bool isWinTightTracking = true)
    {
        double now = _clock();
        bool lookMoved = Math.Abs(lookX - _lastLookX) > 0.5 || Math.Abs(lookY - _lastLookY) > 0.5;
        _lastLookX = lookX;
        _lastLookY = lookY;

        bool tracking = isWinTightTracking
            ? lookMoved && Math.Abs(lookX) <= 360.0 && Math.Abs(lookY) <= 320.0
            : lookMoved && Math.Abs(lookX) <= 420.0;

        if (near || tracking || now < _surpriseUntil || now < _idleGlanceUntil || now < _idleWinkUntil)
            return true;
        if (PurrIntensity > 0.01 || CelebrateIntensity > 0.01 || PeekIntensity > 0.01)
            return true;

        string m = CurrentMood(now, near, cpuTemp, diskActive);
        if (m is "purr" or "music" or "celebrate" or "charging" or "peek" or "hot" or "dizzy"
            or "laugh" or "love" or "star" or "surprise")
            return true;
        if (string.IsNullOrWhiteSpace(CompanionMood) && (cpuTemp is >= 85 || diskActive >= 95))
            return true;

        double dur = 0.16 + 0.18 * Easing.Clamp(Tired.Value, 0, 1);
        if (now >= _blinkAt - 0.06 && now < _blinkAt + dur + 0.06)
            return true;

        foreach (var sp in _springs)
            if (!sp.AtRest) return true;
        return false;
    }

    public void React(string kind = "surprise")
    {
        double now = _clock();
        _lastAttention = now;
        switch (kind)
        {
            case "purr":
                Squash.Kick(-4.5);
                break;
            case "feed":
                Wide.Kick(5.5);
                Squash.Kick(-6.0);
                break;
            case "play":
                Wide.Kick(7.5);
                Squash.Kick(-6.8);
                break;
            case "celebrate":
                _reactMood = "celebrate";
                _surpriseUntil = now + 1.4;
                Wide.Kick(6.0);
                Squash.Kick(-8.0);
                break;
            case "peek":
                _reactMood = "peek";
                _surpriseUntil = now + 1.2;
                Wide.Kick(4.2);
                Squash.Kick(-3.0);
                break;
            case "happy":
                _reactMood = "happy";
                _surpriseUntil = now + 1.4;
                Squash.Kick(-5.0);
                break;
            case "star":
                _reactMood = "star";
                _surpriseUntil = now + 1.4;
                Wide.Kick(7.0);
                Squash.Kick(-6.0);
                break;
            default:
                _reactMood = now < _surpriseUntil
                    ? _reactMood switch { "surprise" => "laugh", "laugh" => "love", "love" => "star", _ => "surprise" }
                    : "surprise";
                _surpriseUntil = now + 1.4;
                Wide.Kick(9.0);
                Squash.Kick(-7.5);
                break;
        }
    }

    public double Step(
        double lookX,
        double lookY,
        bool near,
        double? cpuTemp = null,
        double diskActive = 0,
        double? dtOverride = null)
    {
        double now = _clock();
        double dt = Math.Clamp(dtOverride ?? (now - _t), 0.001, 0.05);
        _t = now;

        if (near && !_near)
        {
            PickMood();
            Squash.Kick(-4.2);
        }
        else if (!near && _near)
        {
            _mood = "default";
        }
        _near = near;
        if (near) _lastAttention = now;

        // 远距待机时偶尔短促扫视，随后平滑回正，彻底静止时不喂正弦波以便弹簧落定降频
        if (!near && now >= _nextIdleGlance)
        {
            _idleLookX = Random.Shared.NextDouble() * 1.2 - 0.6;
            _idleLookY = Random.Shared.NextDouble() * 0.56 - 0.28;
            _idleGlanceUntil = now + 0.20 + Random.Shared.NextDouble() * 0.24;
            _nextIdleGlance = now + 5.0 + Random.Shared.NextDouble() * 6.0;
        }
        if (!near && now >= _nextIdleWink)
        {
            _idleWinkUntil = now + 0.40;
            _nextIdleWink = now + 14.0 + Random.Shared.NextDouble() * 16.0;
        }

        string m = CurrentMood(now, near, cpuTemp, diskActive);

        double tx, ty;
        if (!near && Math.Abs(lookX) > 420.0)
        {
            bool glancing = now < _idleGlanceUntil;
            tx = glancing ? _idleLookX : 0.0;
            ty = glancing ? _idleLookY : 0.0;
        }
        else
        {
            tx = Easing.Clamp(lookX / 90.0, -1.0, 1.0);
            ty = Easing.Clamp(lookY / 60.0, -1.0, 1.0);
        }

        if (m == "shy")
        {
            tx = tx * 0.3 + 0.5;
            ty = 0.75;
        }
        else if (m == "peek")
        {
            double pk = Math.Max(0.45, PeekIntensity);
            tx = Easing.Clamp(tx * 0.45 + Math.Sin(now * 3.1) * 0.42 * pk, -1.0, 1.0);
            ty = Easing.Clamp(ty * 0.40 - 0.18 * pk, -1.0, 1.0);
        }
        else if (m == "focus")
        {
            tx *= 0.45;
            ty *= 0.45;
        }

        Ex.To(tx);
        Ey.To(ty);
        Lh.To(m switch
        {
            "happy" or "laugh" or "purr" => 1.0,
            "celebrate" => 0.92,
            "charging" => 0.65,
            "shy" => 0.55,
            "music" => 0.45,
            _ => 0.0,
        });
        Rh.To(m switch
        {
            "happy" or "laugh" or "purr" or "wink" => 1.0,
            "celebrate" => 0.92,
            "charging" => 0.65,
            "shy" => 0.55,
            "music" => 0.45,
            _ => 0.0,
        });
        Tired.To(m switch
        {
            "sleepy" => 0.72,
            "low_battery" => 0.60,
            "default" when now - _lastAttention > 60.0 => 0.55,
            _ => 0.0,
        });
        Wide.To(m switch
        {
            "surprise" => 0.35,
            "star" => 0.30,
            "peek" => 0.28,
            "celebrate" => 0.24,
            "charging" => 0.22,
            "focus" => 0.08,
            _ => 0.0,
        });
        Morph.To(m is "love" or "squint" or "pout" ? 1.0 : 0.0);
        Blush.To(m switch
        {
            "shy" => 1.0,
            "purr" => 0.95,
            "love" => 0.85,
            "celebrate" => 0.72,
            "laugh" => 0.65,
            "happy" => 0.55,
            "wink" => 0.50,
            "charging" => 0.45,
            "music" => 0.38,
            _ => 0.0,
        });
        Squash.To(0.0);

        foreach (var sp in _springs) sp.Step(dt);

        double dur = 0.16 + 0.18 * Easing.Clamp(Tired.Value, 0.0, 1.0);
        bool blinkable = m is "default" or "pout" or "shy" or "star" or "focus" or "music" or "charging" or "peek" or "low_battery";
        if (now >= _blinkAt + dur)
        {
            if (!_doubleBlink && blinkable && Random.Shared.NextDouble() < 0.22)
            {
                _doubleBlink = true;
                _blinkAt = now + 0.14;
            }
            else
            {
                _doubleBlink = false;
                double gap = 3.2 + (Math.Sin(now * 12.9898) * 0.5 + 0.5) * 3.8;
                _blinkAt = now + gap * (Tired.Value > 0.3 ? 1.6 : 1.0);
            }
        }
        if (blinkable && _blinkAt <= now && now < _blinkAt + dur)
            return Math.Sin((now - _blinkAt) / dur * Math.PI);
        return 0.0;
    }

    private void PickMood()
    {
        int idx = Random.Shared.Next(HoverMoods.Length - 1);
        string pick = HoverMoods[idx];
        if (pick == _lastMood) pick = HoverMoods[^1];
        _mood = pick;
        _lastMood = pick;
    }
}
