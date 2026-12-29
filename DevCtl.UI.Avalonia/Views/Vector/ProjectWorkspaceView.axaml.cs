using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Integrations;
using DevCtl.UI.Avalonia.Services;

namespace DevCtl.UI.Avalonia.Views.Vector;

public partial class ProjectWorkspaceView : UserControl
{
    private readonly AvaloniaWorkstationHost? _host;
    private readonly Action? _onBack;
    private readonly Action<ProjectInfo>? _onExploreFiles;
    private readonly GitGraphService _gitGraph = new();
    private readonly GitDiffService _gitDiff = new();
    private readonly RoadmapFileService _roadmapSvc = new();

    private ProjectInfo? _project;
    private string _activeTab = "Git";
    private bool _suppressClusterEvents;
    private bool _gitLoading;
    private bool _roadmapRawMode;
    private RoadmapDocument? _roadmapDoc;
    private string? _selectedDiffFile;
    private bool _selectedDiffStaged;
    private string? _selectedDiffCommit;
    private IReadOnlyList<GswProfile> _gswProfiles = Array.Empty<GswProfile>();

    private sealed record ClusterOption(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record BranchOption(string Name, bool IsCurrent, bool IsRemote)
    {
        public override string ToString() => IsCurrent ? $"* {Name}" : (IsRemote ? $"{Name} (remote)" : Name);
    }

    private sealed record GswProfileOption(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    public ProjectWorkspaceView()
    {
        InitializeComponent();
    }

    public ProjectWorkspaceView(
        AvaloniaWorkstationHost host,
        ProjectInfo project,
        string? initialTab = null,
        Action? onBack = null,
        Action<ProjectInfo>? onExploreFiles = null)
    {
        _host = host;
        _project = project;
        _onBack = onBack;
        _onExploreFiles = onExploreFiles;

        InitializeComponent();
        BuildRunCards();
        RenderHeader();
        PopulateClusterPickers();
        PopulateGswProfilePicker();

        var tab = string.IsNullOrWhiteSpace(initialTab) ? "Git" : initialTab;
        SelectTab(tab);
    }

    public void UpdateProject(ProjectInfo project)
    {
        _project = project;
        RenderHeader();
        PopulateClusterPickers();
        RefreshActiveTab();
    }

    public void SelectTab(string tabKey)
    {
        var normalized = tabKey?.Trim().ToLowerInvariant() switch
        {
            "mlbridge" or "ml" or "kaggle" => "MlBridge",
            "roadmap" or "stage" or "projectstage" => "Roadmap",
            "tasks" or "task" => "Tasks",
            "run" or "verify" => "Run",
            _ => "Git"
        };

        _activeTab = normalized;

        GitPanel.IsVisible = normalized == "Git";
        MlBridgePanel.IsVisible = normalized == "MlBridge";
        RoadmapPanel.IsVisible = normalized == "Roadmap";
        TasksPanel.IsVisible = normalized == "Tasks";
        RunPanel.IsVisible = normalized == "Run";

        SetTabClass(TabGitButton, normalized == "Git");
        SetTabClass(TabMlBridgeButton, normalized == "MlBridge");
        SetTabClass(TabRoadmapButton, normalized == "Roadmap");
        SetTabClass(TabTasksButton, normalized == "Tasks");
        SetTabClass(TabRunButton, normalized == "Run");

        RefreshActiveTab();
    }

    private void OnTabGitClick(object? sender, RoutedEventArgs e) => SelectTab("Git");
    private void OnTabMlBridgeClick(object? sender, RoutedEventArgs e) => SelectTab("MlBridge");
    private void OnTabRoadmapClick(object? sender, RoutedEventArgs e) => SelectTab("Roadmap");
    private void OnTabTasksClick(object? sender, RoutedEventArgs e) => SelectTab("Tasks");
    private void OnTabRunClick(object? sender, RoutedEventArgs e) => SelectTab("Run");

    private void RefreshActiveTab()
    {
        if (_host is null || _project is null) return;
        switch (_activeTab)
        {
            case "Git":
                _ = LoadGitWorkbenchAsync();
                break;
            case "MlBridge":
                RenderMlBridgeDeck();
                break;
            case "Roadmap":
                LoadRoadmap();
                break;
            case "Tasks":
                RenderTasks();
                break;
            case "Run":
                BuildRunCards();
                break;
        }
    }

    private static void SetTabClass(Button btn, bool active)
    {
        btn.Classes.Clear();
        btn.Classes.Add(active ? "vtab-active" : "vtab");
    }

    private IBrush GetBrush(string key, string fallbackHex)
    {
        if (Application.Current?.TryFindResource(key, out var res) == true && res is IBrush b)
            return b;
        return new SolidColorBrush(Color.Parse(fallbackHex));
    }

    private static IBrush HexBrush(string hex, string fallback = "#7C7886")
    {
        try
        {
            return new SolidColorBrush(Color.Parse(hex));
        }
        catch
        {
            return new SolidColorBrush(Color.Parse(fallback));
        }
    }

    // ==================== HEADER ====================

    private void RenderHeader()
    {
        if (_project is null || _host is null) return;
        var p = _project;

        ProjectTitleText.Text = p.Name;
        ProjectPathText.Text = p.FullPath;

        if (p.Git.IsGitRepo)
        {
            BranchBadgeText.Text = string.IsNullOrWhiteSpace(p.Git.Branch) ? "HEAD" : p.Git.Branch;
            BranchBadge.IsVisible = true;
            if (p.Git.DirtyCount > 0)
            {
                DirtyBadgeText.Text = $"{p.Git.DirtyCount} dirty";
                DirtyBadge.IsVisible = true;
            }
            else
            {
                DirtyBadge.IsVisible = false;
            }
        }
        else
        {
            BranchBadgeText.Text = "no git";
            DirtyBadge.IsVisible = false;
        }

        var primary = _host.ResolveCluster(p.EffectivePrimaryClusterId);
        ClusterBadgeText.Text = primary.Name;
        ClusterBadge.BorderBrush = HexBrush(primary.ColorHex, "#3D3A4A");

        var isTrusted = p.TrustState == ProjectTrustState.Trusted;
        TrustToggleButton.Content = isTrusted ? "● Trusted" : "○ Untrusted";
        TrustToggleButton.Foreground = isTrusted ? GetBrush("SemSuccess", "#65B380") : GetBrush("SemWarning", "#D9A85B");

        PinToggleButton.Content = p.IsPinned ? "★" : "☆";
        PinToggleButton.Foreground = p.IsPinned ? GetBrush("AccentForge", "#D2865C") : GetBrush("TextSecondary", "#B2AEB8");

        ExploreFilesButton.IsEnabled = _onExploreFiles is not null;
    }

    private void PopulateClusterPickers()
    {
        if (_host is null || _project is null) return;
        _suppressClusterEvents = true;
        try
        {
            var clusters = _host.Clusters;
            var primaryItems = clusters.Select(c => new ClusterOption(c.Id, c.Name)).ToList();
            var secondaryItems = new List<ClusterOption> { new("", "(None)") };
            secondaryItems.AddRange(primaryItems);

            PrimaryClusterCombo.ItemsSource = primaryItems;
            SecondaryClusterCombo.ItemsSource = secondaryItems;

            var effPrimary = _project.EffectivePrimaryClusterId;
            PrimaryClusterCombo.SelectedItem = primaryItems.FirstOrDefault(x => x.Id.Equals(effPrimary, StringComparison.OrdinalIgnoreCase))
                                               ?? primaryItems.FirstOrDefault();

            var sec = _project.SecondaryClusterId ?? "";
            SecondaryClusterCombo.SelectedItem = secondaryItems.FirstOrDefault(x => x.Id.Equals(sec, StringComparison.OrdinalIgnoreCase))
                                                 ?? secondaryItems[0];
        }
        finally
        {
            _suppressClusterEvents = false;
        }
    }

    private void PopulateGswProfilePicker()
    {
        if (_host is null) return;
        _gswProfiles = _host.Gsw.Profiles.LoadAll();
        var options = _gswProfiles.Select(p => new GswProfileOption(p.Id, p.Label)).ToList();
        options.Add(new GswProfileOption("reset", "Reset local pin"));
        GswProfileCombo.ItemsSource = options;
        if (options.Count > 0 && GswProfileCombo.SelectedItem is null)
            GswProfileCombo.SelectedIndex = 0;
    }

    private void OnBackClick(object? sender, RoutedEventArgs e) => _onBack?.Invoke();

    private void OnTrustToggleClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null || _project is null) return;
        var next = _project.TrustState == ProjectTrustState.Trusted
            ? ProjectTrustState.Untrusted
            : ProjectTrustState.Trusted;
        _host.SetTrust(_project, next);
        _project = _host.FindProject(_project.FullPath) ?? (_project with { TrustState = next });
        RenderHeader();
    }

