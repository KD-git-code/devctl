namespace DevCtl.Core.Models;

public sealed class ThemeInfo
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string Description { get; init; }
    public required string BaseHex { get; init; }
    public required string SecondaryHex { get; init; }
    public required string AccentHex { get; init; }
    public bool IsLight { get; init; }
    /// <summary>True for isolated stylistic identity modes like KD Observatory.</summary>
    public bool IsSpecialMode { get; init; }
    public string? OnSecondaryTextHex { get; init; }
    public string? OnAccentTextHex { get; init; }

    public override string ToString() => DisplayName;
}

/// <summary>
/// Built-in color themes aligned with TaskDash's visual system.
/// </summary>
public static class ThemeCatalog
{
    public const string DefaultId = "obsidian-violet";

    public static IReadOnlyList<ThemeInfo> BuiltIn { get; } = new[]
    {
        new ThemeInfo
        {
            Id = "obsidian-violet",
            DisplayName = "Obsidian Violet",
            Description = "Deep graphite with soft lavender interaction and crisp teal accent",
            BaseHex = "#16161A",
            SecondaryHex = "#A78BFA",
            AccentHex = "#2DD4BF",
            IsLight = false,
            OnSecondaryTextHex = "#141022",
            OnAccentTextHex = "#0A1E1B"
        },
        new ThemeInfo
        {
            Id = "midnight-indigo",
            DisplayName = "Midnight Indigo",
            Description = "TaskDash signature charcoal with indigo secondary and rose accent",
            BaseHex = "#1E1E24",
            SecondaryHex = "#6366F1",
            AccentHex = "#F43F5E",
            IsLight = false,
            OnSecondaryTextHex = "#FFFFFF",
            OnAccentTextHex = "#FFFFFF"
        },
        new ThemeInfo
        {
            Id = "nordic-slate",
            DisplayName = "Nordic Slate",
            Description = "Calm dimmed slate with frost blue interaction and warm amber accent",
            BaseHex = "#1C2128",
            SecondaryHex = "#6CB6FF",
            AccentHex = "#F0883E",
            IsLight = false,
            OnSecondaryTextHex = "#0D1520",
            OnAccentTextHex = "#1A120B"
        },
        new ThemeInfo
        {
            Id = "ocean-depth",
            DisplayName = "Ocean Depth",
            Description = "Deep pelagic navy with coastal cyan secondary and coral-orange accent",
            BaseHex = "#101E28",
            SecondaryHex = "#5CC8D7",
            AccentHex = "#E8844A",
            IsLight = false,
            OnSecondaryTextHex = "#0B1922",
            OnAccentTextHex = "#1B110A"
        },
        new ThemeInfo
        {
            Id = "arctic-glow",
            DisplayName = "Arctic Glow",
            Description = "Cool dark teal with bright teal secondary and warm gold accent",
            BaseHex = "#0B161A",
            SecondaryHex = "#14B8A6",
            AccentHex = "#FFBD65",
            IsLight = false,
            OnSecondaryTextHex = "#061A18",
            OnAccentTextHex = "#1A1208"
        },
        new ThemeInfo
        {
            Id = "soft-dawn",
            DisplayName = "Soft Dawn",
            Description = "Crisp editorial light surface with slate blue and terracotta accent",
            BaseHex = "#F4F6F8",
            SecondaryHex = "#3B6EA5",
            AccentHex = "#D95D39",
            IsLight = true,
            OnSecondaryTextHex = "#FFFFFF",
            OnAccentTextHex = "#FFFFFF"
        }
    };

    public static ThemeInfo GetOrDefault(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            var found = BuiltIn.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (found is not null) return found;
        }
        return BuiltIn[0];
    }

    public static bool IsValidHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex.Length != 7 || hex[0] != '#')
            return false;
        for (int i = 1; i < 7; i++)
        {
            var c = hex[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }
}
