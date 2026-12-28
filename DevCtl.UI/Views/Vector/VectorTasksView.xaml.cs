using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DevCtl.Core.Models;
using DevCtl.UI.Controls;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Vector;

public partial class VectorTasksView : UserControl
{
    private readonly WorkstationState _state;
    private readonly Action<int>? _onActiveCountChanged;
    private ProjectInfo _project;
    private string _filter = "Active";
    private IReadOnlyList<ProjectTaskItem> _all = Array.Empty<ProjectTaskItem>();

    public VectorTasksView(WorkstationState state, ProjectInfo project, Action<int>? onActiveCountChanged = null)
    {
        _state = state;
        _project = project;
        _onActiveCountChanged = onActiveCountChanged;
        InitializeComponent();
        Loaded += (_, _) => Reload();
    }

    public void UpdateProject(ProjectInfo updated)
    {
        _project = updated;
        Reload();
    }

    public void Reload()
    {
        _all = _state.Db.GetProjectTasks(_project.FullPath);
        int activeCount = _all.Count(t => !t.IsCompleted);
        int doneCount = _all.Count - activeCount;

        TxtTaskSummary.Text = $"{activeCount} active · {doneCount} completed";
        BtnClearDone.IsEnabled = doneCount > 0;
        _onActiveCountChanged?.Invoke(activeCount);

        IEnumerable<ProjectTaskItem> filtered = _filter switch
        {
            "Active" => _all.Where(t => !t.IsCompleted),
            "Completed" => _all.Where(t => t.IsCompleted),
            _ => _all
        };

        var rows = filtered.Select(t => new TaskRowVm(t)).ToList();
        LstTasks.ItemsSource = rows;
        TxtEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddFromInput()
    {
        var title = (TxtNewTask.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(title)) return;

        var group = (CmbGroup.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "General";
        _state.Db.AddProjectTask(_project.FullPath, title, group);
        TxtNewTask.Text = "";
        Reload();
        TxtNewTask.Focus();
    }

    private void BtnAdd_Click(object sender, RoutedEventArgs e) => AddFromInput();

    private void TxtNewTask_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) AddFromInput();
    }

    private void ChkTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: TaskRowVm vm }) return;
        _state.Db.ToggleProjectTask(vm.Model.Id, !vm.Model.IsCompleted);
        Reload();
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TaskRowVm vm }) return;
        _state.Db.DeleteProjectTask(vm.Model.Id);
        Reload();
    }

    private void BtnClearDone_Click(object sender, RoutedEventArgs e)
    {
        int removed = 0;
        foreach (var t in _all.Where(x => x.IsCompleted))
            if (_state.Db.DeleteProjectTask(t.Id)) removed++;
        if (removed > 0)
            _state.NotifyToast($"Cleared {removed} completed task(s)", ToastKind.Info, 1800);
        Reload();
    }

    private void Chip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        _filter = tag;
        foreach (var b in new[] { ChipActive, ChipAll, ChipCompleted })
            b.Style = Application.Current.Resources[(string)b.Tag == tag ? "ChipButtonActive" : "ChipButton"] as Style;
        Reload();
    }

    public sealed class TaskRowVm
    {
        public ProjectTaskItem Model { get; }
        public string Title => Model.Title;
        public string GroupName => Model.GroupName;
        public bool IsCompleted => Model.IsCompleted;
        public Brush TitleFg => IsCompleted ? UiRes.Brush("Text.Muted") : UiRes.Brush("Text.Primary");
        public TextDecorationCollection? TitleDeco => IsCompleted ? TextDecorations.Strikethrough : null;
        public Brush GroupBg => Model.GroupName.ToLowerInvariant() switch
        {
            "bugs" => UiRes.Brush("Semantic.DangerSoft"),
            "experiments" => UiRes.Brush("Accent.ForgeSoft"),
            "code" => UiRes.Brush("Accent.VectorSoft"),
            "docs" => UiRes.Brush("Accent.MeridianSoft"),
            _ => UiRes.Brush("Surface.Raised")
        };
        public Brush GroupFg => Model.GroupName.ToLowerInvariant() switch
        {
            "bugs" => UiRes.Brush("Semantic.Danger"),
            "experiments" => UiRes.Brush("Accent.Forge"),
            "code" => UiRes.Brush("Accent.Vector"),
            "docs" => UiRes.Brush("Accent.Meridian"),
            _ => UiRes.Brush("Text.Secondary")
        };
        public TaskRowVm(ProjectTaskItem m) => Model = m;
    }
}
