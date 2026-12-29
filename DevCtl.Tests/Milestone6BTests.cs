using DevCtl.Core.Models;
using DevCtl.Core.Platform;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Intelligence;
using DevCtl.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DevCtl.Tests;

public sealed class Milestone6BTests
{
    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"devctl_m6b_{tag}_{Guid.NewGuid():N}");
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

    private static ProjectInfo MakeProject(string name, string path, ProjectStack stack) => new(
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
        TrustState: ProjectTrustState.Trusted);

    [Fact]
    public void DependencyGraphService_ParsesMultiEcosystemManifests_AndComputesSharedBlastRadius()
    {
        var root = CreateTempDir("graph");
        try
        {
            // Shared dev\.venv with fake .dist-info METADATA for torch, timm, opencv-python, numpy
            var venvRoot = Path.Combine(root, ".venv");
            var sp = PlatformEnv.GetVenvSitePackagesDir(venvRoot);
            var pyExe = PlatformEnv.GetVenvPythonPath(venvRoot);
            Directory.CreateDirectory(sp);
            Directory.CreateDirectory(Path.GetDirectoryName(pyExe)!);
            File.WriteAllText(pyExe, "");
            File.WriteAllText(Path.Combine(venvRoot, "pyvenv.cfg"), "version = 3.14.0\n");

            void AddDist(string name, string ver, params string[] reqs)
            {
                var d = Path.Combine(sp, $"{name.Replace('-', '_')}-{ver}.dist-info");
                Directory.CreateDirectory(d);
                var lines = new List<string> { "Metadata-Version: 2.1", $"Name: {name}", $"Version: {ver}", $"Summary: {name} library" };
                lines.AddRange(reqs.Select(r => $"Requires-Dist: {r}"));
                File.WriteAllLines(Path.Combine(d, "METADATA"), lines);
            }
            AddDist("torch", "2.10.0", "numpy>=1.26");
            AddDist("timm", "1.0.22", "torch>=2.0");
            AddDist("opencv-python", "4.11.0", "numpy>=1.24");
            AddDist("numpy", "2.2.0");

            // Repo 1: Python ML using src/*.py imports (cv2 + torch + timm)
            var repoPy1 = Path.Combine(root, "python", "genai", "RSNA");
            Directory.CreateDirectory(Path.Combine(repoPy1, "src"));
            File.WriteAllText(Path.Combine(repoPy1, "src", "train.py"), "import torch\nimport timm\nimport cv2\n");

            // Repo 2: Python ML using pyproject.toml (torch + numpy)
            var repoPy2 = Path.Combine(root, "python", "genai", "Looped");
            Directory.CreateDirectory(repoPy2);
            File.WriteAllText(Path.Combine(repoPy2, "pyproject.toml"), """
                [project]
                name = "looped"
                dependencies = ["torch>=2.5", "numpy>=2.0"]
                """);

            // Repo 3: .NET 8 (.csproj)
            var repoNet = Path.Combine(root, "systems", "devctl");
            Directory.CreateDirectory(repoNet);
            File.WriteAllText(Path.Combine(repoNet, "DevCtl.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup>
                    <PackageReference Include="ScottPlot.WPF" Version="5.0.55" />
                    <PackageReference Include="Tomlyn" Version="0.19.0" />
                  </ItemGroup>
                </Project>
                """);

            // Repo 4: Web/Node (package.json)
            var repoWeb = Path.Combine(root, "web", "portfolio");
            Directory.CreateDirectory(repoWeb);
            File.WriteAllText(Path.Combine(repoWeb, "package.json"), """
                {
                  "name": "portfolio",
                  "dependencies": { "next": "^15.1.0", "react": "^19.0.0" }
                }
                """);

            var projects = new[]
            {
                MakeProject("RSNA", repoPy1, ProjectStack.PythonMl),
                MakeProject("Looped", repoPy2, ProjectStack.PythonMl),
                MakeProject("devctl", repoNet, ProjectStack.DotNet),
                MakeProject("portfolio", repoWeb, ProjectStack.WebNode)
            };

            var svc = new DependencyGraphService();
            var snap = svc.BuildGraph(root, projects);

            Assert.Equal(4, snap.RepoCount);
            Assert.Equal(4, snap.TotalDiscoveredPythonPackages);

            // torch is used by both RSNA and Looped -> shared blast radius of 2 repos!
            var torchNode = snap.Nodes.FirstOrDefault(n => n.Id == "pkg:py:torch");
            Assert.NotNull(torchNode);
            Assert.True(torchNode!.IsSharedImpact);
            Assert.Equal(2, torchNode.DependentRepoCount);

            var impact = DependencyGraphService.ComputeImpact(snap, "pkg:py:torch");
            Assert.Equal("MED", impact.BlastSeverity);
            Assert.Contains(impact.ImpactedRepos, r => r.Label == "RSNA");
            Assert.Contains(impact.ImpactedRepos, r => r.Label == "Looped");
            Assert.Contains(impact.DirectDependencies, d => d.Id == "pkg:py:numpy");

            // cv2 import mapped to opencv-python!
            Assert.Contains(snap.Nodes, n => n.Id == "pkg:py:opencv-python");
            // NuGet & npm parsed cleanly!
            Assert.Contains(snap.Nodes, n => n.Id == "pkg:nuget:scottplot.wpf" && n.Version == "5.0.55");
            Assert.Contains(snap.Nodes, n => n.Id == "pkg:npm:next" && n.Version == "15.1.0");
        }
        finally
        {
            SafeCleanup(root);
        }
    }

    [Fact]
    public void DevCtlDb_PersistsAndResetsGraphNodePositions()
    {
        var dir = CreateTempDir("positions");
        try
        {
            var db = new DevCtlDb(Path.Combine(dir, "devctl.db"));
            db.SaveNodePosition("pkg:py:torch", 642.5, 318.2);
            db.SaveNodePosition("repo:rsna", 95.0, 120.0);
            db.SaveNodePosition("pkg:py:torch", 710.0, 290.5); // overwrite

            var loaded = db.LoadNodePositions();
            Assert.Equal(2, loaded.Count);
            Assert.Equal((710.0, 290.5), loaded["pkg:py:torch"]);
            Assert.Equal((95.0, 120.0), loaded["repo:rsna"]);

            int cleared = db.ClearNodePositions();
            Assert.Equal(2, cleared);
            Assert.Empty(db.LoadNodePositions());
        }
        finally
        {
            SafeCleanup(dir);
        }
    }

    [Fact]
    public void OsvAdvisoryService_BuildsPrivacyPreservingBatch_AndParsesCveResponses()
    {
        var nodes = new[]
        {
            new GraphNodeModel("pkg:py:torch", "torch", "PyPI · v2.10.0", GraphNodeKind.Package, GraphEcosystem.Python, 2,
                Version: "2.10.0", PathOrExe: @"C:\Users\Hp\dev\.venv\Scripts\python.exe"),
            new GraphNodeModel("pkg:nuget:tomlyn", "Tomlyn", "NuGet · v0.19.0", GraphNodeKind.Package, GraphEcosystem.DotNet, 2,
                Version: "0.19.0")
        };

        var reqJson = OsvAdvisoryService.BuildBatchRequestJson(nodes);
        Assert.Contains("\"PyPI\"", reqJson);
        Assert.Contains("\"NuGet\"", reqJson);
        Assert.Contains("\"torch\"", reqJson);
        Assert.Contains("\"2.10.0\"", reqJson);
        // Privacy guardrail: NEVER sends local paths, usernames, or repo names!
        Assert.DoesNotContain("Users", reqJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".venv", reqJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Hp", reqJson);

        var fakeResp = """
            {
              "results": [
                {
                  "vulns": [
                    {
                      "id": "GHSA-xxxx-yyyy-zzzz",
                      "summary": "Example PyTorch advisory",
                      "database_specific": { "severity": "HIGH" }
                    }
                  ]
                },
                {}
              ]
            }
            """;

        var parsed = OsvAdvisoryService.ParseBatchResponse(nodes, fakeResp);
        Assert.Single(parsed);
        Assert.True(parsed.ContainsKey("pkg:py:torch"));
        Assert.Equal("GHSA-xxxx-yyyy-zzzz", parsed["pkg:py:torch"][0].Id);
        Assert.Equal("HIGH", parsed["pkg:py:torch"][0].Severity);
    }
}
