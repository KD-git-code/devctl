using DevCtl.Core.Security;

namespace DevCtl.Core.Models;

public enum OperationState
{
    Queued,
    Running,
    Succeeded,
    Failed,
    Cancelled,
    Blocked
}

public sealed record OperationSnapshot(
    string Id,
    string CommandId,
    string DisplayName,
    string Category,
    string Target,
    CommandRiskLevel RiskLevel,
    OperationState State,
    DateTime StartedUtc,
    DateTime? FinishedUtc,
    double DurationSec,
    int ExitCode,
    int? ProgressPercent,
    string StatusMessage,
    string CommandPreview,
    IReadOnlyList<string> OutputLines,
    string Summary
)
{
    public bool IsActive => State is OperationState.Queued or OperationState.Running;
    public bool IsOk => State == OperationState.Succeeded;
}

public sealed record CommandUsageStat(
    string CommandId,
    int UseCount,
    DateTime LastUsedUtc
);
