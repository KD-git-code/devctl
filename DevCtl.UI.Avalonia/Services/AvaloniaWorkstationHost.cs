using DevCtl.Core.Commands;
using DevCtl.Core.Models;
using DevCtl.Core.Platform;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Commands;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Integrations;
using DevCtl.Infrastructure.Intelligence;
using DevCtl.Infrastructure.Meridian;
using DevCtl.Infrastructure.Onboarding;
using DevCtl.Infrastructure.Persistence;

namespace DevCtl.UI.Avalonia.Services;

/// <summary>
/// Cross-platform Avalonia workstation coordinator mirroring WPF's WorkstationState.
/// Unifies ICommandRegistry, OperationExecutor, Trust Gate, 2-tier cache, GswService,
/// ConnectorRegistry, Meridian services, Intelligence builders, and OnboardingService.
/// </summary>
public sealed class AvaloniaWorkstationHost
{
    public DevCtlConfig Config { get; private set; }
    public DevCtlStateStore StateStore { get; }
    public DevCtlDb Db { get; }
    public DevCtlCacheService Cache { get; }
    public BuildCacheService BuildCaches { get; }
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
    public GitActionService GitActions { get; } = new();
    public MlBridgeService MlBridge { get; } = new();
    public OnboardingService Onboarding { get; } = new();
    public TelemetrySampler Telemetry { get; } = new();

    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    public IReadOnlyList<ProjectClusterDefinition> Clusters { get; private set; }
    public IReadOnlyList<ConnectorDescriptor> Connectors { get; private set; }
    public GitIdentityMode GitIdentityMode { get; private set; }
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
    public event Action<string, string>? ToastRequested; // (message, kind: info|success|warning|danger)
    public event Action<string, string?>? NavigateRequested;
    public event Action<ProjectInfo, string?>? OpenProjectWorkspaceRequested;
    public event Action? OpenNewProjectRequested;
    public event Action<string?>? OpenCloneRepoRequested;
    public event Action? OpenOnboardingRequested;
    public event Action<string>? OperationDrawerRevealRequested;

    public Func<PermissionPromptRequest, PermissionPromptOutcome>? PermissionPrompter
    {
        get => Operations.PermissionPrompter;
        set => Operations.PermissionPrompter = value;
    }

    public Func<PermissionPromptRequest, Task<PermissionPromptOutcome>>? AsyncPermissionPrompter
    {
        get => Operations.AsyncPermissionPrompter;
        set => Operations.AsyncPermissionPrompter = value;
    }

    public AvaloniaWorkstationHost()
    {
        StateStore = new DevCtlStateStore();
        Db = new DevCtlDb();
        Config = DevCtlConfig.CreateDefault(Db.GetConfiguredDevRoot(), Db.GetConfiguredVaultsRoot());
        Cache = new DevCtlCacheService(Db);
        BuildCaches = new BuildCacheService();
        Gsw = new GswService(Db);
        ConnectorRegistry = new ConnectorRegistryService(Config, Db);
        Commands = new CommandRegistry();
        Operations = new OperationExecutor(Commands, Db);

        GitIdentityMode = Db.GetGitIdentityMode();
        Clusters = Db.GetClusters();
        Connectors = ConnectorRegistry.InspectAll();

        if (Cache.TryGet<WorkspaceCacheReport>("workspace.buildcache", out var cachedReport, out _))
            CacheReport = cachedReport;
        if (Cache.TryGet<int>("workspace.venv.pkgcount", out var cachedPkgs, out _))
            CachedPrimaryVenvPackageCount = cachedPkgs;
        if (Cache.TryGet<Dictionary<string, OutdatedPackageInfo>>("meridian.pyenvs.outdated", out var cachedOutdated, out _) && cachedOutdated is not null)
            OutdatedPythonPackages = new Dictionary<string, OutdatedPackageInfo>(cachedOutdated, StringComparer.OrdinalIgnoreCase);

        Operations.OnTrustUpdated = (proj, trust) =>
        {
            ReplaceProject(proj with { TrustState = trust });
            AuditEntries = Db.ReadAuditLog(150);
            StateChanged?.Invoke();
        };

        BuiltInCommands.RegisterAll(Commands, Config, Gsw, Db, new CommandHostHooks(
            GetProjects: () => Projects,
            RefreshWorkspaceAsync: () => RefreshAllAsync(silent: true),
            Navigate: route => NavigateRequested?.Invoke(route, null),
            OpenProject: proj => RequestOpenProject(proj),
            OpenNewProjectWizard: () => OpenNewProjectRequested?.Invoke(),
            SetTrust: SetTrust,
            TogglePin: TogglePin,
            ToggleArchive: ToggleArchive,
            CancelAllOperations: () => Operations.CancelAllRunning(),
            ClearCompletedOperations: () => Operations.ClearCompleted(),
            OpenCloneRepoWizard: () => OpenCloneRepoRequested?.Invoke(null),
            GetConfig: () => Config
        ));
    }

