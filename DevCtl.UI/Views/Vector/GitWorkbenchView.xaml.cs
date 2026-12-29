using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.Infrastructure.Git;
using DevCtl.UI.Controls;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Vector;

public partial class GitWorkbenchView : UserControl
{
    private readonly WorkstationState _state;
    private readonly GitGraphService _graph = new();
    private readonly GitDiffService _diff = new();
    private readonly GitActionService _actions = new();

    private ProjectInfo _project;
    private bool _chronological;
    private bool _suppressBranchEvent;
    private string? _selectedCommitHash;
    private GswIdentityReport? _gswReport;
    private IReadOnlyList<GitCommitNode> _allCommits = Array.Empty<GitCommitNode>();
    private IReadOnlyList<GitWorkingTreeFile> _workingFiles = Array.Empty<GitWorkingTreeFile>();

    // Drag-to-pan state on vertical commit graph
    private bool _isPanning;
    private Point _panStartPoint;
    private double _panStartOffset;
    private ScrollViewer? _commitScrollViewer;

    // Event-driven .git watcher (0% idle polling; disposed cleanly on Unloaded)
    private FileSystemWatcher? _gitWatcher;
    private CancellationTokenSource? _watcherDebounceCts;
    private long _diffRequestVersion;

    public GitWorkbenchView(WorkstationState state, ProjectInfo project)
    {
        _state = state;
        _project = project;
        InitializeComponent();

        Loaded += async (_, _) =>
        {
            try
            {
                SetupGitWatcher();
                await ReloadAllAsync();
            }
            catch { }
        };
        Unloaded += (_, _) => DisposeWatcher();
    }

    public void UpdateProject(ProjectInfo updated) => _project = updated;

