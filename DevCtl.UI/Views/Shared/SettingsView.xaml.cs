using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
    private string? _editingClusterId;
    private string _newClusterHex = "#B07CC6";

    public SettingsView(WorkstationState state)
    {
        _state = state;
        InitializeComponent();
        BuildNewClusterSwatches();
        _state.StateChanged += OnStateChanged;
        Unloaded += (_, _) => _state.StateChanged -= OnStateChanged;
        Render();
        _initializing = false;
    }

    private void OnStateChanged() => Dispatcher.Invoke(Render);

    private void SwitchTab(bool showClusters)
    {
        PanelGeneral.Visibility = showClusters ? Visibility.Collapsed : Visibility.Visible;
        PanelClusters.Visibility = showClusters ? Visibility.Visible : Visibility.Collapsed;
        BtnTabGeneral.Style = Application.Current.Resources[showClusters ? "ChipButton" : "ChipButtonActive"] as Style;
        BtnTabClusters.Style = Application.Current.Resources[showClusters ? "ChipButtonActive" : "ChipButton"] as Style;
    }

    private void BtnTabGeneral_Click(object sender, RoutedEventArgs e) => SwitchTab(false);
    private void BtnTabClusters_Click(object sender, RoutedEventArgs e) => SwitchTab(true);

    private void Render()
    {
        var st = _state.StateStore.Load();
        ChkMotion.IsChecked = st.AnimationsEnabled;
        ChkAutoUpdater.IsChecked = st.AutoUpdaterEnabled;
        SldTransitionMs.Value = MotionService.TransitionDurationMs;
        SldTransitionMs.IsEnabled = st.AnimationsEnabled;
        TxtTransitionMs.Text = $"{MotionService.TransitionDurationMs} ms";

        RenderTrustList();

        LstArchived.ItemsSource = st.ArchivedProjects.ToList();
        TxtNoArchived.Visibility = st.ArchivedProjects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // Clusters list
        var active = _state.Projects.Where(p => !p.IsArchived).ToList();
        LstClusters.ItemsSource = _state.Clusters.Select(c =>
        {
            int count = active.Count(p =>
                p.EffectivePrimaryClusterId.Equals(c.Id, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(p.SecondaryClusterId) && p.SecondaryClusterId.Equals(c.Id, StringComparison.OrdinalIgnoreCase)));
            return new ClusterRowVm(c, count, isEditing: string.Equals(_editingClusterId, c.Id, StringComparison.OrdinalIgnoreCase));
        }).ToList();

        LstGswProfiles.ItemsSource = _state.Gsw.Profiles.LoadAll().Select(p => new GswProfileVm(p)).ToList();

        TxtPaths.Text =
            $"Dev Root:     {_state.Config.DevRoot}\n" +
            $"Vaults Root:  {_state.Config.VaultsRoot}\n" +
            $"gsw Accounts: {_state.Gsw.Profiles.ConfigPath}\n" +
            $"DevCtl DB:    {_state.Db.DbPath}\n" +
            $"MLBridge DB:  {_state.Config.MlBridgeDbPath}";
    }

    private void RenderTrustList()
    {
        var q = (TxtTrustSearch.Text ?? "").Trim();
        var items = _state.Projects
            .Where(p => !p.IsArchived)
            .Where(p => string.IsNullOrEmpty(q) || p.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new TrustItemVm(p))
            .ToList();
        LstTrust.ItemsSource = items;
        var trusted = items.Count(i => i.IsTrusted);
        TxtTrustCount.Text = $"{trusted}/{items.Count} trusted";
    }

    private void TxtTrustSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_initializing) return;
        RenderTrustList();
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

    // ==================== CLUSTERS MANAGER ====================

    private void BuildNewClusterSwatches()
    {
        PanelNewClusterSwatches.Children.Clear();
        foreach (var hex in ClusterCatalog.CuratedPalette)
        {
            var btn = new Button
            {
                Width = 18,
                Height = 18,
                Margin = new Thickness(0, 0, 5, 4),
                Padding = new Thickness(0),
                Background = ClusterBrushHelper.Solid(hex),
                BorderBrush = UiRes.Brush("Border.Subtle"),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                ToolTip = hex
            };
            btn.Click += (_, _) =>
            {
                _newClusterHex = hex;
                TxtNewClusterHex.Text = hex;
                DotNewClusterColor.Fill = ClusterBrushHelper.Solid(hex);
            };
            PanelNewClusterSwatches.Children.Add(btn);
        }
    }

    private void BtnToggleAddCluster_Click(object sender, RoutedEventArgs e)
    {
        bool opening = PanelAddCluster.Visibility != Visibility.Visible;
        PanelAddCluster.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        TxtNewClusterErr.Text = "";
        if (opening)
        {
            _newClusterHex = ClusterCatalog.PickUniqueRandomColor(_state.Clusters.Select(c => c.ColorHex));
            TxtNewClusterHex.Text = _newClusterHex;
            DotNewClusterColor.Fill = ClusterBrushHelper.Solid(_newClusterHex);
            TxtNewClusterName.Focus();
        }
    }

    private void TxtNewClusterHex_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (DotNewClusterColor is null) return;
        var hex = (TxtNewClusterHex.Text ?? "").Trim();
        if (ClusterCatalog.IsValidHexColor(hex))
        {
            _newClusterHex = hex.ToUpperInvariant();
            DotNewClusterColor.Fill = ClusterBrushHelper.Solid(_newClusterHex);
        }
    }

    private void BtnAddCluster_Click(object sender, RoutedEventArgs e)
    {
        var name = (TxtNewClusterName.Text ?? "").Trim();
        var subdir = (TxtNewClusterSubdir.Text ?? "").Trim();
        var hex = (TxtNewClusterHex.Text ?? "").Trim();
        if (!ClusterCatalog.IsValidHexColor(hex))
            hex = _newClusterHex;

        var (ok, msg, _) = _state.Db.UpsertCluster(name, hex, string.IsNullOrWhiteSpace(subdir) ? null : subdir);
        if (!ok)
        {
            TxtNewClusterErr.Text = msg;
            return;
        }

        TxtNewClusterName.Text = "";
        TxtNewClusterSubdir.Text = "";
        TxtNewClusterErr.Text = "";
        PanelAddCluster.Visibility = Visibility.Collapsed;
        _state.ReloadClusters();
        _state.NotifyToast(msg, ToastKind.Success, 2200);
    }

    private void BtnEditClusterColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ClusterRowVm vm }) return;
        _editingClusterId = string.Equals(_editingClusterId, vm.Model.Id, StringComparison.OrdinalIgnoreCase)
            ? null
            : vm.Model.Id;
        Render();
    }

    private void BtnPickExistingColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SwatchItem sw })
            sw.Owner.PendingHex = sw.Hex;
    }

    private void BtnSaveClusterColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ClusterRowVm vm }) return;
        var hex = (vm.PendingHex ?? "").Trim();
        if (!ClusterCatalog.IsValidHexColor(hex))
        {
            _state.NotifyToast("Enter a valid #RRGGBB hex color.", ToastKind.Warning, 2200);
            return;
        }

        var (ok, msg, _) = _state.Db.UpsertCluster(vm.Model.Name, hex, vm.Model.DefaultSubdir, existingId: vm.Model.Id);
        if (!ok)
        {
            _state.NotifyToast(msg, ToastKind.Danger, 2400);
            return;
        }
        _editingClusterId = null;
        _state.ReloadClusters();
        _state.NotifyToast(msg, ToastKind.Success, 2000);
    }

    private void BtnDeleteCluster_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ClusterRowVm vm }) return;
        var (ok, msg) = _state.Db.DeleteCluster(vm.Model.Id);
        if (ok)
        {
            if (_editingClusterId == vm.Model.Id) _editingClusterId = null;
            _state.ReloadClusters();
        }
        _state.NotifyToast(msg, ok ? ToastKind.Warning : ToastKind.Danger, 2400);
    }

    // ==================== GSW ACCOUNTS ====================

    private async void BtnPinAllGsw_Click(object sender, RoutedEventArgs e)
    {
        BtnPinAllGsw.IsEnabled = false;
        BtnPinAllGsw.Content = "Pinning…";
        try
        {
            var (pinned, already, details) = await _state.Gsw.PinAllUnpinnedReposAsync(_state.Projects);
            await _state.RefreshAllAsync(silent: true);

            BoxPinSummary.Visibility = Visibility.Visible;
            var summary = pinned > 0
                ? $"Pinned {pinned} repo(s) ({already} already pinned).\n" + string.Join("\n", details.Take(8))
                : $"All {already} GitHub HTTPS repo(s) are already pinned.";
            TxtPinSummary.Text = summary;
            _state.NotifyToast(pinned > 0 ? $"Pinned {pinned} unpinned repo(s)" : "All repos already pinned", ToastKind.Success, 2600);
        }
        catch (Exception ex)
        {
            _state.NotifyToast(ex.Message, ToastKind.Danger, 3000);
        }
        finally
        {
            BtnPinAllGsw.IsEnabled = true;
            BtnPinAllGsw.Content = "Pin All Unpinned Repos";
        }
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

    // ==================== MOTION & PREFERENCES ====================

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

    // ==================== VIEW MODELS ====================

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

    public sealed class SwatchItem
    {
        public string Hex { get; }
        public Brush ColorBrush { get; }
        public ClusterRowVm Owner { get; }

        public SwatchItem(string hex, ClusterRowVm owner)
        {
            Hex = hex;
            ColorBrush = ClusterBrushHelper.Solid(hex);
            Owner = owner;
        }
    }

    public sealed class ClusterRowVm : INotifyPropertyChanged
    {
        private string _pendingHex;

        public ProjectClusterDefinition Model { get; }
        public string Name => Model.Name;
        public string SubLine => $"{Model.ColorHex}  ·  dev\\{Model.DefaultSubdir}" + (Model.IsBuiltIn ? "  ·  built-in" : "");
        public string RepoCountLabel { get; }
        public Brush ColorBrush { get; }
        public Visibility DeleteVis => Model.IsBuiltIn ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ColorEditorVis { get; }
        public IReadOnlyList<SwatchItem> PaletteSwatches { get; }

        public string PendingHex
        {
            get => _pendingHex;
            set
            {
                if (_pendingHex == value) return;
                _pendingHex = value;
                OnPropertyChanged();
            }
        }

        public ClusterRowVm(ProjectClusterDefinition model, int repoCount, bool isEditing)
        {
            Model = model;
            _pendingHex = model.ColorHex;
            RepoCountLabel = repoCount == 1 ? "1 repo" : $"{repoCount} repos";
            ColorBrush = ClusterBrushHelper.Solid(model.ColorHex);
            ColorEditorVis = isEditing ? Visibility.Visible : Visibility.Collapsed;
            PaletteSwatches = ClusterCatalog.CuratedPalette.Select(h => new SwatchItem(h, this)).ToList();
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? prop = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }
}
