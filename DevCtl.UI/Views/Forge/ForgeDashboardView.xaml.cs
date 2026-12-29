using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Meridian;
using DevCtl.UI.Controls;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Forge;

public partial class ForgeDashboardView : UserControl
{
    private const string LocCacheKey = "workspace.loc";

    private readonly WorkstationState _state;
    private readonly Dictionary<string, RepoLocSummary> _repoLocOverrides = new(StringComparer.OrdinalIgnoreCase);
    private string? _selectedCardPath;
    private WorkspaceLocReport? _locReport;
    private bool _isScanningLoc;
    private RingGauge? _ramGauge;
    private RingGauge? _gpuGauge;
    private readonly List<RingGauge> _driveGauges = new();

    public ForgeDashboardView(WorkstationState state)
    {
        _state = state;
        InitializeComponent();

        if (_state.Cache.TryGet<WorkspaceLocReport>(LocCacheKey, out var cachedLoc, out _))
            _locReport = cachedLoc;

        _state.StateChanged += OnStateChanged;
        Unloaded += (_, _) => _state.StateChanged -= OnStateChanged;
        Render();
    }

    private void OnStateChanged() => Dispatcher.Invoke(Render);

    public void Render()
    {
        var active = _state.Projects.Where(p => !p.IsArchived).ToList();
        var dirty = active.Count(p => p.Git.DirtyCount > 0);
        var trusted = active.Count(p => p.TrustState == ProjectTrustState.Trusted);
        var archived = _state.Projects.Count - active.Count;

        TxtSummary.Text = $"{active.Count} active repositories ({trusted} trusted, {dirty} dirty) · {_state.Conversations.Count} Antigravity chats · {archived} archived";
        BtnAllRepos.Content = $"View all {active.Count} →";

        // Dynamic Multi-Drive & Dynamic GPU Hardware RingGauges (zero flicker on refresh)
        if (_state.Health is { } h)
        {
            var drives = h.Drives.Take(5).ToList();
            EnsureHardwareGauges(drives.Count);

            _ramGauge!.SetMetric(
                "Physical RAM",
                $"{h.RamUsedGb:F1} / {h.RamTotalGb:F1} GB",
                $"Commit {h.CommitUsedPercent:F0}%",
                h.RamUsedPercent,
                accentBrush: h.RamUsedPercent >= 85
                    ? UiRes.Brush("Semantic.Danger")
                    : h.RamUsedPercent >= 75
                        ? UiRes.Brush("Semantic.Warning")
                        : UiRes.Brush("Accent.Meridian"));

            for (int i = 0; i < drives.Count; i++)
            {
                var drv = drives[i];
                var defaultStroke = (i % 3) switch
                {
                    0 => UiRes.Brush("Accent.Forge"),
                    1 => UiRes.Brush("Accent.Vector"),
                    _ => UiRes.Brush("Accent.Meridian")
                };
                var driveAccent = drv.UsedPercent >= 90
                    ? UiRes.Brush("Semantic.Danger")
                    : drv.UsedPercent >= 80
                        ? UiRes.Brush("Semantic.Warning")
                        : defaultStroke;

                _driveGauges[i].SetMetric(
                    drv.DisplayLabel.ToUpperInvariant(),
                    $"{drv.FreeGb:F1} GB free",
                    $"of {drv.TotalGb:F0} GB",
                    drv.UsedPercent,
                    centerText: $"{drv.FreeGb:F0}G",
                    accentBrush: driveAccent);
            }

            var gpuLabel = h.Gpu.ShortName.ToUpperInvariant();
            if (!h.Gpu.Available)
            {
                _gpuGauge!.SetMetric(
                    gpuLabel,
                    "No Discrete GPU",
                    "CPU-only telemetry",
                    0,
                    centerText: "INTEGRATED",
                    accentBrush: UiRes.Brush("Text.Muted"));
            }
            else
            {
                bool idle = h.Gpu.MemoryUsedMb == 0 && h.Gpu.TemperatureC == 0 && h.Gpu.UtilizationPercent == 0;
                _gpuGauge!.SetMetric(
                    gpuLabel,
                    idle ? "Standby (D3)" : $"{h.Gpu.MemoryUsedMb} / {h.Gpu.MemoryTotalMb} MiB",
                    idle ? $"0 / {h.Gpu.MemoryTotalMb} MiB" : $"{h.Gpu.TemperatureC}°C · {h.Gpu.UtilizationPercent}% util",
                    idle ? 0 : Math.Max(h.Gpu.MemoryUsedPercent, h.Gpu.UtilizationPercent),
                    centerText: idle ? "IDLE" : $"{h.Gpu.TemperatureC}°",
                    accentBrush: UiRes.Brush("Accent.Meridian"));
            }
        }

        // 6-Pill Actionable Operational KPI Strip
        TxtKpiDirty.Text = dirty.ToString();
        TxtKpiDirty.Foreground = dirty > 0 ? UiRes.Brush("Semantic.Warning") : UiRes.Brush("Semantic.Success");
        TxtKpiDirtySub.Text = dirty == 0 ? "All clean" : $"{dirty} dirty repo(s)";

        var openTasks = _state.Db.GetTotalOpenTaskCount();
        TxtKpiTasks.Text = openTasks.ToString();

        if (_isScanningLoc)
        {
            TxtKpiLoc.Text = "…";
            TxtKpiLoc.FontSize = 15.5;
            TxtKpiLocSub.Text = "Scanning…";
            BtnKpiLoc.ToolTip = "Scanning active repositories for code lines…";
        }
        else if (_locReport is { } loc)
        {
            TxtKpiLoc.Text = loc.ShortLocLabel;
            TxtKpiLoc.FontSize = 16;
            TxtKpiLocSub.Text = $"{loc.TotalFiles:N0} files";
            BtnKpiLoc.ToolTip = $"{loc.TooltipBreakdown}\nClick to rescan";
        }
        else
        {
            TxtKpiLoc.Text = "Run cloc ▸";
            TxtKpiLoc.FontSize = 11.5;
            TxtKpiLocSub.Text = "One-shot scan";
            BtnKpiLoc.ToolTip = "Run fast native code-line scan across active repos (no perl required)";
        }

        TxtKpiPkgs.Text = _state.CachedPrimaryVenvPackageCount > 0
            ? _state.CachedPrimaryVenvPackageCount.ToString()
            : "—";

        TxtKpiKaggle.Text = _state.MlRuns.Count.ToString();

        if (_state.CacheReport is { } cr)
        {
            TxtKpiCache.Text = cr.TotalLabel;
            TxtKpiCacheSub.Text = cr.Projects.Count > 0 ? $"{cr.Projects.Count} repo(s) →" : "Clean";
        }
        else
        {
            TxtKpiCache.Text = "…";
            TxtKpiCacheSub.Text = "Scanning caches";
        }

        // Top 6 recently-committed repo cards (2x3 compact UniformGrid)
        var locByPath = _locReport?.Projects.ToDictionary(r => r.ProjectPath, StringComparer.OrdinalIgnoreCase);
        var top6 = active
            .OrderByDescending(p => p.Git.LastCommitUtc ?? p.LastOpenedUtc ?? DateTime.MinValue)
            .Take(6)
            .Select(p =>
            {
                RepoLocSummary? repoLoc = null;
                if (_repoLocOverrides.TryGetValue(p.FullPath, out var overrideLoc))
                    repoLoc = overrideLoc;
                else if (locByPath is not null && locByPath.TryGetValue(p.FullPath, out var cachedRepoLoc))
                    repoLoc = cachedRepoLoc;

                return new RecentRepoCardVm(
                    p,
                    _state,
                    isSelected: _selectedCardPath is not null && p.FullPath.Equals(_selectedCardPath, StringComparison.OrdinalIgnoreCase),
                    repoLoc: repoLoc);
            })
            .ToList();
        LstRecentCards.ItemsSource = top6;

        // Clickable Diagnostic Signals
        var signals = new List<SignalVm>();
        if (_state.Health is not null)
        {
            foreach (var chk in _state.Health.Checks.Where(x => x.Severity != DoctorSeverity.Pass))
            {
                var tab = chk.Category switch
                {
                    "Python" => "Envs",
                    "Toolchain" => "Toolchain",
                    _ => "Telemetry"
                };
                signals.Add(new SignalVm(
                    chk.Name,
                    chk.Summary,
                    chk.Severity == DoctorSeverity.Fail ? UiRes.Brush("Semantic.Danger") : UiRes.Brush("Semantic.Warning"),
                    targetRoute: "Doctor",
                    targetTab: tab));
            }
        }
        var dirtyList = active.Where(p => p.Git.DirtyCount > 0).ToList();
        if (dirtyList.Count > 0)
        {
            signals.Add(new SignalVm(
                $"{dirtyList.Count} repositories have uncommitted changes",
                string.Join(", ", dirtyList.Take(5).Select(p => $"{p.Name} ({p.Git.DirtyCount})")),
                UiRes.Brush("Accent.Vector"),
                targetRoute: "Repositories",
                targetRepoFilter: "DIRTY"));
        }
        if (_state.CacheReport is { TotalMb: >= 150 } bigCache)
        {
            signals.Add(new SignalVm(
                $"{bigCache.TotalLabel} reclaimable build/lint caches",
                $"Top: {string.Join(", ", bigCache.Projects.Take(3).Select(p => $"{p.ProjectName} ({p.SizeLabel})"))}",
                UiRes.Brush("Accent.Forge"),
                targetRoute: "Doctor",
                targetTab: "Cache"));
        }
        if (signals.Count == 0)
            signals.Add(new SignalVm("All clear", "Environment, PATH, vaults, and Git identities are healthy.", UiRes.Brush("Semantic.Success"), targetRoute: "Doctor", targetTab: "Telemetry"));
        LstSignals.ItemsSource = signals.Take(5).ToList();

        var audits = _state.AuditEntries.Take(5).Select(a => new AuditRowVm(a)).ToList();
        LstRecentAudit.ItemsSource = audits;
        TxtNoAudit.Visibility = audits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        LstRecentConvs.ItemsSource = _state.Conversations.Take(4).Select(c => new ConvRowVm(c)).ToList();
    }