    private void OnPinToggleClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null || _project is null) return;
        _host.TogglePin(_project);
        _project = _host.FindProject(_project.FullPath) ?? (_project with { IsPinned = !_project.IsPinned });
        RenderHeader();
    }

    private void OnClusterSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressClusterEvents || _host is null || _project is null) return;
        if (PrimaryClusterCombo.SelectedItem is not ClusterOption primaryOpt) return;
        var secondaryOpt = SecondaryClusterCombo.SelectedItem as ClusterOption;
        var secId = string.IsNullOrWhiteSpace(secondaryOpt?.Id) || secondaryOpt.Id.Equals(primaryOpt.Id, StringComparison.OrdinalIgnoreCase)
            ? null
            : secondaryOpt.Id;

        _host.SetProjectClusters(_project, primaryOpt.Id, secId);
        _project = _host.FindProject(_project.FullPath) ?? (_project with { PrimaryClusterId = primaryOpt.Id, SecondaryClusterId = secId });
        RenderHeader();
        _host.NotifyToast($"Updated clusters for {_project.Name}", "info");
    }

    private void OnOpenTerminalClick(object? sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        var (ok, msg) = AppLauncher.OpenInTerminal(_project.FullPath);
        _host?.NotifyToast(msg, ok ? "success" : "danger");
    }

    private void OnOpenVsCodeClick(object? sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        var (ok, msg) = AppLauncher.OpenInVsCode(_project.FullPath);
        _host?.NotifyToast(msg, ok ? "success" : "danger");
    }

    private void OnRevealClick(object? sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        var (ok, msg) = AppLauncher.RevealInExplorer(_project.FullPath);
        _host?.NotifyToast(msg, ok ? "success" : "danger");
    }

    private void OnExploreFilesClick(object? sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        _onExploreFiles?.Invoke(_project);
    }

    // ==================== 1. GIT WORKBENCH ====================

    private async Task LoadGitWorkbenchAsync()
    {
        if (_host is null || _project is null || _gitLoading) return;
        _gitLoading = true;
        var proj = _project;

        try
        {
            if (!proj.Git.IsGitRepo)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    WorkingTreeHeader.Text = "Working Tree (not a git repository)";
                    WorkingTreeList.Children.Clear();
                    CommitsList.Children.Clear();
                    BranchCombo.ItemsSource = Array.Empty<BranchOption>();
                    GswStatusText.Text = "no git repo";
                    SetDiffPlain("This folder is not initialized as a Git repository.");
                });
                return;
            }

            var branchesTask = _gitGraph.GetBranchesAsync(proj.FullPath);
            var filesTask = _host.GitActions.GetWorkingTreeAsync(proj.FullPath);
            var commitsTask = _gitGraph.LoadGraphAsync(proj.FullPath, maxCommits: 40);
            var gswTask = _host.Gsw.InspectAsync(proj.FullPath);

            await Task.WhenAll(branchesTask, filesTask, commitsTask, gswTask).ConfigureAwait(false);

            var branches = branchesTask.Result;
            var files = filesTask.Result;
            var commits = commitsTask.Result;
            var gswReport = gswTask.Result;

            Dispatcher.UIThread.Post(() =>
            {
                var branchOptions = branches.Select(b => new BranchOption(b.Name, b.IsCurrent, b.IsRemote)).ToList();
                BranchCombo.ItemsSource = branchOptions;
                BranchCombo.SelectedItem = branchOptions.FirstOrDefault(b => b.IsCurrent) ?? branchOptions.FirstOrDefault();

                UpdateGswPill(gswReport);
                RenderWorkingTree(files);
                RenderCommits(commits);
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => SetGitBanner($"Git load error: {SecretRedactor.Redact(ex.Message)}", isError: true));
        }
        finally
        {
            _gitLoading = false;
        }
    }

    private void UpdateGswPill(GswIdentityReport report)
    {
        var who = string.IsNullOrWhiteSpace(report.EffectiveUserName) ? "unset" : report.EffectiveUserName;
        var pin = string.IsNullOrWhiteSpace(report.LocalCredentialUsername) ? "auto" : report.LocalCredentialUsername;
        GswStatusText.Text = $"gsw: {who} · GCM:{pin}";

        if (!report.AuthorMatchesRemote)
        {
            GswStatusPill.BorderBrush = GetBrush("SemDanger", "#CE6A75");
            GswStatusText.Foreground = GetBrush("SemDanger", "#CE6A75");
        }
        else if (report.CredentialContextWarning)
        {
            GswStatusPill.BorderBrush = GetBrush("SemWarning", "#D9A85B");
            GswStatusText.Foreground = GetBrush("SemWarning", "#D9A85B");
        }
        else
        {
            GswStatusPill.BorderBrush = GetBrush("SemSuccess", "#65B380");
            GswStatusText.Foreground = GetBrush("SemSuccess", "#65B380");
        }

        if (report.Warnings.Count > 0)
            ToolTip.SetTip(GswStatusPill, string.Join("\n", report.Warnings));
        else
            ToolTip.SetTip(GswStatusPill, $"{report.EffectiveUserName} <{report.EffectiveUserEmail}>\nOrigin: {report.OriginRemoteUrl}");

        // Select matching profile in combo
        if (GswProfileCombo.ItemsSource is IEnumerable<GswProfileOption> opts)
        {
            var matched = _gswProfiles.FirstOrDefault(p =>
                p.UserEmail.Equals(report.EffectiveUserEmail, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
                GswProfileCombo.SelectedItem = opts.FirstOrDefault(o => o.Id.Equals(matched.Id, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void RenderWorkingTree(IReadOnlyList<GitWorkingTreeFile> files)
    {
        WorkingTreeList.Children.Clear();
        var stagedCount = files.Count(f => f.IsStaged);
        WorkingTreeHeader.Text = $"Working Tree ({files.Count} · {stagedCount} staged)";

        if (files.Count == 0)
        {
            WorkingTreeList.Children.Add(new TextBlock
            {
                Text = "Clean working tree — no modified or untracked files.",
                FontSize = 12,
                Foreground = GetBrush("TextMuted", "#7C7886"),
                Margin = new Thickness(4, 6)
            });
            return;
        }

        foreach (var file in files)
        {
            var isSelected = _selectedDiffCommit is null &&
                             string.Equals(_selectedDiffFile, file.RelativePath, StringComparison.OrdinalIgnoreCase) &&
                             _selectedDiffStaged == file.IsStaged;

            var row = new Border
            {
                Background = isSelected ? HexBrush("#232934") : GetBrush("BgRaised", "#1E1D25"),
                BorderBrush = isSelected ? GetBrush("AccentVector", "#74A1C8") : GetBrush("BorderSubtle", "#2A2834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6),
                Cursor = new Cursor(StandardCursorType.Hand)
            };

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };

            var statusBrush = file.IsConflicted ? GetBrush("SemDanger", "#CE6A75")
                : file.IsStaged ? GetBrush("SemSuccess", "#65B380")
                : file.IsUntracked ? GetBrush("AccentVector", "#74A1C8")
                : GetBrush("SemWarning", "#D9A85B");

            var codeText = new TextBlock
            {
                Text = file.StatusCode,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, monospace"),
                FontSize = 11,
                FontWeight = FontWeight.Bold,
                Foreground = statusBrush,
                Width = 26,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(codeText, 0);
            grid.Children.Add(codeText);

            var pathText = new TextBlock
            {
                Text = file.RelativePath,
                FontSize = 12,
                Foreground = GetBrush("TextPrimary", "#F2EFEA"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            ToolTip.SetTip(pathText, file.RelativePath);
            Grid.SetColumn(pathText, 1);
            grid.Children.Add(pathText);

            if (!string.IsNullOrEmpty(file.StatBadge))
            {
                var statText = new TextBlock
                {
                    Text = file.StatBadge,
                    FontSize = 10.5,
                    Foreground = GetBrush("TextMuted", "#7C7886"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                Grid.SetColumn(statText, 2);
                grid.Children.Add(statText);
            }

            var stageBtn = new Button
            {
                Content = file.IsStaged ? "Unstage" : "Stage",
                Padding = new Thickness(7, 2),
                FontSize = 10.5
            };
            stageBtn.Classes.Add("ghost");
            var capturedFile = file;
            stageBtn.Click += async (_, args) =>
            {
                args.Handled = true;
                await ToggleStageFileAsync(capturedFile);
            };
            Grid.SetColumn(stageBtn, 3);
            grid.Children.Add(stageBtn);

            row.Child = grid;
            row.PointerPressed += async (_, _) => await LoadWorkingFileDiffAsync(capturedFile);
            WorkingTreeList.Children.Add(row);
        }
    }

    private void RenderCommits(IReadOnlyList<GitCommitNode> commits)
    {
        CommitsList.Children.Clear();
        CommitsHeader.Text = $"Recent Commits ({commits.Count})";

        if (commits.Count == 0)
        {
            CommitsList.Children.Add(new TextBlock
            {
                Text = "No commits found.",
                FontSize = 12,
                Foreground = GetBrush("TextMuted", "#7C7886"),
                Margin = new Thickness(4, 6)
            });
            return;
        }

        foreach (var commit in commits)
        {
            var isSelected = string.Equals(_selectedDiffCommit, commit.Hash, StringComparison.OrdinalIgnoreCase);
            var row = new Border
            {
                Background = isSelected ? HexBrush("#232934") : GetBrush("BgRaised", "#1E1D25"),
                BorderBrush = isSelected ? GetBrush("AccentVector", "#74A1C8") : GetBrush("BorderSubtle", "#2A2834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6),
                Cursor = new Cursor(StandardCursorType.Hand)
            };

            var stack = new StackPanel { Spacing = 2 };
            var topLine = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };

            var sha = new TextBlock
            {
                Text = commit.ShortHash,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, monospace"),
                FontSize = 11,
                Foreground = GetBrush("AccentVector", "#74A1C8"),
                Margin = new Thickness(0, 0, 8, 0)
            };
            Grid.SetColumn(sha, 0);
            topLine.Children.Add(sha);

            var subj = new TextBlock
            {
                Text = commit.Subject,
                FontSize = 12,
                Foreground = GetBrush("TextPrimary", "#F2EFEA"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(subj, 1);
            topLine.Children.Add(subj);

            var dateText = new TextBlock
            {
                Text = commit.AuthoredUtc.ToLocalTime().ToString("MMM d"),
                FontSize = 10.5,
                Foreground = GetBrush("TextMuted", "#7C7886"),
                Margin = new Thickness(6, 0, 0, 0)
            };
            Grid.SetColumn(dateText, 2);
            topLine.Children.Add(dateText);

            stack.Children.Add(topLine);

            var meta = new TextBlock
            {
                Text = commit.AuthorName + (commit.Refs.Count > 0 ? " · " + string.Join(", ", commit.Refs.Take(2).Select(r => r.Name)) : ""),
                FontSize = 10.5,
                Foreground = GetBrush("TextMuted", "#7C7886"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            stack.Children.Add(meta);

            row.Child = stack;
            var capturedCommit = commit;
            row.PointerPressed += async (_, _) => await LoadCommitDiffAsync(capturedCommit);
            CommitsList.Children.Add(row);
        }
    }

    private async Task ToggleStageFileAsync(GitWorkingTreeFile file)
    {
        if (_host is null || _project is null) return;
        var (ok, msg) = file.IsStaged
            ? await _host.GitActions.UnstageFileAsync(_project.FullPath, file.RelativePath)
            : await _host.GitActions.StageFileAsync(_project.FullPath, file.RelativePath);
        SetGitBanner(msg, isError: !ok);
        await LoadGitWorkbenchAsync();
        await _host.RefreshSingleProjectGitAsync(_project);
    }

    private async Task LoadWorkingFileDiffAsync(GitWorkingTreeFile file)
    {
        if (_project is null) return;
        _selectedDiffFile = file.RelativePath;
        _selectedDiffStaged = file.IsStaged;
        _selectedDiffCommit = null;

        DiffTitleText.Text = file.RelativePath;
        DiffMetaText.Text = "Loading…";

        var (lines, _, note) = await _gitDiff.GetWorkingFileDiffAsync(
            _project.FullPath, file.RelativePath, file.IsStaged, file.IsUntracked);
        Dispatcher.UIThread.Post(() =>
        {
            DiffMetaText.Text = note;
            RenderAnsiLines(lines);
        });
    }

    private async Task LoadCommitDiffAsync(GitCommitNode commit)
    {
        if (_project is null) return;
        _selectedDiffCommit = commit.Hash;
        _selectedDiffFile = null;

        DiffTitleText.Text = $"{commit.ShortHash} — {commit.Subject}";
        DiffMetaText.Text = "Loading…";

        var (lines, _, note) = await _gitDiff.GetCommitDiffAsync(_project.FullPath, commit.Hash);
        Dispatcher.UIThread.Post(() =>
        {
            DiffMetaText.Text = note;
            RenderAnsiLines(lines);
        });
    }

    private void RenderAnsiLines(IReadOnlyList<AnsiLine> lines)
    {
        var inlines = DiffTextBlock.Inlines;
        if (inlines is null)
        {
            DiffTextBlock.Text = string.Join("\n", lines.Select(l => l.RawText));
            return;
        }
        inlines.Clear();
        var defaultFg = GetBrush("TextSecondary", "#B2AEB8");

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Spans.Count == 0)
            {
                inlines.Add(new Run(line.RawText) { Foreground = defaultFg });
            }
            else
            {
                foreach (var span in line.Spans)
                {
                    var run = new Run(span.Text)
                    {
                        Foreground = !string.IsNullOrWhiteSpace(span.ForegroundHex) ? HexBrush(span.ForegroundHex) : defaultFg
                    };
                    if (!string.IsNullOrWhiteSpace(span.BackgroundHex))
                        run.Background = HexBrush(span.BackgroundHex);
                    if (span.Bold)
                        run.FontWeight = FontWeight.Bold;
                    if (span.Italic)
                        run.FontStyle = FontStyle.Italic;
                    inlines.Add(run);
                }
            }
            if (i < lines.Count - 1)
                inlines.Add(new LineBreak());
        }
    }

    private void SetDiffPlain(string text)
    {
        DiffTextBlock.Inlines?.Clear();
        DiffTextBlock.Text = text;
        DiffMetaText.Text = "";
    }

    private void SetGitBanner(string msg, bool isError = false)
    {
        GitStatusBanner.Text = msg;
        GitStatusBanner.Foreground = isError ? GetBrush("SemDanger", "#CE6A75") : GetBrush("TextSecondary", "#B2AEB8");
        GitStatusBanner.IsVisible = !string.IsNullOrWhiteSpace(msg);
    }

    private async void OnSwitchBranchClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null || _project is null || BranchCombo.SelectedItem is not BranchOption opt) return;
        var branchName = opt.IsRemote && opt.Name.StartsWith("origin/", StringComparison.OrdinalIgnoreCase)
            ? opt.Name["origin/".Length..]
            : opt.Name;
        var (ok, msg) = await _host.GitActions.SwitchBranchAsync(_project.FullPath, branchName);
        SetGitBanner(msg, !ok);
        _host.NotifyToast(msg, ok ? "success" : "danger");
        await _host.RefreshSingleProjectGitAsync(_project);
        _project = _host.FindProject(_project.FullPath) ?? _project;
        RenderHeader();
        await LoadGitWorkbenchAsync();
    }

    private async void OnCreateBranchClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null || _project is null) return;
        var name = (NewBranchTextBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            SetGitBanner("Enter a branch name first.", true);
            return;
        }
        var (ok, msg) = await _host.GitActions.CreateBranchAsync(_project.FullPath, name);
        if (ok) NewBranchTextBox.Text = "";
        SetGitBanner(msg, !ok);
        _host.NotifyToast(msg, ok ? "success" : "danger");
        await _host.RefreshSingleProjectGitAsync(_project);
        _project = _host.FindProject(_project.FullPath) ?? _project;
        RenderHeader();
        await LoadGitWorkbenchAsync();
    }

    private async void OnGitFetchClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null || _project is null) return;
        SetGitBanner("Fetching remote refs…");
        var res = await GitActionService.RunSerializedGitWriteAsync(_project.FullPath, new[] { "fetch", "--all", "--prune" }, 30_000);
        var msg = res.Ok ? "Fetched remote refs" : (string.IsNullOrWhiteSpace(res.StdErr) ? $"Fetch exited {res.ExitCode}" : res.StdErr.Split('\n')[0]);
        SetGitBanner(msg, !res.Ok);
        _host.NotifyToast(msg, res.Ok ? "success" : "danger");
        await _host.RefreshSingleProjectGitAsync(_project);
        await LoadGitWorkbenchAsync();
    }

    private async void OnGitPullClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null || _project is null) return;
        var (_, res) = await _host.ExecuteCommandAsync("git.pull", targetProject: _project);
        SetGitBanner(res.Summary, !res.Ok);
        await LoadGitWorkbenchAsync();
    }

    private async void OnGitPushClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null || _project is null) return;
        var (_, res) = await _host.ExecuteCommandAsync("git.push", targetProject: _project);
        SetGitBanner(res.Summary, !res.Ok);
        await LoadGitWorkbenchAsync();
    }

    private async void OnGitRefreshClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null || _project is null) return;
        await _host.RefreshSingleProjectGitAsync(_project);
        _project = _host.FindProject(_project.FullPath) ?? _project;
        RenderHeader();
        await LoadGitWorkbenchAsync();
    }

    private async void OnGswApplyClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null || _project is null || GswProfileCombo.SelectedItem is not GswProfileOption opt) return;
        var (ok, msg) = await _host.Gsw.SwitchProfileAsync(_project.FullPath, opt.Id);
        SetGitBanner(msg, !ok);
        _host.NotifyToast(msg, ok ? "success" : "danger");
        await LoadGitWorkbenchAsync();
    }

    private async void OnStageAllClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null || _project is null) return;
        var (ok, msg) = await _host.GitActions.StageAllAsync(_project.FullPath);
        SetGitBanner(msg, !ok);
        await LoadGitWorkbenchAsync();
    }

    private async void OnUnstageAllClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null || _project is null) return;
        var (ok, msg) = await _host.GitActions.UnstageAllAsync(_project.FullPath);
        SetGitBanner(msg, !ok);
        await LoadGitWorkbenchAsync();
    }

    private async void OnCommitStagedClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null || _project is null) return;
        var subject = (CommitSubjectTextBox.Text ?? "").Trim();
        var body = CommitBodyTextBox.Text;
        if (string.IsNullOrWhiteSpace(subject))
        {
            SetGitBanner("Commit message subject cannot be empty.", true);
            return;
        }
        var (ok, msg, _) = await _host.GitActions.CommitAsync(_project.FullPath, subject, body);
        SetGitBanner(msg, !ok);
        _host.NotifyToast(msg, ok ? "success" : "danger");
        if (ok)
        {
            CommitSubjectTextBox.Text = "";
            CommitBodyTextBox.Text = "";
            await _host.RefreshSingleProjectGitAsync(_project);
            _project = _host.FindProject(_project.FullPath) ?? _project;
            RenderHeader();
        }
        await LoadGitWorkbenchAsync();
    }

    // ==================== 2. MLBRIDGE DECK ====================

    private void RenderMlBridgeDeck()
    {
        MlBridgeContent.Children.Clear();
        if (_host is null || _project is null) return;

        MlBridgeConfigModel? cfg;
        try
        {
            cfg = _host.MlBridge.LoadConfig(_project.FullPath);
        }
        catch (Exception ex)
        {
            MlBridgeContent.Children.Add(MakeCard("Failed to parse .mlbridge.toml", SecretRedactor.Redact(ex.Message)));
            return;
        }

        if (cfg is null)
        {
            var empty = new Border { Padding = new Thickness(20) };
            empty.Classes.Add("panel");
            var stack = new StackPanel { Spacing = 10, MaxWidth = 560 };
            stack.Children.Add(new TextBlock
            {
                Text = "No .mlbridge.toml detected",
                FontSize = 16,
                FontWeight = FontWeight.SemiBold,
                Foreground = GetBrush("TextPrimary", "#F2EFEA")
            });
            stack.Children.Add(new TextBlock
            {
                Text = "Initialize MLBridge to sync src/ and notebooks/ to Kaggle Datasets and pull finished kernel outputs into models/.",
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = GetBrush("TextSecondary", "#B2AEB8")
            });
            stack.Children.Add(new Border
            {
                Background = GetBrush("BgSunken", "#0C0B10"),
                BorderBrush = GetBrush("BorderSubtle", "#2A2834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7),
                Child = new TextBlock
                {
                    Text = "Tip: run `mlbridge init` or click Initialize below.",
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, monospace"),
                    FontSize = 12,
                    Foreground = GetBrush("AccentVector", "#74A1C8")
                }
            });
            var initBtn = new Button { Content = "Initialize .mlbridge.toml", HorizontalAlignment = HorizontalAlignment.Left };
            initBtn.Classes.Add("primary");
            initBtn.Click += async (_, _) =>
            {
                if (_host is null || _project is null) return;
                await _host.ExecuteCommandAsync("mlbridge.init", targetProject: _project);
                RenderMlBridgeDeck();
            };
            stack.Children.Add(initBtn);
            empty.Child = stack;
            MlBridgeContent.Children.Add(empty);
            return;
        }

        // Config summary card
        var summaryCard = new Border { Padding = new Thickness(16) };
        summaryCard.Classes.Add("panel");
        var sumStack = new StackPanel { Spacing = 10 };

        var titleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        titleRow.Children.Add(new TextBlock
        {
            Text = $"{cfg.ProjectName} · MLBridge Sync",
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = GetBrush("TextPrimary", "#F2EFEA")
        });
        var cliStatus = new TextBlock
        {
            Text = $"mlbridge: {(cfg.HasMlBridgeCli ? "ready" : "missing")} · kaggle: {(cfg.HasKaggleCli ? "ready" : "missing")}",
            FontSize = 11.5,
            Foreground = cfg.HasMlBridgeCli ? GetBrush("SemSuccess", "#65B380") : GetBrush("SemWarning", "#D9A85B"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(cliStatus, 1);
        titleRow.Children.Add(cliStatus);
        sumStack.Children.Add(titleRow);

        sumStack.Children.Add(new TextBlock
        {
            Text = $"Dataset slug: {(string.IsNullOrWhiteSpace(cfg.Dataset.Id) ? "(unset)" : cfg.Dataset.Id)}  ·  Title: {cfg.Dataset.Title}  ·  Models dir: {cfg.ModelsDir}",
            FontSize = 12.5,
            Foreground = GetBrush("TextSecondary", "#B2AEB8")
        });

        var msgBox = new TextBox
        {
            Text = "Sync code & notebooks",
            Watermark = "Version message for mlbridge push",
            Width = 340
        };
        var defaultSlug = cfg.Kernels.FirstOrDefault()?.Id ?? "";
        var slugBox = new TextBox
        {
            Text = defaultSlug,
            Watermark = "kaggle-user/kernel-slug",
            Width = 240
        };

        var actionWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        actionWrap.Children.Add(msgBox);

        var host = _host;
        var project = _project;
        var dryBtn = new Button { Content = "Dry-Run", Margin = new Thickness(8, 0, 0, 0) };
        dryBtn.Classes.Add("secondary");
        dryBtn.Click += async (_, _) =>
        {
            var m = string.IsNullOrWhiteSpace(msgBox.Text) ? "Sync code & notebooks" : msgBox.Text.Trim();
            await host.ExecuteCommandAsync("mlbridge.push-dry", new Dictionary<string, string> { ["message"] = m }, targetProject: project);
        };
        actionWrap.Children.Add(dryBtn);

        var pushBtn = new Button { Content = "Push Code", Margin = new Thickness(6, 0, 0, 0) };
        pushBtn.Classes.Add("primary");
        pushBtn.Click += async (_, _) =>
        {
            var m = string.IsNullOrWhiteSpace(msgBox.Text) ? "Sync code & notebooks" : msgBox.Text.Trim();
            await host.ExecuteCommandAsync("mlbridge.push", new Dictionary<string, string> { ["message"] = m }, targetProject: project);
        };
        actionWrap.Children.Add(pushBtn);
        sumStack.Children.Add(actionWrap);

        var pullRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        pullRow.Children.Add(new TextBlock
        {
            Text = "Pull Outputs Slug:",
            FontSize = 12,
            Foreground = GetBrush("TextSecondary", "#B2AEB8"),
            VerticalAlignment = VerticalAlignment.Center
        });
        pullRow.Children.Add(slugBox);
        var pullBtn = new Button { Content = "Pull Outputs" };
        pullBtn.Classes.Add("secondary");
        pullBtn.Click += async (_, _) =>
        {
            var slug = (slugBox.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(slug))
            {
                host.NotifyToast("Enter a Kaggle kernel slug first.", "warning");
                return;
            }
            await host.ExecuteCommandAsync("mlbridge.pull", new Dictionary<string, string> { ["slug"] = slug }, targetProject: project);
        };
        pullRow.Children.Add(pullBtn);
        sumStack.Children.Add(pullRow);

        summaryCard.Child = sumStack;
        MlBridgeContent.Children.Add(summaryCard);

        // Kernels card
        var kernelsCard = new Border { Padding = new Thickness(14) };
        kernelsCard.Classes.Add("panel");
        var kStack = new StackPanel { Spacing = 8 };
        kStack.Children.Add(new TextBlock
        {
            Text = $"Configured Kernels ({cfg.Kernels.Count})",
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = GetBrush("TextPrimary", "#F2EFEA")
        });
        if (cfg.Kernels.Count == 0)
        {
            kStack.Children.Add(new TextBlock
            {
                Text = "No [kaggle.kernels.*] entries defined in .mlbridge.toml.",
                FontSize = 12,
                Foreground = GetBrush("TextMuted", "#7C7886")
            });
        }
        else
        {
            foreach (var k in cfg.Kernels)
            {
                var card = new Border();
                card.Classes.Add("card");
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                var info = new StackPanel { Spacing = 2 };
                info.Children.Add(new TextBlock
                {
                    Text = $"{k.Name}  ·  {k.Id}",
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = GetBrush("TextPrimary", "#F2EFEA")
                });
                info.Children.Add(new TextBlock
                {
                    Text = $"{k.Path}  ·  GPU: {(k.EnableGpu ? "on" : "off")}  ·  Internet: {(k.EnableInternet ? "on" : "off")}",
                    FontSize = 11.5,
                    Foreground = GetBrush("TextSecondary", "#B2AEB8")
                });
                row.Children.Add(info);

                var pushKernelBtn = new Button { Content = "Push Kernel" };
                pushKernelBtn.Classes.Add("secondary");
                var kernelName = k.Name;
                pushKernelBtn.Click += async (_, _) =>
                    await host.ExecuteCommandAsync("mlbridge.push-kernel", new Dictionary<string, string> { ["kernel"] = kernelName }, targetProject: project);
                Grid.SetColumn(pushKernelBtn, 1);
                row.Children.Add(pushKernelBtn);
                card.Child = row;
                kStack.Children.Add(card);
            }
        }
        kernelsCard.Child = kStack;
        MlBridgeContent.Children.Add(kernelsCard);

        // Local assets card
        var assetsCard = new Border { Padding = new Thickness(14) };
        assetsCard.Classes.Add("panel");
        var aStack = new StackPanel { Spacing = 6 };
        aStack.Children.Add(new TextBlock
        {
            Text = $"Local Sync Targets ({cfg.LocalAssets.Count})",
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = GetBrush("TextPrimary", "#F2EFEA")
        });
        foreach (var asset in cfg.LocalAssets)
        {
            aStack.Children.Add(new TextBlock
            {
                Text = $"• [{asset.Kind}] {asset.RelativePath} ({asset.FileCount} file{(asset.FileCount == 1 ? "" : "s")})",
                FontSize = 12,
                Foreground = asset.Exists ? GetBrush("TextSecondary", "#B2AEB8") : GetBrush("SemWarning", "#D9A85B")
            });
        }
        assetsCard.Child = aStack;
        MlBridgeContent.Children.Add(assetsCard);
    }

    private Border MakeCard(string title, string body)
    {
        var border = new Border { Padding = new Thickness(16) };
        border.Classes.Add("panel");
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = GetBrush("SemDanger", "#CE6A75") });
        stack.Children.Add(new TextBlock { Text = body, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = GetBrush("TextSecondary", "#B2AEB8") });
        border.Child = stack;
        return border;
    }

    // ==================== 3. ROADMAP ====================

    private void LoadRoadmap()
    {
        if (_project is null) return;
        _roadmapDoc = _roadmapSvc.Load(_project.FullPath);
        if (_roadmapDoc is null)
        {
            RoadmapFileTitle.Text = "ProjectStage.md (not found)";
            RoadmapProgressText.Text = "0 / 0 steps";
            RoadmapProgressBar.Value = 0;
            RoadmapSaveButton.IsEnabled = false;
            RoadmapModeToggleButton.IsEnabled = false;
            RoadmapChecklistScroll.IsVisible = true;
            RoadmapRawEditor.IsVisible = false;
            RoadmapChecklistContainer.Children.Clear();

            var empty = new Border { Padding = new Thickness(20) };
            empty.Classes.Add("panel");
            var stack = new StackPanel { Spacing = 10, MaxWidth = 520 };
            stack.Children.Add(new TextBlock
            {
                Text = "No ProjectStage.md or ROADMAP.md found",
                FontSize = 15,
                FontWeight = FontWeight.SemiBold,
                Foreground = GetBrush("TextPrimary", "#F2EFEA")
            });
            stack.Children.Add(new TextBlock
            {
                Text = "Create a structured implementation roadmap directly inside this repository root.",
                FontSize = 12.5,
                Foreground = GetBrush("TextSecondary", "#B2AEB8"),
                TextWrapping = TextWrapping.Wrap
            });
            var createBtn = new Button { Content = "Create ProjectStage.md", HorizontalAlignment = HorizontalAlignment.Left };
            createBtn.Classes.Add("primary");
            createBtn.Click += async (_, _) =>
            {
                if (_project is null) return;
                var (ok, doc, msg) = await _roadmapSvc.CreateDefaultAsync(_project.FullPath, _project.Name);
                _host?.NotifyToast(msg, ok ? "success" : "danger");
                if (ok && doc is not null)
                {
                    _roadmapDoc = doc;
                    LoadRoadmap();
                }
            };
            stack.Children.Add(createBtn);
            empty.Child = stack;
            RoadmapChecklistContainer.Children.Add(empty);
            return;
        }

        RoadmapSaveButton.IsEnabled = true;
        RoadmapModeToggleButton.IsEnabled = true;
        RoadmapFileTitle.Text = $"{_roadmapDoc.FileName} — {_roadmapDoc.DocumentTitle}";
        RoadmapProgressText.Text = $"{_roadmapDoc.CompletedSteps} / {_roadmapDoc.TotalSteps} steps ({_roadmapDoc.ProgressPercent:F0}%)";
        RoadmapProgressBar.Value = _roadmapDoc.ProgressPercent;
        RoadmapRawEditor.Text = RoadmapFileService.Render(_roadmapDoc);

        ApplyRoadmapMode();
        RenderRoadmapChecklist();
    }

    private void ApplyRoadmapMode()
    {
        RoadmapChecklistScroll.IsVisible = !_roadmapRawMode;
        RoadmapRawEditor.IsVisible = _roadmapRawMode;
        RoadmapModeToggleButton.Content = _roadmapRawMode ? "Checklist View" : "Raw Markdown";
    }

    private void RenderRoadmapChecklist()
    {
        RoadmapChecklistContainer.Children.Clear();
        if (_roadmapDoc is null) return;

        for (int sIdx = 0; sIdx < _roadmapDoc.Stages.Count; sIdx++)
        {
            var stage = _roadmapDoc.Stages[sIdx];
            var card = new Border { Padding = new Thickness(14) };
            card.Classes.Add("panel");
            var stack = new StackPanel { Spacing = 8 };

            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            header.Children.Add(new TextBlock
            {
                Text = $"Stage {sIdx + 1}: {stage.Title}",
                FontSize = 13.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = GetBrush("TextPrimary", "#F2EFEA")
            });
            var statusColor = stage.Status switch
            {
                RoadmapStageStatus.Done => GetBrush("SemSuccess", "#65B380"),
                RoadmapStageStatus.Active => GetBrush("AccentVector", "#74A1C8"),
                _ => GetBrush("TextMuted", "#7C7886")
            };
            var statusBadge = new Border
            {
                BorderBrush = statusColor,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2),
                Child = new TextBlock
                {
                    Text = $"{stage.Status.ToString().ToLowerInvariant()} ({stage.DoneCount}/{stage.TotalCount})",
                    FontSize = 11,
                    Foreground = statusColor
                }
            };
            Grid.SetColumn(statusBadge, 1);
            header.Children.Add(statusBadge);
            stack.Children.Add(header);

            foreach (var note in stage.Notes.Where(n => !string.IsNullOrWhiteSpace(n)))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = note,
                    FontSize = 12,
                    Foreground = GetBrush("TextSecondary", "#B2AEB8"),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            foreach (var step in stage.Steps)
            {
                var capturedStageId = stage.Id;
                var capturedStepId = step.Id;
                var cb = new CheckBox
                {
                    IsChecked = step.IsDone,
                    Content = new TextBlock
                    {
                        Text = step.Text,
                        FontSize = 12.5,
                        Foreground = step.IsDone ? GetBrush("TextMuted", "#7C7886") : GetBrush("TextPrimary", "#F2EFEA"),
                        TextDecorations = step.IsDone ? TextDecorations.Strikethrough : null
                    }
                };
                cb.IsCheckedChanged += (_, _) =>
                {
                    ToggleRoadmapStep(capturedStageId, capturedStepId, cb.IsChecked == true);
                };
                stack.Children.Add(cb);
            }

            // Inline add step row
            var addRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 4, 0, 0) };
            var addBox = new TextBox { Watermark = "Add checklist item to this stage…", Margin = new Thickness(0, 0, 6, 0) };
            var addBtn = new Button { Content = "+ Add" };
            addBtn.Classes.Add("secondary");
            var targetStageId = stage.Id;
            addBtn.Click += (_, _) =>
            {
                var text = (addBox.Text ?? "").Trim();
                if (string.IsNullOrWhiteSpace(text)) return;
                AddRoadmapStep(targetStageId, text);
            };
            addBox.KeyDown += (_, ke) =>
            {
                if (ke.Key == Key.Enter)
                {
                    var text = (addBox.Text ?? "").Trim();
                    if (string.IsNullOrWhiteSpace(text)) return;
                    AddRoadmapStep(targetStageId, text);
                }
            };
            addRow.Children.Add(addBox);
            Grid.SetColumn(addBtn, 1);
            addRow.Children.Add(addBtn);
            stack.Children.Add(addRow);

            card.Child = stack;
            RoadmapChecklistContainer.Children.Add(card);
        }
    }

    private void ToggleRoadmapStep(string stageId, string stepId, bool isDone)
    {
        if (_roadmapDoc is null) return;
        var updatedStages = _roadmapDoc.Stages.Select(st =>
        {
            if (st.Id != stageId) return st;
            var newSteps = st.Steps.Select(sp => sp.Id == stepId ? sp with { IsDone = isDone } : sp).ToList();
            return st with { Steps = newSteps };
        }).ToList();

        _roadmapDoc = _roadmapDoc with { Stages = updatedStages };
        RoadmapProgressText.Text = $"{_roadmapDoc.CompletedSteps} / {_roadmapDoc.TotalSteps} steps ({_roadmapDoc.ProgressPercent:F0}%)";
        RoadmapProgressBar.Value = _roadmapDoc.ProgressPercent;
        RoadmapRawEditor.Text = RoadmapFileService.Render(_roadmapDoc);
        RenderRoadmapChecklist();
    }

    private void AddRoadmapStep(string stageId, string text)
    {
        if (_roadmapDoc is null) return;
        var updatedStages = _roadmapDoc.Stages.Select(st =>
        {
            if (st.Id != stageId) return st;
            var newSteps = st.Steps.ToList();
            newSteps.Add(new RoadmapStepItem(Guid.NewGuid().ToString("N")[..8], text, false));
            return st with { Steps = newSteps };
        }).ToList();

        _roadmapDoc = _roadmapDoc with { Stages = updatedStages };
        RoadmapProgressText.Text = $"{_roadmapDoc.CompletedSteps} / {_roadmapDoc.TotalSteps} steps ({_roadmapDoc.ProgressPercent:F0}%)";
        RoadmapProgressBar.Value = _roadmapDoc.ProgressPercent;
        RoadmapRawEditor.Text = RoadmapFileService.Render(_roadmapDoc);
        RenderRoadmapChecklist();
    }

    private void OnRoadmapModeToggleClick(object? sender, RoutedEventArgs e)
    {
        if (_roadmapDoc is not null && !_roadmapRawMode)
            RoadmapRawEditor.Text = RoadmapFileService.Render(_roadmapDoc);
        else if (_roadmapDoc is not null && _roadmapRawMode)
            _roadmapDoc = RoadmapFileService.Parse(_roadmapDoc.FilePath, RoadmapRawEditor.Text ?? "", _project?.Name ?? "Project");

        _roadmapRawMode = !_roadmapRawMode;
        ApplyRoadmapMode();
        if (!_roadmapRawMode) RenderRoadmapChecklist();
    }

    private void OnRoadmapReloadClick(object? sender, RoutedEventArgs e) => LoadRoadmap();

    private async void OnRoadmapSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_project is null || _roadmapDoc is null) return;
        var (ok, msg) = _roadmapRawMode
            ? await _roadmapSvc.SaveRawAsync(_project.FullPath, _roadmapDoc.FilePath, RoadmapRawEditor.Text ?? "")
            : await _roadmapSvc.SaveAsync(_project.FullPath, _roadmapDoc);

        _host?.NotifyToast(msg, ok ? "success" : "danger");
        if (ok) LoadRoadmap();
    }

    // ==================== 4. TASKS ====================

    private void RenderTasks()
    {
        TasksListContainer.Children.Clear();
        if (_host is null || _project is null) return;

        var tasks = _host.Db.GetProjectTasks(_project.FullPath);
        var openCount = tasks.Count(t => !t.IsCompleted);
        TasksSummaryText.Text = $"Project Tasks ({openCount} open · {tasks.Count - openCount} completed)";

        if (tasks.Count == 0)
        {
            TasksListContainer.Children.Add(new TextBlock
            {
                Text = "No tasks yet. Add one above to track project work locally in devctl.db.",
                FontSize = 12.5,
                Foreground = GetBrush("TextMuted", "#7C7886"),
                Margin = new Thickness(4, 8)
            });
            return;
        }

        foreach (var task in tasks)
        {
            var card = new Border { Padding = new Thickness(10, 8) };
            card.Classes.Add("card");
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };

            var capturedTask = task;
            var cb = new CheckBox
            {
                IsChecked = task.IsCompleted,
                Content = new TextBlock
                {
                    Text = task.Title,
                    FontSize = 12.5,
                    Foreground = task.IsCompleted ? GetBrush("TextMuted", "#7C7886") : GetBrush("TextPrimary", "#F2EFEA"),
                    TextDecorations = task.IsCompleted ? TextDecorations.Strikethrough : null
                }
            };
            cb.IsCheckedChanged += (_, _) =>
            {
                if (_host is null) return;
                _host.Db.ToggleProjectTask(capturedTask.Id, cb.IsChecked == true);
                RenderTasks();
            };
            grid.Children.Add(cb);

            var grpBadge = new Border
            {
                Background = GetBrush("BgSunken", "#0C0B10"),
                BorderBrush = GetBrush("BorderSubtle", "#2A2834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2),
                Margin = new Thickness(8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = task.GroupName,
                    FontSize = 11,
                    Foreground = GetBrush("TextSecondary", "#B2AEB8")
                }
            };
            Grid.SetColumn(grpBadge, 1);
            grid.Children.Add(grpBadge);

            var delBtn = new Button { Content = "Delete", FontSize = 11, Padding = new Thickness(8, 3) };
            delBtn.Classes.Add("ghost");
            delBtn.Click += (_, _) =>
            {
                if (_host is null) return;
                _host.Db.DeleteProjectTask(capturedTask.Id);
                RenderTasks();
            };
            Grid.SetColumn(delBtn, 2);
            grid.Children.Add(delBtn);

            card.Child = grid;
            TasksListContainer.Children.Add(card);
        }
    }

    private void OnAddTaskClick(object? sender, RoutedEventArgs e) => AddTaskFromInput();

    private void OnNewTaskKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) AddTaskFromInput();
    }

    private void AddTaskFromInput()
    {
        if (_host is null || _project is null) return;
        var title = (NewTaskTitleTextBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(title)) return;
        var group = string.IsNullOrWhiteSpace(NewTaskGroupTextBox.Text) ? "General" : NewTaskGroupTextBox.Text.Trim();
        _host.Db.AddProjectTask(_project.FullPath, title, group);
        NewTaskTitleTextBox.Text = "";
        RenderTasks();
    }

    // ==================== 5. RUN & VERIFY ====================

    private void BuildRunCards()
    {
        RunCardsContainer.Children.Clear();
        if (_project is null) return;

        RunSubtitleText.Text = $"Stack-aware verification & cleanup for {_project.Name} ({_project.StackLabel}).";

        AddRunCard("Run Tests", "Execute repository test suite (dotnet test / uv run pytest / npm build).", "Run Tests", "project.test", true);
        AddRunCard("Run Lint / Build", "Run stack linter or build check (ruff / dotnet build / npm lint).", "Run Lint", "project.lint", false);
        AddRunCard("Ruff Safe Auto-Fix", "Run `ruff check . --fix` for safe Python lint fixes only.", "Run Ruff Fix", "project.ruff-fix", false);
        AddRunCard("Sweep Build Caches", "Clean safe regenerable caches (__pycache__, bin/obj, etc.).", "Clean Caches", "cache.clean-repo", false);

        var termCard = new Border { Width = 300, Margin = new Thickness(0, 0, 12, 12), Padding = new Thickness(14) };
        termCard.Classes.Add("panel");
        var tStack = new StackPanel { Spacing = 8 };
        tStack.Children.Add(new TextBlock
        {
            Text = "Open Folder in Terminal",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = GetBrush("TextPrimary", "#F2EFEA")
        });
        tStack.Children.Add(new TextBlock
        {
            Text = "Launch a terminal directly in this repository root.",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = GetBrush("TextSecondary", "#B2AEB8"),
            MinHeight = 36
        });
        var tBtn = new Button { Content = "Open Terminal", HorizontalAlignment = HorizontalAlignment.Left };
        tBtn.Classes.Add("secondary");
        tBtn.Click += OnOpenTerminalClick;
        tStack.Children.Add(tBtn);
        termCard.Child = tStack;
        RunCardsContainer.Children.Add(termCard);
    }

    private void AddRunCard(string title, string desc, string btnLabel, string commandId, bool primary)
    {
        var card = new Border { Width = 300, Margin = new Thickness(0, 0, 12, 12), Padding = new Thickness(14) };
        card.Classes.Add("panel");
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = GetBrush("TextPrimary", "#F2EFEA")
        });
        stack.Children.Add(new TextBlock
        {
            Text = desc,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = GetBrush("TextSecondary", "#B2AEB8"),
            MinHeight = 36
        });
        var btn = new Button { Content = btnLabel, HorizontalAlignment = HorizontalAlignment.Left };
        btn.Classes.Add(primary ? "primary" : "secondary");
        btn.Click += async (_, _) =>
        {
            if (_host is null || _project is null) return;
            await _host.ExecuteCommandAsync(commandId, targetProject: _project);
        };
        stack.Children.Add(btn);
        card.Child = stack;
        RunCardsContainer.Children.Add(card);
    }
}
