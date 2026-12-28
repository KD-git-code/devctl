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

        LstGswProfiles.ItemsSource = _state.Gsw.Profiles.LoadAll().Select(p => new GswProfileVm(p)).ToList();

        TxtPaths.Text =
            $"Dev Root:     {_state.Config.DevRoot}\n" +
            $"Vaults Root:  {_state.Config.VaultsRoot}\n" +
            $"gsw Accounts: {_state.Gsw.Profiles.ConfigPath}\n" +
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

    private void BtnToggleAddGsw_Click(object sender, RoutedEventArgs e)
    {
        PanelAddGsw.Visibility = PanelAddGsw.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        TxtGswErr.Text = "";
        if (PanelAddGsw.Visibility == Visibility.Visible) TxtGswId.Focus();
    }

    private void BtnSaveGsw_Click(object sender, RoutedEventArgs e)
    {
        var id = (TxtGswId.Text ?? "").Trim().ToLowerInvariant();
        var name = (TxtGswName.Text ?? "").Trim();
        var email = (TxtGswEmail.Text ?? "").Trim();
        var gh = (TxtGswGh.Text ?? "").Trim();

        var profile = new GswProfile(
            Id: id,
            Label: string.IsNullOrEmpty(id) ? "" : char.ToUpperInvariant(id[0]) + id[1..],
            UserName: name,
            UserEmail: email,
            GhAccount: gh,
            Aliases: new[] { id },
            AutoMatchOwners: new[] { gh },
            AutoMatchPathFragments: Array.Empty<string>(),
            IsBuiltIn: false);

        var (ok, msg) = _state.Gsw.Profiles.Upsert(profile);
        if (!ok)
        {
            TxtGswErr.Text = msg;
            return;
        }

        TxtGswId.Text = "";
        TxtGswName.Text = "";
        TxtGswEmail.Text = "";
        TxtGswGh.Text = "";
        TxtGswErr.Text = "";
        PanelAddGsw.Visibility = Visibility.Collapsed;
        Render();
        _state.NotifyToast(msg, ToastKind.Success, 2600);
    }

    private void BtnRemoveGsw_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: GswProfileVm vm }) return;
        var (ok, msg) = _state.Gsw.Profiles.Remove(vm.Id);
        Render();
        _state.NotifyToast(msg, ok ? ToastKind.Warning : ToastKind.Danger, 2400);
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

    public sealed class GswProfileVm
    {
        public GswProfile Model { get; }
        public string Id => Model.Id;
        public string HeaderLine => $"{Model.UserName}  ·  gh:{Model.GhAccount}";
        public string SubLine => Model.UserEmail + (Model.Aliases.Count > 1 ? $"  ·  aliases: {string.Join(", ", Model.Aliases)}" : "");
        public Visibility RemoveVis => Model.IsBuiltIn ? Visibility.Collapsed : Visibility.Visible;
        public GswProfileVm(GswProfile m) => Model = m;
    }
}
