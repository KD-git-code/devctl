using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.Infrastructure;
using DevCtl.UI.Controls;
using DevCtl.UI.Motion;
using DevCtl.UI.Themes;
using DevCtl.UI.Themes.Observatory;
using DevCtl.UI.Windows;

namespace DevCtl.UI;

public partial class MainWindow : Window
{
    private readonly DevCtlConfig _config = DevCtlConfig.CreateDefault();
    private readonly DevCtlStateStore _stateStore = App.StateStore;
    private readonly GitInspector _git = new();

    private IReadOnlyList<ProjectInfo> _allProjects = Array.Empty<ProjectInfo>();
    private IReadOnlyList<AntigravityConversation> _allConvs = Array.Empty<AntigravityConversation>();
    private IReadOnlyList<MlBridgeRunInfo> _allMlRuns = Array.Empty<MlBridgeRunInfo>();
    private SystemHealthSnapshot? _lastHealth;

    private string _activeView = "Overview";
    private string _activeStackFilter = "ALL";
    private string _activeConvFilter = "ALL";
    private string _activeSort = "smart";
    private string _activeInspTab = "Git";
    private bool _sidebarCollapsed;
    private bool _inspectorOpen;
    private bool _isInitialized;
    private ProjectInfo? _selectedProject;

    public MainWindow()
    {
        InitializeComponent();
        _isInitialized = true;

        var st = _stateStore.Load();
        _sidebarCollapsed = st.SidebarCollapsed;
        ApplySidebarState();
        ChkAnimations.IsChecked = st.AnimationsEnabled;

        ThemeManager.ThemeChanged += OnThemeChanged;
        Loaded += async (_, _) =>
        {
            WindowBackdrop.Apply(this, dark: !ThemeManager.Current.Info.IsLight);
            ApplyObservatoryChrome(ThemeManager.IsObservatoryActive);
            RenderSettingsView();
            await RefreshAllAsync(silent: true);
        };
    }

    private void OnThemeChanged(ThemePalette palette)
    {
        WindowBackdrop.Apply(this, dark: !palette.Info.IsLight);
        ApplyObservatoryChrome(palette.Info.IsSpecialMode);

        // Re-apply active nav & chip styles so DynamicResource/overlay styles update immediately
        RefreshNavStyles();
        RefreshChipStyles();

        RenderOverview();
        RenderProjects();
        RenderConversations();
        RenderMlRuns();
        if (_lastHealth is not null) RenderDoctor(_lastHealth);
        RenderSettingsView();
        if (_selectedProject is not null) ShowProjectDetail(_selectedProject);
    }

    private void ApplyObservatoryChrome(bool isObs)
    {
        ObsBackdrop.SetActive(isObs);
        ObsTelemetryBar.SetActive(isObs);

        TxtBrandTitle.Text = isObs ? "KD // DEVCTL" : "DevCtl";
        TxtBrandTitle.FontFamily = Application.Current.Resources[isObs ? "Font.Mono" : "Font.Title"] as FontFamily;
        TxtBrandBadge.Text = isObs ? "OBSERVATORY" : "VICTUS";
        TxtPaletteHint.Text = isObs ? "[ / ] SEARCH ARCHIVES & COMMANDS…" : "Jump to project, chat, or command…";
        LblSidebarNew.Text = isObs ? "NEW_MODULE" : "New Project";

        LblOverview.Text = isObs ? "01. OVERVIEW" : "Overview";
        LblProjects.Text = isObs ? "02. PROJECTS" : "Projects";
        LblConversations.Text = isObs ? "03. AG CHATS" : "AG Chats";
        LblMlRuns.Text = isObs ? "04. ML RUNS" : "ML Runs";
        LblDoctor.Text = isObs ? "05. DOCTOR" : "Doctor";
        LblSettings.Text = isObs ? "06. SETTINGS" : "Settings";

        UpdateObservatoryMorphForView(_activeView);
    }

    private void UpdateObservatoryMorphForView(string viewName)
    {
        var state = viewName switch
        {
            "Overview" => ObservatoryMorphState.Orbital,
            "Projects" or "Conversations" => ObservatoryMorphState.Network,
            _ => ObservatoryMorphState.Structure
        };
        ObsBackdrop.SetMorphTarget(state);
        ObsTelemetryBar.SetMorphState(state);
    }

    // ==================== DATA LOADING ====================

    private async Task RefreshAllAsync(bool silent = false)
    {
        TxtTitleHealth.Text = "Scanning…";
        try
        {
            var scanner = new WorkspaceScanner(_config, _stateStore);
            var healthSvc = new SystemHealthService(_config);

            var quickHealth = await Task.Run(() => healthSvc.CaptureAsync(null));
            _lastHealth = quickHealth;
            RenderOverview();

            var (projects, convs, mlRuns) = await Task.Run(() => scanner.ScanFullAsync());
            var health = await Task.Run(() => healthSvc.CaptureAsync(projects));

            _allProjects = projects;
            _allConvs = convs;
            _allMlRuns = mlRuns;
            _lastHealth = health;

            var activeCount = projects.Count(p => !p.IsArchived);
            TxtNavProjCount.Text = activeCount.ToString();
            TxtNavConvCount.Text = convs.Count.ToString();
            TxtNavMlCount.Text = mlRuns.Count.ToString();

            var healthScore = ComputeHealthScore(health);
            TxtTitleHealth.Text = health.FailCount > 0
                ? $"{health.FailCount} issue(s)"
                : $"{healthScore}% · Healthy";

            var healthBrush = health.FailCount > 0 ? Res("Theme.Danger")
                : health.WarnCount > 0 ? Res("Theme.Warning")
                : Res("Theme.Success");
            DotTitleHealth.Fill = healthBrush;
            DotNavDoctor.Fill = healthBrush;

            ObsTelemetryBar.UpdateCounts(activeCount, convs.Count, healthScore);

            RenderOverview();
            RenderProjects();
            RenderConversations();
            RenderMlRuns();
            RenderDoctor(health);
            RenderSettingsView();

            if (_selectedProject is not null)
            {
                var refreshed = _allProjects.FirstOrDefault(p => p.FullPath.Equals(_selectedProject.FullPath, StringComparison.OrdinalIgnoreCase));
                if (refreshed is not null) ShowProjectDetail(refreshed);
            }

            if (!silent)
                Toasts.Show($"Workspace synced — {activeCount} active repos, {convs.Count} AG chats.", ToastKind.Success, 2400);
        }
        catch (Exception ex)
        {
            TxtTitleHealth.Text = "Error";
            DotTitleHealth.Fill = Res("Theme.Danger");
            Toasts.Show($"Refresh error: {ex.Message}", ToastKind.Danger, 4500);
        }
    }

    private static int ComputeHealthScore(SystemHealthSnapshot h)
        => h.Checks.Count > 0
            ? (int)Math.Round(100.0 * (h.PassCount + 0.5 * h.WarnCount) / h.Checks.Count)
            : 100;

    // ==================== VIEW RENDERING ====================

