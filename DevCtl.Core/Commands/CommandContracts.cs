using DevCtl.Core.Models;
using DevCtl.Core.Security;

namespace DevCtl.Core.Commands;

public sealed record CommandParamSpec(
    string Name,
    string Label,
    string Placeholder,
    bool Required = true,
    string? DefaultValue = null,
    IReadOnlyList<string>? AllowedValues = null,
    string? ValidationPattern = null
);

public sealed class CommandExecutionContext
{
    public ProjectInfo? ActiveProject { get; init; }
    public string ActiveRoute { get; init; } = "Dashboard";
    public Dictionary<string, string> Parameters { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public string OperationId { get; set; } = "";
    public Action<string>? EmitLine { get; set; }
    public Action<int?, string>? ReportProgress { get; set; }

    public string GetParam(string name, string fallback = "")
        => Parameters.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : fallback;
}

public sealed record CommandExecutionResult(
    bool Ok,
    string Summary,
    string Output = "",
    int ExitCode = 0,
    double DurationSec = 0,
    bool Cancelled = false,
    string? NavigateToRoute = null,
    ProjectInfo? OpenProject = null,
    bool RequestGitRefresh = false,
    bool RequestFullRefresh = false
);

public sealed record DevCommandDescriptor(
    string Id,
    string DisplayName,
    string Description,
    string Category,
    string[] Aliases,
    CommandRiskLevel Risk,
    bool RequiresProjectContext,
    bool ExecutesProjectCode,
    bool TrackInOperations,
    string? DefaultShortcut,
    IReadOnlyList<CommandParamSpec> Parameters,
    Func<CommandExecutionContext, CancellationToken, Task<CommandExecutionResult>> Handler,
    Func<CommandExecutionContext, string>? PreviewCommandLine = null
);

public sealed record CommandSearchMatch(
    DevCommandDescriptor Descriptor,
    int Score,
    string? ExtractedFirstParam,
    bool IsContextBoosted,
    int UseCount
);

public interface ICommandRegistry
{
    void Register(DevCommandDescriptor descriptor);
    DevCommandDescriptor? Get(string id);
    IReadOnlyList<DevCommandDescriptor> GetAll();
    IReadOnlyList<CommandSearchMatch> Search(
        string query,
        ProjectInfo? activeProject,
        string activeRoute,
        IReadOnlyDictionary<string, CommandUsageStat>? usageStats = null,
        int maxResults = 30);
    (bool Valid, string? Error) ValidateParameters(
        DevCommandDescriptor descriptor,
        IReadOnlyDictionary<string, string> parameters);
}
