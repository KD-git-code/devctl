using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using DevCtl.Core.Models;
using DevCtl.UI.Avalonia.Services;

namespace DevCtl.UI.Avalonia.Views.Shared;

public partial class OperationsCenterView : UserControl
{
    private sealed record OpRow(
        string Id,
        string DisplayName,
        string TargetAndTime,
        string StatusMessage,
        string StatusLabel,
        IBrush StatusBg,
        IBrush StatusFg,
        bool IsActive,
        OperationSnapshot Snapshot);

    private readonly AvaloniaWorkstationHost? _host;
    private string? _selectedOpId;

    public OperationsCenterView()
    {
        InitializeComponent();
    }

    public OperationsCenterView(AvaloniaWorkstationHost host) : this()
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));

        AttachedToVisualTree += (_, _) =>
        {
            _host.Operations.OperationsChanged += OnOperationsChanged;
            _host.Operations.OperationOutputLine += OnOperationOutputLine;
            RefreshList();
        };

        DetachedFromVisualTree += (_, _) =>
        {
            _host.Operations.OperationsChanged -= OnOperationsChanged;
            _host.Operations.OperationOutputLine -= OnOperationOutputLine;
        };
    }

    private void OnOperationsChanged()
    {
        Dispatcher.UIThread.Post(RefreshList);
    }

    private void OnOperationOutputLine(string opId, string line)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (string.Equals(_selectedOpId, opId, StringComparison.Ordinal))
            {
                OutputBox.Text = string.IsNullOrEmpty(OutputBox.Text)
                    ? line
                    : OutputBox.Text + Environment.NewLine + line;
                OutputBox.CaretIndex = OutputBox.Text.Length;
            }
        });
    }

    private void RefreshList()
    {
        if (_host is null) return;
        var ops = _host.Operations.GetOperations();
        var rows = ops.Select(CreateRow).ToList();
        OpsList.ItemsSource = rows;

        int running = ops.Count(o => o.IsActive);
        SubtitleText.Text = running > 0
            ? $"{running} active operation(s) · {ops.Count} total tracked"
            : $"{ops.Count} tracked operation(s) · live redacted stream";

        if (rows.Count == 0)
        {
            _selectedOpId = null;
            SelectedTitleText.Text = "No operations yet";
            SelectedMetaText.Text = "Run any tracked command (git, uv, mlbridge, cache clean) to see output here.";
            CommandPreviewText.Text = "—";
            OutputBox.Text = "";
            return;
        }

        var idx = !string.IsNullOrWhiteSpace(_selectedOpId)
            ? rows.FindIndex(r => r.Id == _selectedOpId)
            : 0;
        if (idx < 0) idx = 0;

        OpsList.SelectedIndex = idx;
        ShowOperation(rows[idx].Snapshot);
    }

    private static OpRow CreateRow(OperationSnapshot snap)
    {
        var (label, bg, fg) = snap.State switch
        {
            OperationState.Queued => ("QUEUED", "#2B2834", "#B2AEB8"),
            OperationState.Running => ("RUNNING", "#1A2530", "#74A1C8"),
            OperationState.Succeeded => ("OK", "#192B20", "#65B380"),
            OperationState.Failed => ("FAILED", "#2E1A1E", "#CE6A75"),
            OperationState.Cancelled => ("CANCELLED", "#2E2416", "#D9A85B"),
            _ => ("BLOCKED", "#2E1A1E", "#CE6A75")
        };

        var local = snap.StartedUtc.ToLocalTime();
        var meta = $"{snap.Target} · {local:HH:mm:ss} · {snap.DurationSec:F1}s";

        return new OpRow(
            Id: snap.Id,
            DisplayName: snap.DisplayName,
            TargetAndTime: meta,
            StatusMessage: snap.StatusMessage,
            StatusLabel: label,
            StatusBg: SolidColorBrush.Parse(bg),
            StatusFg: SolidColorBrush.Parse(fg),
            IsActive: snap.IsActive,
            Snapshot: snap);
    }

    private void OpsList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (OpsList.SelectedItem is OpRow row)
        {
            _selectedOpId = row.Id;
            ShowOperation(row.Snapshot);
        }
    }

    private void ShowOperation(OperationSnapshot snap)
    {
        SelectedTitleText.Text = snap.DisplayName;
        SelectedMetaText.Text = $"Target: {snap.Target}  ·  State: {snap.State}  ·  Exit: {snap.ExitCode}  ·  Duration: {snap.DurationSec:F2}s";
        CommandPreviewText.Text = string.IsNullOrWhiteSpace(snap.CommandPreview) ? snap.CommandId : snap.CommandPreview;
        OutputBox.Text = snap.OutputLines.Count > 0
            ? string.Join(Environment.NewLine, snap.OutputLines)
            : (string.IsNullOrWhiteSpace(snap.Summary) ? "" : snap.Summary);
    }

    private void CancelAllButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        int n = _host.Operations.CancelAllRunning();
        _host.NotifyToast(n > 0 ? $"Cancelled {n} running operation(s)" : "No running operations to cancel", "info");
    }

    private void ClearCompletedButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        int n = _host.Operations.ClearCompleted();
        _host.NotifyToast(n > 0 ? $"Cleared {n} completed operation(s)" : "No completed operations to clear", "info");
    }

    private void CancelItemButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_host is null || sender is not Button btn || btn.Tag is not string opId) return;
        _host.Operations.Cancel(opId);
    }

    private async void CopyOutputButton_Click(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null && !string.IsNullOrWhiteSpace(OutputBox.Text))
        {
            await clipboard.SetTextAsync(OutputBox.Text).ConfigureAwait(true);
            _host?.NotifyToast("Copied operation output", "info");
        }
    }
}
