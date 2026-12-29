using DevCtl.Core.Models;
using DevCtl.Core.Platform;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Persistence;

namespace DevCtl.Infrastructure.Onboarding;

public sealed class OnboardingService
{
    public static readonly IReadOnlyList<(string Id, string Name, string ColorHex, string DefaultSubdir)> OptionalStarterClusters =
    [
        ("rust", "Rust", "#CE7456", "systems"),
        ("go", "Go", "#5DB3C7", "systems"),
        ("cpp", "C / C++", "#9685D8", "systems"),
        ("linux", "Linux / Infra", "#67B385", "systems"),
        ("data", "Data Science", "#C9A15D", "python")
    ];

    private static readonly string[] CanonicalSubdirs =
    [
        "systems",
        "web",
        Path.Combine("python", "genai"),
        "academic"
    ];

    public static WorkspacePreviewReport PreviewWorkspace(string? devRoot)
    {
        var (valid, normalized, _) = ValidateWorkspacePath(devRoot, rejectDriveRoot: false);
        if (!valid || string.IsNullOrWhiteSpace(normalized))
        {
            var (stubShadowedEmpty, pyPathEmpty) = InspectPythonOnPath();
            return new WorkspacePreviewReport(
                Path: (devRoot ?? "").Trim(),
                Exists: false,
                DetectedRepoCount: 0,
                TopFolders: Array.Empty<string>(),
                SampleRepos: Array.Empty<string>(),
                HasSharedVenv: false,
                PythonStubShadowed: stubShadowedEmpty,
                DetectedPythonPath: pyPathEmpty);
        }

        var (stubShadowed, pyPath) = InspectPythonOnPath();
        if (!Directory.Exists(normalized))
        {
            return new WorkspacePreviewReport(
                Path: normalized,
                Exists: false,
                DetectedRepoCount: 0,
                TopFolders: Array.Empty<string>(),
                SampleRepos: Array.Empty<string>(),
                HasSharedVenv: false,
                PythonStubShadowed: stubShadowed,
                DetectedPythonPath: pyPath);
        }

        var topFolders = new List<string>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(normalized))
            {
                var info = new DirectoryInfo(dir);
                var name = info.Name;
                if (name.StartsWith('.') || (info.Attributes & FileAttributes.Hidden) != 0)
                    continue;
                topFolders.Add(name);
                if (topFolders.Count >= 12)
                    break;
            }
        }
        catch { }

        var repos = WorkspaceScanner.DiscoverProjectDirectories(normalized, maxDepth: 4);
        var sampleRepos = repos
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .Take(10)
            .ToList();

        bool hasSharedVenv = File.Exists(PlatformEnv.GetVenvPythonPath(Path.Combine(normalized, ".venv")));

        return new WorkspacePreviewReport(
            Path: normalized,
            Exists: true,
            DetectedRepoCount: repos.Count,
            TopFolders: topFolders,
            SampleRepos: sampleRepos,
            HasSharedVenv: hasSharedVenv,
            PythonStubShadowed: stubShadowed,
            DetectedPythonPath: pyPath);
    }

    public static async Task<(string Name, string Email)> DetectGlobalGitIdentityAsync(CancellationToken ct = default)
    {
        var nameTask = ProcessRunner.RunAsync("git", ["config", "--global", "--get", "user.name"], timeoutMs: 2500, ct: ct);
        var emailTask = ProcessRunner.RunAsync("git", ["config", "--global", "--get", "user.email"], timeoutMs: 2500, ct: ct);
        await Task.WhenAll(nameTask, emailTask).ConfigureAwait(false);

        var nameRes = await nameTask.ConfigureAwait(false);
        var emailRes = await emailTask.ConfigureAwait(false);

        var name = nameRes.Ok ? nameRes.StdOut.Trim() : "";
        var email = emailRes.Ok ? emailRes.StdOut.Trim() : "";
        return (name, email);
    }

    public static (bool Valid, string? NormalizedPath, string? Error) ValidateWorkspacePath(
        string? rawPath,
        bool rejectDriveRoot = true)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return (false, null, "Workspace path cannot be empty.");

        var trimmed = rawPath.Trim();
        if (trimmed.Any(char.IsControl))
            return (false, null, "Workspace path cannot contain control characters.");

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
            return (false, null, "UNC network paths are not supported for local workspaces.");

        var invalidChars = Path.GetInvalidPathChars();
        if (trimmed.IndexOfAny(invalidChars) >= 0)
            return (false, null, "Workspace path contains invalid characters.");

        string full;
        try
        {
            full = Path.GetFullPath(trimmed);
        }
        catch (Exception ex)
        {
            return (false, null, $"Invalid path: {ex.Message}");
        }

        if (rejectDriveRoot)
        {
            var root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root))
            {
                var normFull = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var normRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(normFull, normRoot, StringComparison.OrdinalIgnoreCase))
                    return (false, null, "Choose a subfolder instead of a bare drive root (e.g. C:\\dev).");
            }
        }

        return (true, full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), null);
    }

    public async Task<OnboardingApplyResult> ApplyOnboardingAsync(
        OnboardingApplyRequest req,
        DevCtlDb db,
        GswProfileStore profiles,
        DevCtlStateStore stateStore,
        CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var createdDirs = new List<string>();

        var (devValid, devRoot, devErr) = ValidateWorkspacePath(req.DevRoot, rejectDriveRoot: true);
        if (!devValid || string.IsNullOrEmpty(devRoot))
        {
            return new OnboardingApplyResult(
                Ok: false,
                Summary: devErr ?? "Invalid workspace root path.",
                Warnings: warnings,
                CreatedDirectories: createdDirs,
                DetectedRepoCount: 0);
        }

        string? vaultsRoot = null;
        if (!string.IsNullOrWhiteSpace(req.VaultsRoot))
        {
            var (vValid, vNorm, vErr) = ValidateWorkspacePath(req.VaultsRoot, rejectDriveRoot: true);
            if (!vValid || string.IsNullOrEmpty(vNorm))
            {
                return new OnboardingApplyResult(
                    Ok: false,
                    Summary: vErr ?? "Invalid vaults root path.",
                    Warnings: warnings,
                    CreatedDirectories: createdDirs,
                    DetectedRepoCount: 0);
            }
            vaultsRoot = vNorm;
        }

        if (req.WorkspaceMode == OnboardingWorkspaceMode.CreateFresh)
        {
            CreateDirIfMissing(devRoot, createdDirs);
            if (req.CreateCanonicalSubdirs)
            {
                foreach (var sub in CanonicalSubdirs)
                    CreateDirIfMissing(Path.Combine(devRoot, sub), createdDirs);
            }
        }
        else
        {
            if (!Directory.Exists(devRoot))
            {
                return new OnboardingApplyResult(
                    Ok: false,
                    Summary: "Selected workspace directory does not exist.",
                    Warnings: warnings,
                    CreatedDirectories: createdDirs,
                    DetectedRepoCount: 0);
            }

            if (req.CreateCanonicalSubdirs)
            {
                foreach (var sub in CanonicalSubdirs)
                    CreateDirIfMissing(Path.Combine(devRoot, sub), createdDirs);
            }
        }

        db.SetConfiguredDevRoot(devRoot);
        if (!string.IsNullOrEmpty(vaultsRoot))
            db.SetConfiguredVaultsRoot(vaultsRoot);

        db.SetGitIdentityMode(req.GitIdentityMode);
        db.SetConnectorEnabled(ConnectorIds.Gsw, req.GitIdentityMode == GitIdentityMode.Gsw);

        if (req.GitIdentityMode == GitIdentityMode.Gsw)
        {
            TryUpsertProfile(req.PrimaryProfile, profiles, warnings);
            TryUpsertProfile(req.SecondaryProfile, profiles, warnings);

            if (req.FolderPins is not null)
            {
                foreach (var (folderName, profileId) in req.FolderPins)
                {
                    if (string.IsNullOrWhiteSpace(folderName) || string.IsNullOrWhiteSpace(profileId))
                        continue;
                    var (pinOk, pinMsg) = profiles.PinFolderFragment(profileId, folderName);
                    if (!pinOk)
                        warnings.Add($"Folder pin '{folderName}' skipped: {pinMsg}");
                }
            }
        }

        if (req.ConnectorToggles is not null)
        {
            foreach (var (connectorId, enabled) in req.ConnectorToggles)
            {
                if (string.IsNullOrWhiteSpace(connectorId))
                    continue;
                db.SetConnectorEnabled(connectorId, enabled);
            }
        }

        if (req.ExtraStarterClusterIds is not null)
        {
            foreach (var clusterId in req.ExtraStarterClusterIds)
            {
                var def = OptionalStarterClusters.FirstOrDefault(c =>
                    string.Equals(c.Id, clusterId, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrEmpty(def.Id))
                    continue;

                var (cOk, cMsg, _) = db.UpsertCluster(def.Name, def.ColorHex, def.DefaultSubdir, existingId: def.Id);
                if (!cOk)
                    warnings.Add($"Starter cluster '{def.Name}' skipped: {cMsg}");
            }
        }

        if (req.PythonStrategy == PythonEnvStrategy.SharedGlobalVenv)
        {
            var venvPython = PlatformEnv.GetVenvPythonPath(Path.Combine(devRoot, ".venv"));
            if (!File.Exists(venvPython))
            {
                var uvPath = ProcessRunner.FindOnPath("uv");
                if (string.IsNullOrWhiteSpace(uvPath))
                {
                    warnings.Add("Skipped shared .venv creation because 'uv' was not found on PATH.");
                }
                else
                {
                    var venvDir = Path.Combine(devRoot, ".venv");
                    var res = await ProcessRunner.RunAsync(
                        uvPath,
                        ["venv", venvDir],
                        devRoot,
                        timeoutMs: 30_000,
                        ct: ct).ConfigureAwait(false);
                    if (!res.Ok)
                    {
                        var detail = string.IsNullOrWhiteSpace(res.StdErr) ? res.StdOut : res.StdErr;
                        warnings.Add($"Shared .venv creation returned exit {res.ExitCode}: {detail}".Trim());
                    }
                    else
                    {
                        createdDirs.Add(venvDir);
                    }
                }
            }
        }

        stateStore.SetAnimations(req.AnimationsEnabled);
        db.SetOnboardingCompleted(true);

        var detectedRepos = WorkspaceScanner.DiscoverProjectDirectories(devRoot, maxDepth: 4).Count;
        var summary = $"Onboarding complete for '{devRoot}' ({detectedRepos} repos detected, {createdDirs.Count} dirs created).";

        db.LogAudit(
            commandId: "onboarding.complete",
            category: "Onboarding",
            target: devRoot,
            risk: CommandRiskLevel.Mutating,
            argsRaw: $"mode={req.WorkspaceMode};git={req.GitIdentityMode};python={req.PythonStrategy}",
            outcome: warnings.Count == 0 ? "Succeeded" : "SucceededWithWarnings",
            exitCode: 0,
            durationSec: 0,
            summaryRaw: summary);

        return new OnboardingApplyResult(
            Ok: true,
            Summary: summary,
            Warnings: warnings,
            CreatedDirectories: createdDirs,
            DetectedRepoCount: detectedRepos);
    }

    private static (bool StubShadowed, string? DetectedPythonPath) InspectPythonOnPath()
    {
        var py = ProcessRunner.FindOnPath("python");
        bool shadowed = OperatingSystem.IsWindows() &&
                        !string.IsNullOrWhiteSpace(py) &&
                        py.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase);
        return (shadowed, py);
    }

    private static void CreateDirIfMissing(string path, List<string> createdDirs)
    {
        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
            createdDirs.Add(path);
        }
    }

    private static void TryUpsertProfile(
        OnboardingProfileInput? input,
        GswProfileStore profiles,
        List<string> warnings)
    {
        if (input is null)
            return;

        if (string.IsNullOrWhiteSpace(input.Id) ||
            string.IsNullOrWhiteSpace(input.UserName) ||
            string.IsNullOrWhiteSpace(input.UserEmail) ||
            string.IsNullOrWhiteSpace(input.GhAccount))
        {
            warnings.Add($"Skipped incomplete Git profile '{input.Id}'.");
            return;
        }

        var existing = profiles.FindByIdOrAlias(input.Id);
        var mergedAliases = (existing?.Aliases ?? Array.Empty<string>())
            .Append(input.Id.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var mergedOwners = (existing?.AutoMatchOwners ?? Array.Empty<string>())
            .Append(input.GhAccount.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var preservedFragments = existing?.AutoMatchPathFragments ?? Array.Empty<string>();

        var profile = new GswProfile(
            Id: input.Id,
            Label: string.IsNullOrWhiteSpace(input.Label) ? (existing?.Label ?? input.Id) : input.Label,
            UserName: input.UserName,
            UserEmail: input.UserEmail,
            GhAccount: input.GhAccount,
            Aliases: mergedAliases,
            AutoMatchOwners: mergedOwners,
            AutoMatchPathFragments: preservedFragments,
            IsBuiltIn: existing?.IsBuiltIn ?? (input.Id.Equals("personal", StringComparison.OrdinalIgnoreCase) ||
                       input.Id.Equals("academic", StringComparison.OrdinalIgnoreCase)));

        var (ok, msg) = profiles.Upsert(profile);
        if (!ok)
            warnings.Add($"Profile '{input.Id}' skipped: {msg}");
    }
}
