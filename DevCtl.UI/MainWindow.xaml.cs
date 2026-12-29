using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.UI.Controls;
using DevCtl.UI.Motion;
using DevCtl.UI.Services;
using DevCtl.UI.Themes;
using DevCtl.UI.ViewModels;
using DevCtl.UI.Views.Forge;
using DevCtl.UI.Views.Meridian;
using DevCtl.UI.Views.Shared;
using DevCtl.UI.Views.Vector;
using DevCtl.UI.Windows;

namespace DevCtl.UI;

public partial class MainWindow : Window
{
    private readonly WorkstationState _state;
    private string _activeRoute = "Dashboard";
    private bool _sidebarCollapsed;
    private string? _initialView;
    private string? _initialProject;
    private string? _initialTab;
    private bool _launchOnboarding;
    private string? _drawerOpId;
    private ProjectInfo? _drawerRuffTarget;
    private bool _drawerOpen;
    private double _drawerTargetHeight = 204.0;
    private double _apertureAngle;

    public MainWindow(WorkstationState state)
    {
        _state = state;
        InitializeComponent();

        _sidebarCollapsed = _state.StateStore.Load().SidebarCollapsed;
        ApplySidebarState();

        _state.StateChanged += () => Dispatcher.Invoke(UpdateChromeTelemetry);
        _state.ToastRequested += (msg, kind, ms, lbl, act) => Dispatcher.Invoke(() => Toasts.Show(msg, kind, ms, lbl, act));
        _state.OpenProjectWorkspaceRequested += (proj, tab) => Dispatcher.Invoke(() => OpenVectorWorkspace(proj, tab));
        _state.NavigateRequested += route => Dispatcher.Invoke(() => Navigate(route));
        _state.NavigateWithTabRequested += (route, tab) => Dispatcher.Invoke(() => Navigate(route, tab));
        _state.OpenNewProjectWizardRequested += () => Dispatcher.Invoke(OpenNewProjectWizard);
        _state.OpenCloneRepoWizardRequested += scope => Dispatcher.Invoke(() => OpenCloneRepoWizard(scope));
        _state.OpenOnboardingWizardRequested += () => Dispatcher.Invoke(OpenOnboardingWizard);
        _state.OperationDrawerRevealRequested += _cmd => Dispatcher.Invoke(() =>
        {
            PulseApertureDial(45.0);
            if (_activeRoute != "Operations")
                _ = SetOpsDrawerOpenAsync(true);
        });
        _state.Operations.OperationsChanged += () => Dispatcher.Invoke(UpdateOperationsChrome);
        _state.Operations.OperationOutputLine += (opId, line) => Dispatcher.InvokeAsync(() => AppendDrawerLine(opId, line));
        _state.PermissionPrompter = ShowPermissionDialog;

        Loaded += async (_, _) =>
        {
            WindowBackdrop.Apply(this, dark: true);
            UpdateOperationsChrome();
            Navigate(_initialView ?? "Dashboard", _initialTab);
            _initialTab = null;
            await _state.RefreshAllAsync(silent: true);

            if (!string.IsNullOrWhiteSpace(_initialProject))
            {
                var match = _state.Projects.FirstOrDefault(p =>
                    p.Name.Equals(_initialProject, StringComparison.OrdinalIgnoreCase))
                    ?? _state.Projects.FirstOrDefault(p =>
                        p.Name.Contains(_initialProject, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                    OpenVectorWorkspace(match, _initialTab);
            }

            if (_launchOnboarding || _state.Db.ShouldShowFirstRunOnboarding())
            {
                _launchOnboarding = false;
                OpenOnboardingWizard();
            }
        };

        Activated += (_, _) => _state.AutoUpdater.SetWindowFocusState(active: true, minimized: WindowState == WindowState.Minimized);
        Deactivated += (_, _) => _state.AutoUpdater.SetWindowFocusState(active: false, minimized: WindowState == WindowState.Minimized);
        Closed += (_, _) =>
        {
            _state.ViewState.StopActiveKaggleStream();
            _state.AutoUpdater.Dispose();
        };
    }

    public void HandleSecondInstanceActivation(string[] forwardedArgs)
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        if (!IsVisible) Show();

        // Reliable Windows foreground handoff without staying Topmost
        bool wasTop = Topmost;
        Topmost = true;
        Activate();
        Focus();
        Topmost = wasTop;

        if (forwardedArgs.Length > 0)
        {
            _initialView = null;
            _initialProject = null;
            _initialTab = null;
            ApplyStartupArgs(forwardedArgs);

            if (!string.IsNullOrWhiteSpace(_initialProject))
            {
                var match = _state.Projects.FirstOrDefault(p =>
                    p.Name.Equals(_initialProject, StringComparison.OrdinalIgnoreCase))
                    ?? _state.Projects.FirstOrDefault(p =>
                        p.Name.Contains(_initialProject, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    OpenVectorWorkspace(match, _initialTab);
                    _state.NotifyToast($"DevCtl already running — jumped to Vector // {match.Name}", ToastKind.Info, 2400);
                    return;
                }
            }
            if (!string.IsNullOrWhiteSpace(_initialView))
            {
                Navigate(_initialView, _initialTab);
                _initialTab = null;
                _state.NotifyToast($"DevCtl already running — switched to {_initialView}", ToastKind.Info, 2400);
                return;
            }
            if (_launchOnboarding)
            {
                _launchOnboarding = false;
                OpenOnboardingWizard();
                return;
            }
        }

        _state.NotifyToast("DevCtl is already running — focused existing window.", ToastKind.Info, 2400);
    }

    public void ApplyStartupArgs(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--onboarding", StringComparison.OrdinalIgnoreCase) ||
                args[i].Equals("--wizard", StringComparison.OrdinalIgnoreCase))
            {
                _launchOnboarding = true;
                continue;
            }

            if (i + 1 >= args.Length) break;

            if (args[i].Equals("--view", StringComparison.OrdinalIgnoreCase))
            {
                _initialView = args[++i].ToLowerInvariant() switch
                {
                    "dashboard" or "forge" => "Dashboard",
                    "repositories" or "repos" or "projects" => "Repositories",
                    "conversations" or "convs" or "chats" => "Conversations",
                    "mlruns" or "ml" or "runs" => "MlRuns",
                    "operations" or "ops" or "jobs" => "Operations",
                    "doctor" or "meridian" or "health" => "Doctor",
                    "intelligence" or "graph" or "deps" or "impact" => "Intelligence",
                    "audit" or "log" => "Audit",
                    "settings" or "prefs" => "Settings",
                    _ => null
                };
            }
            else if (args[i].Equals("--project", StringComparison.OrdinalIgnoreCase))
            {
                _initialProject = args[++i];
            }
            else if (args[i].Equals("--tab", StringComparison.OrdinalIgnoreCase))
            {
                _initialTab = args[++i].ToLowerInvariant() switch
                {
                    "git" or "workbench" => "Git",
                    "roadmap" or "stage" or "stages" => "Roadmap",
                    "tasks" or "todo" => "Tasks",
                    "run" or "verify" => "Run",
                    "chats" or "ag" => "Chats",
                    "telemetry" or "doctor" => "Telemetry",
                    "ml" or "mlbridge" or "kaggle" => "Ml",
                    "envs" or "python" => "Envs",
                    "toolchain" or "vault" => "Toolchain",
                    "cache" or "sweeper" => "Cache",
                    var other when !string.IsNullOrWhiteSpace(other) => other,
                    _ => "Overview"
                };
            }
        }
    }

