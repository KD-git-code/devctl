using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.Infrastructure.Onboarding;
using DevCtl.UI.Controls;
using DevCtl.UI.Motion;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;
using Microsoft.Win32;

namespace DevCtl.UI.Windows;

/// <summary>
/// Phase 2 First-Run Onboarding Wizard (v0.9.8).
/// Lenient, non-destructive 6-step setup dialog adapting seamlessly to both existing workspaces
/// and brand-new machines. Always re-runnable from Settings or via `DevCtl.UI.exe --onboarding`.
/// </summary>
public partial class OnboardingWizardWindow : Window
{
    private sealed class WizToolVm
    {
        public string Name { get; init; } = "";
        public string VersionText { get; init; } = "";
        public string BadgeText { get; init; } = "";
        public Brush BadgeBg { get; init; } = Brushes.Transparent;
        public Brush BadgeFg { get; init; } = Brushes.White;
    }

    public sealed class WizConnectorVm
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public string Summary { get; init; } = "";
        public bool IsEnabled { get; set; }
        public string BadgeText { get; init; } = "";
        public Brush BadgeBg { get; init; } = Brushes.Transparent;
        public Brush BadgeFg { get; init; } = Brushes.White;
    }

    public sealed class WizClusterVm
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public string SubdirLabel { get; init; } = "";
        public Brush ColorBrush { get; init; } = Brushes.Gray;
        public bool Selected { get; set; }
    }

    private static readonly (string Title, string Subtitle)[] StepMeta =
    {
        ("Choose Your Workspace Strategy", "Integrate an existing folder non-destructively or scaffold a clean canonical workspace."),
        ("Verify Local Developer Toolchain", "Inspects Git, PowerShell 7, uv, .NET, and optional utilities — nothing is mandatory."),
        ("Select Python Environment Strategy", "Use one shared uv workspace pool to avoid duplicate gigabytes, or keep per-project local venvs."),
        ("Configure Git Identity Management", "Use DevCtl's multi-account gsw switcher or delegate directly to Native Git Credential Manager."),
        ("Enable Optional Ecosystem Connectors", "Keep unused integrations disabled so DevCtl never runs noisy background probes."),
        ("Starter Clusters & Final Review", "Pick additional project cluster tags and apply your workstation configuration.")
    };

    private readonly WorkstationState _state;
    private readonly OnboardingService _onboarding = new();
    private readonly List<WizConnectorVm> _connectorVms = new();
    private readonly List<WizClusterVm> _clusterVms = new();

    private int _stepIndex;
    private bool _toolchainScanned;
    private GitIdentityMode _gitMode = GitIdentityMode.Gsw;
    private WorkspacePreviewReport? _lastPreview;

    public OnboardingApplyResult? ApplyResult { get; private set; }

    public OnboardingWizardWindow(WorkstationState state)
    {
        _state = state;
        InitializeComponent();

        TxtDevRoot.Text = _state.Config.DevRoot;
        TxtVaultsRoot.Text = _state.Config.VaultsRoot;
        ChkWizAnimations.IsChecked = _state.StateStore.Load().AnimationsEnabled;
        _gitMode = _state.GitIdentityMode;

        SeedConnectors();
        SeedExtraClusters();
        SyncGitModeUi();
        RefreshWorkspacePreview();

        Loaded += async (_, _) =>
        {
            _ = MotionService.PopInAsync(WizardCard, 210);
            await PrefillGitProfileAsync();
            ShowStep(0, animate: false);
        };
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            BtnSkip_Click(sender, e);
    }

    // ==================== STEP NAVIGATION ====================

    private UIElement GetStepPanel(int idx) => idx switch
    {
        1 => Step1Toolchain,
        2 => Step2Python,
        3 => Step3Git,
        4 => Step4Connectors,
        5 => Step5Clusters,
        _ => Step0Workspace
    };

    private void ShowStep(int idx, bool animate = true)
    {
        _stepIndex = Math.Clamp(idx, 0, 5);
        for (int i = 0; i < 6; i++)
            GetStepPanel(i).Visibility = i == _stepIndex ? Visibility.Visible : Visibility.Collapsed;

        var pills = new[] { StepPill0, StepPill1, StepPill2, StepPill3, StepPill4, StepPill5 };
        for (int i = 0; i < pills.Length; i++)
            pills[i].Style = Application.Current.Resources[i == _stepIndex ? "ChipButtonActive" : "ChipButton"] as Style;

        TxtStepCounter.Text = $"STEP {_stepIndex + 1} OF 6";
        TxtWizardTitle.Text = StepMeta[_stepIndex].Title;
        TxtWizardSubtitle.Text = StepMeta[_stepIndex].Subtitle;

        BtnBack.IsEnabled = _stepIndex > 0;
        BtnNext.Visibility = _stepIndex < 5 ? Visibility.Visible : Visibility.Collapsed;
        BtnFinish.Visibility = _stepIndex == 5 ? Visibility.Visible : Visibility.Collapsed;

        if (_stepIndex == 1 && !_toolchainScanned)
            _ = ScanToolchainAsync();
        else if (_stepIndex == 5)
            UpdateFinalSummary();

        if (animate)
            _ = MotionService.FadeAsync(GetStepPanel(_stepIndex), 0.0, 1.0, 150);
    }

    private void StepPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string s } && int.TryParse(s, out int idx))
            ShowStep(idx);
    }

    private void BtnBack_Click(object sender, RoutedEventArgs e) => ShowStep(_stepIndex - 1);

    private void BtnNext_Click(object sender, RoutedEventArgs e)
    {
        if (_stepIndex == 0)
        {
            var (valid, _, err) = OnboardingService.ValidateWorkspacePath(TxtDevRoot.Text, rejectDriveRoot: true);
            if (!valid)
            {
                TxtStatusMsg.Text = err ?? "Please enter a valid local workspace path.";
                TxtStatusMsg.Foreground = UiRes.Brush("Semantic.Danger");
                return;
            }
            TxtStatusMsg.Foreground = UiRes.Brush("Text.Muted");
            TxtStatusMsg.Text = "Non-destructive setup · existing user files are never moved or deleted.";
        }
        ShowStep(_stepIndex + 1);
    }

    private void BtnSkip_Click(object sender, RoutedEventArgs e)
    {
        // Mark completed so skipped users are not re-prompted on every restart (always re-runnable from Settings!)
        _state.Db.SetOnboardingCompleted(true);
        DialogResult = false;
        Close();
    }

    // ==================== STEP 1: WORKSPACE PREVIEW ====================

    private void CardModeExisting_Click(object sender, MouseButtonEventArgs e)
    {
        RadModeExisting.IsChecked = true;
        WsMode_Changed(sender, e);
    }

    private void CardModeFresh_Click(object sender, MouseButtonEventArgs e)
    {
        RadModeFresh.IsChecked = true;
        WsMode_Changed(sender, e);
    }

    private void WsMode_Changed(object sender, RoutedEventArgs e)
    {
        bool fresh = RadModeFresh.IsChecked == true;
        CardModeExisting.BorderBrush = fresh ? UiRes.Brush("Border.Subtle") : UiRes.Brush("Accent.ForgeBorder");
        CardModeFresh.BorderBrush = fresh ? UiRes.Brush("Accent.ForgeBorder") : UiRes.Brush("Border.Subtle");
        ChkCanonicalSubdirs.IsChecked = fresh;
    }

    private void TxtDevRoot_TextChanged(object sender, TextChangedEventArgs e)
        => RefreshWorkspacePreview();

    private void BtnBrowseDevRoot_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Select Primary Workspace Root Folder" };
        if (System.IO.Directory.Exists(TxtDevRoot.Text))
            dlg.InitialDirectory = TxtDevRoot.Text;
        if (dlg.ShowDialog(this) == true)
            TxtDevRoot.Text = dlg.FolderName;
    }

    private void BtnBrowseVaults_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Select Obsidian Vaults Folder (Optional)" };
        if (System.IO.Directory.Exists(TxtVaultsRoot.Text))
            dlg.InitialDirectory = TxtVaultsRoot.Text;
        if (dlg.ShowDialog(this) == true)
            TxtVaultsRoot.Text = dlg.FolderName;
    }

    private void RefreshWorkspacePreview()
    {
        if (TxtPreviewCount is null) return;
        var preview = OnboardingService.PreviewWorkspace(TxtDevRoot.Text);
        _lastPreview = preview;

        if (!preview.Exists)
        {
            TxtPreviewCount.Text = "NEW FOLDER";
            TxtPreviewCount.Foreground = UiRes.Brush("Accent.Forge");
            TxtPreviewFolders.Text = "Directory does not exist yet — choose 'Create Fresh Workspace' to scaffold it cleanly.";
            TxtPreviewRepos.Text = "";
        }
        else
        {
            TxtPreviewCount.Text = $"{preview.DetectedRepoCount} REPO(S) DETECTED";
            TxtPreviewCount.Foreground = UiRes.Brush("Accent.Meridian");
            TxtPreviewFolders.Text = preview.TopFolders.Count > 0
                ? "Top folders: " + string.Join(" · ", preview.TopFolders.Select(f => f + "\\"))
                : "Folder is currently empty (ready to integrate or scaffold).";
            TxtPreviewRepos.Text = preview.SampleRepos.Count > 0
                ? "Sample repos: " + string.Join(", ", preview.SampleRepos) + (preview.DetectedRepoCount > preview.SampleRepos.Count ? "…" : "")
                : "No repositories detected inside yet.";
        }

        BannerPythonStub.Visibility = preview.PythonStubShadowed ? Visibility.Visible : Visibility.Collapsed;
        TxtPySharedDetail.Text = preview.HasSharedVenv
            ? $"Existing shared .venv detected at {System.IO.Path.Combine(preview.Path, ".venv")} — DevCtl will link it directly."
            : "Maintains one shared uv-managed dev\\.venv pool (prevents multi-GB PyTorch/CUDA duplicates). Projects needing custom versions can still spawn scoped .venvs.";
    }

    // ==================== STEP 2: TOOLCHAIN PROBE ====================

    private async Task ScanToolchainAsync()
    {
        BtnRescanTools.IsEnabled = false;
        TxtToolchainSummary.Text = "Probing developer tools on PATH…";
        try
        {
            var tools = await Task.Run(() => _state.Toolchain.InspectToolchainAsync(forceRefresh: true));
            _toolchainScanned = true;

            int present = tools.Count(t => t.Installed);
            TxtToolchainSummary.Text = $"{present}/{tools.Count} tools detected on PATH · optional tools can be skipped or installed later.";

            LstWizardTools.ItemsSource = tools.Select(t => new WizToolVm
            {
                Name = t.Name,
                VersionText = t.Installed ? t.Version : "missing",
                BadgeText = t.Installed ? "OK" : "OPT",
                BadgeBg = t.Installed ? UiRes.Brush("Semantic.SuccessSoft") : UiRes.Brush("Surface.Sunken"),
                BadgeFg = t.Installed ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Text.Muted")
            }).ToList();

            var missingCore = new[] { "git", "pwsh", "uv", "dotnet" }
                .Where(n => tools.Any(t => t.Name.Equals(n, StringComparison.OrdinalIgnoreCase) && !t.Installed))
                .ToList();
            TxtInstallHint.Text = missingCore.Count == 0
                ? "All core developer tools (git, pwsh, uv, dotnet) are already installed!"
                : "winget install Git.Git Microsoft.PowerShell astral-sh.uv GitHub.cli";
        }
        finally
        {
            BtnRescanTools.IsEnabled = true;
        }
    }

    private void BtnRescanTools_Click(object sender, RoutedEventArgs e) => _ = ScanToolchainAsync();

    private void BtnCopyToolchainHint_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(TxtInstallHint.Text);
            TxtStatusMsg.Text = "Copied install command hint to clipboard.";
        }
        catch { }
    }

    // ==================== STEP 4: GIT IDENTITY ====================

    private async Task PrefillGitProfileAsync()
    {
        var existingPersonal = _state.Gsw.Profiles.FindByIdOrAlias("personal");
        var (globalName, globalEmail) = await OnboardingService.DetectGlobalGitIdentityAsync();

        TxtGitPriName.Text = !string.IsNullOrWhiteSpace(globalName) ? globalName : (existingPersonal?.UserName ?? "");
        TxtGitPriEmail.Text = !string.IsNullOrWhiteSpace(globalEmail) ? globalEmail : (existingPersonal?.UserEmail ?? "");
        TxtGitPriGh.Text = existingPersonal?.GhAccount ?? "";
    }

    private void BtnWizGitGsw_Click(object sender, RoutedEventArgs e)
    {
        _gitMode = GitIdentityMode.Gsw;
        SyncGitModeUi();
    }

    private void BtnWizGitGcm_Click(object sender, RoutedEventArgs e)
    {
        _gitMode = GitIdentityMode.NativeGcm;
        SyncGitModeUi();
    }

    private void SyncGitModeUi()
    {
        bool isGsw = _gitMode == GitIdentityMode.Gsw;
        BtnWizGitGsw.Style = Application.Current.Resources[isGsw ? "ChipButtonActive" : "ChipButton"] as Style;
        BtnWizGitGcm.Style = Application.Current.Resources[isGsw ? "ChipButton" : "ChipButtonActive"] as Style;
        PanelWizGswForm.Visibility = isGsw ? Visibility.Visible : Visibility.Collapsed;
        PanelWizGcmNote.Visibility = isGsw ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ChkAddSecondaryGit_Click(object sender, RoutedEventArgs e)
        => PanelSecondaryGit.Visibility = ChkAddSecondaryGit.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

    // ==================== STEP 5 & 6: CONNECTORS & CLUSTERS ====================

    private void SeedConnectors()
    {
        _connectorVms.Clear();
        foreach (var c in _state.ConnectorRegistry.InspectAll())
        {
            if (c.Id.Equals(ConnectorIds.Gsw, StringComparison.OrdinalIgnoreCase)) continue;
            _connectorVms.Add(new WizConnectorVm
            {
                Id = c.Id,
                Name = c.Name,
                Summary = $"{c.Description} ({c.StatusSummary})",
                IsEnabled = c.UserEnabled,
                BadgeText = c.Status == ConnectorStatus.Enabled ? "READY"
                    : c.Status == ConnectorStatus.Disabled ? "OFF" : "OPTIONAL",
                BadgeBg = c.Status == ConnectorStatus.Enabled ? UiRes.Brush("Semantic.SuccessSoft") : UiRes.Brush("Surface.Sunken"),
                BadgeFg = c.Status == ConnectorStatus.Enabled ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Text.Muted")
            });
        }
        LstWizConnectors.ItemsSource = _connectorVms;
    }

    private void SeedExtraClusters()
    {
        _clusterVms.Clear();
        var existingIds = _state.Clusters.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, name, hex, subdir) in OnboardingService.OptionalStarterClusters)
        {
            _clusterVms.Add(new WizClusterVm
            {
                Id = id,
                Name = name,
                SubdirLabel = $"dev\\{subdir}",
                ColorBrush = ClusterBrushHelper.Solid(hex),
                Selected = existingIds.Contains(id)
            });
        }
        LstWizClusters.ItemsSource = _clusterVms;
    }

    private void UpdateFinalSummary()
    {
        var mode = RadModeFresh.IsChecked == true ? "Create Fresh Workspace" : "Integrate Existing Folder";
        var py = RadPyShared.IsChecked == true ? "Shared dev\\.venv (uv)"
            : RadPyLocal.IsChecked == true ? "Local .venv per repo" : "Skip Python";
        var git = _gitMode == GitIdentityMode.NativeGcm ? "Native Git GCM" : "DevCtl gsw Multi-Account";
        var enabledConns = _connectorVms.Where(c => c.IsEnabled).Select(c => c.Id).ToList();
        var extraClusters = _clusterVms.Where(c => c.Selected).Select(c => c.Name).ToList();

        TxtFinalSummary.Text =
            $"Mode:        {mode}\n" +
            $"Dev Root:    {TxtDevRoot.Text.Trim()} ({_lastPreview?.DetectedRepoCount ?? 0} repo(s) currently detected)\n" +
            $"Python:      {py}\n" +
            $"Git ID:      {git}\n" +
            $"Connectors:  {(enabledConns.Count > 0 ? string.Join(", ", enabledConns) : "None (minimal mode)")}\n" +
            $"Add Clusters:{(extraClusters.Count > 0 ? " " + string.Join(", ", extraClusters) : " Built-in defaults only")}";
    }

    // ==================== APPLY & FINISH ====================

    private async void BtnFinish_Click(object sender, RoutedEventArgs e)
    {
        BtnFinish.IsEnabled = false;
        BtnBack.IsEnabled = false;
        BtnFinish.Content = "Applying…";
        TxtStatusMsg.Foreground = UiRes.Brush("Accent.Meridian");
        TxtStatusMsg.Text = "Applying workspace configuration…";

        try
        {
            OnboardingProfileInput? pri = null;
            OnboardingProfileInput? sec = null;
            var folderPins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (_gitMode == GitIdentityMode.Gsw)
            {
                if (!string.IsNullOrWhiteSpace(TxtGitPriName.Text) &&
                    !string.IsNullOrWhiteSpace(TxtGitPriEmail.Text) &&
                    !string.IsNullOrWhiteSpace(TxtGitPriGh.Text))
                {
                    pri = new OnboardingProfileInput("personal", "Personal", TxtGitPriName.Text.Trim(), TxtGitPriEmail.Text.Trim(), TxtGitPriGh.Text.Trim());
                }

                if (ChkAddSecondaryGit.IsChecked == true &&
                    !string.IsNullOrWhiteSpace(TxtGitSecId.Text) &&
                    !string.IsNullOrWhiteSpace(TxtGitSecName.Text) &&
                    !string.IsNullOrWhiteSpace(TxtGitSecEmail.Text) &&
                    !string.IsNullOrWhiteSpace(TxtGitSecGh.Text))
                {
                    var secId = TxtGitSecId.Text.Trim().ToLowerInvariant();
                    var label = char.ToUpperInvariant(secId[0]) + secId[1..];
                    sec = new OnboardingProfileInput(secId, label, TxtGitSecName.Text.Trim(), TxtGitSecEmail.Text.Trim(), TxtGitSecGh.Text.Trim());
                    var pinFolder = (TxtGitSecFolder.Text ?? "").Trim();
                    if (!string.IsNullOrWhiteSpace(pinFolder))
                        folderPins[pinFolder] = secId;
                }
            }

            var req = new OnboardingApplyRequest(
                DevRoot: TxtDevRoot.Text.Trim(),
                VaultsRoot: TxtVaultsRoot.Text.Trim(),
                WorkspaceMode: RadModeFresh.IsChecked == true ? OnboardingWorkspaceMode.CreateFresh : OnboardingWorkspaceMode.IntegrateExisting,
                CreateCanonicalSubdirs: ChkCanonicalSubdirs.IsChecked == true,
                PythonStrategy: RadPyShared.IsChecked == true ? PythonEnvStrategy.SharedGlobalVenv
                    : RadPyLocal.IsChecked == true ? PythonEnvStrategy.LocalVenvsOnly : PythonEnvStrategy.Skip,
                GitIdentityMode: _gitMode,
                PrimaryProfile: pri,
                SecondaryProfile: sec,
                FolderPins: folderPins,
                ConnectorToggles: _connectorVms.ToDictionary(c => c.Id, c => c.IsEnabled, StringComparer.OrdinalIgnoreCase),
                ExtraStarterClusterIds: _clusterVms.Where(c => c.Selected).Select(c => c.Id).ToList(),
                AnimationsEnabled: ChkWizAnimations.IsChecked == true);

            var res = await Task.Run(() => _onboarding.ApplyOnboardingAsync(req, _state.Db, _state.Gsw.Profiles, _state.StateStore));
            ApplyResult = res;

            if (!res.Ok)
            {
                TxtStatusMsg.Foreground = UiRes.Brush("Semantic.Danger");
                TxtStatusMsg.Text = res.Summary;
                BtnFinish.IsEnabled = true;
                BtnBack.IsEnabled = true;
                BtnFinish.Content = "✦ Finish & Launch DevCtl";
                return;
            }

            MotionService.Enabled = req.AnimationsEnabled;
            await _state.ReloadAfterOnboardingAsync();

            if (res.Warnings.Count > 0)
                _state.NotifyToast($"{res.Summary} ({res.Warnings[0]})", ToastKind.Warning, 3800);
            else
                _state.NotifyToast(res.Summary, ToastKind.Success, 3000);

            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            TxtStatusMsg.Foreground = UiRes.Brush("Semantic.Danger");
            TxtStatusMsg.Text = ex.Message;
            BtnFinish.IsEnabled = true;
            BtnBack.IsEnabled = true;
            BtnFinish.Content = "✦ Finish & Launch DevCtl";
        }
    }
}
