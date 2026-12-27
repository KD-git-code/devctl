using System.Windows;
using DevCtl.Core.Models;

namespace DevCtl.UI.Themes.Observatory;

/// <summary>
/// Isolated futuristic theme inspired by https://kd-observatory.vercel.app/.
/// Kept completely separate from standard TaskDash themes via dynamic ResourceDictionary merging.
/// </summary>
public static class ObservatoryTheme
{
    public const string Id = "kd-observatory";

    private static ResourceDictionary? _activeOverlay;

    public static ThemeInfo Info { get; } = new()
    {
        Id = Id,
        DisplayName = "KD // Observatory",
        Description = "Futuristic technical blueprint — 48px drafting grid, live 3D ASCII orbital/network/tesseract morphing canvas, glyph scramble & XY telemetry HUD.",
        BaseHex = "#18181B",
        SecondaryHex = "#94A3B8",
        AccentHex = "#FAFAFA",
        IsLight = false,
        IsSpecialMode = true,
        OnSecondaryTextHex = "#0F1115",
        OnAccentTextHex = "#18181B"
    };

    public static bool IsActive(string? themeId)
        => string.Equals(themeId, Id, StringComparison.OrdinalIgnoreCase);

    public static void ApplyOverlay(bool enable)
    {
        var app = Application.Current;
        if (app?.Resources is null) return;

        var merged = app.Resources.MergedDictionaries;
        if (enable)
        {
            if (_activeOverlay is not null && merged.Contains(_activeOverlay))
                return;

            try
            {
                _activeOverlay = new ResourceDictionary
                {
                    Source = new Uri("Themes/Observatory/ObservatoryStyles.xaml", UriKind.Relative)
                };
                merged.Add(_activeOverlay);
            }
            catch
            {
                _activeOverlay = null;
            }
        }
        else if (_activeOverlay is not null)
        {
            merged.Remove(_activeOverlay);
            _activeOverlay = null;
        }
    }
}
