namespace DevCtl.Core.Models;

public sealed record AuditLogEntry(
    long Id,
    DateTime TimestampUtc,
    string CommandId,
    string Category,
    string Target,
    string RiskLevel,
    string Privilege,
    string ArgsRedacted,
    string Outcome,
    int ExitCode,
    double DurationSec,
    string SummaryRedacted
);

public sealed record ProjectTaskItem(
    string Id,
    string ProjectPath,
    string Title,
    string GroupName,
    bool IsCompleted,
    Guid? TaskDashTaskId,
    DateTime CreatedUtc,
    DateTime UpdatedUtc
);

public sealed record GswIdentityReport(
    string RepoRoot,
    string LocalUserName,
    string LocalUserEmail,
    string EffectiveUserName,
    string EffectiveUserEmail,
    string OriginRemoteUrl,
    string? RemoteOwner,
    string? ActiveGhAccount,
    string? LocalCredentialUsername,
    string? CredentialHelper,
    bool AuthorMatchesRemote,
    bool GhMatchesRemote,
    bool CredentialContextWarning,
    IReadOnlyList<string> Warnings
);