    public void SetActiveContext(string route, ProjectInfo? project = null)
    {
        ActiveRoute = route;
        ActiveProject = project;
    }

    public void NotifyToast(string message, string kind = "info")
        => ToastRequested?.Invoke(message, kind);

    public void RequestNavigate(string route, string? tab = null)
        => NavigateRequested?.Invoke(route, tab);

    public void RequestOpenProject(ProjectInfo project, string? initialTab = null)
    {
        StateStore.RecordOpen(project.Name);
        OpenProjectWorkspaceRequested?.Invoke(project, initialTab);
    }

    public void RequestOpenNewProject() => OpenNewProjectRequested?.Invoke();
    public void RequestOpenCloneRepo(string? scope = null) => OpenCloneRepoRequested?.Invoke(scope);
    public void RequestOpenOnboarding() => OpenOnboardingRequested?.Invoke();

    public ProjectInfo? FindProject(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return null;
        return Projects.FirstOrDefault(p => p.FullPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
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

    public bool IsConnectorOperational(string connectorId)
        => Connectors.FirstOrDefault(c => c.Id.Equals(connectorId, StringComparison.OrdinalIgnoreCase))?.IsOperational
           ?? ConnectorRegistry.IsOperational(connectorId);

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
            proj = FindProject(proj.FullPath) ?? proj;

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

        var (op, result) = await Operations.ExecuteAsync(commandId, ctx, promptOnMutating: true, externalCt: ct).ConfigureAwait(false);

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
            await RefreshSingleProjectGitAsync(proj).ConfigureAwait(false);
        else if (result.RequestFullRefresh)
            await RefreshAllAsync(silent: true).ConfigureAwait(false);
        else if (op is not null)
        {
            AuditEntries = Db.ReadAuditLog(150);
            StateChanged?.Invoke();
        }

        if (!silentToast && !string.IsNullOrWhiteSpace(result.Summary) && desc?.Category != "Navigation")
            NotifyToast(result.Summary, result.Cancelled ? "warning" : result.Ok ? "success" : "danger");

        return (op, result);
    }

    public async Task RefreshAllAsync(bool silent = false)
    {
        if (!await _refreshGate.WaitAsync(0).ConfigureAwait(false))
            return;
        try
        {
            var scanner = new WorkspaceScanner(Config, StateStore, Db);
            var healthSvc = new SystemHealthService(Config, db: Db);

            Clusters = Db.GetClusters();
            GitIdentityMode = Db.GetGitIdentityMode();
            Connectors = ConnectorRegistry.InspectAll();

            var (projects, convs, mlRuns) = await Task.Run(() => scanner.ScanFullAsync()).ConfigureAwait(false);
            var fullHealth = await Task.Run(() => healthSvc.CaptureAsync(projects)).ConfigureAwait(false);

            Projects = projects;
            if (ActiveProject is not null)
                ActiveProject = FindProject(ActiveProject.FullPath) ?? ActiveProject;
            Conversations = convs;
            MlRuns = mlRuns;
            Health = fullHealth;
            AuditEntries = await Task.Run(() => Db.ReadAuditLog(150)).ConfigureAwait(false);

            var envs = await Task.Run(() => PythonEnvs.DiscoverEnvironments(Config.DevRoot, projects)).ConfigureAwait(false);
            CachedPrimaryVenvPackageCount = envs.FirstOrDefault()?.PackageCount ?? 0;
            Cache.Set("workspace.venv.pkgcount", CachedPrimaryVenvPackageCount, TimeSpan.FromMinutes(10));

            StateChanged?.Invoke();
            if (!silent)
                NotifyToast($"Synced {projects.Count(p => !p.IsArchived)} active repos · {convs.Count} AG chats", "success");

            _ = RefreshBuildCacheReportAsync(force: false);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public async Task RefreshSingleProjectGitAsync(ProjectInfo project)
    {
        var git = await Task.Run(() => new GitInspector().InspectAsync(project.FullPath)).ConfigureAwait(false);
        ReplaceProject(project with { Git = git });
        AuditEntries = Db.ReadAuditLog(150);
        StateChanged?.Invoke();
    }

    public async Task RefreshBuildCacheReportAsync(bool force)
    {
        if (!force && Cache.TryGet<WorkspaceCacheReport>("workspace.buildcache", out var cached, out var stale) && !stale && cached is not null)
        {
            CacheReport = cached;
            StateChanged?.Invoke();
            return;
        }
        var report = await Task.Run(() => BuildCaches.ScanWorkspace(Projects)).ConfigureAwait(false);
        CacheReport = report;
        Cache.Set("workspace.buildcache", report, TimeSpan.FromMinutes(5));
        StateChanged?.Invoke();
    }

    public async Task<(bool Ok, string Summary)> CheckOutdatedPythonPackagesAsync(bool force = false)
    {
        if (!force && Cache.TryGet<Dictionary<string, OutdatedPackageInfo>>("meridian.pyenvs.outdated", out var cached, out var stale) && !stale && cached is not null)
        {
            OutdatedPythonPackages = new Dictionary<string, OutdatedPackageInfo>(cached, StringComparer.OrdinalIgnoreCase);
            return (true, $"{OutdatedPythonPackages.Count} outdated package(s) (cached)");
        }

        var pyExe = PlatformEnv.GetVenvPythonPath(Path.Combine(Config.DevRoot, ".venv"));
        if (!File.Exists(pyExe))
            return (false, "Shared workspace .venv not found.");

        var (ok, outdated, summary) = await Task.Run(() => PythonEnvs.CheckOutdatedPackagesAsync(pyExe)).ConfigureAwait(false);
        if (ok)
        {
            OutdatedPythonPackages = new Dictionary<string, OutdatedPackageInfo>(outdated, StringComparer.OrdinalIgnoreCase);
            Cache.Set("meridian.pyenvs.outdated", OutdatedPythonPackages, TimeSpan.FromHours(6));
            StateChanged?.Invoke();
        }
        return (ok, summary);
    }

    public void ReloadClusters()
    {
        Clusters = Db.GetClusters();
        Cache.InvalidatePrefix("intelligence.graph");
        StateChanged?.Invoke();
    }

    public void SetProjectClusters(ProjectInfo proj, string primaryClusterId, string? secondaryClusterId)
    {
        Db.SetProjectClusters(proj.Name, proj.FullPath, primaryClusterId, secondaryClusterId);
        ReplaceProject(proj with { PrimaryClusterId = primaryClusterId, SecondaryClusterId = secondaryClusterId });
        Cache.InvalidatePrefix("intelligence.graph");
        StateChanged?.Invoke();
    }

    public void SetTrust(ProjectInfo proj, ProjectTrustState trust)
    {
        Db.SetTrustState(proj.Name, proj.FullPath, trust);
        ReplaceProject(proj with { TrustState = trust });
        StateChanged?.Invoke();
        NotifyToast($"{proj.Name} marked as {trust}", trust == ProjectTrustState.Trusted ? "success" : "warning");
    }

    public void TogglePin(ProjectInfo proj)
    {
        bool pinned = StateStore.TogglePin(proj.Name);
        ReplaceProject(proj with { IsPinned = pinned });
        StateChanged?.Invoke();
        NotifyToast(pinned ? $"Pinned {proj.Name}" : $"Unpinned {proj.Name}", "info");
    }

    public void ToggleArchive(ProjectInfo proj)
    {
        bool archived = StateStore.ToggleArchive(proj.Name);
        ReplaceProject(proj with { IsArchived = archived });
        StateChanged?.Invoke();
        NotifyToast(archived ? $"Archived {proj.Name}" : $"Restored {proj.Name}", "info");
    }

    public void RefreshConnectors()
    {
        GitIdentityMode = Db.GetGitIdentityMode();
        Connectors = ConnectorRegistry.InspectAll();
        StateChanged?.Invoke();
    }

    public void SetConnectorEnabled(string connectorId, bool enabled)
    {
        Db.SetConnectorEnabled(connectorId, enabled);
        if (connectorId.Equals(ConnectorIds.Gsw, StringComparison.OrdinalIgnoreCase))
            Db.SetGitIdentityMode(enabled ? GitIdentityMode.Gsw : GitIdentityMode.NativeGcm);
        RefreshConnectors();
        NotifyToast($"{connectorId} connector {(enabled ? "enabled" : "disabled")}", "info");
    }

    public void SetGitIdentityMode(GitIdentityMode mode)
    {
        Db.SetGitIdentityMode(mode);
        Db.SetConnectorEnabled(ConnectorIds.Gsw, mode == GitIdentityMode.Gsw);
        RefreshConnectors();
        NotifyToast(mode == GitIdentityMode.NativeGcm ? "Switched to Native Git GCM" : "Switched to DevCtl gsw", "success");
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
        await RefreshAllAsync(silent: true).ConfigureAwait(false);
    }

    private void ReplaceProject(ProjectInfo updated)
    {
        var list = Projects.ToList();
        var idx = list.FindIndex(p => p.FullPath.Equals(updated.FullPath, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) list[idx] = updated;
        Projects = list;
        if (ActiveProject is not null && ActiveProject.FullPath.Equals(updated.FullPath, StringComparison.OrdinalIgnoreCase))
            ActiveProject = updated;
    }
}
