using System.IO;
using System.Windows.Threading;
using DevCtl.Core.Models;
using DevCtl.Infrastructure.Meridian;

namespace DevCtl.UI.Services;

/// <summary>
/// Lightweight event-driven Dynamic Auto-Updater (0% idle CPU when minimized).
/// Combines:
///  1. Fingerprint-guarded FileSystemWatchers (mlbridge runs.db/wal excluding -shm read side-effects,
///     Antigravity DB with 5s cooldown, dev\ top category dirs).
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

    private string _lastMlFileStamp = "";
    private string _lastAgFileStamp = "";
    private DateTime _lastAgRefreshUtc = DateTime.MinValue;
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

    public void ReloadWatchersIfEnabled()
    {
        if (_enabled) StartWatchers();
    }

    private void StartWatchers()
    {
        StopWatchers();

        // Seed initial file stamps so our first read never self-triggers
        _lastMlFileStamp = ComputeDbWriteStamp(_state.Config.MlBridgeDbPath);
        _lastAgFileStamp = ComputeDirStamp(_state.Config.AntigravityDataDir, "*conversation*");

        // 1. Watch ~/.local/share/mlbridge/ ONLY when mlbridge connector is enabled (ignore -shm read side-effects!)
        var mlDir = Path.GetDirectoryName(_state.Config.MlBridgeDbPath);
        if (_state.Db.IsConnectorEnabled(ConnectorIds.MlBridge, true) &&
            !string.IsNullOrWhiteSpace(mlDir) && Directory.Exists(mlDir))
        {
            TryAddWatcher(mlDir, "runs.db*", includeSubdirs: false, (_, e) =>
            {
                var name = e.Name ?? "";
                if (name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith("-journal", StringComparison.OrdinalIgnoreCase))
                    return;

                Debounce(ref _mlDebounce, 900, async () =>
                {
                    var stamp = ComputeDbWriteStamp(_state.Config.MlBridgeDbPath);
                    if (stamp == _lastMlFileStamp) return;
                    _lastMlFileStamp = stamp;

                    bool changed = await _state.RefreshMlRunsOnlyAsync();
                    if (changed)
                    {
                        _state.Cache.InvalidatePrefix("meridian.kaggle");
                        StampUpdate("MLBridge runs.db updated");
                    }
                });
            });
        }

        // 2. Watch Antigravity data dir ONLY when Antigravity connector is enabled (5s cooldown + write-stamp check)
        var agData = _state.Config.AntigravityDataDir;
        if (_state.Db.IsConnectorEnabled(ConnectorIds.Antigravity, true) &&
            !string.IsNullOrWhiteSpace(agData) && Directory.Exists(agData))
        {
            TryAddWatcher(agData, "*conversation*", includeSubdirs: false, (_, e) =>
            {
                var name = e.Name ?? "";
                if (name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith("-journal", StringComparison.OrdinalIgnoreCase))
                    return;

                Debounce(ref _agDebounce, 2500, async () =>
                {
                    if ((DateTime.UtcNow - _lastAgRefreshUtc).TotalSeconds < 5.0) return;
                    var stamp = ComputeDirStamp(agData, "*conversation*");
                    if (stamp == _lastAgFileStamp) return;
                    _lastAgFileStamp = stamp;
                    _lastAgRefreshUtc = DateTime.UtcNow;

                    bool changed = await _state.RefreshConversationsOnlyAsync();
                    if (changed)
                        StampUpdate("Antigravity chats updated");
                });
            });
        }

        // 3. Watch canonical dev\ top category folders for new/cloned/deleted repos (non-recursive!)
        foreach (var rel in new[] { "systems", "web", "academic", Path.Combine("python", "genai") })
        {
            var dir = Path.Combine(_state.Config.DevRoot, rel);
            if (!Directory.Exists(dir)) continue;
            TryAddWatcher(dir, "*", includeSubdirs: false, (_, _) =>
                Debounce(ref _devDebounce, 1200, async () =>
                {
                    _state.Cache.InvalidatePrefix("workspace.buildcache");
                    await _state.RefreshAllAsync(silent: true);
                    StampUpdate($"Workspace changed ({rel})");
                }),
                NotifyFilters.DirectoryName);
        }
    }

    private static string ComputeDbWriteStamp(string dbPath)
    {
        try
        {
            var parts = new List<string>(2);
            foreach (var p in new[] { dbPath, dbPath + "-wal" })
            {
                if (File.Exists(p))
                {
                    var fi = new FileInfo(p);
                    parts.Add($"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}");
                }
            }
            return string.Join("|", parts);
        }
        catch { return ""; }
    }

    private static string ComputeDirStamp(string dir, string pattern)
    {
        try
        {
            if (!Directory.Exists(dir)) return "";
            var parts = Directory.EnumerateFiles(dir, pattern)
                .Where(f => !f.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) &&
                            !f.EndsWith("-journal", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Select(f =>
                {
                    var fi = new FileInfo(f);
                    return $"{Path.GetFileName(f)}:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
                });
            return string.Join("|", parts);
        }
        catch { return ""; }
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
        var previous = Interlocked.Exchange(ref slot, null);
        if (previous is not null)
        {
            try { previous.Cancel(); } catch { }
            try { previous.Dispose(); } catch { }
        }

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
        CancelAndDispose(ref _mlDebounce);
        CancelAndDispose(ref _agDebounce);
        CancelAndDispose(ref _devDebounce);
        foreach (var w in _watchers)
        {
            try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
        }
        _watchers.Clear();
    }

    private static void CancelAndDispose(ref CancellationTokenSource? cts)
    {
        var prev = Interlocked.Exchange(ref cts, null);
        if (prev is null) return;
        try { prev.Cancel(); } catch { }
        try { prev.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _telemetryTimer.Stop();
        StopWatchers();
    }
}
