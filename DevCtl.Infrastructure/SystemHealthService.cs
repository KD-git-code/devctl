using System.Runtime.InteropServices;
using DevCtl.Core.Models;
using DevCtl.Core.Platform;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Integrations;
using DevCtl.Infrastructure.Persistence;

namespace DevCtl.Infrastructure;

public sealed class OsStorageProvider : IStorageProvider
{
    private const double Gb = 1024.0 * 1024.0 * 1024.0;
    private const long MinRealDriveBytes = 1024L * 1024L * 1024L; // Filter out tiny EFI/recovery/virtual mounts (< 1 GB)

    public IReadOnlyList<DriveHealth> GetFixedDrives()
    {
        var list = new List<DriveHealth>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady || d.DriveType != DriveType.Fixed || d.TotalSize < MinRealDriveBytes)
                        continue;

                    if (OperatingSystem.IsLinux())
                    {
                        var fmt = "";
                        try { fmt = d.DriveFormat ?? ""; } catch { }
                        if (PlatformEnv.IsVirtualLinuxMount(d.Name, fmt))
                            continue;
                    }

                    var total = Math.Round(d.TotalSize / Gb, 1);
                    var free = Math.Round(d.AvailableFreeSpace / Gb, 1);
                    var usedPct = total > 0 ? Math.Round(100.0 * (total - free) / total, 1) : 0;
                    var root = d.Name.Length > 1 ? d.Name.TrimEnd('\\', '/') : d.Name;
                    if (!seenRoots.Add(root)) continue;

                    var label = "";
                    try { label = (d.VolumeLabel ?? "").Trim(); } catch { }
                    if (OperatingSystem.IsLinux() && string.Equals(label, root, StringComparison.Ordinal))
                        label = "";

                    list.Add(new DriveHealth(root, total, free, usedPct, label));
                }
                catch { }
            }
        }
        catch { }
        return list;
    }
}

public sealed class NvidiaSmiGpuProvider : IGpuProvider
{
    public async Task<GpuHealth> ProbeAsync(CancellationToken ct = default)
    {
        if (ProcessRunner.FindOnPath("nvidia-smi") is not null)
        {
            var smi = await ProcessRunner.RunAsync(
                "nvidia-smi",
                new[] { "--query-gpu=name,memory.used,memory.total,temperature.gpu,utilization.gpu", "--format=csv,noheader,nounits" },
                timeoutMs: 3000,
                ct: ct).ConfigureAwait(false);

            if (smi.Ok && !string.IsNullOrWhiteSpace(smi.StdOut))
            {
                var line = smi.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                var parts = line.Split(',').Select(p => p.Trim()).ToArray();
                if (parts.Length >= 5)
                {
                    int.TryParse(parts[1], out var used);
                    int.TryParse(parts[2], out var total);
                    int.TryParse(parts[3], out var temp);
                    int.TryParse(parts[4], out var util);
                    return new GpuHealth(true, parts[0], used, total, temp, util);
                }
            }
        }

        // Linux AMD/Intel DRM sysfs fallback (zero external dependencies)
        if (OperatingSystem.IsLinux())
        {
            var drmGpu = TryProbeLinuxDrmGpu();
            if (drmGpu is not null) return drmGpu;
        }

        return new GpuHealth(false, "Integrated / No Discrete GPU", 0, 0, 0, 0);
    }

    private static GpuHealth? TryProbeLinuxDrmGpu()
    {
        try
        {
            if (!Directory.Exists("/sys/class/drm")) return null;
            foreach (var cardDir in Directory.EnumerateDirectories("/sys/class/drm", "card*"))
            {
                var busyFile = Path.Combine(cardDir, "device", "gpu_busy_percent");
                if (!File.Exists(busyFile)) continue;
                int.TryParse(File.ReadAllText(busyFile).Trim(), out var util);
                int usedMb = 0, totalMb = 0;
                var vramUsedFile = Path.Combine(cardDir, "device", "mem_info_vram_used");
                var vramTotalFile = Path.Combine(cardDir, "device", "mem_info_vram_total");
                if (File.Exists(vramUsedFile) && long.TryParse(File.ReadAllText(vramUsedFile).Trim(), out var uBytes))
                    usedMb = (int)(uBytes / (1024 * 1024));
                if (File.Exists(vramTotalFile) && long.TryParse(File.ReadAllText(vramTotalFile).Trim(), out var tBytes))
                    totalMb = (int)(tBytes / (1024 * 1024));
                return new GpuHealth(true, $"Linux DRM ({Path.GetFileName(cardDir)})", usedMb, totalMb, 0, util);
            }
        }
        catch { }
        return null;
    }
}

