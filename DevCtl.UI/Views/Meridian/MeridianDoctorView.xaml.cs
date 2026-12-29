using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DevCtl.Core.Models;
using DevCtl.Infrastructure.Integrations;
using DevCtl.Infrastructure.Intelligence;
using DevCtl.Infrastructure.Meridian;
using DevCtl.UI.Controls;
using DevCtl.UI.Motion;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;
using DevCtl.UI.Windows;
using ScottPlot;
using SpColor = ScottPlot.Color;
using WpfBrush = System.Windows.Media.Brush;

namespace DevCtl.UI.Views.Meridian;

public partial class MeridianDoctorView : UserControl
{
    private readonly WorkstationState _state;
    private readonly DispatcherTimer _autoCycleTimer;
    private readonly DispatcherTimer _kaggleWatchTimer;
    private readonly DispatcherTimer _kaggleRadarTimer;
    private readonly Dictionary<string, string> _lastKnownKernelStatuses = new(StringComparer.OrdinalIgnoreCase);
    private bool _kaggleRadarBusy;

    private int _activeDeckIndex;
    private int _windowSamples = 40; // Default 2m @ 3s
    private bool _autoCycleEnabled;
    private bool _hoveringStage;
    private string _docFilter = "ALL";
    private string _pkgCategoryFilter = "ALL";
    private string _deck4BottomTab = "PATH";

    private IReadOnlyList<PythonEnvInfo> _envs = Array.Empty<PythonEnvInfo>();
    private PythonEnvInfo? _selectedEnv;
    private PythonPackageInfo? _selectedPkg;

    private IReadOnlyList<KaggleKernelSummary> _kernels = Array.Empty<KaggleKernelSummary>();
    private string? _activeKaggleSlug;
    private CancellationTokenSource? _kagglePeekCts;
    private bool _watchingActiveKernel;
    private bool _suppressKaggleSelect;
    private string? _lastAppendedKaggleLine;

    private IReadOnlyList<MaskedEnvVarEntry> _allEnvVars = Array.Empty<MaskedEnvVarEntry>();
    private IReadOnlyList<PathEntryStatus> _pathEntries = Array.Empty<PathEntryStatus>();
    private bool _envsLoaded;
    private bool _kaggleLoaded;
    private bool _toolchainLoaded;

    private ScottPlot.Plottables.Crosshair? _memCrosshair;
    private long _lastCrosshairTickMs;

    private static readonly (string Title, string Short)[] DeckMeta =
    {
        ("Systems Observatory", "Telemetry & Doctor"),
        ("Python Environment Manager", "Python Envs"),
        ("Kaggle Live Bridge", "Kaggle Live"),
        ("Toolchain, Vault & Cache", "Toolchain")
    };

