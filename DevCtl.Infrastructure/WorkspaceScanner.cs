using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Persistence;

namespace DevCtl.Infrastructure;

public sealed class WorkspaceScanner
{
    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".venv", "venv", "env", "node_modules", "__pycache__", ".ipynb_checkpoints",
        "bin", "obj", "dist", "build", ".next", ".vercel", "archive", "data", "models", "artifacts"
    };

    private readonly DevCtlConfig _config;
    private readonly GitInspector _git;
    private readonly AntigravityReader _agReader;
    private readonly MlBridgeReader _mlReader;
    private readonly DevCtlStateStore _stateStore;
    private readonly DevCtlDb _db;

    public WorkspaceScanner(DevCtlConfig config, DevCtlStateStore? stateStore = null, DevCtlDb? db = null)
    {
        _config = config;
        _git = new GitInspector();
        _agReader = new AntigravityReader(config.AntigravityDataDir, config.AntigravityConfigDir);
        _mlReader = new MlBridgeReader(config.MlBridgeDbPath);
        _stateStore = stateStore ?? new DevCtlStateStore();
        _db = db ?? new DevCtlDb();
    }

    public async Task<(IReadOnlyList<ProjectInfo> Projects, IReadOnlyList<AntigravityConversation> AllConversations)> ScanAsync(
        CancellationToken ct = default)
    {
        var (projects, convs, _) = await ScanFullAsync(ct).ConfigureAwait(false);
        return (projects, convs);
    }

    public async Task<(IReadOnlyList<ProjectInfo> Projects, IReadOnlyList<AntigravityConversation> AllConversations, IReadOnlyList<MlBridgeRunInfo> AllMlRuns)> ScanFullAsync(
        CancellationToken ct = default)
    {
        var userState = _stateStore.Load();
        var metaMap = _db.GetAllProjectMeta();
        var pinnedSet = new HashSet<string>(userState.PinnedProjects, StringComparer.OrdinalIgnoreCase);
        var archivedSet = new HashSet<string>(userState.ArchivedProjects, StringComparer.OrdinalIgnoreCase);

        var candidatePaths = DiscoverProjectDirectories(_config.DevRoot, maxDepth: 4);
        var agProjectMap = _agReader.ReadProjectPathMap();
        var allConvs = _agReader.ReadAllConversations(topLevelOnly: true);
        var mlRuns = _mlReader.ReadRecentRuns(200);

        var pathToAgId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in agProjectMap)
            pathToAgId[kv.Value] = kv.Key;

        using var sem = new SemaphoreSlim(6);
        var tasks = candidatePaths.Select(async path =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var normPath = Path.GetFullPath(path).TrimEnd('\\');
                var name = Path.GetFileName(normPath);
                var gitStatus = await _git.InspectAsync(normPath, ct).ConfigureAwait(false);
                var stack = DetectStack(normPath);
                var category = DetectCategory(normPath, _config.DevRoot);
                var gov = InspectGovernance(normPath);

                pathToAgId.TryGetValue(normPath, out var agProjId);
                var matchedConvs = MatchConversations(allConvs, normPath, name, agProjId);
                var latestRun = mlRuns.FirstOrDefault(r =>
                    r.Project.Equals(name, StringComparison.OrdinalIgnoreCase));

                userState.ProjectNotes.TryGetValue(name, out var note);
                DateTime? lastOpened = userState.RecentOpenedUtc.TryGetValue(name, out var dt) ? dt : null;
                metaMap.TryGetValue(name, out var meta);
                var trust = meta?.TrustState ?? ProjectTrustState.Untrusted;
                var primaryCluster = !string.IsNullOrWhiteSpace(meta?.PrimaryClusterId) ? meta!.PrimaryClusterId : null;
                var secondaryCluster = !string.IsNullOrWhiteSpace(meta?.SecondaryClusterId) ? meta!.SecondaryClusterId : null;
                var prefGsw = !string.IsNullOrWhiteSpace(meta?.GswProfile) ? meta!.GswProfile : null;

                return new ProjectInfo(
                    Name: name,
                    FullPath: normPath,
                    Category: category,
                    Stack: stack,
                    Git: gitStatus,
                    Governance: gov,
                    Conversations: matchedConvs,
                    LatestMlRun: latestRun,
                    AntigravityProjectId: agProjId,
                    IsPinned: pinnedSet.Contains(name),
                    IsArchived: archivedSet.Contains(name),
                    Note: note ?? "",
                    LastOpenedUtc: lastOpened,
                    TrustState: trust,
                    PrimaryClusterId: primaryCluster,
                    SecondaryClusterId: secondaryCluster,
                    PreferredGswProfile: prefGsw
                );
            }
            finally
            {
                sem.Release();
            }
        });

        var projects = (await Task.WhenAll(tasks).ConfigureAwait(false))
            .OrderBy(p => p.IsArchived)
            .ThenByDescending(p => p.IsPinned)
            .ThenByDescending(p => p.LastOpenedUtc ?? DateTime.MinValue)
            .ThenByDescending(p => p.ConversationCount > 0 || p.Git.DirtyCount > 0)
            .ThenBy(p => p.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return (projects, allConvs, mlRuns);
    }

    public static List<string> DiscoverProjectDirectories(string devRoot, int maxDepth = 4)
    {
        var found = new List<string>();
        if (!Directory.Exists(devRoot)) return found;

        void Walk(string dir, int depth)
        {
            if (depth > maxDepth) return;

            bool isRoot = string.Equals(
                Path.GetFullPath(dir).TrimEnd('\\'),
                Path.GetFullPath(devRoot).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);

            if (!isRoot && IsProjectRoot(dir))
            {
                found.Add(dir);
                return; // Do not descend inside a discovered project root
            }

            IEnumerable<string> subdirs;
            try { subdirs = Directory.EnumerateDirectories(dir); }
            catch { return; }

            foreach (var sub in subdirs)
            {
                var name = Path.GetFileName(sub);
                if (SkipDirs.Contains(name) || name.StartsWith('.')) continue;
                Walk(sub, depth + 1);
            }
        }

        Walk(devRoot, 0);
        return found;
    }

    private static bool IsProjectRoot(string dir)
    {
        if (Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git")))
            return true;
        if (File.Exists(Path.Combine(dir, "AGENTS.md")))
            return true;
        if (File.Exists(Path.Combine(dir, "pyproject.toml")) ||
            File.Exists(Path.Combine(dir, "package.json")) ||
            File.Exists(Path.Combine(dir, "Cargo.toml")) ||
            File.Exists(Path.Combine(dir, "go.mod")))
            return true;
        try
        {
            if (Directory.EnumerateFiles(dir, "*.sln").Any() || Directory.EnumerateFiles(dir, "*.csproj").Any())
                return true;
        }
        catch { }
        return false;
    }

    private static ProjectStack DetectStack(string dir)
    {
        try
        {
            var norm = dir.Replace('\\', '/');
            if (Directory.EnumerateFiles(dir, "*.sln").Any() || Directory.EnumerateFiles(dir, "*.csproj").Any())
                return ProjectStack.DotNet;
            if (File.Exists(Path.Combine(dir, "package.json")))
                return ProjectStack.WebNode;
            if (File.Exists(Path.Combine(dir, ".mlbridge.toml")) ||
                Directory.Exists(Path.Combine(dir, "notebooks")) ||
                Directory.EnumerateFiles(dir, "*.ipynb").Any())
                return ProjectStack.PythonMl;
            if (File.Exists(Path.Combine(dir, "pyproject.toml")) ||
                Directory.EnumerateFiles(dir, "*.py").Any())
                return ProjectStack.PythonMl;
            if (File.Exists(Path.Combine(dir, "Cargo.toml")) ||
                File.Exists(Path.Combine(dir, "go.mod")) ||
                norm.Contains("/systems/", StringComparison.OrdinalIgnoreCase))
                return ProjectStack.Systems;
            if (norm.Contains("/web/", StringComparison.OrdinalIgnoreCase))
                return ProjectStack.WebNode;
        }
        catch { }
        return ProjectStack.Research;
    }

    private static string DetectCategory(string fullPath, string devRoot)
    {
        var rel = Path.GetRelativePath(devRoot, fullPath);
        var parts = rel.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return parts[0].ToLowerInvariant() switch
            {
                "systems" => "Systems",
                "web" => "Web",
                "academic" => "Academic",
                "python" when parts.Length >= 3 && parts[1].Equals("genai", StringComparison.OrdinalIgnoreCase) => "ML & Research",
                "python" => "Python",
                _ => parts[0]
            };
        }
        return "Other";
    }

    private static ProjectGovernance InspectGovernance(string dir)
    {
        return new ProjectGovernance(
            HasGitIgnore: File.Exists(Path.Combine(dir, ".gitignore")),
            HasAgentsMd: File.Exists(Path.Combine(dir, "AGENTS.md")) || File.Exists(Path.Combine(dir, "GEMINI.md")),
            HasPreCommit: File.Exists(Path.Combine(dir, ".pre-commit-config.yaml")),
            HasMlBridgeToml: File.Exists(Path.Combine(dir, ".mlbridge.toml")),
            HasLocalVenv: Directory.Exists(Path.Combine(dir, ".venv")),
            HasTests: Directory.Exists(Path.Combine(dir, "tests")) ||
                      Directory.EnumerateDirectories(dir, "*.Tests").Any()
        );
    }

    private static IReadOnlyList<AntigravityConversation> MatchConversations(
        IReadOnlyList<AntigravityConversation> allConvs,
        string normPath,
        string projectName,
        string? agProjectId)
    {
        var folderTail = "\\" + projectName;
        var projectKey = NormalizeKey(projectName);
        return allConvs.Where(c =>
        {
            if (!string.IsNullOrEmpty(agProjectId) &&
                c.ProjectId.Equals(agProjectId, StringComparison.OrdinalIgnoreCase))
                return true;

            if (string.IsNullOrEmpty(c.NormalizedWorkspacePath))
            {
                if (projectKey.Length >= 7)
                {
                    var titleKey = NormalizeKey(c.Title);
                    if (titleKey.Contains(projectKey, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }

            if (c.NormalizedWorkspacePath.Equals(normPath, StringComparison.OrdinalIgnoreCase) ||
                c.NormalizedWorkspacePath.EndsWith(folderTail, StringComparison.OrdinalIgnoreCase))
                return true;

            var convFolder = Path.GetFileName(c.NormalizedWorkspacePath);
            var convKey = NormalizeKey(convFolder);
            return !string.IsNullOrEmpty(convKey) &&
                   (convKey.Equals(projectKey, StringComparison.OrdinalIgnoreCase) ||
                    (projectKey.Length >= 10 && convKey.StartsWith(projectKey, StringComparison.OrdinalIgnoreCase)));
        }).ToList();
    }

    private static string NormalizeKey(string input)
        => new(input.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
