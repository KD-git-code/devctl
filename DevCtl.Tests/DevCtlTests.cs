using DevCtl.Core.Models;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Git;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DevCtl.Tests;

public sealed class DevCtlTests
{
    [Fact]
    public void EvaluateIdentity_DetectsPersonalAcademicMismatch()
    {
        var (status, warn) = GitInspector.EvaluateIdentity(
            "https://github.com/KD-git-code/advanced-nids.git",
            "24f2009374",
            "24f2009374@ds.study.iitm.ac.in");

        Assert.Equal(GitIdentityStatus.Mismatch, status);
        Assert.Contains("gsw personal", warn);
    }

    [Fact]
    public void EvaluateIdentity_AllowsMatchingPersonalIdentity()
    {
        var (status, warn) = GitInspector.EvaluateIdentity(
            "https://github.com/KD-git-code/devctl.git",
            "Krishneal Dutta",
            "krishnealdutta20@gmail.com");

        Assert.Equal(GitIdentityStatus.PersonalOk, status);
        Assert.Equal("", warn);
    }

    [Fact]
    public void NormalizeFileUri_DecodesPercentEncodedWindowsPath()
    {
        var norm = AntigravityReader.NormalizeFileUri("file:///c%3A/Users/Hp/dev/python/genai/Advanced%20NIDS");
        var normalizedSep = norm.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var expected = Path.Combine("Users", "Hp", "dev", "python", "genai", "Advanced NIDS");
        Assert.EndsWith(expected, normalizedSep, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AntigravityReader_ReadsTopLevelConversationsFromSqlite()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "devctl_ag_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "conversation_summaries.db");
            using (var con = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                con.Open();
                using var cmd = con.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE conversation_summaries (
                        conversation_id TEXT PRIMARY KEY,
                        title TEXT NOT NULL DEFAULT '',
                        preview TEXT NOT NULL DEFAULT '',
                        step_count INTEGER NOT NULL DEFAULT 0,
                        last_modified_time TEXT NOT NULL,
                        workspace_uris TEXT NOT NULL,
                        status TEXT NOT NULL DEFAULT '',
                        project_id TEXT NOT NULL DEFAULT '',
                        parent_conversation_id TEXT NOT NULL DEFAULT '',
                        not_fully_idle INTEGER NOT NULL DEFAULT 0
                    );
                    INSERT INTO conversation_summaries VALUES
                        ('conv-1', 'RSNA ensemble tuning', 'preview 1', 14, '2026-12-27T10:00:00Z', '["file:///c%3A/Users/Hp/dev/python/genai/RSNA"]', 'IDLE', 'proj-1', '', 0),
                        ('conv-child', 'Subagent', 'child', 3, '2026-12-27T10:05:00Z', '[]', 'IDLE', 'proj-1', 'conv-1', 0);
                    """;
                cmd.ExecuteNonQuery();
            }

            var reader = new AntigravityReader(tempDir, tempDir);
            var convs = reader.ReadAllConversations(topLevelOnly: true);

            Assert.Single(convs);
            Assert.Equal("conv-1", convs[0].ConversationId);
            Assert.Equal("RSNA ensemble tuning", convs[0].Title);
            Assert.EndsWith("RSNA", convs[0].NormalizedWorkspacePath, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void WorkspaceScanner_DiscoversProjectsAndSkipsBuildDirs()
    {
        var root = Path.Combine(Path.GetTempPath(), "devctl_scan_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "systems", "my-app", ".git"));
        Directory.CreateDirectory(Path.Combine(root, "systems", "my-app", "node_modules", "nested-pkg"));
        File.WriteAllText(Path.Combine(root, "systems", "my-app", "node_modules", "nested-pkg", "package.json"), "{}");
        Directory.CreateDirectory(Path.Combine(root, "python", "genai", "ml-exp"));
        File.WriteAllText(Path.Combine(root, "python", "genai", "ml-exp", "AGENTS.md"), "# ML");
        try
        {
            var dirs = WorkspaceScanner.DiscoverProjectDirectories(root);
            Assert.Equal(2, dirs.Count);
            Assert.Contains(dirs, d => d.EndsWith("my-app", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(dirs, d => d.EndsWith("ml-exp", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ProjectScaffolder_CreatesCanonicalLayoutWithAgentsAndPreCommit()
    {
        var root = Path.Combine(Path.GetTempPath(), "devctl_scaff_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var scaff = new ProjectScaffolder();
            var (ok, target, _) = await scaff.CreateProjectAsync(root, "demo-ml", "python-ml", "personal");
            Assert.True(ok);
            Assert.True(File.Exists(Path.Combine(target, "AGENTS.md")));
            Assert.True(File.Exists(Path.Combine(target, ".gitignore")));
            Assert.True(File.Exists(Path.Combine(target, ".pre-commit-config.yaml")));
            Assert.True(Directory.Exists(Path.Combine(target, ".git")));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ThemeCatalog_AllBuiltInThemesHaveValidHexAndUniqueIds()
    {
        Assert.True(ThemeCatalog.BuiltIn.Count >= 6);
        var ids = ThemeCatalog.BuiltIn.Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(ThemeCatalog.BuiltIn.Count, ids.Count);

        foreach (var t in ThemeCatalog.BuiltIn)
        {
            Assert.True(ThemeCatalog.IsValidHex(t.BaseHex), $"Invalid BaseHex in {t.Id}");
            Assert.True(ThemeCatalog.IsValidHex(t.SecondaryHex), $"Invalid SecondaryHex in {t.Id}");
            Assert.True(ThemeCatalog.IsValidHex(t.AccentHex), $"Invalid AccentHex in {t.Id}");
        }
        Assert.Equal(ThemeCatalog.DefaultId, ThemeCatalog.GetOrDefault("non-existent").Id);
    }

    [Fact]
    public void StateStore_SeedsArchivedDefaultsAndPersistsPinsNotesAndThemes()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), "devctl_state_" + Guid.NewGuid().ToString("N"), "state.json");
        try
        {
            var store = new DevCtlStateStore(tempFile);
            var seeded = store.Load();
            Assert.Empty(seeded.ArchivedProjects);

            Assert.True(store.ToggleArchive("demo-retired-repo"));
            Assert.True(store.TogglePin("devctl"));
            store.SetNote("devctl", "Finish v0.2 polish");
            store.SetTheme("midnight-indigo");

            var reloaded = new DevCtlStateStore(tempFile).Load();
            Assert.Contains("demo-retired-repo", reloaded.ArchivedProjects);
            Assert.Contains("devctl", reloaded.PinnedProjects);
            Assert.Equal("Finish v0.2 polish", reloaded.ProjectNotes["devctl"]);
            Assert.Equal("midnight-indigo", reloaded.ThemeId);
        }
        finally
        {
            var dir = Path.GetDirectoryName(tempFile);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void GitRepoStatus_ConvertsRemotesToCleanGitHubWebUrl()
    {
        var https = new GitRepoStatus(true, RemoteUrl: "https://github.com/KD-git-code/devctl.git");
        var ssh = new GitRepoStatus(true, RemoteUrl: "git@github.com:KD-git-code/devctl.git");
        Assert.Equal("https://github.com/KD-git-code/devctl", https.WebRemoteUrl);
        Assert.Equal("https://github.com/KD-git-code/devctl", ssh.WebRemoteUrl);
    }

    [Fact]
    public async Task SystemHealthService_ExcludesArchivedReposFromGitMismatchFails()
    {
        var cfg = DevCtlConfig.CreateDefault();
        var archivedMismatch = new ProjectInfo(
            Name: "verc-test",
            FullPath: @"C:\Users\Hp\dev\python\verc-test",
            Category: "Python",
            Stack: ProjectStack.Research,
            Git: new GitRepoStatus(true, "main", "abc1234", IdentityStatus: GitIdentityStatus.Mismatch, IdentityWarning: "Mismatch"),
            Governance: new ProjectGovernance(true, false, false, false, false, false),
            Conversations: Array.Empty<AntigravityConversation>(),
            LatestMlRun: null,
            IsArchived: true);

        var snap = await new SystemHealthService(cfg).CaptureAsync(new[] { archivedMismatch });
        var gitCheck = snap.Checks.First(c => c.Name.StartsWith("Git Account Consistency", StringComparison.Ordinal));
        Assert.Equal(DoctorSeverity.Pass, gitCheck.Severity);
        Assert.Contains("1 archived", gitCheck.Summary);
    }

    [Fact]
    public void StateStore_PreservesIsolatedObservatoryThemeId()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), "devctl_obs_" + Guid.NewGuid().ToString("N"), "state.json");
        try
        {
            var store = new DevCtlStateStore(tempFile);
            store.SetTheme("kd-observatory");
            Assert.Equal("kd-observatory", new DevCtlStateStore(tempFile).Load().ThemeId);
        }
        finally
        {
            var dir = Path.GetDirectoryName(tempFile);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
