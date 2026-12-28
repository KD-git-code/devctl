namespace DevCtl.Core.Models;

public sealed class DevCtlUserState
{
    public string ThemeId { get; set; } = ThemeCatalog.DefaultId;
    public bool AnimationsEnabled { get; set; } = true;
    public bool AutoUpdaterEnabled { get; set; } = true;
    public bool SidebarCollapsed { get; set; } = false;
    public List<string> PinnedProjects { get; set; } = new();
    public List<string> ArchivedProjects { get; set; } = new();
    public Dictionary<string, string> ProjectNotes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DateTime> RecentOpenedUtc { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static DevCtlUserState CreateDefaultSeeded() => new()
    {
        ThemeId = ThemeCatalog.DefaultId,
        AnimationsEnabled = true,
        SidebarCollapsed = false,
        PinnedProjects = new List<string>(),
        // Retired/academic projects muted by default; still toggleable via "Archived" filter or `devctl unignore`
        ArchivedProjects = new List<string> { "emission-handler", "verc-test" },
        ProjectNotes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        RecentOpenedUtc = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase)
    };
}