    private void RenderOverview()
    {
        var hour = DateTime.Now.Hour;
        var greeting = ThemeManager.IsObservatoryActive
            ? "OBSERVATORY // COMMAND CENTER"
            : (hour < 12 ? "Good morning, Krishneal" : hour < 18 ? "Good afternoon, Krishneal" : "Good evening, Krishneal");
        TxtGreeting.Text = greeting;

        var active = _allProjects.Where(p => !p.IsArchived).ToList();
        var dirty = active.Count(p => p.Git.DirtyCount > 0);
        var archived = _allProjects.Count - active.Count;
        TxtOverviewSummary.Text = $"{active.Count} active projects · {dirty} with uncommitted changes · {_allConvs.Count} Antigravity chats" +
                                  (archived > 0 ? $" · {archived} archived" : "");
        BtnOverviewViewAll.Content = $"View all {active.Count} →";

        if (_lastHealth is not null)
        {
            var h = _lastHealth;
            GaugeRam.SetMetric("Physical RAM", $"{h.RamUsedGb:F1} / {h.RamTotalGb:F1} GB",
                $"Commit {h.CommitUsedPercent:F0}%", h.RamUsedPercent,
                accentBrush: ThresholdBrush(h.RamUsedPercent, 75, 85));

            var c = h.Drives.FirstOrDefault(d => d.DriveLetter.StartsWith("C", StringComparison.OrdinalIgnoreCase));
            if (c is not null)
                GaugeDriveC.SetMetric("Drive C:", $"{c.FreeGb:F1} GB free",
                    $"of {c.TotalGb:F0} GB NVMe", c.UsedPercent,
                    centerText: $"{c.FreeGb:F0}G",
                    accentBrush: ThresholdBrush(c.UsedPercent, 80, 90));

            var d = h.Drives.FirstOrDefault(x => x.DriveLetter.StartsWith("D", StringComparison.OrdinalIgnoreCase));
            if (d is not null)
                GaugeDriveD.SetMetric("Drive D:", $"{d.FreeGb:F1} GB free",
                    $"of {d.TotalGb:F0} GB", d.UsedPercent,
                    centerText: $"{d.FreeGb:F0}G",
                    accentBrush: Res("Theme.Secondary"));

            if (h.Gpu.Available)
            {
                bool sleeping = h.Gpu.MemoryUsedMb == 0 && h.Gpu.TemperatureC == 0 && h.Gpu.UtilizationPercent == 0;
                GaugeGpu.SetMetric("RTX 4050",
                    sleeping ? "Standby (D3)" : $"{h.Gpu.MemoryUsedMb} / {h.Gpu.MemoryTotalMb} MiB",
                    sleeping ? $"0 / {h.Gpu.MemoryTotalMb} MiB · Optimus idle" : $"{h.Gpu.TemperatureC}°C · {h.Gpu.UtilizationPercent}% util",
                    sleeping ? 0 : Math.Max(h.Gpu.MemoryUsedPercent, h.Gpu.UtilizationPercent),
                    centerText: sleeping ? "IDLE" : $"{h.Gpu.TemperatureC}°",
                    accentBrush: Res("Theme.Accent"));
            }
            else
                GaugeGpu.SetMetric("GPU", "Idle / N/A", "nvidia-smi standby", 0, centerText: "—");
        }

        // Show up to 8 active projects on Overview so clean tools like devctl/mlbridge stay visible
        LstOverviewProjects.ItemsSource = active
            .Take(8)
            .Select(p => new ProjectCardVm(p, _config.DevRoot))
            .ToList();

        var signals = new List<SignalVm>();
        if (_lastHealth is not null)
        {
            foreach (var check in _lastHealth.Checks.Where(c => c.Severity != DoctorSeverity.Pass))
            {
                signals.Add(new SignalVm(
                    check.Name,
                    check.Summary,
                    check.Severity == DoctorSeverity.Fail ? Res("Theme.Danger") : Res("Theme.Warning")));
            }
        }
        var dirtyRepos = active.Where(p => p.Git.DirtyCount > 0).ToList();
        if (dirtyRepos.Count > 0)
        {
            signals.Add(new SignalVm(
                $"{dirtyRepos.Count} repos have pending changes",
                string.Join(", ", dirtyRepos.Take(6).Select(p => $"{p.Name} ({p.Git.DirtyCount})")),
                Res("Theme.Secondary")));
        }
        if (signals.Count == 0)
            signals.Add(new SignalVm("All clear!", "No environment warnings or Git mismatches detected.", Res("Theme.Success")));

        LstOverviewSignals.ItemsSource = signals.Take(6).ToList();
        LstOverviewConvs.ItemsSource = _allConvs.Take(5).Select(c => new ConvVm(c)).ToList();
    }

