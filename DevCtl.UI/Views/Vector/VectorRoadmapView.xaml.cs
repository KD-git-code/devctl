using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Integrations;
using DevCtl.UI.Controls;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Vector;

public partial class VectorRoadmapView : UserControl
{
    private readonly WorkstationState _state;
    private readonly RoadmapFileService _svc = new();
    private ProjectInfo _project;
    private RoadmapDocument? _doc;

    public VectorRoadmapView(WorkstationState state, ProjectInfo project)
    {
        _state = state;
        _project = project;
        InitializeComponent();
        Loaded += (_, _) => Reload();
        SizeChanged += (_, _) => UpdateProgressBarWidth();
    }

    public void UpdateProject(ProjectInfo updated) => _project = updated;

    public void Reload()
    {
        _doc = _svc.Load(_project.FullPath);
        Render();
    }

    private void Render()
    {
        if (_doc is null)
        {
            PanelEmpty.Visibility = Visibility.Visible;
            PanelEditor.Visibility = Visibility.Collapsed;
            return;
        }

        PanelEmpty.Visibility = Visibility.Collapsed;
        PanelEditor.Visibility = Visibility.Visible;

        TxtFileName.Text = _doc.FileName;
        TxtDocTitle.Text = _doc.DocumentTitle;
        TxtProgressSummary.Text = $"{_doc.Stages.Count} stage(s)  ·  {_doc.CompletedSteps}/{_doc.TotalSteps} steps completed ({_doc.ProgressPercent:F0}%)";
        LstStages.ItemsSource = _doc.Stages.Select((s, idx) => new StageVm(s, idx)).ToList();
        Dispatcher.InvokeAsync(UpdateProgressBarWidth, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void UpdateProgressBarWidth()
    {
        if (_doc is null) return;
        if (BarProgress.Parent is Border track && track.ActualWidth > 0)
            BarProgress.Width = track.ActualWidth * Math.Clamp(_doc.ProgressPercent / 100.0, 0.0, 1.0);
    }

    private async Task PersistDocAsync(RoadmapDocument updated, string summary)
    {
        var (ok, msg) = await _svc.SaveAsync(_project.FullPath, updated);
        if (!ok)
        {
            _state.NotifyToast(msg, ToastKind.Danger, 2800);
            return;
        }
        _doc = updated;
        _state.Db.LogAudit("roadmap.save", "Roadmap", _project.Name, CommandRiskLevel.Mutating,
            updated.FileName, "Success", 0, 0, summary);
        _state.ReloadAuditOnly();
        Render();
    }

    private async void BtnCreateDefault_Click(object sender, RoutedEventArgs e)
    {
        var (ok, doc, msg) = await _svc.CreateDefaultAsync(_project.FullPath, _project.Name);
        if (ok && doc is not null)
        {
            _doc = doc;
            _state.Db.LogAudit("roadmap.create", "Roadmap", _project.Name, CommandRiskLevel.Mutating,
                "ProjectStage.md", "Success", 0, 0, msg);
            _state.ReloadAuditOnly();
            _state.NotifyToast(msg, ToastKind.Success, 2200);
            Render();
        }
        else
            _state.NotifyToast(msg, ToastKind.Danger, 2800);
    }

    private void BtnModeStructured_Click(object sender, RoutedEventArgs e)
    {
        BtnModeStructured.Style = Application.Current.Resources["ChipButtonActive"] as Style;
        BtnModeRaw.Style = Application.Current.Resources["ChipButton"] as Style;
        ScrollStructured.Visibility = Visibility.Visible;
        PanelRawEditor.Visibility = Visibility.Collapsed;
        Reload();
    }

    private void BtnModeRaw_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null) return;
        BtnModeStructured.Style = Application.Current.Resources["ChipButton"] as Style;
        BtnModeRaw.Style = Application.Current.Resources["ChipButtonActive"] as Style;
        ScrollStructured.Visibility = Visibility.Collapsed;
        PanelRawEditor.Visibility = Visibility.Visible;
        TxtRawMarkdown.Text = File.Exists(_doc.FilePath) ? File.ReadAllText(_doc.FilePath) : RoadmapFileService.Render(_doc);
    }

