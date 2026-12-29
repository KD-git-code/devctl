using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.UI.Avalonia.Services;

namespace DevCtl.UI.Avalonia.Windows;

public partial class NewProjectDialog : Window
{
    private sealed record ClusterOption(ProjectClusterDefinition Cluster)
    {
        public override string ToString() => Cluster.Name;
    }

    private sealed record ScopeOption(GswProfile Profile)
    {
        public override string ToString() => Profile.DisplaySummary;
    }

    private readonly AvaloniaWorkstationHost? _host;

    public string? CreatedPath { get; private set; }
    public string? CreatedName { get; private set; }

    public NewProjectDialog()
    {
        InitializeComponent();
    }

    public NewProjectDialog(AvaloniaWorkstationHost host) : this()
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        LoadClusters();
        LoadScopes();
        UpdatePreview();

        Opened += (_, _) => NameBox.Focus();
    }

    private void LoadClusters(string? selectId = null)
    {
        if (_host is null) return;
        var options = _host.Clusters.Select(c => new ClusterOption(c)).ToList();
        ClusterCombo.ItemsSource = options;
        if (options.Count == 0) return;

        var idx = !string.IsNullOrWhiteSpace(selectId)
            ? options.FindIndex(o => o.Cluster.Id.Equals(selectId, StringComparison.OrdinalIgnoreCase))
            : 0;
        ClusterCombo.SelectedIndex = idx >= 0 ? idx : 0;
    }

    private void LoadScopes()
    {
        if (_host is null) return;
        var options = _host.Gsw.Profiles.LoadAll().Select(p => new ScopeOption(p)).ToList();
        ScopeCombo.ItemsSource = options;
        if (options.Count > 0)
            ScopeCombo.SelectedIndex = 0;
    }

    private void Input_Changed(object? sender, TextChangedEventArgs e) => UpdatePreview();
    private void Combo_SelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdatePreview();

    private void UpdatePreview()
    {
        if (_host is null) return;
        var name = (NameBox.Text ?? "").Trim();
        var displayName = string.IsNullOrWhiteSpace(name) ? "<project-name>" : name;
        var clusterId = (ClusterCombo.SelectedItem as ClusterOption)?.Cluster.Id ?? "systems";
        var scopeId = (ScopeCombo.SelectedItem as ScopeOption)?.Profile.Id ?? "personal";
        PreviewPathText.Text = ProjectScaffolder.ResolveTargetDirectory(_host.Config.DevRoot, displayName, clusterId, scopeId);
    }

    private void ToggleNewClusterButton_Click(object? sender, RoutedEventArgs e)
    {
        NewClusterPanel.IsVisible = !NewClusterPanel.IsVisible;
        if (NewClusterPanel.IsVisible && _host is not null)
        {
            NewClusterColorBox.Text = ClusterCatalog.PickUniqueRandomColor(_host.Clusters.Select(c => c.ColorHex));
            NewClusterNameBox.Focus();
        }
    }

    private void AddClusterButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        var name = (NewClusterNameBox.Text ?? "").Trim();
        var subdir = (NewClusterSubdirBox.Text ?? "systems").Trim();
        var color = (NewClusterColorBox.Text ?? "").Trim();

        if (string.IsNullOrWhiteSpace(name))
        {
            ShowStatus("Enter a cluster name.", isError: true);
            return;
        }

        var (ok, msg, saved) = _host.Db.UpsertCluster(name, ClusterCatalog.IsValidHexColor(color) ? color : null, subdir);
        if (!ok || saved is null)
        {
            ShowStatus(msg, isError: true);
            return;
        }

        _host.ReloadClusters();
        LoadClusters(saved.Id);
        NewClusterNameBox.Text = "";
        NewClusterPanel.IsVisible = false;
        ShowStatus($"Added cluster '{saved.Name}'.", isError: false);
        UpdatePreview();
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e) => Close(false);

    private async void CreateButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_host is null) return;

        var name = (NameBox.Text ?? "").Trim();
        if (!PathGuard.IsValidProjectName(name))
        {
            ShowStatus("Enter a valid project name (no path separators or '..').", isError: true);
            return;
        }

        var cluster = (ClusterCombo.SelectedItem as ClusterOption)?.Cluster;
        var clusterId = cluster?.Id ?? "systems";
        var scopeId = (ScopeCombo.SelectedItem as ScopeOption)?.Profile.Id ?? "personal";

        CreateButton.IsEnabled = false;
        ShowStatus("Scaffolding project…", isError: false);

        try
        {
            var scaffolder = new ProjectScaffolder();
            var (ok, targetPath, msg) = await scaffolder.CreateProjectAsync(
                _host.Config.DevRoot,
                name,
                clusterId,
                scopeId,
                _host.Db).ConfigureAwait(true);

            if (!ok)
            {
                ShowStatus(msg, isError: true);
                CreateButton.IsEnabled = true;
                return;
            }

            _host.Db.SetProjectClusters(name, targetPath, clusterId, null);
            CreatedName = name;
            CreatedPath = targetPath;
            _host.NotifyToast(msg, "success");
            _ = _host.RefreshAllAsync(silent: true);
            Close(true);
        }
        catch (Exception ex)
        {
            ShowStatus(SecretRedactor.Redact(ex.Message), isError: true);
            CreateButton.IsEnabled = true;
        }
    }

    private void ShowStatus(string message, bool isError)
    {
        StatusText.IsVisible = true;
        StatusText.Text = message;
        StatusText.Foreground = SolidColorBrush.Parse(isError ? "#CE6A75" : "#65B380");
    }
}
