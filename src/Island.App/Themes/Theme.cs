using System;
using System.Windows.Media;
using Island.Core.Monitoring;

namespace Island.App.Themes;

/// <summary>语义颜色 token：UI 只引用语义，不写死具体色值。全部内置色板由共享核心 <see cref="ThemeCatalog"/> 投影生成。</summary>
public sealed record Palette
{
    public Color Surface { get; init; }
    public Color SurfaceAlt { get; init; }
    public Color Text { get; init; }
    public Color TextDim { get; init; }
    public Color Accent { get; init; }
    public Color Rim { get; init; }
    public Color Up { get; init; }   // A股习惯：涨=红；兼作 critical 级别色
    public Color Down { get; init; } // 跌=绿

    // BrimDeck 式分级/层次 token（PanelTheme 的 warning / textTertiary / ringTrack）：
    // 读数 ≥70% 用 Warning，≥90% 用 Up（critical）；Track 是表盘/进度条的轨道色；Hairline 是胶囊分组细分隔线。
    public Color Warning { get; init; } = Color.FromRgb(0xFF, 0x9F, 0x0A);
    public Color TextTertiary { get; init; } = Color.FromRgb(0x8E, 0x9A, 0xB4);
    public Color Track { get; init; } = Color.FromRgb(0x3A, 0x3A, 0x3C);
    public Color Hairline { get; init; } = Color.FromRgb(0x45, 0x45, 0x49);

    /// <summary>表面是否为深色（封面取色的亮度钳制基准，BrimDeck PanelPalette.IsDark 同款）。</summary>
    public bool IsDark => (Surface.R * 299 + Surface.G * 587 + Surface.B * 114) / 1000 < 140;

    /// <summary>像素主题：直角（3px 微圆角）。</summary>
    public bool SquareCorners { get; init; }

    private static Color FromRgba(RgbaColor c) => Color.FromArgb(c.A, c.R, c.G, c.B);

    public static Palette FromSpec(ThemeSpec spec) => new()
    {
        Surface = FromRgba(spec.Surface),
        SurfaceAlt = FromRgba(spec.SurfaceAlt),
        Text = FromRgba(spec.Text),
        TextDim = FromRgba(spec.TextDim),
        TextTertiary = FromRgba(spec.TextTertiary),
        Hairline = FromRgba(spec.Hairline),
        Accent = FromRgba(spec.Accent),
        Rim = FromRgba(spec.Rim),
        Track = FromRgba(spec.Track),
        Warning = FromRgba(spec.Warning),
        Up = FromRgba(spec.Up),
        Down = FromRgba(spec.Down),
        SquareCorners = spec.SquareCorners,
    };

    /// <summary>默认深色（与 macOS 版 Apple 风格中性色阶一致：#1C1C1E 胶囊底 + 系统蓝强调）。</summary>
    public static Palette Dark { get; } = FromSpec(ThemeCatalog.Dark);
    public static Palette Light { get; } = FromSpec(ThemeCatalog.Light);
    public static Palette OneDark { get; } = FromSpec(ThemeCatalog.OneDark);
    public static Palette GitHubDark { get; } = FromSpec(ThemeCatalog.GitHubDark);
    public static Palette Dracula { get; } = FromSpec(ThemeCatalog.Dracula);
    public static Palette NightOwl { get; } = FromSpec(ThemeCatalog.NightOwl);
    public static Palette IslandDay { get; } = FromSpec(ThemeCatalog.IslandDay);
    public static Palette IslandNight { get; } = FromSpec(ThemeCatalog.IslandNight);
    public static Palette Cyberpunk { get; } = FromSpec(ThemeCatalog.Cyberpunk);
    public static Palette Pixel { get; } = FromSpec(ThemeCatalog.Pixel);

    /// <summary>海岛假日日夜切换时刻（本地时间，与 macOS 版一致：06:30–18:30 白天）。</summary>
    public static readonly TimeSpan IslandDayStart = ThemeCatalog.IslandDayStart;
    public static readonly TimeSpan IslandNightStart = ThemeCatalog.IslandNightStart;

    public static bool IsIslandDaytime(DateTime local) => ThemeCatalog.IsIslandDaytime(local);

    public static Palette IslandAt(DateTime local) => ThemeCatalog.IsIslandDaytime(local) ? IslandDay : IslandNight;

    public static DateTime NextIslandSwitch(DateTime local) => ThemeCatalog.NextIslandSwitch(local);

    /// <summary>海岛假日（默认跟随当前时段日/夜版）。</summary>
    public static Palette Island => IslandAt(DateTime.Now);

    /// <summary>按名称取主题（托盘菜单/设置用）。</summary>
    public static Palette? ByName(string name) => name switch
    {
        "Dark" => Dark, "Light" => Light, "OneDark" => OneDark,
        "GitHubDark" => GitHubDark, "Dracula" => Dracula, "NightOwl" => NightOwl,
        "Island" or "IslandAuto" => IslandAt(DateTime.Now),
        "IslandDay" => IslandDay, "IslandNight" => IslandNight,
        "Cyberpunk" => Cyberpunk, "Pixel" => Pixel,
        _ => null,
    };

    public SolidColorBrush Brush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
