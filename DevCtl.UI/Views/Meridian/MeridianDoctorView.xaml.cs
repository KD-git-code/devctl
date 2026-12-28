using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DevCtl.Core.Models;
using DevCtl.Infrastructure.Integrations;
using DevCtl.Infrastructure.Meridian;
using DevCtl.UI.Controls;
using DevCtl.UI.Motion;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;
using ScottPlot;
using SpColor = ScottPlot.Color;
using WpfBrush = System.Windows.Media.Brush;

namespace DevCtl.UI.Views.Meridian;

public partial class MeridianDoctorView : UserControl
{
    private readonly WorkstationState _state;
    private readonly List<TelemetrySample> _samples = new();
    private readonly List<KaggleLogEntry> _kaggleEntries = new();
    private readonly DispatcherTimer _autoCycleTimer;
    private readonly DispatcherTimer _kaggleWatchTimer;

    private int _activeDeckIndex;
    private int _windowSamples = 40; // Default 2m @ 3s
    private bool _autoCycleEnabled;
    private bool _hoveringStage;
    private string _docFilter = "ALL";
    private string _pkgCategoryFilter = "ALL";

    private IReadOnlyList<PythonEnvInfo> _envs = Array.Empty<PythonEnvInfo>();
    private PythonEnvInfo? _selectedEnv;
    private PythonPackageInfo? _selectedPkg;

    private IReadOnlyList<KaggleKernelSummary> _kernels = Array.Empty<KaggleKernelSummary>();
    private string? _activeKaggleSlug;
    private CancellationTokenSource? _kaggleStreamCts;
    private bool _watchingActiveKernel;

    private IReadOnlyList<MaskedEnvVarEntry> _allEnvVars = Array.Empty<MaskedEnvVarEntry>();
    private bool _envsLoaded;
    private bool _kaggleLoaded;
    private bool _toolchainLoaded;

    private ScottPlot.Plottables.Crosshair? _memCrosshair;

    private static readonly (string Title, string Short)[] DeckMeta =
    {
        ("Systems Observatory", "Telemetry & Doctor"),
        ("Python Environment Manager", "Python Envs"),
        ("Kaggle Live Bridge", "Kaggle Live"),
        ("Toolchain & Masked Vault", "Toolchain")
    };

