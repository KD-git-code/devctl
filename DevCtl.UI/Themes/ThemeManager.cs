using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DevCtl.Core.Models;
using DevCtl.UI.Themes.Observatory;

namespace DevCtl.UI.Themes;

public sealed class ThemePalette
{
    public required ThemeInfo Info { get; init; }
    public required Color Base { get; init; }
    public required Color Secondary { get; init; }
    public required Color Accent { get; init; }
    public required Color Background { get; init; }
    public required Color Surface { get; init; }
    public required Color SurfaceElevated { get; init; }
    public required Color SurfaceSunken { get; init; }
    public required Color SidebarBackground { get; init; }
    public required Color Border { get; init; }
    public required Color BorderSubtle { get; init; }
    public required Color TextPrimary { get; init; }
    public required Color TextSecondary { get; init; }
    public required Color TextMuted { get; init; }
    public required Color TextOnAccent { get; init; }
    public required Color TextOnSecondary { get; init; }
    public required Color NavActiveBackground { get; init; }
    public required Color NavHoverBackground { get; init; }
    public required Color NavActiveForeground { get; init; }
    public required Color Success { get; init; }
    public required Color Warning { get; init; }
    public required Color Danger { get; init; }
    public required Color InfoColor { get; init; }
    public required Color ProgressTrack { get; init; }
}

public static class ThemeManager
{
    private static readonly Dictionary<string, SolidColorBrush> LiveBrushes = new(StringComparer.Ordinal);
    private static ThemePalette? _current;
    private static string _currentId = ThemeCatalog.DefaultId;

    public static event Action<ThemePalette>? ThemeChanged;
    public static ThemePalette Current => _current ?? BuildPalette(ThemeCatalog.GetOrDefault(ThemeCatalog.DefaultId));
    public static string CurrentId => _currentId;
    public static bool AnimationsEnabled { get; set; } = true;

    public static bool IsObservatoryActive => ObservatoryTheme.IsActive(_currentId);

    public static void Initialize(string? preferredThemeId = null)
    {
        var info = ResolveThemeInfo(preferredThemeId);
        ApplyTheme(info.Id, animate: false);
    }

    public static void SetTheme(string themeId)
    {
        var info = ResolveThemeInfo(themeId);
        ApplyTheme(info.Id, animate: AnimationsEnabled && SystemParameters.ClientAreaAnimation);
    }

    public static ThemeInfo ResolveThemeInfo(string? themeId)
        => ObservatoryTheme.IsActive(themeId) ? ObservatoryTheme.Info : ThemeCatalog.GetOrDefault(themeId);

    private static void ApplyTheme(string themeId, bool animate)
    {
        var info = ResolveThemeInfo(themeId);
        var palette = BuildPalette(info);
        _current = palette;
        _currentId = info.Id;

        ObservatoryTheme.ApplyOverlay(info.IsSpecialMode);
        PushToApplicationResources(palette, animate);

        var handlers = ThemeChanged;
        if (handlers is null) return;
        foreach (Action<ThemePalette> h in handlers.GetInvocationList())
        {
            try { h(palette); } catch { }
        }
    }

