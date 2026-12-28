using System.Text.RegularExpressions;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Persistence;

namespace DevCtl.Infrastructure.Git;

/// <summary>
/// Isolated Git write/staging/commit/push/branch boundary.
/// Security guarantees:
/// - All commands use ArgumentList (zero shell parsing).
/// - All path-scoped operations validate PathGuard.IsWithinRoot and pass `--` separator.
/// - Commit messages pass strictly via stdin (`git commit -F -`), never `-m`.
/// - Push performs mandatory dual-context gsw identity verification before network egress.
/// </summary>
public sealed partial class GitActionService
{
    public async Task<IReadOnlyList<GitWorkingTreeFile>> GetWorkingTreeAsync(string repoPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return Array.Empty<GitWorkingTreeFile>();

        var statusTask = ProcessRunner.RunAsync("git", new[] { "status", "--porcelain=v1", "-uall" }, repoPath, 6000, ct: ct);
        var unstagedStatTask = ProcessRunner.RunAsync("git", new[] { "diff", "--numstat" }, repoPath, 6000, ct: ct);
        var stagedStatTask = ProcessRunner.RunAsync("git", new[] { "diff", "--cached", "--numstat" }, repoPath, 6000, ct: ct);

        await Task.WhenAll(statusTask, unstagedStatTask, stagedStatTask).ConfigureAwait(false);
        if (!statusTask.Result.Ok || string.IsNullOrWhiteSpace(statusTask.Result.StdOut))
            return Array.Empty<GitWorkingTreeFile>();

        var stats = new Dictionary<string, (int Add, int Del)>(StringComparer.OrdinalIgnoreCase);
        ParseNumstat(unstagedStatTask.Result.StdOut, stats);
        ParseNumstat(stagedStatTask.Result.StdOut, stats);

        var files = new List<GitWorkingTreeFile>();
        foreach (var raw in statusTask.Result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length < 4) continue;

            char x = line[0];
            char y = line[1];
            var path = line[3..].Trim();
            // Handle renamed entries "old -> new" and quoted paths
            if (path.Contains(" -> ", StringComparison.Ordinal))
                path = path.Split(" -> ", StringSplitOptions.None)[^1];
            path = path.Trim('"');

            bool untracked = x == '?' && y == '?';
            bool conflicted = x == 'U' || y == 'U' || (x == 'A' && y == 'A') || (x == 'D' && y == 'D');
            bool staged = !untracked && !conflicted && x != ' ';
            bool unstaged = !untracked && !conflicted && y != ' ';
            bool deleted = x == 'D' || y == 'D';

            stats.TryGetValue(path, out var st);
            files.Add(new GitWorkingTreeFile(
                RelativePath: path,
                IndexStatus: x,
                WorkTreeStatus: y,
                IsStaged: staged,
                IsUnstaged: unstaged,
                IsUntracked: untracked,
                IsDeleted: deleted,
                IsConflicted: conflicted,
                AddedLines: st.Add,
                DeletedLines: st.Del));
        }

        return files
            .OrderByDescending(f => f.IsConflicted)
            .ThenByDescending(f => f.IsStaged)
            .ThenBy(f => f.IsUntracked)
            .ThenBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<(bool Ok, string Message)> StageFileAsync(string repoPath, string relativePath, CancellationToken ct = default)
    {
        if (!IsSafeRepoFile(repoPath, relativePath))
            return (false, "Blocked: file path escapes repository root.");

        var res = await ProcessRunner.RunAsync("git", new[] { "add", "--", relativePath }, repoPath, 8000, ct: ct).ConfigureAwait(false);
        return (res.Ok, res.Ok ? $"Staged {relativePath}" : FirstErr(res));
    }

    public async Task<(bool Ok, string Message)> UnstageFileAsync(string repoPath, string relativePath, CancellationToken ct = default)
    {
        if (!IsSafeRepoFile(repoPath, relativePath))
            return (false, "Blocked: file path escapes repository root.");

        var res = await ProcessRunner.RunAsync("git", new[] { "restore", "--staged", "--", relativePath }, repoPath, 8000, ct: ct).ConfigureAwait(false);
        if (!res.Ok)
        {
            // Fallback for unborn branch (before initial commit)
            res = await ProcessRunner.RunAsync("git", new[] { "rm", "--cached", "--", relativePath }, repoPath, 8000, ct: ct).ConfigureAwait(false);
        }
        return (res.Ok, res.Ok ? $"Unstaged {relativePath}" : FirstErr(res));
    }

