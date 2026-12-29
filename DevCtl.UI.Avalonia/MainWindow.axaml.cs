using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DevCtl.Core.Models;
using DevCtl.Core.Platform;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Onboarding;
using DevCtl.UI.Avalonia.Services;
using DevCtl.UI.Avalonia.Views.Meridian;
using DevCtl.UI.Avalonia.Views.Shared;
using DevCtl.UI.Avalonia.Views.Vector;
using DevCtl.UI.Avalonia.Windows;
using IOPath = System.IO.Path;

namespace DevCtl.UI.Avalonia;

public partial class MainWindow : Window
{
    private readonly AvaloniaWorkstationHost _host;
    private readonly MeridianObservatoryView _meridianView;
    private readonly OperationsCenterView _operationsView;
    private readonly ConversationsView _conversationsView;
    private readonly MlRunsView _mlRunsView;
    private ProjectWorkspaceView? _workspaceView;

    private ProjectInfo? _selectedRepo;
    private string _activeRepoFilter = "ALL";
    private string _activeTab = "dashboard";
    private bool _isWindowActive = true;
    private bool _loadingSettings;
    private bool _modalOpen;

    // Live Operations Drawer state
    private string? _drawerOpId;
    private readonly StringBuilder _drawerBuf = new();

    // Cached Forge / Vector / Meridian theme brushes
    private readonly IBrush _bgRaised = BrushFromHex("#1E1D25");
    private readonly IBrush _bgSunken = BrushFromHex("#0C0B10");
    private readonly IBrush _borderSubtle = BrushFromHex("#2A2834");
    private readonly IBrush _borderStrong = BrushFromHex("#3D3A4A");
    private readonly IBrush _accentForge = BrushFromHex("#D2865C");
    private readonly IBrush _accentVector = BrushFromHex("#74A1C8");
    private readonly IBrush _accentMeridian = BrushFromHex("#59AFA7");
    private readonly IBrush _semSuccess = BrushFromHex("#65B380");
    private readonly IBrush _semWarning = BrushFromHex("#D9A85B");
    private readonly IBrush _semDanger = BrushFromHex("#CE6A75");
    private readonly IBrush _textPrimary = BrushFromHex("#F2EFEA");
    private readonly IBrush _textSecondary = BrushFromHex("#B2AEB8");
    private readonly IBrush _textMuted = BrushFromHex("#7C7886");

    public MainWindow()
    {
        InitializeComponent();
        IntelCanvas.RenderTransform = _intelTransform;

        _host = new AvaloniaWorkstationHost();
        _host.AsyncPermissionPrompter = ShowPermissionDialogAsync;

        // Instantiate persistent modular views once (zero re-fetch flicker on tab switch)
        _meridianView = new MeridianObservatoryView(_host);
        _operationsView = new OperationsCenterView(_host);
        _conversationsView = new ConversationsView(_host);
        _mlRunsView = new MlRunsView(_host);

        PanelMeridian.Content = _meridianView;
        PanelOperations.Content = _operationsView;
        PanelConversations.Content = _conversationsView;
        PanelMlRuns.Content = _mlRunsView;

        // Header badges
        TxtOsBadge.Text = PlatformEnv.OsDisplayLabel;
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        TxtVersionBadge.Text = ver is not null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "v1.0.0";
        TxtMachineName.Text = Environment.MachineName;

        // Host event bindings
        _host.StateChanged += OnHostStateChanged;
        _host.ToastRequested += OnHostToastRequested;
        _host.NavigateRequested += OnHostNavigateRequested;
        _host.OpenProjectWorkspaceRequested += OnHostOpenProjectWorkspaceRequested;
        _host.OpenNewProjectRequested += OnHostOpenNewProjectRequested;
        _host.OpenCloneRepoRequested += OnHostOpenCloneRepoRequested;
        _host.OpenOnboardingRequested += OnHostOpenOnboardingRequested;
        _host.OperationDrawerRevealRequested += OnHostOperationDrawerRevealRequested;
        _host.Operations.OperationsChanged += OnOperationsChanged;
        _host.Operations.OperationOutputLine += OnOperationOutputLine;

        // Global keyboard shortcuts (Ctrl+K Command Palette, Ctrl+J Live Ops Drawer, Esc dismiss)
        AddHandler(KeyDownEvent, OnGlobalKeyDown, RoutingStrategies.Tunnel);

        Activated += (_, _) =>
        {
            _isWindowActive = true;
            _meridianView.SetVisibilityActive(_activeTab == "meridian");
        };
        Deactivated += (_, _) =>
        {
            _isWindowActive = false;
            _meridianView.SetVisibilityActive(false);
        };
        Closed += OnWindowClosed;

        // Load cached OSV advisories immediately (zero network until user clicks Scan OSV)
        _osvAdvisories = _host.Osv.LoadCached(_host.Cache);
        UpdateOsvBadgeCount();

        Opened += async (_, _) =>
        {
            await RefreshWorkspaceAsync();
            bool forceOnboarding = Program.StartupArgs.Any(a => a.Equals("--onboarding", StringComparison.OrdinalIgnoreCase));
            if (forceOnboarding || _host.Db.ShouldShowFirstRunOnboarding())
            {
                await OpenOnboardingWizardAsync();
            }
        };
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _meridianView.SetVisibilityActive(false);
        _host.StateChanged -= OnHostStateChanged;
        _host.ToastRequested -= OnHostToastRequested;
        _host.NavigateRequested -= OnHostNavigateRequested;
        _host.OpenProjectWorkspaceRequested -= OnHostOpenProjectWorkspaceRequested;
        _host.OpenNewProjectRequested -= OnHostOpenNewProjectRequested;
        _host.OpenCloneRepoRequested -= OnHostOpenCloneRepoRequested;
        _host.OpenOnboardingRequested -= OnHostOpenOnboardingRequested;
        _host.OperationDrawerRevealRequested -= OnHostOperationDrawerRevealRequested;
        _host.Operations.OperationsChanged -= OnOperationsChanged;
        _host.Operations.OperationOutputLine -= OnOperationOutputLine;
        _host.AsyncPermissionPrompter = null;
        _host.Operations.CancelAllRunning();
    }

