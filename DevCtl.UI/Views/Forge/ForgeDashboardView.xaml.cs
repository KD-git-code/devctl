using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.UI.Controls;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Forge;

public partial class ForgeDashboardView : UserControl
{
    private readonly WorkstationState _state;

    public ForgeDashboardView(WorkstationState state)
    {
        _state = state;
        InitializeComponent();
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
        BtnAllRepos.Content = $"All {active.Count} repositories →";

        // 4 Circular Hardware RingGauges (RAM, Drive C:, Drive D:, RTX 4050)
        if (_state.Health is { } h)
        {
            GaugeRam.SetMetric("Physical RAM", $"{h.RamUsedGb:F1} / {h.RamTotalGb:F1} GB",
                $"Commit {h.CommitUsedPercent:F0}%", h.RamUsedPercent,
                accentBrush: h.RamUsedPercent >= 85 ? UiRes.Brush("Semantic.Danger") : h.RamUsedPercent >= 75 ? UiRes.Brush("Semantic.Warning") : UiRes.Brush("Accent.Meridian"));

            var c = h.Drives.FirstOrDefault(d => d.DriveLetter.StartsWith("C", StringComparison.OrdinalIgnoreCase));
            if (c is not null)
                GaugeDriveC.SetMetric("Drive C:", $"{c.FreeGb:F1} GB free", $"of {c.TotalGb:F0} GB NVMe", c.UsedPercent,
                    centerText: $"{c.FreeGb:F0}G",
                    accentBrush: c.UsedPercent >= 90 ? UiRes.Brush("Semantic.Danger") : c.UsedPercent >= 80 ? UiRes.Brush("Semantic.Warning") : UiRes.Brush("Accent.Forge"));

            var d = h.Drives.FirstOrDefault(x => x.DriveLetter.StartsWith("D", StringComparison.OrdinalIgnoreCase));
            if (d is not null)
                GaugeDriveD.SetMetric("Drive D:", $"{d.FreeGb:F1} GB free", $"of {d.TotalGb:F0} GB", d.UsedPercent,
                    centerText: $"{d.FreeGb:F0}G", accentBrush: UiRes.Brush("Accent.Vector"));

            if (h.Gpu.Available)
            {
                bool idle = h.Gpu.MemoryUsedMb == 0 && h.Gpu.TemperatureC == 0 && h.Gpu.UtilizationPercent == 0;
                var gpuLabel = string.IsNullOrWhiteSpace(h.Gpu.Name) ? "RTX 4050" : h.Gpu.Name.Replace("NVIDIA GeForce ", "").Replace(" Laptop GPU", "");
                GaugeGpu.SetMetric(gpuLabel,
                    idle ? "Standby (D3)" : $"{h.Gpu.MemoryUsedMb} / {h.Gpu.MemoryTotalMb} MiB",
                    idle ? $"0 / {h.Gpu.MemoryTotalMb} MiB · Optimus idle" : $"{h.Gpu.TemperatureC}°C · {h.Gpu.UtilizationPercent}% util",
                    idle ? 0 : Math.Max(h.Gpu.MemoryUsedPercent, h.Gpu.UtilizationPercent),
                    centerText: idle ? "IDLE" : $"{h.Gpu.TemperatureC}°",
                    accentBrush: UiRes.Brush("Accent.Meridian"));
            }
            else
                GaugeGpu.SetMetric("GPU", "Standby", "nvidia-smi N/A", 0, centerText: "—");
        }

        // 5-Pill Actionable Operational KPI Strip
        TxtKpiDirty.Text = dirty.ToString();
        TxtKpiDirty.Foreground = dirty > 0 ? UiRes.Brush("Semantic.Warning") : UiRes.Brush("Semantic.Success");
        TxtKpiDirtySub.Text = dirty == 0 ? "All clean" : $"{dirty} dirty repo(s)";

        var openTasks = _state.Db.GetTotalOpenTaskCount();
        TxtKpiTasks.Text = openTasks.ToString();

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

        GridProjects.ItemsSource = active.Select(p => new ProjectRowVm(p, _state.Config.DevRoot)).ToList();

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

    private void GridProjects_SelectionChanged(object sender, SelectionChangedEventArgs e) { }

    private void GridProjects_OpenRow(object sender, MouseButtonEventArgs e)
    {
        if (GridProjects.SelectedItem is ProjectRowVm vm)
            _state.RequestOpenProject(vm.Model);
    }

    private void BtnOpenVectorRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ProjectRowVm vm })
            _state.RequestOpenProject(vm.Model);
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
}
