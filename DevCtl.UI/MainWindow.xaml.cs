using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.Infrastructure;

namespace DevCtl.UI;

public partial class MainWindow : Window
{
    private readonly DevCtlConfig _config = DevCtlConfig.CreateDefault();
    private readonly GitInspector _git = new();
    private IReadOnlyList<ProjectInfo> _allProjects = Array.Empty<ProjectInfo>();
    private IReadOnlyList<AntigravityConversation> _allConvs = Array.Empty<AntigravityConversation>();
    private string _activeStackFilter = "ALL";
    private ProjectInfo? _selectedProject;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await RefreshAllAsync();
    }

    private async Task RefreshAllAsync()
    {
        TxtStatus.Text = "Scanning C:\\Users\\Hp\\dev, Git repos, Antigravity conversations, and hardware telemetry...";
        try
        {
            var scanner = new WorkspaceScanner(_config);
            var (projects, allConvs) = await scanner.ScanAsync();
            var healthSvc = new SystemHealthService(_config);
            var health = await healthSvc.CaptureAsync(projects);

            _allProjects = projects;
            _allConvs = allConvs;

            RenderTelemetry(health);
            RenderProjects();
            RenderAllConversations();
            RenderDoctor(health);

            TxtSidebarSummary.Text = $"{projects.Count} projects\n{allConvs.Count} AG chats\n{health.PassCount}✓  {health.WarnCount}⚠  {health.FailCount}✕";
            TxtStatus.Text = $"Last refreshed at {health.CapturedAtLocal:HH:mm:ss} — {projects.Count} projects, {allConvs.Count} top-level Antigravity conversations.";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"Refresh error: {ex.Message}";
        }
    }

    private void RenderTelemetry(SystemHealthSnapshot h)
    {
        TxtRam.Text = $"{h.RamUsedGb:F1}/{h.RamTotalGb:F1} GB ({h.RamUsedPercent:F0}%)";
        BarRam.Value = h.RamUsedPercent;
        BarRam.Foreground = PickThresholdBrush(h.RamUsedPercent, 75, 85);

        var c = h.Drives.FirstOrDefault(d => d.DriveLetter.StartsWith("C", StringComparison.OrdinalIgnoreCase));
        if (c is not null)
        {
            TxtDriveC.Text = $"{c.FreeGb:F1} GB free";
            BarDriveC.Value = c.UsedPercent;
            BarDriveC.Foreground = PickThresholdBrush(c.UsedPercent, 80, 90);
        }

        var d = h.Drives.FirstOrDefault(x => x.DriveLetter.StartsWith("D", StringComparison.OrdinalIgnoreCase));
        if (d is not null)
        {
            TxtDriveD.Text = $"{d.FreeGb:F1} GB free";
            BarDriveD.Value = d.UsedPercent;
        }

        if (h.Gpu.Available)
        {
            TxtGpu.Text = $"{h.Gpu.MemoryUsedMb}/{h.Gpu.MemoryTotalMb}M · {h.Gpu.TemperatureC}°C";
            BarGpu.Value = h.Gpu.MemoryUsedPercent;
        }
        else
        {
            TxtGpu.Text = "N/A";
            BarGpu.Value = 0;
        }

        TxtDoctorBadge.Text = h.FailCount > 0
            ? $"{h.FailCount} Issue(s) · {h.WarnCount} Warn"
            : h.WarnCount > 0
                ? $"Healthy · {h.WarnCount} Warn"
                : $"All {h.PassCount} Checks Pass";
        var badgeBrush = h.FailCount > 0 ? BrushFrom("#F38BA8") : h.WarnCount > 0 ? BrushFrom("#F9E2AF") : BrushFrom("#A6E3A1");
        BadgeDoctor.BorderBrush = badgeBrush;
        TxtDoctorBadge.Foreground = badgeBrush;
    }

    private void RenderProjects()
    {
        var q = (TxtProjectSearch.Text ?? "").Trim();
        var filtered = _allProjects.Where(p =>
            (_activeStackFilter == "ALL" ||
             (_activeStackFilter == "DIRTY" && p.Git.DirtyCount > 0) ||
             p.Stack.ToString().Equals(_activeStackFilter, StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrEmpty(q) ||
             p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             p.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             p.FullPath.Contains(q, StringComparison.OrdinalIgnoreCase))
        ).Select(p => new ProjectCardVm(p, _config.DevRoot)).ToList();

        LstProjects.ItemsSource = filtered;
        if (_selectedProject is not null)
        {
            var refreshed = _allProjects.FirstOrDefault(x => x.FullPath.Equals(_selectedProject.FullPath, StringComparison.OrdinalIgnoreCase));
            if (refreshed is not null) ShowProjectDetail(refreshed);
        }
        else if (filtered.Count > 0)
        {
            LstProjects.SelectedIndex = 0;
        }
    }

    private void ShowProjectDetail(ProjectInfo p)
    {
        _selectedProject = p;
        DetName.Text = p.Name;
        DetPath.Text = p.FullPath;
        DetGitInfo.Text = p.Git.IsGitRepo
            ? $"Git: {p.Git.Branch} @ {p.Git.ShortSha} · {(p.Git.DirtyCount > 0 ? $"{p.Git.DirtyCount} dirty" : "clean")} · Last: {p.Git.LastCommitDate}"
            : "Git: Not initialized";
        DetIdentityInfo.Text = p.Git.IsGitRepo
            ? $"Identity: {p.Git.UserName} <{p.Git.UserEmail}>" + (string.IsNullOrEmpty(p.Git.IdentityWarning) ? "" : $"\n⚠ {p.Git.IdentityWarning}")
            : "Identity: —";
        DetIdentityInfo.Foreground = p.Git.IdentityStatus == GitIdentityStatus.Mismatch ? BrushFrom("#F38BA8") : BrushFrom("#9A9AA8");

        DetMlRun.Text = p.LatestMlRun is not null
            ? $"mlbridge last {p.LatestMlRun.Action}: {p.LatestMlRun.Status} ({p.LatestMlRun.CreatedAtUtc}) -> {p.LatestMlRun.KaggleRef}"
            : p.Governance.HasMlBridgeToml ? "mlbridge configured (.mlbridge.toml) — no runs logged yet" : "";

        DetConvCount.Text = $"{p.ConversationCount} chats";
        LstProjectConvs.ItemsSource = p.Conversations.Select(c => new ConvVm(c)).ToList();
    }

    private void RenderAllConversations()
    {
        var q = (TxtConvSearch.Text ?? "").Trim();
        var filtered = _allConvs.Where(c =>
            string.IsNullOrEmpty(q) ||
            c.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            c.NormalizedWorkspacePath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            c.ConversationId.Contains(q, StringComparison.OrdinalIgnoreCase)
        ).Select(c => new ConvVm(c)).ToList();
        LstAllConvs.ItemsSource = filtered;
    }

    private void RenderDoctor(SystemHealthSnapshot h)
    {
        LstDoctor.ItemsSource = h.Checks.Select(c => new DoctorVm(c)).ToList();
    }

    private void SwitchView(string view)
    {
        ViewProjects.Visibility = view == "Projects" ? Visibility.Visible : Visibility.Collapsed;
        ViewConversations.Visibility = view == "Conversations" ? Visibility.Visible : Visibility.Collapsed;
        ViewHealth.Visibility = view == "Health" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await RefreshAllAsync();
    private void NavProjects_Click(object sender, RoutedEventArgs e) => SwitchView("Projects");
    private void NavConversations_Click(object sender, RoutedEventArgs e) => SwitchView("Conversations");
    private void NavHealth_Click(object sender, RoutedEventArgs e) => SwitchView("Health");

    private void FilterStack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag)
        {
            _activeStackFilter = tag;
            RenderProjects();
        }
    }

    private void TxtProjectSearch_TextChanged(object sender, TextChangedEventArgs e) => RenderProjects();
    private void TxtConvSearch_TextChanged(object sender, TextChangedEventArgs e) => RenderAllConversations();

    private void LstProjects_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstProjects.SelectedItem is ProjectCardVm vm)
            ShowProjectDetail(vm.Model);
    }

    private void BtnOpenDevRoot_Click(object sender, RoutedEventArgs e) => SetStatus(AppLauncher.OpenInExplorer(_config.DevRoot).Message);
    private void BtnOpenVaults_Click(object sender, RoutedEventArgs e) => SetStatus(AppLauncher.OpenInExplorer(_config.VaultsRoot).Message);
    private void BtnOpenPw7_Click(object sender, RoutedEventArgs e) => SetStatus(AppLauncher.OpenInTerminal(_config.DevRoot, false).Message);
    private void BtnOpenGitBash_Click(object sender, RoutedEventArgs e) => SetStatus(AppLauncher.OpenInTerminal(_config.DevRoot, true).Message);

    private void BtnLaunchAg_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is not null) SetStatus(AppLauncher.OpenInAntigravity(_selectedProject.FullPath).Message);
    }
    private void BtnLaunchCode_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is not null) SetStatus(AppLauncher.OpenInVsCode(_selectedProject.FullPath).Message);
    }
    private void BtnLaunchPw7_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is not null) SetStatus(AppLauncher.OpenInTerminal(_selectedProject.FullPath, false).Message);
    }
    private void BtnLaunchBash_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is not null) SetStatus(AppLauncher.OpenInTerminal(_selectedProject.FullPath, true).Message);
    }
    private void BtnLaunchExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is not null) SetStatus(AppLauncher.OpenInExplorer(_selectedProject.FullPath).Message);
    }

    private async void BtnGswPersonal_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is null || !_selectedProject.Git.IsGitRepo) return;
        var (_, msg) = await _git.SwitchIdentityAsync(_selectedProject.FullPath, "personal");
        SetStatus(msg);
        await RefreshAllAsync();
    }

    private async void BtnGswAcademic_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is null || !_selectedProject.Git.IsGitRepo) return;
        var (_, msg) = await _git.SwitchIdentityAsync(_selectedProject.FullPath, "academic");
        SetStatus(msg);
        await RefreshAllAsync();
    }

    private void BtnOpenConvAg_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvVm vm })
        {
            var res = AppLauncher.OpenConversation(vm.Model.NormalizedWorkspacePath, vm.Model.ConversationId);
            Clipboard.SetText($"conversation://{vm.Model.ConversationId}");
            SetStatus($"{res.Message} (copied conversation://{vm.Model.ConversationId[..Math.Min(8, vm.Model.ConversationId.Length)]}...)");
        }
    }

    private void BtnOpenConvBrain_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvVm vm })
            SetStatus(AppLauncher.OpenInExplorer(vm.Model.BrainDirPath).Message);
    }

    private void BtnCopyConvId_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvVm vm })
        {
            Clipboard.SetText(vm.Model.ConversationId);
            SetStatus($"Copied conversation ID: {vm.Model.ConversationId}");
        }
    }

    private void SetStatus(string msg) => TxtStatus.Text = msg;

    private static SolidColorBrush BrushFrom(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
    private static SolidColorBrush PickThresholdBrush(double pct, double warn, double fail)
        => pct >= fail ? BrushFrom("#F38BA8") : pct >= warn ? BrushFrom("#F9E2AF") : BrushFrom("#A6E3A1");

    public sealed class ProjectCardVm
    {
        public ProjectInfo Model { get; }
        public string Name => Model.Name;
        public string StackLabel => Model.StackLabel;
        public string RelativePath { get; }
        public string ConvBadge => $"{Model.ConversationCount} AG";
        public string GitBadge => Model.Git.IsGitRepo
            ? $"⎇ {Model.Git.Branch}" + (Model.Git.DirtyCount > 0 ? $" · {Model.Git.DirtyCount} dirty" : " · clean")
            : "○ no git";
        public Brush GitBrush => !Model.Git.IsGitRepo ? BrushFrom("#9A9AA8")
            : Model.Git.DirtyCount > 0 ? BrushFrom("#F9E2AF") : BrushFrom("#A6E3A1");
        public string IdentityBadge => Model.Git.IdentityStatus switch
        {
            GitIdentityStatus.PersonalOk => "● personal",
            GitIdentityStatus.AcademicOk => "● academic",
            GitIdentityStatus.Mismatch => "⚠ ID MISMATCH",
            _ => ""
        };
        public Brush IdentityBrush => Model.Git.IdentityStatus == GitIdentityStatus.Mismatch
            ? BrushFrom("#F38BA8") : BrushFrom("#9A9AA8");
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
            ? "global"
            : Path.GetFileName(Model.NormalizedWorkspacePath);
        public string MetaLine => $"{Model.LastModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {Model.StepCount} steps · {Model.ConversationId[..Math.Min(8, Model.ConversationId.Length)]}";
        public ConvVm(AntigravityConversation model) => Model = model;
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
                DoctorSeverity.Pass => ("PASS", BrushFrom("#1B3322"), BrushFrom("#A6E3A1")),
                DoctorSeverity.Warn => ("WARN", BrushFrom("#382F19"), BrushFrom("#F9E2AF")),
                _ => ("FAIL", BrushFrom("#3B1B24"), BrushFrom("#F38BA8"))
            };
        }
    }
}
