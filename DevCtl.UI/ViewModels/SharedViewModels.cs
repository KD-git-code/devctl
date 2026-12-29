using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.UI.Services;

namespace DevCtl.UI.ViewModels;

public static class UiRes
{
    public static Brush Brush(string key) => Application.Current?.Resources[key] as Brush ?? Brushes.White;
}

public static class ClusterBrushHelper
{
    private static readonly ConcurrentDictionary<(string Hex, byte Alpha), SolidColorBrush> BrushCache = new();

    public static Color ParseColor(string? hex, Color fallback)
    {
        if (ClusterCatalog.IsValidHexColor(hex))
        {
            try
            {
                return (Color)ColorConverter.ConvertFromString(hex!.Trim());
            }
            catch { }
        }
        return fallback;
    }

    private static SolidColorBrush GetCached(string? hex, byte alpha, Color? fallback)
    {
        var c = ParseColor(hex, fallback ?? Color.FromRgb(0x8E, 0x9B, 0xB8));
        var normalizedHex = ClusterCatalog.IsValidHexColor(hex)
            ? hex!.Trim().ToUpperInvariant()
            : $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        return BrushCache.GetOrAdd((normalizedHex, alpha), _ =>
        {
            var b = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
            b.Freeze();
            return b;
        });
    }

    public static SolidColorBrush Solid(string? hex, Color? fallback = null)
        => GetCached(hex, 0xFF, fallback);

    public static SolidColorBrush Soft(string? hex, byte alpha = 0x28, Color? fallback = null)
        => GetCached(hex, alpha, fallback);

    public static SolidColorBrush Border(string? hex, byte alpha = 0x6E, Color? fallback = null)
        => Soft(hex, alpha, fallback);
}

public sealed class SignalVm
{
    public string Title { get; }
    public string Detail { get; }
    public Brush DotBrush { get; }
    public string TargetRoute { get; }
    public string? TargetTab { get; }
    public string? TargetRepoFilter { get; }

    public SignalVm(string title, string detail, Brush dot, string targetRoute = "Doctor", string? targetTab = null, string? targetRepoFilter = null)
    {
        Title = title;
        Detail = detail;
        DotBrush = dot;
        TargetRoute = targetRoute;
        TargetTab = targetTab;
        TargetRepoFilter = targetRepoFilter;
    }
}

public sealed class ProjectRowVm
{
    public ProjectInfo Model { get; }
    public string Name => Model.Name;
    public string StackLabel => Model.StackLabel;
    public string Category => Model.Category;
    public string RelativePath { get; }
    public int ConvCount => Model.ConversationCount;
    public string ConvBadge => Model.ConversationCount > 0 ? $"{Model.ConversationCount} AG" : "—";

    public Visibility PinnedVis => Model.IsPinned ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ArchivedVis => Model.IsArchived ? Visibility.Visible : Visibility.Collapsed;

    public Brush StarFill => Model.IsPinned ? UiRes.Brush("Semantic.Gold") : Brushes.Transparent;
    public Brush StarStroke => Model.IsPinned ? UiRes.Brush("Semantic.Gold") : UiRes.Brush("Text.Muted");
    public Brush PinPillBg => Model.IsPinned ? UiRes.Brush("Semantic.GoldSoft") : Brushes.Transparent;

    public string TrustLabel => Model.TrustState == ProjectTrustState.Trusted ? "TRUSTED" : "UNTRUSTED";
    public Brush TrustBg => Model.TrustState == ProjectTrustState.Trusted ? UiRes.Brush("Semantic.SuccessSoft") : UiRes.Brush("Surface.Raised");
    public Brush TrustFg => Model.TrustState == ProjectTrustState.Trusted ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Text.Muted");

    public Brush StackBg => Model.Stack switch
    {
        ProjectStack.PythonMl => UiRes.Brush("Accent.MeridianSoft"),
        ProjectStack.DotNet => UiRes.Brush("Accent.VectorSoft"),
        ProjectStack.WebNode => UiRes.Brush("Accent.ForgeSoft"),
        _ => UiRes.Brush("Surface.Raised")
    };
    public Brush StackFg => Model.Stack switch
    {
        ProjectStack.PythonMl => UiRes.Brush("Accent.Meridian"),
        ProjectStack.DotNet => UiRes.Brush("Accent.Vector"),
        ProjectStack.WebNode => UiRes.Brush("Accent.Forge"),
        _ => UiRes.Brush("Text.Secondary")
    };

