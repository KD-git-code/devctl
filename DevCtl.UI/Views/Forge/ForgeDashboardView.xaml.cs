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
                GaugeGpu.SetMetric("RTX 4050",
                    idle ? "Standby (D3)" : $"{h.Gpu.MemoryUsedMb} / {h.Gpu.MemoryTotalMb} MiB",
                    idle ? $"0 / {h.Gpu.MemoryTotalMb} MiB · Optimus idle" : $"{h.Gpu.TemperatureC}°C · {h.Gpu.UtilizationPercent}% util",
                    idle ? 0 : Math.Max(h.Gpu.MemoryUsedPercent, h.Gpu.UtilizationPercent),
                    centerText: idle ? "IDLE" : $"{h.Gpu.TemperatureC}°",
                    accentBrush: UiRes.Brush("Accent.Meridian"));
            }
            else
                GaugeGpu.SetMetric("GPU", "Standby", "nvidia-smi N/A", 0, centerText: "—");
        }

        GridProjects.ItemsSource = active.Select(p => new ProjectRowVm(p, _state.Config.DevRoot)).ToList();

        var signals = new List<SignalVm>();
        if (_state.Health is not null)
        {
            foreach (var chk in _state.Health.Checks.Where(x => x.Severity != DoctorSeverity.Pass))
                signals.Add(new SignalVm(chk.Name, chk.Summary, chk.Severity == DoctorSeverity.Fail ? UiRes.Brush("Semantic.Danger") : UiRes.Brush("Semantic.Warning")));
        }
        var dirtyList = active.Where(p => p.Git.DirtyCount > 0).ToList();
        if (dirtyList.Count > 0)
            signals.Add(new SignalVm($"{dirtyList.Count} repositories have uncommitted changes",
                string.Join(", ", dirtyList.Take(5).Select(p => $"{p.Name} ({p.Git.DirtyCount})")),
                UiRes.Brush("Accent.Vector")));
        if (signals.Count == 0)
            signals.Add(new SignalVm("All clear", "Environment, PATH, vaults, and Git identities are healthy.", UiRes.Brush("Semantic.Success")));
        LstSignals.ItemsSource = signals.Take(5).ToList();

        var audits = _state.AuditEntries.Take(5).Select(a => new AuditRowVm(a)).ToList();
        LstRecentAudit.ItemsSource = audits;
        TxtNoAudit.Visibility = audits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        LstRecentConvs.ItemsSource = _state.Conversations.Take(4).Select(c => new ConvRowVm(c)).ToList();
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
