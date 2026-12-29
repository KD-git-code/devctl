using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DevCtl.Core.Models;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Integrations;
using DevCtl.Infrastructure.Meridian;
using DevCtl.UI.Avalonia.Services;
using DevCtl.UI.Avalonia.Windows;
using MediaColor = Avalonia.Media.Color;
using SpColor = ScottPlot.Color;

namespace DevCtl.UI.Avalonia.Views.Meridian;

public partial class MeridianObservatoryView : UserControl
{
    private const int TelemetryCapacity = 40;

    private readonly AvaloniaWorkstationHost? _host;
    private readonly DispatcherTimer _telemetryTimer;
    private readonly double[] _ramSeries = new double[TelemetryCapacity];
    private readonly double[] _commitSeries = new double[TelemetryCapacity];
    private readonly double[] _cpuSeries = new double[TelemetryCapacity];
    private bool _isVisibleActive;
    private int _activeDeck;
    private string _doctorFilter = "All";
    private int _deck3SubTab;
    private bool _samplingInFlight;

    // Deck 02 state
    private IReadOnlyList<PythonEnvInfo> _envs = Array.Empty<PythonEnvInfo>();
    private PythonEnvInfo? _selectedEnv;

    // Deck 03 state
    private IReadOnlyList<KaggleKernelSummary> _kernels = Array.Empty<KaggleKernelSummary>();
    private string? _primarySlug;
    private bool _streamLocked;
    private CancellationTokenSource? _streamCts;
    private CancellationTokenSource? _peekCts;
    private readonly StringBuilder _primaryLogBuf = new();

    public MeridianObservatoryView()
    {
        InitializeComponent();
        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _telemetryTimer.Tick += TelemetryTimer_OnTick;
        ConfigurePlot();
    }

    public MeridianObservatoryView(AvaloniaWorkstationHost host) : this()
    {
        _host = host;
        _host.StateChanged += OnHostStateChanged;
        Unloaded += OnUnloaded;
        SelectDeck(0);
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        _telemetryTimer.Stop();
        CancelPrimaryStream();
        CancelPeekStream();
        if (_host is not null)
            _host.StateChanged -= OnHostStateChanged;
    }

