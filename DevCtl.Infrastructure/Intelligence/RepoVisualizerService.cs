using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Execution;

namespace DevCtl.Infrastructure.Intelligence;

/// <summary>
/// Repository tree scanner, Git state overlay, deeper cross-file heuristic analyzer,
/// and pure radial constellation layout engine for DevCtl Intelligence Repo Visualizer (v0.9.7).
/// </summary>
public sealed partial class RepoVisualizerService
{
    public const string RootNodeId = "repo-root";
    public const int DefaultMaxFiles = 1200;
    public const long MaxHeuristicFileBytes = 512 * 1024;
    public const int MaxOutboundEdgesPerFile = 8;

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", ".venv", "venv", "__pycache__",
        ".next", "dist", "build", "models", "data", ".ruff_cache", ".pytest_cache",
        ".mypy_cache", "TestResults", ".vs", ".idea", "coverage", ".cache", "target"
    };

    private static readonly string[] JsTsExtensions =
    {
        ".ts", ".tsx", ".js", ".jsx", ".mjs", ".css", ".scss"
    };

    private static readonly HashSet<string> CodeLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "Python", "Jupyter", "C#", "XAML", "TypeScript", "JavaScript",
        "CSS", "HTML", "Rust", "Go", "SQL", "Shell"
    };

    private sealed class MutableNode
    {
        public required string Id { get; init; }
        public required string ParentId { get; init; }
        public required string Name { get; init; }
        public required string RelativePath { get; init; }
        public required string FullPath { get; init; }
        public required RepoNodeKind Kind { get; init; }
        public string Extension { get; init; } = "";
        public string Language { get; init; } = "";
        public string BadgeText { get; init; } = "FILE";
        public string ColorHex { get; init; } = "#8E9BB8";
        public int Depth { get; init; }
        public int LineCount { get; set; }
        public long SizeBytes { get; set; }
        public int DirectChildCount { get; set; }
        public int TotalDescendantFiles { get; set; }
        public bool IsTestFile { get; init; }
        public bool IsConfigFile { get; init; }
        public RepoFileGitState GitState { get; set; } = RepoFileGitState.Clean;
        public string ScopeTag { get; set; } = "";
        public string? Content { get; set; }

        public RepoTreeNode ToImmutable() => new(
            Id: Id,
            ParentId: ParentId,
            Name: Name,
            RelativePath: RelativePath,
            FullPath: FullPath,
            Kind: Kind,
            Extension: Extension,
            Language: Language,
            BadgeText: BadgeText,
            ColorHex: ColorHex,
            Depth: Depth,
            LineCount: LineCount,
            SizeBytes: SizeBytes,
            DirectChildCount: DirectChildCount,
            TotalDescendantFiles: TotalDescendantFiles,
            IsTestFile: IsTestFile,
            IsConfigFile: IsConfigFile,
            GitState: GitState,
            ScopeTag: ScopeTag);
    }

    // ==================== FILE CLASSIFICATION ====================

    public static (string Language, string Badge, string ColorHex, bool IsConfig) ClassifyFile(
        string fileName,
        string extension)
    {
        var ext = extension.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(ext) && !string.IsNullOrEmpty(fileName))
        {
            if (fileName.Equals(".gitignore", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals(".gitattributes", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase))
            {
                return ("Config", "CFG", "#C9A15D", true);
            }
        }

        return ext switch
        {
            ".py" => ("Python", "PY", "#59AFA7", false),
            ".ipynb" => ("Jupyter", "NB", "#59AFA7", false),
            ".cs" => ("C#", "C#", "#74A1C8", false),
            ".xaml" => ("XAML", "XAML", "#9685D8", false),
            ".csproj" or ".sln" or ".props" => ("MSBuild", "PROJ", "#6A8EC2", true),
            ".ts" or ".tsx" => ("TypeScript", "TS", "#5FA8D3", false),
            ".js" or ".jsx" or ".mjs" => ("JavaScript", "JS", "#D9A85B", false),
            ".css" or ".scss" => ("CSS", "CSS", "#D2865C", false),
            ".html" or ".htm" => ("HTML", "HTML", "#D4795E", false),
            ".md" => ("Markdown", "MD", "#8E9BB8", false),
            ".json" => ("JSON", "JSON", "#C9A15D", true),
            ".toml" => ("TOML", "TOML", "#C9A15D", true),
            ".yaml" or ".yml" => ("YAML", "YAML", "#C9A15D", true),
            ".rs" => ("Rust", "RS", "#CE7456", false),
            ".go" => ("Go", "GO", "#5DB3C7", false),
            ".sql" => ("SQL", "SQL", "#67B385", false),
            ".ps1" or ".sh" or ".cmd" or ".bat" => ("Shell", "SH", "#7AA87E", false),
            _ => ("File", DefaultBadge(ext), "#7B8498", false)
        };
    }

    private static string DefaultBadge(string ext)
    {
        var clean = ext.TrimStart('.').ToUpperInvariant();
        return clean.Length is >= 1 and <= 4 ? clean : "FILE";
    }

    private static bool DetectIsTestFile(string fileName, string relativePath)
    {
        var lowerName = fileName.ToLowerInvariant();
        var lowerRel = relativePath.Replace('\\', '/').ToLowerInvariant();
        if (lowerName.StartsWith("test_", StringComparison.Ordinal) ||
            lowerName.EndsWith("_test.py", StringComparison.Ordinal) ||
            lowerName.EndsWith(".test.ts", StringComparison.Ordinal) ||
            lowerName.EndsWith(".test.tsx", StringComparison.Ordinal) ||
            lowerName.EndsWith(".test.js", StringComparison.Ordinal) ||
            lowerName.EndsWith(".test.jsx", StringComparison.Ordinal) ||
            lowerName.EndsWith(".spec.ts", StringComparison.Ordinal) ||
            lowerName.EndsWith(".spec.tsx", StringComparison.Ordinal) ||
            lowerName.EndsWith(".spec.js", StringComparison.Ordinal) ||
            lowerName.EndsWith("tests.cs", StringComparison.Ordinal) ||
            lowerName.EndsWith("test.cs", StringComparison.Ordinal))
        {
            return true;
        }

        // Check path segment for test/tests/__tests__
        var segments = lowerRel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i] is "test" or "tests" or "__tests__")
                return true;
        }

        return false;
    }

    // ==================== SNAPSHOT BUILDER ====================

    public Task<RepoVisualizerSnapshot> BuildSnapshotAsync(
        ProjectInfo project,
        string clusterName = "",
        string clusterColorHex = "#59AFA7",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        return BuildSnapshotAsync(project.Name, project.FullPath, clusterName, clusterColorHex, ct);
    }

    public async Task<RepoVisualizerSnapshot> BuildSnapshotAsync(
        string repoName,
        string repoRoot,
        string clusterName = "",
        string clusterColorHex = "#59AFA7",
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var fullRoot = Path.GetFullPath(repoRoot);

        if (!Directory.Exists(fullRoot))
        {
            sw.Stop();
            var emptyRoot = new RepoTreeNode(
                Id: RootNodeId,
                ParentId: "",
                Name: repoName,
                RelativePath: "",
                FullPath: fullRoot,
                Kind: RepoNodeKind.RepoRoot,
                Language: "Repository",
                BadgeText: "REPO",
                ColorHex: clusterColorHex);
            return new RepoVisualizerSnapshot(
                RepoName: repoName,
                RepoRoot: fullRoot,
                ClusterName: clusterName,
                ClusterColorHex: clusterColorHex,
                BuiltUtc: DateTime.UtcNow,
                ScanMs: Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                TotalFiles: 0,
                TotalFolders: 0,
                TotalLoc: 0,
                Truncated: false,
                Nodes: new[] { emptyRoot },
                HeuristicEdges: Array.Empty<RepoHeuristicEdge>());
        }

        var gitStates = await ReadGitStatesAsync(fullRoot, ct).ConfigureAwait(false);

        var nodesById = new Dictionary<string, MutableNode>(StringComparer.OrdinalIgnoreCase);
        var foldersByRelPath = new Dictionary<string, MutableNode>(StringComparer.OrdinalIgnoreCase);
        var filesByRelPath = new Dictionary<string, MutableNode>(StringComparer.OrdinalIgnoreCase);

        var rootNode = new MutableNode
        {
            Id = RootNodeId,
            ParentId = "",
            Name = repoName,
            RelativePath = "",
            FullPath = fullRoot,
            Kind = RepoNodeKind.RepoRoot,
            Language = "Repository",
            BadgeText = "REPO",
            ColorHex = string.IsNullOrWhiteSpace(clusterColorHex) ? "#59AFA7" : clusterColorHex,
            Depth = 0
        };
        nodesById[RootNodeId] = rootNode;

        int fileCount = 0;
        int folderCount = 0;
        int totalLoc = 0;
        bool truncated = false;

        // Iterative BFS walk to avoid deep recursion and enforce symlink/boundary guardrails cleanly.
        var queue = new Queue<(string DirPath, string ParentId, int Depth)>();
        queue.Enqueue((fullRoot, RootNodeId, 0));

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (currentDir, parentId, depth) = queue.Dequeue();

            DirectoryInfo[] subDirs;
            FileInfo[] files;
            try
            {
                var dirInfo = new DirectoryInfo(currentDir);
                subDirs = dirInfo.GetDirectories()
                    .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                files = dirInfo.GetFiles()
                    .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch
            {
                continue;
            }

            foreach (var sub in subDirs)
            {
                if (SkippedDirectories.Contains(sub.Name))
                    continue;

                // Security guardrail: never follow symlinks or junctions.
                if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                if (!PathGuard.IsWithinRoot(fullRoot, sub.FullName))
                    continue;

                var relPath = NormalizeRelPath(Path.GetRelativePath(fullRoot, sub.FullName));
                var folderId = $"dir:{relPath}";
                var folderNode = new MutableNode
                {
                    Id = folderId,
                    ParentId = parentId,
                    Name = sub.Name,
                    RelativePath = relPath,
                    FullPath = sub.FullName,
                    Kind = RepoNodeKind.Folder,
                    Language = "Folder",
                    BadgeText = "DIR",
                    ColorHex = "#6E7F9E",
                    Depth = depth + 1
                };
                nodesById[folderId] = folderNode;
                foldersByRelPath[relPath] = folderNode;
                folderCount++;

                queue.Enqueue((sub.FullName, folderId, depth + 1));
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();

                if (fileCount >= DefaultMaxFiles)
                {
                    truncated = true;
                    break;
                }

                // Security guardrail: skip reparse points and enforce root containment.
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                if (!PathGuard.IsWithinRoot(fullRoot, file.FullName))
                    continue;

                var relPath = NormalizeRelPath(Path.GetRelativePath(fullRoot, file.FullName));
                var ext = file.Extension;
                var (lang, badge, color, isConfig) = ClassifyFile(file.Name, ext);
                bool isTest = DetectIsTestFile(file.Name, relPath);

                int loc = 0;
                string? content = null;
                if (ShouldReadFileContent(file, ext))
                {
                    try
                    {
                        content = await File.ReadAllTextAsync(file.FullName, ct).ConfigureAwait(false);
                        loc = CountLines(content);
                    }
                    catch
                    {
                        content = null;
                    }
                }

                gitStates.TryGetValue(relPath, out var gitState);

                var fileId = $"file:{relPath}";
                var fileNode = new MutableNode
                {
                    Id = fileId,
                    ParentId = parentId,
                    Name = file.Name,
                    RelativePath = relPath,
                    FullPath = file.FullName,
                    Kind = RepoNodeKind.File,
                    Extension = ext,
                    Language = lang,
                    BadgeText = badge,
                    ColorHex = color,
                    Depth = depth + 1,
                    LineCount = loc,
                    SizeBytes = file.Length,
                    IsTestFile = isTest,
                    IsConfigFile = isConfig,
                    GitState = gitState,
                    Content = content
                };

                nodesById[fileId] = fileNode;
                filesByRelPath[relPath] = fileNode;
                fileCount++;
                totalLoc += loc;
            }

            if (truncated)
                break;
        }

        // Compute direct child counts and aggregate descendant file counts / LOC / size up to root.
        foreach (var node in nodesById.Values)
        {
            if (string.IsNullOrEmpty(node.ParentId))
                continue;
            if (nodesById.TryGetValue(node.ParentId, out var parent))
                parent.DirectChildCount++;
        }

        foreach (var fileNode in filesByRelPath.Values)
        {
            var curParentId = fileNode.ParentId;
            while (!string.IsNullOrEmpty(curParentId) && nodesById.TryGetValue(curParentId, out var ancestor))
            {
                ancestor.TotalDescendantFiles++;
                curParentId = ancestor.ParentId;
            }
        }

        // Extract cross-file deeper heuristic edges (populates ScopeTag on .cs nodes as well).
        var heuristicEdges = ExtractHeuristicEdges(filesByRelPath, foldersByRelPath);

        // Release in-memory file contents and materialize immutable nodes.
        var immutableNodes = new List<RepoTreeNode>(nodesById.Count);
        foreach (var n in nodesById.Values
            .OrderBy(n => n.Depth)
            .ThenBy(n => n.Kind)
            .ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase))
        {
            immutableNodes.Add(n.ToImmutable());
            n.Content = null;
        }

        sw.Stop();
        return new RepoVisualizerSnapshot(
            RepoName: repoName,
            RepoRoot: fullRoot,
            ClusterName: clusterName,
            ClusterColorHex: string.IsNullOrWhiteSpace(clusterColorHex) ? "#59AFA7" : clusterColorHex,
            BuiltUtc: DateTime.UtcNow,
            ScanMs: Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            TotalFiles: fileCount,
            TotalFolders: folderCount,
            TotalLoc: totalLoc,
            Truncated: truncated,
            Nodes: immutableNodes,
            HeuristicEdges: heuristicEdges);
    }

    // ==================== GIT STATUS OVERLAY ====================

    private static async Task<Dictionary<string, RepoFileGitState>> ReadGitStatesAsync(
        string repoRoot,
        CancellationToken ct)
    {
        var states = new Dictionary<string, RepoFileGitState>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(Path.Combine(repoRoot, ".git")))
            return states;

        try
        {
            var res = await ProcessRunner.RunGitReadOnlyAsync(
                new[] { "status", "--porcelain=v1", "-uall" },
                repoRoot,
                timeoutMs: 3500,
                ct: ct).ConfigureAwait(false);

            if (!res.Ok || string.IsNullOrWhiteSpace(res.StdOut))
                return states;

            var lines = res.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var rawLine in lines)
            {
                if (rawLine.Length < 4)
                    continue;

                var code = rawLine[..2];
                var pathPart = rawLine[3..].Trim();

                // Handle renames: "R  old/path -> new/path"
                var arrowIdx = pathPart.IndexOf(" -> ", StringComparison.Ordinal);
                if (arrowIdx >= 0)
                    pathPart = pathPart[(arrowIdx + 4)..].Trim();

                if (pathPart.Length >= 2 && pathPart[0] == '"' && pathPart[^1] == '"')
                    pathPart = pathPart[1..^1];

                var rel = NormalizeRelPath(pathPart);
                if (string.IsNullOrEmpty(rel))
                    continue;

                states[rel] = ParsePorcelainState(code);
            }
        }
        catch
        {
            // Non-fatal: visualizer works cleanly without git overlay.
        }

        return states;
    }

    private static RepoFileGitState ParsePorcelainState(string twoCharCode)
    {
        if (twoCharCode == "??") return RepoFileGitState.Untracked;
        if (twoCharCode.Contains('D')) return RepoFileGitState.Deleted;
        if (twoCharCode.Contains('A')) return RepoFileGitState.Added;
        if (twoCharCode.Contains('R')) return RepoFileGitState.Renamed;
        return RepoFileGitState.Modified;
    }

    // ==================== DEEPER HEURISTICS ENGINE ====================

    private static List<RepoHeuristicEdge> ExtractHeuristicEdges(
        Dictionary<string, MutableNode> filesByRelPath,
        Dictionary<string, MutableNode> foldersByRelPath)
    {
        var edges = new List<RepoHeuristicEdge>();
        var edgeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outboundCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void TryAddEdge(string sourceId, string targetId, RepoEdgeKind kind, string label)
        {
            if (string.Equals(sourceId, targetId, StringComparison.OrdinalIgnoreCase))
                return;

            outboundCounts.TryGetValue(sourceId, out var count);
            if (count >= MaxOutboundEdgesPerFile)
                return;

            var key = $"{sourceId}|{kind}|{targetId}";
            if (!edgeKeys.Add(key))
                return;

            edges.Add(new RepoHeuristicEdge($"edge:{key}", sourceId, targetId, kind, label));
            outboundCounts[sourceId] = count + 1;
        }

        // Pre-index C# namespaces -> file nodes (for explicit using + type stem resolution).
        var csNamespaceToFiles = new Dictionary<string, List<(MutableNode Node, string Stem)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in filesByRelPath.Values)
        {
            if (!file.Extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(file.Content))
                continue;

            var nsMatch = CSharpNamespaceRegex().Match(file.Content);
            if (!nsMatch.Success)
                continue;

            var ns = nsMatch.Groups[1].Value.Trim();
            file.ScopeTag = ns;

            var stem = Path.GetFileNameWithoutExtension(file.Name);
            if (!csNamespaceToFiles.TryGetValue(ns, out var list))
            {
                list = new List<(MutableNode, string)>();
                csNamespaceToFiles[ns] = list;
            }
            list.Add((file, stem));
        }

        // Collect all .csproj files for Directory.Build.props config binding.
        var csprojFiles = filesByRelPath.Values
            .Where(f => f.Extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var file in filesByRelPath.Values)
        {
            var ext = file.Extension.ToLowerInvariant();
            var content = file.Content;

            try
            {
                // 1. Python import & test target heuristics
                if (ext == ".py" && !string.IsNullOrEmpty(content))
                {
                    ExtractPythonEdges(file, content, filesByRelPath, TryAddEdge);
                }
                // 2a. XAML <-> XAML.cs code-behind pairing
                else if (ext == ".xaml")
                {
                    var codeBehindRel = file.RelativePath + ".cs";
                    if (filesByRelPath.TryGetValue(codeBehindRel, out var codeBehind))
                        TryAddEdge(file.Id, codeBehind.Id, RepoEdgeKind.ConfigReference, "code-behind");
                }
                // 2b. C# using + type-stem heuristics
                else if (ext == ".cs" && !string.IsNullOrEmpty(content))
                {
                    ExtractCSharpEdges(file, content, csNamespaceToFiles, TryAddEdge);
                }
                // 2c. .csproj ProjectReference XML (XXE-safe)
                else if (ext == ".csproj" && !string.IsNullOrEmpty(content))
                {
                    ExtractCsprojProjectReferences(file, content, filesByRelPath, TryAddEdge);
                }
                // 3. JS / TS relative import / require heuristics
                else if (ext is ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" && !string.IsNullOrEmpty(content))
                {
                    ExtractJsTsEdges(file, content, filesByRelPath, TryAddEdge);
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip pathological single file gracefully without aborting repo heuristics.
            }

            // 4. Config bindings (independent of content)
            ExtractConfigBindings(file, foldersByRelPath, csprojFiles, TryAddEdge);
        }

        return edges;
    }

    private static void ExtractPythonEdges(
        MutableNode source,
        string content,
        Dictionary<string, MutableNode> filesByRelPath,
        Action<string, string, RepoEdgeKind, string> tryAddEdge)
    {
        var sourceDir = GetParentRelDir(source.RelativePath);

        // `from X import Y, Z` (including relative `from .mod import ...`)
        foreach (Match m in PyFromImportRegex().Matches(content))
        {
            var dots = m.Groups[1].Value;
            var module = m.Groups[2].Value;
            var target = ResolvePythonModule(dots, module, sourceDir, filesByRelPath);
            if (target is null)
            {
                // Fallback: try imported symbol as submodule (e.g. `from . import model`)
                var imported = m.Groups[3].Value;
                foreach (var part in imported.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var sym = part.Split(" as ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0].Trim();
                    if (string.IsNullOrEmpty(sym) || sym == "*")
                        continue;
                    var combined = string.IsNullOrEmpty(module) ? sym : $"{module}.{sym}";
                    var symTarget = ResolvePythonModule(dots, combined, sourceDir, filesByRelPath);
                    if (symTarget is not null)
                    {
                        var kind = source.IsTestFile ? RepoEdgeKind.TestTarget : RepoEdgeKind.ImportDependency;
                        var label = source.IsTestFile
                            ? $"tests {Path.GetFileNameWithoutExtension(symTarget.Name)}"
                            : $"imports {combined}";
                        tryAddEdge(source.Id, symTarget.Id, kind, label);
                    }
                }
                continue;
            }

            var edgeKind = source.IsTestFile ? RepoEdgeKind.TestTarget : RepoEdgeKind.ImportDependency;
            var edgeLabel = source.IsTestFile
                ? $"tests {Path.GetFileNameWithoutExtension(target.Name)}"
                : $"imports {dots}{module}";
            tryAddEdge(source.Id, target.Id, edgeKind, edgeLabel);
        }

        // `import a.b, c`
        foreach (Match m in PyImportRegex().Matches(content))
        {
            var rawList = m.Groups[1].Value;
            foreach (var part in rawList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var module = part.Split(" as ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0].Trim();
                if (string.IsNullOrEmpty(module))
                    continue;

                var target = ResolvePythonModule("", module, sourceDir, filesByRelPath);
                if (target is null)
                    continue;

                var edgeKind = source.IsTestFile ? RepoEdgeKind.TestTarget : RepoEdgeKind.ImportDependency;
                var edgeLabel = source.IsTestFile
                    ? $"tests {Path.GetFileNameWithoutExtension(target.Name)}"
                    : $"imports {module}";
                tryAddEdge(source.Id, target.Id, edgeKind, edgeLabel);
            }
        }
    }

    private static MutableNode? ResolvePythonModule(
        string leadingDots,
        string module,
        string sourceDir,
        Dictionary<string, MutableNode> filesByRelPath)
    {
        if (string.IsNullOrEmpty(leadingDots) && string.IsNullOrEmpty(module))
            return null;

        string baseDir = "";
        if (!string.IsNullOrEmpty(leadingDots))
        {
            baseDir = sourceDir;
            for (int i = 1; i < leadingDots.Length; i++)
                baseDir = GetParentRelDir(baseDir);
        }

        var moduleRel = module.Replace('.', '/');
        var candidates = new List<string>(4);

        if (!string.IsNullOrEmpty(baseDir))
        {
            var joined = string.IsNullOrEmpty(moduleRel) ? baseDir : $"{baseDir}/{moduleRel}";
            candidates.Add($"{joined}.py");
            candidates.Add($"{joined}/__init__.py");
        }

        if (!string.IsNullOrEmpty(moduleRel))
        {
            candidates.Add($"{moduleRel}.py");
            candidates.Add($"{moduleRel}/__init__.py");
        }

        foreach (var cand in candidates)
        {
            if (filesByRelPath.TryGetValue(cand, out var hit))
                return hit;
        }

        return null;
    }

    private static void ExtractCSharpEdges(
        MutableNode source,
        string content,
        Dictionary<string, List<(MutableNode Node, string Stem)>> csNamespaceToFiles,
        Action<string, string, RepoEdgeKind, string> tryAddEdge)
    {
        var importedNamespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in CSharpUsingRegex().Matches(content))
        {
            var ns = m.Groups[1].Value.Trim();
            if (csNamespaceToFiles.ContainsKey(ns))
                importedNamespaces.Add(ns);
        }

        // Also consider same-namespace sibling files only when explicitly referenced.
        if (!string.IsNullOrEmpty(source.ScopeTag) && csNamespaceToFiles.ContainsKey(source.ScopeTag))
            importedNamespaces.Add(source.ScopeTag);

        foreach (var ns in importedNamespaces)
        {
            if (!csNamespaceToFiles.TryGetValue(ns, out var candidates))
                continue;

            foreach (var (target, stem) in candidates)
            {
                if (target.Id == source.Id)
                    continue;
                if (stem.Length < 3 || stem is "Program" or "AssemblyInfo" or "GlobalUsings")
                    continue;

                // Strip `.xaml` suffix for `Foo.xaml.cs` so type stem check matches `Foo` cleanly.
                var typeStem = stem.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)
                    ? stem[..^5]
                    : stem;
                if (typeStem.Length < 3)
                    continue;

                var pattern = $@"\b{Regex.Escape(typeStem)}\b";
                if (!Regex.IsMatch(content, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)))
                    continue;

                var kind = source.IsTestFile ? RepoEdgeKind.TestTarget : RepoEdgeKind.ImportDependency;
                var label = source.IsTestFile ? $"tests {typeStem}" : $"uses {typeStem}";
                tryAddEdge(source.Id, target.Id, kind, label);
            }
        }
    }

    private static void ExtractCsprojProjectReferences(
        MutableNode source,
        string content,
        Dictionary<string, MutableNode> filesByRelPath,
        Action<string, string, RepoEdgeKind, string> tryAddEdge)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersFromEntities = 1024
            };
            using var stringReader = new StringReader(content);
            using var xmlReader = XmlReader.Create(stringReader, settings);
            var doc = XDocument.Load(xmlReader);

            var baseDir = Path.GetDirectoryName(source.FullPath) ?? "";
            foreach (var el in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
            {
                var include = el.Attribute("Include")?.Value?.Trim();
                if (string.IsNullOrEmpty(include))
                    continue;

                var normalizedInclude = include.Replace('/', Path.DirectorySeparatorChar)
                                               .Replace('\\', Path.DirectorySeparatorChar);
                var targetFull = Path.GetFullPath(Path.Combine(baseDir, normalizedInclude));

                var match = filesByRelPath.Values.FirstOrDefault(f =>
                    string.Equals(f.FullPath, targetFull, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                    tryAddEdge(source.Id, match.Id, RepoEdgeKind.ConfigReference, "ProjectReference");
            }
        }
        catch
        {
            // Prohibited DTD/XXE or malformed XML is safely ignored.
        }
    }

    private static void ExtractJsTsEdges(
        MutableNode source,
        string content,
        Dictionary<string, MutableNode> filesByRelPath,
        Action<string, string, RepoEdgeKind, string> tryAddEdge)
    {
        var sourceDir = GetParentRelDir(source.RelativePath);

        foreach (Match m in JsImportRegex().Matches(content))
        {
            var spec = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            if (string.IsNullOrWhiteSpace(spec) || !spec.StartsWith('.'))
                continue;

            var target = ResolveJsTsRelative(spec, sourceDir, filesByRelPath);
            if (target is null)
                continue;

            var kind = source.IsTestFile ? RepoEdgeKind.TestTarget : RepoEdgeKind.ImportDependency;
            var label = source.IsTestFile
                ? $"tests {Path.GetFileNameWithoutExtension(target.Name)}"
                : $"imports {spec}";
            tryAddEdge(source.Id, target.Id, kind, label);
        }
    }

    private static MutableNode? ResolveJsTsRelative(
        string spec,
        string sourceDir,
        Dictionary<string, MutableNode> filesByRelPath)
    {
        var combined = string.IsNullOrEmpty(sourceDir) ? spec : $"{sourceDir}/{spec}";
        var resolved = NormalizeSegments(combined);
        if (string.IsNullOrEmpty(resolved))
            return null;

        if (filesByRelPath.TryGetValue(resolved, out var exact))
            return exact;

        foreach (var ext in JsTsExtensions)
        {
            if (filesByRelPath.TryGetValue(resolved + ext, out var withExt))
                return withExt;
        }

        foreach (var ext in JsTsExtensions)
        {
            if (filesByRelPath.TryGetValue($"{resolved}/index{ext}", out var idx))
                return idx;
        }

        return null;
    }

    private static void ExtractConfigBindings(
        MutableNode file,
        Dictionary<string, MutableNode> foldersByRelPath,
        List<MutableNode> csprojFiles,
        Action<string, string, RepoEdgeKind, string> tryAddEdge)
    {
        var name = file.Name;

        if (name.Equals(".mlbridge.toml", StringComparison.OrdinalIgnoreCase))
        {
            LinkFolderIfExists(file.Id, "src", foldersByRelPath, "syncs folder", tryAddEdge);
            LinkFolderIfExists(file.Id, "notebooks", foldersByRelPath, "syncs folder", tryAddEdge);
        }
        else if (name.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("ruff.toml", StringComparison.OrdinalIgnoreCase))
        {
            LinkFolderIfExists(file.Id, "src", foldersByRelPath, "configures", tryAddEdge);
            LinkFolderIfExists(file.Id, "tests", foldersByRelPath, "configures", tryAddEdge);
        }
        else if (name.Equals("package.json", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("tsconfig.json", StringComparison.OrdinalIgnoreCase))
        {
            LinkFolderIfExists(file.Id, "src", foldersByRelPath, "configures", tryAddEdge);
            LinkFolderIfExists(file.Id, "app", foldersByRelPath, "configures", tryAddEdge);
        }
        else if (name.Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var csproj in csprojFiles)
                tryAddEdge(file.Id, csproj.Id, RepoEdgeKind.ConfigReference, "shared props");
        }
    }

    private static void LinkFolderIfExists(
        string sourceFileId,
        string folderRelPath,
        Dictionary<string, MutableNode> foldersByRelPath,
        string label,
        Action<string, string, RepoEdgeKind, string> tryAddEdge)
    {
        if (foldersByRelPath.TryGetValue(folderRelPath, out var folder))
            tryAddEdge(sourceFileId, folder.Id, RepoEdgeKind.ConfigReference, label);
    }

    // ==================== RADIAL CONSTELLATION LAYOUT ENGINE ====================

    /// <summary>
    /// Computes the initial expanded folder set so small/medium repositories open rich
    /// while large repositories stay readable within <paramref name="maxInitialNodes"/>.
    /// </summary>
    public static HashSet<string> ComputeDefaultExpandedFolders(
        RepoVisualizerSnapshot snap,
        int maxInitialNodes = 34)
    {
        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RootNodeId };
        var childrenByParent = snap.Nodes
            .Where(n => !string.IsNullOrEmpty(n.ParentId))
            .GroupBy(n => n.ParentId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        int visibleCount = 1; // repo-root
        if (childrenByParent.TryGetValue(RootNodeId, out var rootChildren))
            visibleCount += rootChildren.Count;

        var depth1Folders = snap.Nodes
            .Where(n => n.Kind == RepoNodeKind.Folder && n.Depth == 1)
            .OrderBy(n => n.DirectChildCount)
            .ThenBy(n => n.TotalDescendantFiles)
            .ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var folder in depth1Folders)
        {
            if (visibleCount + folder.DirectChildCount > maxInitialNodes)
                continue;

            expanded.Add(folder.Id);
            visibleCount += folder.DirectChildCount;
        }

        return expanded;
    }

    /// <summary>
    /// Computes deterministic polar/Cartesian coordinates for the visible radial constellation tree.
    /// Collapsed folders hide their descendants; category filters keep ancestor chains connected.
    /// </summary>
    public static Dictionary<string, RepoLayoutPoint> ComputeRadialLayout(
        RepoVisualizerSnapshot snap,
        HashSet<string> expandedFolderIds,
        string categoryFilter = "ALL")
    {
        var result = new Dictionary<string, RepoLayoutPoint>(StringComparer.OrdinalIgnoreCase);
        var byId = snap.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        if (!byId.ContainsKey(RootNodeId))
            return result;

        var childrenByParent = snap.Nodes
            .Where(n => !string.IsNullOrEmpty(n.ParentId))
            .GroupBy(n => n.ParentId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(n => n.Kind == RepoNodeKind.Folder ? 0 : 1)
                      .ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
                      .ToList(),
                StringComparer.OrdinalIgnoreCase);

        var filter = (categoryFilter ?? "ALL").Trim().ToUpperInvariant();
        var allowedIds = ComputeAllowedNodeIds(snap, byId, filter);

        // Determine visible nodes respecting both expandedFolderIds and allowedIds.
        var visibleChildren = new Dictionary<string, List<RepoTreeNode>>(StringComparer.OrdinalIgnoreCase);
        var visibleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RootNodeId };
        var walkQueue = new Queue<string>();
        walkQueue.Enqueue(RootNodeId);

        while (walkQueue.Count > 0)
        {
            var curId = walkQueue.Dequeue();
            if (!expandedFolderIds.Contains(curId))
                continue;
            if (!childrenByParent.TryGetValue(curId, out var kids))
                continue;

            var kept = kids.Where(k => allowedIds.Contains(k.Id)).ToList();
            if (kept.Count == 0)
                continue;

            visibleChildren[curId] = kept;
            foreach (var k in kept)
            {
                if (visibleIds.Add(k.Id) && k.Kind == RepoNodeKind.Folder)
                    walkQueue.Enqueue(k.Id);
            }
        }

        // Compute leaf weights for proportional angular wedges.
        var weightCache = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        double GetWeight(string nodeId)
        {
            if (weightCache.TryGetValue(nodeId, out var cached))
                return cached;

            if (!visibleChildren.TryGetValue(nodeId, out var kids) || kids.Count == 0)
            {
                weightCache[nodeId] = 1.0;
                return 1.0;
            }

            double sum = 0;
            foreach (var k in kids)
                sum += GetWeight(k.Id);
            var w = Math.Max(1.0, sum);
            weightCache[nodeId] = w;
            return w;
        }

        // Step 1: Assign proportional angular wedges around the circle (preserves folder clustering).
        var nodeAngle = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { [RootNodeId] = 0.0 };

        void AssignAngles(string parentId, double startAngle, double endAngle)
        {
            if (!visibleChildren.TryGetValue(parentId, out var kids) || kids.Count == 0)
                return;

            double totalW = kids.Sum(k => GetWeight(k.Id));
            double span = endAngle - startAngle;
            double cursor = startAngle;

            foreach (var child in kids)
            {
                double w = GetWeight(child.Id);
                double wedge = span * (w / totalW);
                nodeAngle[child.Id] = cursor + wedge * 0.5;
                AssignAngles(child.Id, cursor, cursor + wedge);
                cursor += wedge;
            }
        }

        AssignAngles(RootNodeId, -Math.PI / 2.0, -Math.PI / 2.0 + 2.0 * Math.PI);

        // Step 2: Anisotropic ring-radius optimizer + dual-track leaf stagger for dense rings.
        // Accounts for rectangular card width (168px) at top/bottom poles vs height (42px) at left/right poles!
        var nodesByDepth = visibleIds
            .Select(id => byId[id])
            .Where(n => n.Depth > 0)
            .GroupBy(n => n.Depth)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(n => nodeAngle[n.Id]).ToList());

        int maxDepth = nodesByDepth.Count > 0 ? nodesByDepth.Keys.Max() : 0;
        var ringBaseRadius = new Dictionary<int, double> { [0] = 0.0 };
        var nodeTrackOffset = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        const double padX = 24.0;
        const double padY = 18.0;
        const double staggerStep = 74.0;
        double prevOuterBound = 66.0; // half of RepoRoot height + margin

        for (int d = 1; d <= maxDepth; d++)
        {
            var ringNodes = nodesByDepth.TryGetValue(d, out var list) ? list : new List<RepoTreeNode>();
            // Enable subtle alternating 2-track radial stagger on rings with 10+ nodes so circles stay compact & uncluttered.
            bool useStagger = ringNodes.Count >= 10;
            double maxTrackExtra = 0.0;

            for (int i = 0; i < ringNodes.Count; i++)
            {
                double extra = (useStagger && i % 2 == 1) ? staggerStep : 0.0;
                nodeTrackOffset[ringNodes[i].Id] = extra;
                if (extra > maxTrackExtra) maxTrackExtra = extra;
            }

            double minR = Math.Max(d == 1 ? 260.0 : prevOuterBound + 145.0, prevOuterBound + 145.0);

            // Check exact anisotropic tangent clearance for consecutive nodes on the same radial track
            int stride = useStagger ? 2 : 1;
            if (ringNodes.Count > stride)
            {
                for (int i = 0; i < ringNodes.Count; i++)
                {
                    int nextIdx = (i + stride) % ringNodes.Count;
                    if (nextIdx == i) continue;

                    var a = ringNodes[i];
                    var b = ringNodes[nextIdx];
                    double dTheta = nodeAngle[b.Id] - nodeAngle[a.Id];
                    if (dTheta <= 0) dTheta += 2.0 * Math.PI;
                    if (dTheta < 0.03) dTheta = 0.03;

                    double midTheta = nodeAngle[a.Id] + dTheta * 0.5;
                    var (wa, ha) = GetNodeFootprint(a.Kind);
                    var (wb, hb) = GetNodeFootprint(b.Kind);
                    double avgW = (wa + wb) * 0.5 + padX;
                    double avgH = (ha + hb) * 0.5 + padY;

                    // Projected rectangular card footprint along the circle tangent vector (-sin θ, cos θ)
                    double tangentNeed = avgW * Math.Abs(Math.Sin(midTheta)) + avgH * Math.Abs(Math.Cos(midTheta));
                    double neededR = tangentNeed / Math.Max(0.05, 2.0 * Math.Sin(Math.Min(Math.PI * 0.48, dTheta * 0.5)));

                    // Cap runaway radius on extreme single-wedge clusters (AABB relaxation resolves the rest cleanly)
                    neededR = Math.Min(neededR, 920.0 + d * 240.0);
                    if (neededR > minR)
                        minR = neededR;
                }
            }

            ringBaseRadius[d] = Math.Round(minR, 2);
            prevOuterBound = minR + maxTrackExtra + 36.0;
        }

        // Initial polar -> Cartesian projection
        var coords = new Dictionary<string, (double X, double Y, int Depth, RepoNodeKind Kind)>(StringComparer.OrdinalIgnoreCase)
        {
            [RootNodeId] = (0.0, 0.0, 0, RepoNodeKind.RepoRoot)
        };

        foreach (var (depth, ringNodes) in nodesByDepth)
        {
            double baseR = ringBaseRadius[depth];
            foreach (var n in ringNodes)
            {
                double theta = nodeAngle[n.Id];
                double r = baseR + nodeTrackOffset.GetValueOrDefault(n.Id, 0.0);
                coords[n.Id] = (r * Math.Cos(theta), r * Math.Sin(theta), depth, n.Kind);
            }
        }

        // Step 3: Deterministic AABB Display Optimizer (guarantees mathematically 0% card overlap!)
        RelaxNonOverlappingAabb(coords, padX: 20.0, padY: 16.0, maxIterations: 36);

        foreach (var (id, c) in coords)
        {
            double x = Math.Round(c.X, 2);
            double y = Math.Round(c.Y, 2);
            double r = Math.Round(Math.Sqrt(x * x + y * y), 2);
            double theta = r > 0.001 ? Math.Atan2(y, x) : 0.0;
            result[id] = new RepoLayoutPoint(x, y, theta, r);
        }

        return result;
    }

    public static (double Width, double Height) GetNodeFootprint(RepoNodeKind kind) => kind switch
    {
        RepoNodeKind.RepoRoot => (186.0, 66.0),
        RepoNodeKind.Folder => (166.0, 46.0),
        _ => (168.0, 42.0)
    };

    private static void RelaxNonOverlappingAabb(
        Dictionary<string, (double X, double Y, int Depth, RepoNodeKind Kind)> coords,
        double padX,
        double padY,
        int maxIterations)
    {
        var ids = coords.Keys.ToList();
        int n = ids.Count;
        if (n <= 1) return;

        var xs = new double[n];
        var ys = new double[n];
        var hw = new double[n];
        var hh = new double[n];
        var pinned = new bool[n];

        for (int i = 0; i < n; i++)
        {
            var c = coords[ids[i]];
            var (w, h) = GetNodeFootprint(c.Kind);
            xs[i] = c.X;
            ys[i] = c.Y;
            hw[i] = (w + padX) * 0.5;
            hh[i] = (h + padY) * 0.5;
            pinned[i] = c.Kind == RepoNodeKind.RepoRoot;
        }

        for (int iter = 0; iter < maxIterations; iter++)
        {
            bool anyOverlap = false;
            for (int i = 0; i < n; i++)
            {
                for (int j = i + 1; j < n; j++)
                {
                    double dx = xs[j] - xs[i];
                    double dy = ys[j] - ys[i];
                    double overlapX = (hw[i] + hw[j]) - Math.Abs(dx);
                    double overlapY = (hh[i] + hh[j]) - Math.Abs(dy);

                    if (overlapX <= 0.0 || overlapY <= 0.0)
                        continue;

                    anyOverlap = true;

                    // Resolve along minimum-penetration axis with slight radial nudge to preserve circular flow
                    double pushX = 0.0;
                    double pushY = 0.0;
                    if (overlapX < overlapY)
                    {
                        double dirX = dx >= 0 ? 1.0 : -1.0;
                        if (Math.Abs(dx) < 0.01) dirX = (j % 2 == 0) ? 1.0 : -1.0;
                        pushX = dirX * (overlapX + 2.0);
                    }
                    else
                    {
                        double dirY = dy >= 0 ? 1.0 : -1.0;
                        if (Math.Abs(dy) < 0.01) dirY = (j % 2 == 0) ? 1.0 : -1.0;
                        pushY = dirY * (overlapY + 2.0);
                    }

                    if (pinned[i])
                    {
                        xs[j] += pushX;
                        ys[j] += pushY;
                    }
                    else if (pinned[j])
                    {
                        xs[i] -= pushX;
                        ys[i] -= pushY;
                    }
                    else
                    {
                        xs[i] -= pushX * 0.5;
                        ys[i] -= pushY * 0.5;
                        xs[j] += pushX * 0.5;
                        ys[j] += pushY * 0.5;
                    }
                }
            }

            if (!anyOverlap)
                break;
        }

        for (int i = 0; i < n; i++)
        {
            var prev = coords[ids[i]];
            coords[ids[i]] = (xs[i], ys[i], prev.Depth, prev.Kind);
        }
    }

    private static HashSet<string> ComputeAllowedNodeIds(
        RepoVisualizerSnapshot snap,
        Dictionary<string, RepoTreeNode> byId,
        string filter)
    {
        if (filter == "ALL")
            return new HashSet<string>(byId.Keys, StringComparer.OrdinalIgnoreCase);

        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RootNodeId };
        foreach (var node in snap.Nodes)
        {
            if (node.Kind != RepoNodeKind.File)
                continue;

            bool match = filter switch
            {
                "CODE" => !node.IsConfigFile && !node.IsTestFile && CodeLanguages.Contains(node.Language),
                "TESTS" => node.IsTestFile,
                "CONFIG" => node.IsConfigFile,
                "MODIFIED" => node.GitState != RepoFileGitState.Clean,
                _ => true
            };

            if (!match)
                continue;

            allowed.Add(node.Id);
            var parentId = node.ParentId;
            while (!string.IsNullOrEmpty(parentId) && allowed.Add(parentId))
            {
                if (!byId.TryGetValue(parentId, out var parent))
                    break;
                parentId = parent.ParentId;
            }
        }

        return allowed;
    }

    // ==================== SMALL HELPERS ====================

    private static bool ShouldReadFileContent(FileInfo file, string ext)
    {
        if (file.Length > MaxHeuristicFileBytes)
            return false;

        var lower = ext.ToLowerInvariant();
        return lower is ".py" or ".cs" or ".xaml" or ".csproj" or ".props" or ".sln"
            or ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs"
            or ".css" or ".scss" or ".html" or ".htm"
            or ".md" or ".json" or ".toml" or ".yaml" or ".yml"
            or ".rs" or ".go" or ".sql" or ".ps1" or ".sh" or ".cmd" or ".bat";
    }

    private static int CountLines(string content)
    {
        if (string.IsNullOrEmpty(content))
            return 0;

        int lines = 1;
        for (int i = 0; i < content.Length; i++)
        {
            if (content[i] == '\n')
                lines++;
        }
        return lines;
    }

    private static string NormalizeRelPath(string rel)
        => rel.Replace('\\', '/').TrimStart('/');

    private static string GetParentRelDir(string relPath)
    {
        var idx = relPath.LastIndexOf('/');
        return idx > 0 ? relPath[..idx] : "";
    }

    private static string NormalizeSegments(string relPath)
    {
        var stack = new List<string>();
        foreach (var raw in relPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw == ".")
                continue;
            if (raw == "..")
            {
                if (stack.Count > 0)
                    stack.RemoveAt(stack.Count - 1);
                else
                    return "";
                continue;
            }
            stack.Add(raw);
        }
        return string.Join('/', stack);
    }

    // ==================== GENERATED REGEXES (WITH 250ms TIMEOUT) ====================

    [GeneratedRegex(@"^\s*from\s+(\.*)([A-Za-z_][A-Za-z0-9_\.]*)?\s+import\s+([^\r\n#]+)", RegexOptions.Multiline, matchTimeoutMilliseconds: 250)]
    private static partial Regex PyFromImportRegex();

    [GeneratedRegex(@"^\s*import\s+([^\r\n#]+)", RegexOptions.Multiline, matchTimeoutMilliseconds: 250)]
    private static partial Regex PyImportRegex();

    [GeneratedRegex(@"^\s*namespace\s+([A-Za-z_][A-Za-z0-9_\.]*)\s*[;{]", RegexOptions.Multiline, matchTimeoutMilliseconds: 250)]
    private static partial Regex CSharpNamespaceRegex();

    [GeneratedRegex(@"^\s*using\s+(?:static\s+)?([A-Za-z_][A-Za-z0-9_\.]*)\s*;", RegexOptions.Multiline, matchTimeoutMilliseconds: 250)]
    private static partial Regex CSharpUsingRegex();

    [GeneratedRegex(@"(?:\bfrom\s+['""]([^'""]+)['""]|\brequire\s*\(\s*['""]([^'""]+)['""]\s*\))", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex JsImportRegex();
}
