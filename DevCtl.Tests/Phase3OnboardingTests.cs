using DevCtl.Core.Models;
using DevCtl.Core.Platform;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Onboarding;
using DevCtl.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DevCtl.Tests;

public sealed class Phase3OnboardingTests
{
    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"devctl_p3_{tag}_{Guid.NewGuid():N}");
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

    [Fact]
    public void PreviewWorkspace_DetectsReposTopFoldersAndSharedVenv_AndHandlesMissingFolder()
    {
        var dir = CreateTempDir("preview");
        try
        {
            var systems = Path.Combine(dir, "systems");
            var web = Path.Combine(dir, "web");
            var repoA = Path.Combine(systems, "alpha-cli");
            var repoB = Path.Combine(web, "beta-ui");
            Directory.CreateDirectory(repoA);
            Directory.CreateDirectory(repoB);
            File.WriteAllText(Path.Combine(repoA, "Cargo.toml"), "[package]\nname = \"alpha-cli\"\n");
            File.WriteAllText(Path.Combine(repoB, "package.json"), "{ \"name\": \"beta-ui\" }");

            var venvPy = PlatformEnv.GetVenvPythonPath(Path.Combine(dir, ".venv"));
            Directory.CreateDirectory(Path.GetDirectoryName(venvPy)!);
            File.WriteAllText(venvPy, "");

            var report = OnboardingService.PreviewWorkspace(dir);
            Assert.True(report.Exists);
            Assert.Equal(2, report.DetectedRepoCount);
            Assert.Contains("systems", report.TopFolders);
            Assert.Contains("web", report.TopFolders);
            Assert.Contains("alpha-cli", report.SampleRepos);
            Assert.Contains("beta-ui", report.SampleRepos);
            Assert.True(report.HasSharedVenv);

            var missing = OnboardingService.PreviewWorkspace(Path.Combine(dir, "does-not-exist"));
            Assert.False(missing.Exists);
            Assert.Equal(0, missing.DetectedRepoCount);
            Assert.False(missing.HasSharedVenv);
            Assert.Empty(missing.TopFolders);
            Assert.Empty(missing.SampleRepos);
        }
        finally
        {
            SafeCleanup(dir);
        }
    }

    [Fact]
    public async Task ApplyOnboardingAsync_IntegrateExisting_PreservesFilesAndPersistsConfig()
    {
        var dir = CreateTempDir("integrate");
        try
        {
            var devRoot = Path.Combine(dir, "dev");
            var vaultsRoot = Path.Combine(dir, "Vaults");
            Directory.CreateDirectory(devRoot);
            var existingFile = Path.Combine(devRoot, "keep-me.txt");
            File.WriteAllText(existingFile, "important-data");

            var repo = Path.Combine(devRoot, "existing-repo");
            Directory.CreateDirectory(repo);
            File.WriteAllText(Path.Combine(repo, "pyproject.toml"), "[project]\nname = \"existing-repo\"\n");

            var db = new DevCtlDb(Path.Combine(dir, "devctl.db"));
            var profiles = new GswProfileStore(Path.Combine(dir, "accounts.json"));
            var stateStore = new DevCtlStateStore(Path.Combine(dir, "state.json"));
            var service = new OnboardingService();

            var req = new OnboardingApplyRequest(
                DevRoot: devRoot,
                VaultsRoot: vaultsRoot,
                WorkspaceMode: OnboardingWorkspaceMode.IntegrateExisting,
                CreateCanonicalSubdirs: false,
                PythonStrategy: PythonEnvStrategy.LocalVenvsOnly,
                GitIdentityMode: GitIdentityMode.NativeGcm,
                PrimaryProfile: null,
                SecondaryProfile: null,
                FolderPins: new Dictionary<string, string>(),
                ConnectorToggles: new Dictionary<string, bool>
                {
                    [ConnectorIds.Kaggle] = false,
                    [ConnectorIds.Obsidian] = true
                },
                ExtraStarterClusterIds: ["rust", "linux"],
                AnimationsEnabled: false);

            var result = await service.ApplyOnboardingAsync(req, db, profiles, stateStore);

            Assert.True(result.Ok);
            Assert.Equal(1, result.DetectedRepoCount);
            Assert.True(File.Exists(existingFile));
            Assert.Equal("important-data", File.ReadAllText(existingFile));

            Assert.Equal(devRoot, db.GetConfiguredDevRoot());
            Assert.Equal(vaultsRoot, db.GetConfiguredVaultsRoot());
            Assert.Equal(GitIdentityMode.NativeGcm, db.GetGitIdentityMode());
            Assert.False(db.IsConnectorEnabled(ConnectorIds.Gsw));
            Assert.False(db.IsConnectorEnabled(ConnectorIds.Kaggle));
            Assert.True(db.IsConnectorEnabled(ConnectorIds.Obsidian));
            Assert.True(db.IsOnboardingCompleted());
            Assert.False(stateStore.Load().AnimationsEnabled);

            var clusters = db.GetClusters();
            Assert.Contains(clusters, c => c.Id == "rust");
            Assert.Contains(clusters, c => c.Id == "linux");

            var audits = db.ReadAuditLog(limit: 10);
            Assert.Contains(audits, a => a.CommandId == "onboarding.complete");
        }
        finally
        {
            SafeCleanup(dir);
        }
    }

    [Fact]
    public async Task ApplyOnboardingAsync_CreateFresh_ScaffoldsSubdirsSavesProfiles_AndRejectsInvalidPaths()
    {
        var dir = CreateTempDir("fresh");
        try
        {
            var devRoot = Path.Combine(dir, "fresh-dev");
            var db = new DevCtlDb(Path.Combine(dir, "devctl.db"));
            var profiles = new GswProfileStore(Path.Combine(dir, "accounts.json"));
            var stateStore = new DevCtlStateStore(Path.Combine(dir, "state.json"));
            var service = new OnboardingService();

            var req = new OnboardingApplyRequest(
                DevRoot: devRoot,
                VaultsRoot: "",
                WorkspaceMode: OnboardingWorkspaceMode.CreateFresh,
                CreateCanonicalSubdirs: true,
                PythonStrategy: PythonEnvStrategy.Skip,
                GitIdentityMode: GitIdentityMode.Gsw,
                PrimaryProfile: new OnboardingProfileInput("personal", "Personal", "Alice Dev", "alice@example.com", "alice-dev"),
                SecondaryProfile: new OnboardingProfileInput("work", "Work", "Alice Corp", "alice@corp.example", "alice-corp"),
                FolderPins: new Dictionary<string, string>
                {
                    ["client-work"] = "work"
                },
                ConnectorToggles: new Dictionary<string, bool>(),
                ExtraStarterClusterIds: Array.Empty<string>(),
                AnimationsEnabled: true);

            var result = await service.ApplyOnboardingAsync(req, db, profiles, stateStore);
            Assert.True(result.Ok);
            Assert.True(Directory.Exists(Path.Combine(devRoot, "systems")));
            Assert.True(Directory.Exists(Path.Combine(devRoot, "web")));
            Assert.True(Directory.Exists(Path.Combine(devRoot, "python", "genai")));
            Assert.True(Directory.Exists(Path.Combine(devRoot, "academic")));

            // Re-running is idempotent
            var second = await service.ApplyOnboardingAsync(req, db, profiles, stateStore);
            Assert.True(second.Ok);
            Assert.Empty(second.CreatedDirectories);

            var resolved = profiles.FindByPathFragment(Path.Combine(devRoot, "client-work", "api-svc"));
            Assert.NotNull(resolved);
            Assert.Equal("work", resolved!.Id);
            Assert.True(db.IsConnectorEnabled(ConnectorIds.Gsw));

            // Reject bare drive/filesystem root and UNC path
            var driveRoot = Path.GetPathRoot(dir) ?? (OperatingSystem.IsWindows() ? @"C:\" : "/");
            var driveRootReq = req with { DevRoot = driveRoot };
            var driveRootRes = await service.ApplyOnboardingAsync(driveRootReq, db, profiles, stateStore);
            Assert.False(driveRootRes.Ok);

            var uncReq = req with { DevRoot = @"\\server\share\dev" };
            var uncRes = await service.ApplyOnboardingAsync(uncReq, db, profiles, stateStore);
            Assert.False(uncRes.Ok);
        }
        finally
        {
            SafeCleanup(dir);
        }
    }

    [Fact]
    public void ShouldShowFirstRunOnboarding_TrueOnFreshDb_FalseAfterCompleteOrUpgrade()
    {
        var dir = CreateTempDir("firstrun");
        try
        {
            // Fresh empty DB -> true
            var freshDb = new DevCtlDb(Path.Combine(dir, "fresh.db"));
            Assert.True(freshDb.ShouldShowFirstRunOnboarding());

            // After completion -> false
            freshDb.SetOnboardingCompleted(true);
            Assert.False(freshDb.ShouldShowFirstRunOnboarding());

            // Upgraded DB with existing project_meta rows -> false and auto-marks completed
            var upgradeDb = new DevCtlDb(Path.Combine(dir, "upgrade.db"));
            upgradeDb.SetProjectClusters("existing-app", Path.Combine(dir, "existing-app"), "systems", null);
            Assert.False(upgradeDb.IsOnboardingCompleted());
            Assert.False(upgradeDb.ShouldShowFirstRunOnboarding());
            Assert.True(upgradeDb.IsOnboardingCompleted());
        }
        finally
        {
            SafeCleanup(dir);
        }
    }
}
