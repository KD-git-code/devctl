using System.Text;
using System.Text.RegularExpressions;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Execution;

namespace DevCtl.Infrastructure.Git;

/// <summary>
/// Isolated read-only Git diff viewer service powered by locally installed git-delta.
/// Always uses `--` path separation, PathGuard root containment, and SecretRedactor.
/// </summary>
public sealed partial class GitDiffService
{
    public bool IsDeltaAvailable => ProcessRunner.FindOnPath("delta") is not null;

    public async Task<(IReadOnlyList<AnsiLine> Lines, bool UsedDelta, string HeaderNote)> GetWorkingFileDiffAsync(
        string repoPath,
        string relativePath,
        bool staged,
        bool isUntracked,
        CancellationToken ct = default)
    {
        var fullPath = Path.Combine(repoPath, relativePath);
        if (!PathGuard.IsWithinRoot(repoPath, fullPath))
            return (AnsiParser.ParseRedacted("Blocked: file path escapes repository root."), false, "Blocked");

        if (isUntracked)
            return await BuildUntrackedPreviewAsync(fullPath, relativePath, ct).ConfigureAwait(false);

        var args = staged
            ? new[] { "diff", "--cached", "--no-ext-diff", "--no-color", "--", relativePath }
            : new[] { "diff", "--no-ext-diff", "--no-color", "--", relativePath };

        var diffRes = await ProcessRunner.RunGitReadOnlyAsync(args, repoPath, timeoutMs: 8000, redactOutput: true, ct: ct)
            .ConfigureAwait(false);

        if (!diffRes.Ok && string.IsNullOrWhiteSpace(diffRes.StdOut))
            return (AnsiParser.ParseRedacted(string.IsNullOrWhiteSpace(diffRes.StdErr) ? "(no diff output)" : diffRes.StdErr), false, "Error");

        if (string.IsNullOrWhiteSpace(diffRes.StdOut))
            return (AnsiParser.ParseRedacted("(no textual changes in selected view)"), false, staged ? "Staged" : "Unstaged");

        return await RenderThroughDeltaAsync(diffRes.StdOut, staged ? "Staged diff" : "Working tree diff", ct).ConfigureAwait(false);
    }

    public async Task<(IReadOnlyList<AnsiLine> Lines, bool UsedDelta, string HeaderNote)> GetCommitDiffAsync(
        string repoPath,
        string commitHash,
        string? relativePath = null,
        CancellationToken ct = default)
    {
        if (!ShaRegex().IsMatch(commitHash))
            return (AnsiParser.ParseRedacted("Blocked: invalid commit hash format."), false, "Blocked");

        var args = new List<string> { "show", "--format=", "--patch", "--no-ext-diff", "--no-color", commitHash };
        if (!string.IsNullOrWhiteSpace(relativePath))
        {
            var fullPath = Path.Combine(repoPath, relativePath);
            if (!PathGuard.IsWithinRoot(repoPath, fullPath))
                return (AnsiParser.ParseRedacted("Blocked: file path escapes repository root."), false, "Blocked");
            args.Add("--");
            args.Add(relativePath);
        }

        var res = await ProcessRunner.RunGitReadOnlyAsync(args, repoPath, timeoutMs: 10_000, redactOutput: true, ct: ct)
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(res.StdOut))
            return (AnsiParser.ParseRedacted(string.IsNullOrWhiteSpace(res.StdErr) ? "(empty commit patch)" : res.StdErr), false, "Commit");

        // Cap extreme single-commit diffs to prevent UI bloat on 16 GB RAM
        var raw = res.StdOut.Length > 220_000
            ? res.StdOut[..220_000] + "\n... [diff truncated at 220 KB — select a single file to view complete patch]"
            : res.StdOut;

