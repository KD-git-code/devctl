using System.IO;
using System.Windows.Threading;
using DevCtl.Core.Models;
using DevCtl.Infrastructure.Meridian;

namespace DevCtl.UI.Services;

/// <summary>
/// Lightweight event-driven Dynamic Auto-Updater for VICTUS (16 GB RAM, 0% idle CPU when minimized).
/// Combines:
///  1. Three debounced FileSystemWatchers (mlbridge runs.db, Antigravity DB/brain, dev\ root dirs).
///  2. Window re-focus incremental Git/active-repo refresh (15s cooldown).
///  3. Visibility-gated 3s native Win32 telemetry pulse ONLY while Meridian is visible & active.
/// </summary>
public sealed class WorkstationAutoUpdater : IDisposable
{
    private readonly WorkstationState _state;
    private readonly TelemetrySampler _sampler = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly DispatcherTimer _telemetryTimer;

    private CancellationTokenSource? _mlDebounce;
    private CancellationTokenSource? _agDebounce;
    private CancellationTokenSource? _devDebounce;

    private DateTime _lastFocusRefreshUtc = DateTime.MinValue;
    private bool _enabled;
    private bool _windowActive = true;
    private bool _windowMinimized;
    private bool _meridianVisible;
    private bool _telemetryLive = true;
    private bool _allowGpuWake;
    private bool _disposed;

    public bool Enabled => _enabled;
    public bool TelemetryLive => _telemetryLive;
    public bool AllowGpuWake => _allowGpuWake;
    public int ActiveWatcherCount => _watchers.Count;
    public DateTime LastAutoUpdateLocal { get; private set; } = DateTime.Now;
    public string LastAutoUpdateReason { get; private set; } = "Initialized";

    public event Action<TelemetrySample>? TelemetrySampled;
    public event Action? StatusChanged;

    public WorkstationAutoUpdater(WorkstationState state, bool initiallyEnabled = true)
    {
        _state = state;
        _enabled = initiallyEnabled;

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _telemetryTimer.Tick += async (_, _) => await SampleTelemetryTickAsync();

        if (_enabled)
            StartWatchers();
    }

    public void SetEnabled(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        if (_enabled) StartWatchers();
        else StopWatchers();
        UpdateTelemetryTimerState();
        StatusChanged?.Invoke();
    }

    public void SetWindowFocusState(bool active, bool minimized)
    {
        bool becameActive = active && !_windowActive && !minimized;
        _windowActive = active;
        _windowMinimized = minimized;
        UpdateTelemetryTimerState();

        if (becameActive && _enabled && (DateTime.UtcNow - _lastFocusRefreshUtc).TotalSeconds >= 15)
        {
            _lastFocusRefreshUtc = DateTime.UtcNow;
            _ = RefreshOnFocusAsync();
        }
    }

    public void SetMeridianVisibility(bool visible)
    {
        _meridianVisible = visible;
        UpdateTelemetryTimerState();
        if (visible && _telemetryLive && !_windowMinimized)
            _ = SampleTelemetryTickAsync();
    }

    public void SetTelemetryLive(bool live)
    {
        _telemetryLive = live;
        UpdateTelemetryTimerState();
        StatusChanged?.Invoke();
    }

    public void SetAllowGpuWake(bool allow)
    {
        _allowGpuWake = allow;
        if (_meridianVisible && allow)
            _ = SampleTelemetryTickAsync();
    }

    public async Task<TelemetrySample> SampleNowAsync()
    {
        var sample = await Task.Run(() => _sampler.SampleAsync(_allowGpuWake)).ConfigureAwait(false);
        TelemetrySampled?.Invoke(sample);
        return sample;
    }

    private void UpdateTelemetryTimerState()
    {
        bool shouldRun = _enabled && _meridianVisible && _telemetryLive && !_windowMinimized;
        if (shouldRun && !_telemetryTimer.IsEnabled)
            _telemetryTimer.Start();
        else if (!shouldRun && _telemetryTimer.IsEnabled)
            _telemetryTimer.Stop();
    }

