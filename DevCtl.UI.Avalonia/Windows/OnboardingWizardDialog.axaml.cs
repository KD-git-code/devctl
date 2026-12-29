using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Onboarding;
using DevCtl.UI.Avalonia.Services;

namespace DevCtl.UI.Avalonia.Windows;

public partial class OnboardingWizardDialog : Window
{
    private sealed record ToolRow(
        string Name,
        string Role,
        string Version,
        string BadgeText,
        IBrush BadgeBg,
        IBrush BadgeFg);

    private readonly AvaloniaWorkstationHost? _host;
    private readonly List<CheckBox> _extraClusterChecks = new();
    private int _step = 1;
    private bool _toolchainLoaded;
    private bool _gitIdentityLoaded;

    public OnboardingWizardDialog()
    {
        InitializeComponent();
    }

    public OnboardingWizardDialog(AvaloniaWorkstationHost host) : this()
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));

        DevRootBox.Text = host.Config.DevRoot;
        VaultsRootBox.Text = host.Config.VaultsRoot;

        InstallHintText.Text = OperatingSystem.IsWindows()
            ? "winget install Git.Git GitHub.cli astral-sh.uv BurntSushi.ripgrep.MSVC"
            : OperatingSystem.IsMacOS()
                ? "brew install git gh uv ripgrep ruff zoxide just"
                : "sudo apt install git ripgrep && curl -LsSf https://astral.sh/uv/install.sh | sh";

        BuildExtraClusterCheckboxes();
        UpdateWorkspacePreview();
        UpdateStepUi();
    }

    private void BuildExtraClusterCheckboxes()
    {
        ExtraClustersPanel.Children.Clear();
        _extraClusterChecks.Clear();
        foreach (var (id, name, colorHex, _) in OnboardingService.OptionalStarterClusters)
        {
            var cb = new CheckBox
            {
                Tag = id,
                Content = name,
                Foreground = SolidColorBrush.Parse("#F2EFEA"),
                Margin = new global::Avalonia.Thickness(0, 4, 12, 4)
            };
            if (Color.TryParse(colorHex, out _))
                cb.BorderBrush = SolidColorBrush.Parse(colorHex);
            _extraClusterChecks.Add(cb);
            ExtraClustersPanel.Children.Add(cb);
        }
    }

    private void Step1Input_Changed(object? sender, RoutedEventArgs e) => UpdateWorkspacePreview();
    private void DevRootBox_TextChanged(object? sender, TextChangedEventArgs e) => UpdateWorkspacePreview();

    private void UpdateWorkspacePreview()
    {
        var devRoot = (DevRootBox.Text ?? "").Trim();
        var preview = OnboardingService.PreviewWorkspace(devRoot);

        if (!preview.Exists)
        {
            PreviewSummaryText.Text = $"Directory does not exist yet: {preview.Path} (will be created in 'Create fresh workspace' mode).";
            PreviewFoldersText.Text = "";
            PreviewReposText.Text = "";
        }
        else
        {
            var venvInfo = preview.HasSharedVenv ? "shared .venv detected" : "no shared .venv";
            PreviewSummaryText.Text = $"Found {preview.DetectedRepoCount} Git/project repo(s) · {venvInfo}";
            PreviewFoldersText.Text = preview.TopFolders.Count > 0
                ? "Top folders: " + string.Join(", ", preview.TopFolders)
                : "No top-level subfolders yet.";
            PreviewReposText.Text = preview.SampleRepos.Count > 0
                ? "Sample repos: " + string.Join(", ", preview.SampleRepos)
                : "";
        }

        WindowsStubBanner.IsVisible = preview.PythonStubShadowed;
        PyDetectedText.Text = !string.IsNullOrWhiteSpace(preview.DetectedPythonPath)
            ? $"Detected python on PATH: {preview.DetectedPythonPath}"
            : "No python executable detected on PATH.";
    }

    private async void BrowseDevRoot_Click(object? sender, RoutedEventArgs e)
    {
        var picked = await PickFolderAsync("Select Dev Root Directory").ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(picked))
            DevRootBox.Text = picked;
    }

    private async void BrowseVaultsRoot_Click(object? sender, RoutedEventArgs e)
    {
        var picked = await PickFolderAsync("Select Obsidian Vaults Directory").ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(picked))
            VaultsRootBox.Text = picked;
    }

    private async Task<string?> PickFolderAsync(string title)
    {
        var topLevel = GetTopLevel(this);
        if (topLevel?.StorageProvider is null) return null;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        }).ConfigureAwait(true);

        return folders.Count > 0 ? folders[0].Path.LocalPath : null;
    }

    private async void RescanToolchain_Click(object? sender, RoutedEventArgs e)
    {
        await LoadToolchainAsync().ConfigureAwait(true);
    }

    private async Task LoadToolchainAsync()
    {
        if (_host is null) return;
        ToolchainStatusText.Text = "Inspecting local PATH tools…";
        ToolchainList.ItemsSource = null;

        var tools = await _host.Toolchain.InspectToolchainAsync(forceRefresh: true).ConfigureAwait(true);
        var okBg = SolidColorBrush.Parse("#192B20");
        var okFg = SolidColorBrush.Parse("#65B380");
        var missBg = SolidColorBrush.Parse("#2B2318");
        var missFg = SolidColorBrush.Parse("#D9A85B");

        var rows = tools.Select(t => new ToolRow(
            t.Name,
            t.Role,
            t.Version,
            t.Installed ? "FOUND" : "MISSING",
            t.Installed ? okBg : missBg,
            t.Installed ? okFg : missFg)).ToList();

        ToolchainList.ItemsSource = rows;
        int installedCount = tools.Count(t => t.Installed);
        ToolchainStatusText.Text = $"{installedCount} of {tools.Count} tools detected on PATH.";
        _toolchainLoaded = true;
    }

    private async void CopyInstallHint_Click(object? sender, RoutedEventArgs e)
    {
        var clipboard = GetTopLevel(this)?.Clipboard;
        if (clipboard is not null && !string.IsNullOrWhiteSpace(InstallHintText.Text))
            await clipboard.SetTextAsync(InstallHintText.Text).ConfigureAwait(true);
        _host?.NotifyToast("Copied install command hint", "info");
    }

    private async Task LoadGitIdentityPrefillAsync()
    {
        if (_gitIdentityLoaded) return;
        _gitIdentityLoaded = true;
        var (name, email) = await OnboardingService.DetectGlobalGitIdentityAsync().ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(PrimaryNameBox.Text) && !string.IsNullOrWhiteSpace(name))
            PrimaryNameBox.Text = name;
        if (string.IsNullOrWhiteSpace(PrimaryEmailBox.Text) && !string.IsNullOrWhiteSpace(email))
            PrimaryEmailBox.Text = email;
    }

    private void GitModeRadio_Changed(object? sender, RoutedEventArgs e)
    {
        if (GswProfilesPanel is not null)
            GswProfilesPanel.IsVisible = GitGswRadio.IsChecked == true;
    }

    private void SecondaryCheck_Changed(object? sender, RoutedEventArgs e)
    {
        if (SecondaryFieldsPanel is not null)
            SecondaryFieldsPanel.IsVisible = EnableSecondaryCheck.IsChecked == true;
    }

    private void UpdateStepUi()
    {
        Step1Panel.IsVisible = _step == 1;
        Step2Panel.IsVisible = _step == 2;
        Step3Panel.IsVisible = _step == 3;
        Step4Panel.IsVisible = _step == 4;
        Step5Panel.IsVisible = _step == 5;
        Step6Panel.IsVisible = _step == 6;

        StepProgress.Value = _step;
        StepBadgeText.Text = $"{_step} / 6";
        StepSubtitleText.Text = _step switch
        {
            1 => "Step 1 of 6 — Workspace Root & Mode",
            2 => "Step 2 of 6 — Toolchain Inspection",
            3 => "Step 3 of 6 — Python Strategy",
            4 => "Step 4 of 6 — Git Identity & Accounts",
            5 => "Step 5 of 6 — Optional Connectors",
            6 => "Step 6 of 6 — Starter Clusters & Summary",
            _ => "Setup Wizard"
        };

        BackButton.IsEnabled = _step > 1;
        NextButton.Content = _step == 6 ? "Finish & Apply" : "Next →";

        if (_step == 2 && !_toolchainLoaded)
            _ = LoadToolchainAsync();
        if (_step == 4 && !_gitIdentityLoaded)
            _ = LoadGitIdentityPrefillAsync();
        if (_step == 6)
            UpdateFinalSummary();
    }

    private void UpdateFinalSummary()
    {
        var mode = ModeFreshRadio.IsChecked == true ? "Create fresh workspace" : "Integrate existing workspace";
        var py = PySharedRadio.IsChecked == true ? "Shared .venv" : PyLocalRadio.IsChecked == true ? "Local .venv only" : "Skip";
        var git = GitGswRadio.IsChecked == true ? "DevCtl gsw profiles" : "Native Git GCM";
        var extras = _extraClusterChecks.Where(c => c.IsChecked == true).Select(c => c.Content?.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        var extraText = extras.Count > 0 ? string.Join(", ", extras) : "None";

        FinalSummaryText.Text =
            $"Workspace: {(DevRootBox.Text ?? "").Trim()} ({mode})\n" +
            $"Vaults: {(string.IsNullOrWhiteSpace(VaultsRootBox.Text) ? "(unchanged)" : VaultsRootBox.Text.Trim())}\n" +
            $"Python Strategy: {py}\n" +
            $"Git Identity: {git}\n" +
            $"Extra Clusters: {extraText}";
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e) => Close(false);

    private void BackButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_step > 1)
        {
            _step--;
            UpdateStepUi();
        }
    }

    private async void NextButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_step < 6)
        {
            _step++;
            UpdateStepUi();
            return;
        }

        await ApplyAsync().ConfigureAwait(true);
    }

    private async Task ApplyAsync()
    {
        if (_host is null) return;

        var mode = ModeFreshRadio.IsChecked == true ? OnboardingWorkspaceMode.CreateFresh : OnboardingWorkspaceMode.IntegrateExisting;
        var pyStrategy = PySharedRadio.IsChecked == true
            ? PythonEnvStrategy.SharedGlobalVenv
            : PyLocalRadio.IsChecked == true
                ? PythonEnvStrategy.LocalVenvsOnly
                : PythonEnvStrategy.Skip;
        var gitMode = GitGswRadio.IsChecked == true ? GitIdentityMode.Gsw : GitIdentityMode.NativeGcm;

        OnboardingProfileInput? primary = null;
        if (gitMode == GitIdentityMode.Gsw &&
            !string.IsNullOrWhiteSpace(PrimaryNameBox.Text) &&
            !string.IsNullOrWhiteSpace(PrimaryEmailBox.Text) &&
            !string.IsNullOrWhiteSpace(PrimaryGhBox.Text))
        {
            primary = new OnboardingProfileInput(
                "personal",
                "Personal",
                PrimaryNameBox.Text.Trim(),
                PrimaryEmailBox.Text.Trim(),
                PrimaryGhBox.Text.Trim());
        }

        OnboardingProfileInput? secondary = null;
        var folderPins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (gitMode == GitIdentityMode.Gsw &&
            EnableSecondaryCheck.IsChecked == true &&
            !string.IsNullOrWhiteSpace(SecondaryIdBox.Text) &&
            !string.IsNullOrWhiteSpace(SecondaryNameBox.Text) &&
            !string.IsNullOrWhiteSpace(SecondaryEmailBox.Text) &&
            !string.IsNullOrWhiteSpace(SecondaryGhBox.Text))
        {
            var secId = SecondaryIdBox.Text.Trim().ToLowerInvariant();
            secondary = new OnboardingProfileInput(
                secId,
                secId,
                SecondaryNameBox.Text.Trim(),
                SecondaryEmailBox.Text.Trim(),
                SecondaryGhBox.Text.Trim());
            if (!string.IsNullOrWhiteSpace(SecondaryFolderBox.Text))
                folderPins[SecondaryFolderBox.Text.Trim()] = secId;
        }

        var connectors = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            [ConnectorIds.MlBridge] = ConnMlBridgeCheck.IsChecked == true,
            [ConnectorIds.Kaggle] = ConnKaggleCheck.IsChecked == true,
            [ConnectorIds.Antigravity] = ConnAntigravityCheck.IsChecked == true,
            [ConnectorIds.Obsidian] = ConnObsidianCheck.IsChecked == true
        };

        var extraClusters = _extraClusterChecks
            .Where(c => c.IsChecked == true && c.Tag is string)
            .Select(c => (string)c.Tag!)
            .ToList();

        var request = new OnboardingApplyRequest(
            DevRoot: (DevRootBox.Text ?? "").Trim(),
            VaultsRoot: (VaultsRootBox.Text ?? "").Trim(),
            WorkspaceMode: mode,
            CreateCanonicalSubdirs: CreateSubdirsCheck.IsChecked == true,
            PythonStrategy: pyStrategy,
            GitIdentityMode: gitMode,
            PrimaryProfile: primary,
            SecondaryProfile: secondary,
            FolderPins: folderPins,
            ConnectorToggles: connectors,
            ExtraStarterClusterIds: extraClusters,
            AnimationsEnabled: AnimationsCheck.IsChecked == true);

        NextButton.IsEnabled = false;
        BackButton.IsEnabled = false;
        ApplyStatusText.IsVisible = true;
        ApplyStatusText.Foreground = SolidColorBrush.Parse("#B2AEB8");
        ApplyStatusText.Text = "Applying workstation configuration…";

        try
        {
            var result = await _host.Onboarding.ApplyOnboardingAsync(
                request,
                _host.Db,
                _host.Gsw.Profiles,
                _host.StateStore).ConfigureAwait(true);

            if (!result.Ok)
            {
                ApplyStatusText.Foreground = SolidColorBrush.Parse("#CE6A75");
                ApplyStatusText.Text = result.Summary;
                NextButton.IsEnabled = true;
                BackButton.IsEnabled = true;
                return;
            }

            await _host.ReloadAfterOnboardingAsync().ConfigureAwait(true);
            _host.NotifyToast(result.Summary, result.Warnings.Count > 0 ? "warning" : "success");
            Close(true);
        }
        catch (Exception ex)
        {
            ApplyStatusText.Foreground = SolidColorBrush.Parse("#CE6A75");
            ApplyStatusText.Text = SecretRedactor.Redact(ex.Message);
            NextButton.IsEnabled = true;
            BackButton.IsEnabled = true;
        }
    }
}
