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

    private bool _initializing = true;

    public SettingsView(WorkstationState state)
    {
        _state = state;
        InitializeComponent();
        _state.StateChanged += OnStateChanged;
        Unloaded += (_, _) => _state.StateChanged -= OnStateChanged;
        Render();
        _initializing = false;
    }

    private void OnStateChanged() => Dispatcher.Invoke(Render);

    private void Render()
    {
        var st = _state.StateStore.Load();
        ChkMotion.IsChecked = st.AnimationsEnabled;
        ChkAutoUpdater.IsChecked = st.AutoUpdaterEnabled;
        SldTransitionMs.Value = MotionService.TransitionDurationMs;
        SldTransitionMs.IsEnabled = st.AnimationsEnabled;
        TxtTransitionMs.Text = $"{MotionService.TransitionDurationMs} ms";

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
        SldTransitionMs.IsEnabled = enabled;
        _state.StateStore.SetAnimations(enabled);
        _state.NotifyToast(enabled ? "Transitions enabled" : "Reduced motion enabled", ToastKind.Info, 1800);
    }

    private void ChkAutoUpdater_Click(object sender, RoutedEventArgs e)
    {
        var enabled = ChkAutoUpdater.IsChecked == true;
        _state.AutoUpdater.SetEnabled(enabled);
        _state.StateStore.SetAutoUpdater(enabled);
        _state.NotifyToast(enabled ? "Dynamic Auto-Updater enabled" : "Dynamic Auto-Updater paused", ToastKind.Info, 2000);
    }

    private void SldTransitionMs_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing || TxtTransitionMs is null) return;
        int ms = MotionService.ClampDuration((int)Math.Round(e.NewValue));
        MotionService.TransitionDurationMs = ms;
        TxtTransitionMs.Text = $"{ms} ms";
        _state.Db.SetPreference("transition_duration_ms", ms.ToString());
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