    private static SolidColorBrush BrushFromHex(string hex)
    {
        try { return new SolidColorBrush(Color.Parse(hex)); }
        catch { return new SolidColorBrush(Color.Parse("#74A1C8")); }
    }

    private void ShowToast(string message, string kind = "info")
    {
        Dispatcher.UIThread.Post(() =>
        {
            TxtStatusToast.Text = message;
            TxtStatusToast.Foreground = kind switch
            {
                "success" => _semSuccess,
                "warning" => _semWarning,
                "danger" => _semDanger,
                _ => _accentMeridian
            };
        });
    }

    // ==================== DEADLOCK-FREE ASYNC PERMISSION PROMPT ====================

    private Task<PermissionPromptOutcome> ShowPermissionDialogAsync(PermissionPromptRequest request)
    {
        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var dlg = new PermissionPromptDialog(request);
            return await dlg.ShowDialog<PermissionPromptOutcome>(this);
        });
    }

    // ==================== GLOBAL SHORTCUTS & HOST EVENTS ====================

    private void OnGlobalKeyDown(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (ctrl && e.Key == Key.K)
        {
            e.Handled = true;
            _ = OpenCommandPaletteAsync();
            return;
        }
        if (ctrl && e.Key == Key.J)
        {
            e.Handled = true;
            OpsDrawer.IsVisible = !OpsDrawer.IsVisible;
            if (OpsDrawer.IsVisible) RefreshDrawerSummary();
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (OpsDrawer.IsVisible)
            {
                OpsDrawer.IsVisible = false;
                e.Handled = true;
            }
            else if (OsvFindingsCard.IsVisible)
            {
                OsvFindingsCard.IsVisible = false;
                BtnToggleOsvDrawer.IsChecked = false;
                e.Handled = true;
            }
        }
    }

    private void OnHostStateChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_selectedRepo is not null)
                _selectedRepo = _host.FindProject(_selectedRepo.FullPath);
            _selectedRepo ??= _host.Projects.FirstOrDefault(p => !p.IsArchived);

            if (_workspaceView is not null && _host.ActiveProject is not null)
                _workspaceView.UpdateProject(_host.ActiveProject);

            RenderDashboard();
            RenderRepoFilterChips();
            RenderRepoList();
            RenderRepoInspector();
            UpdateFooterSummary();

            if (_activeTab == "conversations") _conversationsView.RefreshView();
            else if (_activeTab == "mlruns") _mlRunsView.RefreshView();
            else if (_activeTab == "audit") RefreshAuditList();
            else if (_activeTab == "settings") LoadSettingsView();
            else if (_activeTab == "intelligence" && !_isRepoVizMode)
            {
                _ecosystemSnapshot = null;
                RebuildEcosystemGraph();
            }
        });
    }

    private void OnHostToastRequested(string message, string kind) => ShowToast(message, kind);

    private void OnHostNavigateRequested(string route, string? tab)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var normalized = (route ?? "").Trim().ToLowerInvariant() switch
            {
                "dashboard" or "home" => "dashboard",
                "repos" or "repositories" => "repos",
                "conversations" or "chats" or "ag" => "conversations",
                "mlruns" or "ml" or "runs" => "mlruns",
                "operations" or "ops" => "operations",
                "meridian" or "doctor" or "telemetry" => "meridian",
                "intelligence" or "graph" or "deps" => "intelligence",
                "audit" => "audit",
                "settings" => "settings",
                _ => "dashboard"
            };
            SwitchTab(normalized);
            if (normalized == "meridian" && !string.IsNullOrWhiteSpace(tab))
            {
                int deckIdx = tab.ToLowerInvariant() switch
                {
                    "python" or "envs" or "pyenvs" => 1,
                    "kaggle" or "ml" => 2,
                    "toolchain" or "cache" => 3,
                    _ => 0
                };
                _meridianView.SelectDeck(deckIdx);
            }
        });
    }

    private void OnHostOpenProjectWorkspaceRequested(ProjectInfo project, string? initialTab)
    {
        Dispatcher.UIThread.Post(() => OpenProjectWorkspace(project, initialTab));
    }

    private void OnHostOpenNewProjectRequested() => Dispatcher.UIThread.Post(() => _ = OpenNewProjectDialogAsync());
    private void OnHostOpenCloneRepoRequested(string? scope) => Dispatcher.UIThread.Post(() => _ = OpenCloneRepoDialogAsync(scope));
    private void OnHostOpenOnboardingRequested() => Dispatcher.UIThread.Post(() => _ = OpenOnboardingWizardAsync());

    private void OnHostOperationDrawerRevealRequested(string commandId)
    {
        Dispatcher.UIThread.Post(() =>
        {
            OpsDrawer.IsVisible = true;
            RefreshDrawerSummary();
        });
    }

    // ==================== LIVE OPERATIONS DRAWER ====================

    private void OnOperationsChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            int running = _host.Operations.GetRunningCount();
            BadgeRunningOps.IsVisible = running > 0;
            TxtRunningOpsCount.Text = running.ToString();
            RefreshDrawerSummary();
        });
    }

    private void OnOperationOutputLine(string opId, string line)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_drawerOpId is null || !string.Equals(_drawerOpId, opId, StringComparison.Ordinal))
            {
                var latest = _host.Operations.GetOperations().FirstOrDefault();
                if (latest is not null && string.Equals(latest.Id, opId, StringComparison.Ordinal))
                {
                    _drawerOpId = opId;
                    _drawerBuf.Clear();
                    foreach (var l in latest.OutputLines)
                        _drawerBuf.AppendLine(l);
                    TxtDrawerOutput.Text = _drawerBuf.ToString();
                    TxtDrawerOutput.CaretIndex = TxtDrawerOutput.Text.Length;
                    return;
                }
                return;
            }

            _drawerBuf.AppendLine(line);
            if (_drawerBuf.Length > 40_000)
                _drawerBuf.Remove(0, _drawerBuf.Length - 28_000);
            TxtDrawerOutput.Text = _drawerBuf.ToString();
            TxtDrawerOutput.CaretIndex = TxtDrawerOutput.Text.Length;
        });
    }

    private void RefreshDrawerSummary()
    {
        var ops = _host.Operations.GetOperations();
        var activeOrLatest = ops.FirstOrDefault(o => o.IsActive) ?? ops.FirstOrDefault();
        if (activeOrLatest is null)
        {
            TxtDrawerTitle.Text = "Live Operations Drawer";
            TxtDrawerStatus.Text = "No tracked operations yet";
            BtnDrawerCancel.IsVisible = false;
            return;
        }

        bool switched = !string.Equals(_drawerOpId, activeOrLatest.Id, StringComparison.Ordinal);
        _drawerOpId = activeOrLatest.Id;
        TxtDrawerTitle.Text = $"{activeOrLatest.DisplayName} · {activeOrLatest.Target}";
        TxtDrawerStatus.Text = $"{activeOrLatest.State} — {activeOrLatest.StatusMessage}";
        BtnDrawerCancel.IsVisible = activeOrLatest.IsActive;

        if (switched)
        {
            _drawerBuf.Clear();
            foreach (var l in activeOrLatest.OutputLines)
                _drawerBuf.AppendLine(l);
            TxtDrawerOutput.Text = _drawerBuf.ToString();
            TxtDrawerOutput.CaretIndex = TxtDrawerOutput.Text.Length;
        }
    }

    private void OnToggleOpsDrawerClick(object? sender, RoutedEventArgs e)
    {
        OpsDrawer.IsVisible = !OpsDrawer.IsVisible;
        if (OpsDrawer.IsVisible) RefreshDrawerSummary();
    }

    private void OnCloseOpsDrawerClick(object? sender, RoutedEventArgs e) => OpsDrawer.IsVisible = false;

    private void OnDrawerCancelClick(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_drawerOpId))
            _host.Operations.Cancel(_drawerOpId);
    }

    private void OnOpenOperationsFromDrawerClick(object? sender, RoutedEventArgs e)
    {
        OpsDrawer.IsVisible = false;
        SwitchTab("operations");
    }

    // ==================== DIALOG LAUNCHERS ====================

    private void OnOpenCommandPaletteClick(object? sender, RoutedEventArgs e) => _ = OpenCommandPaletteAsync();
    private void OnNewProjectClick(object? sender, RoutedEventArgs e) => _ = OpenNewProjectDialogAsync();
    private void OnCloneRepoClick(object? sender, RoutedEventArgs e) => _ = OpenCloneRepoDialogAsync(null);
    private void OnLaunchSetupWizardClick(object? sender, RoutedEventArgs e) => _ = OpenOnboardingWizardAsync();

    private void OnMorningSyncClick(object? sender, RoutedEventArgs e)
    {
        _ = _host.ExecuteCommandAsync("workspace.morning-sync");
    }

    private async Task OpenCommandPaletteAsync()
    {
        if (_modalOpen) return;
        _modalOpen = true;
        try
        {
            var dlg = new CommandPaletteDialog(_host);
            await dlg.ShowDialog(this);
        }
        finally { _modalOpen = false; }
    }

    private async Task OpenNewProjectDialogAsync()
    {
        if (_modalOpen) return;
        _modalOpen = true;
        try
        {
            var dlg = new NewProjectDialog(_host);
            await dlg.ShowDialog(this);
            if (!string.IsNullOrWhiteSpace(dlg.CreatedPath))
            {
                await RefreshWorkspaceAsync();
                var created = _host.FindProject(dlg.CreatedPath);
                if (created is not null)
                    OpenProjectWorkspace(created, "Git");
            }
        }
        finally { _modalOpen = false; }
    }

    private async Task OpenCloneRepoDialogAsync(string? scope)
    {
        if (_modalOpen) return;
        _modalOpen = true;
        try
        {
            var dlg = new CloneRepoDialog(_host, scope);
            await dlg.ShowDialog(this);
            if (!string.IsNullOrWhiteSpace(dlg.ClonedPath))
            {
                await RefreshWorkspaceAsync();
                var cloned = _host.FindProject(dlg.ClonedPath);
                if (cloned is not null)
                    OpenProjectWorkspace(cloned, "Git");
            }
        }
        finally { _modalOpen = false; }
    }

    private async Task OpenOnboardingWizardAsync()
    {
        if (_modalOpen) return;
        _modalOpen = true;
        try
        {
            var dlg = new OnboardingWizardDialog(_host);
            await dlg.ShowDialog(this);
            LoadSettingsView();
        }
        finally { _modalOpen = false; }
    }

    private async Task OpenCreateScopedVenvDialogAsync(ProjectInfo repo)
    {
        if (_modalOpen) return;
        _modalOpen = true;
        try
        {
            var dlg = new CreateScopedVenvDialog(_host, repo);
            await dlg.ShowDialog(this);
        }
        finally { _modalOpen = false; }
    }

    // ==================== NAVIGATION ====================

    private void OnNavClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
            SwitchTab(tag);
    }

    private void OnGoToReposClick(object? sender, RoutedEventArgs e) => SwitchTab("repos");

    private void OpenProjectWorkspace(ProjectInfo project, string? initialTab = null)
    {
        _selectedRepo = project;
        _host.SetActiveContext("ProjectWorkspace", project);

        _workspaceView = new ProjectWorkspaceView(
            _host,
            project,
            initialTab: initialTab,
            onBack: () => SwitchTab("repos"),
            onExploreFiles: repo => _ = OpenRepoVisualizerAsync(repo));
        PanelProjectWorkspace.Content = _workspaceView;
        SwitchTab("workspace");
    }

    private void SwitchTab(string tag)
    {
        _activeTab = tag;
        var routeName = tag switch
        {
            "dashboard" => "Dashboard",
            "repos" => "Repositories",
            "workspace" => "ProjectWorkspace",
            "conversations" => "Conversations",
            "mlruns" => "MlRuns",
            "operations" => "Operations",
            "meridian" => "Meridian",
            "intelligence" => "Intelligence",
            "audit" => "Audit",
            "settings" => "Settings",
            _ => "Dashboard"
        };
        _host.SetActiveContext(routeName, tag == "workspace" ? _selectedRepo : _host.ActiveProject);

        PanelDashboard.IsVisible = tag == "dashboard";
        PanelRepos.IsVisible = tag == "repos";
        PanelProjectWorkspace.IsVisible = tag == "workspace";
        PanelConversations.IsVisible = tag == "conversations";
        PanelMlRuns.IsVisible = tag == "mlruns";
        PanelOperations.IsVisible = tag == "operations";
        PanelMeridian.IsVisible = tag == "meridian";
        PanelIntelligence.IsVisible = tag == "intelligence";
        PanelAudit.IsVisible = tag == "audit";
        PanelSettings.IsVisible = tag == "settings";

        SetNavActive(NavDashboard, tag == "dashboard");
        SetNavActive(NavRepos, tag is "repos" or "workspace");
        SetNavActive(NavConversations, tag == "conversations");
        SetNavActive(NavMlRuns, tag == "mlruns");
        SetNavActive(NavOperations, tag == "operations");
        SetNavActive(NavMeridian, tag == "meridian");
        SetNavActive(NavIntelligence, tag == "intelligence");
        SetNavActive(NavAudit, tag == "audit");
        SetNavActive(NavSettings, tag == "settings");

        _meridianView.SetVisibilityActive(_isWindowActive && tag == "meridian");

        switch (tag)
        {
            case "conversations":
                _conversationsView.RefreshView();
                break;
            case "mlruns":
                _mlRunsView.RefreshView();
                break;
            case "meridian":
                _meridianView.RefreshView();
                break;
            case "intelligence":
                if (_isRepoVizMode && _repoVizSnapshot is not null)
                    RenderRepoVisualizer();
                else if (_ecosystemSnapshot is null)
                    RebuildEcosystemGraph();
                else
                    RenderEcosystemGraph();
                break;
            case "audit":
                RefreshAuditList();
                break;
            case "settings":
                LoadSettingsView();
                break;
        }
    }

    private static void SetNavActive(Button btn, bool active)
    {
        btn.Classes.Clear();
        btn.Classes.Add(active ? "nav-active" : "nav");
    }

    // ==================== WORKSPACE SCAN ====================

    private async void OnSyncWorkspaceClick(object? sender, RoutedEventArgs e)
    {
        await RefreshWorkspaceAsync();
    }

    private async Task RefreshWorkspaceAsync()
    {
        BtnSyncWorkspace.IsEnabled = false;
        ShowToast("Scanning workspace…");
        try
        {
            await _host.RefreshAllAsync(silent: false);
        }
        catch (Exception ex)
        {
            ShowToast($"Scan error: {ex.Message}", "danger");
        }
        finally
        {
            BtnSyncWorkspace.IsEnabled = true;
        }
    }

    private void UpdateFooterSummary()
    {
        var health = _host.Health;
        if (health is null)
        {
            TxtFooterSummary.Text = $"{_host.Projects.Count} repos";
            return;
        }

        var drive = health.Drives.FirstOrDefault();
        var driveText = drive is not null ? $" · {drive.DriveLetter} {drive.FreeGb:F0}GB free" : "";
        TxtFooterSummary.Text = $"RAM {health.RamUsedPercent:F0}%{driveText}";
    }

    // ==================== 1. FORGE DASHBOARD ====================

    private void RenderDashboard()
    {
        var active = _host.Projects.Where(p => !p.IsArchived).ToList();
        var dirtyCount = active.Count(p => p.Git.DirtyCount > 0);
        var openTasks = _host.Db.GetTotalOpenTaskCount();

        TxtKpiRepos.Text = active.Count.ToString();
        TxtKpiDirty.Text = dirtyCount.ToString();
        TxtKpiTasks.Text = openTasks.ToString();
        TxtKpiPackages.Text = _host.CachedPrimaryVenvPackageCount.ToString();
        TxtKpiCache.Text = _host.CacheReport is not null ? FormatMb(_host.CacheReport.TotalReclaimableBytes) : "…";
        TxtDashboardSubtitle.Text = $"{PlatformEnv.OsDisplayLabel} · {_host.Config.DevRoot}";

        // Dynamic hardware cards: RAM + every fixed drive + GPU
        HardwareCardsPanel.Children.Clear();
        var health = _host.Health;
        if (health is not null)
        {
            HardwareCardsPanel.Children.Add(BuildTelemetryCard(
                "PHYSICAL RAM",
                $"{health.RamUsedPercent:F1}%",
                $"{health.RamUsedGb:F1} / {health.RamTotalGb:F1} GB used",
                health.RamUsedPercent,
                health.RamUsedPercent >= 85 ? _semDanger : health.RamUsedPercent >= 75 ? _semWarning : _accentMeridian));

            foreach (var d in health.Drives)
            {
                var color = d.UsedPercent >= 90 ? _semDanger : d.UsedPercent >= 80 ? _semWarning : _accentVector;
                HardwareCardsPanel.Children.Add(BuildTelemetryCard(
                    d.DisplayLabel.ToUpperInvariant(),
                    $"{d.FreeGb:F0} GB free",
                    $"{d.UsedPercent:F1}% used of {d.TotalGb:F0} GB",
                    d.UsedPercent,
                    color));
            }

            var gpu = health.Gpu;
            var gpuVal = gpu.Available && gpu.MemoryTotalMb > 0
                ? $"{gpu.UtilizationPercent}% util"
                : gpu.Available ? "Active" : "Integrated";
            var gpuSub = gpu.Available && gpu.MemoryTotalMb > 0
                ? $"{gpu.ShortName} · {gpu.MemoryUsedMb}/{gpu.MemoryTotalMb} MB"
                : gpu.ShortName;
            HardwareCardsPanel.Children.Add(BuildTelemetryCard(
                "GPU ACCELERATOR",
                gpuVal,
                gpuSub,
                gpu.Available ? gpu.MemoryUsedPercent : 0,
                gpu.Available ? _accentForge : _textMuted));
        }

        // Top 6 recently committed repos (Forge cards; click opens full 5-tab Vector Project Workspace)
        RecentReposPanel.Children.Clear();
        var recent = active
            .OrderByDescending(p => p.IsPinned)
            .ThenByDescending(p => p.Git.LastCommitUtc ?? p.LastOpenedUtc ?? DateTime.MinValue)
            .ThenByDescending(p => p.Git.DirtyCount)
            .Take(6)
            .ToList();

        foreach (var repo in recent)
            RecentReposPanel.Children.Add(BuildRecentRepoCard(repo));

        if (recent.Count == 0)
        {
            RecentReposPanel.Children.Add(new TextBlock
            {
                Text = "No repositories discovered under the configured DevRoot.",
                Foreground = _textMuted,
                FontSize = 12
            });
        }

        // Doctor signals summary
        DashboardDoctorList.Children.Clear();
        if (health is not null)
        {
            TxtDoctorSummaryBadge.Text = $"{health.PassCount} pass · {health.WarnCount} warn · {health.FailCount} fail";
            var topSignals = health.Checks
                .OrderByDescending(c => c.Severity == DoctorSeverity.Fail ? 2 : c.Severity == DoctorSeverity.Warn ? 1 : 0)
                .Take(5);
            foreach (var check in topSignals)
                DashboardDoctorList.Children.Add(BuildDoctorRow(check));
        }
    }

    private static string FormatMb(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F1} GB";
        return $"{bytes / (1024.0 * 1024):F0} MB";
    }

    private Border BuildTelemetryCard(string title, string headline, string subtitle, double percent, IBrush accent)
    {
        var barFill = Math.Clamp(percent, 0, 100);
        var card = new Border
        {
            Width = 225,
            Margin = new Thickness(0, 0, 12, 12),
            Background = _bgRaised,
            BorderBrush = _borderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(13)
        };

        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            Foreground = _textMuted,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        stack.Children.Add(new TextBlock
        {
            Text = headline,
            FontSize = 20,
            FontWeight = FontWeight.Bold,
            Foreground = _textPrimary
        });
        stack.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 11,
            Foreground = _textSecondary,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        stack.Children.Add(new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = barFill,
            Height = 5,
            Foreground = accent,
            Background = _bgSunken
        });

        card.Child = stack;
        return card;
    }

    private Border BuildRecentRepoCard(ProjectInfo repo)
    {
        var cluster = _host.ResolveCluster(repo.EffectivePrimaryClusterId);
        var clusterBrush = BrushFromHex(cluster.ColorHex);

        var card = new Border
        {
            Width = 315,
            Margin = new Thickness(0, 0, 12, 12),
            Background = _bgRaised,
            BorderBrush = _borderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(13),
            Cursor = new Cursor(StandardCursorType.Hand)
        };

        var stack = new StackPanel { Spacing = 6 };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 7 };
        header.Children.Add(new Border
        {
            Width = 7,
            Height = 7,
            CornerRadius = new CornerRadius(4),
            Background = clusterBrush,
            VerticalAlignment = VerticalAlignment.Center
        });

        var nameBlock = new TextBlock
        {
            Text = (repo.IsPinned ? "★ " : "") + repo.Name,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = _textPrimary,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(nameBlock, 1);
        header.Children.Add(nameBlock);

        var badgeText = repo.Git.DirtyCount > 0 ? $"{repo.Git.DirtyCount} dirty" : "clean";
        var badge = new Border
        {
            Background = _bgSunken,
            BorderBrush = repo.Git.DirtyCount > 0 ? _semWarning : _semSuccess,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2)
        };
        badge.Child = new TextBlock
        {
            Text = badgeText,
            FontSize = 10,
            Foreground = repo.Git.DirtyCount > 0 ? _semWarning : _semSuccess
        };
        Grid.SetColumn(badge, 2);
        header.Children.Add(badge);
        stack.Children.Add(header);

        var meta = repo.Git.IsGitRepo
            ? $"{repo.Git.Branch} · {repo.Git.ShortSha} · {cluster.Name}"
            : cluster.Name;
        stack.Children.Add(new TextBlock
        {
            Text = meta,
            FontSize = 11,
            Foreground = _textSecondary,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
        var btnWs = new Button { Content = "Workspace", FontSize = 11, Padding = new Thickness(8, 3) };
        btnWs.Classes.Add("secondary");
        btnWs.Click += (_, ev) => { ev.Handled = true; _host.RequestOpenProject(repo, "Git"); };

        var btnTerm = new Button { Content = "Term", FontSize = 11, Padding = new Thickness(8, 3) };
        btnTerm.Classes.Add("ghost");
        btnTerm.Click += (_, ev) => { ev.Handled = true; ShowToast(AppLauncher.OpenInTerminal(repo.FullPath).Message); };

        var btnCode = new Button { Content = "Code", FontSize = 11, Padding = new Thickness(8, 3) };
        btnCode.Classes.Add("ghost");
        btnCode.Click += (_, ev) => { ev.Handled = true; ShowToast(AppLauncher.OpenInVsCode(repo.FullPath).Message); };

        var btnFiles = new Button { Content = "✦ Files", FontSize = 11, Padding = new Thickness(8, 3) };
        btnFiles.Classes.Add("ghost");
        btnFiles.Click += (_, ev) => { ev.Handled = true; _ = OpenRepoVisualizerAsync(repo); };

        actions.Children.Add(btnWs);
        actions.Children.Add(btnTerm);
        actions.Children.Add(btnCode);
        actions.Children.Add(btnFiles);
        stack.Children.Add(actions);

        card.Child = stack;
        card.PointerPressed += (_, _) => _host.RequestOpenProject(repo, "Git");

        return card;
    }

    private Border BuildDoctorRow(DoctorCheckResult check)
    {
        var sevColor = check.Severity switch
        {
            DoctorSeverity.Pass => _semSuccess,
            DoctorSeverity.Warn => _semWarning,
            _ => _semDanger
        };

        var row = new Border
        {
            Background = _bgSunken,
            BorderBrush = _borderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7)
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,160,*"), ColumnSpacing = 10 };
        var pill = new Border
        {
            Background = _bgRaised,
            BorderBrush = sevColor,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1),
            Width = 46
        };
        pill.Child = new TextBlock
        {
            Text = check.Severity.ToString().ToUpperInvariant(),
            FontSize = 9,
            FontWeight = FontWeight.Bold,
            Foreground = sevColor,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        grid.Children.Add(pill);

        var name = new TextBlock
        {
            Text = check.Name,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = _textPrimary,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);

        var summary = new TextBlock
        {
            Text = check.Summary,
            FontSize = 11,
            Foreground = _textSecondary,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(summary, 2);
        grid.Children.Add(summary);

        row.Child = grid;
        return row;
    }

    // ==================== 2. REPOSITORIES & QUICK INSPECTOR ====================

    private void OnRepoSearchChanged(object? sender, TextChangedEventArgs e) => RenderRepoList();

    private void RenderRepoFilterChips()
    {
        RepoFilterChipsPanel.Children.Clear();
        AddFilterChip("All", "ALL");
        AddFilterChip("Dirty", "DIRTY");
        AddFilterChip("Pinned", "PINNED");
        foreach (var c in _host.Clusters)
            AddFilterChip(c.Name, $"cluster:{c.Id}");
    }

    private void AddFilterChip(string label, string key)
    {
        var active = _activeRepoFilter.Equals(key, StringComparison.OrdinalIgnoreCase);
        var btn = new Button
        {
            Content = label,
            FontSize = 11,
            Padding = new Thickness(10, 5),
            Background = active ? _accentForge : _bgRaised,
            Foreground = active ? BrushFromHex("#100F14") : _textSecondary,
            BorderBrush = active ? _accentForge : _borderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14)
        };
        btn.Click += (_, _) =>
        {
            _activeRepoFilter = key;
            RenderRepoFilterChips();
            RenderRepoList();
        };
        RepoFilterChipsPanel.Children.Add(btn);
    }

    private void RenderRepoList()
    {
        RepoListPanel.Children.Clear();
        var query = (TxtRepoSearch.Text ?? "").Trim();

        IEnumerable<ProjectInfo> filtered = _host.Projects.Where(p => !p.IsArchived);
        if (_activeRepoFilter == "DIRTY")
            filtered = filtered.Where(p => p.Git.DirtyCount > 0);
        else if (_activeRepoFilter == "PINNED")
            filtered = filtered.Where(p => p.IsPinned);
        else if (_activeRepoFilter.StartsWith("cluster:", StringComparison.OrdinalIgnoreCase))
        {
            var cid = _activeRepoFilter["cluster:".Length..];
            filtered = filtered.Where(p => p.EffectivePrimaryClusterId.Equals(cid, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrEmpty(query))
        {
            filtered = filtered.Where(p =>
                p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.Git.Branch.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.FullPath.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var repo in filtered)
        {
            bool selected = _selectedRepo is not null &&
                            _selectedRepo.FullPath.Equals(repo.FullPath, StringComparison.OrdinalIgnoreCase);
            var item = new Border
            {
                Background = selected ? BrushFromHex("#24222D") : _bgRaised,
                BorderBrush = selected ? _accentVector : _borderSubtle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(11, 8),
                Cursor = new Cursor(StandardCursorType.Hand)
            };

            var stack = new StackPanel { Spacing = 3 };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(new TextBlock
            {
                Text = (repo.IsPinned ? "★ " : "") + repo.Name,
                FontSize = 13,
                FontWeight = selected ? FontWeight.Bold : FontWeight.SemiBold,
                Foreground = _textPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            if (repo.Git.DirtyCount > 0)
            {
                var dirty = new TextBlock
                {
                    Text = $"● {repo.Git.DirtyCount}",
                    FontSize = 11,
                    Foreground = _semWarning
                };
                Grid.SetColumn(dirty, 1);
                row.Children.Add(dirty);
            }
            stack.Children.Add(row);

            var cluster = _host.ResolveCluster(repo.EffectivePrimaryClusterId);
            var sub = repo.Git.IsGitRepo ? $"{repo.Git.Branch} · {cluster.Name}" : cluster.Name;
            stack.Children.Add(new TextBlock
            {
                Text = sub,
                FontSize = 11,
                Foreground = _textMuted,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            item.Child = stack;
            item.PointerPressed += (_, ev) =>
            {
                _selectedRepo = repo;
                RenderRepoList();
                RenderRepoInspector();
                if (ev.ClickCount >= 2)
                    _host.RequestOpenProject(repo, "Git");
            };
            RepoListPanel.Children.Add(item);
        }

        if (RepoListPanel.Children.Count == 0)
        {
            RepoListPanel.Children.Add(new TextBlock
            {
                Text = "No matching repositories.",
                Foreground = _textMuted,
                FontSize = 12,
                Margin = new Thickness(8)
            });
        }
    }

    private void RenderRepoInspector()
    {
        RepoInspectorPanel.Children.Clear();
        if (_selectedRepo is null)
        {
            RepoInspectorPanel.Children.Add(new TextBlock
            {
                Text = "Select a repository from the list to inspect.",
                Foreground = _textMuted
            });
            return;
        }

        var repo = _selectedRepo;
        var isTrusted = repo.TrustState == ProjectTrustState.Trusted;

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        var titleStack = new StackPanel { Spacing = 2 };
        titleStack.Children.Add(new TextBlock
        {
            Text = repo.Name,
            FontSize = 20,
            FontWeight = FontWeight.Bold,
            Foreground = _textPrimary
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = repo.FullPath,
            FontSize = 11,
            Foreground = _textMuted,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        header.Children.Add(titleStack);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Top };
        var pinBtn = new Button { Content = repo.IsPinned ? "★ Pinned" : "☆ Pin", FontSize = 11 };
        pinBtn.Classes.Add(repo.IsPinned ? "secondary" : "ghost");
        pinBtn.Click += (_, _) => _host.TogglePin(repo);
        rightBtns.Children.Add(pinBtn);

        var trustBtn = new Button { Content = isTrusted ? "Trusted · Revoke" : "Untrusted · Trust", FontSize = 11 };
        trustBtn.Classes.Add(isTrusted ? "secondary" : "ghost");
        trustBtn.Click += (_, _) => _host.SetTrust(repo, isTrusted ? ProjectTrustState.Untrusted : ProjectTrustState.Trusted);
        rightBtns.Children.Add(trustBtn);

        Grid.SetColumn(rightBtns, 1);
        header.Children.Add(rightBtns);
        RepoInspectorPanel.Children.Add(header);

        // Quick Action Bar including full Vector Project Workspace launch
        var actionBar = new WrapPanel { Orientation = Orientation.Horizontal };
        AddActionButton(actionBar, "Open Vector Workspace →", "primary", () => _host.RequestOpenProject(repo, "Git"));
        AddActionButton(actionBar, "Explore Files ✦", "secondary", () => _ = OpenRepoVisualizerAsync(repo));
        AddActionButton(actionBar, "Scoped .venv", "secondary", () => _ = OpenCreateScopedVenvDialogAsync(repo));
        AddActionButton(actionBar, "Open Terminal", "ghost", () => ShowToast(AppLauncher.OpenInTerminal(repo.FullPath).Message));
        AddActionButton(actionBar, "Open VS Code", "ghost", () => ShowToast(AppLauncher.OpenInVsCode(repo.FullPath).Message));
        AddActionButton(actionBar, "Reveal Folder", "ghost", () => ShowToast(AppLauncher.RevealInExplorer(repo.FullPath).Message));
        RepoInspectorPanel.Children.Add(actionBar);

        var cluster = _host.ResolveCluster(repo.EffectivePrimaryClusterId);
        var metaCard = new Border
        {
            Background = _bgRaised,
            BorderBrush = _borderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14)
        };
        var metaStack = new StackPanel { Spacing = 6 };
        metaStack.Children.Add(BuildMetaLine("Cluster / Stack", $"{cluster.Name} ({repo.StackLabel})"));
        metaStack.Children.Add(BuildMetaLine("Branch", repo.Git.IsGitRepo ? $"{repo.Git.Branch} @ {repo.Git.ShortSha}" : "Not a Git repository"));
        metaStack.Children.Add(BuildMetaLine("Working Tree", repo.Git.IsGitRepo ? $"{repo.Git.DirtyCount} changed file(s)" : "—"));
        if (!string.IsNullOrWhiteSpace(repo.Git.LastCommitMessage))
            metaStack.Children.Add(BuildMetaLine("Last Commit", repo.Git.LastCommitMessage));
        metaStack.Children.Add(BuildMetaLine("Governance", $"{repo.Governance.ScorePercent}%"));
        metaCard.Child = metaStack;
        RepoInspectorPanel.Children.Add(metaCard);

        // Quick Tasks
        RepoInspectorPanel.Children.Add(new TextBlock
        {
            Text = "Repository Tasks",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = _textPrimary,
            Margin = new Thickness(0, 6, 0, 0)
        });

        var addRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        var taskInput = new TextBox { Watermark = "Add a quick task for this repository…" };
        var btnAddTask = new Button { Content = "+ Add" };
        btnAddTask.Classes.Add("primary");
        btnAddTask.Click += (_, _) =>
        {
            var title = (taskInput.Text ?? "").Trim();
            if (string.IsNullOrEmpty(title)) return;
            _host.Db.AddProjectTask(repo.FullPath, title);
            taskInput.Text = "";
            RenderDashboard();
            RenderRepoInspector();
        };
        addRow.Children.Add(taskInput);
        Grid.SetColumn(btnAddTask, 1);
        addRow.Children.Add(btnAddTask);
        RepoInspectorPanel.Children.Add(addRow);

        var tasks = _host.Db.GetProjectTasks(repo.FullPath);
        if (tasks.Count == 0)
        {
            RepoInspectorPanel.Children.Add(new TextBlock { Text = "No tasks yet.", Foreground = _textMuted, FontSize = 12 });
        }
        else
        {
            var taskList = new StackPanel { Spacing = 5 };
            foreach (var t in tasks)
            {
                var cb = new CheckBox
                {
                    Content = t.Title,
                    IsChecked = t.IsCompleted,
                    Foreground = t.IsCompleted ? _textMuted : _textPrimary
                };
                var taskId = t.Id;
                cb.IsCheckedChanged += (_, _) =>
                {
                    _host.Db.ToggleProjectTask(taskId, cb.IsChecked == true);
                    RenderDashboard();
                    RenderRepoInspector();
                };
                taskList.Children.Add(cb);
            }
            RepoInspectorPanel.Children.Add(taskList);
        }
    }

    private static void AddActionButton(WrapPanel panel, string label, string styleClass, Action onClick)
    {
        var btn = new Button { Content = label, Margin = new Thickness(0, 0, 8, 8) };
        btn.Classes.Add(styleClass);
        btn.Click += (_, _) => onClick();
        panel.Children.Add(btn);
    }

    private Grid BuildMetaLine(string label, string value)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("120,*") };
        g.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = _textMuted });
        var val = new TextBlock
        {
            Text = value,
            FontSize = 12,
            Foreground = _textPrimary,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(val, 1);
        g.Children.Add(val);
        return g;
    }

    // ==================== 6. AUDIT LOG ====================

    private void OnAuditSearchChanged(object? sender, TextChangedEventArgs e) => RefreshAuditList();
    private void OnRefreshAuditClick(object? sender, RoutedEventArgs e) => RefreshAuditList();

    private void RefreshAuditList()
    {
        AuditListPanel.Children.Clear();
        var search = (TxtAuditSearch.Text ?? "").Trim();
        var entries = _host.Db.ReadAuditLog(150, string.IsNullOrEmpty(search) ? null : search);

        if (entries.Count == 0)
        {
            AuditListPanel.Children.Add(new TextBlock
            {
                Text = "No audit entries found.",
                Foreground = _textMuted,
                FontSize = 12,
                Margin = new Thickness(10)
            });
            return;
        }

        foreach (var entry in entries)
        {
            var row = new Border
            {
                Background = _bgRaised,
                BorderBrush = _borderSubtle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7)
            };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("130,150,*,Auto"), ColumnSpacing = 10 };
            grid.Children.Add(new TextBlock
            {
                Text = entry.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                FontSize = 11,
                Foreground = _textMuted
            });
            var cmd = new TextBlock
            {
                Text = entry.CommandId,
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = _accentVector,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(cmd, 1);
            grid.Children.Add(cmd);

            var summary = new TextBlock
            {
                Text = $"{entry.Target} — {entry.SummaryRedacted}",
                FontSize = 11,
                Foreground = _textSecondary,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(summary, 2);
            grid.Children.Add(summary);

            var outcome = new TextBlock
            {
                Text = entry.Outcome,
                FontSize = 10,
                FontWeight = FontWeight.Bold,
                Foreground = entry.ExitCode == 0 ? _semSuccess : _semWarning
            };
            Grid.SetColumn(outcome, 3);
            grid.Children.Add(outcome);

            row.Child = grid;
            AuditListPanel.Children.Add(row);
        }
    }

    // ==================== 7. SETTINGS, CLUSTERS, TRUST BOUNDARY ====================

    private void LoadSettingsView()
    {
        _loadingSettings = true;
        try
        {
            TxtSettingDevRoot.Text = _host.Config.DevRoot;
            TxtSettingVaultsRoot.Text = _host.Config.VaultsRoot;

            var mode = _host.Db.GetGitIdentityMode();
            RadioGitGsw.IsChecked = mode == GitIdentityMode.Gsw;
            RadioGitNative.IsChecked = mode == GitIdentityMode.NativeGcm;

            RenderSettingsClusters();
            RenderSettingsConnectors();
            RenderSettingsTrustList();
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    private void RenderSettingsClusters()
    {
        SettingsClustersPanel.Children.Clear();
        foreach (var c in _host.Clusters)
        {
            var pill = new Border
            {
                Background = _bgRaised,
                BorderBrush = BrushFromHex(c.ColorHex),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(10, 4),
                Margin = new Thickness(0, 0, 8, 8)
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Background = BrushFromHex(c.ColorHex)
            });
            row.Children.Add(new TextBlock
            {
                Text = $"{c.Name} ({c.DefaultSubdir})",
                FontSize = 11,
                Foreground = _textPrimary
            });
            if (!c.IsBuiltIn)
            {
                var delBtn = new Button { Content = "✕", FontSize = 9, Padding = new Thickness(4, 0) };
                delBtn.Classes.Add("ghost");
                var cid = c.Id;
                delBtn.Click += (_, _) =>
                {
                    var (ok, msg) = _host.Db.DeleteCluster(cid);
                    _host.ReloadClusters();
                    ShowToast(msg, ok ? "info" : "warning");
                };
                row.Children.Add(delBtn);
            }
            pill.Child = row;
            SettingsClustersPanel.Children.Add(pill);
        }
    }

    private void OnAddClusterClick(object? sender, RoutedEventArgs e)
    {
        var name = (TxtNewClusterName.Text ?? "").Trim();
        var color = (TxtNewClusterColor.Text ?? "").Trim();
        var subdir = (TxtNewClusterSubdir.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowToast("Enter a cluster name.", "warning");
            return;
        }
        if (string.IsNullOrWhiteSpace(color)) color = "#74A1C8";
        if (string.IsNullOrWhiteSpace(subdir)) subdir = "systems";

        var (ok, msg, _) = _host.Db.UpsertCluster(name, color, subdir);
        if (ok)
        {
            TxtNewClusterName.Text = "";
            TxtNewClusterColor.Text = "";
            TxtNewClusterSubdir.Text = "";
            _host.ReloadClusters();
        }
        ShowToast(msg, ok ? "success" : "warning");
    }

    private void RenderSettingsConnectors()
    {
        ConnectorsListPanel.Children.Clear();
        _host.RefreshConnectors();
        foreach (var conn in _host.Connectors)
        {
            var row = new Border
            {
                Background = _bgRaised,
                BorderBrush = _borderSubtle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(12, 9)
            };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
            var cb = new CheckBox
            {
                IsChecked = conn.UserEnabled,
                VerticalAlignment = VerticalAlignment.Center
            };
            var id = conn.Id;
            cb.IsCheckedChanged += (_, _) =>
            {
                if (_loadingSettings) return;
                _host.SetConnectorEnabled(id, cb.IsChecked == true);
            };
            grid.Children.Add(cb);

            var info = new StackPanel { Spacing = 2 };
            info.Children.Add(new TextBlock
            {
                Text = $"{conn.Name} · {conn.Status}",
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = _textPrimary
            });
            info.Children.Add(new TextBlock
            {
                Text = conn.StatusSummary,
                FontSize = 11,
                Foreground = _textSecondary,
                TextWrapping = TextWrapping.Wrap
            });
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);

            row.Child = grid;
            ConnectorsListPanel.Children.Add(row);
        }
    }

    private void OnTrustSearchChanged(object? sender, TextChangedEventArgs e) => RenderSettingsTrustList();

    private void RenderSettingsTrustList()
    {
        SettingsTrustListPanel.Children.Clear();
        var q = (TxtTrustSearch.Text ?? "").Trim();
        var list = _host.Projects
            .Where(p => !p.IsArchived && (string.IsNullOrEmpty(q) || p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var repo in list)
        {
            bool trusted = repo.TrustState == ProjectTrustState.Trusted;
            var row = new Border
            {
                Background = _bgSunken,
                BorderBrush = _borderSubtle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6)
            };
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
            g.Children.Add(new TextBlock
            {
                Text = $"{repo.Name}  ·  {repo.FullPath}",
                FontSize = 11,
                Foreground = _textPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var btn = new Button
            {
                Content = trusted ? "Trusted" : "Untrusted",
                FontSize = 10,
                Padding = new Thickness(8, 3)
            };
            btn.Classes.Add(trusted ? "secondary" : "ghost");
            btn.Click += (_, _) => _host.SetTrust(repo, trusted ? ProjectTrustState.Untrusted : ProjectTrustState.Trusted);
            Grid.SetColumn(btn, 1);
            g.Children.Add(btn);
            row.Child = g;
            SettingsTrustListPanel.Children.Add(row);
        }
    }

    private async void OnApplyPathsClick(object? sender, RoutedEventArgs e)
    {
        var (okDev, normDev, errDev) = OnboardingService.ValidateWorkspacePath(TxtSettingDevRoot.Text);
        if (!okDev || string.IsNullOrEmpty(normDev))
        {
            TxtSettingsFeedback.Foreground = _semDanger;
            TxtSettingsFeedback.Text = errDev ?? "Invalid DevRoot path.";
            return;
        }

        _host.Db.SetConfiguredDevRoot(normDev);
        var vaults = (TxtSettingVaultsRoot.Text ?? "").Trim();
        if (!string.IsNullOrEmpty(vaults))
            _host.Db.SetConfiguredVaultsRoot(vaults);

        TxtSettingsFeedback.Foreground = _semSuccess;
        TxtSettingsFeedback.Text = "Saved — rescanning workspace…";
        await _host.ReloadAfterOnboardingAsync();
        TxtSettingsFeedback.Text = $"Saved & synced {_host.Projects.Count} repos.";
    }

    private void OnGitModeChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        var mode = RadioGitNative.IsChecked == true ? GitIdentityMode.NativeGcm : GitIdentityMode.Gsw;
        _host.SetGitIdentityMode(mode);
    }
}