    public static ThemePalette BuildPalette(ThemeInfo info)
    {
        var baseC = Parse(info.BaseHex);
        var secondary = Parse(info.SecondaryHex);
        var accent = Parse(info.AccentHex);
        bool light = info.IsLight;

        Color background, surface, surfaceElevated, surfaceSunken, sidebarBg;
        Color border, borderSubtle;
        Color textPrimary, textSecondary, textMuted;
        Color navActive, navHover;

        if (light)
        {
            background = baseC;
            surface = Colors.White;
            surfaceElevated = Lerp(Colors.White, baseC, 0.05);
            surfaceSunken = Lerp(baseC, Colors.Black, 0.045);
            sidebarBg = Lerp(baseC, Colors.Black, 0.055);
            border = Lerp(baseC, Colors.Black, 0.14);
            borderSubtle = Lerp(baseC, Colors.Black, 0.08);
            textPrimary = Parse("#14171F");
            textSecondary = Parse("#3F4654");
            textMuted = Parse("#646D7E");
            navActive = WithAlpha(secondary, 0.18);
            navHover = WithAlpha(secondary, 0.09);
        }
        else
        {
            background = baseC;
            surface = Lighten(baseC, 0.065);
            surfaceElevated = Lighten(baseC, 0.115);
            surfaceSunken = Darken(baseC, 0.22);
            sidebarBg = Darken(baseC, 0.24);
            border = Lighten(baseC, 0.20);
            borderSubtle = Lighten(baseC, 0.12);
            textPrimary = Parse("#F4F4F8");
            textSecondary = Lerp(Parse("#CBD0DC"), Lighten(baseC, 0.72), 0.18);
            textMuted = Lerp(Parse("#979EB0"), Lighten(baseC, 0.58), 0.18);
            navActive = WithAlpha(secondary, 0.22);
            navHover = WithAlpha(secondary, 0.11);
        }

        var textOnSecondary = TryParse(info.OnSecondaryTextHex) ?? GetContrastingText(secondary);
        var textOnAccent = TryParse(info.OnAccentTextHex) ?? GetContrastingText(accent);

        var success = light ? Parse("#15803D") : Parse("#34D399");
        var warning = light ? Parse("#B45309") : Parse("#FBBF24");
        var danger = light ? Parse("#BE123C") : Parse("#FB7185");
        var infoColor = secondary;

        var navActiveFg = ContrastRatio(secondary, sidebarBg) >= 4.2
            ? secondary
            : (light ? Darken(secondary, 0.35) : textPrimary);

        return new ThemePalette
        {
            Info = info,
            Base = baseC,
            Secondary = secondary,
            Accent = accent,
            Background = background,
            Surface = surface,
            SurfaceElevated = surfaceElevated,
            SurfaceSunken = surfaceSunken,
            SidebarBackground = sidebarBg,
            Border = border,
            BorderSubtle = borderSubtle,
            TextPrimary = textPrimary,
            TextSecondary = textSecondary,
            TextMuted = textMuted,
            TextOnAccent = textOnAccent,
            TextOnSecondary = textOnSecondary,
            NavActiveBackground = navActive,
            NavHoverBackground = navHover,
            NavActiveForeground = navActiveFg,
            Success = success,
            Warning = warning,
            Danger = danger,
            InfoColor = infoColor,
            ProgressTrack = light ? Lerp(baseC, Colors.Black, 0.09) : Lighten(baseC, 0.14)
        };
    }

