namespace DevCtl.Core.Platform;

/// <summary>
/// Cross-platform OS memory readout returned by Windows GlobalMemoryStatusEx or Linux /proc/meminfo.
/// </summary>
public sealed record PlatformMemorySnapshot(
    double RamUsedGb,
    double RamTotalGb,
    double RamUsedPercent,
    double CommitUsedGb,
    double CommitTotalGb,
    double CommitUsedPercent
);

/// <summary>
/// Cross-platform OS CPU tick snapshot (Windows GetSystemTimes or Linux /proc/stat).
/// </summary>
public sealed record PlatformCpuTicks(ulong IdleTicks, ulong TotalTicks);

/// <summary>
/// OS-neutral platform conventions, virtual-environment path layout, XDG directories,
/// and deterministic Linux /proc parsers shared cleanly across Windows and Linux targets (.NET 10).
/// </summary>
public static class PlatformEnv
{
    public static bool IsWindows => OperatingSystem.IsWindows();
    public static bool IsLinux => OperatingSystem.IsLinux();
    public static bool IsMacOS => OperatingSystem.IsMacOS();

    public static string OsDisplayLabel => IsWindows ? "Windows"
        : IsLinux ? "Linux"
        : IsMacOS ? "macOS" : "POSIX";

    /// <summary>
    /// Resolves DevCtl's persistent app-data directory:
    /// 1) DEVCTL_DATA_DIR override (for clean-profile testing),
    /// 2) Windows: %LOCALAPPDATA%\DevCtl,
    /// 3) Linux: $XDG_DATA_HOME/devctl or ~/.local/share/devctl,
    /// 4) macOS: ~/Library/Application Support/DevCtl.
    /// </summary>
    public static string ResolveDataDirectory(
        string? envDataDirOverride = null,
        bool? forceLinux = null,
        string? xdgDataHome = null,
        string? homeOverride = null)
    {
        var envOverride = envDataDirOverride ?? Environment.GetEnvironmentVariable("DEVCTL_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envOverride))
            return Path.GetFullPath(envOverride.Trim());

        bool asLinux = forceLinux ?? IsLinux;
        if (asLinux)
        {
            var xdg = xdgDataHome ?? Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (!string.IsNullOrWhiteSpace(xdg))
                return Path.Combine(xdg.Trim(), "devctl");

            var home = homeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, ".local", "share", "devctl");
        }

        if (IsMacOS && forceLinux != true)
        {
            var home = homeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, "Library", "Application Support", "DevCtl");
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DevCtl");
    }

    /// <summary>
    /// Resolves the Python executable inside a virtual environment (.venv):
    /// Windows: {venvRoot}\Scripts\python.exe, POSIX: {venvRoot}/bin/python (or python3).
    /// </summary>
    public static string GetVenvPythonPath(string venvRoot, bool? forceWindows = null)
    {
        bool win = forceWindows ?? IsWindows;
        if (win)
            return Path.Combine(venvRoot, "Scripts", "python.exe");

        var py = Path.Combine(venvRoot, "bin", "python");
        if (File.Exists(py)) return py;
        var py3 = Path.Combine(venvRoot, "bin", "python3");
        return File.Exists(py3) ? py3 : py;
    }

    /// <summary>
    /// Resolves site-packages inside a virtual environment (.venv):
    /// Windows: {venvRoot}\Lib\site-packages, POSIX: {venvRoot}/lib/pythonX.Y/site-packages.
    /// </summary>
    public static string GetVenvSitePackagesDir(string venvRoot, bool? forceWindows = null)
    {
        bool win = forceWindows ?? IsWindows;
        if (win)
            return Path.Combine(venvRoot, "Lib", "site-packages");

        var libDir = Path.Combine(venvRoot, "lib");
        if (Directory.Exists(libDir))
        {
            try
            {
                var pyDir = Directory.EnumerateDirectories(libDir, "python*", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (!string.IsNullOrEmpty(pyDir))
                    return Path.Combine(pyDir, "site-packages");
            }
            catch { }
        }
        return Path.Combine(venvRoot, "lib", "python3", "site-packages");
    }

    /// <summary>
    /// Resolves uv's global tools directory across Windows (%APPDATA%\uv\tools) and Linux (~/.local/share/uv/tools).
    /// </summary>
    public static string GetUvToolsDirectory(bool? forceLinux = null, string? xdgDataHome = null, string? homeOverride = null)
    {
        bool asLinux = forceLinux ?? IsLinux;
        if (asLinux || IsMacOS)
        {
            var xdg = xdgDataHome ?? Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (!string.IsNullOrWhiteSpace(xdg))
                return Path.Combine(xdg.Trim(), "uv", "tools");
            var home = homeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, ".local", "share", "uv", "tools");
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "uv", "tools");
    }

