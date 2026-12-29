using System.Collections.Concurrent;
using System.Diagnostics;
using DevCtl.Core.Commands;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Persistence;

namespace DevCtl.Infrastructure.Execution;

/// <summary>
/// Unified async Operations Center & security execution gate.
/// Every command routed through ExecuteAsync passes:
///   Parameter Validation -> TrustPolicy -> PermissionPrompt -> SecretRedactor -> SQLite Audit + MRU.
/// </summary>
public sealed class OperationExecutor
{
    private const int MaxLinesPerOperation = 2000;
    private const int MaxTrackedOperations = 80;

    private sealed class MutableOperation
    {
        public required string Id { get; init; }
        public required string CommandId { get; init; }
        public required string DisplayName { get; init; }
        public required string Category { get; init; }
        public required string Target { get; init; }
        public required CommandRiskLevel RiskLevel { get; init; }
        public required string CommandPreview { get; init; }
        public DateTime StartedUtc { get; init; } = DateTime.UtcNow;
        public DateTime? FinishedUtc { get; set; }
        public OperationState State { get; set; } = OperationState.Queued;
        public double DurationSec { get; set; }
        public int ExitCode { get; set; }
        public int? ProgressPercent { get; set; }
        public string StatusMessage { get; set; } = "Queued…";
        public string Summary { get; set; } = "";
        public List<string> OutputLines { get; } = new();
        // Allocated ONLY for live running operations; null for historical hydrated records & disposed on finish.
        public CancellationTokenSource? Cts { get; set; }
        public object Sync { get; } = new();

        public OperationSnapshot ToSnapshot()
        {
            lock (Sync)
            {
                return new OperationSnapshot(
                    Id, CommandId, DisplayName, Category, Target, RiskLevel, State,
                    StartedUtc, FinishedUtc, DurationSec, ExitCode, ProgressPercent,
                    StatusMessage, CommandPreview, OutputLines.ToArray(), Summary);
            }
        }
    }

    private readonly ICommandRegistry _registry;
    private readonly DevCtlDb _db;
    private readonly List<MutableOperation> _history = new();
    private readonly ConcurrentDictionary<string, MutableOperation> _byId = new(StringComparer.Ordinal);
    private readonly object _listLock = new();

    public Func<PermissionPromptRequest, PermissionPromptOutcome>? PermissionPrompter { get; set; }
    public Func<PermissionPromptRequest, Task<PermissionPromptOutcome>>? AsyncPermissionPrompter { get; set; }
    public Action<ProjectInfo, ProjectTrustState>? OnTrustUpdated { get; set; }

    public event Action? OperationsChanged;
    public event Action<string, string>? OperationOutputLine;

    public OperationExecutor(ICommandRegistry registry, DevCtlDb db)
    {
        _registry = registry;
        _db = db;
        HydrateFromDb();
    }

    private void HydrateFromDb()
    {
        try
        {
            var saved = _db.LoadRecentOperations(MaxTrackedOperations);
            // Load oldest -> newest so _history order matches live appends (GetOperations reverses)
            lock (_listLock)
            {
                foreach (var snap in saved.Reverse())
                {
                    var m = new MutableOperation
                    {
                        Id = snap.Id,
                        CommandId = snap.CommandId,
                        DisplayName = snap.DisplayName,
                        Category = snap.Category,
                        Target = snap.Target,
                        RiskLevel = snap.RiskLevel,
                        CommandPreview = snap.CommandPreview,
                        StartedUtc = snap.StartedUtc,
                        FinishedUtc = snap.FinishedUtc,
                        State = snap.State,
                        DurationSec = snap.DurationSec,
                        ExitCode = snap.ExitCode,
                        ProgressPercent = snap.ProgressPercent,
                        StatusMessage = snap.StatusMessage,
                        Summary = snap.Summary
                    };
                    m.OutputLines.AddRange(snap.OutputLines);
                    _history.Add(m);
                    _byId[m.Id] = m;
                }
            }
        }
        catch { }
    }

