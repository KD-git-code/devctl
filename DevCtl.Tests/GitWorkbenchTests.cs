using DevCtl.Core.Models;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Git;
using Xunit;

namespace DevCtl.Tests;

public sealed class GitWorkbenchTests
{
    [Fact]
    public void GitGraphService_AssignsLanesForForkAndMergeInBothOrders()
    {
        // Simulated DAG:
        // c3 (merge of c2 + c1b) -> c2 (parent c1) & c1b (parent c1) -> c1 (root)
        const string fs = "\u001f";
        const string rs = "\u001e";
        var raw = string.Join(rs, new[]
        {
            $"aaaa333{fs}bbbb222 cccc111{fs}Krishneal{fs}k@example.com{fs}2026-12-28T10:00:00Z{fs}HEAD -> main, origin/main{fs}Merge feature",
            $"bbbb222{fs}dddd000{fs}Krishneal{fs}k@example.com{fs}2026-12-28T09:00:00Z{fs}{fs}Main work",
            $"cccc111{fs}dddd000{fs}Krishneal{fs}k@example.com{fs}2026-12-28T08:30:00Z{fs}feat/ui, tag: v0.6.0{fs}Feature work",
            $"dddd000{fs}{fs}Krishneal{fs}k@example.com{fs}2026-12-28T08:00:00Z{fs}{fs}Initial commit"
        });

        var parsed = GitGraphService.ParseRawLog(raw);
        Assert.Equal(4, parsed.Count);
        Assert.True(parsed[0].IsHead);
        Assert.True(parsed[0].IsMerge);
        Assert.Contains(parsed[2].Refs, r => r.Kind == GitRefKind.LocalBranch && r.Name == "feat/ui");
        Assert.Contains(parsed[2].Refs, r => r.Kind == GitRefKind.Tag && r.Name == "v0.6.0");

        // Default Newest-at-top lane assignment
        var newestFirst = GitGraphService.AssignLanes(parsed, chronological: false);
        Assert.Equal("aaaa333", newestFirst[0].Hash);
        Assert.Equal(2, newestFirst[0].OutgoingLinks!.Count); // merge connects to 2 lanes
        Assert.NotEqual(newestFirst[1].LaneIndex, newestFirst[2].LaneIndex); // parallel branches occupy distinct lanes

        // Chronological (Oldest-at-top) lane assignment
        var rev = parsed.AsEnumerable().Reverse().ToList();
        var oldestFirst = GitGraphService.AssignLanes(rev, chronological: true);
        Assert.Equal("dddd000", oldestFirst[0].Hash);
        Assert.Equal(2, oldestFirst[0].OutgoingLinks!.Count); // root forks to 2 children
    }

    [Fact]
    public void AnsiParser_ParsesColorsAndRedactsSecretsFromDeltaOutput()
    {
        var raw = "\x1B[1;32m+  12 │ const token = \"ghp_1234567890abcdef1234567890abcdef1234\";\x1B[0m\n" +
                  "\x1B[38;2;210;134;92m@@ -1,2 +1,3 @@\x1B[0m";

        var lines = AnsiParser.ParseRedacted(raw);
        Assert.Equal(2, lines.Count);
        Assert.DoesNotContain("ghp_1234567890", lines[0].RawText);
        Assert.Contains("[REDACTED]", lines[0].RawText);
        Assert.True(lines[0].Spans[0].Bold);
        Assert.Equal("#68B480", lines[0].Spans[0].ForegroundHex);
        Assert.Equal("#D2865C", lines[1].Spans[0].ForegroundHex);
    }

    [Fact]
    public void GitActionService_ValidatesBranchNamesStrictly()
    {
        Assert.True(GitActionService.IsValidBranchName("main"));
        Assert.True(GitActionService.IsValidBranchName("feat/git-workbench_v1"));
        Assert.False(GitActionService.IsValidBranchName("--orphan"));
        Assert.False(GitActionService.IsValidBranchName("bad..name"));
        Assert.False(GitActionService.IsValidBranchName("bad;calc.exe"));
        Assert.False(GitActionService.IsValidBranchName("branch.lock"));
    }

