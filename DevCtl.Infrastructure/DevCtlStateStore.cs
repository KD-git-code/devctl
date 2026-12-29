using System.Text.Json;
using DevCtl.Core.Models;

namespace DevCtl.Infrastructure;

public sealed class DevCtlStateStore
{
    private static readonly object FileLock = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public string StateFilePath { get; }

    public DevCtlStateStore(string? customPath = null)
    {
        StateFilePath = customPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DevCtl", "state.json");
    }

    public DevCtlUserState Load()
    {
        try
        {
            if (!File.Exists(StateFilePath))
            {
                var seeded = DevCtlUserState.CreateDefaultSeeded();
                Save(seeded);
                return seeded;
            }

            var json = File.ReadAllText(StateFilePath);
            var parsed = JsonSerializer.Deserialize<DevCtlUserState>(json, JsonOpts);
            if (parsed is null) return DevCtlUserState.CreateDefaultSeeded();

            parsed.PinnedProjects ??= new List<string>();
            parsed.ArchivedProjects ??= new List<string>();
            parsed.ProjectNotes = parsed.ProjectNotes is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(parsed.ProjectNotes, StringComparer.OrdinalIgnoreCase);
            parsed.RecentOpenedUtc = parsed.RecentOpenedUtc is null
                ? new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, DateTime>(parsed.RecentOpenedUtc, StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(parsed.ThemeId))
                parsed.ThemeId = ThemeCatalog.DefaultId;

            return parsed;
        }
        catch
        {
            return DevCtlUserState.CreateDefaultSeeded();
        }
    }

    public void Save(DevCtlUserState state)
    {
        lock (FileLock)
        {
            var dir = Path.GetDirectoryName(StateFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var payload = JsonSerializer.Serialize(state, JsonOpts);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var tmp = $"{StateFilePath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(tmp, payload);
                    File.Move(tmp, StateFilePath, overwrite: true);
                    return;
                }
                catch (IOException) when (attempt < 2)
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    Thread.Sleep(50 * (attempt + 1));
                }
                catch
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    return;
                }
            }
        }
    }

    public bool TogglePin(string projectName)
    {
        var st = Load();
        var existing = st.PinnedProjects.FirstOrDefault(p => p.Equals(projectName, StringComparison.OrdinalIgnoreCase));
        bool nowPinned;
        if (existing is not null)
        {
            st.PinnedProjects.Remove(existing);
            nowPinned = false;
        }
        else
        {
            st.PinnedProjects.Add(projectName);
            nowPinned = true;
        }
        Save(st);
        return nowPinned;
    }

    public bool SetPin(string projectName, bool pinned)
    {
        var st = Load();
        st.PinnedProjects.RemoveAll(p => p.Equals(projectName, StringComparison.OrdinalIgnoreCase));
        if (pinned) st.PinnedProjects.Add(projectName);
        Save(st);
        return pinned;
    }

    public bool ToggleArchive(string projectName)
    {
        var st = Load();
        var existing = st.ArchivedProjects.FirstOrDefault(p => p.Equals(projectName, StringComparison.OrdinalIgnoreCase));
        bool nowArchived;
        if (existing is not null)
        {
            st.ArchivedProjects.Remove(existing);
            nowArchived = false;
        }
        else
        {
            st.ArchivedProjects.Add(projectName);
            st.PinnedProjects.RemoveAll(p => p.Equals(projectName, StringComparison.OrdinalIgnoreCase));
            nowArchived = true;
        }
        Save(st);
        return nowArchived;
    }

    public bool SetArchive(string projectName, bool archived)
    {
        var st = Load();
        st.ArchivedProjects.RemoveAll(p => p.Equals(projectName, StringComparison.OrdinalIgnoreCase));
        if (archived)
        {
            st.ArchivedProjects.Add(projectName);
            st.PinnedProjects.RemoveAll(p => p.Equals(projectName, StringComparison.OrdinalIgnoreCase));
        }
        Save(st);
        return archived;
    }

    public void SetNote(string projectName, string note)
    {
        var st = Load();
        if (string.IsNullOrWhiteSpace(note))
            st.ProjectNotes.Remove(projectName);
        else
            st.ProjectNotes[projectName] = note.Trim();
        Save(st);
    }

    public void RecordOpen(string projectName)
    {
        var st = Load();
        st.RecentOpenedUtc[projectName] = DateTime.UtcNow;
        Save(st);
    }

    public void SetTheme(string themeId)
    {
        var st = Load();
        st.ThemeId = string.Equals(themeId, "kd-observatory", StringComparison.OrdinalIgnoreCase)
            ? "kd-observatory"
            : ThemeCatalog.GetOrDefault(themeId).Id;
        Save(st);
    }

    public void SetAnimations(bool enabled)
    {
        var st = Load();
        st.AnimationsEnabled = enabled;
        Save(st);
    }

    public void SetAutoUpdater(bool enabled)
    {
        var st = Load();
        st.AutoUpdaterEnabled = enabled;
        Save(st);
    }

    public void SetSidebarCollapsed(bool collapsed)
    {
        var st = Load();
        st.SidebarCollapsed = collapsed;
        Save(st);
    }
}
