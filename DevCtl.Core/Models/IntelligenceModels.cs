namespace DevCtl.Core.Models;

public enum GraphNodeKind
{
    Runtime,
    Repository,
    Package
}

public enum GraphEcosystem
{
    Python,
    DotNet,
    WebNode,
    Shared
}

public enum GraphEdgeKind
{
    UsesRuntime,
    DirectDependency,
    TransitiveDependency
}

public sealed record GraphNodeModel(
    string Id,
    string Label,
    string Subtitle,
    GraphNodeKind Kind,
    GraphEcosystem Ecosystem,
    int Tier,
    string Version = "",
    string Summary = "",
    string License = "",
    string PathOrExe = "",
    double DefaultX = 0,
    double DefaultY = 0,
    int DependentRepoCount = 0,
    int ChildDependencyCount = 0,
    string PrimaryClusterId = "",
    string SecondaryClusterId = "",
    string ClusterName = "",
    string ClusterColorHex = ""
)
{
    public bool IsSharedImpact => Kind == GraphNodeKind.Package && DependentRepoCount >= 2;
    public bool IsDefaultVisible => Tier <= 2;
}

public sealed record GraphClusterBand(
    string ClusterId,
    string ClusterName,
    string ColorHex,
    double MinY,
    double MaxY,
    int RepoCount
);

public sealed record GraphEdgeModel(
    string Id,
    string SourceId,
    string TargetId,
    GraphEdgeKind Kind,
    string Label = "depends on"
);

public sealed record OsvAdvisoryItem(
    string Id,
    string Summary,
    string Severity,
    string FixedVersion,
    string Url
);

public sealed record NodeImpactSummary(
    string NodeId,
    IReadOnlyList<GraphNodeModel> ImpactedRepos,
    IReadOnlyList<GraphNodeModel> DirectDependents,
    IReadOnlyList<GraphNodeModel> DirectDependencies,
    IReadOnlyList<GraphNodeModel> TransitiveDependencies,
    string BlastSeverity
);

public sealed record DependencyGraphSnapshot(
    DateTime BuiltUtc,
    double BuildMs,
    IReadOnlyList<GraphNodeModel> Nodes,
    IReadOnlyList<GraphEdgeModel> Edges,
    int TotalDiscoveredPythonPackages,
    int RepoCount,
    int SharedPackageCount,
    IReadOnlyList<GraphClusterBand>? ClusterBands = null
);