    private async Task SampleTelemetryTickAsync()
    {
        if (_disposed || !_meridianVisible || _windowMinimized) return;
        try
        {
            var sample = await Task.Run(() => _sampler.SampleAsync(_allowGpuWake));
            TelemetrySampled?.Invoke(sample);
        }
        catch { }
    }

    private async Task RefreshOnFocusAsync()
    {
        try
        {
            if (_state.ActiveProject is { } proj)
            {
                await _state.RefreshSingleProjectGitAsync(proj);
                StampUpdate($"Focus sync ({proj.Name})");
            }
            else if (_state.ActiveRoute is "Dashboard" or "Repositories")
            {
                await _state.RefreshActiveGitSummaryAsync();
                StampUpdate("Focus sync (Git states)");
            }
        }
        catch { }
    }

    private void StartWatchers()
    {
        StopWatchers();

        // 1. Watch ~/.local/share/mlbridge/ for runs.db / WAL writes -> instant ML Runs refresh
        var mlDir = Path.GetDirectoryName(_state.Config.MlBridgeDbPath);
        if (!string.IsNullOrWhiteSpace(mlDir) && Directory.Exists(mlDir))
        {
            TryAddWatcher(mlDir, "runs.db*", includeSubdirs: false, (_, _) =>
                Debounce(ref _mlDebounce, 450, async () =>
                {
                    _state.Cache.InvalidatePrefix("meridian.kaggle");
                    await _state.RefreshMlRunsOnlyAsync();
                    StampUpdate("MLBridge runs.db updated");
                }));
        }

        // 2. Watch Antigravity data dir for conversation DB updates -> instant AG Chats refresh
        var agData = _state.Config.AntigravityDataDir;
        if (!string.IsNullOrWhiteSpace(agData) && Directory.Exists(agData))
        {
            TryAddWatcher(agData, "*conversation*", includeSubdirs: false, (_, _) =>
                Debounce(ref _agDebounce, 850, async () =>
                {
                    await _state.RefreshConversationsOnlyAsync();
                    StampUpdate("Antigravity chats updated");
                }));
        }

        // 3. Watch canonical dev\ top category folders for new/cloned/deleted repos (non-recursive!)
        foreach (var rel in new[] { "systems", "web", "academic", Path.Combine("python", "genai") })
        {
            var dir = Path.Combine(_state.Config.DevRoot, rel);
            if (!Directory.Exists(dir)) continue;
            TryAddWatcher(dir, "*", includeSubdirs: false, (_, _) =>
                Debounce(ref _devDebounce, 750, async () =>
                {
                    _state.Cache.InvalidatePrefix("workspace.buildcache");
                    await _state.RefreshAllAsync(silent: true);
                    StampUpdate($"Workspace changed ({rel})");
                }),
                NotifyFilters.DirectoryName);
        }
    }

    private void TryAddWatcher(
        string directory,
        string filter,
        bool includeSubdirs,
        FileSystemEventHandler handler,
        NotifyFilters notify = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size)
    {
        try
        {
            var fsw = new FileSystemWatcher(directory, filter)
            {
                IncludeSubdirectories = includeSubdirs,
                NotifyFilter = notify
            };
            fsw.Changed += handler;
            fsw.Created += handler;
            fsw.Deleted += handler;
            fsw.Renamed += (s, e) => handler(s, e);
            fsw.EnableRaisingEvents = true;
            _watchers.Add(fsw);
        }
        catch { }
    }

    private static void Debounce(ref CancellationTokenSource? slot, int ms, Func<Task> action)
    {
        slot?.Cancel();
        var cts = new CancellationTokenSource();
        slot = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ms, cts.Token).ConfigureAwait(false);
                await action().ConfigureAwait(false);
            }
            catch { }
        });
    }

    private void StampUpdate(string reason)
    {
        LastAutoUpdateLocal = DateTime.Now;
        LastAutoUpdateReason = reason;
        StatusChanged?.Invoke();
    }

    private void StopWatchers()
    {
        _mlDebounce?.Cancel();
        _agDebounce?.Cancel();
        _devDebounce?.Cancel();
        foreach (var w in _watchers)
        {
            try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _telemetryTimer.Stop();
        StopWatchers();
    }
}
