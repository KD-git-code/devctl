using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.UI.Controls;
using DevCtl.UI.Motion;
using DevCtl.UI.Services;
using DevCtl.UI.Themes;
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

    public MainWindow(WorkstationState state)
    {
        _state = state;
        InitializeComponent();

        _sidebarCollapsed = _state.StateStore.Load().SidebarCollapsed;
        ApplySidebarState();

        _state.StateChanged += () => Dispatcher.Invoke(UpdateChromeTelemetry);
        _state.ToastRequested += (msg, kind, ms, lbl, act) => Toasts.Show(msg, kind, ms, lbl, act);
        _state.OpenProjectWorkspaceRequested += proj => Dispatcher.Invoke(() => OpenVectorWorkspace(proj));
        _state.NavigateRequested += route => Dispatcher.Invoke(() => Navigate(route));
        _state.PermissionPrompter = ShowPermissionDialog;

        Loaded += async (_, _) =>
        {
            WindowBackdrop.Apply(this, dark: true);
            Navigate(_initialView ?? "Dashboard");
            await _state.RefreshAllAsync(silent: true);

            if (!string.IsNullOrWhiteSpace(_initialProject))
            {
                var match = _state.Projects.FirstOrDefault(p =>
                    p.Name.Equals(_initialProject, StringComparison.OrdinalIgnoreCase))
                    ?? _state.Projects.FirstOrDefault(p =>
                        p.Name.Contains(_initialProject, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                    OpenVectorWorkspace(match);
            }
        };
    }

    public void ApplyStartupArgs(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--view", StringComparison.OrdinalIgnoreCase))
            {
                _initialView = args[++i].ToLowerInvariant() switch
                {
                    "dashboard" or "forge" => "Dashboard",
                    "repositories" or "repos" or "projects" => "Repositories",
                    "conversations" or "convs" or "chats" => "Conversations",
                    "mlruns" or "ml" or "runs" => "MlRuns",
                    "doctor" or "meridian" or "health" => "Doctor",
                    "audit" or "log" => "Audit",
                    "settings" or "prefs" => "Settings",
                    _ => null
                };
            }
            else if (args[i].Equals("--project", StringComparison.OrdinalIgnoreCase))
            {
                _initialProject = args[++i];
            }
        }
    }

    private PermissionPromptOutcome ShowPermissionDialog(PermissionPromptRequest req)
    {
        var dlg = new PermissionPromptWindow(req) { Owner = this };
        dlg.ShowDialog();
        return dlg.Outcome;
    }

    // ==================== NAVIGATION & CONTEXTUAL ACCENT ====================

    private async void Navigate(string route)
    {
        _activeRoute = route;
        UserControl view = route switch
        {
            "Repositories" => new RepositoriesView(_state),
            "Conversations" => new ConversationsView(_state),
            "MlRuns" => new MlRunsView(_state),
            "Doctor" => new MeridianDoctorView(_state),
            "Audit" => new AuditLogView(_state),
            "Settings" => new SettingsView(_state),
            _ => new ForgeDashboardView(_state)
        };

        var identity = route is "Doctor" or "Audit" ? WorkspaceIdentity.Meridian : WorkspaceIdentity.Forge;
        ApplyWorkspaceAccent(identity, route.ToUpperInvariant());
        UpdateNavHighlight(route);

        ViewHost.Content = view;
        await MotionService.FadeAndSlideYAsync(view, 0.0, 1.0, 10.0, 0.0, 220);
    }

    private async void OpenVectorWorkspace(ProjectInfo project)
    {
        _activeRoute = "Vector";
        ApplyWorkspaceAccent(WorkspaceIdentity.Vector, $"VECTOR // {project.Name.ToUpperInvariant()}");
        UpdateNavHighlight("Repositories");

        var view = new ProjectWorkspaceView(_state, project);
        ViewHost.Content = view;
        await MotionService.FadeAndSlideYAsync(view, 0.0, 1.0, 10.0, 0.0, 220);
    }

    private void ApplyWorkspaceAccent(WorkspaceIdentity identity, string label)
    {
        var (accentKey, softKey, borderKey) = identity switch
        {
            WorkspaceIdentity.Vector => ("Accent.Vector", "Accent.VectorSoft", "Accent.VectorBorder"),
            WorkspaceIdentity.Meridian => ("Accent.Meridian", "Accent.MeridianSoft", "Accent.MeridianBorder"),
            _ => ("Accent.Forge", "Accent.ForgeSoft", "Accent.ForgeBorder")
        };

        AccentStripe.Background = Res(accentKey);
        WorkspacePill.Background = Res(softKey);
        WorkspacePill.BorderBrush = Res(borderKey);
        TxtWorkspaceMode.Foreground = Res(accentKey);
        TxtWorkspaceMode.Text = label;
    }

    private void UpdateNavHighlight(string activeKey)
    {
        var map = new (string Key, Button Btn)[]
        {
            ("Dashboard", NavDashboard), ("Repositories", NavRepositories),
            ("Conversations", NavConversations), ("MlRuns", NavMlRuns),
            ("Doctor", NavDoctor), ("Audit", NavAudit), ("Settings", NavSettings)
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
            var brush = h.FailCount > 0 ? Res("Semantic.Danger") : h.WarnCount > 0 ? Res("Semantic.Warning") : Res("Semantic.Success");
            DotTitleHealth.Fill = brush;
            DotNavDoctor.Fill = brush;

            var cDrive = h.Drives.FirstOrDefault(d => d.DriveLetter.StartsWith("C", StringComparison.OrdinalIgnoreCase));
            var gpuTxt = h.Gpu.Available
                ? (h.Gpu.MemoryUsedMb == 0 && h.Gpu.TemperatureC == 0 ? "RTX 4050 IDLE" : $"RTX 4050 {h.Gpu.MemoryUsedMb}M {h.Gpu.TemperatureC}°C")
                : "GPU N/A";
            TxtStatusLeft.Text = $"VICTUS  ·  RAM {h.RamUsedGb:F1}/{h.RamTotalGb:F1} GB ({h.RamUsedPercent:F0}%)  ·  C: {cDrive?.FreeGb:F1} GB free  ·  {gpuTxt}  ·  {activeCount} Active Repos";
        }
    }

    // ==================== COMMAND PALETTE & SHORTCUTS ====================

    private void BtnPalette_Click(object sender, RoutedEventArgs e) => OpenCommandPalette();

    private void OpenCommandPalette()
    {
        var items = new List<PaletteItem>
        {
            new() { Category = "Action", Title = "New Project Wizard", Subtitle = "Scaffold canonical repo under C:\\Users\\Hp\\dev", Keywords = "new create scaffold", Execute = OpenNewProjectWizard },
            new() { Category = "Action", Title = "Refresh Workspace & Diagnostics", Subtitle = "Rescan repos, Antigravity chats & telemetry", Keywords = "reload sync", Execute = () => _ = _state.RefreshAllAsync() },
            new() { Category = "Forge", Title = "Go to Dashboard", Subtitle = "Global Engineering Control Deck", Keywords = "home overview 1", Execute = () => Navigate("Dashboard") },
            new() { Category = "Forge", Title = "Go to Repositories", Subtitle = "Filterable repository directory", Keywords = "projects repos 2", Execute = () => Navigate("Repositories") },
            new() { Category = "Systems", Title = "Go to AG Chats", Subtitle = "Search Antigravity conversations", Keywords = "conversations 3", Execute = () => Navigate("Conversations") },
            new() { Category = "Systems", Title = "Go to ML Runs", Subtitle = "MLBridge Kaggle & experiment ledger", Keywords = "mlbridge kaggle 4", Execute = () => Navigate("MlRuns") },
            new() { Category = "Meridian", Title = "Go to Meridian Doctor", Subtitle = "System diagnostics & PATH/Python checks", Keywords = "health doctor 5", Execute = () => Navigate("Doctor") },
            new() { Category = "Security", Title = "Go to Audit Log", Subtitle = "Redacted SQLite operational history", Keywords = "audit security 6", Execute = () => Navigate("Audit") },
            new() { Category = "Prefs", Title = "Go to Security & Settings", Subtitle = "Trust boundaries, archived repos & paths", Keywords = "settings trust 7", Execute = () => Navigate("Settings") },
        };

        foreach (var p in _state.Projects)
        {
            var proj = p;
            items.Add(new PaletteItem
            {
                Category = proj.IsArchived ? "Archived" : "Vector",
                Title = $"Open Vector: {proj.Name}",
                Subtitle = $"{proj.StackLabel} · {(proj.Git.IsGitRepo ? proj.Git.Branch : "no git")} · {proj.TrustState}",
                Keywords = $"{proj.Category} {proj.FullPath} {proj.Note}",
                Execute = () => OpenVectorWorkspace(proj)
            });
        }

        foreach (var c in _state.Conversations.Take(20))
        {
            var conv = c;
            items.Add(new PaletteItem
            {
                Category = "AG Chat",
                Title = conv.Title,
                Subtitle = $"{(string.IsNullOrEmpty(conv.NormalizedWorkspacePath) ? "global" : Path.GetFileName(conv.NormalizedWorkspacePath))} · {conv.StepCount} steps",
                Keywords = conv.ConversationId,
                Execute = () =>
                {
                    var res = AppLauncher.OpenConversation(conv.NormalizedWorkspacePath, conv.ConversationId);
                    _state.NotifyToast(res.Message, res.Ok ? ToastKind.Success : ToastKind.Warning);
                }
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
            case Key.D5: Navigate("Doctor"); e.Handled = true; break;
            case Key.D6: Navigate("Audit"); e.Handled = true; break;
            case Key.D7: Navigate("Settings"); e.Handled = true; break;
            case Key.N: OpenNewProjectWizard(); e.Handled = true; break;
            case Key.R: _ = _state.RefreshAllAsync(); e.Handled = true; break;
            case Key.F or Key.OemQuestion:
                if (ViewHost.Content is RepositoriesView rv) rv.FocusSearch();
                else if (ViewHost.Content is ConversationsView cv) cv.FocusSearch();
                else if (ViewHost.Content is MlRunsView mv) mv.FocusSearch();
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
    private void NavDoctor_Click(object sender, RoutedEventArgs e) => Navigate("Doctor");
    private void NavAudit_Click(object sender, RoutedEventArgs e) => Navigate("Audit");
    private void NavSettings_Click(object sender, RoutedEventArgs e) => Navigate("Settings");
    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await _state.RefreshAllAsync();
    private void BtnNewProject_Click(object sender, RoutedEventArgs e) => OpenNewProjectWizard();

    private async void OpenNewProjectWizard()
    {
        var dlg = new NewProjectWindow(_state.Config.DevRoot, _state.Db) { Owner = this };
        if (dlg.ShowDialog() == true && !string.IsNullOrEmpty(dlg.CreatedPath))
        {
            var createdPath = dlg.CreatedPath;
            var createdName = dlg.CreatedName ?? Path.GetFileName(createdPath);
            await _state.RefreshAllAsync(silent: true);
            _state.NotifyToast($"Scaffolded & trusted {createdName}", ToastKind.Success, 4500,
                "Open Vector", () => { if (_state.FindProject(createdPath) is { } p) OpenVectorWorkspace(p); });
        }
    }

    private void BtnToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        _state.StateStore.SetSidebarCollapsed(_sidebarCollapsed);
        ApplySidebarState();
    }

    private void ApplySidebarState()
    {
        SidebarCol.Width = new GridLength(_sidebarCollapsed ? 58 : 210);
        var vis = _sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        foreach (FrameworkElement el in new FrameworkElement[]
        {
            LblNew, HdrForge, HdrSystems, HdrDiag, LblDash, LblRepos, LblConvs, LblMl, LblDoc, LblAudit, LblSettings,
            TxtCntRepos, TxtCntConvs, TxtCntMl, TxtCntAudit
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
    }

    private static Brush Res(string key) => Application.Current.Resources[key] as Brush ?? Brushes.White;
}
