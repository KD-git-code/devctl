using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Integrations;
using DevCtl.UI.Controls;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Vector;

public partial class VectorMlBridgeView : UserControl
{
    private readonly WorkstationState _state;
    private readonly MlBridgeService _svc = new();
    private ProjectInfo _project;
    private MlBridgeConfigModel? _config;

    public VectorMlBridgeView(WorkstationState state, ProjectInfo project)
    {
        _state = state;
        _project = project;
        InitializeComponent();
        Loaded += async (_, _) => await ReloadAsync();
    }

    public void UpdateProject(ProjectInfo updated)
    {
        _project = updated;
        RenderRuns();
    }

    public async Task ReloadAsync()
    {
        _config = await Task.Run(() => _svc.LoadConfig(_project.FullPath));
        Render();
    }

    private void Render()
    {
        if (_config is null)
        {
            PanelUnconfigured.Visibility = Visibility.Visible;
            PanelConfigured.Visibility = Visibility.Collapsed;
            return;
        }

        PanelUnconfigured.Visibility = Visibility.Collapsed;
        PanelConfigured.Visibility = Visibility.Visible;

        TxtDatasetId.Text = string.IsNullOrWhiteSpace(_config.Dataset.Id) ? "(unset)" : _config.Dataset.Id;
        TxtConfigMeta.Text = $"Title: {_config.Dataset.Title}  ·  License: {_config.Dataset.License}  ·  Models: {_config.ModelsDir}/  ·  Kernels: {_config.Kernels.Count}";
        TxtPullDest.Text = $"Downloads into {_config.ModelsDir}/ + run_summary.md";
        TxtChecksHint.Text = string.IsNullOrWhiteSpace(_config.LintCmd)
            ? "Pre-push checks: none configured"
            : $"Pre-push check: {_config.LintCmd}" + (string.IsNullOrWhiteSpace(_config.SmokeCmd) ? "" : $" && {_config.SmokeCmd}");

        BadgeMlCli.Background = _config.HasMlBridgeCli ? UiRes.Brush("Semantic.SuccessSoft") : UiRes.Brush("Semantic.DangerSoft");
        TxtMlCli.Foreground = _config.HasMlBridgeCli ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Semantic.Danger");
        TxtMlCli.Text = _config.HasMlBridgeCli ? "mlbridge ✓" : "mlbridge ✕";

        BadgeKagCli.Background = _config.HasKaggleCli ? UiRes.Brush("Semantic.SuccessSoft") : UiRes.Brush("Semantic.WarningSoft");
        TxtKagCli.Foreground = _config.HasKaggleCli ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Semantic.Warning");
        TxtKagCli.Text = _config.HasKaggleCli ? "kaggle ✓" : "kaggle missing";

        if (_config.Kernels.Count > 0)
        {
            PanelKernelPush.Visibility = Visibility.Visible;
            CmbKernels.ItemsSource = _config.Kernels.Select(k => k.Name).ToList();
            CmbKernels.SelectedIndex = 0;
        }
        else
            PanelKernelPush.Visibility = Visibility.Collapsed;

        LstAssets.ItemsSource = _config.LocalAssets.Select(a => new AssetRowVm(a)).ToList();
        RenderRuns();
        RefreshRuffBannerFromHistory();
    }

    private void RefreshRuffBannerFromHistory()
    {
        var latestOp = _state.Operations.GetOperations()
            .FirstOrDefault(o => o.Target.Equals(_project.Name, StringComparison.OrdinalIgnoreCase) &&
                                 (o.CommandId.StartsWith("mlbridge.", StringComparison.OrdinalIgnoreCase) ||
                                  o.CommandId is "project.lint" or "project.ruff-fix"));

        if (latestOp is null || latestOp.IsActive || latestOp.CommandId.Equals("project.ruff-fix", StringComparison.OrdinalIgnoreCase) || latestOp.IsOk)
        {
            BannerRuffFix.Visibility = Visibility.Collapsed;
            return;
        }

        UpdateRuffBanner(RuffDiagnosticsHelper.AnalyzeLines(latestOp.OutputLines));
    }

    private void UpdateRuffBanner(RuffDiagnosticsSummary summary)
    {
        if (!summary.CanSafeAutoFix)
        {
            BannerRuffFix.Visibility = Visibility.Collapsed;
            return;
        }

        TxtRuffBannerTitle.Text = $"Pre-push lint failed · Ruff can safely auto-fix {summary.SafeFixableCount} of {summary.TotalErrors} issue(s)";
        var unsafeNote = summary.UnsafeFixableCount > 0
            ? $" ({summary.UnsafeFixableCount} unsafe fix(es) skipped intentionally — safe fixes only)"
            : " (safe fixes only — never modifies runtime behavior)";
        TxtRuffBannerDetail.Text = $"Command: ruff check . --fix{unsafeNote}";
        BtnRuffAutoFix.Content = $"⚡ Auto-Fix Safe ({summary.SafeFixableCount})";
        BannerRuffFix.Visibility = Visibility.Visible;
    }

    private void RenderRuns()
    {
        var runs = _state.MlRuns
            .Where(r => r.Project.Equals(_project.Name, StringComparison.OrdinalIgnoreCase))
            .Select(r => new MlRunRowVm(r))
            .ToList();
        GridProjMlRuns.ItemsSource = runs;
        TxtRunCount.Text = $"{runs.Count} run(s)";
        TxtNoRuns.Visibility = runs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void BtnInit_Click(object sender, RoutedEventArgs e)
    {
        var (_, res) = await _state.ExecuteCommandAsync("mlbridge.init", targetProject: _project);
        if (res.Ok) await ReloadAsync();
    }

    private async void BtnDryRun_Click(object sender, RoutedEventArgs e)
    {
        var msg = (TxtPushMessage.Text ?? "Sync code & notebooks").Trim();
        var skip = ChkSkipChecks.IsChecked == true ? "true" : "false";
        var (_, res) = await _state.ExecuteCommandAsync("mlbridge.push-dry",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["message"] = msg, ["skip_checks"] = skip },
            targetProject: _project);
        if (res.Ok) BannerRuffFix.Visibility = Visibility.Collapsed;
        else UpdateRuffBanner(RuffDiagnosticsHelper.Analyze(res.Output));
    }

