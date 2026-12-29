using DevCtl.Core.Security;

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
    string IdentityWarning = "",
    IReadOnlyList<string>? ChangedFiles = null,
    DateTime? LastCommitUtc = null
)
{
    public IReadOnlyList<string> ChangedFilesList => ChangedFiles ?? Array.Empty<string>();

    public string? WebRemoteUrl
    {
        get
        {
            if (string.IsNullOrWhiteSpace(RemoteUrl)) return null;
            var u = RemoteUrl.Trim();
            if (u.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
                u = "https://github.com/" + u["git@github.com:".Length..];
            else if (u.StartsWith("ssh://git@github.com/", StringComparison.OrdinalIgnoreCase))
                u = "https://github.com/" + u["ssh://git@github.com/".Length..];
            if (u.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                u = u[..^4];
            if (!Uri.TryCreate(u, UriKind.Absolute, out var uri)) return null;
            if (!PathGuard.IsSafeHttpUrl(uri.AbsoluteUri)) return null;
            // Strip any embedded userinfo (user:token@) so browser opens never leak credentials
            var clean = new UriBuilder(uri) { UserName = "", Password = "" };
            return clean.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        }
    }
}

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
)
{
    public int ScorePercent
    {
        get
        {
            int hits = 0;
            if (HasGitIgnore) hits++;
            if (HasAgentsMd) hits++;
            if (HasPreCommit) hits++;
            if (HasTests || HasMlBridgeToml) hits++;
            return (int)Math.Round(100.0 * hits / 4.0);
        }
    }
}

public sealed record ProjectInfo(
    string Name,
    string FullPath,
    string Category,
    ProjectStack Stack,
    GitRepoStatus Git,
    ProjectGovernance Governance,
    IReadOnlyList<AntigravityConversation> Conversations,
    MlBridgeRunInfo? LatestMlRun,
    string? AntigravityProjectId = null,
    bool IsPinned = false,
    bool IsArchived = false,
    string Note = "",
    DateTime? LastOpenedUtc = null,
    ProjectTrustState TrustState = ProjectTrustState.Untrusted,
    string? PrimaryClusterId = null,
    string? SecondaryClusterId = null,
    string? PreferredGswProfile = null
)
{
    public string EffectivePrimaryClusterId =>
        !string.IsNullOrWhiteSpace(PrimaryClusterId)
            ? PrimaryClusterId
            : ClusterCatalog.MapLegacyStackToClusterId(Stack);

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
