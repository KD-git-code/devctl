using System.Windows;
using System.Windows.Controls;
using DevCtl.Core.Models;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Integrations;
using DevCtl.UI.Controls;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Shared;

public partial class MlRunsView : UserControl
{
    private readonly WorkstationState _state;
    private long _lastRenderedVersion = -1;

    public MlRunsView(WorkstationState state)
    {
        _state = state;
        InitializeComponent();
        _state.StateChanged += OnStateChanged;
        Unloaded += (_, _) => _state.StateChanged -= OnStateChanged;
        Render(force: true);
    }

    public void FocusSearch() => TxtSearch.Focus();

    private void OnStateChanged() => Dispatcher.InvokeAsync(() =>
    {
        SyncMlBridgePluginBanner();
        if (_state.MlRunsVersion == _lastRenderedVersion) return;
        Render(force: true);
    });

    private void Render(bool force = false)
    {
        SyncMlBridgePluginBanner();
        if (!force && _state.MlRunsVersion == _lastRenderedVersion && string.IsNullOrWhiteSpace(TxtSearch.Text))
            return;
        _lastRenderedVersion = _state.MlRunsVersion;
        var q = (TxtSearch.Text ?? "").Trim();
        var all = _state.MlRuns;
        var filtered = all.Where(r =>
            string.IsNullOrEmpty(q) ||
            r.Project.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            r.Action.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            r.KaggleRef.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            r.Tag.Contains(q, StringComparison.OrdinalIgnoreCase)
        ).Select(r => new MlRunRowVm(r)).ToList();

        TxtTotal.Text = all.Count.ToString();
        TxtPushes.Text = all.Count(r => r.Action.Contains("push", StringComparison.OrdinalIgnoreCase)).ToString();
        TxtPulls.Text = all.Count(r => r.Action.Contains("pull", StringComparison.OrdinalIgnoreCase)).ToString();
        TxtProjects.Text = all.Select(r => r.Project).Distinct(StringComparer.OrdinalIgnoreCase).Count().ToString();

        GridRuns.ItemsSource = filtered;
        EmptyState.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SyncMlBridgePluginBanner()
    {
        var conn = _state.ConnectorRegistry.Inspect(ConnectorIds.MlBridge);
        if (conn.IsOperational)
        {
            BannerMlBridgePlugin.Visibility = Visibility.Collapsed;
            return;
        }
        BannerMlBridgePlugin.Visibility = Visibility.Visible;
        TxtMlPluginTitle.Text = conn.Status == ConnectorStatus.Disabled
            ? "MLBridge Plugin is Disabled"
            : "MLBridge Optional Plugin Not Installed";
        TxtMlPluginDesc.Text = $"{conn.StatusSummary} · {(conn.SetupHint ?? "Run `mlbridge devctl-init` to link automatically.")}";
        BtnMlBridgeEnable.Visibility = conn.Status == ConnectorStatus.Disabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnEnableMlBridge_Click(object sender, RoutedEventArgs e)
    {
        _state.SetConnectorEnabled(ConnectorIds.MlBridge, true);
        SyncMlBridgePluginBanner();
    }

    private void BtnInstallMlBridge_Click(object sender, RoutedEventArgs e)
        => AppLauncher.OpenUrl(ConnectorRegistryService.MlBridgeRepoUrl);

    private void BtnRedetectMlBridge_Click(object sender, RoutedEventArgs e)
    {
        _state.RefreshConnectors();
        SyncMlBridgePluginBanner();
        var conn = _state.ConnectorRegistry.Inspect(ConnectorIds.MlBridge);
        _state.NotifyToast(conn.IsOperational ? "MLBridge plugin detected & active!" : conn.StatusSummary,
            conn.IsOperational ? ToastKind.Success : ToastKind.Info, 2600);
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e) => Render(force: true);

    private void BtnKaggleBridge_Click(object sender, RoutedEventArgs e)
        => _state.RequestNavigate("Doctor", "Ml");

    private void BtnArtifact_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MlRunRowVm vm })
        {
            var res = AppLauncher.OpenInExplorer(vm.Model.ArtifactPath);
            _state.NotifyToast(res.Message, res.Ok ? ToastKind.Success : ToastKind.Danger);
        }
    }
}
