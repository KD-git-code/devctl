using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Intelligence;
using DevCtl.Infrastructure.Meridian;
using DevCtl.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DevCtl.Tests;

public sealed class Milestone6CTests
{
    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"devctl_m6c_{tag}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SafeCleanup(string dir)
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    private static ProjectInfo MakeProject(
        string name,
        string path,
        ProjectStack stack,
        string? primaryClusterId = null,
        string? secondaryClusterId = null) => new(
        Name: name,
        FullPath: path,
        Category: stack == ProjectStack.DotNet ? "Systems" : stack == ProjectStack.WebNode ? "Web" : "Python/ML",
        Stack: stack,
        Git: new GitRepoStatus(true, "main", "abc1234", 0, 0, 0, "", "", "", "", "", GitIdentityStatus.PersonalOk, "", Array.Empty<string>()),
        Governance: new ProjectGovernance(true, true, true, false, false, true),
        Conversations: Array.Empty<AntigravityConversation>(),
        LatestMlRun: null,
        AntigravityProjectId: null,
        IsPinned: false,
        IsArchived: false,
        Note: "",
        LastOpenedUtc: null,
        TrustState: ProjectTrustState.Trusted,
        PrimaryClusterId: primaryClusterId,
        SecondaryClusterId: secondaryClusterId);

    [Fact]
    public void ScopedVenvService_ValidatesRequirementsSyntax_AndRejectsUnsafeFlags()
    {
        const string validText = """
            # pinned deps for ML experiment
            numpy==1.26.4
            pandas>=2.2,<3.0
            pydantic[email]~=2.9.0
            scikit-learn
            """;

        var (ok, entries, errors) = ScopedVenvService.ParseRequirementsText(validText);
        Assert.True(ok);
        Assert.Empty(errors);
        Assert.Equal(4, entries.Count);
        Assert.Equal("numpy==1.26.4", entries[0].ToPep508Spec());
        Assert.Equal("pandas>=2.2,<3.0", entries[1].ToPep508Spec());
        Assert.Equal("scikit-learn", entries[3].ToPep508Spec());

        // Bare version normalization from UI row input
        Assert.Equal("torch==2.6.0", new ScopedVenvPackageEntry("torch", "2.6.0").ToPep508Spec());
        Assert.Equal("timm>=1.0", new ScopedVenvPackageEntry("timm", ">=1.0").ToPep508Spec());

        // Rejects pip flags, editable installs, and shell injection payloads
        const string badText = """
            numpy==2.0.0
            --extra-index-url https://evil.example/simple
            torch; calc.exe
            -e git+https://github.com/foo/bar.git
            """;

        var (badOk, _, badErrors) = ScopedVenvService.ParseRequirementsText(badText);
        Assert.False(badOk);
        Assert.True(badErrors.Count >= 3);
    }

    [Fact]
    public void ScopedVenvService_EnforcesAbiCompatibility_ForGlobalPoolInheritance()
    {
        Assert.Equal("3.14", ScopedVenvService.ExtractMinorVersion("3.14.2"));
        Assert.Equal("3.11", ScopedVenvService.ExtractMinorVersion("Python 3.11.9"));

        Assert.True(ScopedVenvService.IsAbiCompatibleWithGlobalPool("3.14", "3.14.0"));
        Assert.True(ScopedVenvService.IsAbiCompatibleWithGlobalPool("3.14.1", "3.14.0"));
        Assert.False(ScopedVenvService.IsAbiCompatibleWithGlobalPool("3.11", "3.14.0"));
        Assert.False(ScopedVenvService.IsAbiCompatibleWithGlobalPool("3.12.7", "3.14.0"));
        Assert.False(ScopedVenvService.IsAbiCompatibleWithGlobalPool("3.11", null));
    }

    [Fact]
    public void GswService_ResolvesDeterministicAcademicAndPersonalFallback()
    {
        Assert.True(GswService.IsAcademicRepoPath(@"C:\Users\Hp\dev\academic\SE-SEP2026"));
        Assert.True(GswService.IsAcademicRepoPath(@"C:/Users/Hp/dev/academic/coursework"));
        Assert.False(GswService.IsAcademicRepoPath(@"C:\Users\Hp\dev\python\genai\RSNA"));
        Assert.False(GswService.IsAcademicRepoPath(@"C:\Users\Hp\dev\web\portfolio"));

        var svc = new GswService();
        var academicProfile = svc.ResolveExpectedProfileForRepo(@"C:\Users\Hp\dev\academic\SE-SEP2026", "https://github.com/23f3004443/SE-SEP2026-Team-096.git");
        var personalProfile = svc.ResolveExpectedProfileForRepo(@"C:\Users\Hp\dev\python\genai\RSNA", "https://github.com/KD-git-code/RSNA.git");

        Assert.Equal("academic", academicProfile.Id);
        Assert.Equal("personal", personalProfile.Id);
    }

