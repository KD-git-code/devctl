using DevCtl.Core.Models;
using DevCtl.Infrastructure.Intelligence;
using Xunit;

namespace DevCtl.Tests;

public sealed class Phase2RepoVisualizerTests
{
    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"devctl_p2_{tag}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SafeCleanup(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    private static void WriteText(string root, string relPath, string content)
    {
        var full = Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar));
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(full, content);
    }

    [Fact]
    public async Task BuildSnapshotAsync_MultiLanguageRepo_ClassifiesCountsLocAndSkipsIgnoredDirs()
    {
        var root = CreateTempDir("scan");
        try
        {
            // Python source + test
            WriteText(root, "src/__init__.py", "");
            WriteText(root, "src/model.py", "class Net:\n    pass\n");
            WriteText(root, "tests/test_model.py", "from src.model import Net\n\ndef test_net():\n    assert Net() is not None\n");

            // C# + XAML + .csproj + config
            WriteText(root, "App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
            WriteText(root, "App/MainView.xaml", "<UserControl />");
            WriteText(root, "App/MainView.xaml.cs", "namespace Demo.App;\npublic partial class MainView {}\n");

            // JS/TS
            WriteText(root, "web/utils.ts", "export const add = (a: number, b: number) => a + b;\n");
            WriteText(root, "web/app.tsx", "import { add } from './utils';\nexport const x = add(1, 2);\n");

            // Config
            WriteText(root, ".mlbridge.toml", "[project]\nname = \"demo\"\n");
            WriteText(root, "pyproject.toml", "[project]\nname = \"demo\"\n");

            // Ignored directories that must NEVER appear in the snapshot
            WriteText(root, "node_modules/pkg/index.js", "module.exports = {};\n");
            WriteText(root, ".venv/Lib/site-packages/foo.py", "x = 1\n");
            WriteText(root, "bin/Debug/out.cs", "// build artifact\n");
            WriteText(root, "obj/temp.json", "{}");

            var svc = new RepoVisualizerService();
            var snap = await svc.BuildSnapshotAsync("demo-repo", root, "Systems", "#74A1C8");

            Assert.Equal("demo-repo", snap.RepoName);
            Assert.False(snap.Truncated);
            Assert.True(snap.TotalFiles >= 10);
            Assert.True(snap.TotalFolders >= 4);
            Assert.True(snap.TotalLoc > 0);

            // Ignored directories skipped
            Assert.DoesNotContain(snap.Nodes, n => n.RelativePath.Contains("node_modules", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(snap.Nodes, n => n.RelativePath.Contains(".venv", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(snap.Nodes, n => n.RelativePath.StartsWith("bin", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(snap.Nodes, n => n.RelativePath.StartsWith("obj", StringComparison.OrdinalIgnoreCase));

            // Badges & flags
            var modelPy = snap.Nodes.Single(n => n.RelativePath == "src/model.py");
            Assert.Equal("PY", modelPy.BadgeText);
            Assert.Equal("Python", modelPy.Language);
            Assert.Equal(3, modelPy.LineCount);
            Assert.False(modelPy.IsTestFile);
            Assert.False(modelPy.IsConfigFile);

            var testPy = snap.Nodes.Single(n => n.RelativePath == "tests/test_model.py");
            Assert.True(testPy.IsTestFile);

            var xaml = snap.Nodes.Single(n => n.RelativePath == "App/MainView.xaml");
            Assert.Equal("XAML", xaml.BadgeText);

            var cs = snap.Nodes.Single(n => n.RelativePath == "App/MainView.xaml.cs");
            Assert.Equal("C#", cs.BadgeText);
            Assert.Equal("Demo.App", cs.ScopeTag);

            var tsx = snap.Nodes.Single(n => n.RelativePath == "web/app.tsx");
            Assert.Equal("TS", tsx.BadgeText);

            var mlbridge = snap.Nodes.Single(n => n.RelativePath == ".mlbridge.toml");
            Assert.Equal("TOML", mlbridge.BadgeText);
            Assert.True(mlbridge.IsConfigFile);
        }
        finally
        {
            SafeCleanup(root);
        }
    }

    [Fact]
    public async Task BuildSnapshotAsync_DeeperHeuristics_ExtractsImportsTestsCodeBehindConfigAndBlocksXxe()
    {
        var root = CreateTempDir("heuristics");
        try
        {
            // Python import + TestTarget
            WriteText(root, "src/model.py", "class Net:\n    pass\n");
            WriteText(root, "src/train.py", "from src.model import Net\n");
            WriteText(root, "tests/test_model.py", "from src.model import Net\n");

            // C# + TestTarget + XAML code-behind
            WriteText(root, "Core/Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
            WriteText(root, "Core/Widget.cs", "namespace Demo.Core;\npublic class Widget {}\n");
            WriteText(root, "App/App.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
                "  <ItemGroup><ProjectReference Include=\"..\\Core\\Core.csproj\" /></ItemGroup>\n" +
                "</Project>");
            WriteText(root, "App/MainWindow.xaml", "<Window />");
            WriteText(root, "App/MainWindow.xaml.cs", "namespace Demo.App;\npublic partial class MainWindow {}\n");
            WriteText(root, "Tests/WidgetTests.cs", "using Demo.Core;\nnamespace Demo.Tests;\npublic class WidgetTests { Widget w = new(); }\n");

            // Malicious DTD / XXE payload in a .csproj must NOT crash or resolve entities
            WriteText(root, "Evil/Evil.csproj",
                "<?xml version=\"1.0\"?>\n" +
                "<!DOCTYPE foo [ <!ENTITY xxe SYSTEM \"file:///etc/passwd\"> ]>\n" +
                "<Project><PropertyGroup><Note>&xxe;</Note></PropertyGroup></Project>");

            // JS/TS relative import
            WriteText(root, "web/helper.ts", "export const hi = () => 'hi';\n");
            WriteText(root, "web/index.tsx", "import { hi } from './helper';\nexport default hi;\n");

            // Config bindings
            WriteText(root, ".mlbridge.toml", "[sync]\n");
            WriteText(root, "notebooks/explore.ipynb", "{}");

            var svc = new RepoVisualizerService();
            var snap = await svc.BuildSnapshotAsync("heuristic-repo", root);

            // Python import & test target
            Assert.Contains(snap.HeuristicEdges, e =>
                e.SourceId == "file:src/train.py" &&
                e.TargetId == "file:src/model.py" &&
                e.Kind == RepoEdgeKind.ImportDependency);

            Assert.Contains(snap.HeuristicEdges, e =>
                e.SourceId == "file:tests/test_model.py" &&
                e.TargetId == "file:src/model.py" &&
                e.Kind == RepoEdgeKind.TestTarget);

            // C# .csproj ProjectReference
            Assert.Contains(snap.HeuristicEdges, e =>
                e.SourceId == "file:App/App.csproj" &&
                e.TargetId == "file:Core/Core.csproj" &&
                e.Kind == RepoEdgeKind.ConfigReference &&
                e.Label == "ProjectReference");

            // XAML code-behind
            Assert.Contains(snap.HeuristicEdges, e =>
                e.SourceId == "file:App/MainWindow.xaml" &&
                e.TargetId == "file:App/MainWindow.xaml.cs" &&
                e.Kind == RepoEdgeKind.ConfigReference &&
                e.Label == "code-behind");

            // C# TestTarget detection
            Assert.Contains(snap.HeuristicEdges, e =>
                e.SourceId.Equals("file:Tests/WidgetTests.cs", StringComparison.OrdinalIgnoreCase) &&
                e.TargetId.Equals("file:Core/Widget.cs", StringComparison.OrdinalIgnoreCase) &&
                e.Kind == RepoEdgeKind.TestTarget);

            // JS/TS relative import resolution
            Assert.Contains(snap.HeuristicEdges, e =>
                e.SourceId == "file:web/index.tsx" &&
                e.TargetId == "file:web/helper.ts" &&
                e.Kind == RepoEdgeKind.ImportDependency);

            // .mlbridge.toml config bindings
            Assert.Contains(snap.HeuristicEdges, e =>
                e.SourceId == "file:.mlbridge.toml" &&
                e.TargetId == "dir:src" &&
                e.Kind == RepoEdgeKind.ConfigReference);
            Assert.Contains(snap.HeuristicEdges, e =>
                e.SourceId == "file:.mlbridge.toml" &&
                e.TargetId == "dir:notebooks" &&
                e.Kind == RepoEdgeKind.ConfigReference);
        }
        finally
        {
            SafeCleanup(root);
        }
    }

    [Fact]
    public async Task ComputeRadialLayout_RespectsExpandCollapseNoCollisionAndFilterAncestors()
    {
        var root = CreateTempDir("layout");
        try
        {
            WriteText(root, "src/core/engine.py", "def run():\n    return 1\n");
            WriteText(root, "src/core/utils.py", "def util():\n    return 2\n");
            WriteText(root, "tests/test_engine.py", "from src.core.engine import run\n");
            WriteText(root, "config/settings.json", "{}\n");

            var svc = new RepoVisualizerService();
            var snap = await svc.BuildSnapshotAsync("layout-repo", root);

            // Collapsed root -> only repo-root at (0, 0)
            var collapsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var collapsedLayout = RepoVisualizerService.ComputeRadialLayout(snap, collapsed);
            Assert.Single(collapsedLayout);
            Assert.Equal(0, collapsedLayout[RepoVisualizerService.RootNodeId].X);
            Assert.Equal(0, collapsedLayout[RepoVisualizerService.RootNodeId].Y);

            // Expand root only -> grandchildren hidden
            var rootOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RepoVisualizerService.RootNodeId };
            var rootOnlyLayout = RepoVisualizerService.ComputeRadialLayout(snap, rootOnly);
            Assert.True(rootOnlyLayout.ContainsKey("dir:src"));
            Assert.False(rootOnlyLayout.ContainsKey("file:src/core/engine.py"));

            // Expand all folders -> grandchildren visible with distinct coordinates
            var allExpanded = new HashSet<string>(
                snap.Nodes.Where(n => n.Kind != RepoNodeKind.File).Select(n => n.Id),
                StringComparer.OrdinalIgnoreCase);
            var fullLayout = RepoVisualizerService.ComputeRadialLayout(snap, allExpanded);

            Assert.True(fullLayout.ContainsKey("file:src/core/engine.py"));
            Assert.True(fullLayout.ContainsKey("file:src/core/utils.py"));
            Assert.Equal(0, fullLayout[RepoVisualizerService.RootNodeId].X);
            Assert.Equal(0, fullLayout[RepoVisualizerService.RootNodeId].Y);

            var points = fullLayout.Values.ToList();
            for (int i = 0; i < points.Count; i++)
            {
                for (int j = i + 1; j < points.Count; j++)
                {
                    var dx = points[i].X - points[j].X;
                    var dy = points[i].Y - points[j].Y;
                    var dist = Math.Sqrt(dx * dx + dy * dy);
                    Assert.True(dist > 1.0, $"Nodes overlapped at index {i} and {j} (dist={dist}).");
                }
            }

            // TESTS filter preserves parent folder chain
            var testsLayout = RepoVisualizerService.ComputeRadialLayout(snap, allExpanded, "TESTS");
            Assert.True(testsLayout.ContainsKey(RepoVisualizerService.RootNodeId));
            Assert.True(testsLayout.ContainsKey("dir:tests"));
            Assert.True(testsLayout.ContainsKey("file:tests/test_engine.py"));
            Assert.False(testsLayout.ContainsKey("file:config/settings.json"));

            // CONFIG filter preserves parent folder chain
            var configLayout = RepoVisualizerService.ComputeRadialLayout(snap, allExpanded, "CONFIG");
            Assert.True(configLayout.ContainsKey(RepoVisualizerService.RootNodeId));
            Assert.True(configLayout.ContainsKey("dir:config"));
            Assert.True(configLayout.ContainsKey("file:config/settings.json"));
            Assert.False(configLayout.ContainsKey("file:tests/test_engine.py"));

            // Default expanded folders helper always includes root
            var defaultExpanded = RepoVisualizerService.ComputeDefaultExpandedFolders(snap);
            Assert.Contains(RepoVisualizerService.RootNodeId, defaultExpanded);
        }
        finally
        {
            SafeCleanup(root);
        }
    }

    [Fact]
    public async Task ComputeRadialLayout_DisplayOptimizerGuaranteesZeroAabbOverlapOnDenseConstellation()
    {
        var root = CreateTempDir("dense_layout");
        try
        {
            for (int i = 0; i < 16; i++)
                WriteText(root, $"src/module_{i:D2}.py", $"def fn_{i}():\n    return {i}\n");
            for (int i = 0; i < 8; i++)
                WriteText(root, $"tests/test_mod_{i:D2}.py", $"from src.module_{i:D2} import fn_{i}\n");
            WriteText(root, "README.md", "# Dense\n");
            WriteText(root, "pyproject.toml", "[project]\nname = 'dense'\n");

            var svc = new RepoVisualizerService();
            var snap = await svc.BuildSnapshotAsync("dense-repo", root);
            var allExpanded = new HashSet<string>(
                snap.Nodes.Where(n => n.Kind != RepoNodeKind.File).Select(n => n.Id),
                StringComparer.OrdinalIgnoreCase);

            var layout = RepoVisualizerService.ComputeRadialLayout(snap, allExpanded);
            var byId = snap.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
            var entries = layout.ToList();

            Assert.True(entries.Count >= 28);
            for (int i = 0; i < entries.Count; i++)
            {
                var (wA, hA) = RepoVisualizerService.GetNodeFootprint(byId[entries[i].Key].Kind);
                var pA = entries[i].Value;
                for (int j = i + 1; j < entries.Count; j++)
                {
                    var (wB, hB) = RepoVisualizerService.GetNodeFootprint(byId[entries[j].Key].Kind);
                    var pB = entries[j].Value;
                    bool overlapX = Math.Abs(pA.X - pB.X) < (wA + wB) * 0.5;
                    bool overlapY = Math.Abs(pA.Y - pB.Y) < (hA + hB) * 0.5;
                    Assert.False(overlapX && overlapY,
                        $"Cards '{entries[i].Key}' and '{entries[j].Key}' overlapped at ({pA.X},{pA.Y}) vs ({pB.X},{pB.Y}).");
                }
            }
        }
        finally
        {
            SafeCleanup(root);
        }
    }
}
