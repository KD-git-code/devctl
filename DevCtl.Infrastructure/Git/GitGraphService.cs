using System.Text.RegularExpressions;
using DevCtl.Core.Models;
using DevCtl.Infrastructure.Execution;

namespace DevCtl.Infrastructure.Git;

/// <summary>
/// Isolated read-only Git commit DAG, branch, and commit-metadata service.
/// Defaults to Newest/HEAD at top with optional Chronological (Oldest first) toggle.
/// </summary>
public sealed partial class GitGraphService
{
    public async Task<IReadOnlyList<GitCommitNode>> LoadGraphAsync(
        string repoPath,
        int maxCommits = 150,
        bool chronological = false,
        string? searchQuery = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return Array.Empty<GitCommitNode>();

        var args = new List<string>
        {
            "log", "--all", "--date-order", "--decorate=full",
            $"--max-count={Math.Clamp(maxCommits, 10, 500)}",
            "--format=%H%x1f%P%x1f%an%x1f%ae%x1f%aI%x1f%D%x1f%s%x1e"
        };

        var res = await ProcessRunner.RunGitReadOnlyAsync(args, repoPath, timeoutMs: 8000, ct: ct).ConfigureAwait(false);
        if (!res.Ok || string.IsNullOrWhiteSpace(res.StdOut))
            return Array.Empty<GitCommitNode>();

        var parsed = ParseRawLog(res.StdOut);
        if (chronological)
            parsed.Reverse();

        var withLanes = AssignLanes(parsed, chronological);

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var q = searchQuery.Trim();
            return withLanes.Where(c =>
                c.Subject.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.ShortHash.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.AuthorName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Refs.Any(r => r.Name.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
        }

        return withLanes;
    }

    public async Task<GitCommitDetail?> GetCommitDetailAsync(string repoPath, string commitHash, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !ShaRegex().IsMatch(commitHash))
            return null;

        var metaTask = ProcessRunner.RunGitReadOnlyAsync(
            new[] { "show", "-s", "--format=%H%x1f%P%x1f%an%x1f%ae%x1f%aI%x1f%D%x1f%s%x1f%b", commitHash },
            repoPath, timeoutMs: 6000, ct: ct);

        var filesTask = ProcessRunner.RunGitReadOnlyAsync(
            new[] { "show", "--format=", "--name-status", commitHash },
            repoPath, timeoutMs: 6000, ct: ct);

        var numstatTask = ProcessRunner.RunGitReadOnlyAsync(
            new[] { "show", "--format=", "--numstat", commitHash },
            repoPath, timeoutMs: 6000, ct: ct);

        await Task.WhenAll(metaTask, filesTask, numstatTask).ConfigureAwait(false);
        if (!metaTask.Result.Ok || string.IsNullOrWhiteSpace(metaTask.Result.StdOut))
            return null;

        var parts = metaTask.Result.StdOut.Split('\x1f');
        if (parts.Length < 7) return null;

        var hash = parts[0].Trim();
        var parents = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        DateTime.TryParse(parts[4].Trim(), out var authored);
        var refs = ParseRefs(parts[5]);
        var subject = parts[6].Trim();
        var body = parts.Length > 7 ? parts[7].Trim() : "";

        var statMap = new Dictionary<string, (int Add, int Del)>(StringComparer.OrdinalIgnoreCase);
        if (numstatTask.Result.Ok)
        {
            foreach (var raw in numstatTask.Result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var cols = raw.TrimEnd('\r').Split('\t');
                if (cols.Length >= 3)
                {
                    int.TryParse(cols[0], out int a);
                    int.TryParse(cols[1], out int d);
                    statMap[cols[^1]] = (a, d);
                }
            }
        }

        var files = new List<GitCommitFileChange>();
        if (filesTask.Result.Ok)
        {
            foreach (var raw in filesTask.Result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var cols = raw.TrimEnd('\r').Split('\t');
                if (cols.Length < 2) continue;
                var status = cols[0].Trim();
                var path = cols[^1].Trim();
                statMap.TryGetValue(path, out var st);
                files.Add(new GitCommitFileChange(status, path, st.Add, st.Del));
            }
        }

        return new GitCommitDetail(
            Hash: hash,
            ShortHash: hash.Length > 7 ? hash[..7] : hash,
            Parents: parents,
            AuthorName: parts[2].Trim(),
            AuthorEmail: parts[3].Trim(),
            AuthoredUtc: authored.ToUniversalTime(),
            Subject: subject,
            Body: body,
            Refs: refs,
            Files: files);
    }