    [Fact]
    public async Task GitActionService_EndToEndStageCommitAndDiffInTempRepo()
    {
        var temp = Path.Combine(Path.GetTempPath(), "devctl_git_wb_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            await ProcessRunner.RunAsync("git", new[] { "init", "-b", "main" }, temp, 5000);
            await ProcessRunner.RunAsync("git", new[] { "config", "--local", "user.name", "Test User" }, temp, 4000);
            await ProcessRunner.RunAsync("git", new[] { "config", "--local", "user.email", "test@example.com" }, temp, 4000);

            await File.WriteAllTextAsync(Path.Combine(temp, "hello.txt"), "line 1\nline 2\n");

            var actions = new GitActionService();
            var tree = await actions.GetWorkingTreeAsync(temp);
            Assert.Single(tree);
            Assert.True(tree[0].IsUntracked);

            // Stage & commit via stdin (`git commit -F -`), verifying special chars don't break/inject
            var (stOk, _) = await actions.StageFileAsync(temp, "hello.txt");
            Assert.True(stOk);
            var (cmOk, _, _) = await actions.CommitAsync(temp, "Initial commit with \"quotes\" & $(safe)", "Body text");
            Assert.True(cmOk);

            // Reject traversal path on stage
            var (badOk, badMsg) = await actions.StageFileAsync(temp, @"..\..\Windows\win.ini");
            Assert.False(badOk);
            Assert.Contains("Blocked", badMsg);

            // Verify graph & commit diff
            var graph = new GitGraphService();
            var nodes = await graph.LoadGraphAsync(temp);
            Assert.Single(nodes);
            Assert.Contains("$(safe)", nodes[0].Subject);

            var diffSvc = new GitDiffService();
            var (diffLines, _, _) = await diffSvc.GetCommitDiffAsync(temp, nodes[0].Hash, "hello.txt");
            Assert.NotEmpty(diffLines);
            Assert.Contains(diffLines, l => l.RawText.Contains("line 1"));
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                // Git packs read-only objects on Windows; clear attributes before cleanup
                foreach (var f in Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories))
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                try { Directory.Delete(temp, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void GitActionService_ValidatesCloneUrlsAndBlocksUnsafeTransportsAndInjections()
    {
        // Valid HTTPS and SSH .git links
        Assert.True(GitActionService.IsSafeCloneUrl("https://github.com/24f2009374/SE-SEP2026.git"));
        Assert.True(GitActionService.IsSafeCloneUrl("https://github.com/KD-git-code/devctl"));
        Assert.True(GitActionService.IsSafeCloneUrl("git@github.com:24f2009374/SE-SEP2026.git"));
        Assert.True(GitActionService.IsSafeCloneUrl("ssh://git@github.com/KD-git-code/devctl.git"));

        // Blocked dangerous transports, option injection, embedded creds, loopback, shell metachars
        Assert.False(GitActionService.IsSafeCloneUrl("file:///C:/Windows/System32"));
        Assert.False(GitActionService.IsSafeCloneUrl("ext::sh -c calc.exe"));
        Assert.False(GitActionService.IsSafeCloneUrl("--upload-pack=calc.exe"));
        Assert.False(GitActionService.IsSafeCloneUrl("https://user:ghp_secret@github.com/owner/repo.git"));
        Assert.False(GitActionService.IsSafeCloneUrl("http://github.com/owner/repo.git"));
        Assert.False(GitActionService.IsSafeCloneUrl("https://127.0.0.1/owner/repo.git"));
        Assert.False(GitActionService.IsSafeCloneUrl("https://localhost/owner/repo.git"));
        Assert.False(GitActionService.IsSafeCloneUrl("https://github.com/owner/repo.git;calc"));
        Assert.False(GitActionService.IsSafeCloneUrl("https://github.com/owner/../escape.git"));

        // Name extraction & scope auto-inference
        Assert.Equal("SE-SEP2026", GitActionService.ExtractRepoNameFromUrl("https://github.com/team-org/SE-SEP2026.git"));
        Assert.Equal("SE-SEP2026", GitActionService.ExtractRepoNameFromUrl("git@github.com:24f2009374/SE-SEP2026.git"));
        Assert.Equal("devctl", GitActionService.ExtractRepoNameFromUrl("https://github.com/KD-git-code/devctl/"));
        Assert.Null(GitActionService.ExtractRepoNameFromUrl("file:///C:/repo"));

        Assert.Equal("academic", GitActionService.InferScopeFromUrl("https://github.com/24f2009374/project.git"));
        Assert.Equal("academic", GitActionService.InferScopeFromUrl("https://github.com/team/SE-SEP2026.git"));
        Assert.Equal("personal", GitActionService.InferScopeFromUrl("https://github.com/KD-git-code/devctl.git"));
    }

    [Fact]
    public void GitActionService_BuildCloneArgumentsHardensProtocolsPinsGcmAndUsesSeparator()
    {
        var args = GitActionService.BuildCloneArguments(
            "https://github.com/team/SE-SEP2026.git",
            @"C:\Users\Hp\dev\academic\SE-SEP2026",
            scope: "academic",
            branch: "main");

        Assert.Contains("protocol.file.allow=never", args);
        Assert.Contains("protocol.ext.allow=never", args);
        Assert.Contains("credential.https://github.com.username=24f2009374", args);
        Assert.Contains("--branch", args);
        Assert.Contains("main", args);
        var sepIdx = args.ToList().IndexOf("--");
        Assert.True(sepIdx > 0);
        Assert.Equal("https://github.com/team/SE-SEP2026.git", args[sepIdx + 1]);
        Assert.Equal(@"C:\Users\Hp\dev\academic\SE-SEP2026", args[sepIdx + 2]);
    }

    [Fact]
    public async Task GitActionService_CloneAsyncBlocksTraversalNonEmptyDirAndBadUrl()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "devctl_clone_sec_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var actions = new GitActionService();

            var (okBadUrl, _, errBadUrl, _) = await actions.CloneAsync(tempRoot, "ext::calc", "academic", "dotnet");
            Assert.False(okBadUrl);
            Assert.Contains("Blocked", errBadUrl);

            var (okTrav, _, errTrav, _) = await actions.CloneAsync(tempRoot, "https://github.com/team/SE-SEP2026.git", "academic", "dotnet", customFolderName: @"..\escape");
            Assert.False(okTrav);
            Assert.Contains("Invalid target folder", errTrav);

            var (okBadBr, _, errBadBr, _) = await actions.CloneAsync(tempRoot, "https://github.com/team/SE-SEP2026.git", "academic", "dotnet", branch: "--orphan");
            Assert.False(okBadBr);
            Assert.Contains("Rejected invalid branch", errBadBr);

            var existingDir = Path.Combine(tempRoot, "academic", "SE-SEP2026");
            Directory.CreateDirectory(existingDir);
            await File.WriteAllTextAsync(Path.Combine(existingDir, "README.md"), "existing");

            var (okExists, _, errExists, _) = await actions.CloneAsync(tempRoot, "https://github.com/team/SE-SEP2026.git", "academic", "dotnet");
            Assert.False(okExists);
            Assert.Contains("not empty", errExists);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
