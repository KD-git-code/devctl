namespace DevCtl.Core.Models;

public enum GitRefKind
{
    Head,
    LocalBranch,
    RemoteBranch,
    Tag
}

public sealed record GitRefBadge(
    string Name,
    GitRefKind Kind
);

public sealed record GitCommitLaneLink(
    int FromLane,
    int ToLane,
    int ColorIndex,
    string TargetHash
);

public sealed record GitCommitNode(
    string Hash,
    string ShortHash,
    IReadOnlyList<string> Parents,
    string AuthorName,
    string AuthorEmail,
    DateTime AuthoredUtc,
    string Subject,
    IReadOnlyList<GitRefBadge> Refs,
    int LaneIndex = 0,
    int ColorIndex = 0,
    int MaxActiveLanes = 1,
    IReadOnlyList<int>? IncomingLanes = null,
    IReadOnlyList<GitCommitLaneLink>? OutgoingLinks = null
)
{
    public bool IsHead => Refs.Any(r => r.Kind == GitRefKind.Head);
    public bool IsMerge => Parents.Count > 1;
}

public sealed record GitCommitFileChange(
    string Status,
    string Path,
    int Additions,
    int Deletions
);

public sealed record GitCommitDetail(
    string Hash,
    string ShortHash,
    IReadOnlyList<string> Parents,
    string AuthorName,
    string AuthorEmail,
    DateTime AuthoredUtc,
    string Subject,
    string Body,
    IReadOnlyList<GitRefBadge> Refs,
    IReadOnlyList<GitCommitFileChange> Files
);

public sealed record GitWorkingTreeFile(
    string RelativePath,
    char IndexStatus,
    char WorkTreeStatus,
    bool IsStaged,
    bool IsUnstaged,
    bool IsUntracked,
    bool IsDeleted,
    bool IsConflicted,
    int AddedLines = 0,
    int DeletedLines = 0
)
{
    public string StatusCode => IsUntracked ? "??" : IsConflicted ? "UU" : $"{IndexStatus}{WorkTreeStatus}".Trim();
    public string StatBadge => (AddedLines == 0 && DeletedLines == 0) ? "" : $"+{AddedLines} -{DeletedLines}";
}

public sealed record GitBranchInfo(
    string Name,
    bool IsCurrent,
    bool IsRemote,
    string Upstream,
    string ShortSha
);

public sealed record AnsiSpan(
    string Text,
    string? ForegroundHex = null,
    string? BackgroundHex = null,
    bool Bold = false,
    bool Dim = false,
    bool Italic = false
);

public sealed record AnsiLine(
    IReadOnlyList<AnsiSpan> Spans,
    string RawText
);
