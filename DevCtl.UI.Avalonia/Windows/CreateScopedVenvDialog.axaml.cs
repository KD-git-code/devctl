using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DevCtl.Core.Models;
using DevCtl.Infrastructure.Meridian;
using DevCtl.UI.Avalonia.Services;

namespace DevCtl.UI.Avalonia.Windows;

public partial class CreateScopedVenvDialog : Window
{
    private readonly AvaloniaWorkstationHost? _host;
    private readonly List<ProjectInfo> _activeProjects = new();
    private readonly List<(Grid Row, TextBox NameBox, TextBox VersionBox)> _packageRows = new();
    private readonly StringBuilder _logBuffer = new();
    private string? _globalVenvPythonVersion;
    private bool _isRunning;
    private CancellationTokenSource? _cts;

    private static readonly string[] PythonVersions = { "3.14", "3.13", "3.12", "3.11", "3.10" };

    public bool Created { get; private set; }

    public CreateScopedVenvDialog()
    {
        InitializeComponent();
        PyVersionCombo.ItemsSource = PythonVersions;
        PyVersionCombo.SelectedIndex = 0;
        AddPackageRow("", "");
        UpdateAbiIndicator();
    }

    public CreateScopedVenvDialog(AvaloniaWorkstationHost host, ProjectInfo? initialProject = null)
    {
        _host = host;
        InitializeComponent();

        _activeProjects.AddRange(
            host.Projects
                .Where(p => !p.IsArchived)
                .OrderByDescending(p => p.IsPinned)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase));

        RepoCombo.ItemsSource = _activeProjects.Select(p => $"{p.Name}  ({p.StackLabel})").ToList();
        if (_activeProjects.Count > 0)
        {
            var initialIdx = initialProject is null
                ? 0
                : _activeProjects.FindIndex(p => p.FullPath.Equals(initialProject.FullPath, StringComparison.OrdinalIgnoreCase));
            RepoCombo.SelectedIndex = initialIdx >= 0 ? initialIdx : 0;
        }

        // Detect global workspace .venv Python version for live ABI check
        var envs = host.PythonEnvs.DiscoverEnvironments(host.Config.DevRoot, host.Projects);
        var universal = envs.FirstOrDefault(e => e.Id == "universal");
        _globalVenvPythonVersion = universal?.PythonVersion;

        PyVersionCombo.ItemsSource = PythonVersions;
        var globalMinor = ScopedVenvService.ExtractMinorVersion(_globalVenvPythonVersion);
        var verIdx = Array.FindIndex(PythonVersions, v => v.Equals(globalMinor, StringComparison.OrdinalIgnoreCase));
        PyVersionCombo.SelectedIndex = verIdx >= 0 ? verIdx : 0;

        AddPackageRow("", "");
        UpdateAbiIndicator();

