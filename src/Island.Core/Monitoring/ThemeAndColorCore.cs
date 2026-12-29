using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Island.Core.Monitoring;

/// <summary>纯平台无关色彩数学工具（混合 / 透明度 / WCAG 相对亮度与对比度 / HSV 转换 / 浅底可读压暗）。</summary>
public static class ColorMath
{
    public static RgbaColor MixColor(RgbaColor a, RgbaColor b, double t)
    {
        t = Math.Clamp(double.IsFinite(t) ? t : 0.0, 0.0, 1.0);
        return new RgbaColor(
            (byte)Math.Clamp(Math.Round(a.A + (b.A - a.A) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.R + (b.R - a.R) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.G + (b.G - a.G) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.B + (b.B - a.B) * t), 0, 255));
    }

    public static RgbaColor WithAlpha(RgbaColor c, double alpha)
        => new((byte)Math.Clamp(Math.Round(double.IsFinite(alpha) ? alpha : 0.0), 0, 255), c.R, c.G, c.B);

    public static double RelativeLuminance(RgbaColor c)
    {
        static double Lin(byte b)
        {
            double x = b / 255.0;
            return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    public static double ContrastRatio(double l1, double l2)
    {
        double hi = Math.Max(l1, l2);
        double lo = Math.Min(l1, l2);
        return (hi + 0.05) / (lo + 0.05);
    }

    public static double ContrastRatio(RgbaColor a, RgbaColor b)
        => ContrastRatio(RelativeLuminance(a), RelativeLuminance(b));

    public static (double H, double S, double V) ColorToHsv(RgbaColor c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double d = max - min;
        double h = 0.0;
        if (d > 0.0)
        {
            if (max == r) h = ((g - b) / d) % 6.0;
            else if (max == g) h = (b - r) / d + 2.0;
            else h = (r - g) / d + 4.0;
            h *= 60.0;
            if (h < 0.0) h += 360.0;
        }
        return (h, max == 0.0 ? 0.0 : d / max, max);
    }

    public static RgbaColor ColorFromHsv(double h, double s, double v)
    {
        double hn = double.IsFinite(h) ? ((h % 360.0) + 360.0) % 360.0 : 0.0;
        double sn = Math.Clamp(double.IsFinite(s) ? s : 0.0, 0.0, 1.0);
        double vn = Math.Clamp(double.IsFinite(v) ? v : 0.0, 0.0, 1.0);
        double c = vn * sn;
        double x = c * (1.0 - Math.Abs((hn / 60.0) % 2.0 - 1.0));
        double m = vn - c;
        (double r, double g, double b) = hn switch
        {
            < 60.0 => (c, x, 0.0),
            < 120.0 => (x, c, 0.0),
            < 180.0 => (0.0, c, x),
            < 240.0 => (0.0, x, c),
            < 300.0 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        return RgbaColor.FromRgb(
            (byte)Math.Clamp(Math.Round((r + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((g + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((b + m) * 255.0), 0, 255));
    }

    public static RgbaColor Mute(RgbaColor c, RgbaColor toward, double towardShare)
    {
        double t = Math.Clamp(double.IsFinite(towardShare) ? towardShare : 0.0, 0.0, 1.0);
        return RgbaColor.FromRgb(
            (byte)Math.Clamp(Math.Round(c.R + (toward.R - c.R) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(c.G + (toward.G - c.G) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(c.B + (toward.B - c.B) * t), 0, 255));
    }

    public static RgbaColor Readable(RgbaColor c, RgbaColor surface, bool isDark, double minContrast = 3.0)
    {
        if (isDark) return c;
        double bg = RelativeLuminance(surface);
        if (ContrastRatio(RelativeLuminance(c), bg) >= minContrast) return c;
        var hsv = ColorToHsv(c);
        for (int i = 1; i <= 12; i++)
        {
            double v = hsv.V * (1.0 - i * 0.07);
            double s = Math.Min(1.0, hsv.S + i * 0.03);
            var cand = ColorFromHsv(hsv.H, s, Math.Max(0.08, v));
            if (ContrastRatio(RelativeLuminance(cand), bg) >= minContrast)
                return cand.WithAlpha(c.A);
        }
        return ColorFromHsv(hsv.H, Math.Min(1.0, hsv.S + 0.3), 0.15).WithAlpha(c.A);
    }

    public static RgbaColor Readable(RgbaColor c, ThemeSpec spec, double minContrast = 3.0)
        => Readable(c, spec.Surface, spec.IsDark, minContrast);
}

/// <summary>跨平台统一主题色板定义（纯 ARGB token，供 Windows WPF 与 macOS Avalonia 各自投影为平台 Palette）。</summary>
public sealed record ThemeSpec
{
    public RgbaColor Surface { get; init; }
    public RgbaColor Elevated { get; init; }
    public RgbaColor Fill { get; init; }
    public RgbaColor SurfaceAlt { get; init; }
    public RgbaColor Text { get; init; }
    public RgbaColor TextDim { get; init; }
    public RgbaColor TextTertiary { get; init; }
    public RgbaColor Hairline { get; init; }
    public RgbaColor Rim { get; init; }
    public RgbaColor Track { get; init; }
    public RgbaColor Accent { get; init; }
    public RgbaColor Selection { get; init; }
    public RgbaColor Warning { get; init; }
    public RgbaColor Up { get; init; }
    public RgbaColor Down { get; init; }
    public bool SquareCorners { get; init; }

    public bool IsDark => (Surface.R * 299 + Surface.G * 587 + Surface.B * 114) / 1000 < 140;
}

/// <summary>内置主题统一色板目录与海岛假日日夜切换策略（单一事实来源）。</summary>
public static class ThemeCatalog
{
    private static RgbaColor Rgb(byte r, byte g, byte b) => RgbaColor.FromRgb(r, g, b);

    /// <summary>海岛假日日夜切换时刻（本地时间 06:30–18:30 为白天，与双端既有契约及 ThemeTests 保持一致）。</summary>
    public static readonly TimeSpan IslandDayStart = new(6, 30, 0);
    public static readonly TimeSpan IslandNightStart = new(18, 30, 0);

    public static ThemeSpec Dark { get; } = new()
    {
        Surface = Rgb(0x1C, 0x1C, 0x1E),
        Elevated = Rgb(0x2A, 0x2A, 0x2D),
        Fill = Rgb(0x3A, 0x3A, 0x3C),
        SurfaceAlt = Rgb(0x25, 0x25, 0x27),
        Text = Rgb(0xF2, 0xF2, 0xF7),
        TextDim = Rgb(0xA3, 0xA3, 0xAA),
        TextTertiary = Rgb(0x8E, 0x9A, 0xB4),
        Hairline = Rgb(0x45, 0x45, 0x49),
        Rim = Rgb(0x38, 0x38, 0x3C),
        Track = Rgb(0x3A, 0x3A, 0x3C),
        Accent = Rgb(0x0A, 0x84, 0xFF),
        Selection = Rgb(0x0A, 0x84, 0xFF),
        Warning = Rgb(0xFF, 0x9F, 0x0A),
        Up = Rgb(0xFF, 0x45, 0x50),
        Down = Rgb(0x30, 0xD1, 0x58),
    };

    public static ThemeSpec Light { get; } = new()
    {
        Surface = Rgb(0xF2, 0xF2, 0xF5),
        Elevated = Rgb(0xFF, 0xFF, 0xFF),
        Fill = Rgb(0xE8, 0xE8, 0xED),
        SurfaceAlt = Rgb(0xE8, 0xE8, 0xED),
        Text = Rgb(0x1C, 0x1C, 0x1E),
        TextDim = Rgb(0x6E, 0x6E, 0x73),
        TextTertiary = Rgb(0x6B, 0x72, 0x80),
        Hairline = Rgb(0xDE, 0xDE, 0xE3),
        Rim = Rgb(0xD8, 0xDC, 0xE6),
        Track = Rgb(0xDF, 0xE1, 0xE8),
        Accent = Rgb(0x0A, 0x84, 0xFF),
        Selection = Rgb(0x0A, 0x84, 0xFF),
        Warning = Rgb(0xD9, 0x8A, 0x2B),
        Up = Rgb(0xD6, 0x30, 0x30),
        Down = Rgb(0x1E, 0xA0, 0x5A),
    };

    public static ThemeSpec OneDark { get; } = new()
    {
        Surface = Rgb(0x28, 0x2C, 0x34),
        Elevated = Rgb(0x2E, 0x33, 0x3C),
        Fill = Rgb(0x39, 0x3F, 0x49),
        SurfaceAlt = Rgb(0x3E, 0x44, 0x51),
        Text = Rgb(0xDC, 0xDF, 0xE4),
        TextDim = Rgb(0x9C, 0x99, 0xA5),
        TextTertiary = Rgb(0x8E, 0x9A, 0xB4),
        Hairline = Rgb(0x3D, 0x44, 0x4F),
        Rim = Rgb(0x5C, 0x63, 0x70),
        Track = Rgb(0x39, 0x3F, 0x49),
        Accent = Rgb(0x61, 0xAF, 0xEF),
        Selection = Rgb(0x61, 0xAF, 0xEF),
        Warning = Rgb(0xE5, 0xC0, 0x7B),
        Up = Rgb(0xE0, 0x6C, 0x75),
        Down = Rgb(0x98, 0xC3, 0x79),
    };

    public static ThemeSpec GitHubDark { get; } = new()
    {
        Surface = Rgb(0x0D, 0x11, 0x17),
        Elevated = Rgb(0x1C, 0x23, 0x2C),
        Fill = Rgb(0x21, 0x26, 0x2D),
        SurfaceAlt = Rgb(0x21, 0x27, 0x2E),
        Text = Rgb(0xE6, 0xED, 0xF3),
        TextDim = Rgb(0x8B, 0x94, 0x9E),
        TextTertiary = Rgb(0x8E, 0x9A, 0xB4),
        Hairline = Rgb(0x2A, 0x31, 0x3A),
        Rim = Rgb(0x30, 0x36, 0x40),
        Track = Rgb(0x21, 0x27, 0x2E),
        Accent = Rgb(0x2F, 0x81, 0xF7),
        Selection = Rgb(0x2F, 0x81, 0xF7),
        Warning = Rgb(0xD2, 0xA8, 0x5C),
        Up = Rgb(0xF8, 0x51, 0x49),
        Down = Rgb(0x3F, 0xB9, 0x50),
    };

    public static ThemeSpec Dracula { get; } = new()
    {
        Surface = Rgb(0x28, 0x2A, 0x36),
        Elevated = Rgb(0x31, 0x34, 0x40),
        Fill = Rgb(0x39, 0x3D, 0x4A),
        SurfaceAlt = Rgb(0x34, 0x37, 0x47),
        Text = Rgb(0xF8, 0xF8, 0xF2),
        TextDim = Rgb(0x88, 0x94, 0xAE),
        TextTertiary = Rgb(0x8E, 0x9A, 0xB4),
        Hairline = Rgb(0x45, 0x49, 0x58),
        Rim = Rgb(0x44, 0x47, 0x5A),
        Track = Rgb(0x39, 0x3D, 0x4A),
        Accent = Rgb(0xBD, 0x93, 0xF9),
        Selection = Rgb(0xBD, 0x93, 0xF9),
        Warning = Rgb(0xFF, 0xB8, 0x6C),
        Up = Rgb(0xFF, 0x55, 0x55),
        Down = Rgb(0x50, 0xFA, 0x7B),
    };

    public static ThemeSpec NightOwl { get; } = new()
    {
        Surface = Rgb(0x01, 0x1F, 0x35),
        Elevated = Rgb(0x0D, 0x28, 0x40),
        Fill = Rgb(0x10, 0x2E, 0x48),
        SurfaceAlt = Rgb(0x0B, 0x2C, 0x45),
        Text = Rgb(0xD6, 0xDE, 0xEB),
        TextDim = Rgb(0x7F, 0xA0, 0xC4),
        TextTertiary = Rgb(0x8E, 0x9A, 0xB4),
        Hairline = Rgb(0x1D, 0x3B, 0x54),
        Rim = Rgb(0x2A, 0x4C, 0x6E),
        Track = Rgb(0x10, 0x2E, 0x48),
        Accent = Rgb(0x7E, 0xC6, 0xFF),
        Selection = Rgb(0x7E, 0xC6, 0xFF),
        Warning = Rgb(0xE6, 0xB8, 0x62),
        Up = Rgb(0xEF, 0x53, 0x50),
        Down = Rgb(0x27, 0xC9, 0x3F),
    };

    public static ThemeSpec IslandDay { get; } = new()
    {
        Surface = Rgb(0xEE, 0xF3, 0xF6),
        Elevated = Rgb(0xFF, 0xFF, 0xFF),
        Fill = Rgb(0xDD, 0xE7, 0xEC),
        SurfaceAlt = Rgb(0xDD, 0xE7, 0xEC),
        Text = Rgb(0x16, 0x2A, 0x33),
        TextDim = Rgb(0x5A, 0x71, 0x7C),
        TextTertiary = Rgb(0x6D, 0x82, 0x8C),
        Hairline = Rgb(0xD3, 0xDF, 0xE5),
        Rim = Rgb(0xDA, 0xE4, 0xE9),
        Track = Rgb(0xDD, 0xE7, 0xEC),
        Accent = Rgb(0x0B, 0x7A, 0x8C),
        Selection = Rgb(0x0B, 0x7A, 0x8C),
        Warning = Rgb(0xB8, 0x74, 0x00),
        Up = Rgb(0xC0, 0x39, 0x39),
        Down = Rgb(0x17, 0x8C, 0x55),
    };

    public static ThemeSpec IslandNight { get; } = IslandDay with
    {
        Surface = Rgb(0x14, 0x1E, 0x24),
        Elevated = Rgb(0x22, 0x32, 0x3B),
        Fill = Rgb(0x2A, 0x3B, 0x44),
        SurfaceAlt = Rgb(0x22, 0x32, 0x3B),
        Text = Rgb(0xE8, 0xF1, 0xF5),
        TextDim = Rgb(0x9A, 0xB0, 0xBA),
        TextTertiary = Rgb(0x78, 0x90, 0x9B),
        Hairline = Rgb(0x32, 0x45, 0x50),
        Rim = Rgb(0x28, 0x3A, 0x44),
        Track = Rgb(0x2A, 0x3B, 0x44),
        Accent = Rgb(0x27, 0xB5, 0xB5),
        Selection = Rgb(0x27, 0xB5, 0xB5),
        Warning = Rgb(0xFF, 0x9F, 0x0A),
        Up = Rgb(0xFF, 0x6B, 0x6B),
        Down = Rgb(0x4E, 0xC9, 0xB0),
    };

    public static ThemeSpec Cyberpunk { get; } = new()
    {
        Surface = Rgb(0x0A, 0x0E, 0x14),
        Elevated = Rgb(0x19, 0x1F, 0x28),
        Fill = Rgb(0x1B, 0x22, 0x2C),
        SurfaceAlt = Rgb(0x15, 0x1B, 0x24),
        Text = Rgb(0xF3, 0xF3, 0xF3),
        TextDim = Rgb(0x7B, 0x96, 0xFF),
        TextTertiary = Rgb(0x8E, 0x9A, 0xB4),
        Hairline = Rgb(0x24, 0x2E, 0x3A),
        Rim = Rgb(0x2A, 0x3B, 0x55),
        Track = Rgb(0x1B, 0x22, 0x2C),
        Accent = Rgb(0xFB, 0xD5, 0x2C),
        Selection = Rgb(0xFB, 0xD5, 0x2C),
        Warning = Rgb(0xFF, 0xC5, 0x3C),
        Up = Rgb(0xFF, 0x00, 0x3C),
        Down = Rgb(0x00, 0xF0, 0xFF),
    };

    public static ThemeSpec Pixel { get; } = new()
    {
        Surface = Rgb(0x00, 0x00, 0x00),
        Elevated = Rgb(0x16, 0x16, 0x16),
        Fill = Rgb(0x1C, 0x1C, 0x1C),
        SurfaceAlt = Rgb(0x14, 0x14, 0x14),
        Text = Rgb(0xFF, 0xB0, 0x00),
        TextDim = Rgb(0xB8, 0x7A, 0x00),
        TextTertiary = Rgb(0xB5, 0x80, 0x00),
        Hairline = Rgb(0x40, 0x2C, 0x00),
        Rim = Rgb(0x55, 0x3A, 0x00),
        Track = Rgb(0x2A, 0x1E, 0x00),
        Accent = Rgb(0xFF, 0xB0, 0x00),
        Selection = Rgb(0xFF, 0xB0, 0x00),
        Warning = Rgb(0xFF, 0x77, 0x00),
        Up = Rgb(0xFF, 0x44, 0x00),
        Down = Rgb(0x00, 0xFF, 0x88),
        SquareCorners = true,
    };

    public static bool IsIslandDaytime(DateTime local)
    {
        var t = local.TimeOfDay;
        return t >= IslandDayStart && t < IslandNightStart;
    }

    public static ThemeSpec IslandAt(DateTime local) => IsIslandDaytime(local) ? IslandDay : IslandNight;

    public static ThemeSpec Island => IslandAt(DateTime.Now);

    public static DateTime NextIslandSwitch(DateTime local)
    {
        var today = local.Date;
        var day = today + IslandDayStart;
        var night = today + IslandNightStart;
        if (local < day) return day;
        if (local < night) return night;
        return day.AddDays(1);
    }

    public static ThemeSpec? ByName(string? name) => name switch
    {
        "Dark" => Dark,
        "Light" => Light,
        "OneDark" => OneDark,
        "GitHubDark" => GitHubDark,
        "Dracula" => Dracula,
        "NightOwl" => NightOwl,
        "Island" or "IslandAuto" => IslandAt(DateTime.Now),
        "IslandDay" => IslandDay,
        "IslandNight" => IslandNight,
        "Cyberpunk" => Cyberpunk,
        "Pixel" => Pixel,
        _ => null,
    };
}

/// <summary>天气矢量图标分类（平台无关枚举，UI 层映射为各自 Glyph）。</summary>
public enum WeatherGlyphKind
{
    Sun,
    Cloud,
    Rain,
    Snow,
    Fog,
    Bolt,
}

/// <summary>收起态时间胶囊、天气与 AI 额度读数格式化辅助（跨平台共用）。</summary>
public static class CompactDisplayHelpers
{
    public static string TimePeriodLabel(int hour) => hour switch
    {
        < 5 or >= 23 => "深夜",
        < 7 => "清晨",
        < 11 => "上午",
        < 13 => "中午",
        < 17 => "下午",
        < 19 => "傍晚",
        _ => "晚上",
    };

    public static string WeekdayShort(DayOfWeek d) => d switch
    {
        DayOfWeek.Monday => "周一",
        DayOfWeek.Tuesday => "周二",
        DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四",
        DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六",
        DayOfWeek.Sunday => "周日",
        _ => "",
    };

    public static WeatherGlyphKind WeatherGlyph(string? condition)
    {
        string c = condition ?? "";
        if (c.Contains('雷')) return WeatherGlyphKind.Bolt;
        if (c.Contains('雨')) return WeatherGlyphKind.Rain;
        if (c.Contains('雪')) return WeatherGlyphKind.Snow;
        if (c.Contains('雾') || c.Contains('霾')) return WeatherGlyphKind.Fog;
        if (c.Contains('云') || c.Contains('阴')) return WeatherGlyphKind.Cloud;
        return WeatherGlyphKind.Sun;
    }

    public static RgbaColor WeatherColor(string? condition, RgbaColor textDim)
    {
        string c = condition ?? "";
        if (c.Contains('雷')) return RgbaColor.FromRgb(0xC9, 0xA6, 0xFF);
        if (c.Contains('雨')) return RgbaColor.FromRgb(0x6F, 0xB8, 0xFF);
        if (c.Contains('雪')) return RgbaColor.FromRgb(0xA8, 0xE6, 0xF0);
        if (c.Contains('雾') || c.Contains('霾')) return textDim;
        if (c.Contains('云') || c.Contains('阴')) return RgbaColor.FromRgb(0x9F, 0xB4, 0xD0);
        return RgbaColor.FromRgb(0xFF, 0xC4, 0x6B);
    }

    public static string FormatCompactAiReadout(QuotaColumnSnapshot snap, bool globalShowRemaining)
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
}

/// <summary>网络流量统计子视图的排序与日窗切片纯函数（双端 MonitorPage / IslandCanvas 共用）。</summary>
public static class TrafficQueryHelpers
{
    public static (long Down, long Up) AdapterPeriodBytes(AdapterTrafficStat a, int range) => range switch
    {
        0 => (a.TodayDown, a.TodayUp),
        1 => (a.Days7Down, a.Days7Up),
        _ => (a.Days30Down, a.Days30Up),
    };

    public static AdapterTrafficStat[] SortAdaptersByPeriod(AdapterTrafficStat[]? raw, int range)
    {
        if (raw is null || raw.Length == 0) return Array.Empty<AdapterTrafficStat>();
        var arr = new AdapterTrafficStat[raw.Length];
        Array.Copy(raw, arr, raw.Length);
        Array.Sort(arr, (a, b) =>
        {
            var (ad, au) = AdapterPeriodBytes(a, range);
            var (bd, bu) = AdapterPeriodBytes(b, range);
            int c = (Math.Max(0L, bd) + Math.Max(0L, bu)).CompareTo(Math.Max(0L, ad) + Math.Max(0L, au));
            if (c != 0) return c;
            int up = b.IsUp.CompareTo(a.IsUp);
            return up != 0 ? up : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return arr;
    }

    public static DailyTrafficPoint[] SelectDailyWindow(DailyTrafficPoint[]? history, int days, DateTime? todayOverride = null)
    {
        if (days <= 0) return Array.Empty<DailyTrafficPoint>();
        if (history is { Length: > 0 } && history.Length >= days)
        {
            var slice = new DailyTrafficPoint[days];
            Array.Copy(history, history.Length - days, slice, 0, days);
            return slice;
        }
        var byDate = new Dictionary<string, DailyTrafficPoint>(StringComparer.Ordinal);
        if (history is not null)
        {
            foreach (var p in history)
                if (!string.IsNullOrEmpty(p.Date)) byDate[p.Date] = p;
        }
        var today = (todayOverride ?? DateTime.Today).Date;
        var res = new DailyTrafficPoint[days];
        for (int i = 0; i < days; i++)
        {
            string ds = today.AddDays(-(days - 1 - i)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            res[i] = byDate.TryGetValue(ds, out var hit) ? hit : new DailyTrafficPoint { Date = ds };
        }
        return res;
    }

    public static AppTrafficStat[] SortAppTraffic(AppTrafficStat[]? raw, bool needsAdmin, bool cumulative)
    {
        if (raw is null || raw.Length == 0) return Array.Empty<AppTrafficStat>();
        var arr = new AppTrafficStat[raw.Length];
        Array.Copy(raw, arr, raw.Length);
        Array.Sort(arr, (a, b) =>
        {
            if (needsAdmin)
            {
                int c = b.ActiveConnections.CompareTo(a.ActiveConnections);
                return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            }
            if (cumulative)
            {
                int c = (b.SessionDown + b.SessionUp).CompareTo(a.SessionDown + a.SessionUp);
                if (c != 0) return c;
                int c2 = (b.DownSpeed + b.UpSpeed).CompareTo(a.DownSpeed + a.UpSpeed);
                return c2 != 0 ? c2 : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            }
            int s = (b.DownSpeed + b.UpSpeed).CompareTo(a.DownSpeed + a.UpSpeed);
            if (s != 0) return s;
            int s2 = (b.SessionDown + b.SessionUp).CompareTo(a.SessionDown + a.SessionUp);
            return s2 != 0 ? s2 : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return arr;
    }
}

/// <summary>一条文件中转架暂存记录（跨平台共享模型）。</summary>
public sealed record StagedFileItem(DateTime At, string Name, string FullPath, long Bytes, bool IsDirectory = false)
{
    public string SizeText => IsDirectory ? "文件夹" : MonitorSnapshot.FormatBytes(Bytes);
}

/// <summary>
/// 线程安全拖拽文件中转架（最多 20 条，按规范化路径去重并置顶最新拖入项，跨平台共用）。
/// </summary>
public sealed class FileTrayStore
{
    public const int MaxItems = 20;

    private readonly object _gate = new();
    private readonly List<StagedFileItem> _items = new();

    public event Action? Changed;

    public IReadOnlyList<StagedFileItem> Items
    {
        get { lock (_gate) return _items.ToList(); }
    }

    public int Count
    {
        get { lock (_gate) return _items.Count; }
    }

    /// <summary>暂存一批文件（及可选目录）路径；已存在的路径移至顶部，超 20 条从尾部淘汰。</summary>
    public void Add(IEnumerable<string> paths, bool allowDirectories = true)
    {
        if (paths is null) return;
        bool dirty = false;
        lock (_gate)
        {
            foreach (string raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                try
                {
                    string full = Path.GetFullPath(raw);
                    bool isDir = Directory.Exists(full);
                    bool isFile = !isDir && File.Exists(full);
                    if (!isFile && (!allowDirectories || !isDir)) continue;

                    long bytes = isFile ? new FileInfo(full).Length : 0;
                    string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(full));
                    if (string.IsNullOrEmpty(name)) name = full;

                    _items.RemoveAll(f => string.Equals(f.FullPath, full, StringComparison.OrdinalIgnoreCase));
                    _items.Insert(0, new StagedFileItem(DateTime.Now, name, full, bytes, isDir));
                    dirty = true;
                }
                catch { }
            }
            while (_items.Count > MaxItems)
                _items.RemoveAt(_items.Count - 1);
        }
        if (dirty) Changed?.Invoke();
    }

    public void Remove(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        bool dirty;
        lock (_gate)
            dirty = _items.RemoveAll(f => string.Equals(f.FullPath, fullPath, StringComparison.OrdinalIgnoreCase)) > 0;
        if (dirty) Changed?.Invoke();
    }

    public void Clear()
    {
        bool dirty;
        lock (_gate)
        {
            dirty = _items.Count > 0;
            _items.Clear();
        }
        if (dirty) Changed?.Invoke();
    }

    public static string FormatBytes(long bytes) => MonitorSnapshot.FormatBytes(bytes);
}
