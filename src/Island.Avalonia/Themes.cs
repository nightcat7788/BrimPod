using System;
using Avalonia.Media;
using Island.Core.Monitoring;

namespace Island.App.Themes;

/// <summary>
/// macOS Avalonia 主题色板投影：全部内置色板统一由共享 <see cref="ThemeCatalog"/> 派生，
/// 消除与 Windows 版之间的 RGB 漂移，同时保留 Avalonia 原生 <see cref="Color"/> 字段访问契约。
/// </summary>
public sealed record Palette
{
    public Color Surface { get; init; }
    public Color Elevated { get; init; }
    public Color Fill { get; init; }
    public Color SurfaceAlt { get; init; }

    public Color Text { get; init; }
    public Color TextDim { get; init; }
    public Color TextTertiary { get; init; }

    public Color Hairline { get; init; }
    public Color Rim { get; init; }
    public Color Track { get; init; }

    public Color Accent { get; init; }
    public Color Selection { get; init; }
    public Color Warning { get; init; }
    public Color Up { get; init; }
    public Color Down { get; init; }

    public bool IsDark => (Surface.R * 299 + Surface.G * 587 + Surface.B * 114) / 1000 < 140;
    public bool SquareCorners { get; init; }

    private static Color ToAv(RgbaColor c) => Color.FromArgb(c.A, c.R, c.G, c.B);

    public static Palette FromSpec(ThemeSpec spec) => new()
    {
        Surface = ToAv(spec.Surface),
        Elevated = ToAv(spec.Elevated),
        Fill = ToAv(spec.Fill),
        SurfaceAlt = ToAv(spec.SurfaceAlt),
        Text = ToAv(spec.Text),
        TextDim = ToAv(spec.TextDim),
        TextTertiary = ToAv(spec.TextTertiary),
        Hairline = ToAv(spec.Hairline),
        Rim = ToAv(spec.Rim),
        Track = ToAv(spec.Track),
        Accent = ToAv(spec.Accent),
        Selection = ToAv(spec.Selection),
        Warning = ToAv(spec.Warning),
        Up = ToAv(spec.Up),
        Down = ToAv(spec.Down),
        SquareCorners = spec.SquareCorners,
    };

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

    public static TimeSpan IslandDayStart => ThemeCatalog.IslandDayStart;
    public static TimeSpan IslandNightStart => ThemeCatalog.IslandNightStart;

    public static Palette IslandAt(DateTime local) => IsIslandDaytime(local) ? IslandDay : IslandNight;
    public static bool IsIslandDaytime(DateTime local) => ThemeCatalog.IsIslandDaytime(local);
    public static DateTime NextIslandSwitch(DateTime local) => ThemeCatalog.NextIslandSwitch(local);
    public static Palette Island => IslandAt(DateTime.Now);

    public static Palette? ByName(string name) => name switch
    {
        "Dark" => Dark,
        "Light" => Light,
        "OneDark" => OneDark,
        "GitHubDark" => GitHubDark,
        "Dracula" => Dracula,
        "NightOwl" => NightOwl,
        "Island" or "IslandAuto" => Island,
        "IslandDay" => IslandDay,
        "IslandNight" => IslandNight,
        "Cyberpunk" => Cyberpunk,
        "Pixel" => Pixel,
        _ => null,
    };
}
