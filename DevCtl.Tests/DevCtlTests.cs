using DevCtl.Core.Models;
using DevCtl.Infrastructure;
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
        Assert.EndsWith(@"Users\Hp\dev\python\genai\Advanced NIDS", norm, StringComparison.OrdinalIgnoreCase);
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
}