    public async Task<(bool Ok, string Message)> StageAllAsync(string repoPath, CancellationToken ct = default)
    {
        var res = await ProcessRunner.RunAsync("git", new[] { "add", "-A" }, repoPath, 10_000, ct: ct).ConfigureAwait(false);
        return (res.Ok, res.Ok ? "Staged all working-tree changes" : FirstErr(res));
    }

    public async Task<(bool Ok, string Message)> UnstageAllAsync(string repoPath, CancellationToken ct = default)
    {
        var res = await ProcessRunner.RunAsync("git", new[] { "restore", "--staged", "." }, repoPath, 10_000, ct: ct).ConfigureAwait(false);
        if (!res.Ok)
            res = await ProcessRunner.RunAsync("git", new[] { "reset", "HEAD" }, repoPath, 10_000, ct: ct).ConfigureAwait(false);
        return (res.Ok, res.Ok ? "Unstaged all staged changes" : FirstErr(res));
    }

    public async Task<(bool Ok, string Message, string Output)> CommitAsync(
        string repoPath,
        string subject,
        string? body = null,
        Action<string>? onLine = null,
        CancellationToken ct = default)
    {
        var cleanSubject = (subject ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanSubject))
            return (false, "Commit message subject cannot be empty.", "");

        var fullMessage = string.IsNullOrWhiteSpace(body)
            ? cleanSubject + "\n"
            : $"{cleanSubject}\n\n{body.Trim()}\n";

        // Pass commit message strictly via stdin (`git commit -F -`), never via `-m` interpolation
        var res = await ProcessRunner.RunAsync(
            "git",
            new[] { "commit", "-F", "-" },
            repoPath,
            timeoutMs: 30_000,
            redactOutput: true,
            onLine: onLine,
            standardInput: fullMessage,
            ct: ct).ConfigureAwait(false);

