using DevCtl.Core.Commands;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Commands;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Integrations;
using DevCtl.Infrastructure.Intelligence;
using DevCtl.Infrastructure.Meridian;
using DevCtl.Infrastructure.Onboarding;
using DevCtl.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DevCtl.Tests;

public sealed class Phase5VerificationMatrixTests
{
    private sealed class FakeStorageProvider : IStorageProvider
    {
        private readonly IReadOnlyList<DriveHealth> _drives;
        public FakeStorageProvider(params DriveHealth[] drives) => _drives = drives;
        public IReadOnlyList<DriveHealth> GetFixedDrives() => _drives;
    }

    private sealed class FakeGpuProvider : IGpuProvider
    {
        private readonly GpuHealth _gpu;
        public FakeGpuProvider(GpuHealth gpu) => _gpu = gpu;
        public Task<GpuHealth> ProbeAsync(CancellationToken ct = default) => Task.FromResult(_gpu);
    }

    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"devctl_p5_{tag}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void WriteText(string root, string relPath, string content)
    {
        var full = Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar));
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(full, content);
    }

    private static void SafeCleanup(string dir)
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task SystemHealthService_Matrix_Handles1Drive_3Drive_5Drive_AndLinuxMounts()
    {
        var profiles = new[]
        {
            (
                Name: "1-Drive Laptop",
                Drives: new[]
                {
                    new DriveHealth("C:", 512.0, 210.0, 59.0, "Windows")
                },
                Gpu: new GpuHealth(false, "Integrated / No Discrete GPU", 0, 0, 0, 0),
                ExpectedWarnOrFail: Array.Empty<(string Label, DoctorSeverity Severity)>(),
                ExpectDiscreteGpu: false
            ),
            (
                Name: "3-Drive 2TB SSD Workstation",
                Drives: new[]
                {
                    new DriveHealth("C:", 500.0, 220.0, 56.0, "System"),
                    new DriveHealth("D:", 1000.0, 640.0, 36.0, "Workspaces"),
                    new DriveHealth("E:", 500.0, 12.0, 97.6, "Datasets")
                },
                Gpu: new GpuHealth(true, "NVIDIA GeForce RTX 4060", 8192, 2048, 25, 58),
                ExpectedWarnOrFail: new[] { ("Datasets (E:)", DoctorSeverity.Fail) },
                ExpectDiscreteGpu: true
            ),
            (
                Name: "5-Drive Studio Rig",
                Drives: new[]
                {
                    new DriveHealth("C:", 500.0, 180.0, 64.0, "OS"),
                    new DriveHealth("D:", 2000.0, 1100.0, 45.0, "Projects"),
                    new DriveHealth("E:", 2000.0, 900.0, 55.0, "Assets"),
                    new DriveHealth("F:", 1000.0, 120.0, 88.0, "Scratch"),
                    new DriveHealth("G:", 4000.0, 2500.0, 37.5, "Archive")
                },
                Gpu: new GpuHealth(true, "NVIDIA RTX 4090", 24576, 4096, 17, 52),
                ExpectedWarnOrFail: new[] { ("Scratch (F:)", DoctorSeverity.Warn) },
                ExpectDiscreteGpu: true
            ),
            (
                Name: "Linux Workstation",
                Drives: new[]
                {
                    new DriveHealth("/", 250.0, 110.0, 56.0, ""),
                    new DriveHealth("/home", 1000.0, 480.0, 52.0, ""),
                    new DriveHealth("/mnt/ssd", 2000.0, 8.0, 99.6, "ssd")
                },
                Gpu: new GpuHealth(true, "Linux DRM (card0)", 0, 0, 0, 45),
                ExpectedWarnOrFail: new[] { ("ssd (/mnt/ssd)", DoctorSeverity.Fail) },
                ExpectDiscreteGpu: true
            )
        };

        foreach (var profile in profiles)
        {
            var dir = CreateTempDir($"matrix_{profile.Drives.Length}");
            try
            {
                var cfg = DevCtlConfig.CreateDefault(devRootOverride: dir, vaultsRootOverride: Path.Combine(dir, "Vaults"));
                var db = new DevCtlDb(Path.Combine(dir, "devctl.db"));
                var svc = new SystemHealthService(cfg, new FakeStorageProvider(profile.Drives), new FakeGpuProvider(profile.Gpu), db);

                var snap = await svc.CaptureAsync();
                var storageChecks = snap.Checks.Where(c => c.Category == "Storage").ToList();

                Assert.Equal(profile.Drives.Length, snap.Drives.Count);
                Assert.Equal(profile.Drives.Length, storageChecks.Count);
                Assert.False(string.IsNullOrWhiteSpace(snap.EffectiveMachineName));

                for (int i = 0; i < profile.Drives.Length; i++)
                {
                    Assert.False(string.IsNullOrWhiteSpace(snap.Drives[i].DisplayLabel));
                    Assert.Contains(storageChecks, c => c.Name == snap.Drives[i].DisplayLabel);
                }

                foreach (var (label, expectedSeverity) in profile.ExpectedWarnOrFail)
                {
                    Assert.Contains(storageChecks, c => c.Name == label && c.Severity == expectedSeverity);
                }

                Assert.Equal(profile.ExpectDiscreteGpu, snap.Gpu.Available);
            }
            finally
            {
                SafeCleanup(dir);
            }
        }
    }

    [Fact]
    public async Task CleanMachineLifecycle_OnboardingToScanToIntelligenceAndRepoVisualizer_EndToEnd()
    {
        var root = CreateTempDir("clean_lifecycle");
        var dataDir = Path.Combine(root, "data");
        var devRoot = Path.Combine(root, "dev");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(devRoot);

        try
        {
            // Synthetic Python ML repo
            var pyRepo = Path.Combine(devRoot, "ml-vision");
            WriteText(pyRepo, "src/__init__.py", "");
            WriteText(pyRepo, "src/model.py", "class VisionNet:\n    pass\n");
            WriteText(pyRepo, "src/train.py", "from src.model import VisionNet\n\ndef train():\n    return VisionNet()\n");
            WriteText(pyRepo, "tests/test_model.py", "from src.model import VisionNet\n\ndef test_vision():\n    assert VisionNet() is not None\n");
            WriteText(pyRepo, ".mlbridge.toml", "[project]\nname = \"ml-vision\"\n");
            WriteText(pyRepo, "pyproject.toml", "[project]\nname = \"ml-vision\"\ndependencies = [\"numpy\"]\n");

            // Synthetic .NET repo
            var dotnetRepo = Path.Combine(devRoot, "sample-tool");
            WriteText(dotnetRepo, "SampleTool.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            WriteText(dotnetRepo, "Program.cs", "Console.WriteLine(\"Hello from clean machine\");\n");

            var dbPath = Path.Combine(dataDir, "devctl.db");
            var accountsPath = Path.Combine(dataDir, "accounts.json");
            var statePath = Path.Combine(dataDir, "state.json");

            // 1. Fresh DB shows onboarding
            var db = new DevCtlDb(dbPath);
            Assert.True(db.ShouldShowFirstRunOnboarding());

            // 2. Apply onboarding (IntegrateExisting, NativeGcm, extra cluster "rust", disable Kaggle)
            var profiles = new GswProfileStore(accountsPath);
            var stateStore = new DevCtlStateStore(statePath);
            var onboarding = new OnboardingService();
            var req = new OnboardingApplyRequest(
                DevRoot: devRoot,
                VaultsRoot: Path.Combine(root, "Vaults"),
                WorkspaceMode: OnboardingWorkspaceMode.IntegrateExisting,
                CreateCanonicalSubdirs: false,
                PythonStrategy: PythonEnvStrategy.LocalVenvsOnly,
                GitIdentityMode: GitIdentityMode.NativeGcm,
                PrimaryProfile: null,
                SecondaryProfile: null,
                FolderPins: new Dictionary<string, string>(),
                ConnectorToggles: new Dictionary<string, bool>
                {
                    [ConnectorIds.Kaggle] = false
                },
                ExtraStarterClusterIds: ["rust"],
                AnimationsEnabled: true);

            var applyRes = await onboarding.ApplyOnboardingAsync(req, db, profiles, stateStore);
            Assert.True(applyRes.Ok);

            var cfg = DevCtlConfig.CreateDefault(devRootOverride: devRoot, vaultsRootOverride: Path.Combine(root, "Vaults"));
            var connectors = new ConnectorRegistryService(cfg, db);

            Assert.False(db.ShouldShowFirstRunOnboarding());
            Assert.Equal(devRoot, db.GetConfiguredDevRoot());
            Assert.Equal(GitIdentityMode.NativeGcm, db.GetGitIdentityMode());
            Assert.False(connectors.IsOperational(ConnectorIds.Kaggle));
            Assert.Contains(db.GetClusters(), c => c.Id == "rust");

            // 3. Scan discovers both synthetic repos
            var discovered = WorkspaceScanner.DiscoverProjectDirectories(devRoot);
            Assert.Equal(2, discovered.Count);
            Assert.Contains(discovered, p => Path.GetFileName(p) == "ml-vision");
            Assert.Contains(discovered, p => Path.GetFileName(p) == "sample-tool");

            // 4. Ecosystem DependencyGraph contains both repos
            var projects = new[]
            {
                new ProjectInfo(
                    Name: "ml-vision",
                    FullPath: pyRepo,
                    Category: "python",
                    Stack: ProjectStack.PythonMl,
                    Git: new GitRepoStatus(false),
                    Governance: new ProjectGovernance(false, false, false, true, false, true),
                    Conversations: Array.Empty<AntigravityConversation>(),
                    LatestMlRun: null),
                new ProjectInfo(
                    Name: "sample-tool",
                    FullPath: dotnetRepo,
                    Category: "systems",
                    Stack: ProjectStack.DotNet,
                    Git: new GitRepoStatus(false),
                    Governance: new ProjectGovernance(false, false, false, false, false, false),
                    Conversations: Array.Empty<AntigravityConversation>(),
                    LatestMlRun: null)
            };

            var graphSvc = new DependencyGraphService();
            var graph = graphSvc.BuildGraph(devRoot, projects, clusters: db.GetClusters());
            Assert.Contains(graph.Nodes, n => n.Label.Equals("ml-vision", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(graph.Nodes, n => n.Label.Equals("sample-tool", StringComparison.OrdinalIgnoreCase));

            // 5. RepoVisualizer snapshot + radial layout with heuristic edges and zero AABB overlap
            var vizSvc = new RepoVisualizerService();
            var snap = await vizSvc.BuildSnapshotAsync("ml-vision", pyRepo);
            Assert.Contains(snap.HeuristicEdges, e => e.Kind == RepoEdgeKind.ImportDependency);
            Assert.Contains(snap.HeuristicEdges, e => e.Kind == RepoEdgeKind.TestTarget);
            Assert.Contains(snap.HeuristicEdges, e => e.Kind == RepoEdgeKind.ConfigReference);

            var allExpanded = new HashSet<string>(
                snap.Nodes.Where(n => n.Kind != RepoNodeKind.File).Select(n => n.Id),
                StringComparer.OrdinalIgnoreCase);
            var layout = RepoVisualizerService.ComputeRadialLayout(snap, allExpanded);
            var byId = snap.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
            var entries = layout.ToList();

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
                        $"Overlap between '{entries[i].Key}' and '{entries[j].Key}' at ({pA.X},{pA.Y}) vs ({pB.X},{pB.Y}).");
                }
            }

            // 6. Simulate full app restart with a fresh DevCtlDb instance
            SqliteConnection.ClearAllPools();
            var restartedDb = new DevCtlDb(dbPath);
            Assert.Equal(devRoot, restartedDb.GetConfiguredDevRoot());
            Assert.True(restartedDb.IsOnboardingCompleted());
            Assert.Contains(restartedDb.GetClusters(), c => c.Id == "rust");
            Assert.Contains(restartedDb.ReadAuditLog(limit: 10), a => a.CommandId == "onboarding.complete");
        }
        finally
        {
            SafeCleanup(root);
        }
    }

    [Fact]
    public void BuildCacheService_CleanSlateAndSymlinkDefense_WorksCrossPlatform()
    {
        var repo = CreateTempDir("cache_scan");
        try
        {
            WriteText(repo, "src/app.py", "print('keep')\n");
            WriteText(repo, "bin/Debug/net10.0/app.dll", "binary-cache-bytes");
            WriteText(repo, "obj/project.assets.json", "{\"cache\":true}");
            WriteText(repo, "src/__pycache__/app.cpython-312.pyc", "bytecode");

            var svc = new BuildCacheService();
            var fp = svc.ScanProject("cache-demo", repo, protectedPaths: Array.Empty<string>());

            Assert.Equal(3, fp.DirectoryCount);
            Assert.True(fp.TotalBytes > 0);
            Assert.Contains(fp.Directories, d => d.CacheType == "bin");
            Assert.Contains(fp.Directories, d => d.CacheType == "obj");
            Assert.Contains(fp.Directories, d => d.CacheType == "__pycache__");

            // Source file untouched
            Assert.True(File.Exists(Path.Combine(repo, "src", "app.py")));

            // Symlink/reparse defense: if OS allows creating a symlink inside the repo,
            // ScanProject must ignore it rather than traversing outside.
            var outsideTarget = CreateTempDir("outside_secret");
            try
            {
                WriteText(outsideTarget, "secret.txt", "do-not-scan");
                var symlinkPath = Path.Combine(repo, "obj_link");
                bool symlinkCreated = false;
                try
                {
                    Directory.CreateSymbolicLink(symlinkPath, outsideTarget);
                    symlinkCreated = true;
                }
                catch
                {
                    // Symlink creation may require elevation on unprivileged Windows machines.
                }

                if (symlinkCreated)
                {
                    var fpWithLink = svc.ScanProject("cache-demo", repo, protectedPaths: Array.Empty<string>());
                    Assert.Equal(3, fpWithLink.DirectoryCount);
                    Assert.DoesNotContain(fpWithLink.Directories, d => d.RelativePath.Contains("obj_link", StringComparison.OrdinalIgnoreCase));
                }
            }
            finally
            {
                SafeCleanup(outsideTarget);
            }
        }
        finally
        {
            SafeCleanup(repo);
        }
    }

    [Fact]
    public async Task OperationExecutor_AsyncPermissionPrompter_HonoursCancelAllowAndTrustAsync()
    {
        var root = CreateTempDir("async_prompt");
        try
        {
            var dbPath = Path.Combine(root, "devctl.db");
            var db = new DevCtlDb(dbPath);
            var registry = new CommandRegistry();
            int handlerRuns = 0;

            registry.Register(new DevCommandDescriptor(
                Id: "test.mutating",
                DisplayName: "Test Mutating Command",
                Description: "Verifies async permission guardrail",
                Category: "Test",
                Aliases: new[] { "test" },
                Risk: CommandRiskLevel.Mutating,
                RequiresProjectContext: true,
                ExecutesProjectCode: true,
                TrackInOperations: false,
                DefaultShortcut: null,
                Parameters: Array.Empty<CommandParamSpec>(),
                Handler: (_, _) =>
                {
                    handlerRuns++;
                    return Task.FromResult(new CommandExecutionResult(true, "Executed"));
                }));

            var executor = new OperationExecutor(registry, db);
            bool syncCalled = false;
            executor.PermissionPrompter = _ =>
            {
                syncCalled = true;
                return PermissionPromptOutcome.AllowOnce;
            };

            var proj = new ProjectInfo(
                Name: "untrusted-demo",
                FullPath: Path.Combine(root, "untrusted-demo"),
                Category: "systems",
                Stack: ProjectStack.DotNet,
                Git: new GitRepoStatus(false),
                Governance: new ProjectGovernance(false, false, false, false, false, false),
                Conversations: Array.Empty<AntigravityConversation>(),
                LatestMlRun: null,
                TrustState: ProjectTrustState.Untrusted);

            // 1. Async Cancel blocks execution and never calls sync prompter
            executor.AsyncPermissionPrompter = async req =>
            {
                await Task.Yield();
                Assert.True(req.RequiresTrustApproval);
                return PermissionPromptOutcome.Cancelled;
            };
            var (_, resCancel) = await executor.ExecuteAsync("test.mutating", new CommandExecutionContext { ActiveProject = proj });
            Assert.False(resCancel.Ok);
            Assert.True(resCancel.Cancelled);
            Assert.Equal(0, handlerRuns);
            Assert.False(syncCalled);

            // 2. Async TrustAndAllow marks project trusted in SQLite and runs handler
            executor.AsyncPermissionPrompter = async _ =>
            {
                await Task.Yield();
                return PermissionPromptOutcome.TrustAndAllow;
            };
            var (_, resTrust) = await executor.ExecuteAsync("test.mutating", new CommandExecutionContext { ActiveProject = proj });
            Assert.True(resTrust.Ok);
            Assert.Equal(1, handlerRuns);
            Assert.Equal(ProjectTrustState.Trusted, db.GetTrustState("untrusted-demo"));
            Assert.False(syncCalled);
        }
        finally
        {
            SafeCleanup(root);
        }
    }
}
