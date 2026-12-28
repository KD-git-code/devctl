namespace DevCtl.Core.Models;

// ==================== MLBRIDGE MODELS ====================

public sealed record MlBridgeDatasetSpec(
    string Id,
    string Title,
    string License,
    IReadOnlyList<string> Include,
    IReadOnlyList<string> Exclude
);

public sealed record MlBridgeKernelSpec(
    string Name,
    string Path,
    string Id,
    string Title,
    bool EnableGpu,
    bool EnableInternet,
    IReadOnlyList<string> DatasetSources
);

public sealed record MlBridgeLocalAsset(
    string RelativePath,
    string Kind, // "Folder" | "Notebook" | "File"
    int FileCount,
    bool Exists
);

public sealed record MlBridgeConfigModel(
    string ConfigPath,
    string ProjectName,
    string ModelsDir,
    MlBridgeDatasetSpec Dataset,
    IReadOnlyList<MlBridgeKernelSpec> Kernels,
    string LintCmd,
    string SmokeCmd,
    IReadOnlyList<MlBridgeLocalAsset> LocalAssets,
    bool HasMlBridgeCli,
    bool HasKaggleCli
);

// ==================== ROADMAP (ProjectStage.md) MODELS ====================

public enum RoadmapStageStatus
{
    Upcoming,
    Active,
    Done
}

public sealed record RoadmapStepItem(
    string Id,
    string Text,
    bool IsDone
);

public sealed record RoadmapStage(
    string Id,
    int OrderNumber,
    string Title,
    RoadmapStageStatus Status,
    IReadOnlyList<RoadmapStepItem> Steps,
    IReadOnlyList<string> Notes
)
{
    public int DoneCount => Steps.Count(s => s.IsDone);
    public int TotalCount => Steps.Count;
}

public sealed record RoadmapDocument(
    string FilePath,
    string FileName,
    string DocumentTitle,
    IReadOnlyList<string> PreambleLines,
    IReadOnlyList<RoadmapStage> Stages,
    IReadOnlyList<string> TrailingLines
)
{
    public int TotalSteps => Stages.Sum(s => s.TotalCount);
    public int CompletedSteps => Stages.Sum(s => s.DoneCount);
    public double ProgressPercent => TotalSteps == 0
        ? (Stages.Count == 0 ? 0 : 100.0 * Stages.Count(s => s.Status == RoadmapStageStatus.Done) / Stages.Count)
        : 100.0 * CompletedSteps / TotalSteps;
}

// ==================== TASKDASH-READY TASK STORE CONTRACT ====================

public interface IProjectTaskStore
{
    IReadOnlyList<ProjectTaskItem> GetProjectTasks(string projectPath);
    ProjectTaskItem AddProjectTask(string projectPath, string title, string groupName = "General");
    bool ToggleProjectTask(string taskId, bool isCompleted);
    bool UpdateProjectTask(string taskId, string title, string groupName);
    bool DeleteProjectTask(string taskId);
    bool LinkTaskDashId(string taskId, Guid? taskDashTaskId);
}