    private async void BtnSaveRaw_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null) return;
        var (ok, msg) = await _svc.SaveRawAsync(_project.FullPath, _doc.FilePath, TxtRawMarkdown.Text);
        if (ok)
        {
            _state.Db.LogAudit("roadmap.save-raw", "Roadmap", _project.Name, CommandRiskLevel.Mutating,
                _doc.FileName, "Success", 0, 0, "Saved raw Markdown roadmap");
            _state.ReloadAuditOnly();
            _state.NotifyToast(msg, ToastKind.Success, 2000);
            _doc = _svc.Load(_project.FullPath);
            Render();
        }
        else
            _state.NotifyToast(msg, ToastKind.Danger, 2800);
    }

    private void BtnToggleAddStage_Click(object sender, RoutedEventArgs e)
    {
        PanelAddStage.Visibility = PanelAddStage.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (PanelAddStage.Visibility == Visibility.Visible) TxtNewStageTitle.Focus();
    }

    private async void BtnConfirmAddStage_Click(object sender, RoutedEventArgs e) => await AddStageFromInputAsync();

    private async void TxtNewStageTitle_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await AddStageFromInputAsync();
    }

    private async Task AddStageFromInputAsync()
    {
        if (_doc is null) return;
        var title = (TxtNewStageTitle.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(title)) return;

        var list = _doc.Stages.ToList();
        list.Add(new RoadmapStage(
            Id: Guid.NewGuid().ToString("N")[..8],
            OrderNumber: list.Count + 1,
            Title: title,
            Status: RoadmapStageStatus.Upcoming,
            Steps: Array.Empty<RoadmapStepItem>(),
            Notes: Array.Empty<string>()));

        TxtNewStageTitle.Text = "";
        PanelAddStage.Visibility = Visibility.Collapsed;
        await PersistDocAsync(_doc with { Stages = list }, $"Added roadmap stage '{title}'");
    }

    private async void BtnCycleStatus_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || sender is not Button { Tag: StageVm vm }) return;
        var next = vm.Model.Status switch
        {
            RoadmapStageStatus.Upcoming => RoadmapStageStatus.Active,
            RoadmapStageStatus.Active => RoadmapStageStatus.Done,
            _ => RoadmapStageStatus.Upcoming
        };
        var list = _doc.Stages.Select(s => s.Id == vm.Model.Id ? s with { Status = next } : s).ToList();
        await PersistDocAsync(_doc with { Stages = list }, $"Stage '{vm.Model.Title}' -> {next}");
    }

    private async void BtnMoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || sender is not Button { Tag: StageVm vm } || vm.Index <= 0) return;
        var list = _doc.Stages.ToList();
        (list[vm.Index - 1], list[vm.Index]) = (list[vm.Index], list[vm.Index - 1]);
        await PersistDocAsync(_doc with { Stages = list }, $"Moved stage '{vm.Model.Title}' up");
    }

    private async void BtnMoveDown_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || sender is not Button { Tag: StageVm vm } || vm.Index >= _doc.Stages.Count - 1) return;
        var list = _doc.Stages.ToList();
        (list[vm.Index], list[vm.Index + 1]) = (list[vm.Index + 1], list[vm.Index]);
        await PersistDocAsync(_doc with { Stages = list }, $"Moved stage '{vm.Model.Title}' down");
    }

    private async void BtnDeleteStage_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || sender is not Button { Tag: StageVm vm }) return;
        var list = _doc.Stages.Where(s => s.Id != vm.Model.Id).ToList();
        await PersistDocAsync(_doc with { Stages = list }, $"Removed roadmap stage '{vm.Model.Title}'");
    }

    private async void ChkStep_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || sender is not CheckBox { Tag: StepVm svm }) return;
        var list = _doc.Stages.Select(stage =>
        {
            if (stage.Id != svm.StageId) return stage;
            var newSteps = stage.Steps.Select(st => st.Id == svm.Model.Id ? st with { IsDone = !st.IsDone } : st).ToList();
            return stage with { Steps = newSteps };
        }).ToList();
        await PersistDocAsync(_doc with { Stages = list }, $"Toggled roadmap step '{svm.Model.Text}'");
    }

    private async void BtnDeleteStep_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || sender is not Button { Tag: StepVm svm }) return;
        var list = _doc.Stages.Select(stage =>
            stage.Id == svm.StageId
                ? stage with { Steps = stage.Steps.Where(st => st.Id != svm.Model.Id).ToList() }
                : stage).ToList();
        await PersistDocAsync(_doc with { Stages = list }, $"Removed roadmap step '{svm.Model.Text}'");
    }

    private async void TxtAddStep_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox { DataContext: StageVm svm } tb) return;
        var text = (tb.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(text)) return;
        tb.Text = "";
        await AppendStepAsync(svm.Model.Id, text);
    }

    private async void BtnAddStep_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: StageVm svm, Parent: Grid g }) return;
        var tb = g.Children.OfType<TextBox>().FirstOrDefault();
        if (tb is null) return;
        var text = (tb.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(text)) { tb.Focus(); return; }
        tb.Text = "";
        await AppendStepAsync(svm.Model.Id, text);
    }

    private async Task AppendStepAsync(string stageId, string text)
    {
        if (_doc is null) return;
        var list = _doc.Stages.Select(stage =>
        {
            if (stage.Id != stageId) return stage;
            var newSteps = stage.Steps.ToList();
            newSteps.Add(new RoadmapStepItem(Guid.NewGuid().ToString("N")[..8], text, false));
            return stage with { Steps = newSteps };
        }).ToList();
        await PersistDocAsync(_doc with { Stages = list }, $"Added roadmap step '{text}'");
    }

    private void BtnOpenInEditor_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is not null)
        {
            var res = AppLauncher.OpenFile(_doc.FilePath, allowedRoot: _project.FullPath);
            _state.NotifyToast(res.Message, res.Ok ? ToastKind.Success : ToastKind.Danger, 2000);
        }
    }

    public sealed class StepVm
    {
        public string StageId { get; }
        public RoadmapStepItem Model { get; }
        public bool IsDone => Model.IsDone;
        public string Text => Model.Text;
        public Brush TextFg => IsDone ? UiRes.Brush("Text.Muted") : UiRes.Brush("Text.Primary");
        public TextDecorationCollection? TextDeco => IsDone ? TextDecorations.Strikethrough : null;
        public StepVm(string stageId, RoadmapStepItem m) { StageId = stageId; Model = m; }
    }

    public sealed class StageVm
    {
        public RoadmapStage Model { get; }
        public int Index { get; }
        public string StageBadge => $"STAGE {Index + 1}";
        public string Title => Model.Title;
        public string CountMeta => Model.TotalCount > 0 ? $"{Model.DoneCount}/{Model.TotalCount}" : "0 steps";
        public string StatusLabel => Model.Status.ToString().ToUpperInvariant();
        public string NotesText => string.Join("\n", Model.Notes);
        public Visibility NotesVis => Model.Notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        public IReadOnlyList<StepVm> StepVms { get; }

        public Brush CardBorder => Model.Status == RoadmapStageStatus.Active
            ? UiRes.Brush("Accent.VectorBorder") : UiRes.Brush("Border.Subtle");
        public Brush StatusBg => Model.Status switch
        {
            RoadmapStageStatus.Done => UiRes.Brush("Semantic.SuccessSoft"),
            RoadmapStageStatus.Active => UiRes.Brush("Accent.VectorSoft"),
            _ => UiRes.Brush("Surface.Sunken")
        };
        public Brush StatusBorder => Model.Status switch
        {
            RoadmapStageStatus.Done => UiRes.Brush("Semantic.Success"),
            RoadmapStageStatus.Active => UiRes.Brush("Accent.VectorBorder"),
            _ => UiRes.Brush("Border.Subtle")
        };
        public Brush StatusFg => Model.Status switch
        {
            RoadmapStageStatus.Done => UiRes.Brush("Semantic.Success"),
            RoadmapStageStatus.Active => UiRes.Brush("Accent.Vector"),
            _ => UiRes.Brush("Text.Muted")
        };

        public StageVm(RoadmapStage m, int idx)
        {
            Model = m;
            Index = idx;
            StepVms = m.Steps.Select(s => new StepVm(m.Id, s)).ToList();
        }
    }
}
