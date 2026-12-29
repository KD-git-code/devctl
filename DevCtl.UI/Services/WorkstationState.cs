using System.IO;
using DevCtl.Core.Commands;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Commands;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Integrations;
using DevCtl.Infrastructure.Intelligence;
using DevCtl.Infrastructure.Meridian;
using DevCtl.Infrastructure.Persistence;
using DevCtl.UI.Controls;

namespace DevCtl.UI.Services;

public enum WorkspaceIdentity
{
    Forge,
    Vector,
    Meridian
}

/// <summary>
/// Central DI-managed application state & coordinator shared across all modular MVVM views.
/// Unifies CommandRegistry, OperationExecutor, incremental project updates, and live context tracking.
/// </summary>
public sealed class WorkstationState
{
    public DevCtlConfig Config { get; private set; }
    public DevCtlStateStore StateStore { get; }
    public DevCtlDb Db { get; }
    public DevCtlCacheService Cache { get; }
    public BuildCacheService BuildCaches { get; }
    public WorkstationViewState ViewState { get; } = new();
    public GswService Gsw { get; }
    public ConnectorRegistryService ConnectorRegistry { get; private set; }
    public ICommandRegistry Commands { get; }
    public OperationExecutor Operations { get; }
    public PythonEnvService PythonEnvs { get; } = new();
    public ScopedVenvService ScopedVenvs { get; } = new();
    public KaggleConnectorService Kaggle { get; } = new();
    public ToolchainInspectorService Toolchain { get; } = new();
    public DependencyGraphService GraphBuilder { get; } = new();
    public RepoVisualizerService RepoVisualizer { get; } = new();
    public OsvAdvisoryService Osv { get; } = new();
    public WorkstationAutoUpdater AutoUpdater { get; }

    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _gitSummaryGate = new(1, 1);

    private string _auditFingerprint = "";
    private string _mlRunsFingerprint = "";
    private string _convsFingerprint = "";

    public long AuditVersion { get; private set; } = 1;
    public long MlRunsVersion { get; private set; } = 1;
    public long ConversationsVersion { get; private set; } = 1;

    public IReadOnlyList<ConnectorDescriptor> Connectors { get; private set; } = Array.Empty<ConnectorDescriptor>();
    public GitIdentityMode GitIdentityMode { get; private set; } = GitIdentityMode.Gsw;