    private void SetupGitWatcher()
    {
        var gitDir = Path.Combine(_project.FullPath, ".git");
        if (!Directory.Exists(gitDir)) return;
        try
        {
            _gitWatcher = new FileSystemWatcher(gitDir)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
            };
            _gitWatcher.Changed += OnGitDirChanged;
            _gitWatcher.Created += OnGitDirChanged;
            _gitWatcher.Renamed += OnGitDirChanged;
            _gitWatcher.EnableRaisingEvents = true;
        }
        catch { }
    }

    private void DisposeWatcher()
    {
        var prev = Interlocked.Exchange(ref _watcherDebounceCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            try { prev.Dispose(); } catch { }
        }
        if (_gitWatcher is not null)
        {
            _gitWatcher.EnableRaisingEvents = false;
            _gitWatcher.Dispose();
            _gitWatcher = null;
        }
    }

    private void OnGitDirChanged(object sender, FileSystemEventArgs e)
    {
        var name = Path.GetFileName(e.FullPath);
        if (!name.Equals("HEAD", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("index", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("FETCH_HEAD", StringComparison.OrdinalIgnoreCase))
            return;

        var old = Interlocked.Exchange(ref _watcherDebounceCts, null);
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }
        var cts = new CancellationTokenSource();
        _watcherDebounceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, cts.Token);
                await Dispatcher.InvokeAsync(async () =>
                {
                    if (IsLoaded) await ReloadAllAsync(preserveDiff: true);
                });
            }
            catch { }
        });
    }

    public async Task ReloadAllAsync(bool preserveDiff = false)
    {
        if (!_project.Git.IsGitRepo)
        {
            TxtIdentityBanner.Text = "Not a Git repository";
            DiffViewer.ShowPlaceholder("Initialize Git in this repository to use the Vector Git Workbench.");
            return;
        }

        var commitsTask = Task.Run(() => _graph.LoadGraphAsync(_project.FullPath, 180, _chronological));
        var branchesTask = Task.Run(() => _graph.GetBranchesAsync(_project.FullPath));
        var treeTask = Task.Run(() => _actions.GetWorkingTreeAsync(_project.FullPath));
        var gswTask = Task.Run(() => _state.Gsw.InspectAsync(_project.FullPath));

        await Task.WhenAll(commitsTask, branchesTask, treeTask, gswTask);

        _allCommits = commitsTask.Result;
        _workingFiles = treeTask.Result;
        _gswReport = gswTask.Result;

        RenderBranches(branchesTask.Result);
        RenderIdentity(_gswReport);
        RenderCommitList(TxtGraphFilter.Text);
        RenderWorkingTree();

        if (!preserveDiff && _allCommits.Count > 0 && PanelGraphMode.Visibility == Visibility.Visible)
        {
            LstCommits.SelectedIndex = 0;
        }
    }

    private void RenderBranches(IReadOnlyList<GitBranchInfo> branches)
    {
        _suppressBranchEvent = true;
        try
        {
            var local = branches.Where(b => !b.IsRemote).ToList();
            CmbBranches.ItemsSource = local.Select(b => b.Name).ToList();
            var cur = local.FirstOrDefault(b => b.IsCurrent);
            if (cur is not null) CmbBranches.SelectedItem = cur.Name;
        }
        finally
        {
            _suppressBranchEvent = false;
        }
    }

    private void RenderIdentity(GswIdentityReport rep)
    {
        bool ok = rep.AuthorMatchesRemote && rep.GhMatchesRemote;
        bool warnOnly = ok && rep.CredentialContextWarning;

        DotIdentity.Fill = !ok ? UiRes.Brush("Semantic.Danger")
            : warnOnly ? UiRes.Brush("Semantic.Warning")
            : UiRes.Brush("Semantic.Success");

        var gh = rep.ActiveGhAccount ?? "gh?";
        var owner = rep.RemoteOwner ?? "local";
        TxtIdentityBanner.Text = !ok
            ? $"MISMATCH · {rep.EffectiveUserEmail} vs origin:{owner} (gh:{gh})"
            : $"{rep.EffectiveUserName} · origin:{owner} · gh:{gh}" + (warnOnly ? " · GCM unpinned" : "");
        IdentityPill.ToolTip = $"Author: {rep.EffectiveUserName} <{rep.EffectiveUserEmail}>\nOrigin: {rep.OriginRemoteUrl}\nActive gh CLI: {gh}\nGCM Helper: {rep.CredentialHelper ?? "default"} ({rep.LocalCredentialUsername ?? "unpinned"})";

        IdentityPill.BorderBrush = !ok ? UiRes.Brush("Semantic.Danger")
            : warnOnly ? UiRes.Brush("Semantic.Warning")
            : UiRes.Brush("Border.Subtle");

        BtnQuickGswFix.Content = !ok ? "Fix gsw" : "Pin GCM";
        BtnQuickGswFix.Visibility = !ok || warnOnly ? Visibility.Visible : Visibility.Collapsed;
        BtnLinkRemoteToggle.Visibility = string.IsNullOrWhiteSpace(rep.OriginRemoteUrl) ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(rep.OriginRemoteUrl))
            PanelLinkRemote.Visibility = Visibility.Collapsed;
        TxtCommitAuthorMini.Text = $"{rep.EffectiveUserName} <{rep.EffectiveUserEmail}>";
    }

    private void RenderCommitList(string? query)
    {
        var q = (query ?? "").Trim();
        IEnumerable<GitCommitNode> items = _allCommits;
        if (!string.IsNullOrEmpty(q))
        {
            items = items.Where(c =>
                c.Subject.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.ShortHash.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.AuthorName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Refs.Any(r => r.Name.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }

        var vms = items.Select(c => new CommitRowVm(c)).ToList();
        LstCommits.ItemsSource = vms;
        ModeGraphBtn.Content = $"Commit Graph ({_allCommits.Count})";
    }

    private void RenderWorkingTree()
    {
        var vms = _workingFiles.Select(f => new WorkingFileVm(f)).ToList();
        LstWorkingFiles.ItemsSource = vms;
        TxtCleanTree.Visibility = vms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        int stagedCount = _workingFiles.Count(f => f.IsStaged);
        int unstagedCount = _workingFiles.Count(f => f.IsUnstaged || f.IsUntracked);
        ModeChangesBtn.Content = $"Changes & Commit ({_workingFiles.Count})";
        TxtStageSummary.Text = $"{stagedCount} staged · {unstagedCount} unstaged";
        BtnCommit.Content = $"Commit Staged ({stagedCount})";
        BtnCommit.IsEnabled = stagedCount > 0;
    }

    // ==================== MODE & ORDER TOGGLES ====================

    private void ModeGraph_Click(object sender, RoutedEventArgs e)
    {
        ModeGraphBtn.Style = Application.Current.Resources["ChipButtonActive"] as Style;
        ModeChangesBtn.Style = Application.Current.Resources["ChipButton"] as Style;
        PanelGraphMode.Visibility = Visibility.Visible;
        PanelChangesMode.Visibility = Visibility.Collapsed;
        BtnOrderToggle.Visibility = Visibility.Visible;
    }

    private void ModeChanges_Click(object sender, RoutedEventArgs e)
    {
        ModeGraphBtn.Style = Application.Current.Resources["ChipButton"] as Style;
        ModeChangesBtn.Style = Application.Current.Resources["ChipButtonActive"] as Style;
        PanelGraphMode.Visibility = Visibility.Collapsed;
        PanelChangesMode.Visibility = Visibility.Visible;
        BtnOrderToggle.Visibility = Visibility.Collapsed;
        PanelCommitDetail.Visibility = Visibility.Collapsed;
    }

    private async void BtnOrderToggle_Click(object sender, RoutedEventArgs e)
    {
        _chronological = !_chronological;
        BtnOrderToggle.Content = _chronological ? "Oldest ↓" : "Newest ↓";
        _allCommits = await Task.Run(() => _graph.LoadGraphAsync(_project.FullPath, 180, _chronological));
        RenderCommitList(TxtGraphFilter.Text);
    }

    private void TxtGraphFilter_TextChanged(object sender, TextChangedEventArgs e) => RenderCommitList(TxtGraphFilter.Text);

    // ==================== COMMIT INSPECTION & DELTA DIFF ====================

    private async void LstCommits_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstCommits.SelectedItem is not CommitRowVm vm) return;
        _selectedCommitHash = vm.Node.Hash;

        PanelCommitDetail.Visibility = Visibility.Visible;
        TxtDetSha.Text = vm.Node.ShortHash;
        TxtDetSubject.Text = vm.Node.Subject;
        TxtDetMeta.Text = $"{vm.Node.AuthorName} <{vm.Node.AuthorEmail}>  ·  {vm.Node.AuthoredUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
        TxtDetBody.Visibility = Visibility.Collapsed;
        DiffViewer.ShowLoading($"Commit {vm.Node.ShortHash}");

        var detail = await Task.Run(() => _graph.GetCommitDetailAsync(_project.FullPath, vm.Node.Hash));
        if (_selectedCommitHash != vm.Node.Hash) return;

        string? firstFile = null;
        if (detail is not null)
        {
            var parents = detail.Parents.Count == 0 ? "root" : string.Join(", ", detail.Parents.Select(p => p[..Math.Min(7, p.Length)]));
            TxtDetMeta.Text = $"{detail.AuthorName} <{detail.AuthorEmail}>  ·  {detail.AuthoredUtc.ToLocalTime():yyyy-MM-dd HH:mm}  ·  parents: {parents}";
            if (!string.IsNullOrWhiteSpace(detail.Body))
            {
                TxtDetBody.Text = detail.Body;
                TxtDetBody.Visibility = Visibility.Visible;
            }
            LstCommitFiles.ItemsSource = detail.Files.Select(f => new CommitFileVm(f)).ToList();
            firstFile = detail.Files.FirstOrDefault()?.Path;
        }

        // Load first changed file for near-instant git-delta rendering; user can click Full Patch anytime
        long diffVer = Interlocked.Increment(ref _diffRequestVersion);
        var (lines, usedDelta, note) = await Task.Run(() => _diff.GetCommitDiffAsync(_project.FullPath, vm.Node.Hash, firstFile));
        if (_selectedCommitHash != vm.Node.Hash || diffVer != Volatile.Read(ref _diffRequestVersion)) return;
        var title = firstFile is not null ? $"{firstFile} @ {vm.Node.ShortHash}" : $"Commit {vm.Node.ShortHash}";
        DiffViewer.RenderDiff(title, lines, usedDelta, note);
    }

    private async void BtnCommitFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CommitFileVm fvm } || string.IsNullOrEmpty(_selectedCommitHash)) return;
        var sha = _selectedCommitHash;
        long diffVer = Interlocked.Increment(ref _diffRequestVersion);
        DiffViewer.ShowLoading(fvm.Path);
        var (lines, usedDelta, note) = await Task.Run(() => _diff.GetCommitDiffAsync(_project.FullPath, sha, fvm.Path));
        if (diffVer != Volatile.Read(ref _diffRequestVersion) || !IsLoaded) return;
        DiffViewer.RenderDiff($"{fvm.Path} @ {sha[..7]}", lines, usedDelta, note);
    }

    private async void BtnShowFullCommitPatch_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_selectedCommitHash)) return;
        var sha = _selectedCommitHash;
        long diffVer = Interlocked.Increment(ref _diffRequestVersion);
        DiffViewer.ShowLoading($"Commit {sha[..7]}");
        var (lines, usedDelta, note) = await Task.Run(() => _diff.GetCommitDiffAsync(_project.FullPath, sha));
        if (diffVer != Volatile.Read(ref _diffRequestVersion) || !IsLoaded) return;
        DiffViewer.RenderDiff($"Commit {sha[..7]} (all files)", lines, usedDelta, note);
    }

    private void BtnCopyCommitSha_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_selectedCommitHash))
        {
            Clipboard.SetText(_selectedCommitHash);
            _state.NotifyToast($"Copied commit SHA {_selectedCommitHash[..7]}", ToastKind.Info, 1800);
        }
    }

    // ==================== WORKING TREE DIFF, STAGE & COMMIT ====================

    private async void LstWorkingFiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstWorkingFiles.SelectedItem is not WorkingFileVm vm) return;
        PanelCommitDetail.Visibility = Visibility.Collapsed;
        var f = vm.Model;
        bool showStaged = f.IsStaged && !f.IsUnstaged;
        long diffVer = Interlocked.Increment(ref _diffRequestVersion);
        DiffViewer.ShowLoading(f.RelativePath);
        var (lines, usedDelta, note) = await Task.Run(() =>
            _diff.GetWorkingFileDiffAsync(_project.FullPath, f.RelativePath, showStaged, f.IsUntracked));
        if (diffVer != Volatile.Read(ref _diffRequestVersion) || !IsLoaded) return;
        DiffViewer.RenderDiff($"{f.RelativePath} ({(f.IsUntracked ? "untracked" : showStaged ? "staged" : "unstaged")})", lines, usedDelta, note);
    }

    private async void BtnStageOne_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { Tag: WorkingFileVm vm }) return;
        var (ok, msg) = await Task.Run(() => _actions.StageFileAsync(_project.FullPath, vm.RelativePath));
        _state.NotifyToast(msg, ok ? ToastKind.Success : ToastKind.Danger, 1800);
        await ReloadAllAsync(preserveDiff: true);
    }

    private async void BtnUnstageOne_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { Tag: WorkingFileVm vm }) return;
        var (ok, msg) = await Task.Run(() => _actions.UnstageFileAsync(_project.FullPath, vm.RelativePath));
        _state.NotifyToast(msg, ok ? ToastKind.Info : ToastKind.Danger, 1800);
        await ReloadAllAsync(preserveDiff: true);
    }

    private async void BtnStageAll_Click(object sender, RoutedEventArgs e)
    {
        await _state.ExecuteCommandAsync("git.stage-all", targetProject: _project, revealDrawerOnTracked: false);
        await ReloadAllAsync(preserveDiff: true);
    }

    private async void BtnUnstageAll_Click(object sender, RoutedEventArgs e)
    {
        await _state.ExecuteCommandAsync("git.unstage-all", targetProject: _project, revealDrawerOnTracked: false);
        await ReloadAllAsync(preserveDiff: true);
    }

    private async void BtnCommit_Click(object sender, RoutedEventArgs e)
    {
        var subject = (TxtCommitSubject.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(subject))
        {
            _state.NotifyToast("Enter a commit summary before committing.", ToastKind.Warning, 2400);
            TxtCommitSubject.Focus();
            return;
        }

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["message"] = subject,
            ["body"] = (TxtCommitBody.Text ?? "").Trim()
        };

        var (_, res) = await _state.ExecuteCommandAsync("git.commit", parameters, targetProject: _project);
        if (res.Ok)
        {
            TxtCommitSubject.Text = "";
            TxtCommitBody.Text = "";
            await ReloadAllAsync();
        }
    }

    // ==================== BRANCHES, REMOTE & GSW GUARD ====================

    private async void CmbBranches_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressBranchEvent || CmbBranches.SelectedItem is not string targetBranch) return;
        if (targetBranch.Equals(_project.Git.Branch, StringComparison.Ordinal)) return;

        var (_, res) = await _state.ExecuteCommandAsync("git.branch-switch",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["branch"] = targetBranch },
            targetProject: _project);
        await ReloadAllAsync();
    }

    private void BtnNewBranchToggle_Click(object sender, RoutedEventArgs e)
    {
        PanelNewBranch.Visibility = PanelNewBranch.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (PanelNewBranch.Visibility == Visibility.Visible) TxtNewBranch.Focus();
    }

    private async void BtnCreateBranch_Click(object sender, RoutedEventArgs e) => await CreateBranchFromInputAsync();

    private async void TxtNewBranch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await CreateBranchFromInputAsync();
    }

    private async Task CreateBranchFromInputAsync()
    {
        var name = (TxtNewBranch.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        var (_, res) = await _state.ExecuteCommandAsync("git.branch-create",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["branch"] = name },
            targetProject: _project);
        if (res.Ok)
        {
            TxtNewBranch.Text = "";
            PanelNewBranch.Visibility = Visibility.Collapsed;
            await ReloadAllAsync();
        }
    }

    private async void BtnQuickGswFix_Click(object sender, RoutedEventArgs e)
    {
        var targetProfile = _gswReport?.RemoteOwner?.Contains("24f2009374", StringComparison.OrdinalIgnoreCase) == true
            ? "academic" : "personal";
        await _state.ExecuteCommandAsync("git.gsw-switch",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["profile"] = targetProfile },
            targetProject: _project);
        await ReloadAllAsync(preserveDiff: true);
    }

    private async void BtnFetch_Click(object sender, RoutedEventArgs e)
    {
        await _state.ExecuteCommandAsync("git.fetch", targetProject: _project);
        await ReloadAllAsync(preserveDiff: true);
    }

    private async void BtnPull_Click(object sender, RoutedEventArgs e)
    {
        await _state.ExecuteCommandAsync("git.pull", targetProject: _project);
        await ReloadAllAsync();
    }

    private async void BtnPush_Click(object sender, RoutedEventArgs e)
    {
        await _state.ExecuteCommandAsync("git.push", targetProject: _project);
        await ReloadAllAsync(preserveDiff: true);
    }

    private async void BtnRefreshGit_Click(object sender, RoutedEventArgs e) => await ReloadAllAsync(preserveDiff: true);

    private void BtnCloneRepo_Click(object sender, RoutedEventArgs e)
    {
        var defaultScope = _project.FullPath.Contains("\\academic\\", StringComparison.OrdinalIgnoreCase)
            ? "academic" : null;
        _state.RequestOpenCloneWizard(defaultScope);
    }

    private void BtnLinkRemoteToggle_Click(object sender, RoutedEventArgs e)
    {
        PanelLinkRemote.Visibility = PanelLinkRemote.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (PanelLinkRemote.Visibility == Visibility.Visible)
            TxtLinkRemoteUrl.Focus();
    }

    private void BtnLinkRemoteClose_Click(object sender, RoutedEventArgs e) => PanelLinkRemote.Visibility = Visibility.Collapsed;

    private async void TxtLinkRemoteUrl_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await SubmitLinkRemoteAsync();
        else if (e.Key == Key.Escape) PanelLinkRemote.Visibility = Visibility.Collapsed;
    }

    private async void BtnLinkRemoteSubmit_Click(object sender, RoutedEventArgs e) => await SubmitLinkRemoteAsync();

    private async Task SubmitLinkRemoteAsync()
    {
        var url = (TxtLinkRemoteUrl.Text ?? "").Trim();
        var (valid, err, _) = GitActionService.ValidateCloneUrl(url);
        if (!valid)
        {
            _state.NotifyToast(err ?? "Invalid .git URL.", ToastKind.Danger, 3200);
            TxtLinkRemoteUrl.Focus();
            return;
        }

        var scope = _project.FullPath.Contains("\\academic\\", StringComparison.OrdinalIgnoreCase)
            ? "academic" : GitActionService.InferScopeFromUrl(url);
        var (_, res) = await _state.ExecuteCommandAsync("git.remote-add",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["url"] = url, ["scope"] = scope },
            targetProject: _project);
        if (res.Ok)
        {
            TxtLinkRemoteUrl.Text = "";
            PanelLinkRemote.Visibility = Visibility.Collapsed;
            await ReloadAllAsync();
        }
    }

    // ==================== CLICK-AND-DRAG VERTICAL GRAPH PANNING ====================

    private void LstCommits_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _commitScrollViewer ??= FindScrollViewer(LstCommits);
        if (_commitScrollViewer is null) return;
        _isPanning = true;
        _panStartPoint = e.GetPosition(LstCommits);
        _panStartOffset = _commitScrollViewer.VerticalOffset;
    }

    private void LstCommits_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning || _commitScrollViewer is null || e.LeftButton != MouseButtonState.Pressed) return;
        var cur = e.GetPosition(LstCommits);
        double deltaY = cur.Y - _panStartPoint.Y;
        if (Math.Abs(deltaY) > 5)
        {
            // Dragging upward scrolls downward (backwards into older commits in default newest-first mode)
            _commitScrollViewer.ScrollToVerticalOffset(Math.Max(0, _panStartOffset - deltaY));
        }
    }

    private void LstCommits_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _isPanning = false;

    private static ScrollViewer? FindScrollViewer(DependencyObject d)
    {
        if (d is ScrollViewer sv) return sv;
        int count = VisualTreeHelper.GetChildrenCount(d);
        for (int i = 0; i < count; i++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(d, i));
            if (found is not null) return found;
        }
        return null;
    }

    // ==================== VIEW MODELS ====================

    public sealed class RefPillVm
    {
        public string Label { get; }
        public Brush Bg { get; }
        public Brush Border { get; }
        public Brush Fg { get; }
        public RefPillVm(GitRefBadge b)
        {
            Label = b.Kind == GitRefKind.Head ? $"HEAD → {b.Name}" : b.Name;
            (Bg, Border, Fg) = b.Kind switch
            {
                GitRefKind.Head => (UiRes.Brush("Accent.ForgeSoft"), UiRes.Brush("Accent.ForgeBorder"), UiRes.Brush("Accent.Forge")),
                GitRefKind.LocalBranch => (UiRes.Brush("Accent.VectorSoft"), UiRes.Brush("Accent.VectorBorder"), UiRes.Brush("Accent.Vector")),
                GitRefKind.Tag => (UiRes.Brush("Semantic.GoldSoft"), UiRes.Brush("Semantic.Gold"), UiRes.Brush("Semantic.Gold")),
                _ => (UiRes.Brush("Surface.Raised"), UiRes.Brush("Border.Subtle"), UiRes.Brush("Text.Secondary"))
            };
        }
    }

    public sealed class CommitRowVm
    {
        public GitCommitNode Node { get; }
        public string Subject => Node.Subject;
        public string ShortHash => Node.ShortHash;
        public string MetaLine => $"{Node.AuthorName} · {WorkstationState.RelativeTime(Node.AuthoredUtc)}";
        public IReadOnlyList<RefPillVm> RefBadges { get; }
        public CommitRowVm(GitCommitNode node)
        {
            Node = node;
            RefBadges = node.Refs.Select(r => new RefPillVm(r)).ToList();
        }
    }

    public sealed class CommitFileVm
    {
        public GitCommitFileChange Model { get; }
        public string Status => Model.Status;
        public string Path => Model.Path;
        public string Stats => $"+{Model.Additions} -{Model.Deletions}";
        public Brush StatusFg => Model.Status switch
        {
            "A" => UiRes.Brush("Semantic.Success"),
            "D" => UiRes.Brush("Semantic.Danger"),
            _ => UiRes.Brush("Semantic.Warning")
        };
        public CommitFileVm(GitCommitFileChange m) => Model = m;
    }

    public sealed class WorkingFileVm
    {
        public GitWorkingTreeFile Model { get; }
        public string RelativePath => Model.RelativePath;
        public string StatusBadge => Model.StatusCode;
        public string StatBadge => Model.StatBadge;
        public string StateHint => Model.IsConflicted ? "CONFLICTED"
            : Model.IsUntracked ? "Untracked"
            : Model.IsStaged && Model.IsUnstaged ? "Staged + Unstaged"
            : Model.IsStaged ? "Staged for commit"
            : "Unstaged change";
        public Visibility CanStageVis => (Model.IsUnstaged || Model.IsUntracked) ? Visibility.Visible : Visibility.Collapsed;
        public Visibility CanUnstageVis => Model.IsStaged ? Visibility.Visible : Visibility.Collapsed;
        public Brush BadgeBg => Model.IsConflicted ? UiRes.Brush("Semantic.DangerSoft")
            : Model.IsStaged ? UiRes.Brush("Semantic.SuccessSoft")
            : Model.IsUntracked ? UiRes.Brush("Accent.VectorSoft")
            : UiRes.Brush("Semantic.WarningSoft");
        public Brush BadgeFg => Model.IsConflicted ? UiRes.Brush("Semantic.Danger")
            : Model.IsStaged ? UiRes.Brush("Semantic.Success")
            : Model.IsUntracked ? UiRes.Brush("Accent.Vector")
            : UiRes.Brush("Semantic.Warning");
        public WorkingFileVm(GitWorkingTreeFile m) => Model = m;
    }
}