    public string GitSummary
    {
        get
        {
            if (!Model.Git.IsGitRepo) return "no git";
            var s = Model.Git.Branch + (Model.Git.DirtyCount > 0 ? $" · {Model.Git.DirtyCount} dirty" : " · clean");
            if (Model.Git.Ahead > 0) s += $" ↑{Model.Git.Ahead}";
            if (Model.Git.Behind > 0) s += $" ↓{Model.Git.Behind}";
            return s;
        }
    }

    public Brush GitFg => !Model.Git.IsGitRepo ? UiRes.Brush("Text.Muted")
        : Model.Git.DirtyCount > 0 ? UiRes.Brush("Semantic.Warning") : UiRes.Brush("Semantic.Success");

    public string IdentityLabel => Model.Git.IdentityStatus switch
    {
        GitIdentityStatus.PersonalOk => "personal",
        GitIdentityStatus.AcademicOk => "academic",
        GitIdentityStatus.Mismatch => "MISMATCH!",
        GitIdentityStatus.NotGit => "—",
        _ => "other"
    };

    public Brush IdentityFg => Model.Git.IdentityStatus == GitIdentityStatus.Mismatch
        ? UiRes.Brush("Semantic.Danger") : UiRes.Brush("Text.Secondary");

    public string GovernanceFlags =>
        (Model.Governance.HasAgentsMd ? "A" : "·") +
        (Model.Governance.HasPreCommit ? "P" : "·") +
        (Model.Governance.HasMlBridgeToml ? "M" : "·") +
        (Model.Governance.HasTests ? "T" : "·");

    // Cluster badges (Primary + optional Secondary)
    public string PrimaryClusterId { get; }
    public string PrimaryClusterName { get; }
    public Brush PrimaryClusterBrush { get; }
    public Brush PrimaryClusterSoftBrush { get; }
    public Brush PrimaryClusterBorderBrush { get; }

    public string SecondaryClusterId { get; }
    public string SecondaryClusterName { get; }
    public Brush SecondaryClusterBrush { get; }
    public Brush SecondaryClusterSoftBrush { get; }
    public Brush SecondaryClusterBorderBrush { get; }
    public bool HasSecondaryCluster { get; }
    public Visibility SecondaryClusterVis => HasSecondaryCluster ? Visibility.Visible : Visibility.Collapsed;

    public string LastCommitRelative { get; }

    public ProjectRowVm(ProjectInfo model, string devRoot, IReadOnlyList<ProjectClusterDefinition>? clusters = null)
    {
        Model = model;
        RelativePath = Path.GetRelativePath(devRoot, model.FullPath);

        var catalog = clusters is { Count: > 0 } ? clusters : ClusterCatalog.BuiltInDefaults();
        var effPrimaryId = model.EffectivePrimaryClusterId;
        var primary = catalog.FirstOrDefault(c => c.Id.Equals(effPrimaryId, StringComparison.OrdinalIgnoreCase))
                      ?? catalog.FirstOrDefault()
                      ?? ClusterCatalog.BuiltInDefaults()[0];

        PrimaryClusterId = primary.Id;
        PrimaryClusterName = primary.Name;
        PrimaryClusterBrush = ClusterBrushHelper.Solid(primary.ColorHex);
        PrimaryClusterSoftBrush = ClusterBrushHelper.Soft(primary.ColorHex, 0x26);
        PrimaryClusterBorderBrush = ClusterBrushHelper.Border(primary.ColorHex, 0x62);

        if (!string.IsNullOrWhiteSpace(model.SecondaryClusterId) &&
            !model.SecondaryClusterId.Equals(primary.Id, StringComparison.OrdinalIgnoreCase))
        {
            var sec = catalog.FirstOrDefault(c => c.Id.Equals(model.SecondaryClusterId, StringComparison.OrdinalIgnoreCase));
            if (sec is not null)
            {
                HasSecondaryCluster = true;
                SecondaryClusterId = sec.Id;
                SecondaryClusterName = sec.Name;
                SecondaryClusterBrush = ClusterBrushHelper.Solid(sec.ColorHex);
                SecondaryClusterSoftBrush = ClusterBrushHelper.Soft(sec.ColorHex, 0x22);
                SecondaryClusterBorderBrush = ClusterBrushHelper.Border(sec.ColorHex, 0x58);
            }
            else
            {
                SecondaryClusterId = "";
                SecondaryClusterName = "";
                SecondaryClusterBrush = Brushes.Transparent;
                SecondaryClusterSoftBrush = Brushes.Transparent;
                SecondaryClusterBorderBrush = Brushes.Transparent;
            }
        }
        else
        {
            SecondaryClusterId = "";
            SecondaryClusterName = "";
            SecondaryClusterBrush = Brushes.Transparent;
            SecondaryClusterSoftBrush = Brushes.Transparent;
            SecondaryClusterBorderBrush = Brushes.Transparent;
        }

        LastCommitRelative = model.Git.LastCommitUtc is { } lcu && lcu != default
            ? WorkstationState.RelativeTime(lcu)
            : (model.LastOpenedUtc is { } lo && lo != default ? WorkstationState.RelativeTime(lo) : "No commits");
    }
}

