using DevCtl.Core.Commands;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Commands;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Integrations;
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
    public DevCtlConfig Config { get; }
    public DevCtlStateStore StateStore { get; }
    public DevCtlDb Db { get; }
    public GswService Gsw { get; }
    public ICommandRegistry Commands { get; }
    public OperationExecutor Operations { get; }
    public PythonEnvService PythonEnvs { get; } = new();
    public KaggleConnectorService Kaggle { get; } = new();
    public ToolchainInspectorService Toolchain { get; } = new();
    public WorkstationAutoUpdater AutoUpdater { get; }

    public IReadOnlyList<ProjectInfo> Projects { get; private set; } = Array.Empty<ProjectInfo>();
    public IReadOnlyList<AntigravityConversation> Conversations { get; private set; } = Array.Empty<AntigravityConversation>();
    public IReadOnlyList<MlBridgeRunInfo> MlRuns { get; private set; } = Array.Empty<MlBridgeRunInfo>();
    public IReadOnlyList<AuditLogEntry> AuditEntries { get; private set; } = Array.Empty<AuditLogEntry>();
    public SystemHealthSnapshot? Health { get; private set; }

    public string ActiveRoute { get; private set; } = "Dashboard";
    public ProjectInfo? ActiveProject { get; private set; }

    public event Action? StateChanged;
    public event Action<string, ToastKind, int, string?, Action?>? ToastRequested;
    public event Action<ProjectInfo>? OpenProjectWorkspaceRequested;
    public event Action<string>? NavigateRequested;
    public event Action? OpenNewProjectWizardRequested;
    public event Action<string?>? OpenCloneRepoWizardRequested;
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
        GswService gsw,
        ICommandRegistry commands,
        OperationExecutor operations)
    {
        Config = config;
        StateStore = stateStore;
        Db = db;
        Gsw = gsw;
        Commands = commands;
        Operations = operations;
        AutoUpdater = new WorkstationAutoUpdater(this, StateStore.Load().AutoUpdaterEnabled);

        Operations.OnTrustUpdated = (proj, trust) =>
        {
            ReplaceProject(proj with { TrustState = trust });
            AuditEntries = Db.ReadAuditLog(150);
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
            OpenCloneRepoWizard: () => OpenCloneRepoWizardRequested?.Invoke(null)
        ));
    }

    public void SetActiveContext(string route, ProjectInfo? project = null)
    {
        ActiveRoute = route;
        ActiveProject = project;
    }

    public void NotifyToast(string msg, ToastKind kind = ToastKind.Info, int ms = 2600, string? actionLabel = null, Action? action = null)
        => ToastRequested?.Invoke(msg, kind, ms, actionLabel, action);

    public void RequestOpenProject(ProjectInfo project)
    {
        StateStore.RecordOpen(project.Name);
        OpenProjectWorkspaceRequested?.Invoke(project);
    }

    public void RequestNavigate(string route) => NavigateRequested?.Invoke(route);

    public void RequestOpenCloneWizard(string? defaultScope = null) => OpenCloneRepoWizardRequested?.Invoke(defaultScope);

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
        var scanner = new WorkspaceScanner(Config, StateStore, Db);
        var healthSvc = new SystemHealthService(Config);

        Health = await Task.Run(() => healthSvc.CaptureAsync(null));
        AuditEntries = await Task.Run(() => Db.ReadAuditLog(150));
        StateChanged?.Invoke();

        var (projects, convs, mlRuns) = await Task.Run(() => scanner.ScanFullAsync());
        var fullHealth = await Task.Run(() => healthSvc.CaptureAsync(projects));

        Projects = projects;
        if (ActiveProject is not null)
            ActiveProject = FindProject(ActiveProject.FullPath) ?? ActiveProject;
        Conversations = convs;
        MlRuns = mlRuns;
        Health = fullHealth;
        AuditEntries = await Task.Run(() => Db.ReadAuditLog(150));
        StateChanged?.Invoke();

        if (!silent)
            NotifyToast($"Synced {projects.Count(p => !p.IsArchived)} active repositories · {convs.Count} AG chats", ToastKind.Success, 2200);
    }

    public void ReloadAuditOnly()
    {
        AuditEntries = Db.ReadAuditLog(150);
        StateChanged?.Invoke();
    }

    public async Task RefreshMlRunsOnlyAsync()
    {
        var reader = new MlBridgeReader(Config.MlBridgeDbPath);
        MlRuns = await Task.Run(() => reader.ReadRecentRuns(200));
        StateChanged?.Invoke();
    }

    public async Task RefreshConversationsOnlyAsync()
    {
        var ag = new AntigravityReader(Config.AntigravityDataDir, Config.AntigravityConfigDir);
        Conversations = await Task.Run(() => ag.ReadAllConversations(topLevelOnly: true));
        StateChanged?.Invoke();
    }

    public async Task RefreshActiveGitSummaryAsync()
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
        AuditEntries = Db.ReadAuditLog(150);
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
        AuditEntries = Db.ReadAuditLog(150);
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