    [Fact]
    public void GitActionService_IdentifiesTransientGitLockErrorsOnly()
    {
        Assert.True(GitActionService.IsTransientLockError(
            "fatal: Unable to create 'C:/Users/Hp/dev/systems/task-dash/.git/index.lock': File exists."));
        Assert.True(GitActionService.IsTransientLockError(
            "error: could not lock config file .git/config: File exists (config.lock)"));
        Assert.True(GitActionService.IsTransientLockError(
            "fatal: Unable to create '.git/HEAD.lock': File exists."));

        Assert.False(GitActionService.IsTransientLockError("nothing to commit, working tree clean"));
        Assert.False(GitActionService.IsTransientLockError("fatal: Authentication failed for 'https://github.com/...'"));
    }

    [Fact]
    public async Task DevCtlDb_SupportsCustomClustersCrud_AndConcurrentPooledWrites()
    {
        var dir = CreateTempDir("db");
        try
        {
            var db = new DevCtlDb(Path.Combine(dir, "devctl.db"));

            // Built-in defaults seeded automatically
            var initial = db.GetClusters();
            Assert.True(initial.Count >= 5);
            Assert.Contains(initial, c => c.Id == "python-ml" && c.IsBuiltIn);

            // Add custom cluster + customize color
            var (upOk, _, created) = db.UpsertCluster("Rust", "#B07CC6", "systems");
            Assert.True(upOk);
            Assert.NotNull(created);
            var afterAdd = db.GetClusters();
            Assert.Contains(afterAdd, c => c.Id == "rust" && c.ColorHex == "#B07CC6");

            // Project Primary + Secondary cluster persistence (and dedup when secondary == primary)
            var repoPath = Path.Combine(dir, "my-rust-app");
            db.SetProjectClusters("my-rust-app", repoPath, "rust", "systems");
            var meta = db.GetAllProjectMeta();
            Assert.True(meta.TryGetValue("my-rust-app", out var entry));
            Assert.Equal("rust", entry.PrimaryClusterId);
            Assert.Equal("systems", entry.SecondaryClusterId);

            // Cannot delete built-in cluster, CAN delete custom cluster
            Assert.False(db.DeleteCluster("python-ml").Ok);
            Assert.True(db.DeleteCluster("rust").Ok);
            Assert.DoesNotContain(db.GetClusters(), c => c.Id == "rust");

            // Concurrency stress test: 12 simultaneous writers must all succeed with zero SQLITE_BUSY exceptions
            var tasks = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
            {
                db.LogAudit($"test.cmd.{i}", "Test", $"repo-{i}", CommandRiskLevel.ReadOnly, "", "Succeeded", 0, 0.1, $"ok {i}");
                db.SaveNodePosition($"node:{i}", i * 10, i * 20, "default");
            })).ToArray();

            await Task.WhenAll(tasks);

