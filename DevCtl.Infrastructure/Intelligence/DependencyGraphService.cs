using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DevCtl.Core.Models;
using DevCtl.Core.Platform;
using DevCtl.Infrastructure.Meridian;
using Tomlyn;
using Tomlyn.Model;

namespace DevCtl.Infrastructure.Intelligence;

/// <summary>
/// Multi-ecosystem dependency intelligence graph builder & cross-project reverse impact engine.
/// Directly parses local `.dist-info/METADATA`, `pyproject.toml`, `requirements*.txt`, Python `src/*.py` imports,
/// `.csproj` PackageReferences, and `package.json` dependencies with zero external processes or network calls.
/// </summary>
public sealed partial class DependencyGraphService
{
    private static readonly Dictionary<string, string> ImportToDistributionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cv2"] = "opencv-python",
        ["sklearn"] = "scikit-learn",
        ["PIL"] = "pillow",
        ["yaml"] = "pyyaml",
        ["bs4"] = "beautifulsoup4",
        ["skimage"] = "scikit-image",
        ["dotenv"] = "python-dotenv",
        ["tomllib"] = "",
        ["dateutil"] = "python-dateutil",
        ["pkg_resources"] = "setuptools",
        ["timm"] = "timm",
        ["torch"] = "torch",
        ["torchvision"] = "torchvision",
        ["torchaudio"] = "torchaudio",
        ["pydicom"] = "pydicom",
        ["albumentations"] = "albumentations",
        ["wandb"] = "wandb",
        ["numpy"] = "numpy",
        ["pandas"] = "pandas",
        ["scipy"] = "scipy",
        ["polars"] = "polars",
        ["matplotlib"] = "matplotlib",
        ["seaborn"] = "seaborn",
        ["tqdm"] = "tqdm",
        ["einops"] = "einops",
        ["transformers"] = "transformers",
        ["safetensors"] = "safetensors",
        ["optuna"] = "optuna",
        ["lightgbm"] = "lightgbm",
        ["xgboost"] = "xgboost",
        ["catboost"] = "catboost",
        ["kaggle"] = "kaggle",
        ["typer"] = "typer",
        ["rich"] = "rich",
        ["pytest"] = "pytest",
        ["ruff"] = "ruff",
        ["fastapi"] = "fastapi",
        ["pydantic"] = "pydantic",
        ["httpx"] = "httpx",
        ["requests"] = "requests",
        ["onnx"] = "onnx",
        ["onnxruntime"] = "onnxruntime",
        ["numba"] = "numba",
        ["iterstrat"] = "iterative-stratification",
        ["nibabel"] = "nibabel",
        ["monai"] = "monai",
        ["accelerate"] = "accelerate",
        ["datasets"] = "datasets",
        ["huggingface_hub"] = "huggingface-hub",
        ["gradio"] = "gradio",
        ["streamlit"] = "streamlit",
        ["jupyter"] = "jupyter",
        ["ipykernel"] = "ipykernel"
    };

    private static readonly HashSet<string> HighSignalFallbackPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "torch", "torchvision", "timm", "numpy", "pandas", "scipy", "scikit-learn",
        "opencv-python", "albumentations", "pydicom", "wandb", "kaggle", "ruff", "pytest",
        "typer", "rich", "pillow", "transformers", "polars", "matplotlib"
    };

    public DependencyGraphSnapshot BuildGraph(
        string devRoot,
        IReadOnlyList<ProjectInfo> projects,
        PythonEnvService? pyEnvService = null,
        IReadOnlyList<ProjectClusterDefinition>? clusters = null)
    {
        var sw = Stopwatch.StartNew();
        var activeProjects = projects.Where(p => !p.IsArchived && Directory.Exists(p.FullPath)).ToList();
        var clusterList = clusters is { Count: > 0 } ? clusters : ClusterCatalog.BuiltInDefaults();
        var clusterById = clusterList.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);

        ProjectClusterDefinition ResolveCluster(string id)
            => clusterById.TryGetValue(id, out var found)
                ? found
                : clusterList[0];

        var nodesById = new Dictionary<string, GraphNodeModel>(StringComparer.OrdinalIgnoreCase);
        var edgesByKey = new Dictionary<string, GraphEdgeModel>(StringComparer.OrdinalIgnoreCase);

        void AddEdge(string src, string dst, GraphEdgeKind kind, string label)
        {
            if (src.Equals(dst, StringComparison.OrdinalIgnoreCase)) return;
            var key = $"{src}->{dst}";
            if (!edgesByKey.ContainsKey(key))
                edgesByKey[key] = new GraphEdgeModel(key, src, dst, kind, label);
        }

        // 1. Discover Python environments (shared dev\.venv + any project venvs)
        var pySvc = pyEnvService ?? new PythonEnvService();
        var pyEnvs = pySvc.DiscoverEnvironments(devRoot, activeProjects);
        var primaryPyEnv = pyEnvs.FirstOrDefault(e => e.Kind == "Universal") ?? pyEnvs.FirstOrDefault();
        var pyPkgLookup = new Dictionary<string, PythonPackageInfo>(StringComparer.OrdinalIgnoreCase);
        if (primaryPyEnv is not null)
        {
            foreach (var pkg in primaryPyEnv.Packages)
                pyPkgLookup[NormalizePkgName(pkg.Name)] = pkg;
        }

        // 2. Register Tier 0 Runtime Hubs
        const string pyHubId = "runtime:python";
        const string dotnetHubId = "runtime:dotnet";
        const string nodeHubId = "runtime:webnode";

        int totalPyPkgs = primaryPyEnv?.PackageCount ?? 0;
        nodesById[pyHubId] = new GraphNodeModel(
            Id: pyHubId,
            Label: "dev\\.venv",
            Subtitle: primaryPyEnv is not null ? $"Python {primaryPyEnv.PythonVersion} · {totalPyPkgs} pkgs" : "Shared Python Runtime",
            Kind: GraphNodeKind.Runtime,
            Ecosystem: GraphEcosystem.Python,
            Tier: 0,
            Version: primaryPyEnv?.PythonVersion ?? "3.14",
            Summary: "Universal shared uv Python environment for ML/DL & Python repositories in dev\\.",
            PathOrExe: primaryPyEnv?.PythonExePath ?? PlatformEnv.GetVenvPythonPath(Path.Combine(devRoot, ".venv")));

        nodesById[dotnetHubId] = new GraphNodeModel(
            Id: dotnetHubId,
            Label: ".NET 8 SDK",
            Subtitle: "Windows WPF & CLI Runtime",
            Kind: GraphNodeKind.Runtime,
            Ecosystem: GraphEcosystem.DotNet,
            Tier: 0,
            Version: "8.0",
            Summary: "Native Windows .NET 8 runtime & NuGet ecosystem powering systems apps.");

        nodesById[nodeHubId] = new GraphNodeModel(
            Id: nodeHubId,
            Label: "Node / Web",
            Subtitle: "TypeScript · Next.js · Vite",
            Kind: GraphNodeKind.Runtime,
            Ecosystem: GraphEcosystem.WebNode,
            Tier: 0,
            Version: "Node LTS",
            Summary: "JavaScript / TypeScript web toolchain & npm dependency graph.");

        // 3. Register Tier 1 Repository Nodes and parse their direct manifests
        var directPyPkgs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var proj in activeProjects)
        {
            var repoId = $"repo:{proj.Name.ToLowerInvariant()}";
            var primaryClusterId = proj.EffectivePrimaryClusterId;
            var primaryCluster = ResolveCluster(primaryClusterId);

            var eco = primaryClusterId.ToLowerInvariant() switch
            {
                "python-ml" => GraphEcosystem.Python,
                "dotnet" => GraphEcosystem.DotNet,
                "web-node" => GraphEcosystem.WebNode,
                _ => proj.Stack switch
                {
                    ProjectStack.PythonMl => GraphEcosystem.Python,
                    ProjectStack.DotNet => GraphEcosystem.DotNet,
                    ProjectStack.WebNode => GraphEcosystem.WebNode,
                    _ => HasPythonFiles(proj.FullPath) ? GraphEcosystem.Python : GraphEcosystem.Shared
                }
            };

            var gitHint = proj.Git.IsGitRepo
                ? $"{proj.Git.Branch}{(proj.Git.DirtyCount > 0 ? $" · {proj.Git.DirtyCount} dirty" : "")}"
                : proj.Category;

            nodesById[repoId] = new GraphNodeModel(
                Id: repoId,
                Label: proj.Name,
                Subtitle: $"{primaryCluster.Name} · {gitHint}",
                Kind: GraphNodeKind.Repository,
                Ecosystem: eco,
                Tier: 1,
                Version: proj.Git.ShortSha,
                Summary: string.IsNullOrWhiteSpace(proj.Note)
                    ? $"{proj.Category} repository ({primaryCluster.Name}) at {proj.FullPath}"
                    : proj.Note,
                PathOrExe: proj.FullPath,
                PrimaryClusterId: primaryCluster.Id,
                SecondaryClusterId: proj.SecondaryClusterId ?? "",
                ClusterName: primaryCluster.Name,
                ClusterColorHex: primaryCluster.ColorHex);

            // Connect Repo -> Runtime Hub
            if (eco == GraphEcosystem.Python)
                AddEdge(repoId, pyHubId, GraphEdgeKind.UsesRuntime, "runs on");
            else if (eco == GraphEcosystem.DotNet)
                AddEdge(repoId, dotnetHubId, GraphEdgeKind.UsesRuntime, "runs on");
            else if (eco == GraphEcosystem.WebNode)
                AddEdge(repoId, nodeHubId, GraphEdgeKind.UsesRuntime, "runs on");

            // Parse direct dependencies per ecosystem
            if (eco == GraphEcosystem.Python || HasPythonFiles(proj.FullPath))
            {
                var declared = ExtractPythonDependencies(proj.FullPath);
                foreach (var rawName in declared)
                {
                    var norm = NormalizePkgName(rawName);
                    if (string.IsNullOrWhiteSpace(norm)) continue;
                    // Prefer installed packages in dev\.venv or explicitly declared pyproject deps
                    pyPkgLookup.TryGetValue(norm, out var installed);
                    var pkgId = $"pkg:py:{norm}";
                    directPyPkgs.Add(norm);

                    if (!nodesById.ContainsKey(pkgId))
                    {
                        nodesById[pkgId] = new GraphNodeModel(
                            Id: pkgId,
                            Label: installed?.Name ?? rawName,
                            Subtitle: installed is not null ? $"PyPI · v{installed.Version}" : "PyPI · declared",
                            Kind: GraphNodeKind.Package,
                            Ecosystem: GraphEcosystem.Python,
                            Tier: 2,
                            Version: installed?.Version ?? "",
                            Summary: installed?.Summary ?? "Python dependency referenced by repository.",
                            License: installed?.License ?? "",
                            PathOrExe: primaryPyEnv?.PythonExePath ?? "");
                        AddEdge(pyHubId, pkgId, GraphEdgeKind.DirectDependency, "provides");
                    }
                    AddEdge(repoId, pkgId, GraphEdgeKind.DirectDependency, "depends on");
                }
            }

            if (eco == GraphEcosystem.DotNet)
            {
                foreach (var (pkgName, version) in ExtractDotNetPackages(proj.FullPath))
                {
                    var norm = NormalizePkgName(pkgName);
                    var pkgId = $"pkg:nuget:{norm}";
                    if (!nodesById.ContainsKey(pkgId))
                    {
                        nodesById[pkgId] = new GraphNodeModel(
                            Id: pkgId,
                            Label: pkgName,
                            Subtitle: string.IsNullOrWhiteSpace(version) ? "NuGet" : $"NuGet · v{version}",
                            Kind: GraphNodeKind.Package,
                            Ecosystem: GraphEcosystem.DotNet,
                            Tier: 2,
                            Version: version,
                            Summary: $".NET NuGet package referenced in {proj.Name} .csproj.");
                        AddEdge(dotnetHubId, pkgId, GraphEdgeKind.DirectDependency, "provides");
                    }
                    AddEdge(repoId, pkgId, GraphEdgeKind.DirectDependency, "depends on");
                }
            }

            if (eco == GraphEcosystem.WebNode)
            {
                foreach (var (pkgName, version) in ExtractNpmPackages(proj.FullPath))
                {
                    var norm = NormalizePkgName(pkgName);
                    var pkgId = $"pkg:npm:{norm}";
                    if (!nodesById.ContainsKey(pkgId))
                    {
                        nodesById[pkgId] = new GraphNodeModel(
                            Id: pkgId,
                            Label: pkgName,
                            Subtitle: string.IsNullOrWhiteSpace(version) ? "npm" : $"npm · {version}",
                            Kind: GraphNodeKind.Package,
                            Ecosystem: GraphEcosystem.WebNode,
                            Tier: 2,
                            Version: version.TrimStart('^', '~', '='),
                            Summary: $"npm package declared in {proj.Name} package.json.");
                        AddEdge(nodeHubId, pkgId, GraphEdgeKind.DirectDependency, "provides");
                    }
                    AddEdge(repoId, pkgId, GraphEdgeKind.DirectDependency, "depends on");
                }
            }
        }

        // 4. Register remaining installed dev\.venv packages as Tier 3 (on-demand expandable + searchable!)
        //    and wire RequiresDist transitive edges between Python packages
        if (primaryPyEnv is not null)
        {
            foreach (var pkg in primaryPyEnv.Packages)
            {
                var norm = NormalizePkgName(pkg.Name);
                var pkgId = $"pkg:py:{norm}";
                if (!nodesById.ContainsKey(pkgId))
                {
                    // Promote high-signal core ML packages to Tier 2 ONLY if few direct packages were found
                    int tier = directPyPkgs.Count < 6 && HighSignalFallbackPackages.Contains(norm) ? 2 : 3;
                    nodesById[pkgId] = new GraphNodeModel(
                        Id: pkgId,
                        Label: pkg.Name,
                        Subtitle: $"PyPI · v{pkg.Version}",
                        Kind: GraphNodeKind.Package,
                        Ecosystem: GraphEcosystem.Python,
                        Tier: tier,
                        Version: pkg.Version,
                        Summary: string.IsNullOrWhiteSpace(pkg.Summary) ? $"Installed in dev\\.venv ({pkg.Category})." : pkg.Summary,
                        License: pkg.License,
                        PathOrExe: primaryPyEnv.PythonExePath);
                    if (tier == 2)
                        AddEdge(pyHubId, pkgId, GraphEdgeKind.DirectDependency, "provides");
                }
            }

            // Wire package -> package transitive Requires-Dist edges
            foreach (var pkg in primaryPyEnv.Packages)
            {
                var srcId = $"pkg:py:{NormalizePkgName(pkg.Name)}";
                if (!nodesById.ContainsKey(srcId)) continue;
                foreach (var req in pkg.RequiresDist)
                {
                    var reqNorm = NormalizePkgName(req);
                    var dstId = $"pkg:py:{reqNorm}";
                    if (nodesById.ContainsKey(dstId))
                        AddEdge(srcId, dstId, GraphEdgeKind.TransitiveDependency, "requires");
                }
            }
        }

        // Remove unused Runtime Hubs if zero repos use them
        foreach (var hubId in new[] { pyHubId, dotnetHubId, nodeHubId })
        {
            bool connected = edgesByKey.Values.Any(e => e.SourceId == hubId || e.TargetId == hubId);
            if (!connected) nodesById.Remove(hubId);
        }

        // 5. Enrich DependentRepoCount (blast radius!) and ChildDependencyCount on every node
        var edgesList = edgesByKey.Values.ToList();
        var reverseAdj = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var forwardAdj = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in edgesList)
        {
            if (!forwardAdj.TryGetValue(e.SourceId, out var f)) forwardAdj[e.SourceId] = f = new List<string>();
            f.Add(e.TargetId);

            // Reverse impact excludes Runtime->Package "provides" edges so blast radius reflects actual repo/pkg usage!
            if (e.Kind == GraphEdgeKind.UsesRuntime || (e.SourceId.StartsWith("runtime:", StringComparison.OrdinalIgnoreCase) && e.TargetId.StartsWith("pkg:", StringComparison.OrdinalIgnoreCase)))
                continue;

            if (!reverseAdj.TryGetValue(e.TargetId, out var r)) reverseAdj[e.TargetId] = r = new List<string>();
            r.Add(e.SourceId);
        }

        foreach (var id in nodesById.Keys.ToList())
        {
            var node = nodesById[id];
            int impactedRepos = CountImpactedRepos(id, nodesById, reverseAdj);
            int childDeps = forwardAdj.TryGetValue(id, out var fList)
                ? fList.Count(t => nodesById.TryGetValue(t, out var tn) && tn.Kind == GraphNodeKind.Package)
                : 0;
            nodesById[id] = node with
            {
                DependentRepoCount = impactedRepos,
                ChildDependencyCount = childDeps
            };
        }

        // 6. Compute deterministic, zero-overlap tiered spatial layout with distinct inter-cluster gaps
        var (positionedNodes, clusterBands) = ComputeLayeredLayout(nodesById.Values.ToList(), clusterList);

        sw.Stop();
        int sharedCount = positionedNodes.Count(n => n.IsSharedImpact);
        int repoCount = positionedNodes.Count(n => n.Kind == GraphNodeKind.Repository);

        return new DependencyGraphSnapshot(
            BuiltUtc: DateTime.UtcNow,
            BuildMs: Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            Nodes: positionedNodes,
            Edges: edgesList,
            TotalDiscoveredPythonPackages: totalPyPkgs,
            RepoCount: repoCount,
            SharedPackageCount: sharedCount,
            ClusterBands: clusterBands);
    }

    /// <summary>
    /// Computes upstream reverse impact (blast radius: which repos & packages break if this node changes)
    /// and downstream dependencies for any node in the graph.
    /// </summary>
    public static NodeImpactSummary ComputeImpact(DependencyGraphSnapshot snapshot, string nodeId)
    {
        var byId = snapshot.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        if (!byId.TryGetValue(nodeId, out var target))
            return new NodeImpactSummary(nodeId, Array.Empty<GraphNodeModel>(), Array.Empty<GraphNodeModel>(), Array.Empty<GraphNodeModel>(), Array.Empty<GraphNodeModel>(), "NONE");

        var forward = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var reverse = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in snapshot.Edges)
        {
            if (!forward.TryGetValue(e.SourceId, out var f)) forward[e.SourceId] = f = new List<string>();
            f.Add(e.TargetId);

            // For reverse impact on a package, skip the synthetic Runtime -> Package "provides" edge
            bool isProvides = e.SourceId.StartsWith("runtime:", StringComparison.OrdinalIgnoreCase) &&
                              e.TargetId.StartsWith("pkg:", StringComparison.OrdinalIgnoreCase);
            if (!isProvides)
            {
                if (!reverse.TryGetValue(e.TargetId, out var r)) reverse[e.TargetId] = r = new List<string>();
                r.Add(e.SourceId);
            }
        }

        // Direct dependents & upstream BFS for impacted repositories
        var directDepsUp = reverse.TryGetValue(nodeId, out var revIds)
            ? revIds.Distinct(StringComparer.OrdinalIgnoreCase).Where(byId.ContainsKey).Select(i => byId[i]).OrderBy(n => n.Kind).ThenBy(n => n.Label).ToList()
            : new List<GraphNodeModel>();

        var impactedRepos = new List<GraphNodeModel>();
        var visitedUp = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { nodeId };
        var qUp = new Queue<string>();
        qUp.Enqueue(nodeId);
        while (qUp.Count > 0)
        {
            var cur = qUp.Dequeue();
            if (!reverse.TryGetValue(cur, out var nexts)) continue;
            foreach (var nxt in nexts)
            {
                if (!visitedUp.Add(nxt)) continue;
                if (byId.TryGetValue(nxt, out var nm) && nm.Kind == GraphNodeKind.Repository)
                    impactedRepos.Add(nm);
                qUp.Enqueue(nxt);
            }
        }
        impactedRepos = impactedRepos.OrderBy(r => r.Label, StringComparer.OrdinalIgnoreCase).ToList();

        // Direct dependencies (1 hop downstream) & transitive dependencies (2+ hops downstream)
        var directDown = forward.TryGetValue(nodeId, out var fwdIds)
            ? fwdIds.Distinct(StringComparer.OrdinalIgnoreCase).Where(byId.ContainsKey).Select(i => byId[i]).OrderBy(n => n.Kind).ThenBy(n => n.Label).ToList()
            : new List<GraphNodeModel>();

        var directDownSet = directDown.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var transDown = new List<GraphNodeModel>();
        var visitedDown = new HashSet<string>(directDownSet, StringComparer.OrdinalIgnoreCase) { nodeId };
        var qDown = new Queue<(string Id, int Depth)>();
        foreach (var d in directDown) qDown.Enqueue((d.Id, 1));
        while (qDown.Count > 0)
        {
            var (cur, depth) = qDown.Dequeue();
            if (depth >= 3) continue;
            if (!forward.TryGetValue(cur, out var nexts)) continue;
            foreach (var nxt in nexts)
            {
                if (!visitedDown.Add(nxt)) continue;
                if (byId.TryGetValue(nxt, out var nm) && nm.Kind == GraphNodeKind.Package)
                    transDown.Add(nm);
                qDown.Enqueue((nxt, depth + 1));
            }
        }
        transDown = transDown.OrderByDescending(p => p.DependentRepoCount).ThenBy(p => p.Label).ToList();

        var severity = impactedRepos.Count >= 3 ? "HIGH"
            : impactedRepos.Count == 2 ? "MED"
            : impactedRepos.Count == 1 ? "LOW"
            : "NONE";

        return new NodeImpactSummary(nodeId, impactedRepos, directDepsUp, directDown, transDown, severity);
    }

    private static int CountImpactedRepos(
        string startId,
        Dictionary<string, GraphNodeModel> nodes,
        Dictionary<string, List<string>> reverseAdj)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { startId };
        var queue = new Queue<string>();
        queue.Enqueue(startId);
        int count = 0;

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!reverseAdj.TryGetValue(cur, out var parents)) continue;
            foreach (var p in parents)
            {
                if (!visited.Add(p)) continue;
                if (nodes.TryGetValue(p, out var nm) && nm.Kind == GraphNodeKind.Repository)
                    count++;
                queue.Enqueue(p);
            }
        }
        return count;
    }

    private static (IReadOnlyList<GraphNodeModel> Nodes, IReadOnlyList<GraphClusterBand> Bands) ComputeLayeredLayout(
        List<GraphNodeModel> nodes,
        IReadOnlyList<ProjectClusterDefinition> clusters)
    {
        var map = nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        var clusterOrder = clusters
            .Select((c, idx) => (c.Id, Order: c.SortOrder * 100 + idx))
            .ToDictionary(x => x.Id, x => x.Order, StringComparer.OrdinalIgnoreCase);

        // Tier 1: Repositories on left vertical column grouped cleanly by Primary Cluster with generous inter-cluster gaps!
        var repoGroups = nodes
            .Where(n => n.Kind == GraphNodeKind.Repository)
            .GroupBy(n => string.IsNullOrWhiteSpace(n.PrimaryClusterId) ? "systems" : n.PrimaryClusterId, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => clusterOrder.TryGetValue(g.Key, out var ord) ? ord : 99999)
            .ThenBy(g => g.First().ClusterName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        const double repoSpacing = 68;
        const double interClusterGap = 86;
        const double bandHeaderPad = 24;
        double cursorY = 66;
        var bands = new List<GraphClusterBand>();

        foreach (var grp in repoGroups)
        {
            var ordered = grp.OrderBy(r => r.Label, StringComparer.OrdinalIgnoreCase).ToList();
            double bandTop = cursorY - bandHeaderPad;
            foreach (var r in ordered)
            {
                map[r.Id] = r with { DefaultX = 55, DefaultY = cursorY };
                cursorY += repoSpacing;
            }
            double bandBottom = cursorY - (repoSpacing - 58) + 12;
            var sample = ordered[0];
            bands.Add(new GraphClusterBand(
                ClusterId: grp.Key,
                ClusterName: string.IsNullOrWhiteSpace(sample.ClusterName) ? grp.Key : sample.ClusterName,
                ColorHex: string.IsNullOrWhiteSpace(sample.ClusterColorHex) ? "#8E9BB8" : sample.ClusterColorHex,
                MinY: bandTop,
                MaxY: bandBottom,
                RepoCount: ordered.Count));
            cursorY += interClusterGap;
        }

        double totalSpanY = Math.Max(580, cursorY);

        // Tier 0: Runtime Hubs centered in column 2 aligned with the vertical centroid of their repos
        var hubs = nodes.Where(n => n.Kind == GraphNodeKind.Runtime)
            .OrderBy(n => n.Ecosystem)
            .ToList();
        var allRepos = nodes.Where(n => n.Kind == GraphNodeKind.Repository).ToList();
        for (int i = 0; i < hubs.Count; i++)
        {
            var hub = hubs[i];
            var ecoRepos = allRepos.Where(r => r.Ecosystem == hub.Ecosystem).Select(r => map[r.Id].DefaultY).ToList();
            double y = ecoRepos.Count > 0
                ? ecoRepos.Average()
                : 120 + i * (totalSpanY / Math.Max(1, hubs.Count));
            if (i > 0)
            {
                var prevY = map[hubs[i - 1].Id].DefaultY;
                if (y < prevY + 165) y = prevY + 165;
            }
            map[hub.Id] = hub with { DefaultX = 400, DefaultY = Math.Round(y, 1) };
        }

        // Tier 2: Direct / Core Packages grouped by Ecosystem with clear vertical cluster separation!
        var tier2Groups = nodes
            .Where(n => n.Kind == GraphNodeKind.Package && n.Tier == 2)
            .GroupBy(n => n.Ecosystem)
            .OrderBy(g => g.Key)
            .ToList();

        double pkgCursorY = 66;
        const double pkgRowStep = 62;
        const double pkgGroupGap = 72;
        foreach (var grp in tier2Groups)
        {
            var ordered = grp
                .OrderByDescending(n => n.DependentRepoCount)
                .ThenBy(n => n.Label, StringComparer.OrdinalIgnoreCase)
                .ToList();
            int cols = ordered.Count > 8 ? 3 : ordered.Count > 4 ? 2 : 1;
            int rows = (int)Math.Ceiling(ordered.Count / (double)cols);

            for (int i = 0; i < ordered.Count; i++)
            {
                int col = i % cols;
                int row = i / cols;
                double x = 740 + col * 245;
                double y = pkgCursorY + row * pkgRowStep;
                map[ordered[i].Id] = ordered[i] with { DefaultX = x, DefaultY = y };
            }
            pkgCursorY += rows * pkgRowStep + pkgGroupGap;
        }

        // Tier 3: Transitive / Extra Packages parked neatly on outer right grid (repositioned beside parent on expand!)
        var tier3 = nodes.Where(n => n.Kind == GraphNodeKind.Package && n.Tier >= 3)
            .OrderByDescending(n => n.DependentRepoCount)
            .ThenBy(n => n.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (int i = 0; i < tier3.Count; i++)
        {
            int col = i % 3;
            int row = i / 3;
            map[tier3[i].Id] = tier3[i] with { DefaultX = 1560 + col * 240, DefaultY = 66 + row * 62 };
        }

        return (map.Values.ToList(), bands);
    }

    // ==================== LOCAL MANIFEST & STATIC IMPORT PARSERS ====================

    private static bool HasPythonFiles(string dir)
    {
        try
        {
            return File.Exists(Path.Combine(dir, "pyproject.toml")) ||
                   File.Exists(Path.Combine(dir, "requirements.txt")) ||
                   Directory.Exists(Path.Combine(dir, "src")) && Directory.EnumerateFiles(Path.Combine(dir, "src"), "*.py").Any();
        }
        catch { return false; }
    }

    public static IReadOnlyList<string> ExtractPythonDependencies(string projectRoot)
    {
        var deps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. pyproject.toml ([project].dependencies + optional-dependencies)
        var pyproj = Path.Combine(projectRoot, "pyproject.toml");
        if (File.Exists(pyproj))
        {
            try
            {
                var doc = Toml.ToModel(File.ReadAllText(pyproj));
                if (doc.TryGetValue("project", out var projObj) && projObj is TomlTable projTbl)
                {
                    if (projTbl.TryGetValue("dependencies", out var depsObj) && depsObj is TomlArray arr)
                    {
                        foreach (var item in arr.OfType<string>())
                        {
                            var name = ExtractReqBaseName(item);
                            if (!string.IsNullOrEmpty(name)) deps.Add(name);
                        }
                    }
                    if (projTbl.TryGetValue("optional-dependencies", out var optObj) && optObj is TomlTable optTbl)
                    {
                        foreach (var kv in optTbl)
                        {
                            if (kv.Value is TomlArray oArr)
                            {
                                foreach (var item in oArr.OfType<string>())
                                {
                                    var name = ExtractReqBaseName(item);
                                    if (!string.IsNullOrEmpty(name)) deps.Add(name);
                                }
                            }
                        }
                    }
                }
            }
            catch { }
        }

        // 2. requirements*.txt
        try
        {
            foreach (var reqFile in Directory.EnumerateFiles(projectRoot, "requirements*.txt"))
            {
                foreach (var raw in File.ReadLines(reqFile))
                {
                    var line = raw.Split('#')[0].Trim();
                    if (string.IsNullOrWhiteSpace(line) || line.StartsWith('-')) continue;
                    var name = ExtractReqBaseName(line);
                    if (!string.IsNullOrEmpty(name)) deps.Add(name);
                }
            }
        }
        catch { }

        // 3. Lightweight static import scan across src/*.py and root *.py (essential for research ML repos like RSNA!)
        var pyDirs = new[] { Path.Combine(projectRoot, "src"), projectRoot };
        int scannedFiles = 0;
        foreach (var d in pyDirs)
        {
            if (!Directory.Exists(d)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(d, "*.py", SearchOption.TopDirectoryOnly); }
            catch { continue; }

            foreach (var f in files)
            {
                if (++scannedFiles > 40) break;
                try
                {
                    int lineNum = 0;
                    foreach (var line in File.ReadLines(f))
                    {
                        if (++lineNum > 90) break;
                        var m = PyImportRegex().Match(line);
                        if (!m.Success) continue;
                        var rootMod = m.Groups[1].Value;
                        if (ImportToDistributionMap.TryGetValue(rootMod, out var dist) && !string.IsNullOrEmpty(dist))
                            deps.Add(dist);
                    }
                }
                catch { }
            }
        }

        return deps.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static IReadOnlyList<(string Name, string Version)> ExtractDotNetPackages(string projectRoot)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var csproj in Directory.EnumerateFiles(projectRoot, "*.csproj", SearchOption.AllDirectories))
            {
                if (csproj.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    csproj.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    // Prohibit DTD/XXE expansion when parsing potentially untrusted cloned .csproj files
                    var xmlSettings = new XmlReaderSettings
                    {
                        DtdProcessing = DtdProcessing.Prohibit,
                        XmlResolver = null,
                        MaxCharactersFromEntities = 1024
                    };
                    using var stream = File.OpenRead(csproj);
                    using var reader = XmlReader.Create(stream, xmlSettings);
                    var xdoc = XDocument.Load(reader);
                    foreach (var el in xdoc.Descendants("PackageReference"))
                    {
                        var inc = el.Attribute("Include")?.Value?.Trim();
                        var ver = el.Attribute("Version")?.Value?.Trim() ?? el.Element("Version")?.Value?.Trim() ?? "";
                        if (!string.IsNullOrWhiteSpace(inc) && !map.ContainsKey(inc))
                            map[inc] = ver;
                    }
                }
                catch { }
            }
        }
        catch { }
        return map.Select(kv => (kv.Key, kv.Value)).OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static IReadOnlyList<(string Name, string Version)> ExtractNpmPackages(string projectRoot)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pkgJson = Path.Combine(projectRoot, "package.json");
        if (!File.Exists(pkgJson))
        {
            // Check one level down (e.g. frontend/package.json or client/package.json)
            try
            {
                pkgJson = Directory.EnumerateDirectories(projectRoot)
                    .Where(d => !Path.GetFileName(d).Equals("node_modules", StringComparison.OrdinalIgnoreCase) &&
                                !Path.GetFileName(d).StartsWith('.'))
                    .Select(d => Path.Combine(d, "package.json"))
                    .FirstOrDefault(File.Exists) ?? "";
            }
            catch { pkgJson = ""; }
        }
        if (string.IsNullOrEmpty(pkgJson) || !File.Exists(pkgJson)) return Array.Empty<(string, string)>();

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(pkgJson));
            foreach (var section in new[] { "dependencies", "devDependencies" })
            {
                if (!doc.RootElement.TryGetProperty(section, out var obj) || obj.ValueKind != JsonValueKind.Object)
                    continue;
                foreach (var prop in obj.EnumerateObject())
                {
                    // Skip @types/* noise in top-level ecosystem graph so key frameworks stay crisp
                    if (prop.Name.StartsWith("@types/", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!map.ContainsKey(prop.Name))
                        map[prop.Name] = prop.Value.GetString() ?? "";
                }
            }
        }
        catch { }

        // Keep top 12 packages per web project so the canvas stays spacious and crisp
        return map.Select(kv => (kv.Key, kv.Value))
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToList();
    }

    private static string ExtractReqBaseName(string raw)
    {
        var s = raw.Trim();
        int idx = s.IndexOfAny(new[] { ' ', '[', '=', '>', '<', '~', '!', ';' });
        return (idx > 0 ? s[..idx] : s).Trim();
    }

    public static string NormalizePkgName(string name)
        => string.IsNullOrWhiteSpace(name) ? "" : name.Trim().ToLowerInvariant().Replace('_', '-');

    [GeneratedRegex(@"^\s*(?:from|import)\s+([A-Za-z0-9_]+)", RegexOptions.Compiled)]
    private static partial Regex PyImportRegex();
}
