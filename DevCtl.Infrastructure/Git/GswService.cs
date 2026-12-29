using System.Text.RegularExpressions;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Persistence;

namespace DevCtl.Infrastructure.Git;

/// <summary>
/// Isolated GitHub / Git identity boundary integrating local gsw.ps1, git config,
/// GitHub CLI (`gh auth status`), and Git Credential Manager (GCM) awareness.
/// Never uses cmd.exe /c or shell string interpolation.
/// </summary>
public sealed partial class GswService
{
    public const string PersonalName = "Krishneal Dutta";
    public const string PersonalEmail = "krishnealdutta20@gmail.com";
    public const string PersonalGhAccount = "KD-git-code";

    public const string AcademicName = "24f2009374";
    public const string AcademicEmail = "24f2009374@ds.study.iitm.ac.in";
    public const string AcademicGhAccount = "24f2009374";

    private readonly DevCtlDb? _db;
    public GswProfileStore Profiles { get; }

    public GswService(DevCtlDb? db = null, GswProfileStore? profileStore = null)
    {
        _db = db;
        Profiles = profileStore ?? new GswProfileStore();
    }

    public static bool IsAcademicRepoPath(string? repoPath)
        => !string.IsNullOrWhiteSpace(repoPath) &&
           (repoPath.Contains("\\academic\\", StringComparison.OrdinalIgnoreCase) ||
            repoPath.Contains("/academic/", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Resolves the canonical GitHub GCM username for a repo cleanly:
    /// 1) Explicit local `.git/config` pin if set,
    /// 2) Folder-based rule: anything under `\academic\` -> academic (24f2009374),
    /// 3) Matched gsw profile by remote owner,
    /// 4) Fallback -> personal (KD-git-code).
    /// </summary>
    public string ResolveEffectiveGcmUsername(string repoPath, string? originRemoteUrl, string? localPinnedUser = null)
    {
        if (!string.IsNullOrWhiteSpace(localPinnedUser))
            return localPinnedUser.Trim();
        var byFolder = Profiles.FindByPathFragment(repoPath);
        if (byFolder is not null && !string.IsNullOrWhiteSpace(byFolder.GhAccount))
            return byFolder.GhAccount;
        if (IsAcademicRepoPath(repoPath))
            return Profiles.FindByIdOrAlias("academic")?.GhAccount ?? AcademicGhAccount;

        var owner = ParseGitHubOwner(originRemoteUrl);
        if (!string.IsNullOrWhiteSpace(owner))
        {
            var matched = Profiles.FindByRemoteOwner(owner);
            if (matched is not null && !string.IsNullOrWhiteSpace(matched.GhAccount))
                return matched.GhAccount;
        }
        return Profiles.FindByIdOrAlias("personal")?.GhAccount ?? PersonalGhAccount;
    }

    public GswProfile ResolveExpectedProfileForRepo(string repoPath, string? originRemoteUrl)
    {
        var byFolder = Profiles.FindByPathFragment(repoPath);
        if (byFolder is not null)
            return byFolder;
        if (IsAcademicRepoPath(repoPath))
            return Profiles.FindByIdOrAlias("academic") ?? GswProfileStore.CreateDefaultProfiles()[1];

        var owner = ParseGitHubOwner(originRemoteUrl);
        if (!string.IsNullOrWhiteSpace(owner))
        {
            var byOwner = Profiles.FindByRemoteOwner(owner);
            if (byOwner is not null) return byOwner;
        }
        return Profiles.FindByIdOrAlias("personal") ?? GswProfileStore.CreateDefaultProfiles()[0];
    }

    public async Task<GswIdentityReport> InspectAsync(string repoPath, CancellationToken ct = default)
    {
        // Use read-only `--no-optional-locks` calls so inspection NEVER creates .git/index.lock
        var localNameTask = ProcessRunner.RunGitReadOnlyAsync(new[] { "config", "--local", "--get", "user.name" }, repoPath, 4000, ct: ct);
        var localEmailTask = ProcessRunner.RunGitReadOnlyAsync(new[] { "config", "--local", "--get", "user.email" }, repoPath, 4000, ct: ct);
        var effNameTask = ProcessRunner.RunGitReadOnlyAsync(new[] { "config", "--get", "user.name" }, repoPath, 4000, ct: ct);
        var effEmailTask = ProcessRunner.RunGitReadOnlyAsync(new[] { "config", "--get", "user.email" }, repoPath, 4000, ct: ct);
        var remoteTask = ProcessRunner.RunGitReadOnlyAsync(new[] { "config", "--get", "remote.origin.url" }, repoPath, 4000, ct: ct);
        var credHelperTask = ProcessRunner.RunGitReadOnlyAsync(new[] { "config", "--get", "credential.helper" }, repoPath, 4000, ct: ct);
        var localCredUserTask = ProcessRunner.RunGitReadOnlyAsync(new[] { "config", "--local", "--get", "credential.https://github.com.username" }, repoPath, 4000, ct: ct);
        var ghStatusTask = GetActiveGhAccountAsync(ct);

        await Task.WhenAll(localNameTask, localEmailTask, effNameTask, effEmailTask, remoteTask, credHelperTask, localCredUserTask, ghStatusTask)
            .ConfigureAwait(false);

        var localName = localNameTask.Result.Ok ? localNameTask.Result.StdOut.Trim() : "";
        var localEmail = localEmailTask.Result.Ok ? localEmailTask.Result.StdOut.Trim() : "";
        var effName = effNameTask.Result.Ok ? effNameTask.Result.StdOut.Trim() : "";
        var effEmail = effEmailTask.Result.Ok ? effEmailTask.Result.StdOut.Trim() : "";
        var origin = remoteTask.Result.Ok ? remoteTask.Result.StdOut.Trim() : "";
        var credHelper = credHelperTask.Result.Ok ? credHelperTask.Result.StdOut.Trim() : null;
        var localCredUser = localCredUserTask.Result.Ok ? localCredUserTask.Result.StdOut.Trim() : null;
        var activeGh = ghStatusTask.Result;

        var remoteOwner = ParseGitHubOwner(origin);
        var expectedProfile = ResolveExpectedProfileForRepo(repoPath, origin);
        var warnings = new List<string>();

        bool authorMatches = true;
        bool ghMatches = true;
        bool credWarning = false;

        bool useGsw = _db?.GetGitIdentityMode() != GitIdentityMode.NativeGcm;
        if (useGsw && !string.IsNullOrWhiteSpace(remoteOwner))
        {
            if (!string.Equals(effEmail, expectedProfile.UserEmail, StringComparison.OrdinalIgnoreCase))
            {
                authorMatches = false;
                warnings.Add($"Commit author ({effEmail}) disagrees with expected '{expectedProfile.Id}' account ({expectedProfile.UserEmail}).");
            }

            // Note: global `gh auth` switching between repos shouldn't falsely mark a pinned repo's GCM as broken!
            if (!string.IsNullOrWhiteSpace(activeGh) &&
                !string.Equals(activeGh, expectedProfile.GhAccount, StringComparison.OrdinalIgnoreCase))
            {
                ghMatches = false;
                warnings.Add($"Global gh CLI is on '{activeGh}' (expected '{expectedProfile.GhAccount}' for gh commands; Git HTTPS uses pinned GCM '{localCredUser ?? expectedProfile.GhAccount}').");
            }

            if (string.Equals(credHelper, "manager", StringComparison.OrdinalIgnoreCase) &&
                origin.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(localCredUser))
            {
                credWarning = true;
                warnings.Add($"GCM username unpinned in .git/config (DevCtl auto-routes as '{expectedProfile.GhAccount}', click Pin GCM to lock for external shells).");
            }
            else if (!string.IsNullOrWhiteSpace(localCredUser) &&
                     !string.Equals(localCredUser, expectedProfile.GhAccount, StringComparison.OrdinalIgnoreCase))
            {
                credWarning = true;
                warnings.Add($"Pinned GCM username ('{localCredUser}') differs from expected '{expectedProfile.Id}' account ('{expectedProfile.GhAccount}').");
            }
        }

        return new GswIdentityReport(
            RepoRoot: repoPath,
            LocalUserName: localName,
            LocalUserEmail: localEmail,
            EffectiveUserName: effName,
            EffectiveUserEmail: effEmail,
            OriginRemoteUrl: origin,
            RemoteOwner: remoteOwner,
            ActiveGhAccount: activeGh,
            LocalCredentialUsername: localCredUser,
            CredentialHelper: credHelper,
            AuthorMatchesRemote: authorMatches,
            GhMatchesRemote: ghMatches,
            CredentialContextWarning: credWarning,
            Warnings: warnings
        );
    }

    public async Task<(bool Ok, string Message)> SwitchProfileAsync(
        string repoPath,
        string profile,
        bool alignGcmUsername = true,
        bool writeAudit = true,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return (false, "Rejected: target repository directory does not exist.");

        var normalized = (profile ?? "").Trim().ToLowerInvariant();
        GswProfile? matchedProfile = null;
        if (normalized != "reset")
        {
            matchedProfile = Profiles.FindByIdOrAlias(normalized);
            if (matchedProfile is null)
            {
                var avail = string.Join(", ", Profiles.LoadAll().Select(p => p.Id));
                return (false, $"Rejected profile '{profile}'. Allowed: {avail}, reset.");
            }
            normalized = matchedProfile.Id;
        }

        // Serialize per-repo git config writes with transient config.lock retry so pins ALWAYS stick!
        ProcessExecutionResult res;
        if (normalized == "reset")
        {
            await GitActionService.RunSerializedGitWriteAsync(repoPath, new[] { "config", "--local", "--unset-all", "user.name" }, 4000, ct: ct).ConfigureAwait(false);
            res = await GitActionService.RunSerializedGitWriteAsync(repoPath, new[] { "config", "--local", "--unset-all", "user.email" }, 4000, ct: ct).ConfigureAwait(false);
            if (alignGcmUsername)
                await GitActionService.RunSerializedGitWriteAsync(repoPath, new[] { "config", "--local", "--unset-all", "credential.https://github.com.username" }, 4000, ct: ct).ConfigureAwait(false);
            _db?.SetProjectGswProfile(Path.GetFileName(repoPath), repoPath, "");
            res = new ProcessExecutionResult(0, $"Cleared local Git identity & GCM pin in '{Path.GetFileName(repoPath)}'", "", res.DurationSec);
        }
        else
        {
            var r1 = await GitActionService.RunSerializedGitWriteAsync(repoPath, new[] { "config", "--local", "user.name", matchedProfile!.UserName }, 4000, ct: ct).ConfigureAwait(false);
            var r2 = await GitActionService.RunSerializedGitWriteAsync(repoPath, new[] { "config", "--local", "user.email", matchedProfile.UserEmail }, 4000, ct: ct).ConfigureAwait(false);
            ProcessExecutionResult r3 = new(0, "", "", 0);
            if (alignGcmUsername && !string.IsNullOrWhiteSpace(matchedProfile.GhAccount))
                r3 = await GitActionService.RunSerializedGitWriteAsync(repoPath, new[] { "config", "--local", "credential.https://github.com.username", matchedProfile.GhAccount }, 4000, ct: ct).ConfigureAwait(false);

            bool ok = r1.Ok && r2.Ok && r3.Ok;
            if (ok)
            {
                _db?.SetProjectGswProfile(Path.GetFileName(repoPath), repoPath, matchedProfile.Id);
                // Also align gh CLI when installed (non-fatal if gh switch unavailable)
                if (ProcessRunner.FindOnPath("gh") is not null && !string.IsNullOrWhiteSpace(matchedProfile.GhAccount))
                    await ProcessRunner.RunAsync("gh", new[] { "auth", "switch", "--hostname", "github.com", "--user", matchedProfile.GhAccount }, repoPath, 5000, ct: ct).ConfigureAwait(false);
            }

            var msg = ok
                ? $"[OK] Pinned '{Path.GetFileName(repoPath)}' -> {matchedProfile.Id} ({matchedProfile.UserName} · GCM:{matchedProfile.GhAccount})"
                : $"Failed to update .git/config: {r1.StdErr} {r2.StdErr} {r3.StdErr}".Trim();
            res = new ProcessExecutionResult(ok ? 0 : 1, ok ? msg : "", ok ? "" : msg, r1.DurationSec + r2.DurationSec + r3.DurationSec);
        }

        var summary = string.IsNullOrWhiteSpace(res.StdOut) ? (string.IsNullOrWhiteSpace(res.StdErr) ? $"Switched Git profile to {normalized}" : res.StdErr) : res.StdOut;
        if (writeAudit)
        {
            _db?.LogAudit(
                commandId: $"gsw.{normalized}",
                category: "Git",
                target: Path.GetFileName(repoPath),
                risk: CommandRiskLevel.Mutating,
                argsRaw: $"profile={normalized} alignGcm={alignGcmUsername}",
                outcome: res.Ok ? "Success" : "Failed",
                exitCode: res.ExitCode,
                durationSec: res.DurationSec,
                summaryRaw: summary);
        }

        return (res.Ok, summary);
    }

    /// <summary>Pins local `.git/config` GCM username on all unpinned active Git repos using the canonical academic-folder / personal rule.</summary>
    public async Task<(int PinnedCount, int AlreadyPinned, IReadOnlyList<string> Details)> PinAllUnpinnedReposAsync(
        IReadOnlyList<ProjectInfo> projects,
        CancellationToken ct = default)
    {
        int pinned = 0, already = 0;
        var details = new List<string>();
        foreach (var proj in projects.Where(p => !p.IsArchived && p.Git.IsGitRepo && !string.IsNullOrWhiteSpace(p.Git.RemoteUrl)))
        {
            if (!proj.Git.RemoteUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) continue;
            var cur = await ProcessRunner.RunGitReadOnlyAsync(new[] { "config", "--local", "--get", "credential.https://github.com.username" }, proj.FullPath, 3000, ct: ct).ConfigureAwait(false);
            if (cur.Ok && !string.IsNullOrWhiteSpace(cur.StdOut))
            {
                already++;
                continue;
            }
            var expected = ResolveExpectedProfileForRepo(proj.FullPath, proj.Git.RemoteUrl);
            var r = await GitActionService.RunSerializedGitWriteAsync(
                proj.FullPath,
                new[] { "config", "--local", "credential.https://github.com.username", expected.GhAccount },
                4000, ct: ct).ConfigureAwait(false);
            if (r.Ok)
            {
                pinned++;
                _db?.SetProjectGswProfile(proj.Name, proj.FullPath, expected.Id);
                details.Add($"✓ {proj.Name} -> {expected.Id} ({expected.GhAccount})");
            }
        }
        return (pinned, already, details);
    }

    public static async Task<string?> GetActiveGhAccountAsync(CancellationToken ct = default)
    {
        if (ProcessRunner.FindOnPath("gh") is null) return null;
        var res = await ProcessRunner.RunAsync("gh", new[] { "auth", "status", "--hostname", "github.com" }, timeoutMs: 5000, ct: ct)
            .ConfigureAwait(false);
        var combined = res.StdOut + "\n" + res.StdErr;
        string? currentUser = null;
        foreach (var raw in combined.Split('\n'))
        {
            var mUser = GhUserRegex().Match(raw);
            if (mUser.Success) currentUser = mUser.Groups[1].Value;
            else if (raw.Contains("Active account: true", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(currentUser))
                return currentUser;
        }
        return currentUser;
    }

    public static string? ParseGitHubOwner(string? remoteUrl)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl)) return null;
        var m = GitHubOwnerRegex().Match(remoteUrl.Trim());
        return m.Success ? m.Groups[1].Value : null;
    }

    [GeneratedRegex(@"Logged in to github\.com account ([^\s(]+)", RegexOptions.IgnoreCase)]
    private static partial Regex GhUserRegex();

    [GeneratedRegex(@"^(?:https?://(?:[^@/]+@)?github\.com/|git@github\.com:|ssh://git@github\.com(?::\d+)?/)([^/]+)/", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubOwnerRegex();
}