    private void RenderProjects()
    {
        if (!_isInitialized || LstProjects is null) return;
        var q = (TxtProjectSearch?.Text ?? "").Trim();
        IEnumerable<ProjectInfo> query = _allProjects;

        query = _activeStackFilter switch
        {
            "ARCHIVED" => query.Where(p => p.IsArchived),
            "PINNED" => query.Where(p => !p.IsArchived && p.IsPinned),
            "SYSTEMS_CAT" => query.Where(p => !p.IsArchived && p.Category.Equals("Systems", StringComparison.OrdinalIgnoreCase)),
            "DIRTY" => query.Where(p => !p.IsArchived && p.Git.DirtyCount > 0),
            "ALL" => query.Where(p => !p.IsArchived),
            _ => query.Where(p => !p.IsArchived && p.Stack.ToString().Equals(_activeStackFilter, StringComparison.OrdinalIgnoreCase))
        };

        if (!string.IsNullOrEmpty(q))
        {
            query = query.Where(p =>
                p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.FullPath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Note.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        query = _activeSort switch
        {
            "name" => query.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            "dirty" => query.OrderByDescending(p => p.Git.DirtyCount).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            "chats" => query.OrderByDescending(p => p.ConversationCount).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            _ => query
        };

        var vms = query.Select(p => new ProjectCardVm(p, _config.DevRoot)).ToList();
        LstProjects.ItemsSource = vms;
        TxtProjectsSubtitle.Text = $"{vms.Count} project(s) shown · Click a card to inspect, click again to close.";

        if (_inspectorOpen && _selectedProject is not null)
        {
            var match = vms.FirstOrDefault(v => v.Model.FullPath.Equals(_selectedProject.FullPath, StringComparison.OrdinalIgnoreCase));
            if (match is not null) LstProjects.SelectedItem = match;
        }
    }

    private void RenderConversations()
    {
        var q = (TxtConvSearch?.Text ?? "").Trim();
        var filtered = _allConvs.Where(c =>
            (_activeConvFilter == "ALL" ||
             (_activeConvFilter == "LINKED" && !string.IsNullOrEmpty(c.NormalizedWorkspacePath)) ||
             (_activeConvFilter == "GLOBAL" && string.IsNullOrEmpty(c.NormalizedWorkspacePath))) &&
            (string.IsNullOrEmpty(q) ||
             c.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             c.Preview.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             c.NormalizedWorkspacePath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             c.ConversationId.Contains(q, StringComparison.OrdinalIgnoreCase))
        ).Select(c => new ConvVm(c)).ToList();

        LstAllConvs.ItemsSource = filtered;
        TxtConvsSubtitle.Text = $"{filtered.Count} conversation(s) matching filter · Routes via antigravity://conversation/<id>.";
    }

    private void RenderMlRuns()
    {
        var q = (TxtMlSearch?.Text ?? "").Trim();
        var filtered = _allMlRuns.Where(r =>
            string.IsNullOrEmpty(q) ||
            r.Project.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            r.Action.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            r.KaggleRef.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            r.Tag.Contains(q, StringComparison.OrdinalIgnoreCase)
        ).Select(r => new MlRunVm(r)).ToList();

        TxtMlTotal.Text = _allMlRuns.Count.ToString();
        TxtMlPushes.Text = _allMlRuns.Count(r => r.Action.Contains("push", StringComparison.OrdinalIgnoreCase)).ToString();
        TxtMlPulls.Text = _allMlRuns.Count(r => r.Action.Contains("pull", StringComparison.OrdinalIgnoreCase)).ToString();
        TxtMlProjects.Text = _allMlRuns.Select(r => r.Project).Distinct(StringComparer.OrdinalIgnoreCase).Count().ToString();

        LstMlRuns.ItemsSource = filtered;
        EmptyMlState.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderDoctor(SystemHealthSnapshot h)
    {
        var score = ComputeHealthScore(h);
        var scoreBrush = h.FailCount > 0 ? Res("Theme.Danger")
            : h.WarnCount > 0 ? Res("Theme.Warning")
            : Res("Theme.Success");
        GaugeHealthScore.SetMetric("Health Score", $"{h.PassCount} / {h.Checks.Count} Pass",
            $"{h.WarnCount} warn · {h.FailCount} fail", score, accentBrush: scoreBrush);

        TxtDoctorMeta.Text = $"Captured at {h.CapturedAtLocal:HH:mm:ss} · RAM {h.RamUsedGb:F1}/{h.RamTotalGb:F1} GB ({h.RamUsedPercent:F0}%) · Commit {h.CommitUsedPercent:F0}%";
        LstDoctor.ItemsSource = h.Checks.Select(c => new DoctorVm(c)).ToList();
    }

    private void RenderSettingsView()
    {
        var activeId = ThemeManager.CurrentId;
        var isObs = ObservatoryTheme.IsActive(activeId);

        CardObservatoryMode.BorderBrush = isObs ? new SolidColorBrush(Color.FromRgb(250, 250, 250)) : Res("Theme.Border");
        CardObservatoryMode.BorderThickness = isObs ? new Thickness(2) : new Thickness(1);
        TxtObsStatus.Text = isObs ? "ACTIVE ✓" : "ACTIVATE";
        PillObsActive.Background = isObs
            ? new SolidColorBrush(Color.FromRgb(250, 250, 250))
            : new SolidColorBrush(Color.FromArgb(34, 250, 250, 250));
        TxtObsStatus.Foreground = isObs
            ? new SolidColorBrush(Color.FromRgb(24, 24, 27))
            : new SolidColorBrush(Color.FromRgb(250, 250, 250));

        LstThemes.ItemsSource = ThemeCatalog.BuiltIn
            .Select(t => new ThemeCardVm(t, t.Id.Equals(activeId, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var st = _stateStore.Load();
        ChkAnimations.IsChecked = st.AnimationsEnabled;
        LstArchivedSettings.ItemsSource = st.ArchivedProjects.ToList();
        TxtNoArchived.Visibility = st.ArchivedProjects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        TxtSettingsPaths.Text =
            $"Dev Root:    {_config.DevRoot}\n" +
            $"Vaults Root: {_config.VaultsRoot}\n" +
            $"MLBridge DB: {_config.MlBridgeDbPath}\n" +
            $"DevCtl JSON: {_stateStore.StateFilePath}";
    }

    // ==================== NAVIGATION & SMOOTH TRANSITIONS ====================

    private void RefreshNavStyles()
    {
        var navs = new (string Name, Button Btn)[]
        {
            ("Overview", NavOverview), ("Projects", NavProjects), ("Conversations", NavConversations),
            ("MlRuns", NavMlRuns), ("Doctor", NavDoctor), ("Settings", NavSettings)
        };
        foreach (var (name, btn) in navs)
            btn.Style = Application.Current.Resources[name == _activeView ? "NavButtonActive" : "NavButton"] as Style;
    }

    private void RefreshChipStyles()
    {
        foreach (var child in PanelStackChips.Children.OfType<Button>())
            child.Style = Application.Current.Resources[(child.Tag as string) == _activeStackFilter ? "ChipButtonActive" : "ChipButton"] as Style;
        foreach (var b in new[] { ConvChipAll, ConvChipLinked, ConvChipGlobal })
            b.Style = Application.Current.Resources[(b.Tag as string) == _activeConvFilter ? "ChipButtonActive" : "ChipButton"] as Style;
        RefreshInspTabStyles();
    }

    private async void Navigate(string viewName)
    {
        _activeView = viewName;
        RefreshNavStyles();
        UpdateObservatoryMorphForView(viewName);

        var map = new (string Name, FrameworkElement View, TextBlock? TitleEl, string ObsTitle, string NormalTitle)[]
        {
            ("Overview", ViewOverview, TxtGreeting, "OBSERVATORY // COMMAND CENTER", TxtGreeting.Text),
            ("Projects", ViewProjects, TxtProjectsTitle, "02 // PROJECTS ARCHIVE", "Projects Hub"),
            ("Conversations", ViewConversations, TxtConvsTitle, "03 // ANTIGRAVITY CHATS", "Antigravity Conversations"),
            ("MlRuns", ViewMlRuns, TxtMlTitle, "04 // MLBRIDGE TELEMETRY", "MLBridge Runs"),
            ("Doctor", ViewDoctor, TxtDoctorTitle, "05 // SYSTEM DIAGNOSTICS", "VICTUS Environment Doctor"),
            ("Settings", ViewSettings, TxtSettingsTitle, "06 // SYSTEM CONFIGURATION", "Settings & Appearance")
        };

        FrameworkElement? targetView = null;
        foreach (var (name, view, titleEl, obsTitle, normalTitle) in map)
        {
            bool isTarget = name == viewName;
            view.Visibility = isTarget ? Visibility.Visible : Visibility.Collapsed;
            if (isTarget)
            {
                targetView = view;
                if (titleEl is not null)
                {
                    if (ThemeManager.IsObservatoryActive)
                        GlyphScramble.Run(titleEl, obsTitle, 300);
                    else if (name != "Overview")
                        titleEl.Text = normalTitle;
                }
            }
        }

        // Slower, calmer 320ms fade-in + subtle glide between views
        if (targetView is not null)
            await MotionService.FadeAndSlideYAsync(targetView, 0.0, 1.0, 16.0, 0.0, 320);
    }

    private void NavOverview_Click(object sender, RoutedEventArgs e) => Navigate("Overview");
    private void NavProjects_Click(object sender, RoutedEventArgs e) => Navigate("Projects");
    private void NavConversations_Click(object sender, RoutedEventArgs e) => Navigate("Conversations");
    private void NavMlRuns_Click(object sender, RoutedEventArgs e) => Navigate("MlRuns");
    private void NavDoctor_Click(object sender, RoutedEventArgs e) => Navigate("Doctor");
    private void NavSettings_Click(object sender, RoutedEventArgs e) => Navigate("Settings");

    // ==================== SPACIOUS TABBED INSPECTOR + CLICK-TO-TOGGLE ====================

    private void ToggleOrOpenInspector(ProjectInfo project)
    {
        if (_inspectorOpen && _selectedProject is not null &&
            _selectedProject.FullPath.Equals(project.FullPath, StringComparison.OrdinalIgnoreCase))
        {
            CloseInspector();
            return;
        }
        OpenInspector(project);
    }

    private async void OpenInspector(ProjectInfo project)
    {
        ShowProjectDetail(project);
        if (_inspectorOpen) return;

        _inspectorOpen = true;
        InspectorDrawer.Visibility = Visibility.Visible;
        InspectorDrawer.Opacity = 0.25;
        await Task.WhenAll(
            MotionService.AnimateWidthAsync(InspectorDrawer, InspectorDrawer.ActualWidth, 464, 260),
            MotionService.FadeAsync(InspectorDrawer, 0.25, 1.0, 240));
    }

    private async void CloseInspector()
    {
        if (!_inspectorOpen) return;
        _inspectorOpen = false;
        _selectedProject = null;
        LstProjects.SelectedItem = null;
        await Task.WhenAll(
            MotionService.AnimateWidthAsync(InspectorDrawer, InspectorDrawer.ActualWidth, 0, 220),
            MotionService.FadeAsync(InspectorDrawer, 1.0, 0.0, 180));
        InspectorDrawer.Visibility = Visibility.Collapsed;
    }

    private void InspTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tab })
        {
            _activeInspTab = tab;
            RefreshInspTabStyles();
        }
    }

    private async void RefreshInspTabStyles()
    {
        TabInspGit.Style = Application.Current.Resources[_activeInspTab == "Git" ? "ChipButtonActive" : "ChipButton"] as Style;
        TabInspActions.Style = Application.Current.Resources[_activeInspTab == "Actions" ? "ChipButtonActive" : "ChipButton"] as Style;
        TabInspChats.Style = Application.Current.Resources[_activeInspTab == "Chats" ? "ChipButtonActive" : "ChipButton"] as Style;

        PanelInspGit.Visibility = _activeInspTab == "Git" ? Visibility.Visible : Visibility.Collapsed;
        PanelInspActions.Visibility = _activeInspTab == "Actions" ? Visibility.Visible : Visibility.Collapsed;
        PanelInspChats.Visibility = _activeInspTab == "Chats" ? Visibility.Visible : Visibility.Collapsed;

        FrameworkElement activePanel = _activeInspTab switch
        {
            "Actions" => PanelInspActions,
            "Chats" => PanelInspChats,
            _ => PanelInspGit
        };
        await MotionService.FadeAsync(activePanel, 0.0, 1.0, 220);
    }

    private void ShowProjectDetail(ProjectInfo p)
    {
        _selectedProject = p;
        DetName.Text = p.Name;
        DetStack.Text = p.StackLabel;
        DetCategory.Text = p.Category;
        DetPath.Text = p.FullPath;

        // Distinct gold feedback on Inspector Pin button
        var gold = new SolidColorBrush(Color.FromRgb(251, 191, 36));
        IconInspStar.Fill = p.IsPinned ? gold : Brushes.Transparent;
        IconInspStar.Stroke = p.IsPinned ? gold : Res("Theme.TextSecondary");
        TxtInspPinLabel.Text = p.IsPinned ? "Pinned" : "Pin";
        TxtInspPinLabel.Foreground = p.IsPinned ? gold : Res("Theme.TextSecondary");
        BtnInspPin.BorderBrush = p.IsPinned ? new SolidColorBrush(Color.FromArgb(140, 251, 191, 36)) : Res("Theme.Border");

        BtnInspArchive.Content = p.IsArchived ? "Restore" : "Archive";
        BtnLaunchGitHub.IsEnabled = !string.IsNullOrEmpty(p.Git.WebRemoteUrl);
        BtnLaunchAg.Content = p.ConversationCount > 0 ? "Continue AG Chat" : "Start AG Chat";

        DetGitInfo.Text = p.Git.IsGitRepo
            ? $"{p.Git.Branch} @ {p.Git.ShortSha} · {(p.Git.DirtyCount > 0 ? $"{p.Git.DirtyCount} dirty" : "clean")}" +
              (p.Git.Ahead > 0 ? $" · ↑{p.Git.Ahead}" : "") + (p.Git.Behind > 0 ? $" · ↓{p.Git.Behind}" : "")
            : "Git not initialized";
        DetLastCommit.Text = p.Git.IsGitRepo && !string.IsNullOrEmpty(p.Git.LastCommitMessage)
            ? $"Last commit ({p.Git.LastCommitDate}): {p.Git.LastCommitMessage}"
            : "";

        DetIdentityInfo.Text = p.Git.IsGitRepo
            ? $"{p.Git.UserName} <{p.Git.UserEmail}>" + (string.IsNullOrEmpty(p.Git.IdentityWarning) ? "" : $"\n⚠ {p.Git.IdentityWarning}")
            : "No Git identity configured";
        DetIdentityInfo.Foreground = p.Git.IdentityStatus == GitIdentityStatus.Mismatch ? Res("Theme.Danger") : Res("Theme.TextSecondary");

        if (p.Git.ChangedFilesList.Count > 0)
        {
            ChangedFilesBox.Visibility = Visibility.Visible;
            TxtChangedFiles.Text = string.Join("\n", p.Git.ChangedFilesList);
        }
        else
        {
            ChangedFilesBox.Visibility = Visibility.Collapsed;
        }

        DetMlRun.Text = p.LatestMlRun is not null
            ? $"mlbridge last {p.LatestMlRun.Action}: {p.LatestMlRun.Status} ({p.LatestMlRun.CreatedAtUtc}) → {p.LatestMlRun.KaggleRef}"
            : p.Governance.HasMlBridgeToml ? "mlbridge configured (.mlbridge.toml)" : "No .mlbridge.toml configured";

        BtnDocAgents.Visibility = p.Governance.HasAgentsMd ? Visibility.Visible : Visibility.Collapsed;
        BtnDocReadme.Visibility = File.Exists(Path.Combine(p.FullPath, "README.md")) ? Visibility.Visible : Visibility.Collapsed;
        BtnDocMl.Visibility = p.Governance.HasMlBridgeToml ? Visibility.Visible : Visibility.Collapsed;

        TxtProjectNote.Text = p.Note;
        TabInspChats.Content = $"AG Chats ({p.ConversationCount})";
        LstProjectConvs.ItemsSource = p.Conversations.Select(c => new ConvVm(c)).ToList();
        EmptyInspChats.Visibility = p.ConversationCount == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ==================== COMMAND PALETTE, MOUSE XY & KEYBOARD ====================

    private void Window_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!ThemeManager.IsObservatoryActive || ActualWidth <= 0 || ActualHeight <= 0) return;
        var pos = e.GetPosition(this);
        var nx = Math.Clamp(pos.X / ActualWidth, 0, 1);
        var ny = Math.Clamp(pos.Y / ActualHeight, 0, 1);
        ObsBackdrop.SetCursor(nx, ny);
        ObsTelemetryBar.UpdateCoords(nx, ny);
    }

    private void OpenPalette_Click(object sender, RoutedEventArgs e) => OpenCommandPalette();

    private void OpenCommandPalette()
    {
        var items = new List<PaletteItem>
        {
            new() { Category = "Theme", Title = "Theme: KD // Observatory (Futuristic Mode)", Subtitle = "48px drafting grid, 3D ASCII universe & XY telemetry HUD", Keywords = "observatory futuristic portfolio theme", Execute = () => ApplyAndSaveTheme(ObservatoryTheme.Id) },
            new() { Category = "Action", Title = "New Project Wizard", Subtitle = "Scaffold a canonical repo under C:\\Users\\Hp\\dev", Keywords = "create scaffold init", Execute = OpenNewProjectWizard },
            new() { Category = "Action", Title = "Refresh Workspace & Health", Subtitle = "Re-scan Git repos, AG chats, and system gauges", Keywords = "reload sync scan", Execute = () => _ = RefreshAllAsync() },
            new() { Category = "Action", Title = "Open PowerShell 7 in dev\\", Subtitle = _config.DevRoot, Keywords = "terminal pwsh shell", Execute = () => HandleLaunch(AppLauncher.OpenInTerminal(_config.DevRoot, false)) },
            new() { Category = "Action", Title = "Open Obsidian Vaults Folder", Subtitle = _config.VaultsRoot, Keywords = "notes research imbalance", Execute = () => HandleLaunch(AppLauncher.OpenInExplorer(_config.VaultsRoot)) },

            new() { Category = "View", Title = "Go to Overview", Subtitle = "Command Center & live hardware rings", Keywords = "home dashboard 1", Execute = () => Navigate("Overview") },
            new() { Category = "View", Title = "Go to Projects Hub", Subtitle = "Browse, filter & inspect repositories", Keywords = "repos git 2", Execute = () => Navigate("Projects") },
            new() { Category = "View", Title = "Go to Antigravity Chats", Subtitle = "Search conversation history", Keywords = "conversations ag 3", Execute = () => Navigate("Conversations") },
            new() { Category = "View", Title = "Go to MLBridge Runs", Subtitle = "Kaggle uploads & pulled model outputs", Keywords = "kaggle ml 4", Execute = () => Navigate("MlRuns") },
            new() { Category = "View", Title = "Go to Environment Doctor", Subtitle = "System, PATH, Python & Git diagnostics", Keywords = "health check 5", Execute = () => Navigate("Doctor") },
            new() { Category = "View", Title = "Go to Settings & Themes", Subtitle = "Color themes, Observatory mode & archived projects", Keywords = "appearance prefs 6", Execute = () => Navigate("Settings") },
        };

        foreach (var p in _allProjects)
        {
            var proj = p;
            items.Add(new PaletteItem
            {
                Category = proj.IsArchived ? "Archived" : "Project",
                Title = $"{(proj.IsPinned ? "★ " : "")}{proj.Name}",
                Subtitle = $"{proj.StackLabel} · {(proj.Git.IsGitRepo ? proj.Git.Branch : "no git")} · {proj.FullPath}",
                Keywords = $"{proj.Category} {proj.StackLabel} {proj.Note}",
                Execute = () =>
                {
                    Navigate("Projects");
                    OpenInspector(proj);
                }
            });
            items.Add(new PaletteItem
            {
                Category = "Launch AG",
                Title = $"Open {proj.Name} in Antigravity",
                Subtitle = proj.ConversationCount > 0 ? $"Continue latest chat ({proj.ConversationCount} linked)" : "Start new prompt for project",
                Keywords = $"agy open ide {proj.Name}",
                Execute = () => LaunchProject(proj, "agy")
            });
        }

        foreach (var c in _allConvs.Take(25))
        {
            var conv = c;
            items.Add(new PaletteItem
            {
                Category = "AG Chat",
                Title = conv.Title,
                Subtitle = $"{(string.IsNullOrEmpty(conv.NormalizedWorkspacePath) ? "global" : Path.GetFileName(conv.NormalizedWorkspacePath))} · {conv.StepCount} steps",
                Keywords = conv.ConversationId,
                Execute = () => OpenConversationItem(conv)
            });
        }

        foreach (var theme in ThemeCatalog.BuiltIn)
        {
            var t = theme;
            items.Add(new PaletteItem
            {
                Category = "Theme",
                Title = $"Theme: {t.DisplayName}",
                Subtitle = t.Description,
                Keywords = $"color appearance {t.Id}",
                Execute = () => ApplyAndSaveTheme(t.Id)
            });
        }

        var win = new CommandPaletteWindow(items) { Owner = this };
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
        if (e.Key == Key.Escape && _inspectorOpen)
        {
            e.Handled = true;
            CloseInspector();
            return;
        }
        if (Keyboard.FocusedElement is TextBox) return;

        switch (e.Key)
        {
            case Key.D1: Navigate("Overview"); e.Handled = true; break;
            case Key.D2: Navigate("Projects"); e.Handled = true; break;
            case Key.D3: Navigate("Conversations"); e.Handled = true; break;
            case Key.D4: Navigate("MlRuns"); e.Handled = true; break;
            case Key.D5: Navigate("Doctor"); e.Handled = true; break;
            case Key.D6: Navigate("Settings"); e.Handled = true; break;
            case Key.N: OpenNewProjectWizard(); e.Handled = true; break;
            case Key.R: _ = RefreshAllAsync(); e.Handled = true; break;
            case Key.F or Key.OemQuestion:
                if (_activeView == "Conversations") TxtConvSearch.Focus();
                else if (_activeView == "MlRuns") TxtMlSearch.Focus();
                else { Navigate("Projects"); TxtProjectSearch.Focus(); }
                e.Handled = true;
                break;
        }
    }

    // ==================== INTERACTIONS ====================

    private void BtnSidebarToggle_Click(object sender, RoutedEventArgs e)
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        _stateStore.SetSidebarCollapsed(_sidebarCollapsed);
        ApplySidebarState();
    }

    private void ApplySidebarState()
    {
        SidebarCol.Width = new GridLength(_sidebarCollapsed ? 66 : 226);
        var vis = _sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        LblSidebarNew.Visibility = vis;
        LblOverview.Visibility = vis;
        LblProjects.Visibility = vis;
        LblConversations.Visibility = vis;
        LblMlRuns.Visibility = vis;
        LblDoctor.Visibility = vis;
        LblSettings.Visibility = vis;
        PillProjCount.Visibility = vis;
        PillConvCount.Visibility = vis;
        PillMlCount.Visibility = vis;
        TxtShortcutHint.Visibility = vis;
    }

    private void BtnNewProject_Click(object sender, RoutedEventArgs e) => OpenNewProjectWizard();

    private async void OpenNewProjectWizard()
    {
        var dlg = new NewProjectWindow(_config.DevRoot) { Owner = this };
        if (dlg.ShowDialog() == true && !string.IsNullOrEmpty(dlg.CreatedPath))
        {
            var createdPath = dlg.CreatedPath;
            var createdName = dlg.CreatedName ?? Path.GetFileName(createdPath);
            await RefreshAllAsync(silent: true);
            Toasts.Show($"Created {createdName} at {createdPath}", ToastKind.Success, 5000,
                "Start AG", () => HandleLaunch(AppLauncher.StartNewAntigravityChat(createdPath, createdName)));
        }
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await RefreshAllAsync();

    private void FilterStack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button clicked || clicked.Tag is not string tag) return;
        _activeStackFilter = tag;
        RefreshChipStyles();
        RenderProjects();
    }

