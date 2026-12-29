namespace DevCtl.Core.Models;

/// <summary>
/// Structural role of a node inside the Intelligence Repo Visualizer radial tree.
/// </summary>
public enum RepoNodeKind
{
    RepoRoot,
    Folder,
    File
}

/// <summary>
/// Relationship kind between nodes in the Repo Visualizer graph.
/// </summary>
public enum RepoEdgeKind
{
    Contains,
    ImportDependency,
    ConfigReference,
    TestTarget
}

/// <summary>
/// Lightweight Git working-tree state overlaid onto individual file nodes.
/// </summary>
public enum RepoFileGitState
{
    Clean,
    Modified,
    Added,
    Untracked,
    Deleted,
    Renamed
}

/// <summary>
/// Immutable tree node representing the repository root, a folder, or a source/config file.
/// </summary>
public sealed record RepoTreeNode(
    string Id,
    string ParentId,
    string Name,
    string RelativePath,
    string FullPath,
    RepoNodeKind Kind,
    string Extension = "",
    string Language = "",
    string BadgeText = "FILE",
    string ColorHex = "#8E9BB8",
    int Depth = 0,
    int LineCount = 0,
    long SizeBytes = 0,
    int DirectChildCount = 0,
    int TotalDescendantFiles = 0,
    bool IsTestFile = false,
    bool IsConfigFile = false,
    RepoFileGitState GitState = RepoFileGitState.Clean,
    string ScopeTag = "");

/// <summary>
/// Directed heuristic edge between two repository nodes (import, test target, config binding, etc.).
/// </summary>
public sealed record RepoHeuristicEdge(
    string Id,
    string SourceId,
    string TargetId,
    RepoEdgeKind Kind,
    string Label);

/// <summary>
/// Complete immutable snapshot produced by <c>RepoVisualizerService</c> for a single repository.
/// </summary>
public sealed record RepoVisualizerSnapshot(
    string RepoName,
    string RepoRoot,
    string ClusterName,
    string ClusterColorHex,
    DateTime BuiltUtc,
    double ScanMs,
    int TotalFiles,
    int TotalFolders,
    int TotalLoc,
    bool Truncated,
    IReadOnlyList<RepoTreeNode> Nodes,
    IReadOnlyList<RepoHeuristicEdge> HeuristicEdges);

/// <summary>
/// Polar/Cartesian layout coordinate computed for a visible node on the radial constellation canvas.
/// </summary>
public sealed record RepoLayoutPoint(double X, double Y, double AngleRad, double Radius);
