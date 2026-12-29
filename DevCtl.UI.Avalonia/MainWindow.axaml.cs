using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DevCtl.Core.Models;
using DevCtl.Core.Platform;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Integrations;
using DevCtl.Infrastructure.Intelligence;
using DevCtl.Infrastructure.Meridian;
using DevCtl.Infrastructure.Onboarding;
using DevCtl.Infrastructure.Persistence;
using IOPath = System.IO.Path;

namespace DevCtl.UI.Avalonia;

public partial class MainWindow : Window
{
    private const int TelemetryBufferSize = 40;

    private readonly DevCtlDb _db;
    private readonly DevCtlStateStore _stateStore;
    private readonly GswProfileStore _gswProfiles;
    private readonly PythonEnvService _pyEnvService;
    private readonly ToolchainInspectorService _toolchainService;
    private readonly DependencyGraphService _depGraphService;
    private readonly RepoVisualizerService _repoVisualizerService;
    private readonly TelemetrySampler _telemetrySampler;
    private readonly OnboardingService _onboardingService;

    private DevCtlConfig _config;
    private List<ProjectInfo> _projects = new();
    private SystemHealthSnapshot? _health;
    private ProjectInfo? _selectedRepo;
    private string _activeRepoFilter = "ALL";
    private int _sharedVenvPkgCount;
    private string _activeTab = "dashboard";

    // Meridian live oscilloscope state
    private readonly DispatcherTimer _telemetryTimer;
    private readonly double[] _ramHistory = new double[TelemetryBufferSize];
    private readonly double[] _cpuHistory = new double[TelemetryBufferSize];
    private bool _meridianInitialized;
    private bool _isWindowActive = true;

    // Intelligence canvas state
    private DependencyGraphSnapshot? _ecosystemSnapshot;
    private RepoVisualizerSnapshot? _repoVizSnapshot;
    private ProjectInfo? _repoVizProject;
    private HashSet<string> _expandedFolders = new(StringComparer.OrdinalIgnoreCase);
    private bool _isRepoVizMode;
    private bool _showHeuristics;
    private bool _isPanning;
    private Point _panStartPoint;
    private double _panOffsetX;
    private double _panOffsetY;
    private double _zoomScale = 1.0;
    private readonly MatrixTransform _intelTransform = new();
    private Rect _lastGraphBounds = new(-300, -200, 600, 400);

    // Settings re-entrancy guard
    private bool _loadingSettings;

    // Cached theme brushes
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

        _db = new DevCtlDb();
        _stateStore = new DevCtlStateStore();
        _gswProfiles = new GswProfileStore();
        _pyEnvService = new PythonEnvService();
        _toolchainService = new ToolchainInspectorService();
        _depGraphService = new DependencyGraphService();
        _repoVisualizerService = new RepoVisualizerService();
        _telemetrySampler = new TelemetrySampler();
        _onboardingService = new OnboardingService();

        _config = BuildConfig();

        TxtOsBadge.Text = PlatformEnv.OsDisplayLabel;
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        TxtVersionBadge.Text = ver is not null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "v0.9.9";
        TxtMachineName.Text = Environment.MachineName;

        _telemetryTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _telemetryTimer.Tick += OnTelemetryTick;

        Activated += (_, _) =>
        {
            _isWindowActive = true;
            UpdateTelemetryTimerState();
        };
        Deactivated += (_, _) =>
        {
            _isWindowActive = false;
            UpdateTelemetryTimerState();
        };
        Closed += (_, _) => _telemetryTimer.Stop();

        InitializeMeridianPlot();
        LoadSettingsView();

        bool forceOnboarding = Program.StartupArgs.Any(a => a.Equals("--onboarding", StringComparison.OrdinalIgnoreCase));
        if (forceOnboarding || _db.ShouldShowFirstRunOnboarding())
        {
            OnboardingBanner.IsVisible = true;
            SwitchTab("settings");
        }