    public async Task<IReadOnlyList<GitBranchInfo>> GetBranchesAsync(string repoPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return Array.Empty<GitBranchInfo>();

        var res = await ProcessRunner.RunGitReadOnlyAsync(
            new[] { "branch", "-a", "--format=%(HEAD)%09%(refname:short)%09%(refname)%09%(upstream:short)%09%(objectname:short)" },
            repoPath, timeoutMs: 5000, ct: ct).ConfigureAwait(false);

        if (!res.Ok || string.IsNullOrWhiteSpace(res.StdOut))
            return Array.Empty<GitBranchInfo>();

        var list = new List<GitBranchInfo>();
        foreach (var raw in res.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = raw.TrimEnd('\r').Split('\t');
            if (cols.Length < 5) continue;
            var name = cols[1].Trim();
            if (name.EndsWith("/HEAD", StringComparison.Ordinal)) continue;
            list.Add(new GitBranchInfo(
                Name: name,
                IsCurrent: cols[0].Trim() == "*",
                IsRemote: cols[2].StartsWith("refs/remotes/", StringComparison.Ordinal),
                Upstream: cols[3].Trim(),
                ShortSha: cols[4].Trim()));
        }
        return list.OrderByDescending(b => b.IsCurrent).ThenBy(b => b.IsRemote).ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static List<GitCommitNode> ParseRawLog(string rawOutput)
    {
        var list = new List<GitCommitNode>();
        foreach (var rec in rawOutput.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = rec.Trim('\r', '\n');
            if (string.IsNullOrEmpty(trimmed)) continue;
            var parts = trimmed.Split('\x1f');
            if (parts.Length < 7) continue;

            var hash = parts[0].Trim();
            if (hash.Length < 4) continue;
            var parents = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            DateTime.TryParse(parts[4].Trim(), out var dt);

            list.Add(new GitCommitNode(
                Hash: hash,
                ShortHash: hash.Length > 7 ? hash[..7] : hash,
                Parents: parents,
                AuthorName: parts[2].Trim(),
                AuthorEmail: parts[3].Trim(),
                AuthoredUtc: dt.ToUniversalTime(),
                Subject: parts[6].Trim(),
                Refs: ParseRefs(parts[5])));
        }
        return list;
    }

    /// <summary>
    /// Deterministic DAG lane allocator for vertical commit rendering.
    /// Produces clean lane assignments and outgoing links for branch forks & merges.
    /// Invariant: each slot in <c>activeLanes</c> holds the commit SHA expected next in that
    /// vertical column, or <c>null</c> when the column is free for reuse.
    /// </summary>
    public static List<GitCommitNode> AssignLanes(IReadOnlyList<GitCommitNode> orderedCommits, bool chronological = false)
    {
        var result = new List<GitCommitNode>(orderedCommits.Count);
        var activeLanes = new List<string?>(); // hash expected next in each lane

        // For chronological (oldest-first), connect child -> parent in reverse using a child map
        Dictionary<string, List<string>>? childrenMap = null;
        if (chronological)
        {
            childrenMap = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var c in orderedCommits)
            {
                foreach (var p in c.Parents)
                {
                    if (!childrenMap.TryGetValue(p, out var kids))
                    {
                        kids = new List<string>();
                        childrenMap[p] = kids;
                    }
                    kids.Add(c.Hash);
                }
            }
        }

        int globalMaxLanes = 1;
        foreach (var commit in orderedCommits)
        {
            var incoming = new List<int>();
            for (int i = 0; i < activeLanes.Count; i++)
                if (activeLanes[i] is not null) incoming.Add(i);

            int lane = activeLanes.FindIndex(h => string.Equals(h, commit.Hash, StringComparison.Ordinal));
            if (lane < 0)
            {
                lane = activeLanes.FindIndex(h => h is null);
                if (lane < 0)
                {
                    lane = activeLanes.Count;
                    activeLanes.Add(commit.Hash);
                }
                else
                {
                    activeLanes[lane] = commit.Hash;
                }
            }

            // Clear any duplicate lanes pointing to this same commit (branch convergence)
            for (int i = 0; i < activeLanes.Count; i++)
            {
                if (i != lane && string.Equals(activeLanes[i], commit.Hash, StringComparison.Ordinal))
                    activeLanes[i] = null;
            }

            var nextTargets = chronological
                ? (childrenMap!.TryGetValue(commit.Hash, out var kids) ? (IReadOnlyList<string>)kids : Array.Empty<string>())
                : commit.Parents;

            var links = new List<GitCommitLaneLink>();
            if (nextTargets.Count == 0)
            {
                activeLanes[lane] = null;
            }
            else
            {
                // First target continues straight down the same lane unless already tracked
                var first = nextTargets[0];
                int existingFirst = activeLanes.FindIndex(h => string.Equals(h, first, StringComparison.Ordinal));
                if (existingFirst >= 0 && existingFirst != lane)
                {
                    activeLanes[lane] = null;
                    links.Add(new GitCommitLaneLink(lane, existingFirst, lane % 6, first));
                }
                else
                {
                    activeLanes[lane] = first;
                    links.Add(new GitCommitLaneLink(lane, lane, lane % 6, first));
                }

                // Additional targets (merges or branch forks) route to existing or free lanes
                for (int t = 1; t < nextTargets.Count; t++)
                {
                    var target = nextTargets[t];
                    int targetLane = activeLanes.FindIndex(h => string.Equals(h, target, StringComparison.Ordinal));
                    if (targetLane < 0)
                    {
                        targetLane = activeLanes.FindIndex(h => h is null);
                        if (targetLane < 0)
                        {
                            targetLane = activeLanes.Count;
                            activeLanes.Add(target);
                        }
                        else
                        {
                            activeLanes[targetLane] = target;
                        }
                    }
                    links.Add(new GitCommitLaneLink(lane, targetLane, targetLane % 6, target));
                }
            }

            // Trim trailing empty slots
            while (activeLanes.Count > 0 && activeLanes[^1] is null)
                activeLanes.RemoveAt(activeLanes.Count - 1);

            globalMaxLanes = Math.Max(globalMaxLanes, Math.Max(lane + 1, activeLanes.Count));
            result.Add(commit with
            {
                LaneIndex = lane,
                ColorIndex = lane % 6,
                MaxActiveLanes = Math.Min(8, Math.Max(1, Math.Max(lane + 1, activeLanes.Count))),
                IncomingLanes = incoming,
                OutgoingLinks = links
            });
        }

        return result;
    }

