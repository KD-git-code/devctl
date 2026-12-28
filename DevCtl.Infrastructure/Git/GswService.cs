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

    private static readonly HashSet<string> AllowedProfiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "personal", "academic", "reset"
    };

    private readonly DevCtlDb? _db;

    public GswService(DevCtlDb? db = null)
    {
        _db = db;
    }

    public async Task<GswIdentityReport> InspectAsync(string repoPath, CancellationToken ct = default)
    {
        var localNameTask = ProcessRunner.RunAsync("git", new[] { "config", "--local", "--get", "user.name" }, repoPath, 4000, ct: ct);
        var localEmailTask = ProcessRunner.RunAsync("git", new[] { "config", "--local", "--get", "user.email" }, repoPath, 4000, ct: ct);
        var effNameTask = ProcessRunner.RunAsync("git", new[] { "config", "--get", "user.name" }, repoPath, 4000, ct: ct);
        var effEmailTask = ProcessRunner.RunAsync("git", new[] { "config", "--get", "user.email" }, repoPath, 4000, ct: ct);
        var remoteTask = ProcessRunner.RunAsync("git", new[] { "config", "--get", "remote.origin.url" }, repoPath, 4000, ct: ct);
        var credHelperTask = ProcessRunner.RunAsync("git", new[] { "config", "--get", "credential.helper" }, repoPath, 4000, ct: ct);
        var localCredUserTask = ProcessRunner.RunAsync("git", new[] { "config", "--local", "--get", "credential.https://github.com.username" }, repoPath, 4000, ct: ct);
        var ghStatusTask = GetActiveGhAccountAsync(ct);

        await Task.WhenAll(localNameTask, localEmailTask, effNameTask, effEmailTask, remoteTask, credHelperTask, localCredUserTask, ghStatusTask)
            .ConfigureAwait(false);

        var localName = localNameTask.Result.Ok ? localNameTask.Result.StdOut : "";
        var localEmail = localEmailTask.Result.Ok ? localEmailTask.Result.StdOut : "";
        var effName = effNameTask.Result.Ok ? effNameTask.Result.StdOut : "";
        var effEmail = effEmailTask.Result.Ok ? effEmailTask.Result.StdOut : "";
        var origin = remoteTask.Result.Ok ? remoteTask.Result.StdOut : "";
        var credHelper = credHelperTask.Result.Ok ? credHelperTask.Result.StdOut : null;
        var localCredUser = localCredUserTask.Result.Ok ? localCredUserTask.Result.StdOut : null;
        var activeGh = ghStatusTask.Result;

        var remoteOwner = ParseGitHubOwner(origin);
        var warnings = new List<string>();

        bool authorMatches = true;
        bool ghMatches = true;
        bool credWarning = false;

        if (!string.IsNullOrWhiteSpace(remoteOwner))
        {
            var expectedEmail = ExpectedEmailForOwner(remoteOwner);
            var expectedGh = ExpectedGhForOwner(remoteOwner);

            if (expectedEmail is not null && !string.Equals(effEmail, expectedEmail, StringComparison.OrdinalIgnoreCase))
            {
                authorMatches = false;
                warnings.Add($"Commit author ({effEmail}) disagrees with origin owner '{remoteOwner}' (expected {expectedEmail}).");
            }

            if (expectedGh is not null && !string.IsNullOrWhiteSpace(activeGh) &&
                !string.Equals(activeGh, expectedGh, StringComparison.OrdinalIgnoreCase))
            {
                ghMatches = false;
                warnings.Add($"Active gh CLI account ({activeGh}) differs from origin owner '{remoteOwner}'.");
            }

            // Explicit GCM awareness: gsw switches git author + gh, NOT Windows Git Credential Manager unless username is pinned
            if (string.Equals(credHelper, "manager", StringComparison.OrdinalIgnoreCase) &&
                origin.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(localCredUser))
            {
                credWarning = true;
                warnings.Add($"HTTPS push uses Git Credential Manager without repo-pinned username; verify push auth matches '{remoteOwner}'.");
            }
            else if (!string.IsNullOrWhiteSpace(localCredUser) &&
                     !string.Equals(localCredUser, remoteOwner, StringComparison.OrdinalIgnoreCase))
            {
                credWarning = true;
                warnings.Add($"Pinned GCM credential username ('{localCredUser}') differs from origin owner '{remoteOwner}'.");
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
        if (!AllowedProfiles.Contains(normalized))
            return (false, $"Rejected profile '{profile}'. Allowed: personal, academic, reset.");

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var gswScript = Path.Combine(home, ".local", "bin", "gsw.ps1");
        var pwsh = ProcessRunner.FindOnPath("pwsh");

        ProcessExecutionResult res;
        if (File.Exists(gswScript) && pwsh is not null)
        {
            res = await ProcessRunner.RunAsync(
                pwsh,
                new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", gswScript, normalized },
                repoPath,
                timeoutMs: 12_000,
                ct: ct).ConfigureAwait(false);
        }
        else if (normalized == "reset")
        {
            await ProcessRunner.RunAsync("git", new[] { "config", "--local", "--unset-all", "user.name" }, repoPath, 4000, ct: ct).ConfigureAwait(false);
            res = await ProcessRunner.RunAsync("git", new[] { "config", "--local", "--unset-all", "user.email" }, repoPath, 4000, ct: ct).ConfigureAwait(false);
        }
        else
        {
            var (name, email) = normalized == "academic" ? (AcademicName, AcademicEmail) : (PersonalName, PersonalEmail);
            await ProcessRunner.RunAsync("git", new[] { "config", "--local", "user.name", name }, repoPath, 4000, ct: ct).ConfigureAwait(false);
            res = await ProcessRunner.RunAsync("git", new[] { "config", "--local", "user.email", email }, repoPath, 4000, ct: ct).ConfigureAwait(false);
        }

        // Also pin/clear local GCM username so HTTPS push authentication matches author + gh account
        if (alignGcmUsername && res.Ok)
        {
            if (normalized == "reset")
            {
                await ProcessRunner.RunAsync("git", new[] { "config", "--local", "--unset-all", "credential.https://github.com.username" }, repoPath, 4000, ct: ct).ConfigureAwait(false);
            }
            else
            {
                var ghUser = normalized == "academic" ? AcademicGhAccount : PersonalGhAccount;
                await ProcessRunner.RunAsync("git", new[] { "config", "--local", "credential.https://github.com.username", ghUser }, repoPath, 4000, ct: ct).ConfigureAwait(false);
            }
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

    private static string? ExpectedEmailForOwner(string owner)
    {
        if (owner.Equals(PersonalGhAccount, StringComparison.OrdinalIgnoreCase)) return PersonalEmail;
        if (owner.Equals(AcademicGhAccount, StringComparison.OrdinalIgnoreCase) || owner.Contains("se-sep", StringComparison.OrdinalIgnoreCase)) return AcademicEmail;
        return null;
    }

    private static string? ExpectedGhForOwner(string owner)
    {
        if (owner.Equals(PersonalGhAccount, StringComparison.OrdinalIgnoreCase)) return PersonalGhAccount;
        if (owner.Equals(AcademicGhAccount, StringComparison.OrdinalIgnoreCase) || owner.Contains("se-sep", StringComparison.OrdinalIgnoreCase)) return AcademicGhAccount;
        return null;
    }

    [GeneratedRegex(@"Logged in to github\.com account ([^\s(]+)", RegexOptions.IgnoreCase)]
    private static partial Regex GhUserRegex();

    [GeneratedRegex(@"^(?:https?://(?:[^@/]+@)?github\.com/|git@github\.com:|ssh://git@github\.com(?::\d+)?/)([^/]+)/", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubOwnerRegex();
}
