using System.Windows;
using System.Windows.Controls;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.UI.Controls;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Shared;

public partial class OperationsCenterView : UserControl
{
    private readonly WorkstationState _state;
    private string _filter = "All";
    private string? _selectedOpId;
    private ProjectInfo? _ruffReactionProject;

    public OperationsCenterView(WorkstationState state)
    {
        _state = state;
        InitializeComponent();
        _state.Operations.OperationsChanged += OnOperationsChanged;
        _state.Operations.OperationOutputLine += OnOperationOutputLine;
        Unloaded += (_, _) =>
        {
            _state.Operations.OperationsChanged -= OnOperationsChanged;
            _state.Operations.OperationOutputLine -= OnOperationOutputLine;
        };
        Render();
    }

    private void OnOperationsChanged() => Dispatcher.Invoke(Render);

    private void OnOperationOutputLine(string opId, string line)
    {
        if (opId != _selectedOpId) return;
        Dispatcher.InvokeAsync(() =>
        {
            TxtOutput.AppendText((TxtOutput.Text.Length > 0 ? "\n" : "") + line);
            OutputScroll.ScrollToEnd();
        });
    }

    private void Render()
    {
        var all = _state.Operations.GetOperations();
        var running = all.Count(o => o.IsActive);
        TxtSubtitle.Text = $"{running} running · {all.Count} tracked in session · SecretRedactor active · Logged to devctl.db";
        BtnCancelAll.IsEnabled = running > 0;

        var filtered = _filter switch
        {
            "Running" => all.Where(o => o.IsActive).ToList(),
            "Succeeded" => all.Where(o => o.State == OperationState.Succeeded).ToList(),
            "Failed" => all.Where(o => o.State == OperationState.Failed).ToList(),
            "Cancelled" => all.Where(o => o.State is OperationState.Cancelled or OperationState.Blocked).ToList(),
            _ => all.ToList()
        };

        var rows = filtered.Select(o => new OperationRowVm(o)).ToList();
        LstOps.ItemsSource = rows;
        EmptyState.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_selectedOpId is null && rows.Count > 0)
            _selectedOpId = rows[0].Id;

        var selectedRow = rows.FirstOrDefault(r => r.Id == _selectedOpId);
        if (selectedRow is not null)
        {
            LstOps.SelectedItem = selectedRow;
            RenderSelected(selectedRow.Model);
        }
        else if (rows.Count > 0)
        {
            _selectedOpId = rows[0].Id;
            LstOps.SelectedItem = rows[0];
            RenderSelected(rows[0].Model);
        }
        else
        {
            TxtSelectedTitle.Text = "No operation selected";
            TxtSelectedMeta.Text = "Run a tracked command to view real-time redacted output.";
            TxtSelectedCmd.Text = "$ —";
            TxtOutput.Text = "";
            BtnCancelSelected.Visibility = Visibility.Collapsed;
            BtnRuffFixOp.Visibility = Visibility.Collapsed;
            _ruffReactionProject = null;
        }
    }

    private void RenderSelected(OperationSnapshot op)
    {
        TxtSelectedTitle.Text = $"{op.DisplayName}  [{op.State.ToString().ToUpperInvariant()}]";
        TxtSelectedMeta.Text = $"Target: {op.Target}  ·  Risk: {op.RiskLevel}  ·  Duration: {op.DurationSec:F2}s  ·  Exit: {op.ExitCode}";
        TxtSelectedCmd.Text = $"$ {op.CommandPreview}";
        TxtOutput.Text = op.OutputLines.Count > 0
            ? string.Join("\n", op.OutputLines)
            : (string.IsNullOrWhiteSpace(op.Summary) ? "(awaiting output…)" : op.Summary);
        BtnCancelSelected.Visibility = op.IsActive ? Visibility.Visible : Visibility.Collapsed;

        // Reactive safe `ruff --fix` button whenever a failed op contains safe-fixable Ruff output
        _ruffReactionProject = null;
        if (!op.IsActive && op.State == OperationState.Failed && !op.CommandId.Equals("project.ruff-fix", StringComparison.OrdinalIgnoreCase))
        {
            var ruff = RuffDiagnosticsHelper.AnalyzeLines(op.OutputLines);
            if (ruff.CanSafeAutoFix)
            {
                var proj = _state.Projects.FirstOrDefault(p => p.Name.Equals(op.Target, StringComparison.OrdinalIgnoreCase));
                if (proj is not null)
                {
                    _ruffReactionProject = proj;
                    BtnRuffFixOp.Content = $"⚡ Fix Safe Ruff ({ruff.SafeFixableCount})";
                }
            }
        }
        BtnRuffFixOp.Visibility = _ruffReactionProject is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LstOps_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstOps.SelectedItem is OperationRowVm vm)
        {
            _selectedOpId = vm.Id;
            var latest = _state.Operations.GetOperation(vm.Id) ?? vm.Model;
            RenderSelected(latest);
        }
    }

    private void Chip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        _filter = tag;
        foreach (var b in new[] { ChipAll, ChipRunning, ChipSucceeded, ChipFailed, ChipCancelled })
            b.Style = Application.Current.Resources[(string)b.Tag == tag ? "ChipButtonActive" : "ChipButton"] as Style;
        Render();
    }

    private void BtnCancelOne_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: OperationRowVm vm })
        {
            _state.Operations.Cancel(vm.Id);
            _state.NotifyToast($"Cancellation requested for {vm.DisplayName}", ToastKind.Warning, 2000);
        }
    }

    private void BtnCancelSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedOpId is not null)
            _state.Operations.Cancel(_selectedOpId);
    }

    private async void BtnRuffFixOp_Click(object sender, RoutedEventArgs e)
    {
        if (_ruffReactionProject is null) return;
        var (op, _) = await _state.ExecuteCommandAsync("project.ruff-fix", targetProject: _ruffReactionProject, revealDrawerOnTracked: false);
        if (op is not null)
        {
            _selectedOpId = op.Id;
            Render();
        }
    }

    private async void BtnMorningSync_Click(object sender, RoutedEventArgs e)
        => await _state.ExecuteCommandAsync("git.fetch-all", revealDrawerOnTracked: false);

    private async void BtnCancelAll_Click(object sender, RoutedEventArgs e)
        => await _state.ExecuteCommandAsync("ops.cancel-all");

    private async void BtnClear_Click(object sender, RoutedEventArgs e)
        => await _state.ExecuteCommandAsync("ops.clear-finished");

    private void BtnCopyLog_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(TxtOutput.Text))
        {
            Clipboard.SetText(TxtOutput.Text);
            _state.NotifyToast("Copied redacted operation output to clipboard.", ToastKind.Success, 1800);
        }
    }
}
