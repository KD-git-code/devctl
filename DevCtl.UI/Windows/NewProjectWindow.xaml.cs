using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Persistence;
using DevCtl.UI.Motion;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Windows;

public partial class NewProjectWindow : Window
{
    private readonly string _devRoot;
    private readonly DevCtlDb? _db;
    private readonly WorkstationState? _state;
    private readonly GswProfileStore _profileStore = new();
    private string _pendingClusterHex = "#B07CC6";
    public string? CreatedPath { get; private set; }
    public string? CreatedName { get; private set; }

    public NewProjectWindow(string devRoot, DevCtlDb? db = null, WorkstationState? state = null)
    {
        _devRoot = devRoot;
        _db = db ?? state?.Db;
        _state = state;
        InitializeComponent();
        DialogCard.Opacity = 0;

        LoadClusterCombo(selectId: "python-ml");
        BuildColorSwatches();

        CmbScope.Items.Clear();
        foreach (var prof in _profileStore.LoadAll())
        {
            CmbScope.Items.Add(new ComboBoxItem
            {
                Content = prof.DisplaySummary,
                Tag = prof.Id,
                IsSelected = prof.Id.Equals("personal", StringComparison.OrdinalIgnoreCase)
            });
        }
        if (CmbScope.SelectedIndex < 0 && CmbScope.Items.Count > 0)
            CmbScope.SelectedIndex = 0;

        Loaded += async (_, _) =>
        {
            UpdatePreview();
            await MotionService.PopInAsync(DialogCard);
            TxtName.Focus();
        };
    }

    private IReadOnlyList<ProjectClusterDefinition> GetClusters()
        => _state?.Clusters ?? _db?.GetClusters() ?? ClusterCatalog.BuiltInDefaults();

    private void LoadClusterCombo(string? selectId = null)
    {
        var items = GetClusters().Select(c => new ClusterOptionVm(c)).ToList();
        CmbStack.ItemsSource = items;
        var chosen = !string.IsNullOrWhiteSpace(selectId)
            ? items.FirstOrDefault(i => i.Model.Id.Equals(selectId, StringComparison.OrdinalIgnoreCase))
            : null;
        CmbStack.SelectedItem = chosen ?? items.FirstOrDefault();
    }

