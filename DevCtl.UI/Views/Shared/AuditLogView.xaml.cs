using System.Windows;
using System.Windows.Controls;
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
