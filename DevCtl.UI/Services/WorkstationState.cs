using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Git;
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
/// Supports incremental single-project updates (no redundant 13-repo rescans on Pin/Archive/Trust).
/// </summary>
public sealed class WorkstationState
{
    public DevCtlConfig Config { get; }
    public DevCtlStateStore StateStore { get; }
    public DevCtlDb Db { get; }
    public GswService Gsw { get; }

    public IReadOnlyList<ProjectInfo> Projects { get; private set; } = Array.Empty<ProjectInfo>();
    public IReadOnlyList<AntigravityConversation> Conversations { get; private set; } = Array.Empty<AntigravityConversation>();
    public IReadOnlyList<MlBridgeRunInfo> MlRuns { get; private set; } = Array.Empty<MlBridgeRunInfo>();
    public IReadOnlyList<AuditLogEntry> AuditEntries { get; private set; } = Array.Empty<AuditLogEntry>();
    public SystemHealthSnapshot? Health { get; private set; }

    public event Action? StateChanged;
    public event Action<string, ToastKind, int, string?, Action?>? ToastRequested;
    public event Action<ProjectInfo>? OpenProjectWorkspaceRequested;
    public event Action<string>? NavigateRequested;
    public Func<PermissionPromptRequest, PermissionPromptOutcome>? PermissionPrompter { get; set; }

    public WorkstationState(DevCtlConfig config, DevCtlStateStore stateStore, DevCtlDb db, GswService gsw)
    {
        Config = config;
        StateStore = stateStore;
        Db = db;
        Gsw = gsw;
    }

    public void NotifyToast(string msg, ToastKind kind = ToastKind.Info, int ms = 2600, string? actionLabel = null, Action? action = null)
        => ToastRequested?.Invoke(msg, kind, ms, actionLabel, action);

    public void RequestOpenProject(ProjectInfo project)
    {
        StateStore.RecordOpen(project.Name);
        OpenProjectWorkspaceRequested?.Invoke(project);
    }

    public void RequestNavigate(string route) => NavigateRequested?.Invoke(route);

    public PermissionPromptOutcome AskPermission(PermissionPromptRequest req)
        => PermissionPrompter?.Invoke(req) ?? PermissionPromptOutcome.Cancelled;

    public async Task RefreshAllAsync(bool silent = false)
    {
        var scanner = new WorkspaceScanner(Config, StateStore, Db);
        var healthSvc = new SystemHealthService(Config);

        // Fast hardware telemetry first (<10ms)
        Health = await Task.Run(() => healthSvc.CaptureAsync(null));
        AuditEntries = await Task.Run(() => Db.ReadAuditLog(120));
        StateChanged?.Invoke();

        var (projects, convs, mlRuns) = await Task.Run(() => scanner.ScanFullAsync());
        var fullHealth = await Task.Run(() => healthSvc.CaptureAsync(projects));

        Projects = projects;
        Conversations = convs;
        MlRuns = mlRuns;
        Health = fullHealth;
        AuditEntries = await Task.Run(() => Db.ReadAuditLog(120));
        StateChanged?.Invoke();

        if (!silent)
            NotifyToast($"Synced {projects.Count(p => !p.IsArchived)} active repositories · {convs.Count} AG chats", ToastKind.Success, 2200);
    }

    public void ReloadAuditOnly()
    {
        AuditEntries = Db.ReadAuditLog(120);
        StateChanged?.Invoke();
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
        AuditEntries = Db.ReadAuditLog(120);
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
        AuditEntries = Db.ReadAuditLog(120);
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