    private PermissionPromptOutcome ShowPermissionDialog(PermissionPromptRequest req)
    {
        return Dispatcher.Invoke(() =>
        {
            var dlg = new PermissionPromptWindow(req) { Owner = this };
            dlg.ShowDialog();
            return dlg.Outcome;
        });
    }

    // ==================== NAVIGATION & CONTEXTUAL ACCENT ====================

    private void PulseApertureDial(double deltaDegrees = 45.0)
    {
        _apertureAngle += deltaDegrees;
        MotionService.RotateTo(ApertureDialRotate, _apertureAngle, 420);
    }

    private async void Navigate(string route, string? subTab = null)
    {
        _activeRoute = route;
        _state.SetActiveContext(route, null);
        PulseApertureDial(45.0);

        int? meridianDeck = subTab switch
        {
            "Telemetry" or "Doctor" => 0,
            "Envs" or "Python" => 1,
            "Ml" or "Kaggle" => 2,
            "Toolchain" or "Vault" or "Cache" => 3,
            _ => null
        };
        bool focusCacheSweeper = string.Equals(subTab, "Cache", StringComparison.OrdinalIgnoreCase);

        UserControl view = route switch
        {
            "Repositories" => new RepositoriesView(_state),
            "Conversations" => new ConversationsView(_state),
            "MlRuns" => new MlRunsView(_state),
            "Operations" => new OperationsCenterView(_state),
            "Doctor" => new MeridianDoctorView(_state, meridianDeck, focusCacheSweeper),
            "Intelligence" => new IntelligenceView(_state, subTab is "Overview" or null ? null : subTab),
            "Audit" => new AuditLogView(_state),
            "Settings" => new SettingsView(_state),
            _ => new ForgeDashboardView(_state)
        };

        var identity = route is "Doctor" or "Intelligence" or "Audit" ? WorkspaceIdentity.Meridian : WorkspaceIdentity.Forge;
        ApplyWorkspaceAccent(identity, route.ToUpperInvariant());
        UpdateNavHighlight(route);

        if (route == "Operations" && _drawerOpen)
            _ = SetOpsDrawerOpenAsync(false);

        // Pre-hide BEFORE mounting to eliminate 1-frame list/layout flicker
        view.Opacity = MotionService.EffectiveEnabled ? 0.0 : 1.0;
        ViewHost.Content = view;
        await MotionService.FadeAndSlideYAsync(view, 0.0, 1.0, 8.0, 0.0);
    }

