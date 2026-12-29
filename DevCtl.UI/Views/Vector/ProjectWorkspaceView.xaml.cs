using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.UI.Controls;
using DevCtl.UI.Motion;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Vector;

public partial class ProjectWorkspaceView : UserControl
{
    private readonly WorkstationState _state;
    private ProjectInfo _project;
    private string _activeTab = "Overview";
    private CancellationTokenSource? _activeRunCts;
    private GswIdentityReport? _gswReport;
    private GitWorkbenchView? _gitWorkbench;
    private VectorRoadmapView? _roadmapView;
    private VectorTasksView? _tasksView;
    private VectorMlBridgeView? _mlBridgeView;

    public ProjectInfo CurrentProject => _project;

    public ProjectWorkspaceView(WorkstationState state, ProjectInfo project, string? initialTab = null)
    {
        _state = state;
        _project = project;
        InitializeComponent();
        _state.StateChanged += OnStateChanged;
        Unloaded += (_, _) =>
        {
            _state.StateChanged -= OnStateChanged;
            var prev = Interlocked.Exchange(ref _activeRunCts, null);
            if (prev is not null)
            {
                try { prev.Cancel(); } catch { }
                try { prev.Dispose(); } catch { }
            }
        };
        RenderProject();
        _ = LoadGswAsync();
        if (!string.IsNullOrWhiteSpace(initialTab))
            SwitchTab(initialTab);
        else if (_state.ViewState.LastVectorTabByProject.TryGetValue(_project.FullPath, out var remembered) &&
                 !string.IsNullOrWhiteSpace(remembered))
            SwitchTab(remembered);
    }

    private void OnStateChanged()
    {
        Dispatcher.Invoke(() =>
        {
            var refreshed = _state.FindProject(_project.FullPath);
            if (refreshed is not null)
            {
                _project = refreshed;
                _gitWorkbench?.UpdateProject(refreshed);
                _roadmapView?.UpdateProject(refreshed);
                _tasksView?.UpdateProject(refreshed);
                _mlBridgeView?.UpdateProject(refreshed);
                RenderProject();
            }
        });
    }

