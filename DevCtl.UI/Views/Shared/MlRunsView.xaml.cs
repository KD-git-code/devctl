using System.Windows;
using System.Windows.Controls;
using DevCtl.Infrastructure;
using DevCtl.UI.Controls;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Shared;

public partial class MlRunsView : UserControl
{
    private readonly WorkstationState _state;

    public MlRunsView(WorkstationState state)
    {
        _state = state;
        InitializeComponent();
        _state.StateChanged += OnStateChanged;
        Unloaded += (_, _) => _state.StateChanged -= OnStateChanged;
        Render();
    }

    public void FocusSearch() => TxtSearch.Focus();

    private void OnStateChanged() => Dispatcher.Invoke(Render);

    private void Render()
    {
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

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e) => Render();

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
