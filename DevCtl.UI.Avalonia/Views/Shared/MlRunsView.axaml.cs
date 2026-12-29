using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using DevCtl.Core.Models;
using DevCtl.Infrastructure;
using DevCtl.UI.Avalonia.Services;

namespace DevCtl.UI.Avalonia.Views.Shared;

public partial class MlRunsView : UserControl
{
    private sealed record RunRow(
        string Project,
        string Action,
        string KaggleRef,
        string Status,
        IBrush StatusBg,
        IBrush StatusFg,
        string Timestamp,
        string ArtifactPath,
        bool HasArtifact);

    private readonly AvaloniaWorkstationHost? _host;

    public MlRunsView()
    {
        InitializeComponent();
    }

    public MlRunsView(AvaloniaWorkstationHost host) : this()
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        RefreshView();
    }

    public void RefreshView()
    {
        if (_host is null) return;

        bool operational = _host.IsConnectorOperational(ConnectorIds.MlBridge);
        MlBridgeBanner.IsVisible = !operational;
        if (!operational)
        {
            var desc = _host.Connectors.FirstOrDefault(c => c.Id.Equals(ConnectorIds.MlBridge, StringComparison.OrdinalIgnoreCase));
            BannerDetailText.Text = desc?.StatusSummary ?? "Enable the connector or install mlbridge to sync local ↔ Kaggle runs.";
        }

        var q = (SearchBox.Text ?? "").Trim();
        var filtered = _host.MlRuns
            .Where(r => string.IsNullOrEmpty(q)
                        || r.Project.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || r.Action.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || r.KaggleRef.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || r.Status.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.Id)
            .ToList();

        var rows = filtered.Select(r =>
        {
            var st = (r.Status ?? "").ToUpperInvariant();
            bool isOk = st is "OK" or "SUCCESS" or "SUCCEEDED" or "COMPLETE";
            bool isErr = st is "FAIL" or "FAILED" or "ERROR";
            var bg = isOk ? "#192B20" : isErr ? "#2E1A1E" : "#2B2318";
            var fg = isOk ? "#65B380" : isErr ? "#CE6A75" : "#D9A85B";

            return new RunRow(
                Project: r.Project,
                Action: r.Action,
                KaggleRef: string.IsNullOrWhiteSpace(r.KaggleRef) ? "—" : r.KaggleRef,
                Status: string.IsNullOrWhiteSpace(st) ? "UNKNOWN" : st,
                StatusBg: SolidColorBrush.Parse(bg),
                StatusFg: SolidColorBrush.Parse(fg),
                Timestamp: string.IsNullOrWhiteSpace(r.CreatedAtUtc) ? "—" : r.CreatedAtUtc,
                ArtifactPath: r.ArtifactPath ?? "",
                HasArtifact: !string.IsNullOrWhiteSpace(r.ArtifactPath));
        }).ToList();

        RunsList.ItemsSource = rows;
        CountText.Text = $"{rows.Count} of {_host.MlRuns.Count} run(s)";
    }

    private void SearchBox_TextChanged(object? sender, TextChangedEventArgs e) => RefreshView();

    private void RefreshButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        _ = _host.RefreshAllAsync(silent: true);
        RefreshView();
    }

    private void EnableConnector_Click(object? sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        _host.SetConnectorEnabled(ConnectorIds.MlBridge, true);
        RefreshView();
    }

    private void InstallMlBridge_Click(object? sender, RoutedEventArgs e)
    {
        var desc = _host?.Connectors.FirstOrDefault(c => c.Id.Equals(ConnectorIds.MlBridge, StringComparison.OrdinalIgnoreCase));
        var url = !string.IsNullOrWhiteSpace(desc?.InstallUrl)
            ? desc!.InstallUrl!
            : "https://github.com/KD-git-code/mlbridge";
        var (ok, msg) = AppLauncher.OpenUrl(url);
        _host?.NotifyToast(msg, ok ? "info" : "danger");
    }

    private void RedetectConnector_Click(object? sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        _host.RefreshConnectors();
        RefreshView();
    }

    private void OpenArtifacts_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string path || string.IsNullOrWhiteSpace(path)) return;
        var (ok, msg) = AppLauncher.OpenInExplorer(path);
        _host?.NotifyToast(msg, ok ? "info" : "danger");
    }
}