    private async void OpenVectorWorkspace(ProjectInfo project, string? initialTab = null)
    {
        _activeRoute = "Vector";
        _state.SetActiveContext("Vector", project);
        PulseApertureDial(45.0);
        ApplyWorkspaceAccent(WorkspaceIdentity.Vector, $"VECTOR // {project.Name.ToUpperInvariant()}");
        UpdateNavHighlight("Repositories");

        var view = new ProjectWorkspaceView(_state, project, initialTab)
        {
            Opacity = MotionService.EffectiveEnabled ? 0.0 : 1.0
        };
        ViewHost.Content = view;
        await MotionService.FadeAndSlideYAsync(view, 0.0, 1.0, 8.0, 0.0);
    }

    private void ApplyWorkspaceAccent(WorkspaceIdentity identity, string label)
    {
        var (stripeKey, accentKey, softKey, borderKey, washKey) = identity switch
        {
            WorkspaceIdentity.Vector => ("Accent.VectorStripe", "Accent.Vector", "Accent.VectorSoft", "Accent.VectorBorder", "Surface.VectorAmbientWash"),
            WorkspaceIdentity.Meridian => ("Accent.MeridianStripe", "Accent.Meridian", "Accent.MeridianSoft", "Accent.MeridianBorder", "Surface.MeridianAmbientWash"),
            _ => ("Accent.ForgeStripe", "Accent.Forge", "Accent.ForgeSoft", "Accent.ForgeBorder", "Surface.ForgeAmbientWash")
        };

        var newStripe = UiRes.Brush(stripeKey);
        var newWash = UiRes.Brush(washKey);

        if (!ReferenceEquals(AccentStripe.Background, newStripe) && MotionService.EffectiveEnabled)
        {
            AccentStripePrev.Background = AccentStripe.Background;
            AccentStripe.Opacity = 0.0;
            AccentStripe.Background = newStripe;
            _ = MotionService.FadeAsync(AccentStripe, 0.0, 1.0, Math.Max(MotionService.TransitionDurationMs, 360));
            AmbientWashLayer.Background = newWash;
        }
        else
        {
            AccentStripePrev.Background = newStripe;
            AccentStripe.Background = newStripe;
            AccentStripe.Opacity = 1.0;
            AmbientWashLayer.Background = newWash;
            AmbientWashLayer.Opacity = 1.0;
        }

        WorkspacePill.Background = UiRes.Brush(softKey);
        WorkspacePill.BorderBrush = UiRes.Brush(borderKey);
        TxtWorkspaceMode.Foreground = UiRes.Brush(accentKey);
        TxtWorkspaceMode.Text = label;
    }