    public MeridianDoctorView(WorkstationState state, int? explicitDeckIndex = null, bool focusCacheSweeper = false)
    {
        _state = state;
        InitializeComponent();

        // Restore persistent MSO ViewState (0ms tab-switch continuity!)
        var vs = _state.ViewState;
        _activeDeckIndex = explicitDeckIndex is >= 0 and <= 3 ? explicitDeckIndex.Value : vs.MeridianActiveDeck;
        vs.MeridianActiveDeck = _activeDeckIndex;
        _windowSamples = vs.MeridianWindowSamples;
        _autoCycleEnabled = vs.MeridianAutoCycle;
        _docFilter = vs.MeridianDocFilter;
        _pkgCategoryFilter = vs.MeridianPkgFilter;
        _activeKaggleSlug = vs.MeridianActiveKaggleSlug;
        _deck4BottomTab = focusCacheSweeper ? "CACHE" : "PATH";

        ChkGpuWake.IsChecked = _state.AutoUpdater.AllowGpuWake;
        ChkHidePydevd.IsChecked = vs.MeridianHidePydevd;

        // Sync restored filter & window chip visual states immediately
        foreach (var b in new[] { BtnWin2m, BtnWin5m, BtnWin15m })
            b.Style = Application.Current.Resources[(string)b.Tag == _windowSamples.ToString() ? "ChipButtonActive" : "ChipButton"] as Style;
        foreach (var b in new[] { DocChipAll, DocChipAttn, DocChipPy, DocChipGit })
            b.Style = Application.Current.Resources[(string)b.Tag == _docFilter ? "ChipButtonActive" : "ChipButton"] as Style;
        foreach (var b in new[] { PkgChipAll, PkgChipMl, PkgChipSci, PkgChipTool })
            b.Style = Application.Current.Resources[(string)b.Tag == _pkgCategoryFilter ? "ChipButtonActive" : "ChipButton"] as Style;

        if (_autoCycleEnabled)
        {
            BtnAutoCycle.Style = Application.Current.Resources["BtnPrimary"] as Style;
            BtnAutoCycle.Content = "Auto-Cycle ON";
        }

        ConfigurePlots();
        MountInitialDeckImmediate(_activeDeckIndex);
        ApplyDeck4BottomTab();

        // Hydrate cached telemetry curves immediately before first tick (zero empty oscilloscope flash!)
        HydrateTelemetryFromViewState();

        _autoCycleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        _autoCycleTimer.Tick += (_, _) =>
        {
            if (_autoCycleEnabled && !_hoveringStage)
                _ = SwitchDeckAsync((_activeDeckIndex + 1) % 4, direction: +1);
        };
        if (_autoCycleEnabled) _autoCycleTimer.Start();

        _kaggleWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _kaggleWatchTimer.Tick += async (_, _) =>
        {
            try { await PollWatchedKaggleKernelAsync(); } catch { }
        };

        // Smart change-triggered Kaggle Radar (45s idle / 25s active; runs ONLY while Deck 03 visible & app active)
        _kaggleRadarTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        _kaggleRadarTimer.Tick += async (_, _) =>
        {
            try { await SmartPollKaggleRadarAsync(); } catch { }
        };

        _state.StateChanged += OnStateChanged;
        _state.AutoUpdater.TelemetrySampled += OnTelemetrySampled;
        _state.AutoUpdater.StatusChanged += OnUpdaterStatusChanged;
        _state.ViewState.KaggleLiveEntryReceived += OnKaggleLiveEntryReceived;
        _state.ViewState.KaggleLiveStreamStateChanged += OnKaggleLiveStreamStateChanged;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && KagglePeekCard.Visibility == Visibility.Visible)
                CloseKagglePeek();
        };

        Loaded += async (_, _) =>
        {
            _state.AutoUpdater.SetMeridianVisibility(true);
            SyncLiveToggleVisuals();
            SyncKaggleLockUi();
            RenderDoctor();

            // Only sample immediately if we have no recent sample (< 2.5s old)
            var existing = _state.ViewState.GetTelemetrySnapshot();
            if (existing.Count == 0 || (DateTime.Now - existing[^1].TimestampLocal).TotalSeconds > 2.5)
                await _state.AutoUpdater.SampleNowAsync();

            // Hydrate active secondary deck instantly from L1/L2 cache
            if (_activeDeckIndex == 1 && !_envsLoaded)
                await LoadPythonEnvsAsync(forceRescan: false);
            else if (_activeDeckIndex == 2)
            {
                RestorePersistedKaggleLogs();
                if (!_kaggleLoaded) await LoadKaggleRadarAsync(forceRefresh: false);
                _kaggleRadarTimer.Start();
            }
            else if (_activeDeckIndex == 3 && !_toolchainLoaded)
                await LoadToolchainAndVaultAsync(forceRefresh: false);
        };

        Unloaded += (_, _) =>
        {
            _state.AutoUpdater.SetMeridianVisibility(false);
            _state.StateChanged -= OnStateChanged;
            _state.AutoUpdater.TelemetrySampled -= OnTelemetrySampled;
            _state.AutoUpdater.StatusChanged -= OnUpdaterStatusChanged;
            _state.ViewState.KaggleLiveEntryReceived -= OnKaggleLiveEntryReceived;
            _state.ViewState.KaggleLiveStreamStateChanged -= OnKaggleLiveStreamStateChanged;
            _autoCycleTimer.Stop();
            _kaggleWatchTimer.Stop();
            _kaggleRadarTimer.Stop();
            DisposePeekCts();
            // ONLY cancel live stream on tab switch if NOT Locked! Locked streams stay alive permanently!
            if (!_state.ViewState.IsKaggleLocked)
                _state.ViewState.StopActiveKaggleStream();
        };
    }

    private void MountInitialDeckImmediate(int idx)
    {
        for (int i = 0; i < 4; i++)
            GetDeckElement(i).Visibility = i == idx ? Visibility.Visible : Visibility.Collapsed;
        CompassNeedleRotate.Angle = idx * 90.0;
        UpdateDeckChrome();
    }

    private void HydrateTelemetryFromViewState()
    {
        var snap = _state.ViewState.GetTelemetrySnapshot();
        if (snap.Count == 0) return;
        var latest = snap[^1];
        TxtHudRam.Text = $"RAM {latest.RamPercent:F1}%";
        TxtHudCommit.Text = $"CMT {latest.CommitPercent:F1}%";
        TxtHudCpu.Text = $"CPU {latest.CpuPercent:F1}%";
        TxtSampleCount.Text = $"{snap.Count} sample(s) · {latest.RamUsedGb:F1}/{latest.RamTotalGb:F1} GB RAM · {latest.TimestampLocal:HH:mm:ss}";
        UpdateMemoryPlot();
        UpdateGpuPlot(latest);
    }

    // ==================== 4-DECK ANIMATED CAROUSEL ====================

    private FrameworkElement GetDeckElement(int index) => index switch
    {
        1 => DeckPythonEnvs,
        2 => DeckKaggleBridge,
        3 => DeckToolchain,
        _ => DeckTelemetry
    };

    private async Task SwitchDeckAsync(int targetIndex, int direction)
    {
        targetIndex = ((targetIndex % 4) + 4) % 4;
        if (targetIndex == _activeDeckIndex) return;

        var outgoing = GetDeckElement(_activeDeckIndex);
        var incoming = GetDeckElement(targetIndex);
        _activeDeckIndex = targetIndex;
        _state.ViewState.MeridianActiveDeck = targetIndex;

        UpdateDeckChrome();
        MotionService.RotateTo(CompassNeedleRotate, targetIndex * 90.0);
        await MotionService.CarouselSlideAsync(outgoing, incoming, direction);

        // Lazy-load secondary decks cleanly via 2-tier cache (0ms hit when warm!)
        if (targetIndex == 2) _kaggleRadarTimer.Start();
        else _kaggleRadarTimer.Stop();

        if (targetIndex == 0)
            HydrateTelemetryFromViewState();
        else if (targetIndex == 1 && !_envsLoaded)
            await LoadPythonEnvsAsync(forceRescan: false);
        else if (targetIndex == 2 && !_kaggleLoaded)
            await LoadKaggleRadarAsync(forceRefresh: false);
        else if (targetIndex == 3 && !_toolchainLoaded)
            await LoadToolchainAndVaultAsync(forceRefresh: false);
    }

    private void UpdateDeckChrome()
    {
        TxtDeckIndex.Text = $"DECK 0{_activeDeckIndex + 1} / 04";
        TxtDeckTitle.Text = DeckMeta[_activeDeckIndex].Title;

        var tabs = new[] { TabDeck0, TabDeck1, TabDeck2, TabDeck3 };
        var pips = new[] { Pip0, Pip1, Pip2, Pip3 };
        for (int i = 0; i < 4; i++)
        {
            tabs[i].Style = Application.Current.Resources[i == _activeDeckIndex ? "ChipButtonActive" : "ChipButton"] as Style;
            pips[i].Background = i == _activeDeckIndex
                ? UiRes.Brush("Accent.MeridianForgeStripe")
                : UiRes.Brush("Border.Subtle");
        }
    }

    private async void DeckTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string s } && int.TryParse(s, out int idx))
            await SwitchDeckAsync(idx, idx >= _activeDeckIndex ? +1 : -1);
    }

    private async void Pip_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s } && int.TryParse(s, out int idx))
            await SwitchDeckAsync(idx, idx >= _activeDeckIndex ? +1 : -1);
    }

    private async void BtnPrevDeck_Click(object sender, RoutedEventArgs e)
        => await SwitchDeckAsync((_activeDeckIndex + 3) % 4, direction: -1);

    private async void BtnNextDeck_Click(object sender, RoutedEventArgs e)
        => await SwitchDeckAsync((_activeDeckIndex + 1) % 4, direction: +1);

    private void BtnAutoCycle_Click(object sender, RoutedEventArgs e)
    {
        _autoCycleEnabled = !_autoCycleEnabled;
        _state.ViewState.MeridianAutoCycle = _autoCycleEnabled;
        BtnAutoCycle.Style = Application.Current.Resources[_autoCycleEnabled ? "BtnPrimary" : "BtnGhost"] as Style;
        BtnAutoCycle.Content = _autoCycleEnabled ? "Auto-Cycle ON" : "Auto-Cycle";
        if (_autoCycleEnabled) _autoCycleTimer.Start();
        else _autoCycleTimer.Stop();
        _state.NotifyToast(_autoCycleEnabled
            ? "Carousel Auto-Cycle ON (12s · pauses on hover)"
            : "Carousel Auto-Cycle OFF", ToastKind.Info, 2000);
    }

    private void CarouselStage_MouseEnter(object sender, MouseEventArgs e) => _hoveringStage = true;
    private void CarouselStage_MouseLeave(object sender, MouseEventArgs e) => _hoveringStage = false;

    // ==================== DECK 01: SCOTTPLOT 5 OSCILLOSCOPE & DOCTOR ====================

    private void ConfigurePlots()
    {
        foreach (var plot in new[] { PlotMemCpu, PlotGpu })
        {
            plot.Plot.FigureBackground.Color = SpColor.FromHex("#121115");
            plot.Plot.DataBackground.Color = SpColor.FromHex("#0F0E11");
            plot.Plot.Axes.Color(SpColor.FromHex("#7D7871"));
            plot.Plot.Grid.MajorLineColor = SpColor.FromHex("#22202A");
            plot.Plot.Axes.Bottom.TickLabelStyle.IsVisible = false;
            plot.Plot.Axes.Right.IsVisible = false;
            plot.Plot.Axes.Top.IsVisible = false;
            plot.UserInputProcessor.IsEnabled = false;
        }

        PlotMemCpu.Plot.Axes.SetLimitsY(0, 100);
        PlotGpu.Plot.Axes.SetLimitsY(0, 100);
    }

    private void OnTelemetrySampled(TelemetrySample sample)
    {
        Dispatcher.InvokeAsync(() =>
        {
            var snap = _state.ViewState.GetTelemetrySnapshot();
            TxtHudRam.Text = $"RAM {sample.RamPercent:F1}%";
            TxtHudCommit.Text = $"CMT {sample.CommitPercent:F1}%";
            TxtHudCpu.Text = $"CPU {sample.CpuPercent:F1}%";
            TxtSampleCount.Text = $"{snap.Count} sample(s) · {sample.RamUsedGb:F1}/{sample.RamTotalGb:F1} GB RAM · {sample.TimestampLocal:HH:mm:ss}";

            if (_activeDeckIndex == 0)
            {
                UpdateMemoryPlot();
                UpdateGpuPlot(sample);
            }
        });
    }

    private void UpdateMemoryPlot()
    {
        var slice = _state.ViewState.GetTelemetrySnapshot().TakeLast(_windowSamples).ToList();
        if (slice.Count == 0) return;

        var plt = PlotMemCpu.Plot;
        plt.Clear();

        double[] xs = Enumerable.Range(0, slice.Count).Select(i => (double)i).ToArray();
        double[] ram = slice.Select(s => s.RamPercent).ToArray();
        double[] cmt = slice.Select(s => s.CommitPercent).ToArray();
        double[] cpu = slice.Select(s => s.CpuPercent).ToArray();

        // 75% Warning & 85% Critical reference lines
        var h75 = plt.Add.HorizontalLine(75);
        h75.Color = SpColor.FromHex("#DA9F4E").WithAlpha(115);
        h75.LineWidth = 1;
        h75.LinePattern = LinePattern.Dashed;

        var h85 = plt.Add.HorizontalLine(85);
        h85.Color = SpColor.FromHex("#CE646F").WithAlpha(115);
        h85.LineWidth = 1;
        h85.LinePattern = LinePattern.Dotted;

        var scCmt = plt.Add.Scatter(xs, cmt);
        scCmt.Color = SpColor.FromHex("#74A1C8");
        scCmt.LineWidth = 1.6f;
        scCmt.MarkerSize = 0;
        scCmt.FillY = true;
        scCmt.FillYColor = SpColor.FromHex("#74A1C8").WithAlpha(24);

        var scCpu = plt.Add.Scatter(xs, cpu);
        scCpu.Color = SpColor.FromHex("#D2865C");
        scCpu.LineWidth = 1.7f;
        scCpu.MarkerSize = 0;
        scCpu.FillY = true;
        scCpu.FillYColor = SpColor.FromHex("#D2865C").WithAlpha(22);

        var scRam = plt.Add.Scatter(xs, ram);
        scRam.Color = SpColor.FromHex("#59AFA7");
        scRam.LineWidth = 2.2f;
        scRam.MarkerSize = 0;
        scRam.FillY = true;
        scRam.FillYColor = SpColor.FromHex("#59AFA7").WithAlpha(44);

        _memCrosshair = plt.Add.Crosshair(0, 0);
        _memCrosshair.IsVisible = false;
        _memCrosshair.LineColor = SpColor.FromHex("#D2865C").WithAlpha(150);
        _memCrosshair.LineWidth = 1;
        _memCrosshair.LinePattern = LinePattern.Dotted;

        plt.Axes.SetLimitsX(0, Math.Max(10, slice.Count - 1));
        plt.Axes.SetLimitsY(0, 100);
        PlotMemCpu.Refresh();
    }

    private void UpdateGpuPlot(TelemetrySample latest)
    {
        if (!latest.GpuActive)
        {
            OverlayGpuIdle.Visibility = Visibility.Visible;
            var gpuInfo = _state.Health?.Gpu;
            bool hasDiscrete = gpuInfo?.Available == true || latest.GpuVramTotalMb > 0;
            int totalVram = latest.GpuVramTotalMb > 0 ? latest.GpuVramTotalMb : (gpuInfo?.MemoryTotalMb ?? 0);
            TxtGpuHeader.Text = hasDiscrete
                ? $"{(gpuInfo?.ShortName ?? "DISCRETE GPU").ToUpperInvariant()} · {(totalVram > 0 ? $"{totalVram / 1024.0:F0} GB VRAM" : "VRAM")} & THERMAL"
                : "GRAPHICS · INTEGRATED / CPU-ONLY";
            TxtGpuStandbyBadge.Text = hasDiscrete
                ? $"D3 OPTIMUS STANDBY  ·  0 / {(totalVram > 0 ? $"{totalVram} MiB" : "VRAM")}"
                : "INTEGRATED / NO DISCRETE NVIDIA GPU";
            TxtGpuMeta.Text = !hasDiscrete
                ? "Discrete GPU telemetry inactive on this hardware"
                : ChkGpuWake.IsChecked == true
                    ? "Optimus D3 Standby · 0 W draw (probe enabled)"
                    : "Optimus D3 Standby · probe off to preserve sleep";
            return;
        }

        OverlayGpuIdle.Visibility = Visibility.Collapsed;
        var activeName = _state.Health?.Gpu.ShortName ?? "GPU";
        TxtGpuHeader.Text = $"{activeName.ToUpperInvariant()} · {latest.GpuVramTotalMb} MiB VRAM & THERMAL";
        TxtGpuMeta.Text = $"Active CUDA · {latest.GpuVramUsedMb}/{latest.GpuVramTotalMb} MiB · {latest.GpuTempC}°C · {latest.GpuUtilPercent}% util";

        var slice = _state.ViewState.GetTelemetrySnapshot().TakeLast(_windowSamples).ToList();
        var plt = PlotGpu.Plot;
        plt.Clear();

        double[] xs = Enumerable.Range(0, slice.Count).Select(i => (double)i).ToArray();
        double[] vramPct = slice.Select(s => s.GpuVramTotalMb > 0 ? 100.0 * s.GpuVramUsedMb / s.GpuVramTotalMb : 0).ToArray();
        double[] temp = slice.Select(s => (double)s.GpuTempC).ToArray();

        var sVram = plt.Add.Scatter(xs, vramPct);
        sVram.Color = SpColor.FromHex("#74A1C8");
        sVram.LineWidth = 2f;
        sVram.MarkerSize = 0;
        sVram.FillY = true;
        sVram.FillYColor = SpColor.FromHex("#74A1C8").WithAlpha(40);

        var sTemp = plt.Add.Scatter(xs, temp);
        sTemp.Color = SpColor.FromHex("#D2865C");
        sTemp.LineWidth = 1.8f;
        sTemp.MarkerSize = 0;

        plt.Axes.SetLimitsX(0, Math.Max(10, slice.Count - 1));
        plt.Axes.SetLimitsY(0, 100);
        PlotGpu.Refresh();
    }

    private void PlotMemCpu_MouseMove(object sender, MouseEventArgs e)
    {
        long now = Environment.TickCount64;
        if (now - _lastCrosshairTickMs < 30) return;
        _lastCrosshairTickMs = now;

        var slice = _state.ViewState.GetTelemetrySnapshot().TakeLast(_windowSamples).ToList();
        if (slice.Count < 2 || _memCrosshair is null) return;

        var pos = e.GetPosition(PlotMemCpu);
        var dpi = VisualTreeHelper.GetDpi(PlotMemCpu);
        var coords = PlotMemCpu.Plot.GetCoordinates(new Pixel(pos.X * dpi.DpiScaleX, pos.Y * dpi.DpiScaleY));
        int idx = Math.Clamp((int)Math.Round(coords.X), 0, slice.Count - 1);
        var s = slice[idx];

        _memCrosshair.IsVisible = true;
        _memCrosshair.Position = new Coordinates(idx, s.RamPercent);
        TxtPlotHover.Foreground = UiRes.Brush("Accent.Forge");
        TxtPlotHover.Text = $"[{s.TimestampLocal:HH:mm:ss}]  RAM {s.RamPercent:F1}%  ·  Commit {s.CommitPercent:F1}%  ·  CPU {s.CpuPercent:F1}%";
        PlotMemCpu.Refresh();
    }

    private void PlotMemCpu_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_memCrosshair is not null)
        {
            _memCrosshair.IsVisible = false;
            PlotMemCpu.Refresh();
        }
        TxtPlotHover.Foreground = UiRes.Brush("Text.Muted");
        TxtPlotHover.Text = "Native Win32 GlobalMemoryStatusEx + GetSystemTimes · Warn 75% / Crit 85%";
    }

    private void BtnTimeWindow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string s } || !int.TryParse(s, out int n)) return;
        _windowSamples = n;
        _state.ViewState.MeridianWindowSamples = n;
        foreach (var b in new[] { BtnWin2m, BtnWin5m, BtnWin15m })
            b.Style = Application.Current.Resources[b == sender ? "ChipButtonActive" : "ChipButton"] as Style;
        UpdateMemoryPlot();
    }

    private void ChkGpuWake_Click(object sender, RoutedEventArgs e)
        => _state.AutoUpdater.SetAllowGpuWake(ChkGpuWake.IsChecked == true);

    private void OnStateChanged() => Dispatcher.Invoke(() =>
    {
        RenderDoctor();
        if (_toolchainLoaded) RenderBuildCaches();
    });
    private void OnUpdaterStatusChanged() => Dispatcher.Invoke(SyncLiveToggleVisuals);

    private void SyncLiveToggleVisuals()
    {
        bool live = _state.AutoUpdater.TelemetryLive && _state.AutoUpdater.Enabled;
        TxtLiveLabel.Text = live ? "LIVE · 3s" : "PAUSED";
        DotLive.Fill = live ? UiRes.Brush("Accent.Meridian") : UiRes.Brush("Text.Muted");
        UpdateHeaderCoords();
    }

    private void UpdateHeaderCoords()
    {
        var h = _state.Health;
        var machine = (h?.EffectiveMachineName ?? Environment.MachineName).ToUpperInvariant();
        var score = h is null ? "—" : $"{WorkstationState.ComputeHealthScore(h)}%";
        var watchTxt = _state.AutoUpdater.Enabled
            ? $"Watchers: {_state.AutoUpdater.ActiveWatcherCount} · {_state.AutoUpdater.LastAutoUpdateReason} ({_state.AutoUpdater.LastAutoUpdateLocal:HH:mm:ss})"
            : "Auto-Updater Paused";
        TxtHeaderCoord.Text = $"{machine}  ·  Health {score}  ·  {watchTxt}";
    }

    private void RenderDoctor()
    {
        UpdateHeaderCoords();
        SyncKaggleConnectorGate();
        var h = _state.Health;
        if (h is null) return;

        var score = WorkstationState.ComputeHealthScore(h);
        TxtHealthScore.Text = h.FailCount > 0 ? $"{score}% · {h.FailCount} FAIL" : h.WarnCount > 0 ? $"{score}% · {h.WarnCount} WARN" : $"{score}% HEALTHY";
        (BadgeHealthScore.Background, TxtHealthScore.Foreground) = h.FailCount > 0
            ? (UiRes.Brush("Semantic.DangerSoft"), UiRes.Brush("Semantic.Danger"))
            : h.WarnCount > 0
                ? (UiRes.Brush("Semantic.WarningSoft"), UiRes.Brush("Semantic.Warning"))
                : (UiRes.Brush("Semantic.SuccessSoft"), UiRes.Brush("Semantic.Success"));

        // Dynamic Storage Bars for EVERY detected fixed drive (supports 1, 2, 3, or N partitions seamlessly!)
        LstDriveBars.ItemsSource = h.Drives
            .Select((drv, idx) => new DriveBarVm(drv, idx))
            .ToList();

        IEnumerable<DoctorCheckResult> filtered = h.Checks;
        filtered = _docFilter switch
        {
            "ATTENTION" => filtered.Where(x => x.Severity != DoctorSeverity.Pass),
            "ALL" => filtered,
            _ => filtered.Where(x => x.Category.Equals(_docFilter, StringComparison.OrdinalIgnoreCase))
        };

        var rows = filtered.Select(chk => new DoctorRowVm(chk)).ToList();
        GridChecks.ItemsSource = rows;
        if (GridChecks.SelectedItem is null && rows.Count > 0)
            GridChecks.SelectedIndex = 0;
    }

    private void DocChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        _docFilter = tag;
        _state.ViewState.MeridianDocFilter = tag;
        foreach (var b in new[] { DocChipAll, DocChipAttn, DocChipPy, DocChipGit })
            b.Style = Application.Current.Resources[(string)b.Tag == tag ? "ChipButtonActive" : "ChipButton"] as Style;
        RenderDoctor();
    }

    private void GridChecks_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GridChecks.SelectedItem is not DoctorRowVm vm) return;
        TxtRemTitle.Text = $"{vm.Category} · {vm.Name}";
        TxtRemSummary.Text = vm.Summary;
        TxtRemDetails.Text = string.IsNullOrWhiteSpace(vm.Detail) ? "(no extra details)" : vm.Detail;
        TxtRemBadge.Text = vm.SeverityLabel;
        RemBadge.Background = vm.BadgeBg;
        TxtRemBadge.Foreground = vm.BadgeFg;

        BtnRemPrimary.Content = vm.Category switch
        {
            "Resources" => "Top RAM Processes",
            "Python" => "Inspect Python Envs",
            "Toolchain" => "Open Toolchain Matrix",
            "Git Hygiene" => "Open Repositories",
            _ => "Re-run Doctor"
        };
    }

    private async void BtnRemPrimary_Click(object sender, RoutedEventArgs e)
    {
        var label = BtnRemPrimary.Content?.ToString() ?? "";
        if (label.Contains("RAM", StringComparison.OrdinalIgnoreCase))
        {
            var top = await Task.Run(() => TelemetrySampler.GetTopRamProcesses(8));
            var sb = new StringBuilder();
            sb.AppendLine("Top Working-Set Consumers (Live Snapshot):");
            foreach (var p in top)
                sb.AppendLine($"  • {p.ProcessName,-22} {p.WorkingSetMb,6:F0} MB  ({p.InstanceCount} proc)");
            TxtRemDetails.Text = sb.ToString().TrimEnd();
            _state.NotifyToast("Captured top live RAM consumers", ToastKind.Info, 1800);
        }
        else if (label.Contains("Python", StringComparison.OrdinalIgnoreCase))
        {
            await SwitchDeckAsync(1, +1);
        }
        else if (label.Contains("Toolchain", StringComparison.OrdinalIgnoreCase))
        {
            await SwitchDeckAsync(3, +1);
        }
        else if (label.Contains("Repositories", StringComparison.OrdinalIgnoreCase))
        {
            _state.RequestNavigate("Repositories");
        }
        else
        {
            await _state.RefreshAllAsync();
        }
    }

    private async void BtnJumpEnvs_Click(object sender, RoutedEventArgs e)
        => await SwitchDeckAsync(1, +1);

    // ==================== DECK 02: PYTHON ENVIRONMENT MANAGER ====================

    private async Task LoadPythonEnvsAsync(bool forceRescan = false)
    {
        if (forceRescan)
        {
            _state.PythonEnvs.InvalidateCache();
            _state.Cache.InvalidatePrefix("meridian.pyenvs");
        }

        if (!forceRescan && _state.Cache.TryGet<List<PythonEnvInfo>>("meridian.pyenvs", out var cached, out var stale) &&
            cached is not null && cached.Count > 0)
        {
            _envs = cached;
            _envsLoaded = true;
            BindPythonEnvsUi();
            if (!stale) return;
        }

        TxtEnvScanMeta.Text = "Scanning Python environments (.dist-info/METADATA)…";
        _envs = await Task.Run(() => _state.PythonEnvs.DiscoverEnvironments(_state.Config.DevRoot, _state.Projects));
        _envsLoaded = true;
        _state.Cache.Set("meridian.pyenvs", _envs.ToList(), TimeSpan.FromMinutes(10), persistToDisk: false);
        BindPythonEnvsUi();
    }

    private void BindPythonEnvsUi()
    {
        var vms = _envs.Select(e => new EnvItemVm(e)).ToList();
        LstEnvs.ItemsSource = vms;
        if (vms.Count > 0)
        {
            var wantedId = _selectedEnv?.Id ?? _state.ViewState.MeridianSelectedEnvId;
            var prevIdx = string.IsNullOrEmpty(wantedId) ? 0 : Math.Max(0, vms.FindIndex(v => v.Model.Id == wantedId));
            LstEnvs.SelectedIndex = prevIdx;
        }
    }

    private void LstEnvs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstEnvs.SelectedItem is not EnvItemVm vm) return;
        _selectedEnv = vm.Model;
        _state.ViewState.MeridianSelectedEnvId = _selectedEnv.Id;
        TxtEnvHeader.Text = $"{_selectedEnv.DisplayName.ToUpperInvariant()}  ·  {_selectedEnv.PackageCount} PACKAGES";
        TxtEnvScanMeta.Text = $"Python {_selectedEnv.PythonVersion}  ·  {_selectedEnv.PythonExePath}  ·  parsed in {_selectedEnv.ScanMs:F1} ms";
        RenderPackageGrid();
    }

    private void RenderPackageGrid()
    {
        if (_selectedEnv is null) return;
        var q = (TxtPkgSearch.Text ?? "").Trim();
        IEnumerable<PythonPackageInfo> list = _selectedEnv.Packages;
        if (_pkgCategoryFilter != "ALL")
            list = list.Where(p => p.Category.Equals(_pkgCategoryFilter, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(q))
            list = list.Where(p => p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || p.Summary.Contains(q, StringComparison.OrdinalIgnoreCase));

        bool isGlobal = _selectedEnv.Kind == "Universal";
        var rows = list.Select(p =>
        {
            OutdatedPackageInfo? od = null;
            if (isGlobal)
                _state.OutdatedPythonPackages.TryGetValue(DependencyGraphService.NormalizePkgName(p.Name), out od);
            return new PackageRowVm(p, od);
        }).ToList();

        GridPackages.ItemsSource = rows;
        if (rows.Count > 0 && GridPackages.SelectedItem is null)
            GridPackages.SelectedIndex = 0;

        int outdatedCount = _state.OutdatedPythonPackages.Count;
        BtnCheckOutdatedPkgs.Content = outdatedCount > 0 ? $"↑ {outdatedCount} Outdated" : "↑ Outdated";
    }

    private void TxtPkgSearch_TextChanged(object sender, TextChangedEventArgs e) => RenderPackageGrid();

    private void PkgChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        _pkgCategoryFilter = tag;
        _state.ViewState.MeridianPkgFilter = tag;
        foreach (var b in new[] { PkgChipAll, PkgChipMl, PkgChipSci, PkgChipTool })
            b.Style = Application.Current.Resources[(string)b.Tag == tag ? "ChipButtonActive" : "ChipButton"] as Style;
        RenderPackageGrid();
    }

    private void GridPackages_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GridPackages.SelectedItem is not PackageRowVm row || _selectedEnv is null)
        {
            _selectedPkg = null;
            BtnUvUpgrade.IsEnabled = false;
            BtnUvUninstall.IsEnabled = false;
            return;
        }
        var pkg = row.Model;
        _selectedPkg = pkg;
        TxtPkgName.Text = pkg.Name;
        TxtPkgVer.Text = row.Outdated is not null ? $"{pkg.Version} → {row.Outdated.LatestVersion}" : pkg.Version;
        TxtPkgSummary.Text = string.IsNullOrWhiteSpace(pkg.Summary) ? "(no summary metadata)" : pkg.Summary;
        var boundTxt = _selectedEnv.BoundProjects.Count > 0
            ? $"Shared by {_selectedEnv.BoundProjects.Count} project(s): {string.Join(", ", _selectedEnv.BoundProjects)}"
            : $"Scope: {_selectedEnv.Kind} ({_selectedEnv.RootPath})";
        TxtPkgImpact.Text = boundTxt + (string.IsNullOrWhiteSpace(pkg.License) ? "" : $"\nLicense: {pkg.License}");
        TxtPkgDeps.Text = pkg.RequiresDist.Count > 0 ? string.Join("  ·  ", pkg.RequiresDist) : "(zero direct runtime dependencies)";
        BtnUvUpgrade.Content = row.Outdated is not null ? $"↑ Update to {row.Outdated.LatestVersion}" : "Upgrade (uv)";
        BtnUvUpgrade.IsEnabled = true;
        BtnUvUninstall.IsEnabled = true;
    }

    private async void BtnCreateScopedVenv_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new CreateScopedVenvWindow(_state, null) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true)
            await LoadPythonEnvsAsync(forceRescan: true);
    }

    private async void BtnCheckOutdatedPkgs_Click(object sender, RoutedEventArgs e)
    {
        BtnCheckOutdatedPkgs.IsEnabled = false;
        BtnCheckOutdatedPkgs.Content = "Checking…";
        try
        {
            var (ok, summary) = await _state.CheckOutdatedPythonPackagesAsync(force: true);
            RenderPackageGrid();
            _state.NotifyToast(summary, ok ? ToastKind.Success : ToastKind.Warning, 2800);
        }
        finally
        {
            BtnCheckOutdatedPkgs.IsEnabled = true;
            int n = _state.OutdatedPythonPackages.Count;
            BtnCheckOutdatedPkgs.Content = n > 0 ? $"↑ {n} Outdated" : "↑ Outdated";
        }
    }

    private async void BtnRescanEnvs_Click(object sender, RoutedEventArgs e) => await LoadPythonEnvsAsync(forceRescan: true);

    private async void TxtUvInstallSpec_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await RunUvInstallAsync();
    }

    private async void BtnUvInstall_Click(object sender, RoutedEventArgs e) => await RunUvInstallAsync();

    private async Task RunUvInstallAsync()
    {
        if (_selectedEnv is null) return;
        var spec = (TxtUvInstallSpec.Text ?? "").Trim();
        if (!PythonEnvService.IsSafePackageSpec(spec))
        {
            _state.NotifyToast("Enter a valid PEP 508 package specifier (e.g. polars>=1.0).", ToastKind.Warning, 2600);
            TxtUvInstallSpec.Focus();
            return;
        }

        var (_, res) = await _state.ExecuteCommandAsync("uv.install", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["package"] = spec,
            ["python"] = _selectedEnv.PythonExePath
        });
        if (res.Ok)
        {
            TxtUvInstallSpec.Text = "";
            await LoadPythonEnvsAsync(forceRescan: true);
        }
    }

    private async void BtnUvUpgrade_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedEnv is null || _selectedPkg is null) return;
        var (_, res) = await _state.ExecuteCommandAsync("uv.upgrade", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["package"] = _selectedPkg.Name,
            ["python"] = _selectedEnv.PythonExePath
        });
        if (res.Ok) await LoadPythonEnvsAsync(forceRescan: true);
    }

    private async void BtnUvUninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedEnv is null || _selectedPkg is null) return;
        var (_, res) = await _state.ExecuteCommandAsync("uv.uninstall", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["package"] = _selectedPkg.Name,
            ["python"] = _selectedEnv.PythonExePath
        });
        if (res.Ok) await LoadPythonEnvsAsync(forceRescan: true);
    }

    private async void BtnUvCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedEnv is null) return;
        await _state.ExecuteCommandAsync("uv.check", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["python"] = _selectedEnv.PythonExePath
        });
    }

    // ==================== DECK 03: KAGGLE LIVE BRIDGE (BATCHED + CHANGE-TRIGGERED RADAR) ====================

    private bool SyncKaggleConnectorGate()
    {
        var conn = _state.ConnectorRegistry.Inspect(ConnectorIds.Kaggle);
        if (conn.IsOperational)
        {
            KaggleConnectorGate.Visibility = Visibility.Collapsed;
            return true;
        }

        KaggleConnectorGate.Visibility = Visibility.Visible;
        BtnEnableKaggleConnector.Visibility = conn.UserEnabled ? Visibility.Collapsed : Visibility.Visible;
        TxtKaggleGateTitle.Text = conn.Status == ConnectorStatus.Disabled
            ? "Kaggle Live Bridge is disabled"
            : conn.Status == ConnectorStatus.NotInstalled
                ? "Kaggle CLI is not installed"
                : "Kaggle API credentials needed";
        TxtKaggleGateDesc.Text = $"{conn.StatusSummary}. {(conn.SetupHint ?? "")}".Trim();
        _kaggleRadarTimer.Stop();
        return false;
    }

    private async void BtnEnableKaggleConnector_Click(object sender, RoutedEventArgs e)
    {
        _state.SetConnectorEnabled(ConnectorIds.Kaggle, true);
        if (SyncKaggleConnectorGate())
        {
            _kaggleRadarTimer.Start();
            await LoadKaggleRadarAsync(forceRefresh: true);
        }
    }

    private void BtnKaggleDocs_Click(object sender, RoutedEventArgs e)
        => DevCtl.Infrastructure.AppLauncher.OpenUrl(ConnectorRegistryService.KaggleDocsUrl);

    private async void BtnRedetectKaggle_Click(object sender, RoutedEventArgs e)
    {
        _state.RefreshConnectors();
        if (SyncKaggleConnectorGate())
        {
            _kaggleRadarTimer.Start();
            await LoadKaggleRadarAsync(forceRefresh: true);
        }
        else
        {
            _state.NotifyToast("Kaggle CLI / API token (~/.kaggle/access_token or kaggle.json) still not detected.", ToastKind.Warning, 2600);
        }
    }

    private async Task LoadKaggleRadarAsync(bool forceRefresh = false)
    {
        if (!SyncKaggleConnectorGate()) return;
        if (forceRefresh) _state.Cache.InvalidatePrefix("meridian.kaggle");

        // Instant L1/L2 cache hydration (0ms return on tab switch!)
        if (!forceRefresh && _state.Cache.TryGet<List<KaggleKernelSummary>>("meridian.kaggle.kernels", out var cached, out var stale) &&
            cached is not null)
        {
            _kernels = cached;
            SeedKnownKernelStatuses(_kernels);
            _kaggleLoaded = true;
            BindKaggleRadarUi(fromCache: true);
            RestorePersistedKaggleLogs();
            UpdateKaggleRadarCadence();
            if (!stale) return;
        }

        if (_kaggleRadarBusy) return;
        _kaggleRadarBusy = true;
        try
        {
            // Phase 1: fast list (~2s) so notebooks render immediately without a blank panel!
            if (_kernels.Count == 0)
            {
                TxtKaggleRadarMeta.Text = "Listing Kaggle notebooks…";
                _kernels = await Task.Run(() => _state.Kaggle.ListMyKernelsAsync(limit: 15, probeTopStatuses: false));
                _kaggleLoaded = true;
                BindKaggleRadarUi(fromCache: false);
                if (string.IsNullOrEmpty(_activeKaggleSlug))
                {
                    TxtKagStatus.Text = "IDLE";
                    TxtKagActiveSlug.Text = "Select a Kaggle notebook";
                    KagStatusBadge.Background = UiRes.Brush("Surface.Sunken");
                    TxtKagStatus.Foreground = UiRes.Brush("Text.Muted");
                }
            }

            // Phase 2: batched parallel status probe for top 5 notebooks (single mlbridge invocation!)
            TxtKaggleRadarMeta.Text = "Probing live statuses for top 5 notebooks…";
            var enriched = await Task.Run(() => _state.Kaggle.ListMyKernelsAsync(limit: 15, probeTopStatuses: true, statusCount: 5));
            if (enriched.Count > 0)
                _kernels = enriched;
            SeedKnownKernelStatuses(_kernels);
            _kaggleLoaded = true;
            _state.Cache.Set("meridian.kaggle.kernels", _kernels.ToList(), TimeSpan.FromMinutes(3));
            BindKaggleRadarUi(fromCache: false);
            UpdateKaggleRadarCadence();

            if (!string.IsNullOrEmpty(_activeKaggleSlug))
                RestorePersistedKaggleLogs();

            TxtKaggleRadarMeta.Text = _kernels.Count > 0
                ? $"{_kernels.Count} notebook(s) · smart radar ({(int)_kaggleRadarTimer.Interval.TotalSeconds}s, logs on status change)"
                : "No Kaggle notebooks returned (verify `kaggle` CLI authentication).";
        }
        finally
        {
            _kaggleRadarBusy = false;
        }
    }

    private void SeedKnownKernelStatuses(IReadOnlyList<KaggleKernelSummary> list)
    {
        foreach (var k in list)
        {
            if (!string.IsNullOrWhiteSpace(k.Ref) && !string.IsNullOrWhiteSpace(k.Status))
                _lastKnownKernelStatuses[k.Ref] = k.Status.ToUpperInvariant();
        }
    }

    private void UpdateKaggleRadarCadence()
    {
        bool anyActive = _kernels.Any(k => k.Status is "RUNNING" or "QUEUED");
        _kaggleRadarTimer.Interval = TimeSpan.FromSeconds(anyActive ? 25 : 45);
    }

    private async Task SmartPollKaggleRadarAsync()
    {
        // Polite guard: only poll while Deck 03 is visible, Kaggle connector enabled, window focused, and idle!
        if (_activeDeckIndex != 2 || !IsLoaded || _kaggleRadarBusy || !_state.IsConnectorOperational(ConnectorIds.Kaggle)) return;
        var win = Application.Current?.MainWindow;
        if (win is null || !win.IsActive || win.WindowState == WindowState.Minimized) return;

        _kaggleRadarBusy = true;
        try
        {
            var fresh = await Task.Run(() => _state.Kaggle.ListMyKernelsAsync(limit: 12, probeTopStatuses: true, statusCount: 6));
            if (fresh.Count == 0) return;

            var transitions = new List<(KaggleKernelSummary Kernel, string OldStatus, string NewStatus)>();
            foreach (var k in fresh)
            {
                var nextSt = (k.Status ?? "UNKNOWN").ToUpperInvariant();
                if (_lastKnownKernelStatuses.TryGetValue(k.Ref, out var prevSt) &&
                    !string.Equals(prevSt, nextSt, StringComparison.OrdinalIgnoreCase) &&
                    nextSt != "UNKNOWN")
                {
                    transitions.Add((k, prevSt, nextSt));
                }
                if (nextSt != "UNKNOWN")
                    _lastKnownKernelStatuses[k.Ref] = nextSt;
            }

            _kernels = fresh;
            _state.Cache.Set("meridian.kaggle.kernels", _kernels.ToList(), TimeSpan.FromMinutes(3));
            UpdateKaggleRadarCadence();
            BindKaggleRadarUi(fromCache: false);
            TxtKaggleRadarMeta.Text = $"{_kernels.Count} notebook(s) · smart radar ({(int)_kaggleRadarTimer.Interval.TotalSeconds}s · {DateTime.Now:HH:mm:ss})";

            // ONLY hit the full logs API when a status transition actually occurred!
            foreach (var (k, oldSt, newSt) in transitions)
            {
                if (newSt == "COMPLETE")
                    NotifyKernelComplete(k.Ref);
                else if (newSt == "ERROR")
                    _state.NotifyToast($"Kaggle {k.Title}: {oldSt} → ERROR", ToastKind.Danger, 4200);
                else
                    _state.NotifyToast($"Kaggle {k.Title}: {oldSt} → {newSt}", ToastKind.Info, 2800);

                if (!string.IsNullOrEmpty(_activeKaggleSlug) &&
                    k.Ref.Equals(_activeKaggleSlug, StringComparison.OrdinalIgnoreCase))
                {
                    UpdateKaggleStatusPill(newSt);
                    if (!_state.ViewState.IsKaggleStreaming)
                        await SelectAndFetchKaggleKernelAsync(k.Ref, newSt);
                }
            }
        }
        finally
        {
            _kaggleRadarBusy = false;
        }
    }

    private void BindKaggleRadarUi(bool fromCache)
    {
        var prevSlug = _activeKaggleSlug;
        var vms = _kernels.Select(k => new KaggleKernelRowVm(k)).ToList();
        _suppressKaggleSelect = true;
        try
        {
            LstKaggleKernels.ItemsSource = vms;
            if (!string.IsNullOrEmpty(prevSlug))
            {
                var idx = vms.FindIndex(v => v.Model.Ref.Equals(prevSlug, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) LstKaggleKernels.SelectedIndex = idx;
                var match = vms.FirstOrDefault(v => v.Model.Ref.Equals(prevSlug, StringComparison.OrdinalIgnoreCase));
                if (match is not null) UpdateKaggleStatusPill(match.Model.Status);
            }
            else
            {
                LstKaggleKernels.SelectedIndex = -1;
            }
        }
        finally
        {
            _suppressKaggleSelect = false;
        }

        TxtKaggleRadarMeta.Text = vms.Count > 0
            ? (fromCache ? $"{vms.Count} Kaggle notebook(s) (cached · click ↻ to refresh)" : $"{vms.Count} Kaggle notebook(s) · probing live worker statuses…")
            : "No Kaggle notebooks returned (verify `kaggle` CLI authentication).";
    }

    private void RestorePersistedKaggleLogs()
    {
        var vs = _state.ViewState;
        if (vs.IsKaggleLocked && !string.IsNullOrWhiteSpace(vs.LockedKaggleSlug))
            _activeKaggleSlug = vs.LockedKaggleSlug;
        else if (!string.IsNullOrWhiteSpace(vs.MeridianActiveKaggleSlug))
            _activeKaggleSlug = vs.MeridianActiveKaggleSlug;

        SyncKaggleLockUi();
        if (string.IsNullOrWhiteSpace(_activeKaggleSlug)) return;

        TxtKagActiveSlug.Text = _activeKaggleSlug;
        TxtKagCmdPreview.Text = vs.IsKaggleStreaming
            ? $"$ kaggle kernels logs -f {_activeKaggleSlug}  (live streaming)"
            : $"$ kaggle kernels logs {_activeKaggleSlug}";
        UpdateKaggleStatusPill(vs.MeridianActiveKaggleStatus);

        BtnStreamLogs.Visibility = vs.IsKaggleStreaming ? Visibility.Collapsed : Visibility.Visible;
        BtnStopStream.Visibility = vs.IsKaggleStreaming ? Visibility.Visible : Visibility.Collapsed;

        bool hasLogs;
        lock (vs.Sync) hasLogs = vs.MeridianKaggleLogs.Count > 0;
        if (hasLogs)
            RenderKaggleLogText();
    }

    private void SyncKaggleLockUi()
    {
        bool locked = _state.ViewState.IsKaggleLocked;
        BtnLockKaggle.Content = locked ? "🔒 Locked" : "🔓 Lock";
        BtnLockKaggle.Style = Application.Current.Resources[locked ? "BtnPrimary" : "BtnGhost"] as Style;
        KagLockPill.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
        PrimaryKaggleCard.BorderBrush = locked ? UiRes.Brush("Accent.ForgeBorder") : UiRes.Brush("Accent.MeridianBorder");
    }

    private void BtnLockKaggle_Click(object sender, RoutedEventArgs e)
    {
        var vs = _state.ViewState;
        if (vs.IsKaggleLocked)
        {
            vs.IsKaggleLocked = false;
            vs.LockedKaggleSlug = null;
            SyncKaggleLockUi();
            CloseKagglePeek();
            _state.NotifyToast("Unlocked Kaggle console.", ToastKind.Info, 2000);
            return;
        }

        if (string.IsNullOrWhiteSpace(_activeKaggleSlug))
        {
            _state.NotifyToast("Select a Kaggle notebook first before locking.", ToastKind.Warning, 2400);
            return;
        }

        vs.IsKaggleLocked = true;
        vs.LockedKaggleSlug = _activeKaggleSlug;
        SyncKaggleLockUi();
        _state.NotifyToast($"Locked {_activeKaggleSlug} — live stream persists across tabs; other notebooks open in Peek.", ToastKind.Success, 3200);
    }

    private async void BtnRefreshKaggle_Click(object sender, RoutedEventArgs e) => await LoadKaggleRadarAsync(forceRefresh: true);

    private async void LstKaggleKernels_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressKaggleSelect) return;
        if (LstKaggleKernels.SelectedItem is not KaggleKernelRowVm vm) return;

        var vs = _state.ViewState;
        if (vs.IsKaggleLocked && !string.IsNullOrWhiteSpace(vs.LockedKaggleSlug))
        {
            // Clicking the locked notebook itself just closes Peek and focuses primary
            if (vm.Model.Ref.Equals(vs.LockedKaggleSlug, StringComparison.OrdinalIgnoreCase))
            {
                CloseKagglePeek();
                return;
            }
            // Clicking ANY OTHER notebook while Locked spawns the Secondary Static Peek Terminal!
            await OpenKagglePeekAsync(vm.Model.Ref, vm.Model.Status);
            return;
        }

        await SelectAndFetchKaggleKernelAsync(vm.Model.Ref, vm.Model.Status);
    }

    private async void TxtCustomSlug_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await InspectCustomSlugAsync();
    }

    private async void BtnInspectSlug_Click(object sender, RoutedEventArgs e) => await InspectCustomSlugAsync();

    private async Task InspectCustomSlugAsync()
    {
        var slug = (TxtCustomSlug.Text ?? "").Trim();
        if (!KaggleConnectorService.IsValidKernelSlug(slug))
        {
            _state.NotifyToast("Invalid Kaggle kernel slug (expected owner/kernel-name).", ToastKind.Warning, 2600);
            return;
        }
        if (_state.ViewState.IsKaggleLocked &&
            !string.Equals(_state.ViewState.LockedKaggleSlug, slug, StringComparison.OrdinalIgnoreCase))
        {
            await OpenKagglePeekAsync(slug, "UNKNOWN");
            return;
        }
        await SelectAndFetchKaggleKernelAsync(slug, "UNKNOWN");
    }

    private void DisposePeekCts()
    {
        var prev = Interlocked.Exchange(ref _kagglePeekCts, null);
        if (prev is null) return;
        try { prev.Cancel(); } catch { }
        try { prev.Dispose(); } catch { }
    }

    private async Task OpenKagglePeekAsync(string slug, string initialStatus)
    {
        DisposePeekCts();
        var cts = new CancellationTokenSource();
        _kagglePeekCts = cts;

        RowKagglePeekGap.Height = new GridLength(10);
        RowKagglePeek.Height = new GridLength(0.82, GridUnitType.Star);
        KagglePeekSplitter.Visibility = Visibility.Visible;
        KagglePeekCard.Visibility = Visibility.Visible;

        TxtPeekSlug.Text = slug;
        SetPeekStatusPill(initialStatus);
        TxtKagglePeekLogs.Text = $"Fetching static logs for {slug} (locked stream stays untouched above)…";

        var (status, detail) = await Task.Run(() => _state.Kaggle.GetKernelStatusAsync(slug, cts.Token));
        if (cts.IsCancellationRequested) return;
        SetPeekStatusPill(status);

        var lines = new List<string>();
        bool hideNoise = ChkHidePydevd.IsChecked == true;
        await Task.Run(() => _state.Kaggle.StreamKernelLogsAsync(slug, follow: false, entry =>
        {
            if (hideNoise && entry.IsNoise) return;
            lines.Add(entry.Formatted);
        }, cts.Token));

        if (cts.IsCancellationRequested) return;
        TxtKagglePeekLogs.Text = lines.Count > 0
            ? string.Join("\n", lines)
            : $"(No static logs returned for {slug}. Status: {status}" +
              (string.IsNullOrWhiteSpace(detail) ? ")" : $" · {detail})");
        KagglePeekScroll.ScrollToEnd();
    }

    private void SetPeekStatusPill(string status)
    {
        var st = (status ?? "UNKNOWN").ToUpperInvariant();
        TxtPeekStatus.Text = st == "RUNNING" ? "● RUNNING" : st == "COMPLETE" ? "✓ DONE" : st;
        (PeekStatusBadge.Background, TxtPeekStatus.Foreground) = st switch
        {
            "RUNNING" => (UiRes.Brush("Accent.MeridianSoft"), UiRes.Brush("Accent.Meridian")),
            "QUEUED" => (UiRes.Brush("Accent.VectorSoft"), UiRes.Brush("Accent.Vector")),
            "COMPLETE" => (UiRes.Brush("Semantic.SuccessSoft"), UiRes.Brush("Semantic.Success")),
            "ERROR" or "INVALID" => (UiRes.Brush("Semantic.DangerSoft"), UiRes.Brush("Semantic.Danger")),
            _ => (UiRes.Brush("Surface.Raised"), UiRes.Brush("Text.Muted"))
        };
    }

    private void CloseKagglePeek()
    {
        DisposePeekCts();
        KagglePeekCard.Visibility = Visibility.Collapsed;
        KagglePeekSplitter.Visibility = Visibility.Collapsed;
        RowKagglePeekGap.Height = new GridLength(0);
        RowKagglePeek.Height = new GridLength(0);

        // Restore list selection highlight back onto the Locked notebook
        var locked = _state.ViewState.LockedKaggleSlug;
        if (!string.IsNullOrEmpty(locked) && LstKaggleKernels.ItemsSource is List<KaggleKernelRowVm> vms)
        {
            _suppressKaggleSelect = true;
            try
            {
                var idx = vms.FindIndex(v => v.Model.Ref.Equals(locked, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) LstKaggleKernels.SelectedIndex = idx;
            }
            finally { _suppressKaggleSelect = false; }
        }
    }

    private void BtnCloseKagglePeek_Click(object sender, RoutedEventArgs e) => CloseKagglePeek();

    private void PrimaryKaggleCard_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Clicking back into the primary locked terminal seamlessly closes the static peek drawer!
        if (KagglePeekCard.Visibility == Visibility.Visible)
            CloseKagglePeek();
    }

    private async Task SelectAndFetchKaggleKernelAsync(string slug, string initialStatus)
    {
        var vs = _state.ViewState;
        vs.StopActiveKaggleStream();

        _activeKaggleSlug = slug;
        vs.MeridianActiveKaggleSlug = slug;
        TxtKagActiveSlug.Text = slug;
        TxtKagCmdPreview.Text = $"$ kaggle kernels logs {slug}";
        UpdateKaggleStatusPill(initialStatus);

        lock (vs.Sync) vs.MeridianKaggleLogs.Clear();
        _lastAppendedKaggleLine = null;
        TxtKaggleLogs.Text = "Checking live kernel status & fetching execution logs…";

        var cts = new CancellationTokenSource();
        vs.ActiveKaggleStreamCts = cts;

        var (status, detail) = await Task.Run(() => _state.Kaggle.GetKernelStatusAsync(slug, cts.Token));
        if (cts.IsCancellationRequested) return;
        UpdateKaggleStatusPill(status);

        // RUNNING or QUEUED notebooks ONLY emit real-time logs with `-f` (plain `kaggle kernels logs` returns empty while running)!
        if (status is "RUNNING" or "QUEUED")
        {
            await StartLiveKaggleStreamAsync(slug, status);
            return;
        }

        _watchingActiveKernel = false;
        _kaggleWatchTimer.Stop();

        await Task.Run(() => _state.Kaggle.StreamKernelLogsAsync(slug, follow: false, entry =>
        {
            lock (vs.Sync) vs.MeridianKaggleLogs.Add(entry);
        }, cts.Token));

        if (!cts.IsCancellationRequested)
        {
            bool empty;
            lock (vs.Sync) empty = vs.MeridianKaggleLogs.Count == 0;
            if (empty && !string.IsNullOrWhiteSpace(detail))
            {
                TxtKaggleLogs.Text = $"(No console log file returned by Kaggle for {slug}.)\nStatus: {status}\nDetail: {detail}\n\nTip: Click ▶ Stream (-f) to tail live output if a new version just started.";
            }
            else
            {
                RenderKaggleLogText();
            }
        }
    }

    private async void BtnStreamLogs_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_activeKaggleSlug))
        {
            _state.NotifyToast("Select a Kaggle notebook first.", ToastKind.Warning, 2000);
            return;
        }
        await StartLiveKaggleStreamAsync(_activeKaggleSlug, _state.ViewState.MeridianActiveKaggleStatus);
    }

    private async Task StartLiveKaggleStreamAsync(string slug, string currentStatus)
    {
        var vs = _state.ViewState;
        vs.StopActiveKaggleStream();

        var cts = new CancellationTokenSource();
        vs.ActiveKaggleStreamCts = cts;
        vs.MeridianActiveKaggleSlug = slug;
        vs.IsKaggleStreaming = true;
        _activeKaggleSlug = slug;

        lock (vs.Sync) vs.MeridianKaggleLogs.Clear();
        _lastAppendedKaggleLine = null;
        TxtKaggleLogs.Text = $"▶ Live streaming `kaggle kernels logs -f {slug}` (UTF-8, unbuffered)…\n";
        TxtKagCmdPreview.Text = $"$ kaggle kernels logs -f {slug}  (live streaming)";
        BtnStreamLogs.Visibility = Visibility.Collapsed;
        BtnStopStream.Visibility = Visibility.Visible;
        _watchingActiveKernel = true;
        _kaggleWatchTimer.Start();

        vs.RaiseKaggleLiveStreamState(slug, string.IsNullOrWhiteSpace(currentStatus) ? "RUNNING" : currentStatus, true);

        // Detach background stream onto ViewState so Locked sessions survive view navigation!
        _ = Task.Run(async () =>
        {
            try
            {
                var (_, msg) = await _state.Kaggle.StreamKernelLogsAsync(slug, follow: true, entry =>
                {
                    vs.RaiseKaggleLiveEntry(slug, entry);
                }, cts.Token).ConfigureAwait(false);

                if (!cts.IsCancellationRequested)
                {
                    var (finalStatus, _) = await _state.Kaggle.GetKernelStatusAsync(slug).ConfigureAwait(false);
                    vs.RaiseKaggleLiveStreamState(slug, finalStatus, false);
                    if (finalStatus == "COMPLETE")
                        _state.NotifyToast($"Kaggle kernel COMPLETE: {slug}", ToastKind.Success, 6000, "Pull Outputs ↓", () => _ = PullKaggleSlugAsync(slug));
                    else
                        _state.NotifyToast($"{slug}: {msg} ({finalStatus})", ToastKind.Info, 2600);
                }
                else
                {
                    vs.RaiseKaggleLiveStreamState(slug, vs.MeridianActiveKaggleStatus, false);
                }
            }
            catch
            {
                vs.RaiseKaggleLiveStreamState(slug, vs.MeridianActiveKaggleStatus, false);
            }
        });

        await Task.CompletedTask;
    }

    private void OnKaggleLiveEntryReceived(string slug, KaggleLogEntry entry)
    {
        if (!string.Equals(slug, _activeKaggleSlug, StringComparison.OrdinalIgnoreCase)) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (ChkHidePydevd.IsChecked == true && entry.IsNoise) return;
            var formatted = entry.Formatted;
            // Suppress exact consecutive duplicate lines emitted by kaggle CLI stderr/stdout echo
            if (formatted == _lastAppendedKaggleLine) return;
            _lastAppendedKaggleLine = formatted;

            TxtKaggleLogs.AppendText(formatted + "\n");
            if (formatted.Contains("OutOfMemoryError", StringComparison.OrdinalIgnoreCase) ||
                formatted.Contains("CUDA out of memory", StringComparison.OrdinalIgnoreCase) ||
                formatted.Contains("Traceback", StringComparison.OrdinalIgnoreCase))
            {
                TxtKagCmdPreview.Foreground = UiRes.Brush("Semantic.Danger");
                TxtKagCmdPreview.Text = $"⚠ Error detected: {formatted.Trim()}";
            }
            KaggleLogScroll.ScrollToEnd();
        });
    }

    private void OnKaggleLiveStreamStateChanged(string slug, string status, bool streaming)
    {
        if (!string.Equals(slug, _activeKaggleSlug, StringComparison.OrdinalIgnoreCase)) return;
        Dispatcher.InvokeAsync(() =>
        {
            UpdateKaggleStatusPill(status);
            BtnStreamLogs.Visibility = streaming ? Visibility.Collapsed : Visibility.Visible;
            BtnStopStream.Visibility = streaming ? Visibility.Visible : Visibility.Collapsed;
            if (!streaming)
            {
                _watchingActiveKernel = false;
                _kaggleWatchTimer.Stop();
            }
        });
    }

    private void BtnStopStream_Click(object sender, RoutedEventArgs e)
    {
        _state.ViewState.StopActiveKaggleStream();
        _watchingActiveKernel = false;
        _kaggleWatchTimer.Stop();
        BtnStreamLogs.Visibility = Visibility.Visible;
        BtnStopStream.Visibility = Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(_activeKaggleSlug))
            TxtKagCmdPreview.Text = $"$ kaggle kernels logs {_activeKaggleSlug}  (stopped)";
    }

    private async Task PollWatchedKaggleKernelAsync()
    {
        if (!_watchingActiveKernel || string.IsNullOrWhiteSpace(_activeKaggleSlug)) return;
        var slug = _activeKaggleSlug;
        var (status, _) = await Task.Run(() => _state.Kaggle.GetKernelStatusAsync(slug));
        UpdateKaggleStatusPill(status);
        if (status is "COMPLETE" or "ERROR" or "CANCEL_ACKNOWLEDGED")
        {
            _watchingActiveKernel = false;
            _kaggleWatchTimer.Stop();
            if (status == "COMPLETE")
                NotifyKernelComplete(slug);
            else
                _state.NotifyToast($"Kaggle kernel {slug} finished with status {status}.", ToastKind.Danger, 4000);
        }
    }

    private void NotifyKernelComplete(string slug)
    {
        _state.NotifyToast($"Kaggle kernel COMPLETE: {slug}", ToastKind.Success, 6000,
            "Pull Outputs ↓", () => _ = PullKaggleSlugAsync(slug));
    }

    private async void BtnPullKaggle_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_activeKaggleSlug))
        {
            _state.NotifyToast("Select a Kaggle notebook first.", ToastKind.Warning, 2000);
            return;
        }
        await PullKaggleSlugAsync(_activeKaggleSlug);
    }

    private async Task PullKaggleSlugAsync(string slug)
    {
        // Prefer active project or first MLBridge-configured project (e.g. RSNA)
        var target = _state.Projects.FirstOrDefault(p => !p.IsArchived && p.Governance.HasMlBridgeToml)
                     ?? _state.ActiveProject;
        if (target is null)
        {
            _state.NotifyToast("No repository with .mlbridge.toml found to pull outputs into.", ToastKind.Warning, 3000);
            return;
        }

        await _state.ExecuteCommandAsync("mlbridge.pull",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["slug"] = slug },
            targetProject: target);
    }

    private void ChkHidePydevd_Click(object sender, RoutedEventArgs e)
    {
        _state.ViewState.MeridianHidePydevd = ChkHidePydevd.IsChecked == true;
        RenderKaggleLogText();
    }

    private void RenderKaggleLogText()
    {
        bool hideNoise = ChkHidePydevd.IsChecked == true;
        List<KaggleLogEntry> snapshot;
        lock (_state.ViewState.Sync) snapshot = _state.ViewState.MeridianKaggleLogs.ToList();

        var visible = snapshot.Where(e => !hideNoise || !e.IsNoise).Select(e => e.Formatted).ToList();
        TxtKaggleLogs.Text = visible.Count > 0
            ? string.Join("\n", visible)
            : "(No execution logs returned for this kernel version yet.)";

        var errorLine = visible.FirstOrDefault(l =>
            l.Contains("OutOfMemoryError", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("CUDA out of memory", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("Traceback", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("RuntimeError", StringComparison.OrdinalIgnoreCase));
        if (errorLine is not null)
        {
            TxtKagCmdPreview.Foreground = UiRes.Brush("Semantic.Danger");
            TxtKagCmdPreview.Text = $"⚠ Error detected: {errorLine.Trim()}";
        }
        else
        {
            TxtKagCmdPreview.Foreground = UiRes.Brush("Text.Muted");
            if (!string.IsNullOrWhiteSpace(_activeKaggleSlug))
                TxtKagCmdPreview.Text = $"$ kaggle kernels logs {_activeKaggleSlug}";
        }

        KaggleLogScroll.ScrollToEnd();
    }

    private void UpdateKaggleStatusPill(string status)
    {
        var st = (status ?? "UNKNOWN").ToUpperInvariant();
        _state.ViewState.MeridianActiveKaggleStatus = st;
        TxtKagStatus.Text = st == "RUNNING" ? "● RUNNING" : st == "COMPLETE" ? "✓ COMPLETE" : st;
        (KagStatusBadge.Background, TxtKagStatus.Foreground) = st switch
        {
            "RUNNING" => (UiRes.Brush("Accent.MeridianSoft"), UiRes.Brush("Accent.Meridian")),
            "QUEUED" => (UiRes.Brush("Accent.VectorSoft"), UiRes.Brush("Accent.Vector")),
            "COMPLETE" => (UiRes.Brush("Semantic.SuccessSoft"), UiRes.Brush("Semantic.Success")),
            "ERROR" or "INVALID" => (UiRes.Brush("Semantic.DangerSoft"), UiRes.Brush("Semantic.Danger")),
            _ => (UiRes.Brush("Surface.Raised"), UiRes.Brush("Text.Muted"))
        };
    }

    // ==================== DECK 04: TOOLCHAIN, MASKED VAULT & BUILD-CACHE SWEEPER ====================

    private async Task LoadToolchainAndVaultAsync(bool forceRefresh = false)
    {
        if (forceRefresh) _state.Cache.InvalidatePrefix("meridian.toolchain");

        IReadOnlyList<ToolchainToolInfo> tools;
        if (!forceRefresh && _state.Cache.TryGet<List<ToolchainToolInfo>>("meridian.toolchain.tools", out var cachedTools, out var stale) &&
            cachedTools is not null)
        {
            tools = cachedTools;
            BindToolchainUi(tools);
            if (!stale)
            {
                _allEnvVars = await Task.Run(() => ToolchainInspectorService.InspectEnvironmentVault());
                RenderEnvVault();
                _pathEntries = await Task.Run(() => ToolchainInspectorService.InspectUserPath());
                _toolchainLoaded = true;
                RenderDeck4BottomPanel();
                if (_state.CacheReport is null) _ = _state.RefreshBuildCacheReportAsync(force: false);
                return;
            }
        }

        var toolsTask = Task.Run(() => _state.Toolchain.InspectToolchainAsync(forceRefresh));
        var envTask = Task.Run(() => ToolchainInspectorService.InspectEnvironmentVault());
        var pathTask = Task.Run(() => ToolchainInspectorService.InspectUserPath());

        await Task.WhenAll(toolsTask, envTask, pathTask);

        tools = toolsTask.Result;
        _state.Cache.Set("meridian.toolchain.tools", tools.ToList(), TimeSpan.FromMinutes(15));
        BindToolchainUi(tools);

        _allEnvVars = envTask.Result;
        RenderEnvVault();

        _pathEntries = pathTask.Result;
        _toolchainLoaded = true;
        RenderDeck4BottomPanel();

        if (forceRefresh || _state.CacheReport is null)
            await _state.RefreshBuildCacheReportAsync(force: forceRefresh);
        RenderBuildCaches();
    }

    private void BindToolchainUi(IReadOnlyList<ToolchainToolInfo> tools)
    {
        var okCount = tools.Count(t => t.Installed);
        TxtToolCount.Text = $"{okCount} / {tools.Count} Installed";
        LstToolchain.ItemsSource = tools.Select(t => new ToolRowVm(t)).ToList();
    }

    private void BtnDeck4SubTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        _deck4BottomTab = tag;
        ApplyDeck4BottomTab();
        RenderDeck4BottomPanel();
    }

    private void ApplyDeck4BottomTab()
    {
        bool isCache = _deck4BottomTab == "CACHE";
        BtnSubTabCache.Style = Application.Current.Resources[isCache ? "ChipButtonActive" : "ChipButton"] as Style;
        BtnSubTabPath.Style = Application.Current.Resources[!isCache ? "ChipButtonActive" : "ChipButton"] as Style;
        GridBuildCaches.Visibility = isCache ? Visibility.Visible : Visibility.Collapsed;
        GridPathEntries.Visibility = !isCache ? Visibility.Visible : Visibility.Collapsed;
        BtnRescanCache.Visibility = isCache ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderDeck4BottomPanel()
    {
        if (_deck4BottomTab == "CACHE")
        {
            RenderBuildCaches();
        }
        else
        {
            var dead = _pathEntries.Count(p => !p.Exists);
            TxtBottomRightSummary.Text = dead == 0 ? $"{_pathEntries.Count} entries · 0 dead" : $"{_pathEntries.Count} entries · {dead} DEAD";
            TxtBottomRightSummary.Foreground = dead == 0 ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Semantic.Warning");
            GridPathEntries.ItemsSource = _pathEntries.Select(p => new PathRowVm(p)).ToList();
        }
    }

    private void RenderBuildCaches()
    {
        var report = _state.CacheReport;
        if (report is null)
        {
            if (_deck4BottomTab == "CACHE")
            {
                TxtBottomRightSummary.Text = "Scanning caches…";
                TxtBottomRightSummary.Foreground = UiRes.Brush("Text.Muted");
            }
            return;
        }

        GridBuildCaches.ItemsSource = report.Projects.Select(p => new RepoCacheRowVm(p)).ToList();
        if (_deck4BottomTab == "CACHE")
        {
            TxtBottomRightSummary.Text = report.Projects.Count == 0
                ? "0 MB reclaimable · Clean"
                : $"{report.TotalLabel} across {report.Projects.Count} repo(s)";
            TxtBottomRightSummary.Foreground = report.TotalMb >= 100 ? UiRes.Brush("Accent.Forge") : UiRes.Brush("Semantic.Success");
        }
    }

    private async void BtnRescanCache_Click(object sender, RoutedEventArgs e)
    {
        TxtBottomRightSummary.Text = "Rescanning…";
        await _state.RefreshBuildCacheReportAsync(force: true);
        RenderBuildCaches();
        _state.NotifyToast("Build-cache footprint rescanned.", ToastKind.Info, 1800);
    }

    private async void BtnSweepRepoCache_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RepoCacheRowVm vm }) return;
        var proj = _state.FindProject(vm.Model.ProjectPath);
        if (proj is null) return;
        await _state.ExecuteCommandAsync("cache.clean-repo", targetProject: proj);
    }

    private void RenderEnvVault()
    {
        var q = (TxtEnvFilter.Text ?? "").Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? _allEnvVars
            : _allEnvVars.Where(e => e.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || e.Scope.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        GridEnvVault.ItemsSource = filtered.Select(e => new EnvVarRowVm(e)).ToList();
    }

    private void TxtEnvFilter_TextChanged(object sender, TextChangedEventArgs e) => RenderEnvVault();

    // ==================== GLOBAL RIBBON ACTIONS ====================

    private void BtnLiveToggle_Click(object sender, RoutedEventArgs e)
    {
        _state.AutoUpdater.SetTelemetryLive(!_state.AutoUpdater.TelemetryLive);
        SyncLiveToggleVisuals();
    }

    private async void BtnRefreshAll_Click(object sender, RoutedEventArgs e)
    {
        await _state.RefreshAllAsync();
        await _state.AutoUpdater.SampleNowAsync();
        if (_activeDeckIndex == 1) await LoadPythonEnvsAsync(forceRescan: true);
        else if (_activeDeckIndex == 2) await LoadKaggleRadarAsync(forceRefresh: true);
        else if (_activeDeckIndex == 3) await LoadToolchainAndVaultAsync(forceRefresh: true);
    }

    private void BtnCopyReport_Click(object sender, RoutedEventArgs e)
    {
        if (_state.Health is null) return;
        var h = _state.Health;
        var sb = new StringBuilder();
        sb.AppendLine($"DevCtl Meridian Observatory Report — {h.CapturedAtLocal:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"RAM: {h.RamUsedGb:F1}/{h.RamTotalGb:F1} GB ({h.RamUsedPercent:F1}%) | Commit: {h.CommitUsedPercent:F1}%");
        foreach (var d in h.Drives)
            sb.AppendLine($"Drive {d.DriveLetter}: {d.FreeGb:F1} GB free / {d.TotalGb:F1} GB ({d.UsedPercent:F1}% used)");
        sb.AppendLine();
        foreach (var c in h.Checks)
            sb.AppendLine($"[{c.Severity.ToString().ToUpperInvariant(),-4}] {c.Category} / {c.Name}: {c.Summary}");
        Clipboard.SetText(sb.ToString());
        _state.NotifyToast("Copied Meridian diagnostic report to clipboard.", ToastKind.Success, 2200);
    }

    // ==================== VIEW MODELS ====================

    public sealed class DriveBarVm
    {
        public string LabelText { get; }
        public string ValueText { get; }
        public GridLength UsedGridLength { get; }
        public GridLength FreeGridLength { get; }
        public WpfBrush ValueFg { get; }
        public WpfBrush BarFill { get; }

        public DriveBarVm(DriveHealth drive, int index)
        {
            LabelText = drive.DisplayLabel;
            ValueText = $"{drive.FreeGb:F1} GB free / {drive.TotalGb:F0} GB ({drive.UsedPercent:F0}%)";
            var used = Math.Clamp(drive.UsedPercent, 0.5, 100.0);
            UsedGridLength = new GridLength(used, GridUnitType.Star);
            FreeGridLength = new GridLength(Math.Max(0.01, 100.0 - used), GridUnitType.Star);

            var paletteIdx = index % 3;
            ValueFg = paletteIdx switch
            {
                0 => UiRes.Brush("Accent.Forge"),
                1 => UiRes.Brush("Accent.Vector"),
                _ => UiRes.Brush("Accent.Meridian")
            };
            BarFill = paletteIdx switch
            {
                0 => UiRes.Brush("Accent.ForgeStripe"),
                1 => UiRes.Brush("Accent.VectorStripe"),
                _ => UiRes.Brush("Accent.MeridianStripe")
            };
        }
    }

    public sealed class PackageRowVm
    {
        public PythonPackageInfo Model { get; }
        public OutdatedPackageInfo? Outdated { get; }
        public string Name => Model.Name;
        public string Version => Model.Version;
        public string Category => Model.Category;
        public string Summary => Model.Summary;
        public string UpdateBadge => Outdated is not null ? $"↑ {Outdated.LatestVersion}" : "";
        public PackageRowVm(PythonPackageInfo model, OutdatedPackageInfo? outdated)
        {
            Model = model;
            Outdated = outdated;
        }
    }

    public sealed class EnvItemVm
    {
        public PythonEnvInfo Model { get; }
        public string DisplayName => Model.DisplayName;
        public string PythonVersion => $"Py {Model.PythonVersion}";
        public string ShortPath => Model.RootPath;
        public string StatsLine => Model.BoundProjects.Count > 0
            ? $"{Model.PackageCount} pkgs · {Model.BoundProjects.Count} bound repo(s)"
            : $"{Model.PackageCount} pkgs · {Model.Kind}";
        public WpfBrush BorderBrush => Model.Kind == "Universal" ? UiRes.Brush("Accent.MeridianBorder") : UiRes.Brush("Border.Subtle");
        public EnvItemVm(PythonEnvInfo m) => Model = m;
    }

    public sealed class KaggleKernelRowVm
    {
        public KaggleKernelSummary Model { get; }
        public string Title => Model.Title;
        public string MetaLine => $"{Model.Ref} · {(Model.LastRunTime.Length >= 16 ? Model.LastRunTime[..16].Replace("T", " ") : Model.LastRunTime)}";
        public string StatusLabel => Model.Status switch
        {
            "RUNNING" => "● RUNNING",
            "QUEUED" => "◷ QUEUED",
            "COMPLETE" => "✓ DONE",
            "ERROR" => "✕ ERR",
            _ => "READY"
        };
        public WpfBrush StatusBg => Model.Status switch
        {
            "RUNNING" => UiRes.Brush("Accent.MeridianSoft"),
            "QUEUED" => UiRes.Brush("Accent.VectorSoft"),
            "COMPLETE" => UiRes.Brush("Semantic.SuccessSoft"),
            "ERROR" => UiRes.Brush("Semantic.DangerSoft"),
            _ => UiRes.Brush("Surface.Raised")
        };
        public WpfBrush StatusFg => Model.Status switch
        {
            "RUNNING" => UiRes.Brush("Accent.Meridian"),
            "QUEUED" => UiRes.Brush("Accent.Vector"),
            "COMPLETE" => UiRes.Brush("Semantic.Success"),
            "ERROR" => UiRes.Brush("Semantic.Danger"),
            _ => UiRes.Brush("Text.Muted")
        };
        public KaggleKernelRowVm(KaggleKernelSummary m) => Model = m;
    }

    public sealed class ToolRowVm
    {
        public ToolchainToolInfo Model { get; }
        public string Name => Model.Name;
        public string Role => Model.Role;
        public string Version => Model.Version;
        public string ResolvedPath => string.IsNullOrEmpty(Model.ResolvedPath) ? "Not found on PATH" : Model.ResolvedPath;
        public string StatusLabel => Model.Installed ? "OK" : "MISS";
        public WpfBrush BadgeBg => Model.Installed ? UiRes.Brush("Semantic.SuccessSoft") : UiRes.Brush("Semantic.DangerSoft");
        public WpfBrush BadgeFg => Model.Installed ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Semantic.Danger");
        public ToolRowVm(ToolchainToolInfo m) => Model = m;
    }

    public sealed class EnvVarRowVm
    {
        public MaskedEnvVarEntry Model { get; }
        public string Name => Model.Name;
        public string ValueRedacted => Model.ValueRedacted;
        public string Scope => Model.Scope;
        public WpfBrush NameFg => Model.IsSensitive ? UiRes.Brush("Semantic.Warning") : UiRes.Brush("Text.Primary");
        public EnvVarRowVm(MaskedEnvVarEntry m) => Model = m;
    }

    public sealed class PathRowVm
    {
        public PathEntryStatus Model { get; }
        public string DirectoryPath => Model.DirectoryPath;
        public string StateLabel => Model.Exists ? "OK" : "DEAD";
        public WpfBrush StateFg => Model.Exists ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Semantic.Danger");
        public PathRowVm(PathEntryStatus m) => Model = m;
    }

    public sealed class RepoCacheRowVm
    {
        public RepoCacheFootprint Model { get; }
        public string ProjectName => Model.ProjectName;
        public string SizeLabel => Model.SizeLabel;
        public string FoldersSummary => string.Join(", ", Model.Directories.Select(d => d.CacheType).Distinct(StringComparer.OrdinalIgnoreCase)) + $" ({Model.DirectoryCount})";
        public RepoCacheRowVm(RepoCacheFootprint m) => Model = m;
    }
}
