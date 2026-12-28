using System.Windows;
using System.Windows.Controls;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Shared;

public partial class AuditLogView : UserControl
{
    private readonly WorkstationState _state;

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
        var entries = string.IsNullOrEmpty(q) ? _state.AuditEntries : _state.Db.ReadAuditLog(200, q);
        GridAudit.ItemsSource = entries.Select(e => new AuditRowVm(e)).ToList();
        TxtSubtitle.Text = $"{entries.Count} audited entry(ies) · SecretRedactor active · {_state.Db.DbPath}";
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e) => Render();
    private void BtnReload_Click(object sender, RoutedEventArgs e) => _state.ReloadAuditOnly();
}