            var audits = db.ReadAuditLog(50);
            Assert.Equal(12, audits.Count);
            var positions = db.LoadNodePositions("default");
            Assert.Equal(12, positions.Count);
        }
        finally
        {
            SafeCleanup(dir);
        }
    }

    [Fact]
    public void DependencyGraphService_GroupsCustomClustersIntoSpacedBands()
    {
        var root = CreateTempDir("bands");
        try
        {
            var pyDir = Path.Combine(root, "python", "genai", "RSNA");
            var netDir = Path.Combine(root, "systems", "devctl");
            var rustDir = Path.Combine(root, "systems", "fast-indexer");
            Directory.CreateDirectory(pyDir);
            Directory.CreateDirectory(netDir);
            Directory.CreateDirectory(rustDir);

            var clusters = ClusterCatalog.BuiltInDefaults().Concat(new[]
            {
                new ProjectClusterDefinition("rust", "Rust", "#B07CC6", "systems", IsBuiltIn: false, SortOrder: 10)
            }).ToList();

            var projects = new[]
            {
                MakeProject("RSNA", pyDir, ProjectStack.PythonMl, primaryClusterId: "python-ml", secondaryClusterId: "research"),
                MakeProject("devctl", netDir, ProjectStack.DotNet, primaryClusterId: "dotnet"),
                MakeProject("fast-indexer", rustDir, ProjectStack.Systems, primaryClusterId: "rust")
            };

            var svc = new DependencyGraphService();
            var snap = svc.BuildGraph(root, projects, pyEnvService: null, clusters: clusters);

            Assert.NotNull(snap.ClusterBands);
            Assert.Equal(3, snap.ClusterBands!.Count);

            // Verify positive inter-cluster vertical gaps between consecutive bands
            for (int i = 0; i < snap.ClusterBands.Count - 1; i++)
                Assert.True(snap.ClusterBands[i + 1].MinY > snap.ClusterBands[i].MaxY + 25,
                    $"Expected clear gap between band '{snap.ClusterBands[i].ClusterName}' and '{snap.ClusterBands[i + 1].ClusterName}'.");

            var rustNode = snap.Nodes.Single(n => n.Label == "fast-indexer");
            Assert.Equal("rust", rustNode.PrimaryClusterId);
            Assert.Equal("#B07CC6", rustNode.ClusterColorHex);

            var rsnaNode = snap.Nodes.Single(n => n.Label == "RSNA");
            Assert.Equal("python-ml", rsnaNode.PrimaryClusterId);
            Assert.Equal("research", rsnaNode.SecondaryClusterId);
        }
        finally
        {
            SafeCleanup(root);
        }
    }

    [Fact]
    public void ClusterCatalog_PickUniqueRandomColor_AvoidsUsedColors_AndValidatesHex()
    {
        var used = ClusterCatalog.CuratedPalette.Take(ClusterCatalog.CuratedPalette.Count - 1).ToList();
        var lastUnused = ClusterCatalog.CuratedPalette[^1];

        var picked = ClusterCatalog.PickUniqueRandomColor(used);
        Assert.Equal(lastUnused, picked);

        Assert.True(ClusterCatalog.IsValidHexColor("#59AFA7"));
        Assert.False(ClusterCatalog.IsValidHexColor("59AFA7"));
        Assert.False(ClusterCatalog.IsValidHexColor("#GGGGGG"));
        Assert.Equal("net-10", ClusterCatalog.NormalizeId(".NET 10"));
    }

    [Fact]
    public void CodeMetricsService_CountsCodeLinesAndSkipsGeneratedDirsAndComments()
    {
        var dir = CreateTempDir("loc");
        try
        {
            var repo = Path.Combine(dir, "sample-repo");
            Directory.CreateDirectory(Path.Combine(repo, "src"));
            Directory.CreateDirectory(Path.Combine(repo, "bin"));
            Directory.CreateDirectory(Path.Combine(repo, "node_modules"));

            // 3 real Python code lines (comments + blanks excluded)
            File.WriteAllText(Path.Combine(repo, "src", "app.py"), """
                # comment line
                import os

                def run():
                    return os.getcwd()
                """);
            // 2 real C# code lines
            File.WriteAllText(Path.Combine(repo, "src", "Main.cs"), "// header\nusing System;\nConsole.WriteLine();\n");
            // Ignored build/vendor directories
            File.WriteAllText(Path.Combine(repo, "bin", "Generated.cs"), "a\nb\nc\nd\n");
            File.WriteAllText(Path.Combine(repo, "node_modules", "pkg.js"), "x\ny\nz\n");

            var proj = MakeProject("sample-repo", repo, ProjectStack.PythonMl);
            var report = CodeMetricsService.ScanWorkspace(new[] { proj });

            Assert.Equal(2, report.TotalFiles);
            Assert.Equal(5, report.TotalCodeLines);
            Assert.Contains(report.TopLanguages, l => l.Language == "Python" && l.CodeLines == 3);
            Assert.Contains(report.TopLanguages, l => l.Language == "C#" && l.CodeLines == 2);
        }
        finally
        {
            SafeCleanup(dir);
        }
    }

    [Fact]
    public void DependencyGraphService_BlocksXxeDtdInUntrustedCsproj()
    {
        var dir = CreateTempDir("xxe");
        try
        {
            File.WriteAllText(Path.Combine(dir, "Evil.csproj"), """
                <?xml version="1.0"?>
                <!DOCTYPE lolz [
                  <!ENTITY lol "lol">
                ]>
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup>
                    <PackageReference Include="&lol;" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """);

            var pkgs = DependencyGraphService.ExtractDotNetPackages(dir);
            Assert.Empty(pkgs);
        }
        finally
        {
            SafeCleanup(dir);
        }
    }

    [Fact]
    public void OsvAdvisoryService_UrlEncodesAdvisoryIdsSafely()
    {
        var node = new GraphNodeModel("pkg:py:demo", "demo", "PyPI", GraphNodeKind.Package, GraphEcosystem.Python, 2, "1.0.0");
        const string json = """{"results":[{"vulns":[{"id":"GHSA-1234/../../evil?x=1","summary":"test"}]}]}""";
        var parsed = OsvAdvisoryService.ParseBatchResponse(new[] { node }, json);

        Assert.Single(parsed);
        var url = parsed["pkg:py:demo"][0].Url;
        Assert.StartsWith("https://osv.dev/vulnerability/", url);
        Assert.DoesNotContain("../", url);
        Assert.DoesNotContain("?x=1", url);
    }
}
