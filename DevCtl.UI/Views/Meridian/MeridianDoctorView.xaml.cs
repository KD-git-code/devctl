using System.Text;
using System.Windows;
using System.Windows.Controls;
using DevCtl.UI.Controls;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Views.Meridian;

public partial class MeridianDoctorView : UserControl
{
    private readonly WorkstationState _state;

    public MeridianDoctorView(WorkstationState state)
    {
        _state = state;
        InitializeComponent();
        _state.StateChanged += OnStateChanged;
        Unloaded += (_, _) => _state.StateChanged -= OnStateChanged;
        Render();
    }

    private void OnStateChanged() => Dispatcher.Invoke(Render);

    private void Render()
    {
        var h = _state.Health;
        if (h is null) return;

        var score = WorkstationState.ComputeHealthScore(h);
        var brush = h.FailCount > 0 ? UiRes.Brush("Semantic.Danger")
            : h.WarnCount > 0 ? UiRes.Brush("Semantic.Warning")
            : UiRes.Brush("Accent.Meridian");

        GaugeHealth.SetMetric("System Health", $"{h.PassCount} / {h.Checks.Count} Pass",
            $"{h.WarnCount} warn · {h.FailCount} fail", score, accentBrush: brush);
        TxtMeta.Text = $"Captured {h.CapturedAtLocal:HH:mm:ss} · RAM {h.RamUsedGb:F1}/{h.RamTotalGb:F1} GB ({h.RamUsedPercent:F0}%) · Commit {h.CommitUsedPercent:F0}%";
        GridChecks.ItemsSource = h.Checks.Select(c => new DoctorRowVm(c)).ToList();
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await _state.RefreshAllAsync();

    private void BtnCopy_Click(object sender, RoutedEventArgs e)
    {
        var h = _state.Health;
        if (h is null) return;
        var sb = new StringBuilder();
        sb.AppendLine($"VICTUS Meridian Doctor ({h.CapturedAtLocal:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine($"RAM: {h.RamUsedGb:F2}/{h.RamTotalGb:F2} GB ({h.RamUsedPercent:F1}%)");
        foreach (var c in h.Checks)
            sb.AppendLine($"[{c.Severity.ToString().ToUpperInvariant()}] {c.Category} / {c.Name}: {c.Summary}");
        Clipboard.SetText(sb.ToString());
        _state.NotifyToast("Copied Meridian diagnostic report to clipboard.", ToastKind.Success, 2000);
    }
}
