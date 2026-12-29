using System.Text.Json;
using System.Text.RegularExpressions;
using DevCtl.Core.Models;

namespace DevCtl.Infrastructure.Git;

/// <summary>
/// Shared non-secret Git account profile registry at %USERPROFILE%\.config\gsw\accounts.json.
/// Consumed identically by both DevCtl and the standalone `gsw` CLI.
/// </summary>
public sealed partial class GswProfileStore
{
    private static readonly object FileLock = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly HashSet<string> ReservedIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "reset", "help", "list", "add", "remove", "delete"
    };

    public string ConfigPath { get; }

    public GswProfileStore(string? customPath = null)
    {
        ConfigPath = customPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".config", "gsw", "accounts.json");
    }

    public static IReadOnlyList<GswProfile> CreateDefaultProfiles() => new[]
    {
        new GswProfile(
            Id: "personal",
            Label: "Personal",
            UserName: GswService.PersonalName,
            UserEmail: GswService.PersonalEmail,
            GhAccount: GswService.PersonalGhAccount,
            Aliases: new[] { "personal", "kd", "main" },
            AutoMatchOwners: new[] { GswService.PersonalGhAccount },
            AutoMatchPathFragments: new[] { "systems", "web", "python" },
            IsBuiltIn: true),
        new GswProfile(
            Id: "academic",
            Label: "Academic",
            UserName: GswService.AcademicName,
            UserEmail: GswService.AcademicEmail,
            GhAccount: GswService.AcademicGhAccount,
            Aliases: new[] { "academic", "college", "iitm", "24f" },
            AutoMatchOwners: new[] { GswService.AcademicGhAccount, "se-sep" },
            AutoMatchPathFragments: new[] { "academic" },
            IsBuiltIn: true)
    };

    public IReadOnlyList<GswProfile> LoadAll()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                var defaults = CreateDefaultProfiles();
                SaveAll(defaults);
                return defaults;
            }

            var json = File.ReadAllText(ConfigPath);
            var parsed = JsonSerializer.Deserialize<List<GswProfile>>(json, JsonOpts);
            if (parsed is null || parsed.Count == 0)
            {
                var defaults = CreateDefaultProfiles();
                SaveAll(defaults);
                return defaults;
            }

            return parsed
                .Where(p => IsValidProfileId(p.Id))
                .Select(p => p with
                {
                    Aliases = p.Aliases ?? new[] { p.Id },
                    AutoMatchOwners = p.AutoMatchOwners ?? Array.Empty<string>(),
                    AutoMatchPathFragments = p.AutoMatchPathFragments ?? Array.Empty<string>()
                })
                .ToList();
        }
        catch
        {
            return CreateDefaultProfiles();
        }
    }

    public GswProfile? FindByIdOrAlias(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var q = query.Trim();
        var all = LoadAll();
        return all.FirstOrDefault(p =>
            p.Id.Equals(q, StringComparison.OrdinalIgnoreCase) ||
            p.Aliases.Any(a => a.Equals(q, StringComparison.OrdinalIgnoreCase)));
    }

    public GswProfile? FindByRemoteOwner(string? remoteOwner)
    {
        if (string.IsNullOrWhiteSpace(remoteOwner)) return null;
        var owner = remoteOwner.Trim();
        var all = LoadAll();
        return all.FirstOrDefault(p =>
            p.GhAccount.Equals(owner, StringComparison.OrdinalIgnoreCase) ||
            p.AutoMatchOwners.Any(o => owner.Equals(o, StringComparison.OrdinalIgnoreCase) ||
                                       owner.Contains(o, StringComparison.OrdinalIgnoreCase)));
    }

    public GswProfile? InferFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return FindByIdOrAlias("personal");
        var u = url.Trim();
        var all = LoadAll();
        foreach (var p in all)
        {
            if (p.Id.Equals("personal", StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrWhiteSpace(p.GhAccount) && u.Contains(p.GhAccount, StringComparison.OrdinalIgnoreCase))
                return p;
            if (p.AutoMatchOwners.Any(o => !string.IsNullOrWhiteSpace(o) && u.Contains(o, StringComparison.OrdinalIgnoreCase)))
                return p;
        }
        return FindByIdOrAlias("personal") ?? all.FirstOrDefault();
    }

    public (bool Ok, string Message) Upsert(GswProfile profile)
    {
        var (valid, err) = ValidateProfile(profile);
        if (!valid) return (false, err ?? "Invalid profile.");

        var normalized = profile with
        {
            Id = profile.Id.Trim().ToLowerInvariant(),
            Label = string.IsNullOrWhiteSpace(profile.Label) ? profile.Id.Trim() : profile.Label.Trim(),
            UserName = profile.UserName.Trim(),
            UserEmail = profile.UserEmail.Trim(),
            GhAccount = profile.GhAccount.Trim(),
            Aliases = (profile.Aliases ?? Array.Empty<string>())
                .Append(profile.Id.Trim().ToLowerInvariant())
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Select(a => a.Trim().ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            AutoMatchOwners = (profile.AutoMatchOwners ?? Array.Empty<string>())
                .Append(profile.GhAccount.Trim())
                .Where(o => !string.IsNullOrWhiteSpace(o))
                .Select(o => o.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            AutoMatchPathFragments = (profile.AutoMatchPathFragments ?? Array.Empty<string>())
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Select(f => f.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
        };

        var list = LoadAll().ToList();
        var idx = list.FindIndex(p => p.Id.Equals(normalized.Id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
            list[idx] = normalized with { IsBuiltIn = list[idx].IsBuiltIn };
        else
            list.Add(normalized);

        SaveAll(list);
        return (true, $"Saved Git account profile '{normalized.Id}' ({normalized.GhAccount})");
    }

    public (bool Ok, string Message) Remove(string id)
    {
        var clean = (id ?? "").Trim().ToLowerInvariant();
        if (clean is "personal" or "academic")
            return (false, $"Built-in profile '{clean}' cannot be deleted (you can edit it instead).");

        var list = LoadAll().ToList();
        int removed = list.RemoveAll(p => p.Id.Equals(clean, StringComparison.OrdinalIgnoreCase));
        if (removed == 0)
            return (false, $"Profile '{clean}' not found.");

        SaveAll(list);
        return (true, $"Removed Git account profile '{clean}'");
    }

    public static bool IsValidProfileId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        var s = id.Trim().ToLowerInvariant();
        return !ReservedIds.Contains(s) && SafeIdRegex().IsMatch(s);
    }

    public static (bool Valid, string? Error) ValidateProfile(GswProfile p)
    {
        if (!IsValidProfileId(p.Id))
            return (false, "Profile ID must be lowercase alphanumeric/hyphen/underscore (max 24 chars, non-reserved).");
        if (string.IsNullOrWhiteSpace(p.UserName) || ContainsControlOrShellChars(p.UserName))
            return (false, "Invalid Git author name.");
        if (string.IsNullOrWhiteSpace(p.UserEmail) || !p.UserEmail.Contains('@') || ContainsControlOrShellChars(p.UserEmail))
            return (false, "Invalid Git author email.");
        if (string.IsNullOrWhiteSpace(p.GhAccount) || !SafeGhUserRegex().IsMatch(p.GhAccount.Trim()))
            return (false, "Invalid GitHub username (alphanumeric and hyphens only).");
        return (true, null);
    }

    private static bool ContainsControlOrShellChars(string s)
        => s.Any(c => char.IsControl(c)) || s.IndexOfAny(new[] { ';', '|', '&', '`', '$', '<', '>' }) >= 0;

    /// <summary>
    /// Pins a workspace folder fragment (e.g. "academic", "work", "systems") to the target profile
    /// and removes that exact fragment from other profiles so folder inheritance stays unambiguous.
    /// </summary>
    public (bool Ok, string Message) PinFolderFragment(string profileId, string folderFragment)
    {
        var cleanId = (profileId ?? "").Trim().ToLowerInvariant();
        var cleanFrag = (folderFragment ?? "").Trim().Trim('\\', '/');
        if (string.IsNullOrWhiteSpace(cleanFrag) || ContainsControlOrShellChars(cleanFrag))
            return (false, "Invalid folder name.");

        var list = LoadAll().ToList();
        var target = list.FirstOrDefault(p => p.Id.Equals(cleanId, StringComparison.OrdinalIgnoreCase));
        if (target is null)
            return (false, $"Profile '{profileId}' not found.");

        for (int i = 0; i < list.Count; i++)
        {
            var p = list[i];
            var frags = p.AutoMatchPathFragments
                .Where(f => !f.Equals(cleanFrag, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (p.Id.Equals(cleanId, StringComparison.OrdinalIgnoreCase))
                frags.Add(cleanFrag);
            list[i] = p with { AutoMatchPathFragments = frags.ToArray() };
        }

        SaveAll(list);
        return (true, $"Pinned folder '{cleanFrag}\\' → {target.Label} ({target.GhAccount})");
    }

    public GswProfile? FindByPathFragment(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return null;
        var norm = fullPath.Replace('\\', '/').TrimEnd('/') + "/";
        var profiles = LoadAll();
        GswProfile? best = null;
        int bestLen = 0;
        foreach (var p in profiles)
        {
            foreach (var rawFrag in p.AutoMatchPathFragments)
            {
                var f = (rawFrag ?? "").Trim().Replace('\\', '/').Trim('/');
                if (string.IsNullOrEmpty(f)) continue;
                var token = "/" + f + "/";
                if (norm.Contains(token, StringComparison.OrdinalIgnoreCase) && f.Length > bestLen)
                {
                    best = p;
                    bestLen = f.Length;
                }
            }
        }
        return best;
    }

    private void SaveAll(IReadOnlyList<GswProfile> profiles)
    {
        lock (FileLock)
        {
            var dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var payload = JsonSerializer.Serialize(profiles, JsonOpts);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var tmp = $"{ConfigPath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(tmp, payload);
                    File.Move(tmp, ConfigPath, overwrite: true);
                    return;
                }
                catch (IOException) when (attempt < 2)
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    Thread.Sleep(50 * (attempt + 1));
                }
            }
        }
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9\-_]{0,23}$", RegexOptions.Compiled)]
    private static partial Regex SafeIdRegex();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9\-_]{0,38}$", RegexOptions.Compiled)]
    private static partial Regex SafeGhUserRegex();
}
