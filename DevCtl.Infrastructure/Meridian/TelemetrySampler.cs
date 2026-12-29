using System.Diagnostics;
using System.Runtime.InteropServices;
using DevCtl.Core.Models;
using DevCtl.Core.Platform;
using DevCtl.Infrastructure.Execution;

namespace DevCtl.Infrastructure.Meridian;

/// <summary>
/// Cross-platform ultra-lightweight telemetry sampler:
/// Windows: native Win32 GlobalMemoryStatusEx + GetSystemTimes.
/// Linux: pure managed /proc/meminfo + /proc/stat + /sys/class/drm (zero P/Invoke!).
/// Throttles nvidia-smi so discrete GPUs stay in D3 standby.
/// </summary>
public sealed class TelemetrySampler
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private PlatformCpuTicks? _prevLinuxCpu;
    private bool _hasPrevCpu;
    private DateTime _lastGpuProbeUtc = DateTime.MinValue;
    private (int Used, int Total, int Temp, int Util, bool Active) _cachedGpu = (0, 0, 0, 0, false);

    public async Task<TelemetrySample> SampleAsync(bool allowGpuProbe = false, CancellationToken ct = default)
    {
        var mem = SystemHealthService.ReadSystemMemory();
        var cpuPct = SampleCpuPercent();

        // Throttle nvidia-smi to at most once every 9 seconds when enabled (preserves Optimus D3 sleep)
        if (allowGpuProbe && (DateTime.UtcNow - _lastGpuProbeUtc).TotalSeconds >= 9)
        {
            _lastGpuProbeUtc = DateTime.UtcNow;
            var gpu = await new NvidiaSmiGpuProvider().ProbeAsync(ct).ConfigureAwait(false);
            if (gpu.Available)
            {
                bool active = gpu.MemoryUsedMb > 64 || gpu.UtilizationPercent > 0 || gpu.TemperatureC > 0;
                _cachedGpu = (gpu.MemoryUsedMb, gpu.MemoryTotalMb, gpu.TemperatureC, gpu.UtilizationPercent, active);
            }
        }

        return new TelemetrySample(
            TimestampLocal: DateTime.Now,
            RamPercent: mem.RamUsedPercent,
            RamUsedGb: mem.RamUsedGb,
            RamTotalGb: mem.RamTotalGb,
            CommitPercent: mem.CommitUsedPercent,
            CpuPercent: cpuPct,
            GpuVramUsedMb: _cachedGpu.Used,
            GpuVramTotalMb: _cachedGpu.Total,
            GpuTempC: _cachedGpu.Temp,
            GpuUtilPercent: _cachedGpu.Util,
            GpuActive: _cachedGpu.Active);
    }

    private double SampleCpuPercent()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                if (!File.Exists("/proc/stat")) return 0;
                var curr = PlatformEnv.ParseLinuxProcStatCpu(File.ReadAllText("/proc/stat"));
                if (curr is null) return 0;
                if (_prevLinuxCpu is null)
                {
                    _prevLinuxCpu = curr;
                    return 0;
                }
                var pct = PlatformEnv.ComputeCpuDeltaPercent(_prevLinuxCpu, curr);
                _prevLinuxCpu = curr;
                return pct;
            }
            catch { return 0; }
        }

        if (!OperatingSystem.IsWindows()) return 0;

        if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            return 0;

        var idle = idleFt.ToUInt64();
        var kernel = kernelFt.ToUInt64();
        var user = userFt.ToUInt64();

        if (!_hasPrevCpu)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasPrevCpu = true;
            return 0;
        }

        var dIdle = idle - _prevIdle;
        var dKernel = kernel - _prevKernel;
        var dUser = user - _prevUser;
        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        var total = dKernel + dUser;
        if (total == 0) return 0;
        var busy = total > dIdle ? total - dIdle : 0;
        return Math.Round(Math.Clamp(100.0 * busy / total, 0, 100), 1);
    }

    public static IReadOnlyList<ProcessRamGroup> GetTopRamProcesses(int count = 6)
    {
        var map = new Dictionary<string, (int Count, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    var name = proc.ProcessName;
                    var ws = proc.WorkingSet64;
                    if (map.TryGetValue(name, out var prev))
                        map[name] = (prev.Count + 1, prev.Bytes + ws);
                    else
                        map[name] = (1, ws);
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch { }

        return map
            .Select(kv => new ProcessRamGroup(kv.Key, kv.Value.Count, Math.Round(kv.Value.Bytes / (1024.0 * 1024.0), 0)))
            .OrderByDescending(g => g.WorkingSetMb)
            .Take(count)
            .ToList();
    }
}
