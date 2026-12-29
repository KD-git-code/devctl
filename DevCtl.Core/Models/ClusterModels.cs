namespace DevCtl.Core.Models;

/// <summary>
/// Customizable project cluster definition (Primary or optional Secondary tag).
/// Stored in devctl.db (`project_clusters`) with unique Forge-harmonized colors.
/// </summary>
public sealed record ProjectClusterDefinition(
    string Id,
    string Name,
    string ColorHex,
    string DefaultSubdir = "systems",
    bool IsBuiltIn = false,
    int SortOrder = 100
);

public sealed record ScopedVenvPackageEntry(
    string Name,
    string VersionSpec = ""
)
{
    public string ToPep508Spec()
    {
        var n = (Name ?? "").Trim();
        var v = (VersionSpec ?? "").Trim();
        if (string.IsNullOrEmpty(v)) return n;
        // If user entered a bare version like "2.1.4", normalize to "==2.1.4"
        if (char.IsDigit(v[0])) return $"{n}=={v}";
        return $"{n}{v}";
    }
}

public sealed record ScopedVenvRequest(
    string ProjectName,
    string ProjectPath,
    string PythonVersion,
    bool InheritGlobalPool,
    IReadOnlyList<ScopedVenvPackageEntry> Packages
);

public sealed record OutdatedPackageInfo(
    string Name,
    string CurrentVersion,
    string LatestVersion
);

public static class ClusterCatalog
{
    // Curated warm-dark-harmonized palette so every new custom cluster gets a distinct, high-contrast color
    public static readonly IReadOnlyList<string> CuratedPalette = new[]
    {
        "#59AFA7", // Mineral Teal (Python / ML)
        "#74A1C8", // Satin Steel-Blue (.NET 8)
        "#D2865C", // Brushed Copper (Web / Node)
        "#C9A45C", // Warm Ochre (Research)
        "#8E9BB8", // Machined Slate (Systems)
        "#B07CC6", // Muted Amethyst (Rust / Custom)
        "#68B684", // Sage Emerald (Linux / CLI)
        "#D67D89", // Dusty Rose (.NET 10 / Custom)
        "#5FA8D3", // Sky Alloy (Cloud / Go)
        "#D99B52", // Amber Brass (Embedded / C++)
        "#7BB6B0", // Seafoam Alloy
        "#A38AD6", // Soft Indigo
        "#94B865", // Olive Circuit
        "#CF7A5A", // Terracotta
        "#6495B8", // Deep Cobalt
        "#C98BB9"  // Orchid Alloy
    };

    public static IReadOnlyList<ProjectClusterDefinition> BuiltInDefaults() => new[]
    {
        new ProjectClusterDefinition("python-ml", "Python / ML", "#59AFA7", "python\\genai", IsBuiltIn: true, SortOrder: 1),
        new ProjectClusterDefinition("dotnet", ".NET 8", "#74A1C8", "systems", IsBuiltIn: true, SortOrder: 2),
        new ProjectClusterDefinition("web-node", "Web / Node", "#D2865C", "web", IsBuiltIn: true, SortOrder: 3),
        new ProjectClusterDefinition("systems", "Systems", "#8E9BB8", "systems", IsBuiltIn: true, SortOrder: 4),
        new ProjectClusterDefinition("research", "Research", "#C9A45C", "python\\genai", IsBuiltIn: true, SortOrder: 5)
    };

    public static string MapLegacyStackToClusterId(ProjectStack stack) => stack switch
    {
        ProjectStack.PythonMl => "python-ml",
        ProjectStack.DotNet => "dotnet",
        ProjectStack.WebNode => "web-node",
        ProjectStack.Systems => "systems",
        ProjectStack.Research => "research",
        _ => "systems"
    };

    public static string PickUniqueRandomColor(IEnumerable<string> usedHexes)
    {
        var used = new HashSet<string>(usedHexes.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()), StringComparer.OrdinalIgnoreCase);
        var unused = CuratedPalette.Where(c => !used.Contains(c)).ToList();
        if (unused.Count > 0)
            return unused[Random.Shared.Next(unused.Count)];
        return CuratedPalette[Random.Shared.Next(CuratedPalette.Count)];
    }

    public static string NormalizeId(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "";
        var chars = rawName.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-')
            .ToArray();
        var joined = new string(chars);
        while (joined.Contains("--", StringComparison.Ordinal))
            joined = joined.Replace("--", "-", StringComparison.Ordinal);
        return joined.Trim('-');
    }

    public static bool IsValidHexColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var s = hex.Trim();
        if (s.Length != 7 || s[0] != '#') return false;
        for (int i = 1; i < 7; i++)
        {
            char c = s[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }
}