    private void RenderProject()
    {
        TxtName.Text = _project.Name;
        TxtPath.Text = _project.FullPath;

        // Apply custom cluster pill colors inside BtnEditClusters ControlTemplate
        var primary = _state.ResolveCluster(_project.EffectivePrimaryClusterId);
        BtnEditClusters.ApplyTemplate();
        if (BtnEditClusters.Template.FindName("BadgePrimaryCluster", BtnEditClusters) is Border pBorder &&
            BtnEditClusters.Template.FindName("TxtStack", BtnEditClusters) is TextBlock pText)
        {
            pText.Text = primary.Name;
            pText.Foreground = ClusterBrushHelper.Solid(primary.ColorHex);
            pBorder.Background = ClusterBrushHelper.Soft(primary.ColorHex, 0x28);
            pBorder.BorderBrush = ClusterBrushHelper.Border(primary.ColorHex, 0x62);
        }
        if (BtnEditClusters.Template.FindName("BadgeSecondaryCluster", BtnEditClusters) is Border sBorder &&
            BtnEditClusters.Template.FindName("TxtSecondaryCluster", BtnEditClusters) is TextBlock sText)
        {
            if (!string.IsNullOrWhiteSpace(_project.SecondaryClusterId) &&
                !_project.SecondaryClusterId.Equals(primary.Id, StringComparison.OrdinalIgnoreCase))
            {
                var sec = _state.ResolveCluster(_project.SecondaryClusterId);
                sText.Text = sec.Name;
                sText.Foreground = ClusterBrushHelper.Solid(sec.ColorHex);
                sBorder.Background = ClusterBrushHelper.Soft(sec.ColorHex, 0x22);
                sBorder.BorderBrush = ClusterBrushHelper.Border(sec.ColorHex, 0x58);
                sBorder.Visibility = Visibility.Visible;
            }
            else
            {
                sBorder.Visibility = Visibility.Collapsed;
            }
        }

        // Trust Shield
        bool trusted = _project.TrustState == ProjectTrustState.Trusted;
        TxtTrustBtn.Text = trusted ? "TRUSTED" : "UNTRUSTED";
        var trustBrush = trusted ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Semantic.Warning");
        IconTrust.Stroke = trustBrush;
        TxtTrustBtn.Foreground = trustBrush;
        BtnTrustToggle.BorderBrush = trustBrush;

        // Gold Pin feedback
        IconStar.Fill = _project.IsPinned ? UiRes.Brush("Semantic.Gold") : Brushes.Transparent;
        IconStar.Stroke = _project.IsPinned ? UiRes.Brush("Semantic.Gold") : UiRes.Brush("Text.Secondary");
        TxtPin.Text = _project.IsPinned ? "Pinned" : "Pin";
        TxtPin.Foreground = _project.IsPinned ? UiRes.Brush("Semantic.Gold") : UiRes.Brush("Text.Secondary");

        BtnArchive.Content = _project.IsArchived ? "Restore" : "Archive";
        BtnGitHub.IsEnabled = !string.IsNullOrEmpty(_project.Git.WebRemoteUrl);
        BtnAg.Content = _project.ConversationCount > 0 ? "Continue AG Chat" : "Start AG Chat";

        TxtGitBranch.Text = _project.Git.IsGitRepo
            ? $"⎇ {_project.Git.Branch} @ {_project.Git.ShortSha} · {(_project.Git.DirtyCount > 0 ? $"{_project.Git.DirtyCount} dirty" : "clean")}" +
              (_project.Git.Ahead > 0 ? $" ↑{_project.Git.Ahead}" : "") + (_project.Git.Behind > 0 ? $" ↓{_project.Git.Behind}" : "")
            : "Git repository not initialized";

        TxtLastCommit.Text = _project.Git.IsGitRepo && !string.IsNullOrEmpty(_project.Git.LastCommitMessage)
            ? $"Last commit ({_project.Git.LastCommitDate}): {_project.Git.LastCommitMessage}"
            : "";

        if (_project.Git.ChangedFilesList.Count > 0)
        {
            BoxChangedFiles.Visibility = Visibility.Visible;
            TxtChangedFiles.Text = string.Join("\n", _project.Git.ChangedFilesList);
        }
        else
            BoxChangedFiles.Visibility = Visibility.Collapsed;

        TxtGswAuthor.Text = _project.Git.IsGitRepo ? $"{_project.Git.UserName} <{_project.Git.UserEmail}>" : "—";

        BtnDocAgents.Visibility = _project.Governance.HasAgentsMd ? Visibility.Visible : Visibility.Collapsed;
        BtnDocReadme.Visibility = File.Exists(Path.Combine(_project.FullPath, "README.md")) ? Visibility.Visible : Visibility.Collapsed;
        BtnDocMl.Visibility = _project.Governance.HasMlBridgeToml ? Visibility.Visible : Visibility.Collapsed;
        BtnDocPrek.Visibility = _project.Governance.HasPreCommit ? Visibility.Visible : Visibility.Collapsed;

        if (!TxtNote.IsFocused) TxtNote.Text = _project.Note;

        TabChats.Content = $"AG Chats ({_project.ConversationCount})";
        var openTaskCount = _state.Db.GetProjectTasks(_project.FullPath).Count(t => !t.IsCompleted);
        TabTasks.Content = $"Tasks ({openTaskCount})";
        TabMl.Content = _project.Governance.HasMlBridgeToml ? "MLBridge ●" : "MLBridge";

        LstChats.ItemsSource = _project.Conversations.Select(c => new ConvRowVm(c, scanArtifacts: true)).ToList();
        EmptyChats.Visibility = _project.ConversationCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderGswButtons();
    }