    /// <summary>
    /// Returns true if a Linux mount point or filesystem format is virtual/pseudo-storage that should be
    /// hidden from physical disk gauges (tmpfs, squashfs, overlay, /snap/*, /boot/*, /run/*).
    /// </summary>
    public static bool IsVirtualLinuxMount(string mountPoint, string driveFormat)
    {
        var fmt = (driveFormat ?? "").Trim().ToLowerInvariant();
        if (fmt is "tmpfs" or "devtmpfs" or "squashfs" or "overlay" or "proc" or "sysfs"
            or "cgroup" or "cgroup2" or "debugfs" or "tracefs" or "securityfs" or "pstore"
            or "efivarfs" or "mqueue" or "hugetlbfs" or "fusectl" or "autofs" or "ramfs")
            return true;

        var mp = (mountPoint ?? "").Trim().Replace('\\', '/');
        if (mp.StartsWith("/snap/", StringComparison.Ordinal) ||
            mp.Equals("/snap", StringComparison.Ordinal) ||
            mp.StartsWith("/boot", StringComparison.Ordinal) ||
            mp.StartsWith("/run", StringComparison.Ordinal) ||
            mp.StartsWith("/dev", StringComparison.Ordinal) ||
            mp.StartsWith("/proc", StringComparison.Ordinal) ||
            mp.StartsWith("/sys", StringComparison.Ordinal))
            return true;

        return false;
    }

    /// <summary>
    /// Pure managed parser for Linux /proc/meminfo (zero P/Invoke, deterministic & unit-testable on any OS).
    /// </summary>
    public static PlatformMemorySnapshot ParseLinuxProcMemInfo(string procMemInfoContent)
    {
        ulong memTotalKb = 0, memAvailKb = 0, memFreeKb = 0, buffersKb = 0, cachedKb = 0;
        ulong swapTotalKb = 0, swapFreeKb = 0;

        foreach (var rawLine in (procMemInfoContent ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = rawLine.IndexOf(':');
            if (colon <= 0) continue;
            var key = rawLine[..colon].Trim();
            var rest = rawLine[(colon + 1)..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (rest.Length == 0 || !ulong.TryParse(rest[0], out var kb)) continue;

            switch (key)
            {
                case "MemTotal": memTotalKb = kb; break;
                case "MemAvailable": memAvailKb = kb; break;
                case "MemFree": memFreeKb = kb; break;
                case "Buffers": buffersKb = kb; break;
                case "Cached": cachedKb = kb; break;
                case "SwapTotal": swapTotalKb = kb; break;
                case "SwapFree": swapFreeKb = kb; break;
            }
        }

        if (memAvailKb == 0)
            memAvailKb = memFreeKb + buffersKb + cachedKb;

        const double kbPerGb = 1024.0 * 1024.0;
        double ramTotal = Math.Round(memTotalKb / kbPerGb, 2);
        double ramUsed = Math.Round(Math.Max(0, (double)(memTotalKb > memAvailKb ? memTotalKb - memAvailKb : 0)) / kbPerGb, 2);
        double ramPct = ramTotal > 0 ? Math.Round(100.0 * ramUsed / ramTotal, 1) : 0;

        ulong commitTotalKb = memTotalKb + swapTotalKb;
        ulong commitFreeKb = memAvailKb + swapFreeKb;
        double commitTotal = Math.Round(commitTotalKb / kbPerGb, 2);
        double commitUsed = Math.Round(Math.Max(0, (double)(commitTotalKb > commitFreeKb ? commitTotalKb - commitFreeKb : 0)) / kbPerGb, 2);
        double commitPct = commitTotal > 0 ? Math.Round(100.0 * commitUsed / commitTotal, 1) : 0;

        return new PlatformMemorySnapshot(ramUsed, ramTotal, ramPct, commitUsed, commitTotal, commitPct);
    }

    /// <summary>
    /// Pure managed parser for the aggregate `cpu ` line in Linux /proc/stat.
    /// </summary>
    public static PlatformCpuTicks? ParseLinuxProcStatCpu(string procStatContent)
    {
        foreach (var rawLine in (procStatContent ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!rawLine.StartsWith("cpu ", StringComparison.Ordinal))
                continue;

            var parts = rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5) return null;

            ulong total = 0;
            ulong idle = 0;
            for (int i = 1; i < parts.Length; i++)
            {
                if (!ulong.TryParse(parts[i], out var val)) continue;
                total += val;
                if (i is 4 or 5) // idle + iowait
                    idle += val;
            }
            return new PlatformCpuTicks(idle, total);
        }
        return null;
    }

    public static double ComputeCpuDeltaPercent(PlatformCpuTicks prev, PlatformCpuTicks curr)
    {
        if (curr.TotalTicks <= prev.TotalTicks) return 0;
        var totalDelta = curr.TotalTicks - prev.TotalTicks;
        var idleDelta = curr.IdleTicks >= prev.IdleTicks ? curr.IdleTicks - prev.IdleTicks : 0;
        var busy = totalDelta > idleDelta ? totalDelta - idleDelta : 0;
        return Math.Round(Math.Clamp(100.0 * busy / totalDelta, 0, 100), 1);
    }
}