        _ = RefreshWorkspaceAsync();
    }

    private DevCtlConfig BuildConfig()
    {
        var devRoot = _db.GetConfiguredDevRoot();
        var vaultsRoot = _db.GetConfiguredVaultsRoot();
        return DevCtlConfig.CreateDefault(devRoot, vaultsRoot);
    }

    private static SolidColorBrush BrushFromHex(string hex)
        => new(Color.Parse(hex));

    private void ShowToast(string message)
    {
        TxtStatusToast.Text = message;
    }

    // ==================== NAVIGATION ====================

    private void OnNavClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            SwitchTab(tag);
        }
    }

    private void SwitchTab(string tag)
    {
        _activeTab = tag;

        PanelDashboard.IsVisible = tag == "dashboard";
        PanelRepos.IsVisible = tag == "repos";
        PanelMeridian.IsVisible = tag == "meridian";
        PanelIntelligence.IsVisible = tag == "intelligence";
        PanelAudit.IsVisible = tag == "audit";
        PanelSettings.IsVisible = tag == "settings";

        SetNavActive(NavDashboard, tag == "dashboard");
        SetNavActive(NavRepos, tag == "repos");
        SetNavActive(NavMeridian, tag == "meridian");
        SetNavActive(NavIntelligence, tag == "intelligence");
        SetNavActive(NavAudit, tag == "audit");
        SetNavActive(NavSettings, tag == "settings");

        UpdateTelemetryTimerState();

        switch (tag)
        {
            case "meridian":
                _ = SampleMeridianNowAsync();
                _ = RefreshToolchainAsync();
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

    private void UpdateTelemetryTimerState()
    {
        bool shouldRun = _isWindowActive && _activeTab == "meridian";
        if (shouldRun && !_telemetryTimer.IsEnabled)
            _telemetryTimer.Start();
        else if (!shouldRun && _telemetryTimer.IsEnabled)
            _telemetryTimer.Stop();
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
            _config = BuildConfig();
            var scanner = new WorkspaceScanner(_config, _stateStore, _db);
            var healthService = new SystemHealthService(_config, db: _db);

            var scanTask = scanner.ScanAsync();
            var healthTask = healthService.CaptureAsync();
            await Task.WhenAll(scanTask, healthTask);

            var (projects, _) = await scanTask;
            _projects = projects.ToList();
            _health = await healthTask;

            // Count shared .venv packages off the UI thread
            _sharedVenvPkgCount = await Task.Run(() =>
            {
                try
                {
                    var envs = _pyEnvService.DiscoverEnvironments(_config.DevRoot, _projects);
                    var universal = envs.FirstOrDefault(x => x.Kind == "Universal") ?? envs.FirstOrDefault();
                    return universal?.PackageCount ?? 0;
                }
                catch
                {
                    return 0;
                }
            });

            if (_selectedRepo is not null)
            {
                _selectedRepo = _projects.FirstOrDefault(p => p.FullPath.Equals(_selectedRepo.FullPath, StringComparison.OrdinalIgnoreCase));
            }
            _selectedRepo ??= _projects.FirstOrDefault(p => !p.IsArchived);

            _ecosystemSnapshot = null;
            RenderDashboard();
            RenderRepoFilterChips();
            RenderRepoList();
            RenderRepoInspector();
            RenderMeridianStaticSections();
            UpdateFooterSummary();

            if (_activeTab == "intelligence" && !_isRepoVizMode)
                RebuildEcosystemGraph();
            else if (_activeTab == "audit")
                RefreshAuditList();

            ShowToast($"Synced {_projects.Count} repos");
        }
        catch (Exception ex)
        {
            ShowToast($"Scan error: {ex.Message}");
        }
        finally
        {
            BtnSyncWorkspace.IsEnabled = true;
        }
    }

    private void UpdateFooterSummary()
    {
        if (_health is null)
        {
            TxtFooterSummary.Text = $"{_projects.Count} repos";
            return;
        }

        var drive = _health.Drives.FirstOrDefault();
        var driveText = drive is not null ? $" · {drive.DriveLetter} {drive.FreeGb:F0}GB free" : "";
        TxtFooterSummary.Text = $"RAM {_health.RamUsedPercent:F0}%{driveText}";
    }

    // ==================== 1. FORGE DASHBOARD ====================

    private void RenderDashboard()
    {
        var active = _projects.Where(p => !p.IsArchived).ToList();
        var dirtyCount = active.Count(p => p.Git.DirtyCount > 0);
        var openTasks = _db.GetTotalOpenTaskCount();

        TxtKpiRepos.Text = active.Count.ToString();
        TxtKpiDirty.Text = dirtyCount.ToString();
        TxtKpiTasks.Text = openTasks.ToString();
        TxtKpiPackages.Text = _sharedVenvPkgCount.ToString();
        TxtDashboardSubtitle.Text = $"{PlatformEnv.OsDisplayLabel} · {_config.DevRoot}";

        // Dynamic hardware cards: RAM + every fixed drive + GPU
        HardwareCardsPanel.Children.Clear();
        if (_health is not null)
        {
            HardwareCardsPanel.Children.Add(BuildTelemetryCard(
                "PHYSICAL RAM",
                $"{_health.RamUsedPercent:F1}%",
                $"{_health.RamUsedGb:F1} / {_health.RamTotalGb:F1} GB used",
                _health.RamUsedPercent,
                _health.RamUsedPercent >= 85 ? _semDanger : _health.RamUsedPercent >= 75 ? _semWarning : _accentMeridian));

            foreach (var d in _health.Drives)
            {
                var color = d.UsedPercent >= 90 ? _semDanger : d.UsedPercent >= 80 ? _semWarning : _accentVector;
                HardwareCardsPanel.Children.Add(BuildTelemetryCard(
                    d.DisplayLabel.ToUpperInvariant(),
                    $"{d.FreeGb:F0} GB free",
                    $"{d.UsedPercent:F1}% used of {d.TotalGb:F0} GB",
                    d.UsedPercent,
                    color));
            }

            var gpu = _health.Gpu;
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

        // Top 6 recently committed repos
        RecentReposPanel.Children.Clear();
        var recent = active
            .OrderByDescending(p => p.Git.LastCommitUtc ?? p.LastOpenedUtc ?? DateTime.MinValue)
            .ThenByDescending(p => p.Git.DirtyCount)
            .Take(6)
            .ToList();

        foreach (var repo in recent)
        {
            RecentReposPanel.Children.Add(BuildRecentRepoCard(repo));
        }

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
        if (_health is not null)
        {
            TxtDoctorSummaryBadge.Text = $"{_health.PassCount} pass · {_health.WarnCount} warn · {_health.FailCount} fail";
            var topSignals = _health.Checks
                .OrderByDescending(c => c.Severity == DoctorSeverity.Fail ? 2 : c.Severity == DoctorSeverity.Warn ? 1 : 0)
                .Take(5);
            foreach (var check in topSignals)
            {
                DashboardDoctorList.Children.Add(BuildDoctorRow(check));
            }
        }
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

        var track = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = barFill,
            Height = 5,
            Foreground = accent,
            Background = _bgSunken
        };
        stack.Children.Add(track);

        card.Child = stack;
        return card;
    }

    private Border BuildRecentRepoCard(ProjectInfo repo)
    {
        var card = new Border
        {
            Width = 310,
            Margin = new Thickness(0, 0, 12, 12),
            Background = _bgRaised,
            BorderBrush = _borderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(13),
            Cursor = new Cursor(StandardCursorType.Hand)
        };

        var stack = new StackPanel { Spacing = 6 };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var nameBlock = new TextBlock
        {
            Text = repo.Name,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = _textPrimary,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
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
        Grid.SetColumn(badge, 1);
        header.Children.Add(badge);
        stack.Children.Add(header);

        var meta = repo.Git.IsGitRepo
            ? $"{repo.Git.Branch} · {repo.Git.ShortSha} · {repo.StackLabel}"
            : repo.StackLabel;
        stack.Children.Add(new TextBlock
        {
            Text = meta,
            FontSize = 11,
            Foreground = _textSecondary,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
        var btnTerm = new Button { Content = "Terminal", FontSize = 11, Padding = new Thickness(8, 4) };
        btnTerm.Classes.Add("ghost");
        btnTerm.Click += (_, ev) =>
        {
            ev.Handled = true;
            var res = AppLauncher.OpenInTerminal(repo.FullPath);
            ShowToast(res.Message);
        };

        var btnCode = new Button { Content = "VS Code", FontSize = 11, Padding = new Thickness(8, 4) };
        btnCode.Classes.Add("ghost");
        btnCode.Click += (_, ev) =>
        {
            ev.Handled = true;
            var res = AppLauncher.OpenInVsCode(repo.FullPath);
            ShowToast(res.Message);
        };

        actions.Children.Add(btnTerm);
        actions.Children.Add(btnCode);
        stack.Children.Add(actions);

        card.Child = stack;
        card.PointerPressed += (_, _) =>
        {
            _selectedRepo = repo;
            RenderRepoList();
            RenderRepoInspector();
            SwitchTab("repos");
        };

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

    // ==================== 2. REPOSITORIES & VECTOR INSPECTOR ====================

    private void OnRepoSearchChanged(object? sender, TextChangedEventArgs e)
    {
        RenderRepoList();
    }

    private void RenderRepoFilterChips()
    {
        RepoFilterChipsPanel.Children.Clear();
        var clusters = _db.GetClusters();

        AddFilterChip("All", "ALL");
        AddFilterChip("Dirty", "DIRTY");
        foreach (var c in clusters)
        {
            AddFilterChip(c.Name, $"cluster:{c.Id}");
        }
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

        IEnumerable<ProjectInfo> filtered = _projects.Where(p => !p.IsArchived);
        if (_activeRepoFilter == "DIRTY")
            filtered = filtered.Where(p => p.Git.DirtyCount > 0);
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
                Text = repo.Name,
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

            var sub = repo.Git.IsGitRepo ? $"{repo.Git.Branch} · {repo.StackLabel}" : repo.StackLabel;
            stack.Children.Add(new TextBlock
            {
                Text = sub,
                FontSize = 11,
                Foreground = _textMuted,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            item.Child = stack;
            item.PointerPressed += (_, _) =>
            {
                _selectedRepo = repo;
                RenderRepoList();
                RenderRepoInspector();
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

        // Title + Trust toggle
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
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

        var trustBtn = new Button
        {
            Content = isTrusted ? "Trusted · Revoke" : "Untrusted · Trust",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Top
        };
        trustBtn.Classes.Add(isTrusted ? "secondary" : "ghost");
        trustBtn.Click += (_, _) =>
        {
            var next = isTrusted ? ProjectTrustState.Untrusted : ProjectTrustState.Trusted;
            _db.SetTrustState(repo.Name, repo.FullPath, next);
            var updated = repo with { TrustState = next };
            var idx = _projects.FindIndex(p => p.FullPath.Equals(repo.FullPath, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) _projects[idx] = updated;
            _selectedRepo = updated;
            ShowToast($"{repo.Name} marked as {next}");
            RenderRepoInspector();
        };
        Grid.SetColumn(trustBtn, 1);
        header.Children.Add(trustBtn);
        RepoInspectorPanel.Children.Add(header);

        // Quick action bar
        var actionBar = new WrapPanel { Orientation = Orientation.Horizontal };
        AddActionButton(actionBar, "Open Terminal", "secondary", () => ShowToast(AppLauncher.OpenInTerminal(repo.FullPath).Message));
        AddActionButton(actionBar, "Open VS Code", "secondary", () => ShowToast(AppLauncher.OpenInVsCode(repo.FullPath).Message));
        AddActionButton(actionBar, "Reveal Folder", "ghost", () => ShowToast(AppLauncher.RevealInExplorer(repo.FullPath).Message));
        AddActionButton(actionBar, "Explore Files ✦", "primary", () => _ = OpenRepoVisualizerAsync(repo));
        RepoInspectorPanel.Children.Add(actionBar);

        // Git & Metadata card
        var metaCard = new Border
        {
            Background = _bgRaised,
            BorderBrush = _borderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14)
        };
        var metaStack = new StackPanel { Spacing = 6 };
        metaStack.Children.Add(BuildMetaLine("Stack / Cluster", $"{repo.StackLabel} ({repo.EffectivePrimaryClusterId})"));
        metaStack.Children.Add(BuildMetaLine("Branch", repo.Git.IsGitRepo ? $"{repo.Git.Branch} @ {repo.Git.ShortSha}" : "Not a Git repository"));
        metaStack.Children.Add(BuildMetaLine("Working Tree", repo.Git.IsGitRepo ? $"{repo.Git.DirtyCount} changed file(s)" : "—"));
        if (!string.IsNullOrWhiteSpace(repo.Git.LastCommitMessage))
            metaStack.Children.Add(BuildMetaLine("Last Commit", repo.Git.LastCommitMessage));
        metaStack.Children.Add(BuildMetaLine("Governance", $"{repo.Governance.ScorePercent}%"));
        metaCard.Child = metaStack;
        RepoInspectorPanel.Children.Add(metaCard);

        // Live Tasks section
        var taskHeader = new TextBlock
        {
            Text = "Repository Tasks",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = _textPrimary,
            Margin = new Thickness(0, 6, 0, 0)
        };
        RepoInspectorPanel.Children.Add(taskHeader);

        var addRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        var taskInput = new TextBox { Watermark = "Add a quick task for this repository…" };
        var btnAddTask = new Button { Content = "+ Add" };
        btnAddTask.Classes.Add("primary");
        btnAddTask.Click += (_, _) =>
        {
            var title = (taskInput.Text ?? "").Trim();
            if (string.IsNullOrEmpty(title)) return;
            _db.AddProjectTask(repo.FullPath, title);
            taskInput.Text = "";
            RenderDashboard();
            RenderRepoInspector();
        };
        addRow.Children.Add(taskInput);
        Grid.SetColumn(btnAddTask, 1);
        addRow.Children.Add(btnAddTask);
        RepoInspectorPanel.Children.Add(addRow);

        var tasks = _db.GetProjectTasks(repo.FullPath);
        if (tasks.Count == 0)
        {
            RepoInspectorPanel.Children.Add(new TextBlock
            {
                Text = "No tasks yet.",
                Foreground = _textMuted,
                FontSize = 12
            });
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
                    _db.ToggleProjectTask(taskId, cb.IsChecked == true);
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
        var btn = new Button
        {
            Content = label,
            Margin = new Thickness(0, 0, 8, 8)
        };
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

    // ==================== 3. MERIDIAN OBSERVATORY ====================

    private void InitializeMeridianPlot()
    {
        if (_meridianInitialized) return;
        _meridianInitialized = true;

        var plot = MeridianPlot.Plot;
        plot.FigureBackground.Color = ScottPlot.Color.FromHex("#16151B");
        plot.DataBackground.Color = ScottPlot.Color.FromHex("#0C0B10");
        plot.Axes.Color(ScottPlot.Color.FromHex("#7C7886"));
        plot.Grid.MajorLineColor = ScottPlot.Color.FromHex("#2A2834");

        var ramSig = plot.Add.Signal(_ramHistory);
        ramSig.Color = ScottPlot.Color.FromHex("#59AFA7");
        ramSig.LineWidth = 2;
        ramSig.LegendText = "RAM %";

        var cpuSig = plot.Add.Signal(_cpuHistory);
        cpuSig.Color = ScottPlot.Color.FromHex("#D2865C");
        cpuSig.LineWidth = 2;
        cpuSig.LegendText = "CPU %";

        plot.ShowLegend(ScottPlot.Alignment.UpperLeft);
        plot.Legend.BackgroundColor = ScottPlot.Color.FromHex("#1E1D25");
        plot.Legend.FontColor = ScottPlot.Color.FromHex("#F2EFEA");
        plot.Legend.OutlineColor = ScottPlot.Color.FromHex("#3D3A4A");

        plot.Axes.SetLimitsX(0, TelemetryBufferSize - 1);
        plot.Axes.SetLimitsY(0, 100);
        MeridianPlot.Refresh();
    }

    private async void OnTelemetryTick(object? sender, EventArgs e)
    {
        if (_activeTab != "meridian" || !_isWindowActive) return;
        await SampleMeridianNowAsync();
    }

    private async Task SampleMeridianNowAsync()
    {
        try
        {
            var sample = await _telemetrySampler.SampleAsync(allowGpuProbe: false);
            Array.Copy(_ramHistory, 1, _ramHistory, 0, TelemetryBufferSize - 1);
            Array.Copy(_cpuHistory, 1, _cpuHistory, 0, TelemetryBufferSize - 1);
            _ramHistory[^1] = sample.RamPercent;
            _cpuHistory[^1] = sample.CpuPercent;

            TxtMeridianRamReadout.Text = $"RAM: {sample.RamPercent:F1}% ({sample.RamUsedGb:F1} GB)";
            TxtMeridianCpuReadout.Text = $"CPU: {sample.CpuPercent:F1}%";
            MeridianPlot.Refresh();
        }
        catch { }
    }

    private void RenderMeridianStaticSections()
    {
        MeridianStoragePanel.Children.Clear();
        MeridianDoctorPanel.Children.Clear();

        if (_health is null) return;

        foreach (var d in _health.Drives)
        {
            var stack = new StackPanel { Spacing = 3 };
            var labelRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            labelRow.Children.Add(new TextBlock
            {
                Text = d.DisplayLabel,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = _textPrimary
            });
            var right = new TextBlock
            {
                Text = $"{d.FreeGb:F1} GB free / {d.TotalGb:F1} GB ({d.UsedPercent:F1}% used)",
                FontSize = 11,
                Foreground = _textSecondary
            };
            Grid.SetColumn(right, 1);
            labelRow.Children.Add(right);
            stack.Children.Add(labelRow);

            var color = d.UsedPercent >= 90 ? _semDanger : d.UsedPercent >= 80 ? _semWarning : _accentVector;
            stack.Children.Add(new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = Math.Clamp(d.UsedPercent, 0, 100),
                Height = 8,
                Foreground = color,
                Background = _bgSunken
            });
            MeridianStoragePanel.Children.Add(stack);
        }

        foreach (var check in _health.Checks)
        {
            MeridianDoctorPanel.Children.Add(BuildDoctorRow(check));
        }
    }

    private async void OnRefreshToolchainClick(object? sender, RoutedEventArgs e)
    {
        await RefreshToolchainAsync(force: true);
    }

    private async Task RefreshToolchainAsync(bool force = false)
    {
        try
        {
            var tools = await _toolchainService.InspectToolchainAsync(forceRefresh: force);
            MeridianToolchainPanel.Children.Clear();
            foreach (var tool in tools)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("90,*,Auto"), ColumnSpacing = 8 };
                row.Children.Add(new TextBlock
                {
                    Text = tool.Name,
                    FontSize = 12,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = tool.Installed ? _textPrimary : _textMuted
                });
                var role = new TextBlock
                {
                    Text = tool.Role,
                    FontSize = 11,
                    Foreground = _textSecondary,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(role, 1);
                row.Children.Add(role);
                var ver = new TextBlock
                {
                    Text = tool.Installed ? tool.Version : "missing",
                    FontSize = 10,
                    Foreground = tool.Installed ? _semSuccess : _semWarning
                };
                Grid.SetColumn(ver, 2);
                row.Children.Add(ver);
                MeridianToolchainPanel.Children.Add(row);
            }
        }
        catch { }
    }

    // ==================== 4. INTELLIGENCE CANVAS ====================

    private void OnRebuildIntelClick(object? sender, RoutedEventArgs e)
    {
        if (_isRepoVizMode && _repoVizProject is not null)
            _ = OpenRepoVisualizerAsync(_repoVizProject);
        else
            RebuildEcosystemGraph();
    }

    private void OnBackToEcosystemClick(object? sender, RoutedEventArgs e)
    {
        _isRepoVizMode = false;
        BtnBackToEcosystem.IsVisible = false;
        BtnToggleHeuristics.IsVisible = false;
        TxtIntelBreadcrumb.Text = "Ecosystem Graph";
        ClearProbe("Drag to pan · Scroll to zoom · Double-click any repo node to explore its file constellation.");
        if (_ecosystemSnapshot is null)
            RebuildEcosystemGraph();
        else
            RenderEcosystemGraph();
    }

    private void OnToggleHeuristicsChanged(object? sender, RoutedEventArgs e)
    {
        _showHeuristics = BtnToggleHeuristics.IsChecked == true;
        if (_isRepoVizMode && _repoVizSnapshot is not null)
            RenderRepoVisualizer();
    }

    private void OnFitCanvasClick(object? sender, RoutedEventArgs e)
    {
        FitCanvasToBounds(_lastGraphBounds);
    }

    private void RebuildEcosystemGraph()
    {
        var clusters = _db.GetClusters();
        _ecosystemSnapshot = _depGraphService.BuildGraph(_config.DevRoot, _projects, _pyEnvService, clusters);
        RenderEcosystemGraph();
    }

    private void RenderEcosystemGraph()
    {
        IntelCanvas.Children.Clear();
        if (_ecosystemSnapshot is null) return;

        var visibleNodes = _ecosystemSnapshot.Nodes
            .Where(n => n.Kind == GraphNodeKind.Repository || (n.Kind == GraphNodeKind.Package && n.IsSharedImpact))
            .Take(65)
            .ToList();

        var repoNodes = visibleNodes.Where(n => n.Kind == GraphNodeKind.Repository).ToList();
        var pkgNodes = visibleNodes.Where(n => n.Kind == GraphNodeKind.Package).Take(25).ToList();

        var positions = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);

        // Arrange repos in left column(s), shared packages in right arc
        int repoCols = Math.Max(1, (int)Math.Ceiling(repoNodes.Count / 10.0));
        for (int i = 0; i < repoNodes.Count; i++)
        {
            int col = i / 10;
            int row = i % 10;
            positions[repoNodes[i].Id] = new Point(-380 + col * 200, -240 + row * 58);
        }
        for (int i = 0; i < pkgNodes.Count; i++)
        {
            double angle = -Math.PI / 2 + (2 * Math.PI * i / Math.Max(1, pkgNodes.Count));
            positions[pkgNodes[i].Id] = new Point(280 + Math.Cos(angle) * 190, Math.Sin(angle) * 230);
        }

        // Edges
        foreach (var edge in _ecosystemSnapshot.Edges)
        {
            if (!positions.TryGetValue(edge.SourceId, out var p1) || !positions.TryGetValue(edge.TargetId, out var p2))
                continue;
            IntelCanvas.Children.Add(new Line
            {
                StartPoint = p1,
                EndPoint = p2,
                Stroke = BrushFromHex("#2E3845"),
                StrokeThickness = 1.2,
                Opacity = 0.7
            });
        }

        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var node in visibleNodes)
        {
            if (!positions.TryGetValue(node.Id, out var pt)) continue;
            bool isRepo = node.Kind == GraphNodeKind.Repository;
            double w = isRepo ? 168 : 132;
            double h = isRepo ? 40 : 30;
            var accentHex = !string.IsNullOrWhiteSpace(node.ClusterColorHex)
                ? node.ClusterColorHex
                : isRepo ? "#74A1C8" : "#59AFA7";

            var box = new Border
            {
                Width = w,
                Height = h,
                Background = _bgRaised,
                BorderBrush = BrushFromHex(accentHex),
                BorderThickness = new Thickness(isRepo ? 1.5 : 1),
                CornerRadius = new CornerRadius(isRepo ? 8 : 15),
                Padding = new Thickness(10, 4),
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            box.Child = new TextBlock
            {
                Text = node.Label,
                FontSize = isRepo ? 12 : 10,
                FontWeight = isRepo ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = _textPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            Canvas.SetLeft(box, pt.X - w / 2);
            Canvas.SetTop(box, pt.Y - h / 2);

            box.PointerPressed += (_, ev) =>
            {
                ev.Handled = true;
                ClearProbe($"{node.Label} ({node.Kind})", node.Subtitle);
                if (isRepo && ev.ClickCount >= 2)
                {
                    var match = _projects.FirstOrDefault(p => p.Name.Equals(node.Label, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                        _ = OpenRepoVisualizerAsync(match);
                }
            };

            IntelCanvas.Children.Add(box);
            minX = Math.Min(minX, pt.X - w);
            minY = Math.Min(minY, pt.Y - h);
            maxX = Math.Max(maxX, pt.X + w);
            maxY = Math.Max(maxY, pt.Y + h);
        }

        if (minX < maxX)
            _lastGraphBounds = new Rect(minX, minY, maxX - minX, maxY - minY);
        FitCanvasToBounds(_lastGraphBounds);
    }

    private async Task OpenRepoVisualizerAsync(ProjectInfo repo)
    {
        _repoVizProject = repo;
        _isRepoVizMode = true;
        BtnBackToEcosystem.IsVisible = true;
        BtnToggleHeuristics.IsVisible = true;
        TxtIntelBreadcrumb.Text = $"{repo.Name} · File Constellation";
        SwitchTab("intelligence");
        ClearProbe($"Scanning {repo.Name}…", repo.FullPath);

        try
        {
            var snap = await _repoVisualizerService.BuildSnapshotAsync(repo);
            _repoVizSnapshot = snap;
            _expandedFolders = RepoVisualizerService.ComputeDefaultExpandedFolders(snap, maxInitialNodes: 36);
            RenderRepoVisualizer();
            ClearProbe($"{repo.Name} · {snap.TotalFiles} files · {snap.TotalLoc:N0} LOC", "Click any folder to expand/collapse · Click any file to inspect.");
        }
        catch (Exception ex)
        {
            ClearProbe("Failed to build repository constellation", ex.Message);
        }
    }

    private void RenderRepoVisualizer()
    {
        IntelCanvas.Children.Clear();
        if (_repoVizSnapshot is null) return;

        var layout = RepoVisualizerService.ComputeRadialLayout(_repoVizSnapshot, _expandedFolders);
        var byId = _repoVizSnapshot.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        // Orbit rings
        var radii = layout.Values.Select(p => p.Radius).Where(r => r > 10).Distinct().OrderBy(r => r).ToList();
        foreach (var r in radii)
        {
            var ring = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Stroke = BrushFromHex("#22202B"),
                StrokeThickness = 1,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(ring, -r);
            Canvas.SetTop(ring, -r);
            IntelCanvas.Children.Add(ring);
        }

        // Tree containment edges
        foreach (var kv in layout)
        {
            if (!byId.TryGetValue(kv.Key, out var node) || string.IsNullOrEmpty(node.ParentId)) continue;
            if (!layout.TryGetValue(node.ParentId, out var parentPt)) continue;
            IntelCanvas.Children.Add(new Line
            {
                StartPoint = new Point(parentPt.X, parentPt.Y),
                EndPoint = new Point(kv.Value.X, kv.Value.Y),
                Stroke = BrushFromHex("#312F3D"),
                StrokeThickness = 1,
                IsHitTestVisible = false
            });
        }

        // Optional Deeper Heuristics curved arcs
        if (_showHeuristics)
        {
            foreach (var edge in _repoVizSnapshot.HeuristicEdges.Take(120))
            {
                if (!layout.TryGetValue(edge.SourceId, out var sPt) || !layout.TryGetValue(edge.TargetId, out var tPt))
                    continue;
                var arcColor = edge.Kind switch
                {
                    RepoEdgeKind.TestTarget => "#65B380",
                    RepoEdgeKind.ConfigReference => "#D9A85B",
                    _ => "#59AFA7"
                };
                var midX = (sPt.X + tPt.X) * 0.5 * 0.72;
                var midY = (sPt.Y + tPt.Y) * 0.5 * 0.72;
                var fig = new PathFigure { StartPoint = new Point(sPt.X, sPt.Y), IsClosed = false };
                fig.Segments?.Add(new QuadraticBezierSegment
                {
                    Point1 = new Point(midX, midY),
                    Point2 = new Point(tPt.X, tPt.Y)
                });
                var geom = new PathGeometry();
                geom.Figures?.Add(fig);
                IntelCanvas.Children.Add(new global::Avalonia.Controls.Shapes.Path
                {
                    Data = geom,
                    Stroke = BrushFromHex(arcColor),
                    StrokeThickness = 1.3,
                    Opacity = 0.55,
                    IsHitTestVisible = false
                });
            }
        }

        double minX = -200, minY = -200, maxX = 200, maxY = 200;
        foreach (var kv in layout)
        {
            if (!byId.TryGetValue(kv.Key, out var node)) continue;
            var (w, h) = RepoVisualizerService.GetNodeFootprint(node.Kind);
            var color = BrushFromHex(string.IsNullOrWhiteSpace(node.ColorHex) ? "#74A1C8" : node.ColorHex);
            bool isExpanded = _expandedFolders.Contains(node.Id);

            var labelPrefix = node.Kind == RepoNodeKind.Folder ? (isExpanded ? "▾ " : "▸ ") : "";
            var box = new Border
            {
                Width = w,
                Height = h,
                Background = node.Kind == RepoNodeKind.RepoRoot ? BrushFromHex("#241F21") : _bgRaised,
                BorderBrush = color,
                BorderThickness = new Thickness(node.Kind == RepoNodeKind.RepoRoot ? 2 : 1.2),
                CornerRadius = new CornerRadius(node.Kind == RepoNodeKind.RepoRoot ? 12 : 6),
                Padding = new Thickness(7, 3),
                Cursor = new Cursor(StandardCursorType.Hand)
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            if (node.Kind == RepoNodeKind.File)
            {
                row.Children.Add(new Border
                {
                    Background = _bgSunken,
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 1),
                    Child = new TextBlock { Text = node.BadgeText, FontSize = 8, FontWeight = FontWeight.Bold, Foreground = color }
                });
            }
            row.Children.Add(new TextBlock
            {
                Text = labelPrefix + node.Name,
                FontSize = node.Kind == RepoNodeKind.RepoRoot ? 12 : 10,
                FontWeight = node.Kind == RepoNodeKind.File ? FontWeight.Normal : FontWeight.SemiBold,
                Foreground = _textPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            box.Child = row;

            Canvas.SetLeft(box, kv.Value.X - w / 2);
            Canvas.SetTop(box, kv.Value.Y - h / 2);

            box.PointerPressed += (_, ev) =>
            {
                ev.Handled = true;
                if (node.Kind == RepoNodeKind.Folder)
                {
                    if (!_expandedFolders.Add(node.Id))
                        _expandedFolders.Remove(node.Id);
                    RenderRepoVisualizer();
                    ShowNodeProbe(node);
                }
                else
                {
                    ShowNodeProbe(node);
                }
            };

            IntelCanvas.Children.Add(box);
            minX = Math.Min(minX, kv.Value.X - w);
            minY = Math.Min(minY, kv.Value.Y - h);
            maxX = Math.Max(maxX, kv.Value.X + w);
            maxY = Math.Max(maxY, kv.Value.Y + h);
        }

        _lastGraphBounds = new Rect(minX, minY, maxX - minX, maxY - minY);
        FitCanvasToBounds(_lastGraphBounds);
    }

    private void ClearProbe(string title, string detail = "")
    {
        TxtProbeTitle.Text = title;
        TxtProbeDetail.Text = detail;
        ProbeActionsPanel.Children.Clear();
    }

    private void ShowNodeProbe(RepoTreeNode node)
    {
        TxtProbeTitle.Text = $"{node.Name} ({node.Kind} · {node.Language})";
        TxtProbeDetail.Text = $"{node.RelativePath} · {node.LineCount:N0} lines";
        ProbeActionsPanel.Children.Clear();

        var root = _repoVizProject?.FullPath;
        if (node.Kind == RepoNodeKind.File)
        {
            var btnOpen = new Button { Content = "Open File", FontSize = 11 };
            btnOpen.Classes.Add("primary");
            btnOpen.Click += (_, _) => ShowToast(AppLauncher.OpenFile(node.FullPath, root).Message);
            ProbeActionsPanel.Children.Add(btnOpen);
        }

        var btnReveal = new Button { Content = "Reveal", FontSize = 11 };
        btnReveal.Classes.Add("secondary");
        btnReveal.Click += (_, _) => ShowToast(AppLauncher.RevealInExplorer(node.FullPath, root).Message);
        ProbeActionsPanel.Children.Add(btnReveal);
    }

    private void ApplyCanvasTransform()
    {
        _intelTransform.Matrix = new Matrix(_zoomScale, 0, 0, _zoomScale, _panOffsetX, _panOffsetY);
    }

    private void FitCanvasToBounds(Rect bounds)
    {
        double vw = IntelViewport.Bounds.Width > 50 ? IntelViewport.Bounds.Width : 960;
        double vh = IntelViewport.Bounds.Height > 50 ? IntelViewport.Bounds.Height : 560;
        double pad = 60;
        double sx = (vw - pad) / Math.Max(100, bounds.Width);
        double sy = (vh - pad) / Math.Max(100, bounds.Height);
        _zoomScale = Math.Clamp(Math.Min(sx, sy), 0.25, 1.5);
        _panOffsetX = vw / 2 - (bounds.X + bounds.Width / 2) * _zoomScale;
        _panOffsetY = vh / 2 - (bounds.Y + bounds.Height / 2) * _zoomScale;
        ApplyCanvasTransform();
    }

    private void OnIntelPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(IntelViewport).Properties.IsLeftButtonPressed)
        {
            _isPanning = true;
            _panStartPoint = e.GetPosition(IntelViewport);
        }
    }

    private void OnIntelPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isPanning) return;
        var pos = e.GetPosition(IntelViewport);
        _panOffsetX += pos.X - _panStartPoint.X;
        _panOffsetY += pos.Y - _panStartPoint.Y;
        _panStartPoint = pos;
        ApplyCanvasTransform();
    }

    private void OnIntelPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _isPanning = false;
    }

    private void OnIntelPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        var pos = e.GetPosition(IntelViewport);
        double factor = e.Delta.Y > 0 ? 1.12 : 0.89;
        double nextScale = Math.Clamp(_zoomScale * factor, 0.2, 3.0);
        double ratio = nextScale / _zoomScale;
        _panOffsetX = pos.X - (pos.X - _panOffsetX) * ratio;
        _panOffsetY = pos.Y - (pos.Y - _panOffsetY) * ratio;
        _zoomScale = nextScale;
        ApplyCanvasTransform();
    }

    // ==================== 5. AUDIT LOG ====================

    private void OnAuditSearchChanged(object? sender, TextChangedEventArgs e) => RefreshAuditList();
    private void OnRefreshAuditClick(object? sender, RoutedEventArgs e) => RefreshAuditList();

    private void RefreshAuditList()
    {
        AuditListPanel.Children.Clear();
        var search = (TxtAuditSearch.Text ?? "").Trim();
        var entries = _db.ReadAuditLog(150, string.IsNullOrEmpty(search) ? null : search);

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

    // ==================== 6. SETTINGS & FIRST-RUN ONBOARDING ====================

    private void LoadSettingsView()
    {
        _loadingSettings = true;
        try
        {
            TxtSettingDevRoot.Text = _config.DevRoot;
            TxtSettingVaultsRoot.Text = _config.VaultsRoot;

            var mode = _db.GetGitIdentityMode();
            RadioGitGsw.IsChecked = mode == GitIdentityMode.Gsw;
            RadioGitNative.IsChecked = mode == GitIdentityMode.NativeGcm;

            var registry = new ConnectorRegistryService(_config, _db);
            ConnectorsListPanel.Children.Clear();
            foreach (var conn in registry.InspectAll())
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
                    if (id == ConnectorIds.Gsw)
                    {
                        _db.SetGitIdentityMode(cb.IsChecked == true ? GitIdentityMode.Gsw : GitIdentityMode.NativeGcm);
                    }
                    else
                    {
                        _db.SetConnectorEnabled(id, cb.IsChecked == true);
                    }
                    ShowToast($"Updated connector: {id}");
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
        finally
        {
            _loadingSettings = false;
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

        _db.SetConfiguredDevRoot(normDev);
        var vaults = (TxtSettingVaultsRoot.Text ?? "").Trim();
        if (!string.IsNullOrEmpty(vaults))
            _db.SetConfiguredVaultsRoot(vaults);

        TxtSettingsFeedback.Foreground = _semSuccess;
        TxtSettingsFeedback.Text = "Saved — rescanning workspace…";
        await RefreshWorkspaceAsync();
        TxtSettingsFeedback.Text = $"Saved & synced {_projects.Count} repos.";
    }

    private void OnGitModeChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        var mode = RadioGitNative.IsChecked == true ? GitIdentityMode.NativeGcm : GitIdentityMode.Gsw;
        _db.SetGitIdentityMode(mode);
        ShowToast($"Git mode: {mode}");
    }

    private async void OnCompleteOnboardingClick(object? sender, RoutedEventArgs e)
    {
        var (okDev, normDev, errDev) = OnboardingService.ValidateWorkspacePath(TxtSettingDevRoot.Text);
        if (!okDev || string.IsNullOrEmpty(normDev))
        {
            TxtSettingsFeedback.Foreground = _semDanger;
            TxtSettingsFeedback.Text = errDev ?? "Enter a valid workspace path first.";
            return;
        }

        var vaults = string.IsNullOrWhiteSpace(TxtSettingVaultsRoot.Text)
            ? IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Vaults")
            : TxtSettingVaultsRoot.Text.Trim();

        var req = new OnboardingApplyRequest(
            DevRoot: normDev,
            VaultsRoot: vaults,
            WorkspaceMode: OnboardingWorkspaceMode.IntegrateExisting,
            CreateCanonicalSubdirs: false,
            PythonStrategy: PythonEnvStrategy.Skip,
            GitIdentityMode: RadioGitNative.IsChecked == true ? GitIdentityMode.NativeGcm : GitIdentityMode.Gsw,
            PrimaryProfile: null,
            SecondaryProfile: null,
            FolderPins: new Dictionary<string, string>(),
            ConnectorToggles: new Dictionary<string, bool>(),
            ExtraStarterClusterIds: Array.Empty<string>(),
            AnimationsEnabled: true);

        var result = await _onboardingService.ApplyOnboardingAsync(req, _db, _gswProfiles, _stateStore);
        OnboardingBanner.IsVisible = false;
        TxtSettingsFeedback.Foreground = result.Ok ? _semSuccess : _semWarning;
        TxtSettingsFeedback.Text = result.Summary;
        await RefreshWorkspaceAsync();
    }
}