    // ==================== KPI STRIP & CLICKABLE RAIL HANDLERS ====================

    private void KpiDirty_Click(object sender, RoutedEventArgs e)
    {
        _state.ViewState.ReposFilter = _state.Projects.Any(p => !p.IsArchived && p.Git.DirtyCount > 0) ? "DIRTY" : "ALL";
        _state.RequestNavigate("Repositories");
    }

    private void KpiTasks_Click(object sender, RoutedEventArgs e)
    {
        var withTasks = _state.Projects.FirstOrDefault(p => !p.IsArchived && _state.Db.GetProjectTasks(p.FullPath).Any(t => !t.IsCompleted))
                        ?? _state.Projects.FirstOrDefault(p => !p.IsArchived);
        if (withTasks is not null)
            _state.RequestOpenProject(withTasks, "Tasks");
        else
            _state.RequestNavigate("Repositories");
    }

    private async void KpiLoc_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanningLoc) return;

        _isScanningLoc = true;
        Render();

        try
        {
            var projects = _state.Projects.ToList();
            var report = await Task.Run(() => CodeMetricsService.ScanWorkspace(projects));
            _locReport = report;
            _repoLocOverrides.Clear();
            _state.Cache.Set(LocCacheKey, report, TimeSpan.FromHours(6), persistToDisk: true);
            _state.NotifyToast(
                $"LOC scan: {report.ShortLocLabel} lines across {report.TotalFiles:N0} files ({report.ScanMs:F0} ms)",
                ToastKind.Success,
                2800);
        }
        catch (Exception ex)
        {
            _state.NotifyToast($"LOC scan failed: {ex.Message}", ToastKind.Danger, 3200);
        }
        finally
        {
            _isScanningLoc = false;
            Render();
        }
    }

    private void KpiPython_Click(object sender, RoutedEventArgs e) => _state.RequestNavigate("Doctor", "Envs");
    private void KpiKaggle_Click(object sender, RoutedEventArgs e) => _state.RequestNavigate("Doctor", "Ml");
    private void KpiCache_Click(object sender, RoutedEventArgs e) => _state.RequestNavigate("Doctor", "Cache");

    private void BtnSignal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SignalVm vm }) return;
        if (!string.IsNullOrWhiteSpace(vm.TargetRepoFilter))
            _state.ViewState.ReposFilter = vm.TargetRepoFilter;
        _state.RequestNavigate(vm.TargetRoute, vm.TargetTab);
    }

    private void BtnAuditRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AuditRowVm vm }) return;
        _state.ViewState.PendingAuditFocus = (vm.Model.CommandId, vm.Model.Target, vm.Model.TimestampUtc);
        _state.RequestNavigate("Audit");
    }

    // ==================== RECENT REPO CARD HANDLERS ====================

    private void RepoCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: RecentRepoCardVm vm }) return;
        if (e.ClickCount == 2)
        {
            _state.RequestOpenProject(vm.Model);
            return;
        }
        _selectedCardPath = string.Equals(_selectedCardPath, vm.Model.FullPath, StringComparison.OrdinalIgnoreCase)
            ? null
            : vm.Model.FullPath;
        Render();
    }

    private void BtnTogglePinCard_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: RecentRepoCardVm vm })
            _state.TogglePin(vm.Model);
    }

    private void BtnOpenVectorRow_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: RecentRepoCardVm vm })
            _state.RequestOpenProject(vm.Model);
    }

    private void BtnOpenAgCard_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: RecentRepoCardVm vm })
        {
            var latestId = vm.Model.Conversations.FirstOrDefault()?.ConversationId;
            LaunchToast(AppLauncher.OpenInAntigravity(vm.Model.FullPath, latestId, vm.Model.Name));
        }
    }

    private void BtnOpenPw7Card_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: RecentRepoCardVm vm })
            LaunchToast(AppLauncher.OpenInTerminal(vm.Model.FullPath, false));
    }

    private async void BtnLocCard_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { Tag: RecentRepoCardVm vm }) return;

        try
        {
            var summary = await Task.Run(() => CodeMetricsService.ScanRepository(vm.Model.Name, vm.Model.FullPath));
            _repoLocOverrides[summary.ProjectPath] = summary;
            Render();

            var topLang = summary.TopLanguages.Count > 0
                ? $" ({string.Join(" · ", summary.TopLanguages.Take(3).Select(l => $"{l.Language} {CodeMetricsService.FormatLoc(l.CodeLines)}"))})"
                : "";
            _state.NotifyToast($"{summary.ProjectName}: {summary.ShortLocLabel} LOC{topLang}", ToastKind.Success, 2800);
        }
        catch (Exception ex)
        {
            _state.NotifyToast($"LOC scan failed for {vm.Model.Name}: {ex.Message}", ToastKind.Danger, 3000);
        }
    }

    private void BtnAllRepos_Click(object sender, RoutedEventArgs e) => _state.RequestNavigate("Repositories");
    private void BtnMeridian_Click(object sender, RoutedEventArgs e) => _state.RequestNavigate("Doctor", "Telemetry");
    private void BtnAuditLog_Click(object sender, RoutedEventArgs e) => _state.RequestNavigate("Audit");
    private void BtnAllChats_Click(object sender, RoutedEventArgs e) => _state.RequestNavigate("Conversations");

    private void BtnCloneRepo_Click(object sender, RoutedEventArgs e)
        => _state.RequestOpenCloneWizard();

    private async void BtnMorningSync_Click(object sender, RoutedEventArgs e)
        => await _state.ExecuteCommandAsync("git.fetch-all");
    private void BtnPw7_Click(object sender, RoutedEventArgs e) => LaunchToast(AppLauncher.OpenInTerminal(_state.Config.DevRoot, false));
    private void BtnBash_Click(object sender, RoutedEventArgs e) => LaunchToast(AppLauncher.OpenInTerminal(_state.Config.DevRoot, true));
    private void BtnVaults_Click(object sender, RoutedEventArgs e) => LaunchToast(AppLauncher.OpenInExplorer(_state.Config.VaultsRoot));
    private void BtnDevRoot_Click(object sender, RoutedEventArgs e) => LaunchToast(AppLauncher.OpenInExplorer(_state.Config.DevRoot));

    private void BtnOpenConv_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvRowVm vm })
        {
            var res = AppLauncher.OpenConversation(vm.Model.NormalizedWorkspacePath, vm.Model.ConversationId);
            try { Clipboard.SetText($"conversation://{vm.Model.ConversationId}"); } catch { }
            LaunchToast(res);
        }
    }

    private void LaunchToast((bool Ok, string Message) res)
        => _state.NotifyToast(res.Message, res.Ok ? ToastKind.Success : ToastKind.Danger, 2400);

    private void EnsureHardwareGauges(int driveCount)
    {
        if (_ramGauge is not null && _gpuGauge is not null && _driveGauges.Count == driveCount)
            return;

        HardwareGaugesGrid.Children.Clear();
        _driveGauges.Clear();

        _ramGauge ??= new RingGauge { Margin = new Thickness(5, 0, 5, 0) };
        HardwareGaugesGrid.Children.Add(_ramGauge);

        for (int i = 0; i < driveCount; i++)
        {
            var g = new RingGauge { Margin = new Thickness(5, 0, 5, 0) };
            _driveGauges.Add(g);
            HardwareGaugesGrid.Children.Add(g);
        }

        _gpuGauge ??= new RingGauge { Margin = new Thickness(5, 0, 5, 0) };
        HardwareGaugesGrid.Children.Add(_gpuGauge);

        HardwareGaugesGrid.Columns = 1 + driveCount + 1;
    }

    public sealed class RecentRepoCardVm
    {
        public ProjectInfo Model { get; }
        public string Name => Model.Name;
        public string PinGlyph => Model.IsPinned ? "★" : "☆";
        public Brush PinGlyphBrush => Model.IsPinned ? UiRes.Brush("Semantic.Gold") : UiRes.Brush("Text.Muted");

        public string PrimaryClusterName { get; }
        public Brush PrimaryClusterBrush { get; }
        public Brush PrimaryClusterSoftBrush { get; }
        public Brush PrimaryClusterBorderBrush { get; }

        public string SecondaryClusterName { get; }
        public Brush SecondaryClusterBrush { get; }
        public Brush SecondaryClusterSoftBrush { get; }
        public Brush SecondaryClusterBorderBrush { get; }
        public Visibility SecondaryClusterVis { get; }

        public string LocBadgeText { get; }
        public string LocTooltip { get; }
        public Visibility LocBadgeVis { get; }

        public string BranchPill => Model.Git.IsGitRepo
            ? $"⎇ {(string.IsNullOrWhiteSpace(Model.Git.Branch) ? "HEAD" : Model.Git.Branch)}"
            : "no git";

        public string StatusDotLabel => !Model.Git.IsGitRepo ? "—"
            : Model.Git.DirtyCount > 0 ? $"● {Model.Git.DirtyCount} dirty"
            : "● Clean";

        public Brush GitFg => !Model.Git.IsGitRepo ? UiRes.Brush("Text.Muted")
            : Model.Git.DirtyCount > 0 ? UiRes.Brush("Semantic.Warning")
            : UiRes.Brush("Semantic.Success");

        public string TrustShortLabel => Model.TrustState == ProjectTrustState.Trusted ? "Trusted" : "Review";
        public Brush TrustBg => Model.TrustState == ProjectTrustState.Trusted ? UiRes.Brush("Semantic.SuccessSoft") : UiRes.Brush("Semantic.WarningSoft");
        public Brush TrustFg => Model.TrustState == ProjectTrustState.Trusted ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Semantic.Warning");

        public string LastCommitSubject => !string.IsNullOrWhiteSpace(Model.Git.LastCommitMessage)
            ? Model.Git.LastCommitMessage
            : (Model.Git.IsGitRepo ? "No commit message" : "Not a Git repository");

        public string LastCommitRelative => Model.Git.LastCommitUtc is { } lcu && lcu != default
            ? WorkstationState.RelativeTime(lcu)
            : (Model.LastOpenedUtc is { } lo && lo != default ? WorkstationState.RelativeTime(lo) : "No commits");

        public Brush CardBackground { get; }
        public Brush CardBorderBrush { get; }

        public RecentRepoCardVm(ProjectInfo model, WorkstationState state, bool isSelected, RepoLocSummary? repoLoc = null)
        {
            Model = model;
            var primary = state.ResolveCluster(model.EffectivePrimaryClusterId);
            PrimaryClusterName = primary.Name;
            PrimaryClusterBrush = ClusterBrushHelper.Solid(primary.ColorHex);
            PrimaryClusterSoftBrush = ClusterBrushHelper.Soft(primary.ColorHex, 0x26);
            PrimaryClusterBorderBrush = ClusterBrushHelper.Border(primary.ColorHex, 0x60);

            if (!string.IsNullOrWhiteSpace(model.SecondaryClusterId) &&
                !model.SecondaryClusterId.Equals(primary.Id, StringComparison.OrdinalIgnoreCase))
            {
                var sec = state.ResolveCluster(model.SecondaryClusterId);
                SecondaryClusterName = sec.Name;
                SecondaryClusterBrush = ClusterBrushHelper.Solid(sec.ColorHex);
                SecondaryClusterSoftBrush = ClusterBrushHelper.Soft(sec.ColorHex, 0x22);
                SecondaryClusterBorderBrush = ClusterBrushHelper.Border(sec.ColorHex, 0x56);
                SecondaryClusterVis = Visibility.Visible;
            }
            else
            {
                SecondaryClusterName = "";
                SecondaryClusterBrush = Brushes.Transparent;
                SecondaryClusterSoftBrush = Brushes.Transparent;
                SecondaryClusterBorderBrush = Brushes.Transparent;
                SecondaryClusterVis = Visibility.Collapsed;
            }

            if (repoLoc is not null)
            {
                LocBadgeText = $"{repoLoc.ShortLocLabel} LOC";
                LocTooltip = repoLoc.TopLanguages.Count > 0
                    ? string.Join(" · ", repoLoc.TopLanguages.Take(5).Select(l => $"{l.Language} {CodeMetricsService.FormatLoc(l.CodeLines)}"))
                    : $"{repoLoc.TotalFiles:N0} files";
                LocBadgeVis = Visibility.Visible;
            }
            else
            {
                LocBadgeText = "";
                LocTooltip = "";
                LocBadgeVis = Visibility.Collapsed;
            }

            CardBackground = isSelected ? UiRes.Brush("Accent.ForgeSoft") : UiRes.Brush("Surface.Base");
            CardBorderBrush = isSelected ? UiRes.Brush("Accent.ForgeBorder") : UiRes.Brush("Border.Subtle");
        }
    }
}