        return await RenderThroughDeltaAsync(raw, $"Commit {commitHash[..Math.Min(7, commitHash.Length)]}", ct).ConfigureAwait(false);
    }

    private async Task<(IReadOnlyList<AnsiLine> Lines, bool UsedDelta, string HeaderNote)> RenderThroughDeltaAsync(
        string rawUnifiedDiff,
        string label,
        CancellationToken ct)
    {
        var deltaExe = ProcessRunner.FindOnPath("delta");
        if (deltaExe is not null)
        {
            var deltaRes = await ProcessRunner.RunAsync(
                deltaExe,
                new[]
                {
                    "--color-only",
                    "--paging=never",
                    "--line-numbers",
                    "--dark",
                    "--width=128",
                    "--tabs=4",
                    "--minus-style=syntax #31191D",
                    "--minus-emph-style=syntax #4D2228",
                    "--plus-style=syntax #172E21",
                    "--plus-emph-style=syntax #234934",
                    "--line-numbers-left-style=#6D6963",
                    "--line-numbers-right-style=#6D6963",
                    "--line-numbers-minus-style=#CE646F",
                    "--line-numbers-plus-style=#62AC7A",
                    "--hunk-header-style=omit"
                },
                timeoutMs: 6000,
                redactOutput: true,
                standardInput: rawUnifiedDiff,
                ct: ct).ConfigureAwait(false);

            if (deltaRes.Ok && !string.IsNullOrWhiteSpace(deltaRes.StdOut))
                return (AnsiParser.ParseRedacted(deltaRes.StdOut), true, $"{label} · git-delta");
        }

        // Graceful fallback: colorize +/-/@@ headers cleanly without external delta
        var colored = new StringBuilder();
        foreach (var rawLine in rawUnifiedDiff.Split('\n'))
        {
            var l = rawLine.TrimEnd('\r');
            if (l.StartsWith("+++") || l.StartsWith("---") || l.StartsWith("diff --git"))
                colored.Append("\x1B[1;34m").Append(l).Append("\x1B[0m\n");
            else if (l.StartsWith("@@"))
                colored.Append("\x1B[36m").Append(l).Append("\x1B[0m\n");
            else if (l.StartsWith('+'))
                colored.Append("\x1B[32m").Append(l).Append("\x1B[0m\n");
            else if (l.StartsWith('-'))
                colored.Append("\x1B[31m").Append(l).Append("\x1B[0m\n");
            else
                colored.Append(l).Append('\n');
        }
        return (AnsiParser.ParseRedacted(colored.ToString()), false, $"{label} · unified");
    }

    private static async Task<(IReadOnlyList<AnsiLine> Lines, bool UsedDelta, string HeaderNote)> BuildUntrackedPreviewAsync(
        string fullPath,
        string relativePath,
        CancellationToken ct)
    {
        if (!File.Exists(fullPath))
            return (AnsiParser.ParseRedacted($"File not found: {relativePath}"), false, "Untracked");

        if (!PathGuard.IsSafeReadableFile(fullPath))
            return (AnsiParser.ParseRedacted($"Untracked binary / non-text file ({Path.GetExtension(fullPath)}): preview omitted for safety."), false, "Untracked");

        var sb = new StringBuilder();
        sb.Append("\x1B[1;34m").Append("new untracked file: ").Append(relativePath).Append("\x1B[0m\n");
        var lines = await File.ReadAllLinesAsync(fullPath, ct).ConfigureAwait(false);
        int max = Math.Min(lines.Length, 350);
        for (int i = 0; i < max; i++)
            sb.Append($"\x1B[32m+ {i + 1,4} │ {lines[i]}\x1B[0m\n");
        if (lines.Length > max)
            sb.Append($"\x1B[33m... ({lines.Length - max} additional lines omitted)\x1B[0m\n");

        return (AnsiParser.ParseRedacted(sb.ToString()), false, "Untracked preview");
    }

    [GeneratedRegex(@"^[0-9a-fA-F]{4,40}$", RegexOptions.Compiled)]
    private static partial Regex ShaRegex();
}
