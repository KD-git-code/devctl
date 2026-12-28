using System.Diagnostics;
using System.Runtime.InteropServices;
using DevCtl.Core.Models;
using DevCtl.Infrastructure.Execution;

namespace DevCtl.Infrastructure.Meridian;

/// <summary>
/// Ultra-lightweight native Win32 telemetry sampler (GlobalMemoryStatusEx + GetSystemTimes).
/// Zero PowerShell/WMI overhead; throttles nvidia-smi so Optimus RTX 4050 D3 standby stays cool.
/// </summary>
public sealed class TelemetrySampler
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasPrevCpu;
    private DateTime _lastGpuProbeUtc = DateTime.MinValue;
    private (int Used, int Total, int Temp, int Util, bool Active) _cachedGpu = (0, 6144, 0, 0, false);

    public async Task<TelemetrySample> SampleAsync(bool allowGpuProbe = false, CancellationToken ct = default)
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref mem);

        const double gb = 1024.0 * 1024.0 * 1024.0;
        var ramTotal = Math.Round(mem.ullTotalPhys / gb, 2);
        var ramUsed = Math.Round((mem.ullTotalPhys - mem.ullAvailPhys) / gb, 2);
        var ramPct = ramTotal > 0 ? Math.Round(100.0 * ramUsed / ramTotal, 1) : 0;

        var commitTotal = Math.Round(mem.ullTotalPageFile / gb, 2);
        var commitUsed = Math.Round((mem.ullTotalPageFile - mem.ullAvailPageFile) / gb, 2);
        var commitPct = commitTotal > 0 ? Math.Round(100.0 * commitUsed / commitTotal, 1) : 0;

        var cpuPct = SampleCpuPercent();

        // Throttle nvidia-smi to at most once every 9 seconds when enabled (preserves Optimus D3 sleep)
        if (allowGpuProbe && (DateTime.UtcNow - _lastGpuProbeUtc).TotalSeconds >= 9)
        {
            _lastGpuProbeUtc = DateTime.UtcNow;
            var smi = await ProcessRunner.RunAsync(
                "nvidia-smi",
                new[] { "--query-gpu=memory.used,memory.total,temperature.gpu,utilization.gpu", "--format=csv,noheader,nounits" },
                timeoutMs: 2500,
                ct: ct).ConfigureAwait(false);
            if (smi.Ok && !string.IsNullOrWhiteSpace(smi.StdOut))
            {
                var parts = smi.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0]
                    .Split(',').Select(p => p.Trim()).ToArray();
                if (parts.Length >= 4)
                {
                    int.TryParse(parts[0], out var used);
                    int.TryParse(parts[1], out var total);
                    int.TryParse(parts[2], out var temp);
                    int.TryParse(parts[3], out var util);
                    bool active = used > 64 || util > 0 || temp > 0;
                    _cachedGpu = (used, total > 0 ? total : 6144, temp, util, active);
                }
            }
        }

        return new TelemetrySample(
            TimestampLocal: DateTime.Now,
            RamPercent: ramPct,
            RamUsedGb: ramUsed,
            RamTotalGb: ramTotal,
            CommitPercent: commitPct,
            CpuPercent: cpuPct,
            GpuVramUsedMb: _cachedGpu.Used,
            GpuVramTotalMb: _cachedGpu.Total,
            GpuTempC: _cachedGpu.Temp,
            GpuUtilPercent: _cachedGpu.Util,
            GpuActive: _cachedGpu.Active);
    }

    private double SampleCpuPercent()
    {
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