        Closing += (_, _) =>
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        };
    }

    private ProjectInfo? SelectedProject
        => RepoCombo.SelectedIndex >= 0 && RepoCombo.SelectedIndex < _activeProjects.Count
            ? _activeProjects[RepoCombo.SelectedIndex]
            : null;

    private string SelectedPythonVersion
        => PyVersionCombo.SelectedItem as string ?? PythonVersions[0];

    private void RepoCombo_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var proj = SelectedProject;
        if (proj is not null && proj.Governance.HasLocalVenv)
            ErrorText.Text = "Note: repository already has a .venv folder (--clear will recreate it).";
        else
            ErrorText.Text = "";
    }

    private void PyVersionCombo_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
        => UpdateAbiIndicator();

    private void UpdateAbiIndicator()
    {
        var requested = SelectedPythonVersion;
        if (string.IsNullOrWhiteSpace(_globalVenvPythonVersion))
        {
            AbiBadgeText.Text = "ISOLATED";
            AbiBadgeText.Foreground = BrushFrom("#D9A85B");
            AbiDetailText.Text = "Shared dev\\.venv not detected — scoped environment will be created isolated.";
            InheritPoolCheck.IsChecked = false;
            InheritPoolCheck.IsEnabled = false;
            return;
        }

        var globalMinor = ScopedVenvService.ExtractMinorVersion(_globalVenvPythonVersion);
        bool compatible = ScopedVenvService.IsAbiCompatibleWithGlobalPool(requested, _globalVenvPythonVersion);
        if (compatible)
        {
            AbiBadgeText.Text = "ABI MATCH";
            AbiBadgeText.Foreground = BrushFrom("#65B380");
            AbiDetailText.Text = $"Python {requested} matches shared dev\\.venv ({globalMinor}) — safe to inherit global ML packages via {ScopedVenvService.GlobalPoolPthFileName}.";
            InheritPoolCheck.IsEnabled = true;
            InheritPoolCheck.IsChecked = true;
        }
        else
        {
            AbiBadgeText.Text = "ABI ISOLATED";
            AbiBadgeText.Foreground = BrushFrom("#D9A85B");
            AbiDetailText.Text = $"Python {requested} differs from global dev\\.venv ({globalMinor}) — global pool inheritance disabled to prevent C-ABI crashes.";
            InheritPoolCheck.IsChecked = false;
            InheritPoolCheck.IsEnabled = false;
        }
    }

    private void AddRowBtn_OnClick(object? sender, RoutedEventArgs e)
        => AddPackageRow("", "");

    private void AddPackageRow(string name, string version)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,10,160,8,Auto")
        };

        var nameBox = new TextBox
        {
            Text = name,
            Watermark = "Package name (e.g. torch, polars, transformers)",
            FontSize = 12
        };
        var versionBox = new TextBox
        {
            Text = version,
            Watermark = "Version (e.g. 2.1.4 or >=1.0)",
            FontSize = 12
        };

        var removeBtn = new Button
        {
            Content = "✕",
            Classes = { "ghost" },
            Padding = new global::Avalonia.Thickness(8, 5),
            VerticalAlignment = VerticalAlignment.Center
        };
        removeBtn.Click += (_, _) =>
        {
            PackageRowsPanel.Children.Remove(grid);
            _packageRows.RemoveAll(r => ReferenceEquals(r.Row, grid));
            if (_packageRows.Count == 0)
                AddPackageRow("", "");
        };

        Grid.SetColumn(nameBox, 0);
        Grid.SetColumn(versionBox, 2);
        Grid.SetColumn(removeBtn, 4);

        grid.Children.Add(nameBox);
        grid.Children.Add(versionBox);
        grid.Children.Add(removeBtn);

        _packageRows.Add((grid, nameBox, versionBox));
        PackageRowsPanel.Children.Add(grid);
    }

    private async void ImportReqBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import requirements.txt",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Requirements Files") { Patterns = new[] { "*.txt", "*.in" } },
                FilePickerFileTypes.All
            }
        });

        var file = files.FirstOrDefault();
        if (file is null) return;

        try
        {
            await using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream);
            var text = await reader.ReadToEndAsync();
            if (text.Length > 512 * 1024)
            {
                ErrorText.Text = "Requirements file exceeds 512 KB safety limit.";
                return;
            }

            var (ok, entries, errors) = ScopedVenvService.ParseRequirementsText(text);
            if (!ok)
            {
                ErrorText.Text = errors.FirstOrDefault() ?? "Invalid requirements.txt content.";
                AppendLog($"[IMPORT ERROR] {string.Join(" | ", errors.Take(4))}");
                return;
            }

            PackageRowsPanel.Children.Clear();
            _packageRows.Clear();
            foreach (var entry in entries)
                AddPackageRow(entry.Name, entry.VersionSpec);
            if (_packageRows.Count == 0)
                AddPackageRow("", "");

            AppendLog($"✓ Imported {entries.Count} validated package(s) from {file.Name}");
            StatusLabel.Text = $"Imported {entries.Count} pkg(s)";
        }
        catch (Exception ex)
        {
            ErrorText.Text = $"Failed to read file: {ex.Message}";
        }
    }

    private async void CreateBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_isRunning || _host is null) return;

        var proj = SelectedProject;
        if (proj is null)
        {
            ErrorText.Text = "Select a target repository first.";
            return;
        }

        var entries = new List<ScopedVenvPackageEntry>();
        foreach (var (_, nameBox, versionBox) in _packageRows)
        {
            var n = (nameBox.Text ?? "").Trim();
            var v = (versionBox.Text ?? "").Trim();
            if (string.IsNullOrEmpty(n)) continue;
            var candidate = new ScopedVenvPackageEntry(n, v);
            var spec = candidate.ToPep508Spec();
            if (!PythonEnvService.IsSafePackageSpec(spec))
            {
                ErrorText.Text = $"Invalid package spec: '{spec}'.";
                return;
            }
            entries.Add(candidate);
        }

        _isRunning = true;
        CreateBtn.IsEnabled = false;
        ImportReqBtn.IsEnabled = false;
        AddRowBtn.IsEnabled = false;
        RepoCombo.IsEnabled = false;
        PyVersionCombo.IsEnabled = false;
        InheritPoolCheck.IsEnabled = false;
        ErrorText.Text = "";
        StatusLabel.Text = "Provisioning…";
        _logBuffer.Clear();
        LogTextBox.Text = "";

        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        var req = new ScopedVenvRequest(
            ProjectName: proj.Name,
            ProjectPath: proj.FullPath,
            PythonVersion: SelectedPythonVersion,
            InheritGlobalPool: InheritPoolCheck.IsChecked == true,
            Packages: entries);

        try
        {
            var (ok, message, _) = await _host.ScopedVenvs.CreateScopedVenvAsync(
                _host.Config.DevRoot,
                req,
                _globalVenvPythonVersion,
                onLine: AppendLog,
                ct: _cts.Token);

            if (ok)
            {
                Created = true;
                StatusLabel.Text = "Ready ✓";
                _host.PythonEnvs.InvalidateCache();
                _host.Cache.InvalidatePrefix("meridian.pyenvs");
                _host.Cache.InvalidatePrefix("workspace.venv.");
                _host.NotifyToast(message, "success");
                await _host.RefreshAllAsync(silent: true);
                Close(true);
            }
            else
            {
                StatusLabel.Text = "Failed";
                ErrorText.Text = message;
                _host.NotifyToast(message, "danger");
            }
        }
        catch (OperationCanceledException)
        {
            StatusLabel.Text = "Cancelled";
            AppendLog("Operation cancelled.");
        }
        catch (Exception ex)
        {
            StatusLabel.Text = "Error";
            ErrorText.Text = ex.Message;
            AppendLog($"ERROR: {ex.Message}");
        }
        finally
        {
            _isRunning = false;
            _cts?.Dispose();
            _cts = null;
            CreateBtn.IsEnabled = true;
            ImportReqBtn.IsEnabled = true;
            AddRowBtn.IsEnabled = true;
            RepoCombo.IsEnabled = true;
            PyVersionCombo.IsEnabled = true;
            UpdateAbiIndicator();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
        base.OnClosed(e);
    }

    private void CancelBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        Close(Created);
    }

    private void AppendLog(string line)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_logBuffer.Length > 0) _logBuffer.AppendLine();
            _logBuffer.Append(line);
            if (_logBuffer.Length > 60_000)
                _logBuffer.Remove(0, _logBuffer.Length - 42_000);
            LogTextBox.Text = _logBuffer.ToString();
            LogTextBox.CaretIndex = LogTextBox.Text.Length;
        });
    }

    private static IBrush BrushFrom(string hex)
        => new SolidColorBrush(Color.Parse(hex));
}