    private void UpdateNavHighlight(string activeKey)
    {
        var map = new (string Key, Button Btn)[]
        {
            ("Dashboard", NavDashboard), ("Repositories", NavRepositories),
            ("Conversations", NavConversations), ("MlRuns", NavMlRuns),
            ("Operations", NavOperations), ("Doctor", NavDoctor),
            ("Intelligence", NavIntelligence), ("Audit", NavAudit), ("Settings", NavSettings)
        };
        foreach (var (k, b) in map)
            b.Style = Application.Current.Resources[k == activeKey ? "NavButtonActive" : "NavButton"] as Style;
    }

    private void UpdateChromeTelemetry()
    {
        var activeCount = _state.Projects.Count(p => !p.IsArchived);
        TxtCntRepos.Text = activeCount.ToString();
        TxtCntConvs.Text = _state.Conversations.Count.ToString();
        TxtCntMl.Text = _state.MlRuns.Count.ToString();
        TxtCntAudit.Text = _state.AuditEntries.Count.ToString();

        var h = _state.Health;
        if (h is not null)
        {
            var score = WorkstationState.ComputeHealthScore(h);
            TxtTitleHealth.Text = h.FailCount > 0 ? $"{h.FailCount} issue(s)" : $"{score}% · Healthy";
            var brush = h.FailCount > 0 ? UiRes.Brush("Semantic.Danger") : h.WarnCount > 0 ? UiRes.Brush("Semantic.Warning") : UiRes.Brush("Semantic.Success");
            DotTitleHealth.Fill = brush;
            DotNavDoctor.Fill = brush;

            var devDrivePrefix = Path.GetPathRoot(_state.Config.DevRoot)?.TrimEnd('\\', '/') ?? "";
            var primaryDrive = h.Drives.FirstOrDefault(d => d.DriveLetter.Equals(devDrivePrefix, StringComparison.OrdinalIgnoreCase))
                               ?? h.Drives.FirstOrDefault();
            var driveTxt = primaryDrive is not null
                ? $"{primaryDrive.DriveLetter} {primaryDrive.FreeGb:F1} GB free" + (h.Drives.Count > 1 ? $" (+{h.Drives.Count - 1} drv)" : "")
                : "Storage N/A";
            var gpuTxt = h.Gpu.Available
                ? (h.Gpu.MemoryUsedMb == 0 && h.Gpu.TemperatureC == 0 ? $"{h.Gpu.ShortName} IDLE" : $"{h.Gpu.ShortName} {h.Gpu.MemoryUsedMb}M {h.Gpu.TemperatureC}°C")
                : "Integrated GPU";
            TxtStatusLeft.Text = $"{h.EffectiveMachineName.ToUpperInvariant()}  ·  RAM {h.RamUsedGb:F1}/{h.RamTotalGb:F1} GB ({h.RamUsedPercent:F0}%)  ·  {driveTxt}  ·  {gpuTxt}  ·  {activeCount} Active Repos";
        }
    }