        var combined = Combine(res);
        return (res.Ok, res.Ok ? FirstLine(combined, "Commit created") : FirstErr(res), combined);
    }

    public async Task<(bool Ok, string Message, string Output)> PushAsync(
        string repoPath,
        GswService gsw,
        Action<string>? onLine = null,
        CancellationToken ct = default)
    {
        // Mandatory isolated GitHub identity pre-flight check
        var identity = await gsw.InspectAsync(repoPath, ct).ConfigureAwait(false);
        if (!identity.AuthorMatchesRemote || !identity.GhMatchesRemote)
        {
            var reason = string.Join(" ", identity.Warnings);
            return (false, $"Push blocked by gsw identity guard: {reason}", reason);
        }

        var res = await ProcessRunner.RunAsync(
            "git",
            new[] { "push" },
            repoPath,
            timeoutMs: 45_000,
            redactOutput: true,
            onLine: onLine,
            ct: ct).ConfigureAwait(false);

        var combined = Combine(res);
        return (res.Ok, res.Ok ? FirstLine(combined, "Pushed to remote") : FirstErr(res), combined);
    }

    public async Task<(bool Ok, string Message, string Output)> PullAsync(
        string repoPath,
        Action<string>? onLine = null,
        CancellationToken ct = default)
    {
        // Check if current branch has an upstream configured; if not (e.g. right after linking origin),
        // safely target origin/<branch> when that remote-tracking ref exists.
        string[] pullArgs = new[] { "pull", "--ff-only" };
        var upstreamCheck = await ProcessRunner.RunAsync("git", new[] { "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}" }, repoPath, 4000, ct: ct).ConfigureAwait(false);
        string? autoBranch = null;
        if (!upstreamCheck.Ok)
        {
            var curBranchRes = await ProcessRunner.RunAsync("git", new[] { "symbolic-ref", "--short", "HEAD" }, repoPath, 4000, ct: ct).ConfigureAwait(false);
            var curBranch = curBranchRes.Ok ? curBranchRes.StdOut.Trim() : "";
            if (!string.IsNullOrWhiteSpace(curBranch) && IsValidBranchName(curBranch))
            {
                var remoteRef = await ProcessRunner.RunAsync("git", new[] { "rev-parse", "--verify", $"refs/remotes/origin/{curBranch}" }, repoPath, 4000, ct: ct).ConfigureAwait(false);
                if (remoteRef.Ok)
                {
                    autoBranch = curBranch;
                    pullArgs = new[] { "pull", "--ff-only", "origin", curBranch };
                }
            }
        }

        var res = await ProcessRunner.RunAsync(
            "git",
            pullArgs,
            repoPath,
            timeoutMs: 45_000,
            redactOutput: true,
            onLine: onLine,
            ct: ct).ConfigureAwait(false);

        if (res.Ok && autoBranch is not null)
        {
            await ProcessRunner.RunAsync("git", new[] { "branch", $"--set-upstream-to=origin/{autoBranch}", autoBranch }, repoPath, 4000, ct: ct).ConfigureAwait(false);
        }

        var combined = Combine(res);
        return (res.Ok, res.Ok ? FirstLine(combined, "Pulled latest changes") : FirstErr(res), combined);
    }

    public async Task<(bool Ok, string Message)> SwitchBranchAsync(string repoPath, string branchName, CancellationToken ct = default)
    {
        if (!IsValidBranchName(branchName))
            return (false, $"Rejected invalid branch name '{branchName}'.");

        var check = await ProcessRunner.RunAsync("git", new[] { "check-ref-format", "--branch", branchName }, repoPath, 4000, ct: ct).ConfigureAwait(false);
        if (!check.Ok)
            return (false, $"Git rejected branch name '{branchName}'.");

        var res = await ProcessRunner.RunAsync("git", new[] { "switch", branchName }, repoPath, 12_000, ct: ct).ConfigureAwait(false);
        return (res.Ok, res.Ok ? $"Switched to branch '{branchName}'" : FirstErr(res));
    }

    public async Task<(bool Ok, string Message)> CreateBranchAsync(string repoPath, string newBranchName, CancellationToken ct = default)
    {
        if (!IsValidBranchName(newBranchName))
            return (false, $"Rejected invalid branch name '{newBranchName}'.");

        var check = await ProcessRunner.RunAsync("git", new[] { "check-ref-format", "--branch", newBranchName }, repoPath, 4000, ct: ct).ConfigureAwait(false);
        if (!check.Ok)
            return (false, $"Git rejected branch name '{newBranchName}'.");

        var res = await ProcessRunner.RunAsync("git", new[] { "switch", "-c", newBranchName }, repoPath, 12_000, ct: ct).ConfigureAwait(false);
        return (res.Ok, res.Ok ? $"Created and switched to '{newBranchName}'" : FirstErr(res));
    }

    // ==================== ISOLATED CLONE & REMOTE BOUNDARY ====================

    public static (bool Valid, string? Error, string Transport) ValidateCloneUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return (false, "Paste a repository .git URL (HTTPS or SSH).", "");

        var url = rawUrl.Trim();

        // Block flag/option injection, control chars, whitespace, shell metachars, and traversal
        if (url.StartsWith('-'))
            return (false, "Blocked: URL cannot start with '-' (flag injection guard).", "");
        if (url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return (false, "Blocked: URL cannot contain spaces or control characters.", "");
        if (url.IndexOfAny(new[] { ';', '|', '&', '`', '$', '<', '>', '"', '\'', '\\' }) >= 0)
            return (false, "Blocked: URL contains disallowed shell metacharacters.", "");
        if (url.Contains("..", StringComparison.Ordinal))
            return (false, "Blocked: URL cannot contain '..' traversal segments.", "");

        // Explicitly block dangerous git transports
        if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("ext:", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("fd:", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("git:", StringComparison.OrdinalIgnoreCase))
            return (false, "Blocked: unsafe Git transport scheme (only HTTPS and SSH are allowed).", "");

        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return (false, "Blocked: cleartext http:// is disallowed; use https:// or SSH.", "");

        // 1. Strict HTTPS remote URL
        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return (false, "Invalid HTTPS repository URL.", "");

            if (!string.IsNullOrEmpty(uri.UserInfo))
                return (false, "Blocked: remove embedded username/token credentials from URL (GCM handles auth safely).", "");

            if (string.IsNullOrWhiteSpace(uri.Host) || uri.IsLoopback ||
                uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                uri.Host.StartsWith("127.", StringComparison.Ordinal) ||
                uri.Host.Equals("0.0.0.0", StringComparison.Ordinal) ||
                !uri.Host.Contains('.'))
                return (false, "Blocked: clone host must be a valid external domain.", "");

            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 2)
                return (false, "HTTPS URL must include owner and repository name (e.g. https://github.com/owner/repo.git).", "");

            return (true, null, "HTTPS");
        }

        // 2. SCP-style SSH (git@github.com:owner/repo.git)
        if (ScpSshCloneRegex().IsMatch(url))
            return (true, null, "SSH");

        // 3. Explicit ssh://git@host[:port]/owner/repo(.git)
        if (ExplicitSshCloneRegex().IsMatch(url))
            return (true, null, "SSH");

        return (false, "Unsupported URL format. Use https://<host>/<owner>/<repo>.git or git@<host>:<owner>/<repo>.git.", "");
    }

    public static bool IsSafeCloneUrl(string? rawUrl) => ValidateCloneUrl(rawUrl).Valid;

    public static string? ExtractRepoNameFromUrl(string? rawUrl)
    {
        if (!IsSafeCloneUrl(rawUrl)) return null;
        var url = rawUrl!.Trim().TrimEnd('/');
        if (url.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            url = url[..^4];

        var lastSlash = url.LastIndexOf('/');
        var lastColon = url.LastIndexOf(':');
        var cut = Math.Max(lastSlash, lastColon);
        if (cut < 0 || cut >= url.Length - 1) return null;

        var candidate = url[(cut + 1)..].Trim();
        return PathGuard.IsValidProjectName(candidate) ? candidate : null;
    }

    public static string InferScopeFromUrl(string? rawUrl, GswProfileStore? store = null)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return "personal";
        var u = rawUrl.Trim();
        if (store is not null)
        {
            var matched = store.InferFromUrl(u);
            if (matched is not null) return matched.Id;
        }
        if (u.Contains(GswService.AcademicGhAccount, StringComparison.OrdinalIgnoreCase) ||
            u.Contains("se-sep", StringComparison.OrdinalIgnoreCase) ||
            u.Contains("iitm", StringComparison.OrdinalIgnoreCase))
            return "academic";
        return "personal";
    }

    public static IReadOnlyList<string> BuildCloneArguments(
        string cloneUrl,
        string targetDir,
        string scope,
        string? branch = null,
        string? explicitGcmUsername = null)
    {
        var args = new List<string>
        {
            // Harden transport protocols even for nested redirects or hooks
            "-c", "protocol.file.allow=never",
            "-c", "protocol.ext.allow=never"
        };

        // Hint Windows Git Credential Manager with the exact GitHub account matching scope/profile
        if (cloneUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
        {
            var gcmUser = !string.IsNullOrWhiteSpace(explicitGcmUsername)
                ? explicitGcmUsername.Trim()
                : scope.Equals("academic", StringComparison.OrdinalIgnoreCase)
                    ? GswService.AcademicGhAccount
                    : GswService.PersonalGhAccount;
            args.Add("-c");
            args.Add($"credential.https://github.com.username={gcmUser}");
        }

        args.Add("clone");
        args.Add("--progress");

        if (!string.IsNullOrWhiteSpace(branch))
        {
            args.Add("--branch");
            args.Add(branch.Trim());
        }

        args.Add("--");
        args.Add(cloneUrl.Trim());
        args.Add(targetDir);
        return args;
    }

    public async Task<(bool Ok, string TargetPath, string Message, string Output)> CloneAsync(
        string devRoot,
        string cloneUrl,
        string scope,
        string stack,
        string? customFolderName = null,
        string? branch = null,
        DevCtlDb? db = null,
        Action<string>? onLine = null,
        CancellationToken ct = default)
    {
        var (urlValid, urlErr, transport) = ValidateCloneUrl(cloneUrl);
        if (!urlValid)
            return (false, "", urlErr ?? "Blocked invalid clone URL.", urlErr ?? "");

        var cleanUrl = cloneUrl.Trim();
        var folderName = string.IsNullOrWhiteSpace(customFolderName)
            ? ExtractRepoNameFromUrl(cleanUrl)
            : customFolderName.Trim();

        if (string.IsNullOrWhiteSpace(folderName) || !PathGuard.IsValidProjectName(folderName))
            return (false, "", $"Invalid target folder name '{folderName}'.", "");

        var cleanBranch = string.IsNullOrWhiteSpace(branch) ? null : branch.Trim();
        if (cleanBranch is not null && !IsValidBranchName(cleanBranch))
            return (false, "", $"Rejected invalid branch name '{cleanBranch}'.", "");

        var profileStore = new GswProfileStore();
        var matchedProfile = profileStore.FindByIdOrAlias(scope);
        var normalizedScope = matchedProfile?.Id ?? (scope.Equals("academic", StringComparison.OrdinalIgnoreCase) ? "academic" : "personal");
        var folderScope = normalizedScope.Equals("academic", StringComparison.OrdinalIgnoreCase) ? "academic" : "personal";
        var targetDir = ProjectScaffolder.ResolveTargetDirectory(devRoot, folderName, stack, folderScope);
        if (!PathGuard.IsWithinRoot(devRoot, targetDir))
            return (false, targetDir, "Blocked: resolved clone destination escapes canonical dev root.", "");

        if (Directory.Exists(targetDir) && Directory.EnumerateFileSystemEntries(targetDir).Any())
            return (false, targetDir, $"Target directory already exists and is not empty: {targetDir}", "");

        var parentDir = Path.GetDirectoryName(targetDir);
        if (!string.IsNullOrWhiteSpace(parentDir))
            Directory.CreateDirectory(parentDir);

        var gcmUser = matchedProfile?.GhAccount ?? (normalizedScope == "academic" ? GswService.AcademicGhAccount : GswService.PersonalGhAccount);
        onLine?.Invoke($"Cloning ({transport}) -> {targetDir} (account: {normalizedScope} / {gcmUser})…");
        var gitArgs = BuildCloneArguments(cleanUrl, targetDir, normalizedScope, cleanBranch, gcmUser);
        var res = await ProcessRunner.RunAsync(
            "git",
            gitArgs,
            parentDir ?? devRoot,
            timeoutMs: 180_000,
            redactOutput: true,
            onLine: onLine,
            ct: ct).ConfigureAwait(false);

        var combined = Combine(res);
        if (!res.Ok)
            return (false, targetDir, FirstErr(res), combined);

        // External cloned code MUST start Untrusted until user explicitly approves
        db?.SetTrustState(folderName, targetDir, ProjectTrustState.Untrusted);

        // If a custom non-default account profile was chosen, set local author identity automatically
        if (matchedProfile is not null && !matchedProfile.Id.Equals("personal", StringComparison.OrdinalIgnoreCase) && !matchedProfile.Id.Equals("academic", StringComparison.OrdinalIgnoreCase))
        {
            await ProcessRunner.RunAsync("git", new[] { "config", "--local", "user.name", matchedProfile.UserName }, targetDir, 4000, ct: ct).ConfigureAwait(false);
            await ProcessRunner.RunAsync("git", new[] { "config", "--local", "user.email", matchedProfile.UserEmail }, targetDir, 4000, ct: ct).ConfigureAwait(false);
        }

        // Pin local GitHub GCM username so future push/pull matches selected account
        if (cleanUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
        {
            await ProcessRunner.RunAsync(
                "git",
                new[] { "config", "--local", "credential.https://github.com.username", gcmUser },
                targetDir,
                4000,
                ct: ct).ConfigureAwait(false);
            onLine?.Invoke($"Pinned local GitHub GCM username -> {gcmUser} (Untrusted until reviewed).");
        }

        return (true, targetDir, $"Cloned {folderName} into {Path.GetRelativePath(devRoot, targetDir)} (Untrusted)", combined);
    }

    public async Task<(bool Ok, string Message, string Output)> AddRemoteOriginAsync(
        string repoPath,
        string remoteUrl,
        string? scope = null,
        Action<string>? onLine = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return (false, "Repository directory does not exist.", "");

        var (urlValid, urlErr, _) = ValidateCloneUrl(remoteUrl);
        if (!urlValid)
            return (false, urlErr ?? "Invalid remote URL.", urlErr ?? "");

        var existing = await ProcessRunner.RunAsync("git", new[] { "remote", "get-url", "origin" }, repoPath, 4000, ct: ct).ConfigureAwait(false);
        if (existing.Ok && !string.IsNullOrWhiteSpace(existing.StdOut))
            return (false, "Remote 'origin' is already configured for this repository.", existing.StdOut);

        var cleanUrl = remoteUrl.Trim();
        var addRes = await ProcessRunner.RunAsync("git", new[] { "remote", "add", "origin", cleanUrl }, repoPath, 6000, ct: ct).ConfigureAwait(false);
        if (!addRes.Ok)
            return (false, FirstErr(addRes), Combine(addRes));

        var effectiveScope = string.IsNullOrWhiteSpace(scope)
            ? (repoPath.Contains("\\academic\\", StringComparison.OrdinalIgnoreCase) ? "academic" : InferScopeFromUrl(cleanUrl))
            : scope;

        if (cleanUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
        {
            var gcmUser = effectiveScope.Equals("academic", StringComparison.OrdinalIgnoreCase)
                ? GswService.AcademicGhAccount
                : GswService.PersonalGhAccount;
            await ProcessRunner.RunAsync("git", new[] { "config", "--local", "credential.https://github.com.username", gcmUser }, repoPath, 4000, ct: ct).ConfigureAwait(false);
            onLine?.Invoke($"Pinned local GCM username -> {gcmUser}");
        }

        onLine?.Invoke("Linked remote 'origin'. Fetching remote refs…");
        var fetchRes = await ProcessRunner.RunAsync(
            "git",
            new[] { "-c", "protocol.file.allow=never", "-c", "protocol.ext.allow=never", "fetch", "--prune", "origin" },
            repoPath,
            timeoutMs: 60_000,
            redactOutput: true,
            onLine: onLine,
            ct: ct).ConfigureAwait(false);

        var combined = Combine(fetchRes);
        return (fetchRes.Ok,
            fetchRes.Ok ? "Linked origin & fetched remote branches" : $"Linked origin, but fetch failed: {FirstErr(fetchRes)}",
            combined);
    }

    public static bool IsValidBranchName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var s = name.Trim();
        if (s.StartsWith('-') || s.Contains("..") || s.Contains("@{") || s.EndsWith('/') || s.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            return false;
        return SafeBranchRegex().IsMatch(s);
    }

    private static bool IsSafeRepoFile(string repoPath, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        var full = Path.Combine(repoPath, relativePath);
        return PathGuard.IsWithinRoot(repoPath, full);
    }

    private static void ParseNumstat(string output, Dictionary<string, (int Add, int Del)> stats)
    {
        if (string.IsNullOrWhiteSpace(output)) return;
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = raw.TrimEnd('\r').Split('\t');
            if (cols.Length < 3) continue;
            int.TryParse(cols[0], out int a);
            int.TryParse(cols[1], out int d);
            var key = cols[^1].Trim();
            if (stats.TryGetValue(key, out var prev))
                stats[key] = (prev.Add + a, prev.Del + d);
            else
                stats[key] = (a, d);
        }
    }

    private static string Combine(ProcessExecutionResult res)
        => string.Join("\n", new[] { res.StdOut, res.StdErr }.Where(s => !string.IsNullOrWhiteSpace(s)));

    private static string FirstLine(string text, string fallback)
        => text.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? fallback;

    private static string FirstErr(ProcessExecutionResult res)
        => FirstLine(Combine(res), $"git exited with code {res.ExitCode}");

    [GeneratedRegex(@"^[A-Za-z0-9._/\-]+$", RegexOptions.Compiled)]
    private static partial Regex SafeBranchRegex();

    [GeneratedRegex(@"^git@([A-Za-z0-9](?:[A-Za-z0-9\-]*[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9\-]*[A-Za-z0-9])?)+):([A-Za-z0-9._\-]+(?:/[A-Za-z0-9._\-]+)+?)(?:\.git)?$", RegexOptions.Compiled)]
    private static partial Regex ScpSshCloneRegex();

    [GeneratedRegex(@"^ssh://git@([A-Za-z0-9](?:[A-Za-z0-9\-]*[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9\-]*[A-Za-z0-9])?)+)(?::\d{1,5})?/([A-Za-z0-9._\-]+(?:/[A-Za-z0-9._\-]+)+?)(?:\.git)?$", RegexOptions.Compiled)]
    private static partial Regex ExplicitSshCloneRegex();
}
