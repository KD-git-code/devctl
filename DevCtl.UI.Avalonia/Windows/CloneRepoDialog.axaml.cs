using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Git;
using DevCtl.UI.Avalonia.Services;

namespace DevCtl.UI.Avalonia.Windows;

public partial class CloneRepoDialog : Window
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
    private readonly bool _explicitScopeProvided;
    private bool _suppressScopeAutoDetect;
    private bool _isInitializing;

    public string? ClonedPath { get; private set; }
    public string? ClonedName { get; private set; }

    public CloneRepoDialog()
    {
        InitializeComponent();
    }

    public CloneRepoDialog(AvaloniaWorkstationHost host, string? defaultScope = null) : this()
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _explicitScopeProvided = !string.IsNullOrWhiteSpace(defaultScope);
        _isInitializing = true;

        var clusters = _host.Clusters.Select(c => new ClusterOption(c)).ToList();
        ClusterCombo.ItemsSource = clusters;
        if (clusters.Count > 0)
            ClusterCombo.SelectedIndex = 0;

        var scopes = _host.Gsw.Profiles.LoadAll().Select(p => new ScopeOption(p)).ToList();
        ScopeCombo.ItemsSource = scopes;
        if (scopes.Count > 0)
        {
            var idx = _explicitScopeProvided
                ? scopes.FindIndex(s => s.Profile.Id.Equals(defaultScope, StringComparison.OrdinalIgnoreCase))
                : 0;
            ScopeCombo.SelectedIndex = idx >= 0 ? idx : 0;
        }

        _isInitializing = false;
        UpdatePreview();
        Opened += (_, _) => UrlBox.Focus();
    }

    private void UrlBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_host is null) return;
        var url = (UrlBox.Text ?? "").Trim();

        if (string.IsNullOrWhiteSpace(url))
        {
            UrlHintText.Text = "Paste an external HTTPS or SSH Git URL to auto-detect repo name and Git scope.";
            UrlHintText.Foreground = SolidColorBrush.Parse("#7C7886");
            UpdatePreview();
            return;
        }

        var (valid, err, transport) = GitActionService.ValidateCloneUrl(url);
        if (!valid)
        {
            UrlHintText.Text = err ?? "Invalid URL.";
            UrlHintText.Foreground = SolidColorBrush.Parse("#CE6A75");
            UpdatePreview();
            return;
        }

        var repoName = GitActionService.ExtractRepoNameFromUrl(url);
        if (!string.IsNullOrWhiteSpace(repoName))
            FolderNameBox.Text = repoName;

        var inferredScope = GitActionService.InferScopeFromUrl(url, _host.Gsw.Profiles);
        if (!_explicitScopeProvided && !_suppressScopeAutoDetect)
        {
            SelectScope(inferredScope);
        }

        UrlHintText.Text = $"Valid {transport} URL · detected repo '{repoName ?? "?"}' · inferred scope '{inferredScope}'";
        UrlHintText.Foreground = SolidColorBrush.Parse("#65B380");
        UpdatePreview();
    }

    private void Input_Changed(object? sender, TextChangedEventArgs e) => UpdatePreview();

    private void Combo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isInitializing && sender == ScopeCombo && e.Source == ScopeCombo)
            _suppressScopeAutoDetect = true;
        UpdatePreview();
    }

    private void SelectScope(string scopeId)
    {
        if (ScopeCombo.ItemsSource is not List<ScopeOption> scopes) return;
        var idx = scopes.FindIndex(s => s.Profile.Id.Equals(scopeId, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            _isInitializing = true;
            ScopeCombo.SelectedIndex = idx;
            _isInitializing = false;
        }
    }

    private void UpdatePreview()
    {
        if (_host is null) return;
        var url = (UrlBox.Text ?? "").Trim();
        var name = (FolderNameBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
            name = GitActionService.ExtractRepoNameFromUrl(url) ?? "<repo>";

        var clusterId = (ClusterCombo.SelectedItem as ClusterOption)?.Cluster.Id ?? "systems";
        var scopeId = (ScopeCombo.SelectedItem as ScopeOption)?.Profile.Id ?? "personal";
        var folderScope = scopeId.Equals("academic", StringComparison.OrdinalIgnoreCase) ? "academic" : "personal";
        PreviewPathText.Text = ProjectScaffolder.ResolveTargetDirectory(_host.Config.DevRoot, name, clusterId, folderScope);
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e) => Close(false);

    private async void CloneButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_host is null) return;

        var url = (UrlBox.Text ?? "").Trim();
        var (valid, err, _) = GitActionService.ValidateCloneUrl(url);
        if (!valid)
        {
            ShowStatus(err ?? "Invalid repository URL.", isError: true);
            return;
        }

        var folderName = (FolderNameBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(folderName))
            folderName = GitActionService.ExtractRepoNameFromUrl(url) ?? "";

        if (!PathGuard.IsValidProjectName(folderName))
        {
            ShowStatus("Invalid target folder name.", isError: true);
            return;
        }

        var clusterId = (ClusterCombo.SelectedItem as ClusterOption)?.Cluster.Id ?? "systems";
        var scopeId = (ScopeCombo.SelectedItem as ScopeOption)?.Profile.Id ?? "personal";
        var branch = (BranchBox.Text ?? "").Trim();

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["url"] = url,
            ["scope"] = scopeId,
            ["stack"] = clusterId,
            ["name"] = folderName
        };
        if (!string.IsNullOrWhiteSpace(branch))
            parameters["branch"] = branch;

        CloneButton.IsEnabled = false;
        ShowStatus("Cloning repository…", isError: false);

        try
        {
            var (_, result) = await _host.ExecuteCommandAsync("git.clone", parameters).ConfigureAwait(true);
            if (!result.Ok)
            {
                ShowStatus(result.Summary, isError: true);
                CloneButton.IsEnabled = true;
                return;
            }

            var folderScope = scopeId.Equals("academic", StringComparison.OrdinalIgnoreCase) ? "academic" : "personal";
            ClonedName = folderName;
            ClonedPath = ProjectScaffolder.ResolveTargetDirectory(_host.Config.DevRoot, folderName, clusterId, folderScope);
            Close(true);
        }
        catch (Exception ex)
        {
            ShowStatus(SecretRedactor.Redact(ex.Message), isError: true);
            CloneButton.IsEnabled = true;
        }
    }

    private void ShowStatus(string message, bool isError)
    {
        StatusText.IsVisible = true;
        StatusText.Text = message;
        StatusText.Foreground = SolidColorBrush.Parse(isError ? "#CE6A75" : "#65B380");
    }
}