    private void OnHostStateChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isVisibleActive) return;
            if (_activeDeck == 0) RenderHealthSnapshot();
            else if (_activeDeck == 1) RenderSelectedEnvPackages();
            else if (_activeDeck == 2) UpdateKaggleGate();
            else if (_activeDeck == 3 && _deck3SubTab == 2) RenderCacheReport();
        });
    }

    public void SelectDeck(int deckIndex)
    {
        _activeDeck = Math.Clamp(deckIndex, 0, 3);
        DeckCounterText.Text = $"DECK 0{_activeDeck + 1}/04";

        Deck0Panel.IsVisible = _activeDeck == 0;
        Deck1Panel.IsVisible = _activeDeck == 1;
        Deck2Panel.IsVisible = _activeDeck == 2;
        Deck3Panel.IsVisible = _activeDeck == 3;

        SetNavClass(DeckBtn0, _activeDeck == 0);
        SetNavClass(DeckBtn1, _activeDeck == 1);
        SetNavClass(DeckBtn2, _activeDeck == 2);
        SetNavClass(DeckBtn3, _activeDeck == 3);

        UpdateTimerState();
        RefreshView();
    }

    public void SetVisibilityActive(bool visibleAndWindowActive)
    {
        _isVisibleActive = visibleAndWindowActive;
        UpdateTimerState();
        if (!visibleAndWindowActive)
        {
            CancelPrimaryStream();
            CancelPeekStream();
        }
        else if (_activeDeck == 0)
        {
            _ = SampleTelemetryTickAsync();
        }
    }

    public void RefreshView()
    {
        if (_host is null) return;
        switch (_activeDeck)
        {
            case 0:
                RenderHealthSnapshot();
                _ = SampleTelemetryTickAsync();
                break;
            case 1:
                _ = LoadPythonEnvsAsync();
                break;
            case 2:
                UpdateKaggleGate();
                break;
            case 3:
                _ = LoadDeck3Async();
                break;
        }
    }

    private void UpdateTimerState()
    {
        if (_isVisibleActive && _activeDeck == 0 && _host is not null)
            _telemetryTimer.Start();
        else
            _telemetryTimer.Stop();
    }

    private void DeckBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out var idx))
            SelectDeck(idx);
    }

    private void RefreshBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        if (_activeDeck == 0) _ = _host.RefreshAllAsync(silent: false);
        else if (_activeDeck == 1)
        {
            _host.PythonEnvs.InvalidateCache();
            _ = LoadPythonEnvsAsync();
        }
        else if (_activeDeck == 2)
        {
            _host.RefreshConnectors();
            UpdateKaggleGate();
            if (_host.IsConnectorOperational(ConnectorIds.Kaggle))
                _ = LoadKaggleRadarAsync();
        }
        else if (_activeDeck == 3)
        {
            _ = LoadDeck3Async(forceToolchain: true);
        }
    }

    // ==================== DECK 01: TELEMETRY & DOCTOR ====================

    private void ConfigurePlot()
    {
        var plot = TelemetryPlot.Plot;
        plot.FigureBackground.Color = SpColor.FromHex("#16151B");
        plot.DataBackground.Color = SpColor.FromHex("#0C0B10");
        plot.Axes.Color(SpColor.FromHex("#7C7886"));
        plot.Grid.MajorLineColor = SpColor.FromHex("#2A2834");
        plot.Axes.SetLimits(0, TelemetryCapacity - 1, 0, 100);
        plot.Axes.Bottom.TickLabelStyle.IsVisible = false;

        var ramSig = plot.Add.Signal(_ramSeries);
        ramSig.Color = SpColor.FromHex("#59AFA7");
        ramSig.LineWidth = 2f;
        ramSig.LegendText = "RAM %";

        var commitSig = plot.Add.Signal(_commitSeries);
        commitSig.Color = SpColor.FromHex("#74A1C8");
        commitSig.LineWidth = 1.75f;
        commitSig.LegendText = "Commit %";

        var cpuSig = plot.Add.Signal(_cpuSeries);
        cpuSig.Color = SpColor.FromHex("#D2865C");
        cpuSig.LineWidth = 1.75f;
        cpuSig.LegendText = "CPU %";

        plot.ShowLegend(ScottPlot.Alignment.UpperLeft);
        TelemetryPlot.Refresh();
    }

    private void TelemetryTimer_OnTick(object? sender, EventArgs e)
        => _ = SampleTelemetryTickAsync();

    private async Task SampleTelemetryTickAsync()
    {
        if (_host is null || _samplingInFlight) return;
        _samplingInFlight = true;
        try
        {
            var sample = await _host.Telemetry.SampleAsync(allowGpuProbe: false);
            PushSample(_ramSeries, sample.RamPercent);
            PushSample(_commitSeries, sample.CommitPercent);
            PushSample(_cpuSeries, sample.CpuPercent);

            RamMetricText.Text = $"RAM {sample.RamPercent:F0}%";
            CommitMetricText.Text = $"COMMIT {sample.CommitPercent:F0}%";
            CpuMetricText.Text = $"CPU {sample.CpuPercent:F0}%";
            RamDetailText.Text = $"{sample.RamUsedGb:F1} / {sample.RamTotalGb:F1} GB physical";
            TelemetryPlot.Refresh();
        }
        catch { }
        finally
        {
            _samplingInFlight = false;
        }
    }

    private static void PushSample(double[] buffer, double value)
    {
        Array.Copy(buffer, 1, buffer, 0, buffer.Length - 1);
        buffer[^1] = Math.Clamp(value, 0, 100);
    }

    private void RenderHealthSnapshot()
    {
        var health = _host?.Health;
        if (health is null)
        {
            MachineMetaText.Text = "Awaiting first health snapshot…";
            return;
        }

        MachineMetaText.Text = $"{health.EffectiveMachineName} · captured {health.CapturedAtLocal:HH:mm:ss}";

        // GPU card
        GpuNameText.Text = health.Gpu.ShortName;
        if (!health.Gpu.Available)
        {
            GpuStateText.Text = "INTEGRATED";
            GpuStateText.Foreground = BrushFrom("#B2AEB8");
            GpuStatsText.Text = "No discrete NVIDIA GPU detected";
        }
        else if (health.Gpu.MemoryUsedMb <= 64 && health.Gpu.UtilizationPercent == 0)
        {
            GpuStateText.Text = "STANDBY";
            GpuStateText.Foreground = BrushFrom("#59AFA7");
            GpuStatsText.Text = $"VRAM {health.Gpu.MemoryUsedMb}/{health.Gpu.MemoryTotalMb} MB · Temp {health.Gpu.TemperatureC}°C";
        }
        else
        {
            GpuStateText.Text = "ACTIVE";
            GpuStateText.Foreground = BrushFrom("#D2865C");
            GpuStatsText.Text = $"VRAM {health.Gpu.MemoryUsedMb}/{health.Gpu.MemoryTotalMb} MB ({health.Gpu.MemoryUsedPercent:F0}%) · {health.Gpu.UtilizationPercent}% · {health.Gpu.TemperatureC}°C";
        }

        // Dynamic multi-drive storage bars
        DrivesPanel.Children.Clear();
        foreach (var d in health.Drives)
        {
            var barColor = d.UsedPercent >= 90 ? "#CE6A75" : d.UsedPercent >= 78 ? "#D9A85B" : "#59AFA7";
            var container = new StackPanel { Spacing = 3 };
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            header.Children.Add(new TextBlock
            {
                Text = d.DisplayLabel,
                FontSize = 12,
                FontWeight = FontWeight.Medium,
                Foreground = BrushFrom("#F2EFEA")
            });
            var stats = new TextBlock
            {
                Text = $"{d.FreeGb:F0} GB free ({d.UsedPercent:F0}%)",
                FontSize = 11,
                Foreground = BrushFrom("#B2AEB8")
            };
            Grid.SetColumn(stats, 1);
            header.Children.Add(stats);

            var track = new Border
            {
                Background = BrushFrom("#0C0B10"),
                CornerRadius = new CornerRadius(3),
                Height = 7,
                ClipToBounds = true
            };
            var fill = new Border
            {
                Background = BrushFrom(barColor),
                CornerRadius = new CornerRadius(3),
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = Math.Clamp(d.UsedPercent / 100.0 * 320.0, 2, 320)
            };
            track.Child = fill;

            container.Children.Add(header);
            container.Children.Add(track);
            DrivesPanel.Children.Add(container);
        }

        // Doctor checks
        DoctorSummaryText.Text = $"{health.PassCount} pass · {health.WarnCount} warn · {health.FailCount} fail";
        RenderDoctorChecks(health.Checks);
    }

    private void DocFilter_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        _doctorFilter = b.Tag?.ToString() ?? "All";
        SetNavClass(DocFilterAll, _doctorFilter == "All");
        SetNavClass(DocFilterAttention, _doctorFilter == "Attention");
        SetNavClass(DocFilterPython, _doctorFilter == "Python");
        SetNavClass(DocFilterGit, _doctorFilter == "Git");
        if (_host?.Health is not null)
            RenderDoctorChecks(_host.Health.Checks);
    }

    private void RenderDoctorChecks(IReadOnlyList<DoctorCheckResult> checks)
    {
        DoctorChecksPanel.Children.Clear();
        var filtered = checks.Where(c => _doctorFilter switch
        {
            "Attention" => c.Severity != DoctorSeverity.Pass,
            "Python" => c.Category.Contains("Python", StringComparison.OrdinalIgnoreCase) || c.Name.Contains("uv", StringComparison.OrdinalIgnoreCase),
            "Git" => c.Category.Contains("Git", StringComparison.OrdinalIgnoreCase) || c.Name.Contains("gsw", StringComparison.OrdinalIgnoreCase),
            _ => true
        }).ToList();

        if (filtered.Count == 0)
        {
            DoctorChecksPanel.Children.Add(new TextBlock
            {
                Text = "No matching Doctor checks for this filter.",
                FontSize = 12,
                Foreground = BrushFrom("#7C7886")
            });
            return;
        }

        foreach (var c in filtered)
        {
            var (label, color) = c.Severity switch
            {
                DoctorSeverity.Pass => ("PASS", "#65B380"),
                DoctorSeverity.Warn => ("WARN", "#D9A85B"),
                _ => ("FAIL", "#CE6A75")
            };

            var row = new Border
            {
                Background = BrushFrom("#1E1D25"),
                BorderBrush = BrushFrom("#2A2834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6)
            };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("54,110,180,*") };

            var badge = new Border
            {
                Background = BrushFrom("#16151B"),
                BorderBrush = BrushFrom(color),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = label, FontSize = 9.5, FontWeight = FontWeight.Bold, Foreground = BrushFrom(color) }
            };
            var cat = new TextBlock { Text = c.Category, FontSize = 11, Foreground = BrushFrom("#7C7886"), VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { Text = c.Name, FontSize = 12, FontWeight = FontWeight.Medium, Foreground = BrushFrom("#F2EFEA"), VerticalAlignment = VerticalAlignment.Center };
            var sum = new TextBlock { Text = c.Summary, FontSize = 11.5, Foreground = BrushFrom("#B2AEB8"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

            Grid.SetColumn(badge, 0);
            Grid.SetColumn(cat, 1);
            Grid.SetColumn(name, 2);
            Grid.SetColumn(sum, 3);
            grid.Children.Add(badge);
            grid.Children.Add(cat);
            grid.Children.Add(name);
            grid.Children.Add(sum);
            row.Child = grid;
            DoctorChecksPanel.Children.Add(row);
        }
    }

    // ==================== DECK 02: PYTHON ENVIRONMENT MANAGER ====================

    private async Task LoadPythonEnvsAsync()
    {
        if (_host is null) return;
        PyEnvSummaryText.Text = "Scanning environments…";
        var envs = await Task.Run(() => _host.PythonEnvs.DiscoverEnvironments(_host.Config.DevRoot, _host.Projects));
        _envs = envs;
        PyEnvSummaryText.Text = $"{envs.Count} environment(s) discovered";

        if (_selectedEnv is null || !envs.Any(e => e.Id == _selectedEnv.Id))
            _selectedEnv = envs.FirstOrDefault();

        RenderPyEnvList();
        RenderSelectedEnvPackages();
    }

    private void RenderPyEnvList()
    {
        PyEnvListPanel.Children.Clear();
        foreach (var env in _envs)
        {
            var isSelected = _selectedEnv?.Id == env.Id;
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 8),
                CornerRadius = new CornerRadius(7),
                Background = BrushFrom(isSelected ? "#231D22" : "#1E1D25"),
                BorderBrush = BrushFrom(isSelected ? "#59AFA7" : "#2A2834"),
                BorderThickness = new Thickness(1)
            };
            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(new TextBlock
            {
                Text = env.DisplayName,
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = BrushFrom("#F2EFEA"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            stack.Children.Add(new TextBlock
            {
                Text = $"{env.Kind} · Py {env.PythonVersion} · {env.PackageCount} pkg(s)",
                FontSize = 11,
                Foreground = BrushFrom("#B2AEB8")
            });
            btn.Content = stack;
            btn.Click += (_, _) =>
            {
                _selectedEnv = env;
                RenderPyEnvList();
                RenderSelectedEnvPackages();
            };
            PyEnvListPanel.Children.Add(btn);
        }
    }

    private void PkgSearchBox_OnTextChanged(object? sender, TextChangedEventArgs e)
        => RenderSelectedEnvPackages();

    private void RenderSelectedEnvPackages()
    {
        PkgListPanel.Children.Clear();
        if (_selectedEnv is null)
        {
            SelectedEnvTitle.Text = "No environment selected";
            SelectedEnvMeta.Text = "";
            return;
        }

        SelectedEnvTitle.Text = _selectedEnv.DisplayName;
        SelectedEnvMeta.Text = $"{_selectedEnv.RootPath} · Python {_selectedEnv.PythonVersion} · {_selectedEnv.PackageCount} packages ({_selectedEnv.ScanMs:F0} ms)";

        var q = (PkgSearchBox.Text ?? "").Trim();
        var outdated = _host?.OutdatedPythonPackages ?? new Dictionary<string, OutdatedPackageInfo>(StringComparer.OrdinalIgnoreCase);

        var pkgs = _selectedEnv.Packages
            .Where(p => string.IsNullOrEmpty(q)
                        || p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || p.Version.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || p.Category.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Take(250)
            .ToList();

        if (pkgs.Count == 0)
        {
            PkgListPanel.Children.Add(new TextBlock { Text = "No matching packages.", FontSize = 12, Foreground = BrushFrom("#7C7886") });
            return;
        }

        foreach (var pkg in pkgs)
        {
            var normKey = pkg.Name.Trim().ToLowerInvariant().Replace('_', '-');
            outdated.TryGetValue(normKey, out var outInfo);

            var row = new Border
            {
                Background = BrushFrom("#1E1D25"),
                BorderBrush = BrushFrom("#2A2834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6)
            };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,105,85,Auto,Auto,Auto") };

            var nameText = new TextBlock { Text = pkg.Name, FontSize = 12.5, FontWeight = FontWeight.Medium, Foreground = BrushFrom("#F2EFEA"), VerticalAlignment = VerticalAlignment.Center };
            var verText = new TextBlock { Text = pkg.Version, FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"), FontSize = 11.5, Foreground = BrushFrom("#B2AEB8"), VerticalAlignment = VerticalAlignment.Center };
            var catText = new TextBlock { Text = pkg.Category, FontSize = 11, Foreground = BrushFrom("#7C7886"), VerticalAlignment = VerticalAlignment.Center };

            Grid.SetColumn(nameText, 0);
            Grid.SetColumn(verText, 1);
            Grid.SetColumn(catText, 2);
            grid.Children.Add(nameText);
            grid.Children.Add(verText);
            grid.Children.Add(catText);

            if (outInfo is not null)
            {
                var badge = new Border
                {
                    Background = BrushFrom("#2B2218"),
                    BorderBrush = BrushFrom("#D9A85B"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 2),
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = $"↑ {outInfo.LatestVersion}",
                        FontSize = 10.5,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = BrushFrom("#D9A85B")
                    }
                };
                Grid.SetColumn(badge, 3);
                grid.Children.Add(badge);
            }

            var upgradeBtn = new Button
            {
                Content = "Upgrade (uv)",
                Classes = { "ghost" },
                FontSize = 11,
                Padding = new Thickness(8, 3),
                Margin = new Thickness(0, 0, 6, 0)
            };
            var pkgName = pkg.Name;
            var pyExe = _selectedEnv.PythonExePath;
            upgradeBtn.Click += async (_, _) =>
            {
                if (_host is null) return;
                await _host.ExecuteCommandAsync("uv.upgrade", new Dictionary<string, string>
                {
                    ["package"] = pkgName,
                    ["python"] = pyExe
                });
                await LoadPythonEnvsAsync();
            };

            var uninstallBtn = new Button
            {
                Content = "Uninstall",
                Classes = { "ghost" },
                FontSize = 11,
                Padding = new Thickness(8, 3),
                Foreground = BrushFrom("#CE6A75")
            };
            uninstallBtn.Click += async (_, _) =>
            {
                if (_host is null) return;
                await _host.ExecuteCommandAsync("uv.uninstall", new Dictionary<string, string>
                {
                    ["package"] = pkgName,
                    ["python"] = pyExe
                });
                await LoadPythonEnvsAsync();
            };

            Grid.SetColumn(upgradeBtn, 4);
            Grid.SetColumn(uninstallBtn, 5);
            grid.Children.Add(upgradeBtn);
            grid.Children.Add(uninstallBtn);

            row.Child = grid;
            PkgListPanel.Children.Add(row);
        }
    }

    private async void CreateVenvBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        var dlg = new CreateScopedVenvDialog(_host);
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is not null)
            await dlg.ShowDialog<bool?>(owner);
        if (dlg.Created)
            await LoadPythonEnvsAsync();
    }

    private async void PipCheckBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null || _selectedEnv is null) return;
        await _host.ExecuteCommandAsync("uv.check", new Dictionary<string, string>
        {
            ["python"] = _selectedEnv.PythonExePath
        });
    }

    private async void CheckOutdatedBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        CheckOutdatedBtn.IsEnabled = false;
        CheckOutdatedBtn.Content = "Checking…";
        try
        {
            var (ok, summary) = await _host.CheckOutdatedPythonPackagesAsync(force: true);
            _host.NotifyToast(summary, ok ? "info" : "warning");
            RenderSelectedEnvPackages();
        }
        finally
        {
            CheckOutdatedBtn.Content = "↑ Check Outdated";
            CheckOutdatedBtn.IsEnabled = true;
        }
    }

    // ==================== DECK 03: KAGGLE LIVE BRIDGE ====================

    private void UpdateKaggleGate()
    {
        if (_host is null) return;
        var operational = _host.IsConnectorOperational(ConnectorIds.Kaggle);
        KaggleGateOverlay.IsVisible = !operational;
        KaggleContentGrid.IsVisible = operational;

        if (!operational)
        {
            var desc = _host.ConnectorRegistry.Inspect(ConnectorIds.Kaggle);
            KaggleGateBadge.Text = desc.Status.ToString().ToUpperInvariant();
            KaggleGateStatusText.Text = desc.StatusSummary;
            KaggleGateHintText.Text = desc.SetupHint ?? "Install kaggle CLI and configure API credentials.";
            KaggleEnableBtn.IsVisible = desc.Status == ConnectorStatus.Disabled;
            CancelPrimaryStream();
            CancelPeekStream();
        }
    }

    private void KaggleEnableBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        _host?.SetConnectorEnabled(ConnectorIds.Kaggle, true);
        UpdateKaggleGate();
    }

    private void KaggleDocsBtn_OnClick(object? sender, RoutedEventArgs e)
        => AppLauncher.OpenUrl(ConnectorRegistryService.KaggleDocsUrl);

    private void KaggleRedetectBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        _host?.RefreshConnectors();
        UpdateKaggleGate();
    }

    private async void RefreshRadarBtn_OnClick(object? sender, RoutedEventArgs e)
        => await LoadKaggleRadarAsync();

    private async Task LoadKaggleRadarAsync()
    {
        if (_host is null || !_host.IsConnectorOperational(ConnectorIds.Kaggle)) return;
        RefreshRadarBtn.IsEnabled = false;
        KaggleRadarStatus.Text = "Loading kernels…";
        try
        {
            var list = await _host.Kaggle.ListMyKernelsAsync(limit: 15, probeTopStatuses: true, statusCount: 5);
            _kernels = list;
            KaggleRadarStatus.Text = $"{list.Count} kernel(s) loaded";
            RenderKaggleList();
        }
        catch (Exception ex)
        {
            KaggleRadarStatus.Text = $"Radar error: {ex.Message}";
        }
        finally
        {
            RefreshRadarBtn.IsEnabled = true;
        }
    }

    private void RenderKaggleList()
    {
        KaggleListPanel.Children.Clear();
        foreach (var k in _kernels)
        {
            var (stColor, stLabel) = k.Status.ToUpperInvariant() switch
            {
                "RUNNING" => ("#59AFA7", "RUNNING"),
                "QUEUED" => ("#D9A85B", "QUEUED"),
                "COMPLETE" => ("#65B380", "COMPLETE"),
                "ERROR" => ("#CE6A75", "ERROR"),
                _ => ("#7C7886", k.Status)
            };
            var isPrimary = string.Equals(_primarySlug, k.Ref, StringComparison.OrdinalIgnoreCase);

            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 8),
                CornerRadius = new CornerRadius(7),
                Background = BrushFrom(isPrimary ? "#231D22" : "#1E1D25"),
                BorderBrush = BrushFrom(isPrimary ? "#59AFA7" : "#2A2834"),
                BorderThickness = new Thickness(1)
            };
            var stack = new StackPanel { Spacing = 2 };
            var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            top.Children.Add(new TextBlock
            {
                Text = k.Title,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = BrushFrom("#F2EFEA"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var badge = new TextBlock
            {
                Text = stLabel,
                FontSize = 9.5,
                FontWeight = FontWeight.Bold,
                Foreground = BrushFrom(stColor),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(badge, 1);
            top.Children.Add(badge);

            stack.Children.Add(top);
            stack.Children.Add(new TextBlock
            {
                Text = k.Ref,
                FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
                FontSize = 10.5,
                Foreground = BrushFrom("#7C7886"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            btn.Content = stack;
            var slug = k.Ref;
            btn.Click += (_, _) => HandleKernelClick(slug);
            KaggleListPanel.Children.Add(btn);
        }
    }

    private void InspectSlugBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        var slug = (CustomSlugBox.Text ?? "").Trim();
        if (!KaggleConnectorService.IsValidKernelSlug(slug))
        {
            _host?.NotifyToast("Enter a valid Kaggle slug (owner/kernel-slug).", "warning");
            return;
        }
        HandleKernelClick(slug);
    }

    private void HandleKernelClick(string slug)
    {
        if (_streamLocked && !string.IsNullOrWhiteSpace(_primarySlug) &&
            !string.Equals(_primarySlug, slug, StringComparison.OrdinalIgnoreCase))
        {
            _ = OpenPeekAsync(slug);
            return;
        }

        _ = StartPrimaryStreamAsync(slug);
    }

    private async Task StartPrimaryStreamAsync(string slug)
    {
        if (_host is null || !_host.IsConnectorOperational(ConnectorIds.Kaggle)) return;
        CancelPrimaryStream();

        _primarySlug = slug;
        _primaryLogBuf.Clear();
        PrimaryConsoleBox.Text = "";
        PrimaryStreamTitle.Text = slug;
        PrimaryStreamStatus.Text = "Streaming logs (-f)…";
        RenderKaggleList();

        var cts = new CancellationTokenSource();
        _streamCts = cts;

        try
        {
            var (_, msg) = await _host.Kaggle.StreamKernelLogsAsync(
                slug,
                follow: true,
                onEntry: entry =>
                {
                    if (entry.IsNoise) return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_primaryLogBuf.Length > 0) _primaryLogBuf.AppendLine();
                        _primaryLogBuf.Append(entry.Formatted);
                        if (_primaryLogBuf.Length > 60_000)
                            _primaryLogBuf.Remove(0, _primaryLogBuf.Length - 42_000);
                        PrimaryConsoleBox.Text = _primaryLogBuf.ToString();
                        PrimaryConsoleBox.CaretIndex = PrimaryConsoleBox.Text.Length;
                    });
                },
                ct: cts.Token);

            if (!cts.IsCancellationRequested)
                PrimaryStreamStatus.Text = msg;
        }
        catch (OperationCanceledException)
        {
            PrimaryStreamStatus.Text = "Stream stopped";
        }
    }

    private async Task OpenPeekAsync(string slug)
    {
        if (_host is null) return;
        CancelPeekStream();
        PeekConsolePanel.IsVisible = true;
        PeekTitleText.Text = slug;
        PeekConsoleBox.Text = "Fetching snapshot logs…";

        var cts = new CancellationTokenSource();
        _peekCts = cts;
        var buf = new StringBuilder();
        try
        {
            await _host.Kaggle.StreamKernelLogsAsync(
                slug,
                follow: false,
                onEntry: entry =>
                {
                    if (entry.IsNoise) return;
                    if (buf.Length > 0) buf.AppendLine();
                    buf.Append(entry.Formatted);
                    var snapshot = buf.ToString();
                    Dispatcher.UIThread.Post(() => PeekConsoleBox.Text = snapshot);
                },
                ct: cts.Token);
            if (buf.Length == 0 && !cts.IsCancellationRequested)
                PeekConsoleBox.Text = "(No log output returned)";
        }
        catch (OperationCanceledException) { }
    }

    private void LockStreamBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        _streamLocked = !_streamLocked;
        LockStreamBtn.Content = _streamLocked ? "🔒 Locked" : "🔓 Lock";
        SetNavClass(LockStreamBtn, _streamLocked);
    }

    private void StopStreamBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        CancelPrimaryStream();
        PrimaryStreamStatus.Text = "Stopped";
    }

    private void ClosePeekBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        CancelPeekStream();
        PeekConsolePanel.IsVisible = false;
    }

    private async void PullOutputsBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        if (string.IsNullOrWhiteSpace(_primarySlug))
        {
            _host.NotifyToast("Select a Kaggle notebook first.", "warning");
            return;
        }
        var target = _host.ActiveProject
                     ?? _host.Projects.FirstOrDefault(p => !p.IsArchived && p.Governance.HasMlBridgeToml)
                     ?? _host.Projects.FirstOrDefault(p => !p.IsArchived);
        if (target is null)
        {
            _host.NotifyToast("No active repository available for mlbridge pull.", "warning");
            return;
        }
        await _host.ExecuteCommandAsync("mlbridge.pull", new Dictionary<string, string>
        {
            ["slug"] = _primarySlug
        }, targetProject: target);
    }

    private void CancelPrimaryStream()
    {
        try { _streamCts?.Cancel(); } catch { }
        _streamCts?.Dispose();
        _streamCts = null;
    }

    private void CancelPeekStream()
    {
        try { _peekCts?.Cancel(); } catch { }
        _peekCts?.Dispose();
        _peekCts = null;
    }

    // ==================== DECK 04: TOOLCHAIN, VAULT & BUILD-CACHE SWEEPER ====================

    private async Task LoadDeck3Async(bool forceToolchain = false)
    {
        if (_host is null) return;

        // Left: Toolchain matrix
        ToolchainSummaryText.Text = "Inspecting PATH binaries…";
        var tools = await _host.Toolchain.InspectToolchainAsync(forceRefresh: forceToolchain);
        var installedCount = tools.Count(t => t.Installed);
        ToolchainSummaryText.Text = $"{installedCount}/{tools.Count} tools installed";
        ToolchainListPanel.Children.Clear();
        foreach (var t in tools)
        {
            var row = new Border
            {
                Background = BrushFrom("#1E1D25"),
                BorderBrush = BrushFrom("#2A2834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6)
            };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            var dot = new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Background = BrushFrom(t.Installed ? "#65B380" : "#CE6A75"),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var info = new StackPanel { Spacing = 1 };
            info.Children.Add(new TextBlock { Text = t.Name, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = BrushFrom("#F2EFEA") });
            info.Children.Add(new TextBlock { Text = t.Role, FontSize = 10.5, Foreground = BrushFrom("#7C7886") });
            var ver = new TextBlock
            {
                Text = t.Installed ? t.Version : "missing",
                FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
                FontSize = 10.5,
                Foreground = BrushFrom(t.Installed ? "#B2AEB8" : "#CE6A75"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(dot, 0);
            Grid.SetColumn(info, 1);
            Grid.SetColumn(ver, 2);
            grid.Children.Add(dot);
            grid.Children.Add(info);
            grid.Children.Add(ver);
            row.Child = grid;
            ToolchainListPanel.Children.Add(row);
        }

        // Right sub-tabs
        RenderPathIntegrity();
        RenderEnvVault();
        RenderCacheReport();
    }

    private void Deck3SubTab_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || !int.TryParse(b.Tag?.ToString(), out var idx)) return;
        _deck3SubTab = idx;
        SubTabPathPanel.IsVisible = idx == 0;
        SubTabVaultPanel.IsVisible = idx == 1;
        SubTabCachePanel.IsVisible = idx == 2;
        SetNavClass(SubTabPathBtn, idx == 0);
        SetNavClass(SubTabVaultBtn, idx == 1);
        SetNavClass(SubTabCacheBtn, idx == 2);
    }

    private void RenderPathIntegrity()
    {
        PathEntriesPanel.Children.Clear();
        foreach (var entry in ToolchainInspectorService.InspectUserPath())
        {
            var row = new Border
            {
                Background = BrushFrom("#1E1D25"),
                BorderBrush = BrushFrom("#2A2834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6)
            };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("66,*") };
            var badge = new TextBlock
            {
                Text = entry.Exists ? "VALID" : "MISSING",
                FontSize = 10,
                FontWeight = FontWeight.Bold,
                Foreground = BrushFrom(entry.Exists ? "#65B380" : "#CE6A75"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var path = new TextBlock
            {
                Text = entry.DirectoryPath,
                FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
                FontSize = 11.5,
                Foreground = BrushFrom(entry.Exists ? "#F2EFEA" : "#B2AEB8"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(badge, 0);
            Grid.SetColumn(path, 1);
            grid.Children.Add(badge);
            grid.Children.Add(path);
            row.Child = grid;
            PathEntriesPanel.Children.Add(row);
        }
    }

    private void RenderEnvVault()
    {
        EnvVaultPanel.Children.Clear();
        foreach (var entry in ToolchainInspectorService.InspectEnvironmentVault())
        {
            var row = new Border
            {
                Background = BrushFrom("#1E1D25"),
                BorderBrush = BrushFrom("#2A2834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 5)
            };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("56,190,*") };
            var scope = new TextBlock
            {
                Text = entry.Scope,
                FontSize = 10,
                Foreground = BrushFrom("#7C7886"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var name = new TextBlock
            {
                Text = entry.Name,
                FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
                FontSize = 11.5,
                FontWeight = FontWeight.Medium,
                Foreground = BrushFrom(entry.IsSensitive ? "#D9A85B" : "#F2EFEA"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            var val = new TextBlock
            {
                Text = entry.ValueRedacted,
                FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
                FontSize = 11,
                Foreground = BrushFrom("#B2AEB8"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(scope, 0);
            Grid.SetColumn(name, 1);
            Grid.SetColumn(val, 2);
            grid.Children.Add(scope);
            grid.Children.Add(name);
            grid.Children.Add(val);
            row.Child = grid;
            EnvVaultPanel.Children.Add(row);
        }
    }

    private void RenderCacheReport()
    {
        CacheListPanel.Children.Clear();
        var report = _host?.CacheReport;
        if (report is null)
        {
            CacheSummaryText.Text = "No cache scan yet — click Rescan.";
            return;
        }

        CacheSummaryText.Text = $"{report.TotalLabel} reclaimable across {report.Projects.Count} repo(s)";
        if (report.Projects.Count == 0)
        {
            CacheListPanel.Children.Add(new TextBlock { Text = "All active repositories are clean!", FontSize = 12, Foreground = BrushFrom("#65B380") });
            return;
        }

        foreach (var fp in report.Projects)
        {
            var row = new Border
            {
                Background = BrushFrom("#1E1D25"),
                BorderBrush = BrushFrom("#2A2834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7)
            };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,90,Auto") };
            var info = new StackPanel { Spacing = 1 };
            info.Children.Add(new TextBlock { Text = fp.ProjectName, FontSize = 12.5, FontWeight = FontWeight.SemiBold, Foreground = BrushFrom("#F2EFEA") });
            var types = string.Join(", ", fp.Directories.Select(d => d.CacheType).Distinct(StringComparer.OrdinalIgnoreCase).Take(4));
            info.Children.Add(new TextBlock { Text = $"{fp.DirectoryCount} dir(s): {types}", FontSize = 11, Foreground = BrushFrom("#7C7886") });

            var size = new TextBlock
            {
                Text = fp.SizeLabel,
                FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
                FontSize = 12,
                Foreground = BrushFrom("#D9A85B"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 0, 12, 0)
            };

            var sweepBtn = new Button { Content = "Sweep", Classes = { "secondary" }, Padding = new Thickness(10, 4) };
            var projPath = fp.ProjectPath;
            sweepBtn.Click += async (_, _) =>
            {
                if (_host is null) return;
                var proj = _host.FindProject(projPath);
                if (proj is null) return;
                await _host.ExecuteCommandAsync("cache.clean-repo", targetProject: proj);
            };

            Grid.SetColumn(info, 0);
            Grid.SetColumn(size, 1);
            Grid.SetColumn(sweepBtn, 2);
            grid.Children.Add(info);
            grid.Children.Add(size);
            grid.Children.Add(sweepBtn);
            row.Child = grid;
            CacheListPanel.Children.Add(row);
        }
    }

    private async void RescanCacheBtn_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        RescanCacheBtn.IsEnabled = false;
        try
        {
            await _host.RefreshBuildCacheReportAsync(force: true);
            RenderCacheReport();
        }
        finally
        {
            RescanCacheBtn.IsEnabled = true;
        }
    }

    // ==================== HELPERS ====================

    private static void SetNavClass(Button btn, bool active)
    {
        btn.Classes.Clear();
        btn.Classes.Add(active ? "secondary" : "ghost");
    }

    private static IBrush BrushFrom(string hex)
        => new SolidColorBrush(MediaColor.Parse(hex));
}
