using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.UI.Controls;
using DevCtl.UI.Motion;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Shared;

public partial class SettingsView : UserControl
{
    private readonly WorkstationState _state;

    public SettingsView(WorkstationState state)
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
        var st = _state.StateStore.Load();
        ChkMotion.IsChecked = st.AnimationsEnabled;

        LstTrust.ItemsSource = _state.Projects
            .Where(p => !p.IsArchived)
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new TrustItemVm(p))
            .ToList();

        LstArchived.ItemsSource = st.ArchivedProjects.ToList();
        TxtNoArchived.Visibility = st.ArchivedProjects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        TxtPaths.Text =
            $"Dev Root:     {_state.Config.DevRoot}\n" +
            $"Vaults Root:  {_state.Config.VaultsRoot}\n" +
            $"DevCtl DB:    {_state.Db.DbPath}\n" +
            $"MLBridge DB:  {_state.Config.MlBridgeDbPath}";
    }

    private void BtnToggleTrust_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrustItemVm vm })
        {
            var next = vm.Model.TrustState == ProjectTrustState.Trusted ? ProjectTrustState.Untrusted : ProjectTrustState.Trusted;
            _state.SetTrust(vm.Model, next);
        }
    }

    private void BtnRestore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name })
            _state.RestoreArchivedByName(name);
    }

    private void ChkMotion_Click(object sender, RoutedEventArgs e)
    {
        var enabled = ChkMotion.IsChecked == true;
        MotionService.Enabled = enabled;
        _state.StateStore.SetAnimations(enabled);
        _state.NotifyToast(enabled ? "Transitions enabled" : "Reduced motion enabled", ToastKind.Info, 1800);
    }

    public sealed class TrustItemVm
    {
        public ProjectInfo Model { get; }
        public string Name => Model.Name;
        public bool IsTrusted => Model.TrustState == ProjectTrustState.Trusted;
        public string TrustLabel => IsTrusted ? "TRUSTED" : "UNTRUSTED";
        public string ToggleLabel => IsTrusted ? "Revoke" : "Trust";
        public Brush TrustBg => IsTrusted ? UiRes.Brush("Semantic.SuccessSoft") : UiRes.Brush("Surface.Raised");
        public Brush TrustFg => IsTrusted ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Text.Muted");
        public TrustItemVm(ProjectInfo model) => Model = model;
    }
}
