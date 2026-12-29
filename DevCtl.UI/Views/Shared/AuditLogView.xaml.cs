using System.Windows;
using System.Windows.Controls;
using DevCtl.Core.Models;
using DevCtl.UI.Controls;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Shared;

public partial class AuditLogView : UserControl
{
    private readonly WorkstationState _state;
    private string _chip = "All";
    private CancellationTokenSource? _searchCts;
    private long _selectionVersion;
    private long _lastRenderedAuditVersion = -1;
    private long? _selectedAuditId;

    public AuditLogView(WorkstationState state)
    {
        _state = state;
        InitializeComponent();
        _state.StateChanged += OnStateChanged;
        Unloaded += (_, _) =>
        {
            _state.StateChanged -= OnStateChanged;
            _searchCts?.Cancel();
            _searchCts?.Dispose();
            _searchCts = null;
        };
        _ = RenderAsync(debounceMs: 0, force: true);
    }

    private void OnStateChanged() => Dispatcher.InvokeAsync(() =>
    {
        // Only re-render when the audit table actually received a new/updated row or pending focus!
        if (_state.AuditVersion == _lastRenderedAuditVersion && _state.ViewState.PendingAuditFocus is null)
            return;
        _ = RenderAsync(debounceMs: 0, force: true);
    });

    private async Task RenderAsync(int debounceMs, bool force = false)
    {
        if (!force && _state.AuditVersion == _lastRenderedAuditVersion && string.IsNullOrWhiteSpace(TxtSearch.Text))
            return;

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchCts = cts;

        try
        {
            if (debounceMs > 0)
                await Task.Delay(debounceMs, cts.Token);

            var q = (TxtSearch.Text ?? "").Trim();
            IReadOnlyList<AuditLogEntry> entries = string.IsNullOrEmpty(q)
                ? _state.AuditEntries
                : await Task.Run(() => _state.Db.ReadAuditLog(200, q), cts.Token);

            if (cts.IsCancellationRequested) return;

            _lastRenderedAuditVersion = _state.AuditVersion;

            IEnumerable<AuditLogEntry> filtered = _chip switch
            {
                "Mutating" => entries.Where(e => e.RiskLevel.Equals("Mutating", StringComparison.OrdinalIgnoreCase)),
                "Destructive" => entries.Where(e => e.RiskLevel.Equals("Destructive", StringComparison.OrdinalIgnoreCase)),
                "Failures" => entries.Where(e => !e.Outcome.Equals("Success", StringComparison.OrdinalIgnoreCase)
                                                 && !e.Outcome.Equals("Succeeded", StringComparison.OrdinalIgnoreCase)),
                _ => entries
            };

            var list = filtered.Select(e => new AuditRowVm(e)).ToList();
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

            if (_selectedAuditId.HasValue)
            {
                var prev = list.FirstOrDefault(r => r.Model.Id == _selectedAuditId.Value);
                if (prev is not null)
                {
                    GridAudit.SelectedItem = prev;
                    return;
                }
            }

            if (list.Count > 0 && GridAudit.SelectedItem is null)
                GridAudit.SelectedIndex = 0;
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer search/filter request.
        }
    }

    private async void GridAudit_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GridAudit.SelectedItem is not AuditRowVm vm) return;
        var m = vm.Model;
        bool sameRow = _selectedAuditId == m.Id && !string.IsNullOrEmpty(TxtDetailOutput.Text) && TxtDetailOutput.Text != "Loading output…";
        _selectedAuditId = m.Id;
        if (sameRow) return;

        long version = Interlocked.Increment(ref _selectionVersion);

        TxtDetailTitle.Text = $"{m.CommandId} on {m.Target}  [{m.Outcome}]  ·  {vm.ExactTime}  ·  {vm.Duration}  ·  exit {m.ExitCode}";
        TxtDetailCmd.Text = $"$ {(string.IsNullOrWhiteSpace(m.ArgsRedacted) ? m.CommandId : m.ArgsRedacted)}";
        TxtDetailOutput.Text = "Loading output…";

        var fullOutput = await Task.Run(() => _state.Db.FindOperationOutputForAudit(m.CommandId, m.Target, m.TimestampUtc));
        if (version != Volatile.Read(ref _selectionVersion)) return;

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
        _ = RenderAsync(debounceMs: 0, force: true);
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e) => _ = RenderAsync(debounceMs: 180, force: true);

    private void BtnReload_Click(object sender, RoutedEventArgs e)
    {
        _state.ReloadAuditOnly();
        _ = RenderAsync(debounceMs: 0, force: true);
    }
}
