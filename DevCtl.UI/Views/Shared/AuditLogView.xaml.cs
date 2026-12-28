using System.Windows;
using System.Windows.Controls;
using DevCtl.UI.Controls;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Shared;

public partial class AuditLogView : UserControl
{
    private readonly WorkstationState _state;
    private string _chip = "All";

    public AuditLogView(WorkstationState state)
    {
        _state = state;
        InitializeComponent();
        _state.StateChanged += OnStateChanged;
        Unloaded += (_, _) => _state.StateChanged -= OnStateChanged;
        Render();
    }

    private void OnStateChanged() => Dispatcher.Invoke(Render);

    private void Render()
    {
        var q = (TxtSearch.Text ?? "").Trim();
        IEnumerable<DevCtl.Core.Models.AuditLogEntry> entries = string.IsNullOrEmpty(q)
            ? _state.AuditEntries
            : _state.Db.ReadAuditLog(200, q);

        entries = _chip switch
        {
            "Mutating" => entries.Where(e => e.RiskLevel.Equals("Mutating", StringComparison.OrdinalIgnoreCase)),
            "Destructive" => entries.Where(e => e.RiskLevel.Equals("Destructive", StringComparison.OrdinalIgnoreCase)),
            "Failures" => entries.Where(e => !e.Outcome.Equals("Success", StringComparison.OrdinalIgnoreCase)
                                             && !e.Outcome.Equals("Succeeded", StringComparison.OrdinalIgnoreCase)),
            _ => entries
        };

        var list = entries.Select(e => new AuditRowVm(e)).ToList();
        GridAudit.ItemsSource = list;
        TxtSubtitle.Text = $"{list.Count} audited entry(ies) · SecretRedactor active · {_state.Db.DbPath}";

        if (_state.ViewState.PendingAuditFocus is { } focus)
        {
            _state.ViewState.PendingAuditFocus = null;
            var match = list.FirstOrDefault(r =>
                r.CommandId.Equals(focus.CommandId, StringComparison.OrdinalIgnoreCase) &&
                r.Target.Equals(focus.Target, StringComparison.OrdinalIgnoreCase) &&
                Math.Abs((r.Model.TimestampUtc - focus.TimestampUtc).TotalSeconds) <= 2);
            if (match is not null)
            {
                GridAudit.SelectedItem = match;
                GridAudit.ScrollIntoView(match);
                return;
            }
        }

        if (list.Count > 0 && GridAudit.SelectedItem is null)
            GridAudit.SelectedIndex = 0;
    }

    private void GridAudit_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GridAudit.SelectedItem is not AuditRowVm vm) return;
        var m = vm.Model;
        TxtDetailTitle.Text = $"{m.CommandId} on {m.Target}  [{m.Outcome}]  ·  {vm.ExactTime}  ·  {vm.Duration}  ·  exit {m.ExitCode}";
        TxtDetailCmd.Text = $"$ {(string.IsNullOrWhiteSpace(m.ArgsRedacted) ? m.CommandId : m.ArgsRedacted)}";

        var fullOutput = _state.Db.FindOperationOutputForAudit(m.CommandId, m.Target, m.TimestampUtc);
        TxtDetailOutput.Text = !string.IsNullOrWhiteSpace(fullOutput)
            ? fullOutput
            : (string.IsNullOrWhiteSpace(m.SummaryRedacted)
                ? "(no extended console output captured for this event)"
                : $"Summary: {m.SummaryRedacted}\n(Recorded prior to persistent operations_history or lightweight non-streaming event.)");
    }

    private void BtnCopyDetail_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(TxtDetailOutput.Text))
        {
            Clipboard.SetText($"{TxtDetailTitle.Text}\n{TxtDetailCmd.Text}\n\n{TxtDetailOutput.Text}");
            _state.NotifyToast("Copied redacted audit entry & output.", ToastKind.Success, 1800);
        }
    }

    private void Chip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        _chip = tag;
        foreach (var b in new[] { ChipAll, ChipMutating, ChipDestructive, ChipFailures })
            b.Style = Application.Current.Resources[(string)b.Tag == tag ? "ChipButtonActive" : "ChipButton"] as Style;
        Render();
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e) => Render();
    private void BtnReload_Click(object sender, RoutedEventArgs e) => _state.ReloadAuditOnly();
}
