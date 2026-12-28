using System.Text.RegularExpressions;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Execution;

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
        var res = await ProcessRunner.RunAsync(
            "git",
            new[] { "pull", "--ff-only" },
            repoPath,
            timeoutMs: 45_000,
            redactOutput: true,
            onLine: onLine,
            ct: ct).ConfigureAwait(false);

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
}