public sealed class ConvRowVm
{
    public AntigravityConversation Model { get; }
    public string Title => Model.Title;
    public string WorkspaceLabel => string.IsNullOrEmpty(Model.NormalizedWorkspacePath)
        ? "global" : Path.GetFileName(Model.NormalizedWorkspacePath);
    public string MetaLine => $"{WorkstationState.RelativeTime(Model.LastModifiedUtc)}  ·  {Model.StepCount} steps  ·  {Model.ConversationId[..Math.Min(8, Model.ConversationId.Length)]}";
    public string CompactMeta => $"{WorkspaceLabel} · {WorkstationState.RelativeTime(Model.LastModifiedUtc)} · {Model.StepCount} steps";
    public string PreviewShort => Model.Preview.Length > 150 ? Model.Preview[..150] + "…" : Model.Preview;
    public Visibility HasPreviewVis => string.IsNullOrWhiteSpace(Model.Preview) ? Visibility.Collapsed : Visibility.Visible;

    public string? LatestArtifactPath { get; }
    public int ArtifactCount { get; }
    public Visibility HasArtifactsVis => ArtifactCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string ArtifactsLabel => ArtifactCount == 1 ? "Artifact" : $"Artifacts ({ArtifactCount})";

    public ConvRowVm(AntigravityConversation model, bool scanArtifacts = false)
    {
        Model = model;
        if (scanArtifacts)
        {
            var arts = AppLauncher.ListConversationArtifacts(model.BrainDirPath);
            ArtifactCount = arts.Count;
            LatestArtifactPath = arts.FirstOrDefault();
        }
    }
}

public sealed class MlRunRowVm
{
    public MlBridgeRunInfo Model { get; }
    public string IdLabel => $"#{Model.Id}";
    public string Project => Model.Project;
    public string Action => Model.Action.ToUpperInvariant();
    public string StatusLabel => Model.Status.ToUpperInvariant();
    public string ShortSha => Model.GitSha.Length > 7 ? Model.GitSha[..7] : Model.GitSha;
    public string KaggleRef => Model.KaggleRef;
    public string DurationLabel => $"{Model.DurationSec:F1}s";
    public string CreatedAt => Model.CreatedAtUtc;

    public bool IsOk => Model.Status.Equals("ok", StringComparison.OrdinalIgnoreCase) || Model.Status.Equals("success", StringComparison.OrdinalIgnoreCase);
    public Brush StatusBg => IsOk ? UiRes.Brush("Semantic.SuccessSoft") : UiRes.Brush("Semantic.DangerSoft");
    public Brush StatusFg => IsOk ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Semantic.Danger");
    public Visibility HasArtifactVis => !string.IsNullOrWhiteSpace(Model.ArtifactPath) && Directory.Exists(Model.ArtifactPath)
        ? Visibility.Visible : Visibility.Collapsed;

    public MlRunRowVm(MlBridgeRunInfo model) => Model = model;
}

public sealed class DoctorRowVm
{
    public string Category { get; }
    public string Name { get; }
    public string Summary { get; }
    public string Detail { get; }
    public string SeverityLabel { get; }
    public Brush BadgeBg { get; }
    public Brush BadgeFg { get; }

    public DoctorRowVm(DoctorCheckResult c)
    {
        Category = c.Category;
        Name = c.Name;
        Summary = c.Summary;
        Detail = c.Detail;
        (SeverityLabel, BadgeBg, BadgeFg) = c.Severity switch
        {
            DoctorSeverity.Pass => ("PASS", UiRes.Brush("Semantic.SuccessSoft"), UiRes.Brush("Semantic.Success")),
            DoctorSeverity.Warn => ("WARN", UiRes.Brush("Semantic.WarningSoft"), UiRes.Brush("Semantic.Warning")),
            _ => ("FAIL", UiRes.Brush("Semantic.DangerSoft"), UiRes.Brush("Semantic.Danger"))
        };
    }
}