    public IReadOnlyList<ProjectClusterDefinition> Clusters { get; private set; } = ClusterCatalog.BuiltInDefaults();
    public Dictionary<string, OutdatedPackageInfo> OutdatedPythonPackages { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<ProjectInfo> Projects { get; private set; } = Array.Empty<ProjectInfo>();
    public IReadOnlyList<AntigravityConversation> Conversations { get; private set; } = Array.Empty<AntigravityConversation>();
    public IReadOnlyList<MlBridgeRunInfo> MlRuns { get; private set; } = Array.Empty<MlBridgeRunInfo>();
    public IReadOnlyList<AuditLogEntry> AuditEntries { get; private set; } = Array.Empty<AuditLogEntry>();
    public SystemHealthSnapshot? Health { get; private set; }
    public WorkspaceCacheReport? CacheReport { get; private set; }
    public int CachedPrimaryVenvPackageCount { get; private set; }

    public string ActiveRoute { get; private set; } = "Dashboard";
    public ProjectInfo? ActiveProject { get; private set; }

    public event Action? StateChanged;
    public event Action<string, ToastKind, int, string?, Action?>? ToastRequested;
    public event Action<ProjectInfo, string?>? OpenProjectWorkspaceRequested;
    public event Action<string>? NavigateRequested;
    public event Action<string, string?>? NavigateWithTabRequested;
    public event Action? OpenNewProjectWizardRequested;
    public event Action<string?>? OpenCloneRepoWizardRequested;
    public event Action? OpenOnboardingWizardRequested;
    public event Action<string>? OperationDrawerRevealRequested;

    public Func<PermissionPromptRequest, PermissionPromptOutcome>? PermissionPrompter
    {
        get => Operations.PermissionPrompter;
        set => Operations.PermissionPrompter = value;
    }

    public WorkstationState(
        DevCtlConfig config,
        DevCtlStateStore stateStore,
        DevCtlDb db,
        DevCtlCacheService cache,
        BuildCacheService buildCaches,
        GswService gsw,
        ICommandRegistry commands,
        OperationExecutor operations)
    {
        Config = config;
        StateStore = stateStore;
        Db = db;
        Cache = cache;
        BuildCaches = buildCaches;
        Gsw = gsw;
        ConnectorRegistry = new ConnectorRegistryService(config, db);
        Commands = commands;
        Operations = operations;
        GitIdentityMode = Db.GetGitIdentityMode();
        Connectors = ConnectorRegistry.InspectAll();
        AutoUpdater = new WorkstationAutoUpdater(this, StateStore.Load().AutoUpdaterEnabled);
        AutoUpdater.TelemetrySampled += sample => ViewState.AddTelemetrySample(sample);

        // Warm L1 state immediately from L2 SQLite cache if present (instant 0ms cold-start values)
        Clusters = Db.GetClusters();
        if (Cache.TryGet<WorkspaceCacheReport>("workspace.buildcache", out var cachedReport, out _))
            CacheReport = cachedReport;
        if (Cache.TryGet<int>("workspace.venv.pkgcount", out var cachedPkgs, out _))
            CachedPrimaryVenvPackageCount = cachedPkgs;
        if (Cache.TryGet<Dictionary<string, OutdatedPackageInfo>>("meridian.pyenvs.outdated", out var cachedOutdated, out _) && cachedOutdated is not null)
            OutdatedPythonPackages = new Dictionary<string, OutdatedPackageInfo>(cachedOutdated, StringComparer.OrdinalIgnoreCase);

        Operations.OnTrustUpdated = (proj, trust) =>
        {
            ReplaceProject(proj with { TrustState = trust });
            UpdateAuditEntriesIfChanged(Db.ReadAuditLog(150));
            StateChanged?.Invoke();
        };

        BuiltInCommands.RegisterAll(Commands, Config, Gsw, Db, new CommandHostHooks(
            GetProjects: () => Projects,
            RefreshWorkspaceAsync: () => RefreshAllAsync(silent: true),
            Navigate: route => NavigateRequested?.Invoke(route),
            OpenProject: proj => RequestOpenProject(proj),
            OpenNewProjectWizard: () => OpenNewProjectWizardRequested?.Invoke(),
            SetTrust: (proj, trust) => SetTrust(proj, trust),
            TogglePin: proj => TogglePin(proj),
            ToggleArchive: proj => ToggleArchive(proj),
            CancelAllOperations: () => Operations.CancelAllRunning(),
            ClearCompletedOperations: () => Operations.ClearCompleted(),
            OpenCloneRepoWizard: () => OpenCloneRepoWizardRequested?.Invoke(null),
            GetConfig: () => Config
        ));
    }

    public void SetActiveContext(string route, ProjectInfo? project = null)
    {
        ActiveRoute = route;
        ActiveProject = project;
    }

    public void NotifyToast(string msg, ToastKind kind = ToastKind.Info, int ms = 2600, string? actionLabel = null, Action? action = null)
        => ToastRequested?.Invoke(msg, kind, ms, actionLabel, action);

    public void RequestOpenProject(ProjectInfo project, string? initialTab = null)
    {
        StateStore.RecordOpen(project.Name);
        OpenProjectWorkspaceRequested?.Invoke(project, initialTab);
    }

    public void RequestNavigate(string route, string? tab = null)
    {
        if (!string.IsNullOrWhiteSpace(tab))
            NavigateWithTabRequested?.Invoke(route, tab);
        else
            NavigateRequested?.Invoke(route);
    }

    public void RequestOpenCloneWizard(string? defaultScope = null) => OpenCloneRepoWizardRequested?.Invoke(defaultScope);

    public void RequestOpenOnboardingWizard() => OpenOnboardingWizardRequested?.Invoke();

    public PermissionPromptOutcome AskPermission(PermissionPromptRequest req)
        => Operations.PermissionPrompter?.Invoke(req) ?? PermissionPromptOutcome.Cancelled;

    public async Task<(OperationSnapshot? Operation, CommandExecutionResult Result)> ExecuteCommandAsync(
        string commandId,
        Dictionary<string, string>? parameters = null,
        ProjectInfo? targetProject = null,
        Action<string>? onLine = null,
        bool revealDrawerOnTracked = true,
        bool silentToast = false,
        CancellationToken ct = default)
    {
        var proj = targetProject ?? ActiveProject;
        if (proj is not null)
        {
            // Ensure latest project snapshot (including updated trust state)
            proj = FindProject(proj.FullPath) ?? proj;
        }

        var desc = Commands.Get(commandId);
        var ctx = new CommandExecutionContext
        {
            ActiveProject = proj,
            ActiveRoute = ActiveRoute,
            Parameters = parameters is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(parameters, StringComparer.OrdinalIgnoreCase),
            EmitLine = onLine
        };

        if (revealDrawerOnTracked && desc?.TrackInOperations == true)
            OperationDrawerRevealRequested?.Invoke(commandId);

        var (op, result) = await Operations.ExecuteAsync(commandId, ctx, promptOnMutating: true, externalCt: ct);

        if (result.Ok)
        {
            if (commandId.Equals("cache.clean-repo", StringComparison.OrdinalIgnoreCase))
            {
                Cache.InvalidatePrefix("workspace.buildcache");
                _ = RefreshBuildCacheReportAsync(force: true);
            }
            else if (commandId.StartsWith("uv.", StringComparison.OrdinalIgnoreCase))
            {
                PythonEnvs.InvalidateCache();
                Cache.InvalidatePrefix("meridian.pyenvs");
                Cache.InvalidatePrefix("workspace.venv.");
                Cache.InvalidatePrefix("intelligence.graph");
            }
            else if (commandId.StartsWith("mlbridge.", StringComparison.OrdinalIgnoreCase))
            {
                Cache.InvalidatePrefix("meridian.kaggle");
            }
        }

        if (result.RequestGitRefresh && proj is not null)
            await RefreshSingleProjectGitAsync(proj);
        else if (result.RequestFullRefresh)
            await RefreshAllAsync(silent: true);
        else if (op is not null)
            ReloadAuditOnly();

        if (!silentToast && !string.IsNullOrWhiteSpace(result.Summary) && desc?.Category != "Navigation")
        {
            var kind = result.Cancelled ? ToastKind.Warning
                : result.Ok ? ToastKind.Success
                : ToastKind.Danger;
            NotifyToast(result.Summary, kind, result.Ok ? 2400 : 3400);
        }

        return (op, result);
    }

    public async Task RefreshAllAsync(bool silent = false)
    {
        if (!await _refreshGate.WaitAsync(0))
            return; // Coalesce overlapping refreshes cleanly (zero duplicate git storms!)
        try
        {
            var scanner = new WorkspaceScanner(Config, StateStore, Db);
            var healthSvc = new SystemHealthService(Config, db: Db);

            Clusters = await Task.Run(() => Db.GetClusters());
            GitIdentityMode = Db.GetGitIdentityMode();
            Connectors = await Task.Run(() => ConnectorRegistry.InspectAll());
            Health = await Task.Run(() => healthSvc.CaptureAsync(null));
            UpdateAuditEntriesIfChanged(await Task.Run(() => Db.ReadAuditLog(150)));
            StateChanged?.Invoke();

            var (projects, convs, mlRuns) = await Task.Run(() => scanner.ScanFullAsync());
            var fullHealth = await Task.Run(() => healthSvc.CaptureAsync(projects));

            Projects = projects;
            if (ActiveProject is not null)
                ActiveProject = FindProject(ActiveProject.FullPath) ?? ActiveProject;
            UpdateConversationsIfChanged(convs);
            UpdateMlRunsIfChanged(mlRuns);
            Health = fullHealth;
            UpdateAuditEntriesIfChanged(await Task.Run(() => Db.ReadAuditLog(150)));
            StateChanged?.Invoke();

            if (!silent)
                NotifyToast($"Synced {projects.Count(p => !p.IsArchived)} active repositories · {convs.Count} AG chats", ToastKind.Success, 2200);

            _ = RefreshBackgroundKpisAsync();
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public void RefreshConnectors()
    {
        GitIdentityMode = Db.GetGitIdentityMode();
        Connectors = ConnectorRegistry.InspectAll();
        StateChanged?.Invoke();
    }

    public bool IsConnectorOperational(string connectorId)
        => Connectors.FirstOrDefault(c => c.Id.Equals(connectorId, StringComparison.OrdinalIgnoreCase))?.IsOperational
           ?? ConnectorRegistry.IsOperational(connectorId);

    public void SetConnectorEnabled(string connectorId, bool enabled)
    {
        Db.SetConnectorEnabled(connectorId, enabled);
        if (connectorId.Equals(ConnectorIds.Gsw, StringComparison.OrdinalIgnoreCase))
            Db.SetGitIdentityMode(enabled ? GitIdentityMode.Gsw : GitIdentityMode.NativeGcm);
        RefreshConnectors();
        AutoUpdater.ReloadWatchersIfEnabled();
        NotifyToast($"{connectorId} connector {(enabled ? "enabled" : "disabled")}", ToastKind.Info, 2200);
    }

    public void SetGitIdentityMode(GitIdentityMode mode)
    {
        Db.SetGitIdentityMode(mode);
        Db.SetConnectorEnabled(ConnectorIds.Gsw, mode == GitIdentityMode.Gsw);
        RefreshConnectors();
        NotifyToast(mode == GitIdentityMode.NativeGcm
            ? "Switched to Native Git Credential Manager (GCM)"
            : "Switched to DevCtl gsw Multi-Account Manager", ToastKind.Success, 2600);
    }

    public async Task<(bool Ok, string Message)> UpdateWorkspaceRootsAsync(string newDevRoot, string? newVaultsRoot = null)
    {
        var cleanDev = (newDevRoot ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanDev) || cleanDev.Any(char.IsControl) || cleanDev.StartsWith(@"\\", StringComparison.Ordinal))
            return (false, "Workspace root must be a valid local directory path.");

        string fullDev;
        try { fullDev = Path.GetFullPath(cleanDev); }
        catch { return (false, "Invalid workspace root path."); }

        if (!Directory.Exists(fullDev))
            return (false, "Workspace root directory does not exist.");

        var root = Path.GetPathRoot(fullDev);
        if (!string.IsNullOrEmpty(root) &&
            fullDev.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Equals(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            return (false, "Blocked: cannot set a bare drive root as workspace root.");

        string? fullVaults = null;
        if (!string.IsNullOrWhiteSpace(newVaultsRoot))
        {
            var cleanVaults = newVaultsRoot.Trim();
            if (cleanVaults.Any(char.IsControl) || cleanVaults.StartsWith(@"\\", StringComparison.Ordinal))
                return (false, "Vaults root must be a valid local path.");
            try { fullVaults = Path.GetFullPath(cleanVaults); }
            catch { return (false, "Invalid vaults root path."); }
        }

        Db.SetConfiguredDevRoot(fullDev);
        if (fullVaults is not null)
            Db.SetConfiguredVaultsRoot(fullVaults);

        Config = DevCtlConfig.CreateDefault(Db.GetConfiguredDevRoot(), Db.GetConfiguredVaultsRoot());
        ConnectorRegistry = new ConnectorRegistryService(Config, Db);
        Cache.InvalidatePrefix("workspace.");
        Cache.InvalidatePrefix("intelligence.graph");
        AutoUpdater.ReloadWatchersIfEnabled();
        await RefreshAllAsync(silent: true);
        return (true, $"Workspace root updated to {Config.DevRoot}");
    }

    public async Task ReloadAfterOnboardingAsync()
    {
        Config = DevCtlConfig.CreateDefault(Db.GetConfiguredDevRoot(), Db.GetConfiguredVaultsRoot());
        ConnectorRegistry = new ConnectorRegistryService(Config, Db);
        GitIdentityMode = Db.GetGitIdentityMode();
        Clusters = Db.GetClusters();
        Cache.InvalidatePrefix("workspace.");
        Cache.InvalidatePrefix("intelligence.graph");
        Cache.InvalidatePrefix("meridian.");
        AutoUpdater.ReloadWatchersIfEnabled();
        await RefreshAllAsync(silent: true);
    }

    public void ReloadClusters()
    {
        Clusters = Db.GetClusters();
        Cache.InvalidatePrefix("intelligence.graph");
        StateChanged?.Invoke();
    }

    public ProjectClusterDefinition ResolveCluster(string? clusterId)
    {
        if (!string.IsNullOrWhiteSpace(clusterId))
        {
            var match = Clusters.FirstOrDefault(c => c.Id.Equals(clusterId, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return Clusters.FirstOrDefault() ?? ClusterCatalog.BuiltInDefaults()[0];
    }

    public void SetProjectClusters(ProjectInfo proj, string primaryClusterId, string? secondaryClusterId)
    {
        var sec = string.IsNullOrWhiteSpace(secondaryClusterId) || secondaryClusterId.Equals(primaryClusterId, StringComparison.OrdinalIgnoreCase)
            ? null
            : secondaryClusterId.Trim().ToLowerInvariant();
        Db.SetProjectClusters(proj.Name, proj.FullPath, primaryClusterId, sec);
        Cache.InvalidatePrefix("intelligence.graph");
        ReplaceProject(proj with { PrimaryClusterId = primaryClusterId, SecondaryClusterId = sec });
        NotifyToast($"Updated cluster tags for {proj.Name}", ToastKind.Success, 2000);
    }

    public async Task<(bool Ok, string Summary)> CheckOutdatedPythonPackagesAsync(bool force = false)
    {
        if (!force && Cache.TryGet<Dictionary<string, OutdatedPackageInfo>>("meridian.pyenvs.outdated", out var cached, out var stale) &&
            !stale && cached is not null)
        {
            OutdatedPythonPackages = new Dictionary<string, OutdatedPackageInfo>(cached, StringComparer.OrdinalIgnoreCase);
            return (true, $"Loaded {cached.Count} cached outdated package(s).");
        }
        var pyExe = Path.Combine(Config.DevRoot, ".venv", "Scripts", "python.exe");
        var (ok, map, summary) = await Task.Run(() => PythonEnvs.CheckOutdatedPackagesAsync(pyExe));
        if (ok)
        {
            OutdatedPythonPackages = map;
            Cache.Set("meridian.pyenvs.outdated", map, TimeSpan.FromHours(6), persistToDisk: true);
            StateChanged?.Invoke();
        }
        return (ok, summary);
    }

    public async Task<(bool Ok, string Message)> CreateScopedVenvGuardedAsync(ScopedVenvRequest req)
    {
        var perm = AskPermission(new PermissionPromptRequest(
            Title: $"Create Scoped .venv ({req.ProjectName})",
            ActionSummary: $"Create Python {req.PythonVersion} scoped venv at {req.ProjectPath}\\.venv with {req.Packages.Count} locked package(s)" +
                           (req.InheritGlobalPool ? " + global dev\\.venv inheritance (.pth)" : " (isolated)"),
            Executable: $"uv venv \"{req.ProjectPath}\\.venv\" --python {req.PythonVersion}",
            Arguments: req.Packages.Select(p => p.ToPep508Spec()).ToArray(),
            WorkingDirectory: req.ProjectPath,
            RiskLevel: CommandRiskLevel.Mutating,
            RequiresTrustApproval: false,
            ProjectName: req.ProjectName));
        if (perm == PermissionPromptOutcome.Cancelled)
            return (false, "Cancelled at security guardrail.");

        var globalEnv = PythonEnvs.DiscoverEnvironments(Config.DevRoot, Projects).FirstOrDefault(e => e.Kind == "Universal");
        var (ok, msg, _) = await Task.Run(() => ScopedVenvs.CreateScopedVenvAsync(Config.DevRoot, req, globalEnv?.PythonVersion));
        Db.LogAudit("uv.scoped-venv", "Environment", req.ProjectName, CommandRiskLevel.Mutating,
            $"py={req.PythonVersion} inherit={req.InheritGlobalPool} pkgs={req.Packages.Count}",
            ok ? "Succeeded" : "Failed", ok ? 0 : 1, 0, msg);
        if (ok)
        {
            PythonEnvs.InvalidateCache();
            Cache.InvalidatePrefix("meridian.pyenvs");
            Cache.InvalidatePrefix("intelligence.graph");
            await RefreshAllAsync(silent: true);
        }
        NotifyToast(msg, ok ? ToastKind.Success : ToastKind.Danger, 3600);
        return (ok, msg);
    }

    private async Task RefreshBackgroundKpisAsync()
    {
        try
        {
            await RefreshBuildCacheReportAsync(force: false);
            if (!Cache.TryGet<int>("workspace.venv.pkgcount", out _, out var stale) || stale)
            {
                var envs = await Task.Run(() => PythonEnvs.DiscoverEnvironments(Config.DevRoot, Projects));
                var totalPkgs = envs.FirstOrDefault(e => e.Kind == "Universal")?.PackageCount
                                ?? envs.FirstOrDefault()?.PackageCount ?? 0;
                CachedPrimaryVenvPackageCount = totalPkgs;
                Cache.Set("workspace.venv.pkgcount", totalPkgs, TimeSpan.FromMinutes(15));
                StateChanged?.Invoke();
            }
        }
        catch { }
    }

    public async Task<WorkspaceCacheReport> RefreshBuildCacheReportAsync(bool force = false)
    {
        if (!force && Cache.TryGet<WorkspaceCacheReport>("workspace.buildcache", out var cached, out var stale) &&
            !stale && cached is not null)
        {
            CacheReport = cached;
            return cached;
        }

        var report = await Task.Run(() => BuildCaches.ScanWorkspace(Projects));
        CacheReport = report;
        Cache.Set("workspace.buildcache", report, TimeSpan.FromMinutes(10));
        StateChanged?.Invoke();
        return report;
    }

    public void ReloadAuditOnly()
    {
        var loaded = Db.ReadAuditLog(150);
        if (UpdateAuditEntriesIfChanged(loaded))
            StateChanged?.Invoke();
    }

    public async Task<bool> RefreshMlRunsOnlyAsync()
    {
        var reader = new MlBridgeReader(Config.MlBridgeDbPath);
        var loaded = await Task.Run(() => reader.TryReadRecentRuns(200));
        if (loaded is null) return false; // Retain previous snapshot if mlbridge is mid-write
        if (!UpdateMlRunsIfChanged(loaded)) return false; // Zero-op if nothing actually changed!
        StateChanged?.Invoke();
        return true;
    }

    public async Task<bool> RefreshConversationsOnlyAsync()
    {
        var ag = new AntigravityReader(Config.AntigravityDataDir, Config.AntigravityConfigDir);
        var loaded = await Task.Run(() => ag.TryReadAllConversations(topLevelOnly: true));
        if (loaded is null) return false; // Retain previous snapshot if Antigravity DB is briefly locked
        if (!UpdateConversationsIfChanged(loaded)) return false; // Zero-op if nothing actually changed!
        StateChanged?.Invoke();
        return true;
    }

    private bool UpdateAuditEntriesIfChanged(IReadOnlyList<AuditLogEntry> loaded)
    {
        var top = loaded.FirstOrDefault();
        var fp = $"{loaded.Count}|{top?.Id ?? 0}|{top?.TimestampUtc.Ticks ?? 0}|{top?.Outcome ?? ""}";
        if (fp == _auditFingerprint) return false;
        _auditFingerprint = fp;
        AuditEntries = loaded;
        AuditVersion++;
        return true;
    }

    private bool UpdateMlRunsIfChanged(IReadOnlyList<MlBridgeRunInfo> loaded)
    {
        var top = loaded.FirstOrDefault();
        var fp = $"{loaded.Count}|{top?.Id ?? 0}|{top?.Status ?? ""}|{top?.DurationSec ?? 0}";
        if (fp == _mlRunsFingerprint) return false;
        _mlRunsFingerprint = fp;
        MlRuns = loaded;
        MlRunsVersion++;
        return true;
    }

    private bool UpdateConversationsIfChanged(IReadOnlyList<AntigravityConversation> loaded)
    {
        var top = loaded.FirstOrDefault();
        var fp = $"{loaded.Count}|{top?.ConversationId ?? ""}|{top?.LastModifiedUtc.Ticks ?? 0}|{top?.StepCount ?? 0}";
        if (fp == _convsFingerprint) return false;
        _convsFingerprint = fp;
        Conversations = loaded;
        ConversationsVersion++;
        return true;
    }

    public async Task RefreshActiveGitSummaryAsync()
    {
        if (!await _gitSummaryGate.WaitAsync(0)) return;
        try
        {
            var active = Projects.Where(p => !p.IsArchived && p.Git.IsGitRepo).ToList();
            if (active.Count == 0) return;

            var inspector = new GitInspector();
            using var sem = new SemaphoreSlim(4);
            var updatedMap = new Dictionary<string, GitRepoStatus>(StringComparer.OrdinalIgnoreCase);
            var tasks = active.Select(async p =>
            {
                await sem.WaitAsync().ConfigureAwait(false);
                try
                {
                    var g = await inspector.InspectAsync(p.FullPath).ConfigureAwait(false);
                    lock (updatedMap) updatedMap[p.FullPath] = g;
                }
                finally { sem.Release(); }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);

            bool changed = false;
            var next = Projects.Select(p =>
            {
                if (updatedMap.TryGetValue(p.FullPath, out var g) &&
                    (g.DirtyCount != p.Git.DirtyCount || g.Branch != p.Git.Branch || g.ShortSha != p.Git.ShortSha || g.Ahead != p.Git.Ahead || g.Behind != p.Git.Behind))
                {
                    changed = true;
                    return p with { Git = g };
                }
                return p;
            }).ToList();

            if (changed)
            {
                Projects = next;
                if (ActiveProject is not null)
                    ActiveProject = FindProject(ActiveProject.FullPath) ?? ActiveProject;
                StateChanged?.Invoke();
            }
        }
        finally
        {
            _gitSummaryGate.Release();
        }
    }

    public ProjectInfo? FindProject(string fullPath)
        => Projects.FirstOrDefault(p => p.FullPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase));

    // ==================== INCREMENTAL MUTATIONS (NO FULL RESCAN!) ====================

    public bool TogglePin(ProjectInfo proj)
    {
        var pinned = StateStore.TogglePin(proj.Name);
        ReplaceProject(proj with { IsPinned = pinned });
        NotifyToast(pinned ? $"★ Pinned {proj.Name}" : $"Unpinned {proj.Name}", pinned ? ToastKind.Success : ToastKind.Info, 2000);
        return pinned;
    }

    public bool ToggleArchive(ProjectInfo proj)
    {
        var archived = StateStore.ToggleArchive(proj.Name);
        ReplaceProject(proj with { IsArchived = archived, IsPinned = archived ? false : proj.IsPinned });
        NotifyToast(archived ? $"Archived {proj.Name}" : $"Restored {proj.Name}", ToastKind.Warning, 2400);
        return archived;
    }

    public void RestoreArchivedByName(string projectName)
    {
        StateStore.SetArchive(projectName, false);
        var existing = Projects.FirstOrDefault(p => p.Name.Equals(projectName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) ReplaceProject(existing with { IsArchived = false });
        else StateChanged?.Invoke();
        NotifyToast($"Restored {projectName} to active repositories", ToastKind.Success, 2200);
    }

    public void SetTrust(ProjectInfo proj, ProjectTrustState trust)
    {
        Db.SetTrustState(proj.Name, proj.FullPath, trust);
        Db.LogAudit(
            commandId: trust == ProjectTrustState.Trusted ? "security.trust" : "security.untrust",
            category: "Security",
            target: proj.Name,
            risk: CommandRiskLevel.Mutating,
            argsRaw: $"trust={trust}",
            outcome: "Success",
            exitCode: 0,
            durationSec: 0,
            summaryRaw: $"Repository trust updated to {trust}");
        ReplaceProject(proj with { TrustState = trust });
        UpdateAuditEntriesIfChanged(Db.ReadAuditLog(150));
        StateChanged?.Invoke();
        NotifyToast($"{proj.Name} marked as {trust}", trust == ProjectTrustState.Trusted ? ToastKind.Success : ToastKind.Warning, 2200);
    }

    public void SaveNote(ProjectInfo proj, string note, bool notify = true)
    {
        StateStore.SetNote(proj.Name, note);
        ReplaceProject(proj with { Note = note.Trim() });
        if (notify) NotifyToast($"Saved note for {proj.Name}", ToastKind.Success, 1800);
    }

    public async Task RefreshSingleProjectGitAsync(ProjectInfo proj)
    {
        var git = await Task.Run(() => new GitInspector().InspectAsync(proj.FullPath));
        ReplaceProject(proj with { Git = git });
        UpdateAuditEntriesIfChanged(Db.ReadAuditLog(150));
        StateChanged?.Invoke();
    }

    private void ReplaceProject(ProjectInfo updated)
    {
        Projects = Projects
            .Select(p => p.FullPath.Equals(updated.FullPath, StringComparison.OrdinalIgnoreCase) ? updated : p)
            .OrderBy(p => p.IsArchived)
            .ThenByDescending(p => p.IsPinned)
            .ThenByDescending(p => p.LastOpenedUtc ?? DateTime.MinValue)
            .ThenByDescending(p => p.ConversationCount > 0 || p.Git.DirtyCount > 0)
            .ThenBy(p => p.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (ActiveProject is not null && ActiveProject.FullPath.Equals(updated.FullPath, StringComparison.OrdinalIgnoreCase))
            ActiveProject = updated;
        StateChanged?.Invoke();
    }

    public static int ComputeHealthScore(SystemHealthSnapshot? h)
        => h is null || h.Checks.Count == 0
            ? 100
            : (int)Math.Round(100.0 * (h.PassCount + 0.5 * h.WarnCount) / h.Checks.Count);

    public static string RelativeTime(DateTime utc)
    {
        if (utc == default) return "—";
        var diff = DateTime.UtcNow - utc.ToUniversalTime();
        if (diff.TotalMinutes < 1) return "just now";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}h ago";
        if (diff.TotalDays < 14) return $"{(int)diff.TotalDays}d ago";
        return utc.ToLocalTime().ToString("yyyy-MM-dd");
    }
}