    public MeridianDoctorView(WorkstationState state, int initialDeckIndex = 0)
    {
        _state = state;
        InitializeComponent();

        ConfigurePlots();

        _autoCycleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        _autoCycleTimer.Tick += (_, _) =>
        {
            if (_autoCycleEnabled && !_hoveringStage)
                _ = SwitchDeckAsync((_activeDeckIndex + 1) % 4, direction: +1);
        };

        _kaggleWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _kaggleWatchTimer.Tick += async (_, _) => await PollWatchedKaggleKernelAsync();

        _state.StateChanged += OnStateChanged;
        _state.AutoUpdater.TelemetrySampled += OnTelemetrySampled;
        _state.AutoUpdater.StatusChanged += OnUpdaterStatusChanged;

        Loaded += async (_, _) =>
        {
            _state.AutoUpdater.SetMeridianVisibility(true);
            SyncLiveToggleVisuals();
            RenderDoctor();
            await _state.AutoUpdater.SampleNowAsync();
            if (initialDeckIndex is >= 1 and <= 3)
                await SwitchDeckAsync(initialDeckIndex, direction: +1);
        };

        Unloaded += (_, _) =>
        {
            _state.AutoUpdater.SetMeridianVisibility(false);
            _state.StateChanged -= OnStateChanged;
            _state.AutoUpdater.TelemetrySampled -= OnTelemetrySampled;
            _state.AutoUpdater.StatusChanged -= OnUpdaterStatusChanged;
            _autoCycleTimer.Stop();
            _kaggleWatchTimer.Stop();
            _kaggleStreamCts?.Cancel();
        };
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

        UpdateDeckChrome();
        MotionService.RotateTo(CompassNeedleRotate, targetIndex * 90.0);
        await MotionService.CarouselSlideAsync(outgoing, incoming, direction);

        // Lazy-load secondary decks cleanly off the UI thread on first visit
        if (targetIndex == 1 && !_envsLoaded)
            await LoadPythonEnvsAsync();
        else if (targetIndex == 2 && !_kaggleLoaded)
            await LoadKaggleRadarAsync();
        else if (targetIndex == 3 && !_toolchainLoaded)
            await LoadToolchainAndVaultAsync();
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
            _samples.Add(sample);
            if (_samples.Count > 360) _samples.RemoveAt(0);

            TxtHudRam.Text = $"RAM {sample.RamPercent:F1}%";
            TxtHudCommit.Text = $"CMT {sample.CommitPercent:F1}%";
            TxtHudCpu.Text = $"CPU {sample.CpuPercent:F1}%";
            TxtSampleCount.Text = $"{_samples.Count} sample(s) · {sample.RamUsedGb:F1}/{sample.RamTotalGb:F1} GB RAM · {sample.TimestampLocal:HH:mm:ss}";

            UpdateMemoryPlot();
            UpdateGpuPlot(sample);
        });
    }

    private void UpdateMemoryPlot()
    {
        var slice = _samples.TakeLast(_windowSamples).ToList();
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
            TxtGpuMeta.Text = ChkGpuWake.IsChecked == true
                ? "Optimus D3 Standby · 0 W draw (probe enabled)"
                : "Optimus D3 Standby · probe off to preserve sleep";
            return;
        }

        OverlayGpuIdle.Visibility = Visibility.Collapsed;
        TxtGpuMeta.Text = $"Active CUDA · {latest.GpuVramUsedMb}/{latest.GpuVramTotalMb} MiB · {latest.GpuTempC}°C · {latest.GpuUtilPercent}% util";

        var slice = _samples.TakeLast(_windowSamples).ToList();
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
        var slice = _samples.TakeLast(_windowSamples).ToList();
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
        foreach (var b in new[] { BtnWin2m, BtnWin5m, BtnWin15m })
            b.Style = Application.Current.Resources[b == sender ? "ChipButtonActive" : "ChipButton"] as Style;
        UpdateMemoryPlot();
    }

    private void ChkGpuWake_Click(object sender, RoutedEventArgs e)
        => _state.AutoUpdater.SetAllowGpuWake(ChkGpuWake.IsChecked == true);

    private void OnStateChanged() => Dispatcher.Invoke(RenderDoctor);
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
        var score = h is null ? "—" : $"{WorkstationState.ComputeHealthScore(h)}%";
        var watchTxt = _state.AutoUpdater.Enabled
            ? $"Watchers: {_state.AutoUpdater.ActiveWatcherCount} · {_state.AutoUpdater.LastAutoUpdateReason} ({_state.AutoUpdater.LastAutoUpdateLocal:HH:mm:ss})"
            : "Auto-Updater Paused";
        TxtHeaderCoord.Text = $"VICTUS-NODE-01  ·  Health {score}  ·  {watchTxt}";
    }

    private void RenderDoctor()
    {
        UpdateHeaderCoords();
        var h = _state.Health;
        if (h is null) return;

        var score = WorkstationState.ComputeHealthScore(h);
        TxtHealthScore.Text = h.FailCount > 0 ? $"{score}% · {h.FailCount} FAIL" : h.WarnCount > 0 ? $"{score}% · {h.WarnCount} WARN" : $"{score}% HEALTHY";
        (BadgeHealthScore.Background, TxtHealthScore.Foreground) = h.FailCount > 0
            ? (UiRes.Brush("Semantic.DangerSoft"), UiRes.Brush("Semantic.Danger"))
            : h.WarnCount > 0
                ? (UiRes.Brush("Semantic.WarningSoft"), UiRes.Brush("Semantic.Warning"))
                : (UiRes.Brush("Semantic.SuccessSoft"), UiRes.Brush("Semantic.Success"));

        // Storage bars
        var c = h.Drives.FirstOrDefault(d => d.DriveLetter.StartsWith("C", StringComparison.OrdinalIgnoreCase));
        if (c is not null)
        {
            TxtDriveCVal.Text = $"{c.FreeGb:F1} GB free / {c.TotalGb:F0} GB ({c.UsedPercent:F0}%)";
            BarDriveC.Width = Math.Clamp(c.UsedPercent / 100.0 * 320.0, 6, 320);
        }
        var d = h.Drives.FirstOrDefault(x => x.DriveLetter.StartsWith("D", StringComparison.OrdinalIgnoreCase));
        if (d is not null)
        {
            TxtDriveDVal.Text = $"{d.FreeGb:F1} GB free / {d.TotalGb:F0} GB ({d.UsedPercent:F0}%)";
            BarDriveD.Width = Math.Clamp(d.UsedPercent / 100.0 * 320.0, 6, 320);
        }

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
        if (forceRescan) _state.PythonEnvs.InvalidateCache();
        TxtEnvScanMeta.Text = "Scanning Python environments (.dist-info/METADATA)…";
        _envs = await Task.Run(() => _state.PythonEnvs.DiscoverEnvironments(_state.Config.DevRoot, _state.Projects));
        _envsLoaded = true;

        var vms = _envs.Select(e => new EnvItemVm(e)).ToList();
        LstEnvs.ItemsSource = vms;
        if (vms.Count > 0)
        {
            var prevIdx = _selectedEnv is null ? 0 : Math.Max(0, vms.FindIndex(v => v.Model.Id == _selectedEnv.Id));
            LstEnvs.SelectedIndex = prevIdx;
        }
    }

    private void LstEnvs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstEnvs.SelectedItem is not EnvItemVm vm) return;
        _selectedEnv = vm.Model;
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

        var rows = list.ToList();
        GridPackages.ItemsSource = rows;
        if (rows.Count > 0 && GridPackages.SelectedItem is null)
            GridPackages.SelectedIndex = 0;
    }

    private void TxtPkgSearch_TextChanged(object sender, TextChangedEventArgs e) => RenderPackageGrid();

    private void PkgChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        _pkgCategoryFilter = tag;
        foreach (var b in new[] { PkgChipAll, PkgChipMl, PkgChipSci, PkgChipTool })
            b.Style = Application.Current.Resources[(string)b.Tag == tag ? "ChipButtonActive" : "ChipButton"] as Style;
        RenderPackageGrid();
    }

    private void GridPackages_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GridPackages.SelectedItem is not PythonPackageInfo pkg || _selectedEnv is null)
        {
            _selectedPkg = null;
            BtnUvUpgrade.IsEnabled = false;
            BtnUvUninstall.IsEnabled = false;
            return;
        }
        _selectedPkg = pkg;
        TxtPkgName.Text = pkg.Name;
        TxtPkgVer.Text = pkg.Version;
        TxtPkgSummary.Text = string.IsNullOrWhiteSpace(pkg.Summary) ? "(no summary metadata)" : pkg.Summary;
        var boundTxt = _selectedEnv.BoundProjects.Count > 0
            ? $"Shared by {_selectedEnv.BoundProjects.Count} project(s): {string.Join(", ", _selectedEnv.BoundProjects)}"
            : $"Scope: {_selectedEnv.Kind} ({_selectedEnv.RootPath})";
        TxtPkgImpact.Text = boundTxt + (string.IsNullOrWhiteSpace(pkg.License) ? "" : $"\nLicense: {pkg.License}");
        TxtPkgDeps.Text = pkg.RequiresDist.Count > 0 ? string.Join("  ·  ", pkg.RequiresDist) : "(zero direct runtime dependencies)";
        BtnUvUpgrade.IsEnabled = true;
        BtnUvUninstall.IsEnabled = true;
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

    // ==================== DECK 03: KAGGLE LIVE BRIDGE ====================

    private async Task LoadKaggleRadarAsync()
    {
        TxtKaggleRadarMeta.Text = "Querying `kaggle kernels list --mine --format json`…";
        // Phase 1: fast list (~1.5s) so notebooks render immediately
        _kernels = await Task.Run(() => _state.Kaggle.ListMyKernelsAsync(limit: 15, probeTopStatuses: false));
        _kaggleLoaded = true;

        var vms = _kernels.Select(k => new KaggleKernelRowVm(k)).ToList();
        LstKaggleKernels.ItemsSource = vms;
        TxtKaggleRadarMeta.Text = vms.Count > 0
            ? $"{vms.Count} Kaggle notebook(s) · probing live worker statuses…"
            : "No Kaggle notebooks returned (verify `kaggle` CLI authentication).";

        if (vms.Count > 0 && LstKaggleKernels.SelectedItem is null)
            LstKaggleKernels.SelectedIndex = 0;

        // Phase 2: enrich top 4 statuses in background without blocking initial UI render
        if (_kernels.Count > 0)
        {
            var probeCount = Math.Min(4, _kernels.Count);
            var mutable = _kernels.ToList();
            var tasks = Enumerable.Range(0, probeCount).Select(async idx =>
            {
                var (st, detail) = await Task.Run(() => _state.Kaggle.GetKernelStatusAsync(mutable[idx].Ref));
                return (idx, st, detail);
            });
            foreach (var (idx, st, detail) in await Task.WhenAll(tasks))
                mutable[idx] = mutable[idx] with { Status = st, StatusDetail = detail };

            _kernels = mutable;
            var prevSlug = _activeKaggleSlug;
            var enriched = _kernels.Select(k => new KaggleKernelRowVm(k)).ToList();
            LstKaggleKernels.ItemsSource = enriched;
            TxtKaggleRadarMeta.Text = $"{enriched.Count} Kaggle notebook(s) discovered · click any row to inspect or stream live (-f)";
            if (!string.IsNullOrEmpty(prevSlug))
            {
                var match = enriched.FirstOrDefault(v => v.Model.Ref.Equals(prevSlug, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                    UpdateKaggleStatusPill(match.Model.Status);
            }
        }
    }

    private async void BtnRefreshKaggle_Click(object sender, RoutedEventArgs e) => await LoadKaggleRadarAsync();

    private async void LstKaggleKernels_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstKaggleKernels.SelectedItem is not KaggleKernelRowVm vm) return;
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
        await SelectAndFetchKaggleKernelAsync(slug, "UNKNOWN");
    }

    private async Task SelectAndFetchKaggleKernelAsync(string slug, string initialStatus)
    {
        _kaggleStreamCts?.Cancel();
        _activeKaggleSlug = slug;
        TxtKagActiveSlug.Text = slug;
        TxtKagCmdPreview.Text = $"$ kaggle kernels logs {slug}";
        UpdateKaggleStatusPill(initialStatus);

        _kaggleEntries.Clear();
        TxtKaggleLogs.Text = "Fetching latest status & execution logs from Kaggle…";

        var cts = new CancellationTokenSource();
        _kaggleStreamCts = cts;

        var (status, _) = await Task.Run(() => _state.Kaggle.GetKernelStatusAsync(slug, cts.Token));
        if (cts.IsCancellationRequested) return;
        UpdateKaggleStatusPill(status);

        if (status is "RUNNING" or "QUEUED")
        {
            _watchingActiveKernel = true;
            _kaggleWatchTimer.Start();
        }
        else
        {
            _watchingActiveKernel = false;
            _kaggleWatchTimer.Stop();
        }

        await Task.Run(() => _state.Kaggle.StreamKernelLogsAsync(slug, follow: false, entry =>
        {
            lock (_kaggleEntries) _kaggleEntries.Add(entry);
        }, cts.Token));

        if (!cts.IsCancellationRequested)
            RenderKaggleLogText();
    }

    private async void BtnStreamLogs_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_activeKaggleSlug))
        {
            _state.NotifyToast("Select a Kaggle notebook first.", ToastKind.Warning, 2000);
            return;
        }

        _kaggleStreamCts?.Cancel();
        var cts = new CancellationTokenSource();
        _kaggleStreamCts = cts;

        var slug = _activeKaggleSlug;
        _kaggleEntries.Clear();
        TxtKaggleLogs.Text = $"Streaming live logs via `kaggle kernels logs -f {slug}`…\n";
        TxtKagCmdPreview.Text = $"$ kaggle kernels logs -f {slug}";
        BtnStreamLogs.Visibility = Visibility.Collapsed;
        BtnStopStream.Visibility = Visibility.Visible;
        _watchingActiveKernel = true;
        _kaggleWatchTimer.Start();

        var (_, msg) = await Task.Run(() => _state.Kaggle.StreamKernelLogsAsync(slug, follow: true, entry =>
        {
            lock (_kaggleEntries) _kaggleEntries.Add(entry);
            if (!(ChkHidePydevd.IsChecked == true && entry.IsNoise))
            {
                Dispatcher.InvokeAsync(() =>
                {
                    TxtKaggleLogs.AppendText(entry.Formatted + "\n");
                    KaggleLogScroll.ScrollToEnd();
                });
            }
        }, cts.Token));

        BtnStreamLogs.Visibility = Visibility.Visible;
        BtnStopStream.Visibility = Visibility.Collapsed;
        _watchingActiveKernel = false;
        _kaggleWatchTimer.Stop();

        var (finalStatus, _) = await Task.Run(() => _state.Kaggle.GetKernelStatusAsync(slug));
        UpdateKaggleStatusPill(finalStatus);
        if (finalStatus == "COMPLETE")
            NotifyKernelComplete(slug);
        else
            _state.NotifyToast($"{slug}: {msg} ({finalStatus})", ToastKind.Info, 2600);
    }

    private void BtnStopStream_Click(object sender, RoutedEventArgs e)
    {
        _kaggleStreamCts?.Cancel();
        _watchingActiveKernel = false;
        _kaggleWatchTimer.Stop();
        BtnStreamLogs.Visibility = Visibility.Visible;
        BtnStopStream.Visibility = Visibility.Collapsed;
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

    private void ChkHidePydevd_Click(object sender, RoutedEventArgs e) => RenderKaggleLogText();

    private void RenderKaggleLogText()
    {
        bool hideNoise = ChkHidePydevd.IsChecked == true;
        List<KaggleLogEntry> snapshot;
        lock (_kaggleEntries) snapshot = _kaggleEntries.ToList();

        var visible = snapshot.Where(e => !hideNoise || !e.IsNoise).Select(e => e.Formatted).ToList();
        TxtKaggleLogs.Text = visible.Count > 0
            ? string.Join("\n", visible)
            : "(No execution logs returned for this kernel version yet.)";
        KaggleLogScroll.ScrollToEnd();
    }

    private void UpdateKaggleStatusPill(string status)
    {
        var st = (status ?? "UNKNOWN").ToUpperInvariant();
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

    // ==================== DECK 04: TOOLCHAIN & MASKED ENV VAULT ====================

    private async Task LoadToolchainAndVaultAsync(bool forceRefresh = false)
    {
        var toolsTask = Task.Run(() => _state.Toolchain.InspectToolchainAsync(forceRefresh));
        var envTask = Task.Run(() => ToolchainInspectorService.InspectEnvironmentVault());
        var pathTask = Task.Run(() => ToolchainInspectorService.InspectUserPath());

        await Task.WhenAll(toolsTask, envTask, pathTask);

        var tools = toolsTask.Result;
        var okCount = tools.Count(t => t.Installed);
        TxtToolCount.Text = $"{okCount} / {tools.Count} Installed";
        LstToolchain.ItemsSource = tools.Select(t => new ToolRowVm(t)).ToList();

        _allEnvVars = envTask.Result;
        RenderEnvVault();

        var paths = pathTask.Result;
        var dead = paths.Count(p => !p.Exists);
        TxtPathSummary.Text = dead == 0 ? $"{paths.Count} entries · 0 dead" : $"{paths.Count} entries · {dead} DEAD";
        TxtPathSummary.Foreground = dead == 0 ? UiRes.Brush("Semantic.Success") : UiRes.Brush("Semantic.Warning");
        GridPathEntries.ItemsSource = paths.Select(p => new PathRowVm(p)).ToList();
        _toolchainLoaded = true;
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
        else if (_activeDeckIndex == 2) await LoadKaggleRadarAsync();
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
}