    public IReadOnlyList<OperationSnapshot> GetOperations()
    {
        lock (_listLock)
        {
            return _history.Select(o => o.ToSnapshot()).Reverse().ToList();
        }
    }

    public OperationSnapshot? GetOperation(string opId)
        => _byId.TryGetValue(opId, out var op) ? op.ToSnapshot() : null;

    public int GetRunningCount()
    {
        lock (_listLock)
        {
            return _history.Count(o => o.State is OperationState.Queued or OperationState.Running);
        }
    }

    public bool Cancel(string opId)
    {
        if (!_byId.TryGetValue(opId, out var op)) return false;
        CancellationTokenSource? ctsToCancel;
        lock (op.Sync)
        {
            if (op.State is not (OperationState.Queued or OperationState.Running))
                return false;
            op.StatusMessage = "Cancelling…";
            ctsToCancel = op.Cts;
        }
        try { ctsToCancel?.Cancel(); } catch { }
        OperationsChanged?.Invoke();
        return true;
    }

    public int CancelAllRunning()
    {
        List<MutableOperation> active;
        lock (_listLock)
        {
            active = _history.Where(o => o.State is OperationState.Queued or OperationState.Running).ToList();
        }
        foreach (var op in active)
        {
            CancellationTokenSource? cts;
            lock (op.Sync) cts = op.Cts;
            try { cts?.Cancel(); } catch { }
        }
        if (active.Count > 0) OperationsChanged?.Invoke();
        return active.Count;
    }

    public int ClearCompleted()
    {
        int removed = 0;
        lock (_listLock)
        {
            for (int i = _history.Count - 1; i >= 0; i--)
            {
                if (_history[i].State is not (OperationState.Queued or OperationState.Running))
                {
                    _byId.TryRemove(_history[i].Id, out _);
                    _history.RemoveAt(i);
                    removed++;
                }
            }
        }
        if (removed > 0)
        {
            try { _db.ClearCompletedOperationsHistory(); } catch { }
            OperationsChanged?.Invoke();
        }
        return removed;
    }

