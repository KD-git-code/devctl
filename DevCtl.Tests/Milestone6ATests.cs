using System.Text.Json;
using DevCtl.Core.Models;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Meridian;
using DevCtl.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DevCtl.Tests;

public sealed class Milestone6ATests
{
    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"devctl_m6a_{tag}_{Guid.NewGuid():N}");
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

    // ==================== 2-TIER CACHE (L1 RAM + L2 SQLITE) ====================

    [Fact]
    public void DevCtlCacheService_PersistsAcrossColdRestart_AndRespectsPrefixInvalidation()
    {
        var tempDir = CreateTempDir("cache");
        var dbPath = Path.Combine(tempDir, "devctl.db");
        try
        {
            var db1 = new DevCtlDb(dbPath);
            var cache1 = new DevCtlCacheService(db1);

            cache1.Set("meridian.kaggle.kernels", new List<string> { "krishnealdutta/rsna-v1" }, TimeSpan.FromMinutes(5));
            cache1.Set("workspace.buildcache", 42, TimeSpan.FromMinutes(10));

            Assert.True(cache1.TryGet<List<string>>("meridian.kaggle.kernels", out var l1Val, out var l1Stale));
            Assert.False(l1Stale);
            Assert.Single(l1Val!);

            // Simulate cold app restart with a brand-new L1 dictionary backed by the same SQLite file
            var db2 = new DevCtlDb(dbPath);
            var cache2 = new DevCtlCacheService(db2);
            Assert.True(cache2.TryGet<List<string>>("meridian.kaggle.kernels", out var l2Val, out var l2Stale));
            Assert.False(l2Stale);
            Assert.Equal("krishnealdutta/rsna-v1", l2Val![0]);

            // Prefix invalidation clears meridian.* in both L1 and L2 without touching workspace.*
            cache2.InvalidatePrefix("meridian.");
            Assert.False(cache2.TryGet<List<string>>("meridian.kaggle.kernels", out _, out _));
            Assert.True(cache2.TryGet<int>("workspace.buildcache", out var untouched, out _));
            Assert.Equal(42, untouched);
        }
        finally
        {
            SafeCleanup(tempDir);
        }
    }

    [Fact]
    public void DevCtlCacheService_SupportsStaleWhileRevalidate_WhenTtlExpired()
    {
        var tempDir = CreateTempDir("cache_ttl");
        var dbPath = Path.Combine(tempDir, "devctl.db");
        try
        {
            var db = new DevCtlDb(dbPath);
            var cache = new DevCtlCacheService(db);

            cache.Set("meridian.toolchain", "dotnet-8.0", TimeSpan.FromSeconds(-10));

            Assert.True(cache.TryGet<string>("meridian.toolchain", out var staleVal, out var isStale, allowStale: true));
            Assert.True(isStale);
            Assert.Equal("dotnet-8.0", staleVal);

            Assert.False(cache.TryGet<string>("meridian.toolchain", out _, out _, allowStale: false));
        }
        finally
        {
            SafeCleanup(tempDir);
        }
    }

    // ==================== CUSTOMIZABLE GSW PROFILE REGISTRY ====================

    [Fact]
    public void GswProfileStore_SeedsDefaults_AndSupportsCustomCrudAndInference()
    {
        var tempDir = CreateTempDir("gsw");
        var cfgPath = Path.Combine(tempDir, "accounts.json");
        try
        {
            var store = new GswProfileStore(cfgPath);
            var initial = store.LoadAll();
            Assert.True(File.Exists(cfgPath));
            Assert.Contains(initial, p => p.Id == "personal" && p.IsBuiltIn);
            Assert.Contains(initial, p => p.Id == "academic" && p.IsBuiltIn);

            var custom = new GswProfile(
                Id: "work",
                Label: "Work",
                UserName: "Krishneal Work",
                UserEmail: "kd@company.example",
                GhAccount: "kd-work-org",
                Aliases: new[] { "corp" },
                AutoMatchOwners: new[] { "acme-corp" },
                AutoMatchPathFragments: Array.Empty<string>(),
                IsBuiltIn: false);

            var (ok, _) = store.Upsert(custom);
            Assert.True(ok);

            Assert.Equal("work", store.FindByIdOrAlias("corp")?.Id);
            Assert.Equal("work", store.InferFromUrl("https://github.com/acme-corp/internal-api.git")?.Id);
            Assert.Equal("academic", store.InferFromUrl("https://github.com/SE-SEP2026/team-096.git")?.Id);

            // Built-in profiles cannot be deleted
            var (rmBuiltIn, _) = store.Remove("personal");
            Assert.False(rmBuiltIn);

            // Custom profile can be removed cleanly
            var (rmCustom, _) = store.Remove("work");
            Assert.True(rmCustom);
            Assert.Null(store.FindByIdOrAlias("work"));

            // Verify zero secret fields exist in accounts.json
            var rawJson = File.ReadAllText(cfgPath);
            using var doc = JsonDocument.Parse(rawJson);
            Assert.DoesNotContain("token", rawJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("password", rawJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret", rawJson, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            SafeCleanup(tempDir);
        }
    }

    [Theory]
    [InlineData("status", "Alice", "a@b.com", "alice")]
    [InlineData("reset", "Alice", "a@b.com", "alice")]
    [InlineData("bad id", "Alice", "a@b.com", "alice")]
    [InlineData("work", "Alice; rm -rf /", "a@b.com", "alice")]
    [InlineData("work", "Alice", "not-an-email", "alice")]
    [InlineData("work", "Alice", "a@b.com", "alice$bad")]
    public void GswProfileStore_RejectsReservedIdsAndShellInjection(string id, string name, string email, string gh)
    {
        var p = new GswProfile(id, id, name, email, gh, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
        var (valid, err) = GswProfileStore.ValidateProfile(p);
        Assert.False(valid);
        Assert.False(string.IsNullOrWhiteSpace(err));
    }

    // ==================== BUILD-CACHE SWEEPER SECURITY & FUNCTIONALITY ====================

    [Theory]
    [InlineData("bin", true)]
    [InlineData("obj", true)]
    [InlineData("__pycache__", true)]
    [InlineData(".ruff_cache", true)]
    [InlineData(".pytest_cache", true)]
    [InlineData(".next", true)]
    [InlineData(".git", false)]
    [InlineData(".venv", false)]
    [InlineData("src", false)]
    [InlineData("models", false)]
    [InlineData("node_modules", false)]
    [InlineData("..", false)]
    public void BuildCacheService_StrictlyAllowlistsRegenerableDirsOnly(string dirName, bool expected)
    {
        Assert.Equal(expected, BuildCacheService.IsAllowedCacheDirectoryName(dirName));
    }

    [Fact]
    public void BuildCacheService_SweepsOnlyAllowlistedDirs_PreservesGitVenvModelsAndSrc()
    {
        var repoDir = CreateTempDir("cache_repo");
        try
        {
            // Create protected directories that must NEVER be touched
            Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
            Directory.CreateDirectory(Path.Combine(repoDir, ".venv", "Lib", "__pycache__"));
            Directory.CreateDirectory(Path.Combine(repoDir, "models"));
            Directory.CreateDirectory(Path.Combine(repoDir, "src"));
            File.WriteAllText(Path.Combine(repoDir, ".git", "HEAD"), "ref: refs/heads/main");
            File.WriteAllText(Path.Combine(repoDir, ".venv", "Lib", "__pycache__", "keep.pyc"), "venv-cache");
            File.WriteAllText(Path.Combine(repoDir, "models", "weights.pt"), "weights");
            File.WriteAllText(Path.Combine(repoDir, "src", "main.py"), "print('ok')");

            // Create regenerable build/lint caches
            Directory.CreateDirectory(Path.Combine(repoDir, "src", "__pycache__"));
            Directory.CreateDirectory(Path.Combine(repoDir, ".ruff_cache"));
            Directory.CreateDirectory(Path.Combine(repoDir, "App", "bin"));
            File.WriteAllBytes(Path.Combine(repoDir, "src", "__pycache__", "main.pyc"), new byte[4096]);
            File.WriteAllBytes(Path.Combine(repoDir, ".ruff_cache", "cache.bin"), new byte[8192]);
            File.WriteAllBytes(Path.Combine(repoDir, "App", "bin", "app.dll"), new byte[16384]);

            var svc = new BuildCacheService();
            var fp = svc.ScanProject("demo", repoDir);
            Assert.Equal(3, fp.DirectoryCount);
            Assert.Equal(4096 + 8192 + 16384, fp.TotalBytes);

            var (ok, reclaimed, deleted, skipped, _) = svc.CleanProjectCaches(repoDir);
            Assert.True(ok);
            Assert.Equal(3, deleted);
            Assert.Equal(0, skipped);
            Assert.Equal(4096 + 8192 + 16384, reclaimed);

            // Regenerable caches deleted
            Assert.False(Directory.Exists(Path.Combine(repoDir, "src", "__pycache__")));
            Assert.False(Directory.Exists(Path.Combine(repoDir, ".ruff_cache")));
            Assert.False(Directory.Exists(Path.Combine(repoDir, "App", "bin")));

            // Protected directories & files 100% preserved (including inside .venv!)
            Assert.True(File.Exists(Path.Combine(repoDir, ".git", "HEAD")));
            Assert.True(File.Exists(Path.Combine(repoDir, ".venv", "Lib", "__pycache__", "keep.pyc")));
            Assert.True(File.Exists(Path.Combine(repoDir, "models", "weights.pt")));
            Assert.True(File.Exists(Path.Combine(repoDir, "src", "main.py")));
        }
        finally
        {
            SafeCleanup(repoDir);
        }
    }

    [Fact]
    public void BuildCacheService_NeverScansOrDeletes_ProtectedRuntimeBinDirectory()
    {
        var repoDir = CreateTempDir("cache_protected");
        try
        {
            var activeBin = Path.Combine(repoDir, "App.UI", "bin", "Release", "net8.0-windows");
            var safeObj = Path.Combine(repoDir, "App.UI", "obj");
            var safeTestsBin = Path.Combine(repoDir, "App.Tests", "bin");
            Directory.CreateDirectory(activeBin);
            Directory.CreateDirectory(safeObj);
            Directory.CreateDirectory(safeTestsBin);

            File.WriteAllBytes(Path.Combine(activeBin, "SkiaSharp.Views.Desktop.Common.dll"), new byte[12000]);
            File.WriteAllBytes(Path.Combine(safeObj, "intermediate.cache"), new byte[4096]);
            File.WriteAllBytes(Path.Combine(safeTestsBin, "tests.dll"), new byte[4096]);

            var svc = new BuildCacheService();
            var protectedList = new[] { activeBin };

            var fp = svc.ScanProject("self-host", repoDir, protectedList);
            Assert.Equal(2, fp.DirectoryCount);
            Assert.DoesNotContain(fp.Directories, d => d.RelativePath.Contains("App.UI\\bin", StringComparison.OrdinalIgnoreCase));

            var (ok, _, deleted, _, _) = svc.CleanProjectCaches(repoDir, extraProtectedPaths: protectedList);
            Assert.True(ok);
            Assert.Equal(2, deleted);

            // Active runtime bin/ MUST remain 100% intact!
            Assert.True(File.Exists(Path.Combine(activeBin, "SkiaSharp.Views.Desktop.Common.dll")));
            Assert.False(Directory.Exists(safeObj));
            Assert.False(Directory.Exists(safeTestsBin));
        }
        finally
        {
            SafeCleanup(repoDir);
        }
    }

    [Fact]
    public void DevCtlDb_GetTotalOpenTaskCount_ExcludesCompletedTasks()
    {
        var tempDir = CreateTempDir("tasks");
        var dbPath = Path.Combine(tempDir, "devctl.db");
        try
        {
            var db = new DevCtlDb(dbPath);
            var t1 = db.AddProjectTask(@"C:\dev\projA", "Open 1");
            var t2 = db.AddProjectTask(@"C:\dev\projA", "Done 1");
            var _ = db.AddProjectTask(@"C:\dev\projB", "Open 2");
            db.ToggleProjectTask(t2.Id, true);

            Assert.Equal(2, db.GetTotalOpenTaskCount());
            Assert.False(string.IsNullOrWhiteSpace(t1.Id));
        }
        finally
        {
            SafeCleanup(tempDir);
        }
    }
}