    public static IReadOnlyList<GitRefBadge> ParseRefs(string? rawDecorations)
    {
        if (string.IsNullOrWhiteSpace(rawDecorations))
            return Array.Empty<GitRefBadge>();

        var badges = new List<GitRefBadge>();
        foreach (var raw in rawDecorations.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.StartsWith("HEAD -> ", StringComparison.Ordinal))
            {
                var name = StripPrefix(raw["HEAD -> ".Length..].Trim(), "refs/heads/");
                badges.Add(new GitRefBadge(name, GitRefKind.Head));
            }
            else if (raw == "HEAD")
            {
                badges.Add(new GitRefBadge("HEAD (detached)", GitRefKind.Head));
            }
            else if (raw.StartsWith("tag: ", StringComparison.Ordinal))
            {
                var name = StripPrefix(raw["tag: ".Length..].Trim(), "refs/tags/");
                badges.Add(new GitRefBadge(name, GitRefKind.Tag));
            }
            else if (raw.StartsWith("refs/remotes/", StringComparison.Ordinal))
            {
                var name = raw["refs/remotes/".Length..];
                if (!name.EndsWith("/HEAD", StringComparison.Ordinal))
                    badges.Add(new GitRefBadge(name, GitRefKind.RemoteBranch));
            }
            else if (raw.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                badges.Add(new GitRefBadge(raw["refs/heads/".Length..], GitRefKind.LocalBranch));
            }
            else if (raw.StartsWith("origin/", StringComparison.OrdinalIgnoreCase) ||
                     raw.StartsWith("upstream/", StringComparison.OrdinalIgnoreCase))
            {
                if (!raw.EndsWith("/HEAD", StringComparison.Ordinal))
                    badges.Add(new GitRefBadge(raw, GitRefKind.RemoteBranch));
            }
            else
            {
                badges.Add(new GitRefBadge(raw, GitRefKind.LocalBranch));
            }
        }
        return badges;
    }

    private static string StripPrefix(string s, string prefix)
        => s.StartsWith(prefix, StringComparison.Ordinal) ? s[prefix.Length..] : s;

    [GeneratedRegex(@"^[0-9a-fA-F]{4,40}$", RegexOptions.Compiled)]
    private static partial Regex ShaRegex();
}