public sealed class AuditRowVm
{
    public AuditLogEntry Model { get; }
    public string When => WorkstationState.RelativeTime(Model.TimestampUtc);
    public string ExactTime => Model.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string CommandId => Model.CommandId;
    public string Category => Model.Category;
    public string Target => Model.Target;
    public string RiskLevel => Model.RiskLevel.ToUpperInvariant();
    public string Privilege => Model.Privilege;
    public string Outcome => Model.Outcome;
    public string Duration => $"{Model.DurationSec:F2}s";
    public string Summary => Model.SummaryRedacted;

    public Brush RiskBg => Model.RiskLevel switch
    {
        "Destructive" => UiRes.Brush("Semantic.DangerSoft"),
        "Mutating" => UiRes.Brush("Semantic.WarningSoft"),
        _ => UiRes.Brush("Surface.Raised")
    };
    public Brush RiskFg => Model.RiskLevel switch
    {
        "Destructive" => UiRes.Brush("Semantic.Danger"),
        "Mutating" => UiRes.Brush("Semantic.Warning"),
        _ => UiRes.Brush("Text.Secondary")
    };
    public Brush OutcomeFg => Model.Outcome.Equals("Success", StringComparison.OrdinalIgnoreCase)
        || Model.Outcome.Equals("Succeeded", StringComparison.OrdinalIgnoreCase)
        ? UiRes.Brush("Semantic.Success")
        : Model.Outcome.Equals("Cancelled", StringComparison.OrdinalIgnoreCase)
            ? UiRes.Brush("Semantic.Warning")
            : UiRes.Brush("Semantic.Danger");

    public AuditRowVm(AuditLogEntry model) => Model = model;
}

public sealed class OperationRowVm
{
    public OperationSnapshot Model { get; }
    public string Id => Model.Id;
    public string DisplayName => Model.DisplayName;
    public string CommandId => Model.CommandId;
    public string Target => Model.Target;
    public string StateLabel => Model.State.ToString().ToUpperInvariant();
    public string RiskLabel => Model.RiskLevel switch
    {
        CommandRiskLevel.Destructive => "DESTRUCTIVE",
        CommandRiskLevel.Mutating => "WRITE",
        _ => "READ"
    };
    public string MetaLine => Model.IsActive
        ? $"{Model.Target} · {Model.StatusMessage}"
        : $"{Model.Target} · {Model.DurationSec:F2}s · exit {Model.ExitCode} · {WorkstationState.RelativeTime(Model.FinishedUtc ?? Model.StartedUtc)}";
    public Visibility CancelVis => Model.IsActive ? Visibility.Visible : Visibility.Collapsed;

    public Brush StateBg => Model.State switch
    {
        OperationState.Running or OperationState.Queued => UiRes.Brush("Accent.VectorSoft"),
        OperationState.Succeeded => UiRes.Brush("Semantic.SuccessSoft"),
        OperationState.Cancelled or OperationState.Blocked => UiRes.Brush("Semantic.WarningSoft"),
        _ => UiRes.Brush("Semantic.DangerSoft")
    };
    public Brush StateFg => Model.State switch
    {
        OperationState.Running or OperationState.Queued => UiRes.Brush("Accent.Vector"),
        OperationState.Succeeded => UiRes.Brush("Semantic.Success"),
        OperationState.Cancelled or OperationState.Blocked => UiRes.Brush("Semantic.Warning"),
        _ => UiRes.Brush("Semantic.Danger")
    };
    public Brush RiskBg => Model.RiskLevel switch
    {
        CommandRiskLevel.Destructive => UiRes.Brush("Semantic.DangerSoft"),
        CommandRiskLevel.Mutating => UiRes.Brush("Semantic.WarningSoft"),
        _ => UiRes.Brush("Surface.Raised")
    };
    public Brush RiskFg => Model.RiskLevel switch
    {
        CommandRiskLevel.Destructive => UiRes.Brush("Semantic.Danger"),
        CommandRiskLevel.Mutating => UiRes.Brush("Semantic.Warning"),
        _ => UiRes.Brush("Text.Muted")
    };

    public OperationRowVm(OperationSnapshot model) => Model = model;
}