    private static void PushToApplicationResources(ThemePalette p, bool animate)
    {
        var app = Application.Current;
        if (app?.Resources is null) return;
        if (!app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.Invoke(() => PushToApplicationResources(p, animate));
            return;
        }

        var r = app.Resources;
        void Set(string key, Color c)
        {
            try
            {
                SolidColorBrush brush;
                if (LiveBrushes.TryGetValue(key, out var existing))
                {
                    brush = existing.IsFrozen ? existing.CloneCurrentValue() : existing;
                    LiveBrushes[key] = brush;
                    if (!ReferenceEquals(r[key] as SolidColorBrush, brush))
                        r[key] = brush;
                }
                else if (r.Contains(key) && r[key] is SolidColorBrush appBrush)
                {
                    brush = appBrush.IsFrozen ? appBrush.CloneCurrentValue() : appBrush;
                    LiveBrushes[key] = brush;
                    r[key] = brush;
                }
                else
                {
                    brush = new SolidColorBrush(c);
                    LiveBrushes[key] = brush;
                    r[key] = brush;
                    return;
                }

                if (animate && brush.Color != c)
                {
                    var anim = new ColorAnimation
                    {
                        To = c,
                        Duration = TimeSpan.FromMilliseconds(220),
                        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                    };
                    anim.Completed += (_, _) =>
                    {
                        try
                        {
                            brush.Color = c;
                            brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
                        }
                        catch { }
                    };
                    brush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
                }
                else
                {
                    brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
                    brush.Color = c;
                }
            }
            catch
            {
                var fallback = new SolidColorBrush(c);
                LiveBrushes[key] = fallback;
                r[key] = fallback;
            }
        }

        Set("Theme.Base", p.Base);
        Set("Theme.Secondary", p.Secondary);
        Set("Theme.Accent", p.Accent);
        Set("Theme.Background", p.Background);
        Set("Theme.Surface", p.Surface);
        Set("Theme.SurfaceElevated", p.SurfaceElevated);
        Set("Theme.SurfaceSunken", p.SurfaceSunken);
        Set("Theme.SidebarBackground", p.SidebarBackground);
        Set("Theme.Border", p.Border);
        Set("Theme.BorderSubtle", p.BorderSubtle);

        Set("Theme.TextPrimary", p.TextPrimary);
        Set("Theme.TextSecondary", p.TextSecondary);
        Set("Theme.TextMuted", p.TextMuted);
        Set("Theme.TextOnAccent", p.TextOnAccent);
        Set("Theme.TextOnSecondary", p.TextOnSecondary);
        Set("Theme.TextOnDanger", GetContrastingText(p.Danger));
        Set("Theme.TextOnSuccess", GetContrastingText(p.Success));

        Set("Theme.NavActiveBackground", p.NavActiveBackground);
        Set("Theme.NavHoverBackground", p.NavHoverBackground);
        Set("Theme.NavActiveForeground", p.NavActiveForeground);

        Set("Theme.Success", p.Success);
        Set("Theme.Warning", p.Warning);
        Set("Theme.Danger", p.Danger);
        Set("Theme.Info", p.InfoColor);
        Set("Theme.ProgressTrack", p.ProgressTrack);

        // Soft tinted pill backgrounds (always crisp contrast on both light & dark modes)
        var softAlpha = p.Info.IsLight ? 0.14 : 0.18;
        Set("Theme.AccentSoft", WithAlpha(p.Accent, softAlpha));
        Set("Theme.SecondarySoft", WithAlpha(p.Secondary, softAlpha));
        Set("Theme.SuccessSoft", WithAlpha(p.Success, softAlpha));
        Set("Theme.WarningSoft", WithAlpha(p.Warning, softAlpha));
        Set("Theme.DangerSoft", WithAlpha(p.Danger, softAlpha));
    }

    public static Color Parse(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length == 6)
            return Color.FromRgb(Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16));
        if (hex.Length == 8)
            return Color.FromArgb(Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16), Convert.ToByte(hex[6..8], 16));
        throw new FormatException($"Invalid hex: #{hex}");
    }

    private static Color? TryParse(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        try { return Parse(hex); } catch { return null; }
    }

    private static Color Lighten(Color c, double t) => Lerp(c, Colors.White, t);
    private static Color Darken(Color c, double t) => Lerp(c, Colors.Black, t);
    private static Color WithAlpha(Color c, double a) => Color.FromArgb((byte)(Math.Clamp(a, 0, 1) * 255), c.R, c.G, c.B);

    private static Color Lerp(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromArgb(
            (byte)(a.A + (b.A - a.A) * t),
            (byte)(a.R + (b.R - a.R) * t),
            (byte)(a.G + (b.G - a.G) * t),
            (byte)(a.B + (b.B - a.B) * t));
    }

    private static double RelativeLuminance(Color c)
    {
        static double Lin(double v) { v /= 255.0; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    public static double ContrastRatio(Color a, Color b)
    {
        var l1 = RelativeLuminance(a);
        var l2 = RelativeLuminance(b);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    public static Color GetContrastingText(Color bg)
    {
        var dark = Parse("#14171F");
        var light = Colors.White;
        if (RelativeLuminance(bg) >= 0.40) return dark;
        return ContrastRatio(dark, bg) >= ContrastRatio(light, bg) ? dark : light;
    }
}
