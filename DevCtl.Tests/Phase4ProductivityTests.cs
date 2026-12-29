using DevCtl.Core.Models;
using DevCtl.Infrastructure.Integrations;
using DevCtl.Infrastructure.Persistence;
using Xunit;

namespace DevCtl.Tests;

public sealed class Phase4ProductivityTests
{
    [Fact]
    public void MlBridgeService_ParsesRealTomlAndValidatesSlugs()
    {
        var temp = Path.Combine(Path.GetTempPath(), "devctl_mlb_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(temp, "src"));
        Directory.CreateDirectory(Path.Combine(temp, "notebooks"));
        File.WriteAllText(Path.Combine(temp, "src", "train.py"), "print('hi')\n");
        File.WriteAllText(Path.Combine(temp, "notebooks", "01_exp.ipynb"), "{}\n");

        try
        {
            const string toml = """
                [project]
                name = "RSNA"
                models_dir = "models"

                [kaggle.dataset]
                id = "krishnealdutta/rsna-knee-code"
                title = "RSNA Knee Code"
                license = "CC0-1.0"
                include = ["src", "notebooks", "../../escape"]

                [kaggle.kernels.train]
                path = "notebooks/01_exp.ipynb"
                id = "krishnealdutta/rsna-train"
                title = "RSNA Train"
                enable_gpu = true
                dataset_sources = ["krishnealdutta/rsna-knee-code"]

                [checks]
                lint_cmd = "ruff check src"
                smoke_cmd = ""
                """;

            var cfg = MlBridgeService.ParseConfig(temp, Path.Combine(temp, ".mlbridge.toml"), toml);
            Assert.Equal("RSNA", cfg.ProjectName);
            Assert.Equal("krishnealdutta/rsna-knee-code", cfg.Dataset.Id);
            Assert.Single(cfg.Kernels);
            Assert.Equal("train", cfg.Kernels[0].Name);
            Assert.True(cfg.Kernels[0].EnableGpu);

            // Traversal entry `../../escape` MUST be skipped by PathGuard
            Assert.DoesNotContain(cfg.LocalAssets, a => a.RelativePath.Contains("escape"));
            Assert.Contains(cfg.LocalAssets, a => a.Kind == "Notebook" && a.RelativePath.EndsWith("01_exp.ipynb"));

            // Slug validation
            Assert.True(MlBridgeService.IsSafeKaggleSlug("krishnealdutta/rsna-train"));
            Assert.False(MlBridgeService.IsSafeKaggleSlug("--flag-inject"));
            Assert.False(MlBridgeService.IsSafeKaggleSlug("../etc/passwd"));
            Assert.False(MlBridgeService.IsSafeKaggleSlug("slug;calc.exe"));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task RoadmapFileService_RoundTripsStagesPreservesNotesAndBlocksTraversal()
    {
        var temp = Path.Combine(Path.GetTempPath(), "devctl_rm_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var svc = new RoadmapFileService();
            var (okCreate, created, _) = await svc.CreateDefaultAsync(temp, "DemoProj");
            Assert.True(okCreate);
            Assert.NotNull(created);
            Assert.Equal(3, created!.Stages.Count);

            // Parse custom roadmap with preamble + stage notes
            const string customMd = """
                # DemoProj — Implementation Roadmap

                Custom architecture overview note preserved across saves.

                ## Stage 1: Data Pipeline [done]
                Important note: keep parquet schema v2.
                - [x] Ingest dataset
                - [x] Validate splits

                ## Stage 2: Model Training [active]
                - [x] Baseline run
                - [ ] Hyperparameter sweep
                """;

            var path = Path.Combine(temp, "ProjectStage.md");
            var parsed = RoadmapFileService.Parse(path, customMd, "DemoProj");
            Assert.Equal(2, parsed.Stages.Count);
            Assert.Equal(RoadmapStageStatus.Done, parsed.Stages[0].Status);
            Assert.Equal(RoadmapStageStatus.Active, parsed.Stages[1].Status);
            Assert.Equal(3, parsed.CompletedSteps);
            Assert.Equal(4, parsed.TotalSteps);
            Assert.Single(parsed.PreambleLines);
            Assert.Contains("parquet schema v2", parsed.Stages[0].Notes[0]);

            // Save back and verify prose preservation
            var (okSave, _) = await svc.SaveAsync(temp, parsed);
            Assert.True(okSave);
            var reloaded = svc.Load(temp);
            Assert.NotNull(reloaded);
            Assert.Contains("Custom architecture overview note", reloaded!.PreambleLines[0]);
            Assert.Contains("parquet schema v2", reloaded.Stages[0].Notes[0]);

            // Traversal save MUST be blocked
            var evilDoc = parsed with { FilePath = Path.Combine(temp, "..", "..", "evil.md") };
            var (okBad, msgBad) = await svc.SaveAsync(temp, evilDoc);
            Assert.False(okBad);
            Assert.Contains("Blocked", msgBad);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void DevCtlDb_ProjectTaskStore_SupportsCrudGroupingAndTaskDashSyncLink()
    {
        var dbFile = Path.Combine(Path.GetTempPath(), "devctl_tasks_test_" + Guid.NewGuid().ToString("N"), "devctl.db");
        try
        {
            IProjectTaskStore store = new DevCtlDb(dbFile);
            var projA = @"C:\Users\Hp\dev\python\genai\RSNA";
            var projB = @"C:\Users\Hp\dev\systems\devctl";

            var t1 = store.AddProjectTask(projA, "Validate fold 0 AUC", "Experiments");
            var t2 = store.AddProjectTask(projA, "Refactor dataloader", "Code");
            store.AddProjectTask(projB, "Phase 4 polish", "General");

            var listA = store.GetProjectTasks(projA);
            Assert.Equal(2, listA.Count);
            Assert.True(Guid.TryParse(t1.Id, out _));

            Assert.True(store.ToggleProjectTask(t1.Id, true));
            var tdGuid = Guid.NewGuid();
            Assert.True(store.LinkTaskDashId(t2.Id, tdGuid));

            var after = store.GetProjectTasks(projA);
            Assert.True(after.Single(x => x.Id == t1.Id).IsCompleted);
            Assert.Equal(tdGuid, after.Single(x => x.Id == t2.Id).TaskDashTaskId);

            Assert.True(store.DeleteProjectTask(t1.Id));
            Assert.Single(store.GetProjectTasks(projA));
            Assert.Single(store.GetProjectTasks(projB));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            var dir = Path.GetDirectoryName(dbFile);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