    private async void BtnPushDataset_Click(object sender, RoutedEventArgs e)
    {
        var msg = (TxtPushMessage.Text ?? "Sync code & notebooks").Trim();
        var skip = ChkSkipChecks.IsChecked == true ? "true" : "false";
        var (_, res) = await _state.ExecuteCommandAsync("mlbridge.push",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["message"] = msg, ["skip_checks"] = skip },
            targetProject: _project);
        if (res.Ok) BannerRuffFix.Visibility = Visibility.Collapsed;
        else UpdateRuffBanner(RuffDiagnosticsHelper.Analyze(res.Output));
        await ReloadAsync();
    }

    private async void BtnRuffAutoFix_Click(object sender, RoutedEventArgs e)
    {
        var (_, res) = await _state.ExecuteCommandAsync("project.ruff-fix", targetProject: _project);
        if (!res.Cancelled)
        {
            var remaining = RuffDiagnosticsHelper.Analyze(res.Output);
            if (!remaining.CanSafeAutoFix)
                BannerRuffFix.Visibility = Visibility.Collapsed;
            else
                UpdateRuffBanner(remaining);
        }
    }

    private void BtnDismissRuffBanner_Click(object sender, RoutedEventArgs e)
        => BannerRuffFix.Visibility = Visibility.Collapsed;

    private async void BtnPushKernel_Click(object sender, RoutedEventArgs e)
    {
        if (CmbKernels.SelectedItem is not string kernelName) return;
        await _state.ExecuteCommandAsync("mlbridge.push-kernel",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["kernel"] = kernelName },
            targetProject: _project);
        await ReloadAsync();
    }

    private async void BtnPull_Click(object sender, RoutedEventArgs e)
    {
        var slug = (TxtPullSlug.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(slug))
        {
            _state.NotifyToast("Enter a Kaggle kernel slug (e.g. krishnealdutta/rsna-train).", ToastKind.Warning, 2400);
            TxtPullSlug.Focus();
            return;
        }
        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["slug"] = slug,
            ["tag"] = (TxtPullTag.Text ?? "").Trim()
        };
        await _state.ExecuteCommandAsync("mlbridge.pull", p, targetProject: _project);
        await ReloadAsync();
    }

    private void BtnKaggleBridge_Click(object sender, RoutedEventArgs e)
        => _state.RequestNavigate("Doctor", "Ml");

    private void BtnOpenToml_Click(object sender, RoutedEventArgs e)
    {
        if (_config is not null)
        {
            var res = AppLauncher.OpenFile(_config.ConfigPath, allowedRoot: _project.FullPath);
            _state.NotifyToast(res.Message, res.Ok ? ToastKind.Success : ToastKind.Danger, 2000);
        }
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await ReloadAsync();

    private void BtnOpenAsset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AssetRowVm vm }) return;
        var full = Path.Combine(_project.FullPath, vm.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        var res = vm.Model.Kind == "Folder"
            ? AppLauncher.OpenInExplorer(full)
            : AppLauncher.OpenFile(full, allowedRoot: _project.FullPath);
        _state.NotifyToast(res.Message, res.Ok ? ToastKind.Success : ToastKind.Warning, 2200);
    }

    private void BtnOpenRunArtifact_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MlRunRowVm vm } && !string.IsNullOrWhiteSpace(vm.Model.ArtifactPath))
        {
            var res = AppLauncher.OpenInExplorer(vm.Model.ArtifactPath);
            _state.NotifyToast(res.Message, res.Ok ? ToastKind.Success : ToastKind.Danger, 2000);
        }
    }

    public sealed class AssetRowVm
    {
        public MlBridgeLocalAsset Model { get; }
        public string RelativePath => Model.RelativePath;
        public string KindLabel => Model.Kind.ToUpperInvariant();
        public string Detail => Model.Kind == "Folder" ? $"{Model.FileCount} file(s)" : Model.Exists ? "Ready to sync" : "Missing on disk";
        public Visibility OpenVis => Model.Exists && (Model.Kind == "Folder" || Model.Kind == "Notebook" || Model.RelativePath.EndsWith(".md") || Model.RelativePath.EndsWith(".py") || Model.RelativePath.EndsWith(".toml") || Model.RelativePath.EndsWith(".json"))
            ? Visibility.Visible : Visibility.Collapsed;
        public Brush KindBg => Model.Kind switch
        {
            "Notebook" => UiRes.Brush("Accent.ForgeSoft"),
            "Folder" => UiRes.Brush("Accent.VectorSoft"),
            "Missing" => UiRes.Brush("Semantic.DangerSoft"),
            _ => UiRes.Brush("Surface.Raised")
        };
        public Brush KindFg => Model.Kind switch
        {
            "Notebook" => UiRes.Brush("Accent.Forge"),
            "Folder" => UiRes.Brush("Accent.Vector"),
            "Missing" => UiRes.Brush("Semantic.Danger"),
            _ => UiRes.Brush("Text.Secondary")
        };
        public AssetRowVm(MlBridgeLocalAsset m) => Model = m;
    }
}