    public async Task<(OperationSnapshot? Operation, CommandExecutionResult Result)> ExecuteAsync(
        string commandId,
        CommandExecutionContext ctx,
        bool promptOnMutating = true,
        CancellationToken externalCt = default)
    {
        var cmd = _registry.Get(commandId);
        if (cmd is null)
            return (null, new CommandExecutionResult(false, $"Unknown command '{commandId}'.", ExitCode: -1));

        if (cmd.RequiresProjectContext && ctx.ActiveProject is null)
            return (null, new CommandExecutionResult(false, $"Command '{cmd.DisplayName}' requires an active project context.", ExitCode: -1));

        var (valid, err) = _registry.ValidateParameters(cmd, ctx.Parameters);
        if (!valid)
            return (null, new CommandExecutionResult(false, err ?? "Invalid parameters.", ExitCode: -1));

        var project = ctx.ActiveProject;
        var trustState = project is not null ? _db.GetTrustState(project.Name) : ProjectTrustState.Trusted;
        var decision = TrustPolicy.Evaluate(cmd.Risk, cmd.ExecutesProjectCode, trustState);
        var previewRaw = cmd.PreviewCommandLine?.Invoke(ctx) ?? FormatDefaultPreview(cmd, ctx);
        var previewSafe = SecretRedactor.Redact(previewRaw);
        var target = project?.Name ?? ctx.GetParam("project", ctx.GetParam("name", "Workstation"));

        if (decision == GuardrailDecision.Deny)
        {
            _db.LogAudit(cmd.Id, cmd.Category, target, cmd.Risk, previewSafe, "Blocked", -1, 0, "Denied by TrustPolicy");
            return (null, new CommandExecutionResult(false, $"Blocked by security policy: {cmd.DisplayName}", ExitCode: -1));
        }

        bool needsPrompt = decision == GuardrailDecision.RequireTrustAndConfirm
                           || cmd.Risk == CommandRiskLevel.Destructive
                           || (decision == GuardrailDecision.RequireConfirm && promptOnMutating);

        if (needsPrompt)
        {
            var req = new PermissionPromptRequest(
                Title: cmd.DisplayName,
                ActionSummary: cmd.Description,
                Executable: previewSafe,
                Arguments: Array.Empty<string>(),
                WorkingDirectory: project?.FullPath ?? Environment.CurrentDirectory,
                RiskLevel: cmd.Risk,
                RequiresTrustApproval: decision == GuardrailDecision.RequireTrustAndConfirm,
                ProjectName: project?.Name,
                GitIdentitySummary: project?.Git.IsGitRepo == true
                    ? $"{project.Git.UserName} <{project.Git.UserEmail}> ({project.Git.Branch})"
                    : null,
                WarningNote: project?.Git.IdentityStatus == GitIdentityStatus.Mismatch
                    ? project.Git.IdentityWarning
                    : null);

            PermissionPromptOutcome outcome;
            if (AsyncPermissionPrompter is not null)
                outcome = await AsyncPermissionPrompter(req).ConfigureAwait(false);
            else
                outcome = PermissionPrompter?.Invoke(req) ?? PermissionPromptOutcome.Cancelled;
            if (outcome == PermissionPromptOutcome.Cancelled)
            {
                _db.LogAudit(cmd.Id, cmd.Category, target, cmd.Risk, previewSafe, "Cancelled", 0, 0, "Cancelled at permission guardrail");
                return (null, new CommandExecutionResult(false, "Cancelled at security guardrail.", Cancelled: true));
            }
            if (outcome == PermissionPromptOutcome.TrustAndAllow && project is not null)
            {
                _db.SetTrustState(project.Name, project.FullPath, ProjectTrustState.Trusted);
                _db.LogAudit("security.trust", "Security", project.Name, CommandRiskLevel.Mutating,
                    "trust=Trusted", "Success", 0, 0, "Trusted via permission prompt");
                OnTrustUpdated?.Invoke(project, ProjectTrustState.Trusted);
            }
        }

        // Fast-path for lightweight UI-only actions (navigation, toggles)
        if (!cmd.TrackInOperations)
        {
            var swFast = Stopwatch.StartNew();
            try
            {
                var res = await cmd.Handler(ctx, externalCt).ConfigureAwait(false);
                swFast.Stop();
                _db.RecordCommandUse(cmd.Id);
                return (null, res with { DurationSec = Math.Round(swFast.Elapsed.TotalSeconds, 2) });
            }
            catch (Exception ex)
            {
                swFast.Stop();
                var safeErr = SecretRedactor.Redact(ex.Message);
                return (null, new CommandExecutionResult(false, safeErr, safeErr, -1, Math.Round(swFast.Elapsed.TotalSeconds, 2)));
            }
        }

        // Tracked Operations Center execution
        var opCts = new CancellationTokenSource();
        var op = new MutableOperation
        {
            Id = Guid.NewGuid().ToString("N")[..10],
            CommandId = cmd.Id,
            DisplayName = cmd.DisplayName,
            Category = cmd.Category,
            Target = target,
            RiskLevel = cmd.Risk,
            CommandPreview = previewSafe,
            State = OperationState.Running,
            StatusMessage = $"Running {cmd.DisplayName}…",
            Cts = opCts
        };

        lock (_listLock)
        {
            _history.Add(op);
            _byId[op.Id] = op;
            while (_history.Count > MaxTrackedOperations)
            {
                var oldest = _history[0];
                if (oldest.State is OperationState.Queued or OperationState.Running) break;
                _byId.TryRemove(oldest.Id, out _);
                _history.RemoveAt(0);
            }
        }
        OperationsChanged?.Invoke();

        var priorOpId = ctx.OperationId;
        var priorEmit = ctx.EmitLine;
        var priorProgress = ctx.ReportProgress;
        ctx.OperationId = op.Id;
        bool inPemBlock = false;
        ctx.EmitLine = rawLine =>
        {
            string safe;
            lock (op.Sync)
            {
                if (rawLine.Contains("-----BEGIN ", StringComparison.Ordinal) && rawLine.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
                {
                    inPemBlock = true;
                    safe = "[REDACTED PRIVATE KEY BLOCK]";
                }
                else if (inPemBlock)
                {
                    if (rawLine.Contains("-----END ", StringComparison.Ordinal) && rawLine.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
                        inPemBlock = false;
                    return;
                }
                else
                {
                    safe = SecretRedactor.Redact(rawLine);
                }

                if (op.OutputLines.Count >= MaxLinesPerOperation)
                    op.OutputLines.RemoveAt(0);
                op.OutputLines.Add(safe);
            }
            priorEmit?.Invoke(safe);
            OperationOutputLine?.Invoke(op.Id, safe);
        };
        ctx.ReportProgress = (pct, msg) =>
        {
            lock (op.Sync)
            {
                op.ProgressPercent = pct;
                op.StatusMessage = SecretRedactor.Redact(msg);
            }
            OperationsChanged?.Invoke();
        };

        var sw = Stopwatch.StartNew();
        CommandExecutionResult result;
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(opCts.Token, externalCt);
            result = await cmd.Handler(ctx, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = new CommandExecutionResult(false, "Operation cancelled by user.", Cancelled: true, ExitCode: -3);
        }
        catch (Exception ex)
        {
            var safeMsg = SecretRedactor.Redact(ex.Message);
            result = new CommandExecutionResult(false, safeMsg, safeMsg, ExitCode: -1);
        }
        finally
        {
            // Restore caller-owned context delegates & release the per-operation CancellationTokenSource handle
            ctx.OperationId = priorOpId;
            ctx.EmitLine = priorEmit;
            ctx.ReportProgress = priorProgress;
            lock (op.Sync) op.Cts = null;
            opCts.Dispose();
        }
        sw.Stop();

        var duration = Math.Round(sw.Elapsed.TotalSeconds, 2);
        var safeSummary = SecretRedactor.Redact(result.Summary);
        var safeOutput = SecretRedactor.Redact(result.Output);

        lock (op.Sync)
        {
            if (op.OutputLines.Count == 0 && !string.IsNullOrWhiteSpace(safeOutput))
            {
                foreach (var l in safeOutput.Split('\n'))
                    op.OutputLines.Add(l.TrimEnd('\r'));
            }
            op.FinishedUtc = DateTime.UtcNow;
            op.DurationSec = duration;
            op.ExitCode = result.ExitCode;
            op.Summary = safeSummary;
            op.ProgressPercent = result.Ok ? 100 : op.ProgressPercent;
            op.State = result.Cancelled ? OperationState.Cancelled
                : result.Ok ? OperationState.Succeeded
                : OperationState.Failed;
            op.StatusMessage = result.Cancelled ? "Cancelled"
                : result.Ok ? $"Succeeded in {duration:F2}s"
                : $"Failed (exit {result.ExitCode})";
        }

        _db.RecordCommandUse(cmd.Id);
        _db.LogAudit(
            commandId: cmd.Id,
            category: cmd.Category,
            target: target,
            risk: cmd.Risk,
            argsRaw: previewSafe,
            outcome: op.State.ToString(),
            exitCode: result.ExitCode,
            durationSec: duration,
            summaryRaw: safeSummary);

        var snap = op.ToSnapshot();
        try { _db.SaveOperation(snap); } catch { }

        OperationsChanged?.Invoke();
        return (snap, result with { Summary = safeSummary, Output = safeOutput, DurationSec = duration });
    }

    private static string FormatDefaultPreview(DevCommandDescriptor cmd, CommandExecutionContext ctx)
    {
        if (ctx.Parameters.Count == 0) return cmd.Id;
        var pairs = ctx.Parameters.Select(kv => $"{kv.Key}={kv.Value}");
        return $"{cmd.Id} ({string.Join(", ", pairs)})";
    }
}