    private void BuildColorSwatches()
    {
        PanelClusterSwatches.Children.Clear();
        foreach (var hex in ClusterCatalog.CuratedPalette)
        {
            var swatchBtn = new Button
            {
                Width = 18,
                Height = 18,
                Margin = new Thickness(0, 0, 5, 4),
                Padding = new Thickness(0),
                Background = ClusterBrushHelper.Solid(hex),
                BorderBrush = UiRes.Brush("Border.Subtle"),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                Tag = hex,
                ToolTip = hex
            };
            swatchBtn.Click += (_, _) =>
            {
                _pendingClusterHex = hex;
                TxtClusterHex.Text = hex;
                DotClusterColor.Fill = ClusterBrushHelper.Solid(hex);
            };
            PanelClusterSwatches.Children.Add(swatchBtn);
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private ProjectClusterDefinition? SelectedCluster => (CmbStack.SelectedItem as ClusterOptionVm)?.Model;
    private string SelectedStack => SelectedCluster?.Id ?? "python-ml";
    private string SelectedScope => (CmbScope.SelectedItem as ComboBoxItem)?.Tag as string ?? "personal";

    private void UpdatePreview()
    {
        if (TxtPreviewPath is null) return;
        var name = string.IsNullOrWhiteSpace(TxtName.Text) ? "<project-name>" : TxtName.Text.Trim();
        if (SelectedScope.Equals("academic", StringComparison.OrdinalIgnoreCase))
        {
            TxtPreviewPath.Text = ProjectScaffolder.ResolveTargetDirectory(_devRoot, name, SelectedStack, SelectedScope);
        }
        else if (SelectedCluster is { } cl && !string.IsNullOrWhiteSpace(cl.DefaultSubdir))
        {
            TxtPreviewPath.Text = Path.Combine(_devRoot, cl.DefaultSubdir, name);
        }
        else
        {
            TxtPreviewPath.Text = ProjectScaffolder.ResolveTargetDirectory(_devRoot, name, SelectedStack, SelectedScope);
        }
    }

    private void AnyInput_Changed(object sender, RoutedEventArgs e)
    {
        if (TxtError is null || TxtPreviewPath is null) return;
        TxtError.Text = "";
        UpdatePreview();
    }

    private void BtnToggleNewCluster_Click(object sender, RoutedEventArgs e)
    {
        bool opening = PanelNewCluster.Visibility != Visibility.Visible;
        PanelNewCluster.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        TxtClusterErr.Text = "";
        if (opening)
        {
            _pendingClusterHex = ClusterCatalog.PickUniqueRandomColor(GetClusters().Select(c => c.ColorHex));
            TxtClusterHex.Text = _pendingClusterHex;
            DotClusterColor.Fill = ClusterBrushHelper.Solid(_pendingClusterHex);
            TxtClusterName.Focus();
        }
    }

    private void TxtClusterHex_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (DotClusterColor is null) return;
        var hex = (TxtClusterHex.Text ?? "").Trim();
        if (ClusterCatalog.IsValidHexColor(hex))
        {
            _pendingClusterHex = hex.ToUpperInvariant();
            DotClusterColor.Fill = ClusterBrushHelper.Solid(_pendingClusterHex);
        }
    }

    private void BtnCreateCluster_Click(object sender, RoutedEventArgs e)
    {
        if (_db is null)
        {
            TxtClusterErr.Text = "Cluster database unavailable.";
            return;
        }
        var name = (TxtClusterName.Text ?? "").Trim();
        var subdir = (TxtClusterSubdir.Text ?? "").Trim();
        var hex = (TxtClusterHex.Text ?? "").Trim();
        if (!ClusterCatalog.IsValidHexColor(hex))
            hex = _pendingClusterHex;

        var (ok, msg, saved) = _db.UpsertCluster(name, hex, string.IsNullOrWhiteSpace(subdir) ? null : subdir);
        if (!ok || saved is null)
        {
            TxtClusterErr.Text = msg;
            return;
        }

        _state?.ReloadClusters();
        LoadClusterCombo(selectId: saved.Id);
        TxtClusterName.Text = "";
        TxtClusterSubdir.Text = "";
        TxtClusterErr.Text = "";
        PanelNewCluster.Visibility = Visibility.Collapsed;
        UpdatePreview();
    }

    private async void BtnCreate_Click(object sender, RoutedEventArgs e)
    {
        var name = TxtName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            TxtError.Text = "Please enter a project name.";
            TxtName.Focus();
            return;
        }
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            TxtError.Text = "Project name contains invalid path characters.";
            return;
        }

        BtnCreate.IsEnabled = false;
        BtnCreate.Content = "Scaffolding…";
        try
        {
            var selectedCluster = SelectedCluster;
            var scaffolder = new ProjectScaffolder();
            var (ok, path, msg) = await scaffolder.CreateProjectAsync(_devRoot, name, SelectedStack, SelectedScope, auditDb: _db);
            if (!ok)
            {
                TxtError.Text = msg;
                BtnCreate.IsEnabled = true;
                BtnCreate.Content = "Create Project";
                return;
            }

            // Persist chosen PrimaryClusterId cleanly to project_meta
            if (selectedCluster is not null && _db is not null)
                _db.SetProjectClusters(name, path, selectedCluster.Id, null);

            CreatedPath = path;
            CreatedName = name;
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            TxtError.Text = ex.Message;
            BtnCreate.IsEnabled = true;
            BtnCreate.Content = "Create Project";
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
        }
        else if (e.Key == Key.Enter && BtnCreate.IsEnabled && !TxtClusterName.IsFocused && !TxtClusterSubdir.IsFocused && !TxtClusterHex.IsFocused)
        {
            BtnCreate_Click(sender, e);
        }
    }

    public sealed class ClusterOptionVm
    {
        public ProjectClusterDefinition Model { get; }
        public string Name => Model.Name;
        public Brush ColorBrush { get; }

        public ClusterOptionVm(ProjectClusterDefinition model)
        {
            Model = model;
            ColorBrush = ClusterBrushHelper.Solid(model.ColorHex);
        }

        public override string ToString() => Model.Name;
    }
}
