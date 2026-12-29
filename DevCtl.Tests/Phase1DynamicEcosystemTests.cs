using DevCtl.Core.Models;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Integrations;
using DevCtl.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DevCtl.Tests;

public sealed class Phase1DynamicEcosystemTests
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
        var dir = Path.Combine(Path.GetTempPath(), $"devctl_p1_{tag}_{Guid.NewGuid():N}");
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
    public async Task SystemHealthService_AdaptsDynamicallyToThreeDriveSsdAndNoDiscreteGpu()
    {
        var dir = CreateTempDir("multidrive");
        try
        {
            var cfg = DevCtlConfig.CreateDefault(devRootOverride: dir, vaultsRootOverride: Path.Combine(dir, "Vaults"));
            var db = new DevCtlDb(Path.Combine(dir, "devctl.db"));

            // Simulate a future 2 TB SSD partitioned into 3 drives (C:, D:, E:) on an integrated-GPU machine
            var storage = new FakeStorageProvider(
                new DriveHealth("C:", 500.0, 220.0, 56.0, "System"),
                new DriveHealth("D:", 1000.0, 640.0, 36.0, "Workspaces"),
                new DriveHealth("E:", 500.0, 12.0, 97.6, "Datasets"));
            var gpu = new FakeGpuProvider(new GpuHealth(false, "Integrated / No Discrete GPU", 0, 0, 0, 0));

            var svc = new SystemHealthService(cfg, storage, gpu, db);
            var snap = await svc.CaptureAsync();

            Assert.Equal(3, snap.Drives.Count);
            Assert.Equal("System (C:)", snap.Drives[0].DisplayLabel);
            Assert.Equal("Workspaces (D:)", snap.Drives[1].DisplayLabel);
            Assert.Equal("Datasets (E:)", snap.Drives[2].DisplayLabel);
            Assert.False(string.IsNullOrWhiteSpace(snap.EffectiveMachineName));

            // All 3 drives produce storage checks; low-space E: triggers Fail while C:/D: Pass
            Assert.Contains(snap.Checks, c => c.Category == "Storage" && c.Name == "System (C:)" && c.Severity == DoctorSeverity.Pass);
            Assert.Contains(snap.Checks, c => c.Category == "Storage" && c.Name == "Datasets (E:)" && c.Severity == DoctorSeverity.Fail);

            // Integrated/no-GPU machine must NOT warn as a broken NVIDIA driver
            Assert.Contains(snap.Checks, c => c.Category == "Hardware" && c.Severity == DoctorSeverity.Pass);
            Assert.Equal("Integrated / No GPU", snap.Gpu.ShortName);
        }
        finally
        {
            SafeCleanup(dir);
        }
    }

    [Fact]
    public void ConnectorRegistry_RespectsGswOptOutToNativeGcmAndOptionalConnectorToggles()
    {
        var dir = CreateTempDir("connectors");
        try
        {
            var db = new DevCtlDb(Path.Combine(dir, "devctl.db"));
            var cfg = DevCtlConfig.CreateDefault(devRootOverride: dir, vaultsRootOverride: Path.Combine(dir, "NoVaults"));
            var reg = new ConnectorRegistryService(cfg, db);

            // Opt out of gsw -> Native GCM
            db.SetGitIdentityMode(GitIdentityMode.NativeGcm);
            Assert.Equal(GitIdentityMode.NativeGcm, db.GetGitIdentityMode());
            var gswDesc = reg.Inspect(ConnectorIds.Gsw);
            Assert.False(gswDesc.UserEnabled);
            Assert.Equal(ConnectorStatus.Disabled, gswDesc.Status);

            // Disable optional Kaggle and mlbridge connectors
            db.SetConnectorEnabled(ConnectorIds.Kaggle, false);
            db.SetConnectorEnabled(ConnectorIds.MlBridge, false);
            Assert.Equal(ConnectorStatus.Disabled, reg.Inspect(ConnectorIds.Kaggle).Status);
            Assert.Equal(ConnectorStatus.Disabled, reg.Inspect(ConnectorIds.MlBridge).Status);
            Assert.False(reg.IsOperational(ConnectorIds.Kaggle));

            // Configured dev_root persists cleanly
            db.SetConfiguredDevRoot(dir);
            Assert.Equal(dir, db.GetConfiguredDevRoot());
        }
        finally
        {
            SafeCleanup(dir);
        }
    }

    [Fact]
    public void GswProfileStore_PinFolderFragment_RoutesUnambiguouslyAcrossProfiles()
    {
        var dir = CreateTempDir("folderpin");
        try
        {
            var cfgPath = Path.Combine(dir, "accounts.json");
            var store = new GswProfileStore(cfgPath);
            store.Upsert(new GswProfile("work", "Work", "Dev User", "dev@corp.io", "corp-dev", new[] { "work" }, new[] { "corp-dev" }, Array.Empty<string>(), false));

            var (ok, _) = store.PinFolderFragment("work", "client-repos");
            Assert.True(ok);

            var resolved = store.FindByPathFragment(Path.Combine(dir, "client-repos", "payments-api"));
            Assert.NotNull(resolved);
            Assert.Equal("work", resolved!.Id);

            // Re-pinning the same folder to personal removes it cleanly from work
            var (ok2, _) = store.PinFolderFragment("personal", "client-repos");
            Assert.True(ok2);
            var resolved2 = store.FindByPathFragment(Path.Combine(dir, "client-repos", "payments-api"));
            Assert.NotNull(resolved2);
            Assert.Equal("personal", resolved2!.Id);
        }
        finally
        {
            SafeCleanup(dir);
        }
    }

    [Fact]
    public void WorkspaceScanner_DiscoversBothFlatAndNestedProjectsIncludingRustAndGo()
    {
        var dir = CreateTempDir("scanner");
        try
        {
            // Flat layout repo at depth 1 (Rust)
            var flatRust = Path.Combine(dir, "fast-cli");
            Directory.CreateDirectory(flatRust);
            File.WriteAllText(Path.Combine(flatRust, "Cargo.toml"), "[package]\nname = \"fast-cli\"\n");

            // Nested canonical layout repo at depth 2 (Go)
            var nestedGo = Path.Combine(dir, "systems", "edge-proxy");
            Directory.CreateDirectory(nestedGo);
            File.WriteAllText(Path.Combine(nestedGo, "go.mod"), "module example.com/edge-proxy\n");

            var found = WorkspaceScanner.DiscoverProjectDirectories(dir, maxDepth: 4);
            Assert.Equal(2, found.Count);
            Assert.Contains(found, p => Path.GetFileName(p) == "fast-cli");
            Assert.Contains(found, p => Path.GetFileName(p) == "edge-proxy");
        }
        finally
        {
            SafeCleanup(dir);
        }
    }

    [Fact]
    public void ConnectorRegistry_DetectsModernKaggleAccessTokenAndLegacyJson()
    {
        var dir = CreateTempDir("kaggle_creds");
        try
        {
            Assert.Null(ConnectorRegistryService.DetectKaggleCredentialSource(dir));

            var kaggleDir = Path.Combine(dir, ".kaggle");
            Directory.CreateDirectory(kaggleDir);
            var tokenPath = Path.Combine(kaggleDir, "access_token");
            File.WriteAllText(tokenPath, "dummy-token-marker");
            Assert.Equal("~/.kaggle/access_token", ConnectorRegistryService.DetectKaggleCredentialSource(dir));

            File.Delete(tokenPath);
            File.WriteAllText(Path.Combine(kaggleDir, "kaggle.json"), "{}");
            Assert.Equal("~/.kaggle/kaggle.json", ConnectorRegistryService.DetectKaggleCredentialSource(dir));
        }
        finally
        {
            SafeCleanup(dir);
        }
    }
}
