using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Forge;

public partial class RepositoriesView : UserControl
{
    private readonly WorkstationState _state;
    private string _filter = "ALL";
    private string _sort = "smart";
    private bool _ready;

    public RepositoriesView(WorkstationState state)
    {
        _state = state;
        InitializeComponent();

        // Restore persisted filter, sort, and search query from ViewState
        _filter = _state.ViewState.ReposFilter;
        _sort = _state.ViewState.ReposSort;
        TxtSearch.Text = _state.ViewState.ReposSearch;

        BuildChips();

        foreach (var item in CmbSort.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, _sort, StringComparison.OrdinalIgnoreCase))
            {
                CmbSort.SelectedItem = item;
                break;
            }
        }

        _ready = true;
        _state.StateChanged += OnStateChanged;
        Unloaded += (_, _) => _state.StateChanged -= OnStateChanged;
        Render();
    }

    public void FocusSearch() => TxtSearch.Focus();

    private void OnStateChanged() => Dispatcher.Invoke(() =>
    {
        BuildChips();
        Render();
    });

    private void BuildChips()
    {
        PanelChips.Children.Clear();

        void AddStaticChip(string label, string tag)
        {
            var btn = new Button
            {
                Content = label,
                Tag = tag,
                Margin = new Thickness(0, 0, 6, 6),
                Style = Application.Current.Resources[string.Equals(tag, _filter, StringComparison.OrdinalIgnoreCase) ? "ChipButtonActive" : "ChipButton"] as Style
            };
            btn.Click += Chip_Click;
            PanelChips.Children.Add(btn);
        }

        void AddClusterChip(ProjectClusterDefinition cluster)
        {
            var tag = "CLUSTER:" + cluster.Id;
            var stack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = ClusterBrushHelper.Solid(cluster.ColorHex),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            stack.Children.Add(new TextBlock { Text = cluster.Name, VerticalAlignment = VerticalAlignment.Center });

            var btn = new Button
            {
                Content = stack,
                Tag = tag,
                Margin = new Thickness(0, 0, 6, 6),
                Style = Application.Current.Resources[string.Equals(tag, _filter, StringComparison.OrdinalIgnoreCase) ? "ChipButtonActive" : "ChipButton"] as Style
            };
            btn.Click += Chip_Click;
            PanelChips.Children.Add(btn);
        }

        AddStaticChip("All Active", "ALL");
        AddStaticChip("★ Pinned", "PINNED");
        foreach (var cluster in _state.Clusters)
            AddClusterChip(cluster);
        AddStaticChip("Academic", "ACADEMIC_CAT");
        AddStaticChip("Dirty", "DIRTY");
        AddStaticChip("Trusted", "TRUSTED");
        AddStaticChip("Archived", "ARCHIVED");
    }

    private void Render()
    {
        if (!_ready || GridRepos is null) return;
        var q = (TxtSearch.Text ?? "").Trim();

        IEnumerable<ProjectInfo> query = _state.Projects;
        if (_filter.StartsWith("CLUSTER:", StringComparison.OrdinalIgnoreCase))
        {
            var clusterId = _filter["CLUSTER:".Length..];
            query = query.Where(p => !p.IsArchived &&
                (p.EffectivePrimaryClusterId.Equals(clusterId, StringComparison.OrdinalIgnoreCase) ||
                 (!string.IsNullOrWhiteSpace(p.SecondaryClusterId) && p.SecondaryClusterId.Equals(clusterId, StringComparison.OrdinalIgnoreCase))));
        }
        else
        {
            query = _filter switch
            {
                "ARCHIVED" => query.Where(p => p.IsArchived),
                "PINNED" => query.Where(p => !p.IsArchived && p.IsPinned),
                "SYSTEMS_CAT" => query.Where(p => !p.IsArchived && p.Category.Equals("Systems", StringComparison.OrdinalIgnoreCase)),
                "ACADEMIC_CAT" => query.Where(p => !p.IsArchived && p.Category.Equals("Academic", StringComparison.OrdinalIgnoreCase)),
                "DIRTY" => query.Where(p => !p.IsArchived && p.Git.DirtyCount > 0),
                "TRUSTED" => query.Where(p => !p.IsArchived && p.TrustState == ProjectTrustState.Trusted),
                "ALL" => query.Where(p => !p.IsArchived),
                _ => query.Where(p => !p.IsArchived &&
                    (p.Stack.ToString().Equals(_filter, StringComparison.OrdinalIgnoreCase) ||
                     p.EffectivePrimaryClusterId.Equals(_filter, StringComparison.OrdinalIgnoreCase)))
            };
        }

        if (!string.IsNullOrEmpty(q))
        {
            query = query.Where(p =>
                p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.FullPath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Note.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        query = _sort switch
        {
            "name" => query.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            "dirty" => query.OrderByDescending(p => p.Git.DirtyCount).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            "chats" => query.OrderByDescending(p => p.ConversationCount).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            _ => query
        };

        var rows = query.Select(p => new ProjectRowVm(p, _state.Config.DevRoot, _state.Clusters)).ToList();
        GridRepos.ItemsSource = rows;
        TxtSubtitle.Text = $"{rows.Count} repository(ies) shown · Double-click any row or click Open → to enter its Vector workspace.";
    }

    private void Chip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button clicked || clicked.Tag is not string tag) return;
        _filter = tag;
        _state.ViewState.ReposFilter = tag;
        foreach (var b in PanelChips.Children.OfType<Button>())
            b.Style = Application.Current.Resources[b == clicked ? "ChipButtonActive" : "ChipButton"] as Style;
        Render();
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        _state.ViewState.ReposSearch = TxtSearch.Text ?? "";
        Render();
    }

    private void CmbSort_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        if (CmbSort.SelectedItem is ComboBoxItem { Tag: string s })
        {
            _sort = s;
            _state.ViewState.ReposSort = s;
            Render();
        }
    }

    private void BtnPin_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: ProjectRowVm vm })
            _state.TogglePin(vm.Model);
    }

    private void BtnOpen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ProjectRowVm vm })
            _state.RequestOpenProject(vm.Model);
    }

    private void BtnCloneRepo_Click(object sender, RoutedEventArgs e)
        => _state.RequestOpenCloneWizard(_filter == "ACADEMIC_CAT" ? "academic" : null);

    private void GridRepos_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GridRepos.SelectedItem is ProjectRowVm vm)
            _state.RequestOpenProject(vm.Model);
    }
}
