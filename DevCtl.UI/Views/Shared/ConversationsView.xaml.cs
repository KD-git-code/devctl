using System.Windows;
using System.Windows.Controls;
using DevCtl.Infrastructure;
using DevCtl.UI.Controls;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Shared;

public partial class ConversationsView : UserControl
{
    private readonly WorkstationState _state;
    private string _filter = "ALL";
    private List<ConvRowVm> _cachedRows = new();
    private long _lastRenderedVersion = -1;
    private long _rebuildVersion;

    public ConversationsView(WorkstationState state)
    {
        _state = state;
        InitializeComponent();
        _state.StateChanged += OnStateChanged;
        Unloaded += (_, _) => _state.StateChanged -= OnStateChanged;
        _ = RebuildAsync(force: true);
    }

    public void FocusSearch() => TxtSearch.Focus();

    private void OnStateChanged()
    {
        if (_state.ConversationsVersion == _lastRenderedVersion) return;
        _ = RebuildAsync(force: false);
    }

    private async Task RebuildAsync(bool force)
    {
        if (!force && _state.ConversationsVersion == _lastRenderedVersion) return;
        _lastRenderedVersion = _state.ConversationsVersion;
        long ver = Interlocked.Increment(ref _rebuildVersion);
        var raw = _state.Conversations;
        // Scan brain/*.md off the UI thread ONLY when ConversationsVersion actually changed!
        var built = await Task.Run(() => raw.Select(c => new ConvRowVm(c, scanArtifacts: true)).ToList());
        if (ver != Volatile.Read(ref _rebuildVersion)) return;
        await Dispatcher.InvokeAsync(() =>
        {
            if (ver != Volatile.Read(ref _rebuildVersion) || !IsLoaded) return;
            _cachedRows = built;
            ApplyFilter();
        });
    }

    private void ApplyFilter()
    {
        var q = (TxtSearch.Text ?? "").Trim();
        var filtered = _cachedRows.Where(v =>
            (_filter == "ALL" ||
             (_filter == "LINKED" && !string.IsNullOrEmpty(v.Model.NormalizedWorkspacePath)) ||
             (_filter == "GLOBAL" && string.IsNullOrEmpty(v.Model.NormalizedWorkspacePath))) &&
            (string.IsNullOrEmpty(q) ||
             v.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             v.Model.Preview.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             v.WorkspaceLabel.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             v.Model.ConversationId.Contains(q, StringComparison.OrdinalIgnoreCase))
        ).ToList();

        LstConvs.ItemsSource = filtered;
        TxtSubtitle.Text = $"{filtered.Count} conversation(s) · Routes via antigravity://conversation/<id>.";
    }

    private void Filter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button clicked || clicked.Tag is not string tag) return;
        _filter = tag;
        foreach (var b in new[] { ChipAll, ChipLinked, ChipGlobal })
            b.Style = Application.Current.Resources[b == clicked ? "ChipButtonActive" : "ChipButton"] as Style;
        ApplyFilter();
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void BtnOpen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvRowVm vm })
        {
            var res = AppLauncher.OpenConversation(vm.Model.NormalizedWorkspacePath, vm.Model.ConversationId);
            try { Clipboard.SetText($"conversation://{vm.Model.ConversationId}"); } catch { }
            _state.NotifyToast(res.Message, res.Ok ? ToastKind.Success : ToastKind.Warning);
        }
    }

    private void BtnArtifact_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvRowVm vm } && vm.LatestArtifactPath is not null)
        {
            var res = AppLauncher.OpenFile(vm.LatestArtifactPath);
            _state.NotifyToast(res.Message, res.Ok ? ToastKind.Success : ToastKind.Danger);
        }
    }

    private void BtnBrain_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvRowVm vm })
        {
            var res = AppLauncher.OpenInExplorer(vm.Model.BrainDirPath);
            _state.NotifyToast(res.Message, res.Ok ? ToastKind.Success : ToastKind.Danger);
        }
    }

    private void BtnCopy_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConvRowVm vm })
        {
            Clipboard.SetText(vm.Model.ConversationId);
            _state.NotifyToast($"Copied ID: {vm.Model.ConversationId[..Math.Min(12, vm.Model.ConversationId.Length)]}…", ToastKind.Info, 1800);
        }
    }
}