    private void UpdateOperationsChrome()
    {
        var ops = _state.Operations.GetOperations();
        var running = ops.Count(o => o.IsActive);
        TxtCntOps.Text = running > 0 ? $"{running}●" : ops.Count.ToString();
        TxtCntOps.Foreground = running > 0 ? UiRes.Brush("Accent.Vector") : UiRes.Brush("Text.Muted");

        TxtOpsStatus.Text = running > 0
            ? $"Ops: {running} running · {ops.Count} total"
            : $"Ops: {ops.Count} recent";
        DotOpsStatus.Fill = running > 0
            ? UiRes.Brush("Accent.Vector")
            : ops.FirstOrDefault()?.State == OperationState.Failed
                ? UiRes.Brush("Semantic.Danger")
                : ops.Count > 0 ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Text.Muted");

        var latest = ops.FirstOrDefault();
        if (latest is null) return;

        _drawerOpId = latest.Id;
        TxtDrawerTitle.Text = $"{latest.DisplayName} ({latest.Target})";
        TxtDrawerMeta.Text = latest.IsActive ? latest.StatusMessage : $"{latest.DurationSec:F2}s · exit {latest.ExitCode}";
        TxtDrawerState.Text = latest.State.ToString().ToUpperInvariant();
        (DrawerStateBadge.Background, TxtDrawerState.Foreground) = latest.State switch
        {
            OperationState.Running or OperationState.Queued => (UiRes.Brush("Accent.VectorSoft"), UiRes.Brush("Accent.Vector")),
            OperationState.Succeeded => (UiRes.Brush("Semantic.SuccessSoft"), UiRes.Brush("Semantic.Success")),
            OperationState.Cancelled or OperationState.Blocked => (UiRes.Brush("Semantic.WarningSoft"), UiRes.Brush("Semantic.Warning")),
            _ => (UiRes.Brush("Semantic.DangerSoft"), UiRes.Brush("Semantic.Danger"))
        };
        BtnDrawerCancel.Visibility = latest.IsActive ? Visibility.Visible : Visibility.Collapsed;
        TxtDrawerOutput.Text = latest.OutputLines.Count > 0
            ? string.Join("\n", latest.OutputLines.TakeLast(120))
            : latest.Summary;
        DrawerScroll.ScrollToEnd();

        // Reactive safe Ruff --fix button when latest failed op has safe-fixable Ruff diagnostics
        _drawerRuffTarget = null;
        if (!latest.IsActive && latest.State == OperationState.Failed && !latest.CommandId.Equals("project.ruff-fix", StringComparison.OrdinalIgnoreCase))
        {
            var ruff = RuffDiagnosticsHelper.AnalyzeLines(latest.OutputLines);
            if (ruff.CanSafeAutoFix)
            {
                var proj = _state.Projects.FirstOrDefault(p => p.Name.Equals(latest.Target, StringComparison.OrdinalIgnoreCase));
                if (proj is not null)
                {
                    _drawerRuffTarget = proj;
                    BtnDrawerRuffFix.Content = $"⚡ Fix Safe Ruff ({ruff.SafeFixableCount})";
                }
            }
        }
        BtnDrawerRuffFix.Visibility = _drawerRuffTarget is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AppendDrawerLine(string opId, string line)
    {
        if (opId != _drawerOpId || OpsDrawer.Visibility != Visibility.Visible) return;
        TxtDrawerOutput.Text = string.IsNullOrEmpty(TxtDrawerOutput.Text)
            ? line
            : TxtDrawerOutput.Text + "\n" + line;
        DrawerScroll.ScrollToEnd();
    }

    // ==================== COMMAND PALETTE & SHORTCUTS ====================

    private void BtnPalette_Click(object sender, RoutedEventArgs e) => OpenCommandPalette();

    private void OpenCommandPalette()
    {
        PulseApertureDial(90.0);
        var win = new CommandPaletteWindow(_state) { Owner = this };
        win.ShowDialog();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.K && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            OpenCommandPalette();
            return;
        }
        if (e.Key == Key.J && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            ToggleOpsDrawer();
            return;
        }
        if (e.Key == Key.Left && (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt && _activeRoute == "Vector")
        {
            e.Handled = true;
            Navigate("Repositories");
            return;
        }
        if (Keyboard.FocusedElement is TextBox) return;

        switch (e.Key)
        {
            case Key.D1: Navigate("Dashboard"); e.Handled = true; break;
            case Key.D2: Navigate("Repositories"); e.Handled = true; break;
            case Key.D3: Navigate("Conversations"); e.Handled = true; break;
            case Key.D4: Navigate("MlRuns"); e.Handled = true; break;
            case Key.D5: Navigate("Operations"); e.Handled = true; break;
            case Key.D6: Navigate("Doctor"); e.Handled = true; break;
            case Key.D7: Navigate("Intelligence"); e.Handled = true; break;
            case Key.D8: Navigate("Audit"); e.Handled = true; break;
            case Key.D9: Navigate("Settings"); e.Handled = true; break;
            case Key.N: OpenNewProjectWizard(); e.Handled = true; break;
            case Key.R: _ = _state.RefreshAllAsync(); e.Handled = true; break;
            case Key.F or Key.OemQuestion:
                if (ViewHost.Content is RepositoriesView rv) rv.FocusSearch();
                else if (ViewHost.Content is ConversationsView cv) cv.FocusSearch();
                else if (ViewHost.Content is MlRunsView mv) mv.FocusSearch();
                else if (ViewHost.Content is IntelligenceView iv) iv.FocusSearch();
                else { Navigate("Repositories"); if (ViewHost.Content is RepositoriesView rv2) rv2.FocusSearch(); }
                e.Handled = true;
                break;
        }
    }

    // ==================== CHROME & SIDEBAR EVENTS ====================

    private void NavDashboard_Click(object sender, RoutedEventArgs e) => Navigate("Dashboard");
    private void NavRepositories_Click(object sender, RoutedEventArgs e) => Navigate("Repositories");
    private void NavConversations_Click(object sender, RoutedEventArgs e) => Navigate("Conversations");
    private void NavMlRuns_Click(object sender, RoutedEventArgs e) => Navigate("MlRuns");
    private void NavOperations_Click(object sender, RoutedEventArgs e) => Navigate("Operations");
    private void NavDoctor_Click(object sender, RoutedEventArgs e) => Navigate("Doctor");
    private void NavIntelligence_Click(object sender, RoutedEventArgs e) => Navigate("Intelligence");
    private void NavAudit_Click(object sender, RoutedEventArgs e) => Navigate("Audit");
    private void NavSettings_Click(object sender, RoutedEventArgs e) => Navigate("Settings");
    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await _state.RefreshAllAsync();
    private void BtnNewProject_Click(object sender, RoutedEventArgs e) => OpenNewProjectWizard();
    private void BtnOpsDrawerToggle_Click(object sender, RoutedEventArgs e) => ToggleOpsDrawer();
    private void BtnCloseDrawer_Click(object sender, RoutedEventArgs e) => _ = SetOpsDrawerOpenAsync(false);

    private void OpsDrawerThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!_drawerOpen) return;
        var next = Math.Clamp(OpsDrawer.Height - e.VerticalChange, 124.0, 440.0);
        OpsDrawer.Height = next;
        _drawerTargetHeight = next;
    }

    private void BtnDrawerCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_drawerOpId is not null)
            _state.Operations.Cancel(_drawerOpId);
    }

    private async void BtnDrawerRuffFix_Click(object sender, RoutedEventArgs e)
    {
        if (_drawerRuffTarget is null) return;
        await _state.ExecuteCommandAsync("project.ruff-fix", targetProject: _drawerRuffTarget);
    }

    private void ToggleOpsDrawer() => _ = SetOpsDrawerOpenAsync(!_drawerOpen);

    private async Task SetOpsDrawerOpenAsync(bool open)
    {
        if (_drawerOpen == open) return;
        _drawerOpen = open;

        if (open)
        {
            UpdateOperationsChrome();
            OpsDrawer.Visibility = Visibility.Visible;
            await Task.WhenAll(
                MotionService.AnimateHeightAsync(OpsDrawer, 0.0, _drawerTargetHeight, 250),
                MotionService.FadeAsync(OpsDrawer, 0.0, 1.0, 220));
            DrawerScroll.ScrollToEnd();
        }
        else
        {
            var currentH = double.IsNaN(OpsDrawer.Height) ? OpsDrawer.ActualHeight : OpsDrawer.Height;
            if (currentH > 80) _drawerTargetHeight = currentH;
            await Task.WhenAll(
                MotionService.AnimateHeightAsync(OpsDrawer, currentH, 0.0, 200),
                MotionService.FadeAsync(OpsDrawer, OpsDrawer.Opacity, 0.0, 170));
            if (!_drawerOpen)
                OpsDrawer.Visibility = Visibility.Collapsed;
        }
    }

    private async void OpenNewProjectWizard()
    {
        var dlg = new NewProjectWindow(_state.Config.DevRoot, _state.Db, _state) { Owner = this };
        if (dlg.ShowDialog() == true && !string.IsNullOrEmpty(dlg.CreatedPath))
        {
            var createdPath = dlg.CreatedPath;
            var createdName = dlg.CreatedName ?? Path.GetFileName(createdPath);
            _state.ReloadClusters();
            await _state.RefreshAllAsync(silent: true);
            _state.NotifyToast($"Scaffolded & trusted {createdName}", ToastKind.Success, 4500,
                "Open Vector", () => { if (_state.FindProject(createdPath) is { } p) OpenVectorWorkspace(p); });
        }
    }

    private async void OpenCloneRepoWizard(string? defaultScope = null)
    {
        var dlg = new CloneRepoWindow(_state.Config.DevRoot, defaultScope) { Owner = this };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.CloneUrl))
        {
            var targetPath = dlg.ResolvedTargetPath;
            var folderName = dlg.FolderName;
            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["url"] = dlg.CloneUrl,
                ["scope"] = dlg.SelectedScopeValue,
                ["stack"] = dlg.SelectedStackValue,
                ["name"] = folderName
            };
            if (!string.IsNullOrWhiteSpace(dlg.Branch))
                parameters["branch"] = dlg.Branch;

            var (_, result) = await _state.ExecuteCommandAsync("git.clone", parameters, silentToast: true);
            if (result.Ok)
            {
                _state.NotifyToast($"Cloned {folderName} (Untrusted)", ToastKind.Success, 5500,
                    "Open Vector →", () => { if (_state.FindProject(targetPath) is { } p) OpenVectorWorkspace(p); });
            }
            else if (!result.Cancelled)
            {
                _state.NotifyToast(result.Summary, ToastKind.Danger, 4000);
            }
        }
    }

    private void OpenOnboardingWizard()
    {
        var dlg = new OnboardingWizardWindow(_state) { Owner = this };
        dlg.ShowDialog();
    }

    private void BtnToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        _state.StateStore.SetSidebarCollapsed(_sidebarCollapsed);
        ApplySidebarState();
    }

    private void ApplySidebarState()
    {
        SidebarCol.Width = new GridLength(_sidebarCollapsed ? 58 : 212);
        var vis = _sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        foreach (FrameworkElement el in new FrameworkElement[]
        {
            LblNew, HdrForge, HdrSystems, HdrDiag, LblDash, LblRepos, LblConvs, LblMl, LblOps, LblDoc, LblIntel, LblAudit, LblSettings,
            TxtCntRepos, TxtCntConvs, TxtCntMl, TxtCntOps, TxtCntAudit
        }) el.Visibility = vis;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaxRestore_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object sender, EventArgs e)
    {
        RootGrid.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        BtnMaxRestore.Content = WindowState == WindowState.Maximized ? "\u2750" : "\u25A1";
        _state.AutoUpdater.SetWindowFocusState(active: IsActive, minimized: WindowState == WindowState.Minimized);
    }
}