public sealed class SystemHealthService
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

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    private readonly DevCtlConfig _config;
    private readonly IStorageProvider _storageProvider;
    private readonly IGpuProvider _gpuProvider;
    private readonly DevCtlDb? _db;

    public SystemHealthService(
        DevCtlConfig config,
        IStorageProvider? storageProvider = null,
        IGpuProvider? gpuProvider = null,
        DevCtlDb? db = null)
    {
        _config = config;
        _storageProvider = storageProvider ?? new OsStorageProvider();
        _gpuProvider = gpuProvider ?? new NvidiaSmiGpuProvider();
        _db = db;
    }

    public static PlatformMemorySnapshot ReadSystemMemory()
    {
        if (OperatingSystem.IsWindows())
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
            return new PlatformMemorySnapshot(ramUsed, ramTotal, ramPct, commitUsed, commitTotal, commitPct);
        }

        if (OperatingSystem.IsLinux() && File.Exists("/proc/meminfo"))
        {
            try { return PlatformEnv.ParseLinuxProcMemInfo(File.ReadAllText("/proc/meminfo")); }
            catch { }
        }

        return new PlatformMemorySnapshot(0, 0, 0, 0, 0, 0);
    }

    public async Task<SystemHealthSnapshot> CaptureAsync(
        IReadOnlyList<ProjectInfo>? projects = null,
        CancellationToken ct = default)
    {
        var mem = ReadSystemMemory();
        var drives = _storageProvider.GetFixedDrives();
        var gpu = await _gpuProvider.ProbeAsync(ct).ConfigureAwait(false);
        var checks = BuildDoctorChecks(mem.RamTotalGb, mem.RamUsedPercent, mem.CommitUsedPercent, drives, gpu, projects);

        return new SystemHealthSnapshot(
            CapturedAtLocal: DateTime.Now,
            RamUsedGb: mem.RamUsedGb,
            RamTotalGb: mem.RamTotalGb,
            RamUsedPercent: mem.RamUsedPercent,
            CommitUsedGb: mem.CommitUsedGb,
            CommitTotalGb: mem.CommitTotalGb,
            CommitUsedPercent: mem.CommitUsedPercent,
            Drives: drives,
            Gpu: gpu,
            Checks: checks,
            MachineName: Environment.MachineName
        );
    }

    private List<DoctorCheckResult> BuildDoctorChecks(
        double ramTotalGb,
        double ramPct,
        double commitPct,
        IReadOnlyList<DriveHealth> drives,
        GpuHealth gpu,
        IReadOnlyList<ProjectInfo>? projects)
    {
        var checks = new List<DoctorCheckResult>();
        bool useGsw = _db?.GetGitIdentityMode() != GitIdentityMode.NativeGcm;
        bool obsidianEnabled = _db is null || _db.IsConnectorEnabled(ConnectorIds.Obsidian, Directory.Exists(_config.VaultsRoot));
        bool agEnabled = _db is null || _db.IsConnectorEnabled(ConnectorIds.Antigravity, Directory.Exists(_config.AntigravityDataDir));

        // 1. Dynamic RAM & Commit thresholds scaled to actual installed RAM
        double warnAt = ramTotalGb <= 16.5 ? 75.0 : 82.0;
        double failAt = ramTotalGb <= 16.5 ? 85.0 : 90.0;
        checks.Add(new DoctorCheckResult(
            "Resources",
            "Physical RAM",
            ramPct >= failAt ? DoctorSeverity.Fail : ramPct >= warnAt ? DoctorSeverity.Warn : DoctorSeverity.Pass,
            $"{ramPct:F1}% used (Commit {commitPct:F1}%)",
            ramPct >= failAt
                ? $"High memory pressure on {ramTotalGb:F0} GB RAM — close idle browsers or heavy builds."
                : ramPct >= warnAt
                    ? $"Elevated RAM usage on {ramTotalGb:F0} GB machine — monitor idle apps."
                    : $"Healthy memory headroom ({ramTotalGb:F0} GB total)."
        ));

        // 2. Dynamic Fixed Storage Drives (supports 1, 2, 3, or N partitions seamlessly)
        foreach (var d in drives)
        {
            var sev = d.FreeGb < 20 || d.UsedPercent >= 92 ? DoctorSeverity.Fail
                : d.FreeGb < 35 || d.UsedPercent >= 85 ? DoctorSeverity.Warn
                : DoctorSeverity.Pass;
            checks.Add(new DoctorCheckResult(
                "Storage",
                d.DisplayLabel,
                sev,
                $"{d.FreeGb:F1} GB free / {d.TotalGb:F1} GB ({d.UsedPercent:F1}% used)",
                sev == DoctorSeverity.Pass ? "Healthy storage headroom." : "Low free space degrades SSD write cache."
            ));
        }

        // 3. Dynamic GPU Status (never warns on integrated / non-NVIDIA machines)
        checks.Add(new DoctorCheckResult(
            "Hardware",
            gpu.Available ? "Discrete GPU" : "Graphics",
            DoctorSeverity.Pass,
            gpu.Available
                ? $"{gpu.Name} ({gpu.MemoryUsedMb}/{gpu.MemoryTotalMb} MiB, {gpu.TemperatureC}°C)"
                : "Integrated / CPU-only workstation (no NVIDIA GPU detected)",
            gpu.Available ? $"GPU utilization: {gpu.UtilizationPercent}%" : "Discrete GPU telemetry inactive."
        ));

        // 4. Python & Shared Workspace .venv (uses configured _config.DevRoot & OS-neutral layout)
        var pyExe = ProcessRunner.FindOnPath("python") ?? ProcessRunner.FindOnPath("python3");
        bool pyIsStoreStub = OperatingSystem.IsWindows() && pyExe is not null && pyExe.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase);
        checks.Add(new DoctorCheckResult(
            "Python",
            "PATH python resolution",
            pyExe is null ? DoctorSeverity.Warn : pyIsStoreStub ? DoctorSeverity.Fail : DoctorSeverity.Pass,
            pyExe ?? "python not found on PATH (optional)",
            pyIsStoreStub ? "WindowsApps stub is shadowing Python!" : "Resolves cleanly."
        ));

        var devVenvPy = PlatformEnv.GetVenvPythonPath(Path.Combine(_config.DevRoot, ".venv"));
        bool hasSharedVenv = File.Exists(devVenvPy);
        checks.Add(new DoctorCheckResult(
            "Python",
            "Shared Workspace .venv",
            hasSharedVenv ? DoctorSeverity.Pass : DoctorSeverity.Warn,
            hasSharedVenv ? devVenvPy : $"No shared .venv at {Path.Combine(_config.DevRoot, ".venv")} (using local venvs or none)",
            "Optional uv-managed shared Python environment for workspace repositories."
        ));

        // 5. Core vs Optional CLI Toolchain
        var coreTools = OperatingSystem.IsWindows()
            ? new[] { "git", "pwsh", "uv", "dotnet" }
            : new[] { "git", "dotnet" };
        var missingCore = coreTools.Where(t => ProcessRunner.FindOnPath(t) is null).ToList();
        var optionalTools = new[] { "gh", "ruff", "prek", "delta", "rg", "zoxide", "just", "gsw", "mlbridge", "uv" };
        var presentOpt = optionalTools.Count(t => ProcessRunner.FindOnPath(t) is not null);
        checks.Add(new DoctorCheckResult(
            "Toolchain",
            "CLI Toolchain",
            missingCore.Count == 0 ? DoctorSeverity.Pass : DoctorSeverity.Warn,
            missingCore.Count == 0
                ? $"Core tools ready ({coreTools.Length}/{coreTools.Length}) · {presentOpt}/{optionalTools.Length} optional utilities"
                : $"Missing core tools: {string.Join(", ", missingCore)}",
            $"Core: {string.Join(", ", coreTools)} | Optional: {string.Join(", ", optionalTools)}"
        ));

        // 6. PATH Hygiene (Windows User PATH registry OR POSIX Process PATH)
        var rawPath = OperatingSystem.IsWindows()
            ? Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? ""
            : Environment.GetEnvironmentVariable("PATH") ?? "";
        var deadEntries = rawPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(e => !Directory.Exists(e))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        checks.Add(new DoctorCheckResult(
            "Toolchain",
            OperatingSystem.IsWindows() ? "User PATH Integrity" : "PATH Integrity",
            deadEntries.Count == 0 ? DoctorSeverity.Pass : DoctorSeverity.Warn,
            deadEntries.Count == 0 ? "0 missing PATH entries" : $"{deadEntries.Count} dead PATH entries",
            string.Join(" | ", deadEntries)
        ));

        // 7. Optional Obsidian Vaults Connector
        if (obsidianEnabled)
        {
            bool vaultsOk = Directory.Exists(_config.VaultsRoot);
            int vaultCount = vaultsOk ? Directory.GetDirectories(_config.VaultsRoot).Length : 0;
            checks.Add(new DoctorCheckResult(
                "Knowledge",
                "Local Obsidian Vaults",
                vaultsOk ? DoctorSeverity.Pass : DoctorSeverity.Warn,
                vaultsOk ? $"{vaultCount} vault folder(s) verified at {_config.VaultsRoot}" : $"Vault folder not found: {_config.VaultsRoot}",
                "Keep Obsidian vaults outside cloud-sync lock folders."
            ));
        }

        // 8. Optional Antigravity Connector
        if (agEnabled)
        {
            var geminiMd = Path.Combine(_config.AntigravityConfigDir, "GEMINI.md");
            var skillsDir = Path.Combine(_config.AntigravityConfigDir, "skills");
            int skillCount = Directory.Exists(skillsDir) ? Directory.GetDirectories(skillsDir).Length : 0;
            checks.Add(new DoctorCheckResult(
                "Antigravity",
                "Global Rules & Skills",
                File.Exists(geminiMd) ? DoctorSeverity.Pass : DoctorSeverity.Warn,
                $"GEMINI.md={(File.Exists(geminiMd) ? "present" : "missing")} · {skillCount} custom skill(s)",
                geminiMd
            ));
        }

        // 9. Repo Governance Summary
        if (projects is { Count: > 0 })
        {
            var active = projects.Where(p => !p.IsArchived).ToList();
            var archivedCount = projects.Count - active.Count;
            var archivedNote = archivedCount > 0 ? $" ({archivedCount} archived ignored)" : "";

            if (useGsw)
            {
                var mismatches = active.Where(p => p.Git.IdentityStatus == GitIdentityStatus.Mismatch).Select(p => p.Name).ToList();
                checks.Add(new DoctorCheckResult(
                    "Git Hygiene",
                    "Git Account Consistency (gsw)",
                    mismatches.Count == 0 ? DoctorSeverity.Pass : DoctorSeverity.Fail,
                    mismatches.Count == 0
                        ? $"0 identity mismatches across {active.Count} active repos{archivedNote}"
                        : $"Mismatch in: {string.Join(", ", mismatches)}",
                    mismatches.Count > 0
                        ? "Use `gsw <profile>` or Settings → Clusters & Accounts → Pin All Unpinned Repos."
                        : "All active repos match their configured gsw profiles."
                ));
            }
            else
            {
                checks.Add(new DoctorCheckResult(
                    "Git Hygiene",
                    "Git Identity Mode",
                    DoctorSeverity.Pass,
                    $"Native Git Credential Manager (GCM) active across {active.Count} repos",
                    "gsw profile enforcement opted out in Settings."
                ));
            }

            var noGit = active.Where(p => !p.Git.IsGitRepo).Select(p => p.Name).ToList();
            if (noGit.Count > 0)
            {
                checks.Add(new DoctorCheckResult(
                    "Git Hygiene",
                    "Unversioned Projects",
                    DoctorSeverity.Warn,
                    $"{noGit.Count} active folder(s) without .git: {string.Join(", ", noGit)}",
                    "Initialize Git when ready, or archive retired folders in DevCtl."
                ));
            }
        }

        return checks;
    }
}