    private void RenderGswButtons()
    {
        PanelGswButtons.Children.Clear();
        var profiles = _state.Gsw.Profiles.LoadAll();
        for (int i = 0; i < profiles.Count; i++)
        {
            var p = profiles[i];
            var btn = new Button
            {
                Content = $"gsw {p.Id} (+pin GCM)",
                Style = Application.Current.Resources[i == 0 ? "BtnSecondary" : "BtnGhost"] as Style,
                Padding = new Thickness(10, 5, 10, 5),
                FontSize = 11.5,
                Tag = p.Id,
                Margin = new Thickness(0, 0, 8, 6),
                ToolTip = $"{p.UserName} <{p.UserEmail}> · gh:{p.GhAccount}"
            };
            btn.Click += BtnGswSwitch_Click;
            PanelGswButtons.Children.Add(btn);
        }

        var resetBtn = new Button
        {
            Content = "gsw reset",
            Style = Application.Current.Resources["BtnGhost"] as Style,
            Padding = new Thickness(10, 5, 10, 5),
            FontSize = 11.5,
            Tag = "reset",
            Margin = new Thickness(0, 0, 0, 6),
            ToolTip = "Clear local user.name/email/GCM overrides and fall back to ~/.gitconfig"
        };
        resetBtn.Click += BtnGswSwitch_Click;
        PanelGswButtons.Children.Add(resetBtn);
    }