    private void ConvFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button clicked || clicked.Tag is not string tag) return;
        _activeConvFilter = tag;
        RefreshChipStyles();
        RenderConversations();
    }

    private void TxtProjectSearch_TextChanged(object sender, TextChangedEventArgs e) { if (_isInitialized) RenderProjects(); }
    private void TxtConvSearch_TextChanged(object sender, TextChangedEventArgs e) { if (_isInitialized) RenderConversations(); }
    private void TxtMlSearch_TextChanged(object sender, TextChangedEventArgs e) { if (_isInitialized) RenderMlRuns(); }

    private void CmbProjectSort_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized) return;
        if (CmbProjectSort.SelectedItem is ComboBoxItem item && item.Tag is string s)
        {
            _activeSort = s;
            RenderProjects();
        }
    }

    // Seamless click-again-to-close on Projects ListBoxItem!
    private void ProjectListItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Let inner buttons (like the Pin star) handle their own click without toggling drawer
        if (IsInsideButton(e.OriginalSource as DependencyObject)) return;

        if (sender is ListBoxItem item && item.DataContext is ProjectCardVm vm)
        {
            if (_inspectorOpen && _selectedProject is not null &&
                _selectedProject.FullPath.Equals(vm.Model.FullPath, StringComparison.OrdinalIgnoreCase))
            {
                CloseInspector();
                e.Handled = true;
            }
        }
    }

    private static bool IsInsideButton(DependencyObject? src)
    {
        while (src is not null)
        {
            if (src is Button) return true;
            src = VisualTreeHelper.GetParent(src);
        }
        return false;
    }

    private void LstProjects_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstProjects.SelectedItem is ProjectCardVm vm)
            OpenInspector(vm.Model);
    }

    private void OverviewProjectCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject)) return;
        if (sender is FrameworkElement { Tag: ProjectCardVm vm })
            ToggleOrOpenInspector(vm.Model);
    }

    private void QuickCardOpenAg_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: ProjectCardVm vm }) LaunchProject(vm.Model, "agy");
    }

    private void QuickCardOpenPw7_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: ProjectCardVm vm }) LaunchProject(vm.Model, "pw7");
    }

    private async void CardTogglePin_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: ProjectCardVm vm })
        {
            var pinned = _stateStore.TogglePin(vm.Model.Name);
            Toasts.Show(pinned ? $"★ Pinned {vm.Model.Name} to top" : $"Unpinned {vm.Model.Name}",
                pinned ? ToastKind.Success : ToastKind.Info, 2200);
            await RefreshAllAsync(silent: true);
        }
    }

    private async void BtnInspPin_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is null) return;
        var pinned = _stateStore.TogglePin(_selectedProject.Name);
        Toasts.Show(pinned ? $"★ Pinned {_selectedProject.Name} to top" : $"Unpinned {_selectedProject.Name}",
            pinned ? ToastKind.Success : ToastKind.Info, 2200);
        await RefreshAllAsync(silent: true);
    }

    private async void BtnInspArchive_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is null) return;
        var archived = _stateStore.ToggleArchive(_selectedProject.Name);
        Toasts.Show(archived ? $"Archived {_selectedProject.Name}" : $"Restored {_selectedProject.Name}", ToastKind.Warning, 2400);
        await RefreshAllAsync(silent: true);
    }

    private void BtnCloseInspector_Click(object sender, RoutedEventArgs e) => CloseInspector();

    private void LaunchProject(ProjectInfo p, string target)
    {
        var latestConvId = p.Conversations.FirstOrDefault()?.ConversationId;
        var res = target switch
        {
            "new-ag" => AppLauncher.StartNewAntigravityChat(p.FullPath, p.Name),
            "code" => AppLauncher.OpenInVsCode(p.FullPath),
            "pw7" => AppLauncher.OpenInTerminal(p.FullPath, false),
            "bash" => AppLauncher.OpenInTerminal(p.FullPath, true),
            "lazygit" => AppLauncher.OpenLazyGit(p.FullPath),
            "explorer" => AppLauncher.OpenInExplorer(p.FullPath),
            "github" => AppLauncher.OpenUrl(p.Git.WebRemoteUrl),
            _ => AppLauncher.OpenInAntigravity(p.FullPath, latestConvId, p.Name)
        };
        if (res.Ok) _stateStore.RecordOpen(p.Name);
        HandleLaunch(res);
    }

    private void HandleLaunch((bool Ok, string Message) res)
        => Toasts.Show(res.Message, res.Ok ? ToastKind.Success : ToastKind.Danger, 2600);

    private void BtnLaunchAg_Click(object sender, RoutedEventArgs e) { if (_selectedProject is not null) LaunchProject(_selectedProject, "agy"); }
    private void BtnNewAgChat_Click(object sender, RoutedEventArgs e) { if (_selectedProject is not null) LaunchProject(_selectedProject, "new-ag"); }
    private void BtnLaunchCode_Click(object sender, RoutedEventArgs e) { if (_selectedProject is not null) LaunchProject(_selectedProject, "code"); }
    private void BtnLaunchPw7_Click(object sender, RoutedEventArgs e) { if (_selectedProject is not null) LaunchProject(_selectedProject, "pw7"); }
    private void BtnLaunchBash_Click(object sender, RoutedEventArgs e) { if (_selectedProject is not null) LaunchProject(_selectedProject, "bash"); }
    private void BtnLaunchLazyGit_Click(object sender, RoutedEventArgs e) { if (_selectedProject is not null) LaunchProject(_selectedProject, "lazygit"); }
    private void BtnLaunchExplorer_Click(object sender, RoutedEventArgs e) { if (_selectedProject is not null) LaunchProject(_selectedProject, "explorer"); }
    private void BtnLaunchGitHub_Click(object sender, RoutedEventArgs e) { if (_selectedProject is not null) LaunchProject(_selectedProject, "github"); }

    private void BtnOpenDevRoot_Click(object sender, RoutedEventArgs e) => HandleLaunch(AppLauncher.OpenInExplorer(_config.DevRoot));
    private void BtnOpenVaults_Click(object sender, RoutedEventArgs e) => HandleLaunch(AppLauncher.OpenInExplorer(_config.VaultsRoot));
    private void BtnOpenPw7_Click(object sender, RoutedEventArgs e) => HandleLaunch(AppLauncher.OpenInTerminal(_config.DevRoot, false));
    private void BtnOpenGitBash_Click(object sender, RoutedEventArgs e) => HandleLaunch(AppLauncher.OpenInTerminal(_config.DevRoot, true));

    private async void BtnRunProjectAction_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is null || sender is not Button { Tag: string action }) return;
        var project = _selectedProject;
        RunnerOutputBox.Visibility = Visibility.Visible;
        TxtRunnerHeader.Text = $"Running `{action}` on {project.Name}…";
        TxtRunnerHeader.Foreground = Res("Theme.Accent");
        TxtRunnerBody.Text = "Executing command…";

        var res = await ProjectCommandRunner.RunActionAsync(project, action);
        TxtRunnerHeader.Text = $"{(res.Ok ? "✓ PASS" : "✕ FAIL")}  ·  {res.CommandLine}  ({res.DurationSec:F2}s)";
        TxtRunnerHeader.Foreground = res.Ok ? Res("Theme.Success") : Res("Theme.Danger");
        TxtRunnerBody.Text = res.Output;

        Toasts.Show($"{project.Name}: `{action}` {(res.Ok ? "passed" : "failed")} ({res.DurationSec:F1}s)",
            res.Ok ? ToastKind.Success : ToastKind.Danger, 3200);

        if (action == "fetch") await RefreshAllAsync(silent: true);
    }

    private void BtnHideRunnerOutput_Click(object sender, RoutedEventArgs e) => RunnerOutputBox.Visibility = Visibility.Collapsed;

    private async void BtnGswPersonal_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is null || !_selectedProject.Git.IsGitRepo) return;
        var (ok, msg) = await _git.SwitchIdentityAsync(_selectedProject.FullPath, "personal");
        Toasts.Show(msg, ok ? ToastKind.Success : ToastKind.Danger);
        await RefreshAllAsync(silent: true);
    }

    private async void BtnGswAcademic_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is null || !_selectedProject.Git.IsGitRepo) return;
        var (ok, msg) = await _git.SwitchIdentityAsync(_selectedProject.FullPath, "academic");
        Toasts.Show(msg, ok ? ToastKind.Success : ToastKind.Danger);
        await RefreshAllAsync(silent: true);
    }

    private void BtnOpenDoc_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is null || sender is not Button { Tag: string file }) return;
        HandleLaunch(AppLauncher.OpenFile(Path.Combine(_selectedProject.FullPath, file)));
    }

    private void SaveSelectedNote(bool notify)
    {
        if (_selectedProject is null) return;
        _stateStore.SetNote(_selectedProject.Name, TxtProjectNote.Text);
        if (notify) Toasts.Show($"Saved note for {_selectedProject.Name}", ToastKind.Success, 1800);
    }

    private void TxtProjectNote_LostFocus(object sender, RoutedEventArgs e) => SaveSelectedNote(notify: false);
    private void BtnSaveNote_Click(object sender, RoutedEventArgs e) => SaveSelectedNote(notify: true);

    private void OpenConversationItem(AntigravityConversation conv)
    {
        var res = AppLauncher.OpenConversation(conv.NormalizedWorkspacePath, conv.ConversationId);
        try { Clipboard.SetText($"conversation://{conv.ConversationId}"); } catch { }
        Toasts.Show($"{res.Message} (ID copied)", res.Ok ? ToastKind.Success : ToastKind.Warning, 3000);
    }

    private void BtnOpenConvAg_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvVm vm }) OpenConversationItem(vm.Model);
    }

    private void BtnOpenConvArtifact_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvVm vm } && vm.LatestArtifactPath is not null)
            HandleLaunch(AppLauncher.OpenFile(vm.LatestArtifactPath));
    }

    private void BtnOpenConvBrain_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvVm vm }) HandleLaunch(AppLauncher.OpenInExplorer(vm.Model.BrainDirPath));
    }

    private void BtnCopyConvId_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvVm vm })
        {
            Clipboard.SetText(vm.Model.ConversationId);
            Toasts.Show($"Copied ID: {vm.Model.ConversationId[..Math.Min(12, vm.Model.ConversationId.Length)]}…", ToastKind.Info, 2000);
        }
    }

    private void BtnOpenMlArtifact_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MlRunVm vm }) HandleLaunch(AppLauncher.OpenInExplorer(vm.Model.ArtifactPath));
    }

    private void BtnCopyDoctorReport_Click(object sender, RoutedEventArgs e)
    {
        if (_lastHealth is null) return;
        var sb = new StringBuilder();
        sb.AppendLine($"VICTUS Environment Doctor ({_lastHealth.CapturedAtLocal:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine($"RAM: {_lastHealth.RamUsedGb:F2}/{_lastHealth.RamTotalGb:F2} GB ({_lastHealth.RamUsedPercent:F1}%)");
        foreach (var c in _lastHealth.Checks)
            sb.AppendLine($"[{c.Severity.ToString().ToUpperInvariant()}] {c.Category} / {c.Name}: {c.Summary}");
        Clipboard.SetText(sb.ToString());
        Toasts.Show("Copied Doctor diagnostics to clipboard.", ToastKind.Success, 2200);
    }

    private void ThemeCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string themeId })
            ApplyAndSaveTheme(themeId);
    }

    private void ApplyAndSaveTheme(string themeId)
    {
        ThemeManager.SetTheme(themeId);
        _stateStore.SetTheme(themeId);
        var name = ThemeManager.ResolveThemeInfo(themeId).DisplayName;
        Toasts.Show($"Theme switched to {name}", ToastKind.Info, 2200);
    }

    private void ChkAnimations_Click(object sender, RoutedEventArgs e)
    {
        var enabled = ChkAnimations.IsChecked == true;
        MotionService.Enabled = enabled;
        ThemeManager.AnimationsEnabled = enabled;
        _stateStore.SetAnimations(enabled);
        ObsBackdrop.SetActive(ThemeManager.IsObservatoryActive);
        Toasts.Show(enabled ? "Smooth animations enabled" : "Reduced motion enabled", ToastKind.Info, 1800);
    }

    private async void BtnRestoreArchived_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name })
        {
            _stateStore.SetArchive(name, false);
            Toasts.Show($"Restored {name} to active views", ToastKind.Success, 2200);
            await RefreshAllAsync(silent: true);
        }
    }

    // ==================== WINDOW CHROME BUTTONS ====================

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaxRestore_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object sender, EventArgs e)
    {
        RootGrid.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        BtnMaxRestore.Content = WindowState == WindowState.Maximized ? "\u2750" : "\u25A1";
    }

    // ==================== HELPERS & VIEW MODELS ====================

    private static Brush Res(string key) => Application.Current?.Resources[key] as Brush ?? Brushes.White;

    private static Brush ThresholdBrush(double pct, double warn, double fail)
        => pct >= fail ? Res("Theme.Danger") : pct >= warn ? Res("Theme.Warning") : Res("Theme.Success");

    private static string RelativeTime(DateTime utc)
    {
        if (utc == default) return "—";
        var diff = DateTime.UtcNow - utc.ToUniversalTime();
        if (diff.TotalMinutes < 1) return "just now";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}h ago";
        if (diff.TotalDays < 14) return $"{(int)diff.TotalDays}d ago";
        return utc.ToLocalTime().ToString("yyyy-MM-dd");
    }

    public sealed class SignalVm
    {
        public string Title { get; }
        public string Detail { get; }
        public Brush DotBrush { get; }
        public SignalVm(string title, string detail, Brush dotBrush) { Title = title; Detail = detail; DotBrush = dotBrush; }
    }

    public sealed class ProjectCardVm
    {
        private static readonly SolidColorBrush GoldSolid = new(Color.FromRgb(251, 191, 36));
        private static readonly SolidColorBrush GoldSoft = new(Color.FromArgb(42, 251, 191, 36));
        private static readonly SolidColorBrush GoldBorder = new(Color.FromArgb(140, 251, 191, 36));

        public ProjectInfo Model { get; }
        public string Name => Model.Name;
        public string StackLabel => Model.StackLabel;
        public string RelativePath { get; }
        public Visibility PinnedVis => Model.IsPinned ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ArchivedBadgeVis => Model.IsArchived ? Visibility.Visible : Visibility.Collapsed;
        public string ConvBadge => $"{Model.ConversationCount} AG";

        public Brush StarFill => Model.IsPinned ? GoldSolid : Brushes.Transparent;
        public Brush StarStroke => Model.IsPinned ? GoldSolid : Res("Theme.TextMuted");
        public Brush PinPillBg => Model.IsPinned ? GoldSoft : Brushes.Transparent;
        public Brush PinPillBorder => Model.IsPinned ? GoldBorder : Res("Theme.BorderSubtle");
        public Brush CardHighlightBorder => Model.IsPinned ? GoldBorder : Res("Theme.BorderSubtle");

        public Brush StackBg => Model.Stack switch
        {
            ProjectStack.PythonMl => Res("Theme.AccentSoft"),
            ProjectStack.DotNet => Res("Theme.SecondarySoft"),
            ProjectStack.WebNode => Res("Theme.SuccessSoft"),
            _ => Res("Theme.SurfaceElevated")
        };

        public Brush StackFg => Model.Stack switch
        {
            ProjectStack.PythonMl => Res("Theme.Accent"),
            ProjectStack.DotNet => Res("Theme.Secondary"),
            ProjectStack.WebNode => Res("Theme.Success"),
            _ => Res("Theme.TextSecondary")
        };

        public string GitBadge
        {
            get
            {
                if (!Model.Git.IsGitRepo) return "○ no git";
                var s = $"⎇ {Model.Git.Branch}" + (Model.Git.DirtyCount > 0 ? $" · {Model.Git.DirtyCount} dirty" : " · clean");
                if (Model.Git.Ahead > 0) s += $" ↑{Model.Git.Ahead}";
                if (Model.Git.Behind > 0) s += $" ↓{Model.Git.Behind}";
                return s;
            }
        }

        public Brush GitFg => !Model.Git.IsGitRepo ? Res("Theme.TextMuted")
            : Model.Git.DirtyCount > 0 ? Res("Theme.Warning") : Res("Theme.Success");

        public string IdentityBadge => Model.Git.IdentityStatus switch
        {
            GitIdentityStatus.PersonalOk => "● personal",
            GitIdentityStatus.AcademicOk => "● academic",
            GitIdentityStatus.Mismatch => "⚠ ID MISMATCH",
            _ => ""
        };

        public Brush IdentityFg => Model.Git.IdentityStatus == GitIdentityStatus.Mismatch
            ? Res("Theme.Danger") : Res("Theme.TextMuted");

        public string GovernanceText
        {
            get
            {
                var tags = new List<string>();
                if (Model.Governance.HasAgentsMd) tags.Add("AGENTS.md");
                if (Model.Governance.HasPreCommit) tags.Add("prek");
                if (Model.Governance.HasMlBridgeToml) tags.Add("mlbridge");
                if (Model.Governance.HasTests) tags.Add("tests");
                return string.Join(" · ", tags);
            }
        }

        public ProjectCardVm(ProjectInfo model, string devRoot)
        {
            Model = model;
            RelativePath = Path.GetRelativePath(devRoot, model.FullPath);
        }
    }

    public sealed class ConvVm
    {
        public AntigravityConversation Model { get; }
        public string Title => Model.Title;
        public string WorkspaceLabel => string.IsNullOrEmpty(Model.NormalizedWorkspacePath)
            ? "global" : Path.GetFileName(Model.NormalizedWorkspacePath);
        public string MetaLine => $"{RelativeTime(Model.LastModifiedUtc)}  ·  {Model.StepCount} steps  ·  {Model.ConversationId[..Math.Min(8, Model.ConversationId.Length)]}";
        public string CompactMeta => $"{WorkspaceLabel} · {RelativeTime(Model.LastModifiedUtc)} · {Model.StepCount} steps";
        public string PreviewShort => Model.Preview.Length > 130 ? Model.Preview[..130] + "…" : Model.Preview;
        public Visibility HasPreviewVis => string.IsNullOrWhiteSpace(Model.Preview) ? Visibility.Collapsed : Visibility.Visible;

        public string? LatestArtifactPath { get; }
        public int ArtifactCount { get; }
        public Visibility HasArtifactsVis => ArtifactCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        public string ArtifactsLabel => ArtifactCount == 1 ? "Artifact" : $"Artifacts ({ArtifactCount})";

        public ConvVm(AntigravityConversation model)
        {
            Model = model;
            var arts = AppLauncher.ListConversationArtifacts(model.BrainDirPath);
            ArtifactCount = arts.Count;
            LatestArtifactPath = arts.FirstOrDefault();
        }
    }

    public sealed class MlRunVm
    {
        public MlBridgeRunInfo Model { get; }
        public string Project => Model.Project;
        public string Action => Model.Action.ToUpperInvariant();
        public string StatusLabel => Model.Status.ToUpperInvariant();
        public bool IsOk => Model.Status.Equals("ok", StringComparison.OrdinalIgnoreCase) || Model.Status.Equals("success", StringComparison.OrdinalIgnoreCase);
        public Brush StatusBg => IsOk ? Res("Theme.SuccessSoft") : Res("Theme.DangerSoft");
        public Brush StatusFg => IsOk ? Res("Theme.Success") : Res("Theme.Danger");
        public Visibility HasArtifactVis => !string.IsNullOrWhiteSpace(Model.ArtifactPath) && Directory.Exists(Model.ArtifactPath)
            ? Visibility.Visible : Visibility.Collapsed;
        public string MetaLine => $"#{Model.Id} · {Model.CreatedAtUtc} · sha:{(Model.GitSha.Length > 7 ? Model.GitSha[..7] : Model.GitSha)} · {Model.KaggleRef} · {Model.DurationSec:F1}s";
        public MlRunVm(MlBridgeRunInfo model) => Model = model;
    }

    public sealed class DoctorVm
    {
        public string Category { get; }
        public string Name { get; }
        public string Summary { get; }
        public string Detail { get; }
        public string SeverityLabel { get; }
        public Brush BadgeBg { get; }
        public Brush BadgeFg { get; }

        public DoctorVm(DoctorCheckResult c)
        {
            Category = c.Category;
            Name = c.Name;
            Summary = c.Summary;
            Detail = c.Detail;
            (SeverityLabel, BadgeBg, BadgeFg) = c.Severity switch
            {
                DoctorSeverity.Pass => ("PASS", Res("Theme.SuccessSoft"), Res("Theme.Success")),
                DoctorSeverity.Warn => ("WARN", Res("Theme.WarningSoft"), Res("Theme.Warning")),
                _ => ("FAIL", Res("Theme.DangerSoft"), Res("Theme.Danger"))
            };
        }
    }

    public sealed class ThemeCardVm
    {
        public string Id { get; }
        public string DisplayName { get; }
        public string Description { get; }
        public Brush BaseSwatch { get; }
        public Brush SecondarySwatch { get; }
        public Brush AccentSwatch { get; }
        public Brush CardBorder { get; }
        public Thickness CardBorderThickness { get; }

        public ThemeCardVm(ThemeInfo info, bool isActive)
        {
            Id = info.Id;
            DisplayName = isActive ? $"{info.DisplayName}  ✓" : info.DisplayName;
            Description = info.Description;
            BaseSwatch = new SolidColorBrush(ThemeManager.Parse(info.BaseHex));
            SecondarySwatch = new SolidColorBrush(ThemeManager.Parse(info.SecondaryHex));
            AccentSwatch = new SolidColorBrush(ThemeManager.Parse(info.AccentHex));
            CardBorder = isActive ? Res("Theme.Accent") : Res("Theme.BorderSubtle");
            CardBorderThickness = isActive ? new Thickness(2) : new Thickness(1);
        }
    }
}
