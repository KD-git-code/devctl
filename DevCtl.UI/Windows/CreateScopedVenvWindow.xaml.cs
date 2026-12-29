using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.Infrastructure.Meridian;
using DevCtl.UI.Motion;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;
using Microsoft.Win32;

namespace DevCtl.UI.Windows;

public partial class CreateScopedVenvWindow : Window
{
    private readonly WorkstationState _state;
    private readonly ObservableCollection<PackageRowItem> _rows = new();
    private string _globalPoolMinor = "";
    private bool _running;

    public CreateScopedVenvWindow(WorkstationState state, ProjectInfo? initialProject = null)
    {
        _state = state;
        InitializeComponent();
        DialogCard.Opacity = 0;

        // Detect global dev\.venv Python minor version
        try
        {
            var globalEnv = _state.PythonEnvs
                .DiscoverEnvironments(_state.Config.DevRoot, _state.Projects)
                .FirstOrDefault(e => e.Kind == "Universal");
            _globalPoolMinor = ScopedVenvService.ExtractMinorVersion(globalEnv?.PythonVersion);
        }
        catch
        {
            _globalPoolMinor = "";
        }

        var defaultPy = !string.IsNullOrWhiteSpace(_globalPoolMinor) ? _globalPoolMinor : "3.14";

        // Populate repositories
        var projects = _state.Projects.Where(p => !p.IsArchived)
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        CmbRepo.Items.Clear();
        ComboBoxItem? preselect = null;
        foreach (var p in projects)
        {
            var rel = Path.GetRelativePath(_state.Config.DevRoot, p.FullPath);
            var item = new ComboBoxItem
            {
                Content = $"{p.Name}  ({rel})",
                Tag = p
            };
            CmbRepo.Items.Add(item);
            if (initialProject is not null && p.FullPath.Equals(initialProject.FullPath, StringComparison.OrdinalIgnoreCase))
                preselect = item;
        }
        if (preselect is not null) CmbRepo.SelectedItem = preselect;
        else if (CmbRepo.Items.Count > 0) CmbRepo.SelectedIndex = 0;

        // Select default Python minor version
        ComboBoxItem? pyItem = null;
        foreach (var item in CmbPython.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, defaultPy, StringComparison.OrdinalIgnoreCase))
            {
                pyItem = item;
                break;
            }
        }
        CmbPython.SelectedItem = pyItem ?? CmbPython.Items[0];

        // Start with 1 empty appendable row
        _rows.Add(new PackageRowItem());
        LstPackages.ItemsSource = _rows;

        UpdateAbiState();

        Loaded += async (_, _) =>
        {
            await MotionService.PopInAsync(DialogCard);
        };
    }

    private ProjectInfo? SelectedProject => (CmbRepo.SelectedItem as ComboBoxItem)?.Tag as ProjectInfo;
    private string SelectedPython => (CmbPython.SelectedItem as ComboBoxItem)?.Tag as string ?? "3.14";

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void CmbRepo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        TxtError.Text = "";
    }

    private void CmbPython_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateAbiState();
    }

    private void UpdateAbiState()
    {
        if (ChkInheritGlobal is null || TxtAbiHint is null) return;
        var selected = SelectedPython;
        bool knownGlobal = !string.IsNullOrWhiteSpace(_globalPoolMinor);
        bool compatible = !knownGlobal || ScopedVenvService.IsAbiCompatibleWithGlobalPool(selected, _globalPoolMinor);

        if (compatible)
        {
            ChkInheritGlobal.IsEnabled = true;
            ChkInheritGlobal.IsChecked = true;
            TxtAbiHint.Text = "Version-locked packages below override global pool; all other dev\\.venv packages stay available.";
            TxtAbiHint.Foreground = UiRes.Brush("Semantic.Success");
        }
        else
        {
            ChkInheritGlobal.IsChecked = false;
            ChkInheritGlobal.IsEnabled = false;
            TxtAbiHint.Text = $"Different Python minor version ({selected} vs global {_globalPoolMinor}) — global dev\\.venv inheritance is disabled for ABI safety. Add packages below or import a requirements.txt.";
            TxtAbiHint.Foreground = UiRes.Brush("Semantic.Warning");
        }
    }

    private void ShowValidation(string message, bool isError)
    {
        BoxValidation.Visibility = Visibility.Visible;
        TxtValidation.Text = message;
        if (isError)
        {
            BoxValidation.Background = UiRes.Brush("Semantic.DangerSoft");
            BoxValidation.BorderBrush = UiRes.Brush("Semantic.Danger");
            TxtValidation.Foreground = UiRes.Brush("Semantic.Danger");
        }
        else
        {
            BoxValidation.Background = UiRes.Brush("Semantic.SuccessSoft");
            BoxValidation.BorderBrush = UiRes.Brush("Semantic.Success");
            TxtValidation.Foreground = UiRes.Brush("Semantic.Success");
        }
    }

    private void BtnAddRow_Click(object sender, RoutedEventArgs e)
    {
        var row = new PackageRowItem();
        _rows.Add(row);
        Dispatcher.InvokeAsync(() =>
        {
            LstPackages.UpdateLayout();
            if (LstPackages.ItemContainerGenerator.ContainerFromItem(row) is FrameworkElement container)
            {
                var tb = FindFirstTextBox(container);
                tb?.Focus();
            }
        });
    }

    private void BtnRemoveRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PackageRowItem row }) return;
        _rows.Remove(row);
        if (_rows.Count == 0)
            _rows.Add(new PackageRowItem());
    }

    private void BtnImportReq_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import requirements.txt",
            Filter = "Requirements / Text (*.txt)|*.txt|All files (*.*)|*.*"
        };
        if (SelectedProject is { } proj && Directory.Exists(proj.FullPath))
            dlg.InitialDirectory = proj.FullPath;

        if (dlg.ShowDialog(this) != true) return;

        var (ok, entries, errors) = ScopedVenvService.ParseRequirementsFile(dlg.FileName);
        if (!ok || errors.Count > 0)
        {
            ShowValidation("Requirements syntax errors:\n" + string.Join("\n", errors), isError: true);
            return;
        }

        // Remove blank placeholder rows before merging
        for (int i = _rows.Count - 1; i >= 0; i--)
        {
            if (string.IsNullOrWhiteSpace(_rows[i].Name) && string.IsNullOrWhiteSpace(_rows[i].Version))
                _rows.RemoveAt(i);
        }

        foreach (var entry in entries)
        {
            _rows.Add(new PackageRowItem
            {
                Name = entry.Name,
                Version = entry.VersionSpec
            });
        }

        if (_rows.Count == 0)
            _rows.Add(new PackageRowItem());

        ShowValidation($"Imported {entries.Count} package(s) from {Path.GetFileName(dlg.FileName)}", isError: false);
    }

    private async void BtnCreate_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        TxtError.Text = "";

        var proj = SelectedProject;
        if (proj is null)
        {
            TxtError.Text = "Please select a target repository.";
            return;
        }

        // Validate every non-empty package row via ScopedVenvService.ParseRequirementsText
        var entries = new List<ScopedVenvPackageEntry>();
        var rawLines = new List<string>();
        foreach (var r in _rows)
        {
            var name = (r.Name ?? "").Trim();
            var ver = (r.Version ?? "").Trim();
            if (string.IsNullOrEmpty(name)) continue;
            var entry = new ScopedVenvPackageEntry(name, ver);
            entries.Add(entry);
            rawLines.Add(entry.ToPep508Spec());
        }

        if (rawLines.Count > 0)
        {
            var (valid, _, parseErrors) = ScopedVenvService.ParseRequirementsText(string.Join("\n", rawLines));
            if (!valid || parseErrors.Count > 0)
            {
                ShowValidation("Invalid package spec(s):\n" + string.Join("\n", parseErrors), isError: true);
                return;
            }
        }

        SetBusy(true, $"Creating Python {SelectedPython} scoped .venv for {proj.Name}…");
        try
        {
            var req = new ScopedVenvRequest(
                ProjectName: proj.Name,
                ProjectPath: proj.FullPath,
                PythonVersion: SelectedPython,
                InheritGlobalPool: ChkInheritGlobal.IsChecked == true,
                Packages: entries);

            var (ok, message) = await _state.CreateScopedVenvGuardedAsync(req);
            if (!ok)
            {
                SetBusy(false, "");
                TxtError.Text = message;
                return;
            }

            TxtStatus.Text = message;
            TxtStatus.Foreground = UiRes.Brush("Semantic.Success");
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            SetBusy(false, "");
            TxtError.Text = ex.Message;
        }
    }

    private void SetBusy(bool busy, string status)
    {
        _running = busy;
        BtnCreate.IsEnabled = !busy;
        BtnCreate.Content = busy ? "Creating…" : "Create Scoped .venv";
        BtnCancel.IsEnabled = !busy;
        BtnImportReq.IsEnabled = !busy;
        BtnAddRow.IsEnabled = !busy;
        CmbRepo.IsEnabled = !busy;
        CmbPython.IsEnabled = !busy;
        LstPackages.IsEnabled = !busy;
        TxtStatus.Text = status;
        TxtStatus.Foreground = UiRes.Brush("Accent.Meridian");
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        DialogResult = false;
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_running)
        {
            DialogResult = false;
            Close();
        }
    }

    private static TextBox? FindFirstTextBox(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBox tb) return tb;
            var found = FindFirstTextBox(child);
            if (found is not null) return found;
        }
        return null;
    }

    public sealed class PackageRowItem : INotifyPropertyChanged
    {
        private string _name = "";
        private string _version = "";

        public string Name
        {
            get => _name;
            set
            {
                if (_name == value) return;
                _name = value;
                OnPropertyChanged();
            }
        }

        public string Version
        {
            get => _version;
            set
            {
                if (_version == value) return;
                _version = value;
                OnPropertyChanged();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? prop = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }
}