    private async Task LoadGswAsync()
    {
        if (!_project.Git.IsGitRepo)
        {
            TxtGswOwner.Text = "—";
            TxtGswGh.Text = "—";
            TxtGswCred.Text = "—";
            return;
        }

        _gswReport = await Task.Run(() => _state.Gsw.InspectAsync(_project.FullPath));
        Dispatcher.Invoke(() =>
        {
            if (_gswReport is null) return;
            TxtGswAuthor.Text = $"{_gswReport.EffectiveUserName} <{_gswReport.EffectiveUserEmail}>";
            TxtGswOwner.Text = _gswReport.RemoteOwner ?? "(no GitHub origin)";
            TxtGswGh.Text = _gswReport.ActiveGhAccount ?? "(not detected)";
            TxtGswCred.Text = string.IsNullOrWhiteSpace(_gswReport.LocalCredentialUsername)
                ? $"helper={_gswReport.CredentialHelper ?? "default"} (unpinned)"
                : $"helper={_gswReport.CredentialHelper ?? "default"} · pinned user={_gswReport.LocalCredentialUsername}";

            if (_gswReport.Warnings.Count > 0)
            {
                BoxGswWarn.Visibility = Visibility.Visible;
                TxtGswWarn.Text = string.Join("\n", _gswReport.Warnings);
            }
            else
                BoxGswWarn.Visibility = Visibility.Collapsed;
        });
    }

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tab })
            SwitchTab(tab);
    }

    private void BtnOpenGitTab_Click(object sender, RoutedEventArgs e) => SwitchTab("Git");

    public void SwitchTab(string tab)
    {
        var previousTab = _activeTab;
        _activeTab = tab;
        _state.ViewState.LastVectorTabByProject[_project.FullPath] = tab;
        TabOverview.Style = Application.Current.Resources[tab == "Overview" ? "VectorTabActive" : "VectorTab"] as Style;
        TabGit.Style = Application.Current.Resources[tab == "Git" ? "VectorTabActive" : "VectorTab"] as Style;
        TabRoadmap.Style = Application.Current.Resources[tab == "Roadmap" ? "VectorTabActive" : "VectorTab"] as Style;
        TabTasks.Style = Application.Current.Resources[tab == "Tasks" ? "VectorTabActive" : "VectorTab"] as Style;
        TabMl.Style = Application.Current.Resources[tab == "Ml" ? "VectorTabActive" : "VectorTab"] as Style;
        TabRun.Style = Application.Current.Resources[tab == "Run" ? "VectorTabActive" : "VectorTab"] as Style;
        TabChats.Style = Application.Current.Resources[tab == "Chats" ? "VectorTabActive" : "VectorTab"] as Style;

        bool isGit = tab == "Git";
        bool isRoadmap = tab == "Roadmap";
        bool isTasks = tab == "Tasks";
        bool isMl = tab == "Ml";

        if (isGit && _gitWorkbench is null)
        {
            _gitWorkbench = new GitWorkbenchView(_state, _project);
            PanelGitWorkbench.Content = _gitWorkbench;
        }
        if (isRoadmap && _roadmapView is null)
        {
            _roadmapView = new VectorRoadmapView(_state, _project);
            PanelRoadmapHost.Content = _roadmapView;
        }
        if (isTasks && _tasksView is null)
        {
            _tasksView = new VectorTasksView(_state, _project, activeCount => TabTasks.Content = $"Tasks ({activeCount})");
            PanelTasksHost.Content = _tasksView;
        }
        if (isMl && _mlBridgeView is null)
        {
            _mlBridgeView = new VectorMlBridgeView(_state, _project);
            PanelMlHost.Content = _mlBridgeView;
        }

        PanelGitWorkbench.Visibility = isGit ? Visibility.Visible : Visibility.Collapsed;
        PanelRoadmapHost.Visibility = isRoadmap ? Visibility.Visible : Visibility.Collapsed;
        PanelTasksHost.Visibility = isTasks ? Visibility.Visible : Visibility.Collapsed;
        PanelMlHost.Visibility = isMl ? Visibility.Visible : Visibility.Collapsed;

        bool isStandard = !(isGit || isRoadmap || isTasks || isMl);
        StandardTabsScroll.Visibility = isStandard ? Visibility.Visible : Visibility.Collapsed;

        PanelOverview.Visibility = tab == "Overview" ? Visibility.Visible : Visibility.Collapsed;
        PanelRun.Visibility = tab == "Run" ? Visibility.Visible : Visibility.Collapsed;
        PanelChats.Visibility = tab == "Chats" ? Visibility.Visible : Visibility.Collapsed;

        if (!string.Equals(tab, previousTab, StringComparison.Ordinal) && MotionService.EffectiveEnabled)
        {
            UIElement activePanel = tab switch
            {
                "Git" => PanelGitWorkbench,
                "Roadmap" => PanelRoadmapHost,
                "Tasks" => PanelTasksHost,
                "Ml" => PanelMlHost,
                "Run" => PanelRun,
                "Chats" => PanelChats,
                _ => PanelOverview
            };
            _ = MotionService.FadeAndSlideYAsync(
                activePanel,
                0.0,
                1.0,
                6.0,
                0.0,
                Math.Min(MotionService.TransitionDurationMs, 220));
        }
    }

    private void BtnBack_Click(object sender, RoutedEventArgs e) => _state.RequestNavigate("Repositories");
    private void BtnPin_Click(object sender, RoutedEventArgs e) => _state.TogglePin(_project);
    private void BtnArchive_Click(object sender, RoutedEventArgs e) => _state.ToggleArchive(_project);

    private void BtnEditClusters_Click(object sender, RoutedEventArgs e)
    {
        var primaryItems = _state.Clusters
            .Select(c => new ClusterPickerItem(c.Id, c.Name, c.ColorHex, hasDot: true))
            .ToList();
        var secondaryItems = new List<ClusterPickerItem>
        {
            new("", "(None)", "#8E9BB8", hasDot: false)
        };
        secondaryItems.AddRange(primaryItems);

        CmbPrimaryCluster.ItemsSource = primaryItems;
        CmbSecondaryCluster.ItemsSource = secondaryItems;

        var effPrimary = _project.EffectivePrimaryClusterId;
        CmbPrimaryCluster.SelectedItem = primaryItems.FirstOrDefault(i => i.Id.Equals(effPrimary, StringComparison.OrdinalIgnoreCase))
                                         ?? primaryItems.FirstOrDefault();

        var effSec = _project.SecondaryClusterId ?? "";
        CmbSecondaryCluster.SelectedItem = secondaryItems.FirstOrDefault(i => i.Id.Equals(effSec, StringComparison.OrdinalIgnoreCase))
                                           ?? secondaryItems[0];

        PopupEditClusters.IsOpen = true;
    }

    private void BtnApplyClusters_Click(object sender, RoutedEventArgs e)
    {
        if (CmbPrimaryCluster.SelectedItem is not ClusterPickerItem primary)
        {
            PopupEditClusters.IsOpen = false;
            return;
        }
        var secondary = CmbSecondaryCluster.SelectedItem as ClusterPickerItem;
        string? secId = string.IsNullOrWhiteSpace(secondary?.Id) ? null : secondary!.Id;

        _state.SetProjectClusters(_project, primary.Id, secId);
        PopupEditClusters.IsOpen = false;
    }

    private void BtnCancelClusters_Click(object sender, RoutedEventArgs e)
        => PopupEditClusters.IsOpen = false;

    public sealed class ClusterPickerItem
    {
        public string Id { get; }
        public string Name { get; }
        public Brush ColorBrush { get; }
        public Visibility DotVis { get; }

        public ClusterPickerItem(string id, string name, string colorHex, bool hasDot)
        {
            Id = id;
            Name = name;
            ColorBrush = ClusterBrushHelper.Solid(colorHex);
            DotVis = hasDot ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void BtnTrustToggle_Click(object sender, RoutedEventArgs e)
    {
        var next = _project.TrustState == ProjectTrustState.Trusted ? ProjectTrustState.Untrusted : ProjectTrustState.Trusted;
        _state.SetTrust(_project, next);
    }

    private async void BtnInspectGsw_Click(object sender, RoutedEventArgs e)
    {
        await LoadGswAsync();
        _state.NotifyToast("Refreshed Git author, gh CLI & GCM credential status.", ToastKind.Info, 2000);
    }

    private async void BtnGswSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string profile } || !_project.Git.IsGitRepo) return;

        var (_, result) = await _state.ExecuteCommandAsync(
            "git.gsw-switch",
            parameters: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["profile"] = profile },
            targetProject: _project);
        if (!result.Cancelled)
            await LoadGswAsync();
    }

    private async void BtnRunAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action }) return;
        var cmdId = action.ToLowerInvariant() switch
        {
            "test" => "project.test",
            "lint" => "project.lint",
            "ruff-fix" => "project.ruff-fix",
            "prek" => "project.prek",
            "fetch" => "git.fetch",
            "status" => "git.status",
            _ => ""
        };
        if (string.IsNullOrEmpty(cmdId)) return;

        var spec = ProjectCommandRunner.ResolveSpec(_project, action);
        if (!spec.IsSupported)
        {
            _state.NotifyToast(spec.ErrorMessage ?? "Action not supported.", ToastKind.Warning, 3000);
            return;
        }

        var prevCts = Interlocked.Exchange(ref _activeRunCts, null);
        if (prevCts is not null)
        {
            try { prevCts.Cancel(); } catch { }
            try { prevCts.Dispose(); } catch { }
        }
        _activeRunCts = new CancellationTokenSource();
        BtnCancelRun.Visibility = Visibility.Visible;

        var buffer = new StringBuilder();
        TxtRunStatus.Text = $"● RUNNING  {spec.DisplayLabel}…";
        TxtRunStatus.Foreground = UiRes.Brush("Accent.Vector");
        TxtRunOutput.Text = "";

        var (_, result) = await _state.ExecuteCommandAsync(
            cmdId,
            targetProject: _project,
            onLine: line => Dispatcher.InvokeAsync(() =>
            {
                buffer.AppendLine(line);
                TxtRunOutput.Text = buffer.ToString();
                RunOutputScroll.ScrollToEnd();
            }),
            revealDrawerOnTracked: false,
            silentToast: true,
            ct: _activeRunCts.Token);

        BtnCancelRun.Visibility = Visibility.Collapsed;
        TxtRunStatus.Text = $"{(result.Cancelled ? "■ CANCELLED" : result.Ok ? "✓ PASSED" : "✕ FAILED")}  ·  {spec.DisplayLabel}  ({result.DurationSec:F2}s · exit {result.ExitCode})";
        TxtRunStatus.Foreground = result.Cancelled ? UiRes.Brush("Semantic.Warning") : result.Ok ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Semantic.Danger");
        if (string.IsNullOrWhiteSpace(TxtRunOutput.Text))
            TxtRunOutput.Text = string.IsNullOrWhiteSpace(result.Output) ? result.Summary : result.Output;

        // Reveal reactive safe `ruff --fix` button whenever lint/prek/test output contains safe-fixable Ruff issues
        var fullOut = string.IsNullOrWhiteSpace(result.Output) ? TxtRunOutput.Text : result.Output;
        var ruffSummary = RuffDiagnosticsHelper.Analyze(fullOut);
        if (!result.Ok && !result.Cancelled && !cmdId.Equals("project.ruff-fix", StringComparison.OrdinalIgnoreCase) && ruffSummary.CanSafeAutoFix)
        {
            BtnRuffFixReaction.Content = $"⚡ Fix Safe Ruff ({ruffSummary.SafeFixableCount})";
            BtnRuffFixReaction.Visibility = Visibility.Visible;
        }
        else if (cmdId.Equals("project.ruff-fix", StringComparison.OrdinalIgnoreCase) || result.Ok)
        {
            BtnRuffFixReaction.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnCancelRun_Click(object sender, RoutedEventArgs e)
    {
        _activeRunCts?.Cancel();
        _state.NotifyToast("Cancellation requested — terminating process tree.", ToastKind.Warning, 2000);
    }

    private void BtnAg_Click(object sender, RoutedEventArgs e) => Launch(AppLauncher.OpenInAntigravity(_project.FullPath, _project.Conversations.FirstOrDefault()?.ConversationId, _project.Name));
    private void BtnNewAg_Click(object sender, RoutedEventArgs e) => Launch(AppLauncher.StartNewAntigravityChat(_project.FullPath, _project.Name));
    private void BtnPw7_Click(object sender, RoutedEventArgs e) => Launch(AppLauncher.OpenInTerminal(_project.FullPath, false));
    private void BtnCode_Click(object sender, RoutedEventArgs e) => Launch(AppLauncher.OpenInVsCode(_project.FullPath));
    private void BtnBash_Click(object sender, RoutedEventArgs e) => Launch(AppLauncher.OpenInTerminal(_project.FullPath, true));
    private void BtnLazyGit_Click(object sender, RoutedEventArgs e) => Launch(AppLauncher.OpenLazyGit(_project.FullPath));
    private void BtnExplorer_Click(object sender, RoutedEventArgs e) => Launch(AppLauncher.OpenInExplorer(_project.FullPath));
    private void BtnGitHub_Click(object sender, RoutedEventArgs e) => Launch(AppLauncher.OpenUrl(_project.Git.WebRemoteUrl));

    private void BtnOpenDoc_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string file })
            Launch(AppLauncher.OpenFile(Path.Combine(_project.FullPath, file), allowedRoot: _project.FullPath));
    }

    private void TxtNote_LostFocus(object sender, RoutedEventArgs e) => _state.SaveNote(_project, TxtNote.Text, notify: false);
    private void BtnSaveNote_Click(object sender, RoutedEventArgs e) => _state.SaveNote(_project, TxtNote.Text, notify: true);

    private void BtnOpenChat_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvRowVm vm })
        {
            var res = AppLauncher.OpenConversation(vm.Model.NormalizedWorkspacePath, vm.Model.ConversationId);
            try { Clipboard.SetText($"conversation://{vm.Model.ConversationId}"); } catch { }
            Launch(res);
        }
    }

    private void BtnOpenArtifact_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvRowVm vm } && vm.LatestArtifactPath is not null)
            Launch(AppLauncher.OpenFile(vm.LatestArtifactPath, allowedRoot: vm.Model.BrainDirPath));
    }

    private void BtnOpenBrain_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvRowVm vm }) Launch(AppLauncher.OpenInExplorer(vm.Model.BrainDirPath));
    }

    private void BtnCopyChatId_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvRowVm vm })
        {
            Clipboard.SetText(vm.Model.ConversationId);
            _state.NotifyToast($"Copied ID: {vm.Model.ConversationId[..Math.Min(12, vm.Model.ConversationId.Length)]}…", ToastKind.Info, 1800);
        }
    }

    private void Launch((bool Ok, string Message) res)
        => _state.NotifyToast(res.Message, res.Ok ? ToastKind.Success : ToastKind.Danger, 2400);
}
