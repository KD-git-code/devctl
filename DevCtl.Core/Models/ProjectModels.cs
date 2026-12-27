namespace DevCtl.Core.Models;

public enum ProjectStack
{
    Unknown,
    PythonMl,
    DotNet,
    WebNode,
    Research,
    Systems
}

public enum GitIdentityStatus
{
    NotGit,
    PersonalOk,
    AcademicOk,
    Mismatch,
    Unknown
}

public sealed record GitRepoStatus(
    bool IsGitRepo,
    string Branch = "",
    string ShortSha = "",
    int DirtyCount = 0,
    int Ahead = 0,
    int Behind = 0,
    string RemoteUrl = "",
    string UserName = "",
    string UserEmail = "",
    string LastCommitDate = "",
    string LastCommitMessage = "",
    GitIdentityStatus IdentityStatus = GitIdentityStatus.NotGit,
    string IdentityWarning = ""
);

public sealed record AntigravityConversation(
    string ConversationId,
    string Title,
    string Preview,
    int StepCount,
    DateTime LastModifiedUtc,
    string Status,
    string ProjectId,
    string WorkspaceUri,
    string NormalizedWorkspacePath,
    bool IsActive,
    string BrainDirPath
);

public sealed record MlBridgeRunInfo(
    long Id,
    string CreatedAtUtc,
    string Project,
    string Action,
    string Tag,
    string GitSha,
    bool GitDirty,
    string KaggleRef,
    string ArtifactPath,
    string Status,
    double DurationSec
);

public sealed record ProjectGovernance(
    bool HasGitIgnore,
    bool HasAgentsMd,
    bool HasPreCommit,
    bool HasMlBridgeToml,
    bool HasLocalVenv,
    bool HasTests
);

public sealed record ProjectInfo(
    string Name,
    string FullPath,
    string Category,
    ProjectStack Stack,
    GitRepoStatus Git,
    ProjectGovernance Governance,
    IReadOnlyList<AntigravityConversation> Conversations,
    MlBridgeRunInfo? LatestMlRun,
    string? AntigravityProjectId = null
)
{
    public int ConversationCount => Conversations.Count;
    public string StackLabel => Stack switch
    {
        ProjectStack.PythonMl => "Python / ML",
        ProjectStack.DotNet => ".NET 8",
        ProjectStack.WebNode => "Web / Node",
        ProjectStack.Research => "Research",
        ProjectStack.Systems => "Systems",
        _ => "General"
    };
}
