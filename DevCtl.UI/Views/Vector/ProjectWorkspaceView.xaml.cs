using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.UI.Controls;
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

    public ProjectInfo CurrentProject => _project;

    public ProjectWorkspaceView(WorkstationState state, ProjectInfo project)
    {
        _state = state;
        _project = project;
        InitializeComponent();
        _state.StateChanged += OnStateChanged;
        Unloaded += (_, _) =>
        {
            _state.StateChanged -= OnStateChanged;
            _activeRunCts?.Cancel();
        };
        RenderProject();
        _ = LoadGswAsync();
    }

    private void OnStateChanged()
    {
        Dispatcher.Invoke(() =>
        {
            var refreshed = _state.FindProject(_project.FullPath);
            if (refreshed is not null)
            {
                _project = refreshed;
                RenderProject();
            }
        });
    }

    private void RenderProject()
    {
        TxtName.Text = _project.Name;
        TxtStack.Text = _project.StackLabel;
        TxtPath.Text = _project.FullPath;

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
        LstChats.ItemsSource = _project.Conversations.Select(c => new ConvRowVm(c, scanArtifacts: true)).ToList();
        EmptyChats.Visibility = _project.ConversationCount == 0 ? Visibility.Visible : Visibility.Collapsed;

        var projRuns = _state.MlRuns.Where(r => r.Project.Equals(_project.Name, StringComparison.OrdinalIgnoreCase))
            .Select(r => new MlRunRowVm(r)).ToList();
        GridProjMlRuns.ItemsSource = projRuns;
        TxtMlSummary.Text = _project.Governance.HasMlBridgeToml
            ? $".mlbridge.toml detected · {projRuns.Count} run(s) logged in ~/.local/share/mlbridge/runs.db. Full interactive push/pull deck arrives in Phase 4."
            : "No .mlbridge.toml detected in this project. Run `mlbridge init` inside this repo to link Kaggle datasets & kernels.";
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
        if (sender is not Button { Tag: string tab }) return;
        _activeTab = tab;
        TabOverview.Style = Application.Current.Resources[tab == "Overview" ? "VectorTabActive" : "VectorTab"] as Style;
        TabRun.Style = Application.Current.Resources[tab == "Run" ? "VectorTabActive" : "VectorTab"] as Style;
        TabChats.Style = Application.Current.Resources[tab == "Chats" ? "VectorTabActive" : "VectorTab"] as Style;
        TabMl.Style = Application.Current.Resources[tab == "Ml" ? "VectorTabActive" : "VectorTab"] as Style;

        PanelOverview.Visibility = tab == "Overview" ? Visibility.Visible : Visibility.Collapsed;
        PanelRun.Visibility = tab == "Run" ? Visibility.Visible : Visibility.Collapsed;
        PanelChats.Visibility = tab == "Chats" ? Visibility.Visible : Visibility.Collapsed;
        PanelMl.Visibility = tab == "Ml" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnBack_Click(object sender, RoutedEventArgs e) => _state.RequestNavigate("Repositories");
    private void BtnPin_Click(object sender, RoutedEventArgs e) => _state.TogglePin(_project);
    private void BtnArchive_Click(object sender, RoutedEventArgs e) => _state.ToggleArchive(_project);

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

        var outcome = _state.AskPermission(new PermissionPromptRequest(
            Title: $"Switch Git Account -> {profile}",
            ActionSummary: $"Updates local Git author (--local user.name/email), switches active `gh` account, and aligns local Git Credential Manager username for '{_project.Name}'.",
            Executable: "pwsh",
            Arguments: new[] { "-NoProfile", "-File", "gsw.ps1", profile },
            WorkingDirectory: _project.FullPath,
            RiskLevel: CommandRiskLevel.Mutating,
            RequiresTrustApproval: false,
            ProjectName: _project.Name,
            GitIdentitySummary: $"Current: {_project.Git.UserName} <{_project.Git.UserEmail}>"
        ));
        if (outcome == PermissionPromptOutcome.Cancelled) return;

        var (ok, msg) = await _state.Gsw.SwitchProfileAsync(_project.FullPath, profile, alignGcmUsername: true);
        _state.NotifyToast(msg, ok ? ToastKind.Success : ToastKind.Danger, 3200);
        await _state.RefreshSingleProjectGitAsync(_project);
        await LoadGswAsync();
    }

    private async void BtnRunAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action }) return;
        var spec = ProjectCommandRunner.ResolveSpec(_project, action);
        if (!spec.IsSupported)
        {
            _state.NotifyToast(spec.ErrorMessage ?? "Action not supported.", ToastKind.Warning, 3000);
            return;
        }

        var decision = TrustPolicy.Evaluate(spec.RiskLevel, spec.ExecutesProjectCode, _project.TrustState);
        if (decision != GuardrailDecision.Allow)
        {
            var outcome = _state.AskPermission(new PermissionPromptRequest(
                Title: $"Execute `{action}` on {_project.Name}",
                ActionSummary: $"Run {spec.DisplayLabel} inside {_project.Name} with live secret redaction and SQLite audit logging.",
                Executable: spec.Executable,
                Arguments: spec.Arguments,
                WorkingDirectory: _project.FullPath,
                RiskLevel: spec.RiskLevel,
                RequiresTrustApproval: decision == GuardrailDecision.RequireTrustAndConfirm,
                ProjectName: _project.Name,
                GitIdentitySummary: _project.Git.IsGitRepo ? $"{_project.Git.UserName} <{_project.Git.UserEmail}> ({_project.Git.Branch})" : null
            ));
            if (outcome == PermissionPromptOutcome.Cancelled) return;
            if (outcome == PermissionPromptOutcome.TrustAndAllow)
                _state.SetTrust(_project, ProjectTrustState.Trusted);
        }

        _activeRunCts?.Cancel();
        _activeRunCts = new CancellationTokenSource();
        BtnCancelRun.Visibility = Visibility.Visible;

        var buffer = new StringBuilder();
        TxtRunStatus.Text = $"● RUNNING  {spec.DisplayLabel}…";
        TxtRunStatus.Foreground = UiRes.Brush("Accent.Vector");
        TxtRunOutput.Text = "";

        var result = await ProjectCommandRunner.RunActionAsync(
            _project,
            action,
            auditDb: _state.Db,
            onOutputLine: line => Dispatcher.InvokeAsync(() =>
            {
                buffer.AppendLine(line);
                TxtRunOutput.Text = buffer.ToString();
                RunOutputScroll.ScrollToEnd();
            }),
            ct: _activeRunCts.Token);

        BtnCancelRun.Visibility = Visibility.Collapsed;
        TxtRunStatus.Text = $"{(result.Cancelled ? "■ CANCELLED" : result.Ok ? "✓ PASSED" : "✕ FAILED")}  ·  {result.CommandLine}  ({result.DurationSec:F2}s · exit {result.ExitCode})";
        TxtRunStatus.Foreground = result.Cancelled ? UiRes.Brush("Semantic.Warning") : result.Ok ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Semantic.Danger");
        if (string.IsNullOrWhiteSpace(TxtRunOutput.Text))
            TxtRunOutput.Text = result.Output;

        _state.ReloadAuditOnly();
        if (action == "fetch") await _state.RefreshSingleProjectGitAsync(_project);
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
