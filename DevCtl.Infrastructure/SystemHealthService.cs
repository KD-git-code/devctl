using System.Runtime.InteropServices;
using DevCtl.Core.Models;
using DevCtl.Infrastructure.Execution;

namespace DevCtl.Infrastructure;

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

    public SystemHealthService(DevCtlConfig config)
    {
        _config = config;
    }

    public async Task<SystemHealthSnapshot> CaptureAsync(
        IReadOnlyList<ProjectInfo>? projects = null,
        CancellationToken ct = default)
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

        var drives = DriveInfo.GetDrives()
            .Where(d => d.IsReady && d.DriveType == DriveType.Fixed)
            .Select(d =>
            {
                var total = Math.Round(d.TotalSize / gb, 1);
                var free = Math.Round(d.AvailableFreeSpace / gb, 1);
                var usedPct = total > 0 ? Math.Round(100.0 * (total - free) / total, 1) : 0;
                return new DriveHealth(d.Name.TrimEnd('\\'), total, free, usedPct);
            })
            .ToList();

        var gpu = await ProbeGpuAsync(ct).ConfigureAwait(false);
        var checks = BuildDoctorChecks(ramPct, commitPct, drives, gpu, projects);

        return new SystemHealthSnapshot(
            CapturedAtLocal: DateTime.Now,
            RamUsedGb: ramUsed,
            RamTotalGb: ramTotal,
            RamUsedPercent: ramPct,
            CommitUsedGb: commitUsed,
            CommitTotalGb: commitTotal,
            CommitUsedPercent: commitPct,
            Drives: drives,
            Gpu: gpu,
            Checks: checks
        );
    }

    private static async Task<GpuHealth> ProbeGpuAsync(CancellationToken ct)
    {
        var smi = await ProcessRunner.RunAsync(
            "nvidia-smi",
            new[] { "--query-gpu=name,memory.used,memory.total,temperature.gpu,utilization.gpu", "--format=csv,noheader,nounits" },
            timeoutMs: 3000,
            ct: ct).ConfigureAwait(false);

        if (!smi.Ok || string.IsNullOrWhiteSpace(smi.StdOut))
            return new GpuHealth(false, "Unavailable", 0, 0, 0, 0);

        var line = smi.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var parts = line.Split(',').Select(p => p.Trim()).ToArray();
        if (parts.Length < 5)
            return new GpuHealth(false, "Parse error", 0, 0, 0, 0);

        int.TryParse(parts[1], out var used);
        int.TryParse(parts[2], out var total);
        int.TryParse(parts[3], out var temp);
        int.TryParse(parts[4], out var util);
        return new GpuHealth(true, parts[0], used, total, temp, util);
    }

    private List<DoctorCheckResult> BuildDoctorChecks(
        double ramPct,
        double commitPct,
        IReadOnlyList<DriveHealth> drives,
        GpuHealth gpu,
        IReadOnlyList<ProjectInfo>? projects)
    {
        var checks = new List<DoctorCheckResult>();

        // 1. RAM & Commit
        checks.Add(new DoctorCheckResult(
            "Resources",
            "Physical RAM",
            ramPct >= 85 ? DoctorSeverity.Fail : ramPct >= 75 ? DoctorSeverity.Warn : DoctorSeverity.Pass,
            $"{ramPct:F1}% used (Commit {commitPct:F1}%)",
            ramPct >= 85
                ? "Close idle Chromium/Electron apps to avoid heavy paging on 16 GB RAM."
                : ramPct >= 75
                    ? "Elevated RAM usage on 16 GB laptop — monitor idle browser/Electron apps."
                    : "Healthy memory headroom."
        ));

        // 2. Drive Space
        foreach (var d in drives)
        {
            var sev = d.FreeGb < 25 ? DoctorSeverity.Fail : d.FreeGb < 40 ? DoctorSeverity.Warn : DoctorSeverity.Pass;
            checks.Add(new DoctorCheckResult(
                "Storage",
                $"Drive {d.DriveLetter}",
                sev,
                $"{d.FreeGb:F1} GB free / {d.TotalGb:F1} GB ({d.UsedPercent:F1}% used)",
                sev == DoctorSeverity.Pass ? "Healthy SSD headroom." : "Low free space degrades NVMe write cache."
            ));
        }

        // 3. GPU
        checks.Add(new DoctorCheckResult(
            "Hardware",
            "NVIDIA GPU",
            gpu.Available ? DoctorSeverity.Pass : DoctorSeverity.Warn,
            gpu.Available ? $"{gpu.Name} ({gpu.MemoryUsedMb}/{gpu.MemoryTotalMb} MiB, {gpu.TemperatureC}°C)" : "nvidia-smi not detected",
            gpu.Available ? $"GPU utilization: {gpu.UtilizationPercent}%" : "Check NVIDIA driver."
        ));

        // 4. Python & Universal Dev .venv
        var pyExe = ProcessRunner.FindOnPath("python");
        bool pyIsStoreStub = pyExe is not null && pyExe.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase);
        checks.Add(new DoctorCheckResult(
            "Python",
            "PATH python resolution",
            pyExe is null ? DoctorSeverity.Fail : pyIsStoreStub ? DoctorSeverity.Fail : DoctorSeverity.Pass,
            pyExe ?? "python not found on PATH",
            pyIsStoreStub ? "WindowsApps stub is shadowing Python!" : "Resolves cleanly."
        ));

        var devVenvPy = Path.Combine(_config.DevRoot, ".venv", "Scripts", "python.exe");
        checks.Add(new DoctorCheckResult(
            "Python",
            "Universal dev .venv",
            File.Exists(devVenvPy) ? DoctorSeverity.Pass : DoctorSeverity.Fail,
            File.Exists(devVenvPy) ? devVenvPy : "Missing C:\\Users\\Hp\\dev\\.venv",
            "Shared uv-managed Python environment for dev projects."
        ));

        // 5. Essential Tooling
        var requiredTools = new[] { "pwsh", "uv", "git", "gh", "dotnet", "ruff", "prek", "nbstripout", "gsw", "mlbridge", "rg", "zoxide", "just", "delta" };
        var missingTools = requiredTools.Where(t => ProcessRunner.FindOnPath(t) is null).ToList();
        checks.Add(new DoctorCheckResult(
            "Toolchain",
            "Core CLI Suite",
            missingTools.Count == 0 ? DoctorSeverity.Pass : DoctorSeverity.Warn,
            missingTools.Count == 0 ? $"All {requiredTools.Length} core CLI tools found on PATH" : $"Missing: {string.Join(", ", missingTools)}",
            string.Join(", ", requiredTools)
        ));

        // 6. PATH Hygiene (dead entries check)
        var userPath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? "";
        var deadEntries = userPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(e => !Directory.Exists(e))
            .ToList();
        checks.Add(new DoctorCheckResult(
            "Toolchain",
            "User PATH Integrity",
            deadEntries.Count == 0 ? DoctorSeverity.Pass : DoctorSeverity.Warn,
            deadEntries.Count == 0 ? "0 missing User PATH entries" : $"{deadEntries.Count} dead User PATH entries",
            string.Join(" | ", deadEntries)
        ));

        // 7. Obsidian Vaults Outside OneDrive
        var resVault = Path.Combine(_config.VaultsRoot, "Research");
        var imbVault = Path.Combine(_config.VaultsRoot, "Imbalance");
        bool vaultsOk = Directory.Exists(resVault) && Directory.Exists(imbVault);
        checks.Add(new DoctorCheckResult(
            "Knowledge",
            "Local Obsidian Vaults",
            vaultsOk ? DoctorSeverity.Pass : DoctorSeverity.Warn,
            vaultsOk ? $"Research & Imbalance verified at {_config.VaultsRoot}" : $"Expected vaults under {_config.VaultsRoot}",
            "Outside OneDrive to prevent workspace.json sync locks."
        ));

        // 8. Global GEMINI.md & Skills
        var geminiMd = Path.Combine(_config.AntigravityConfigDir, "GEMINI.md");
        var skillsDir = Path.Combine(_config.AntigravityConfigDir, "skills");
        int skillCount = Directory.Exists(skillsDir) ? Directory.GetDirectories(skillsDir).Length : 0;
        checks.Add(new DoctorCheckResult(
            "Antigravity",
            "Global Rules & Skills",
            File.Exists(geminiMd) && skillCount >= 3 ? DoctorSeverity.Pass : DoctorSeverity.Warn,
            $"GEMINI.md={(File.Exists(geminiMd) ? "present" : "missing")} · {skillCount} custom skills",
            geminiMd
        ));

        // 9. Repo Governance Summary (excluding archived/retired projects)
        if (projects is { Count: > 0 })
        {
            var active = projects.Where(p => !p.IsArchived).ToList();
            var archivedCount = projects.Count - active.Count;
            var archivedNote = archivedCount > 0 ? $" ({archivedCount} archived project(s) ignored)" : "";

            var mismatches = active.Where(p => p.Git.IdentityStatus == GitIdentityStatus.Mismatch).Select(p => p.Name).ToList();
            checks.Add(new DoctorCheckResult(
                "Git Hygiene",
                "Git Account Consistency",
                mismatches.Count == 0 ? DoctorSeverity.Pass : DoctorSeverity.Fail,
                mismatches.Count == 0
                    ? $"0 identity mismatches across {active.Count} active repos{archivedNote}"
                    : $"Mismatch in: {string.Join(", ", mismatches)}",
                mismatches.Count > 0
                    ? "Use `gsw personal` or `gsw academic` (or click Switch ID in DevCtl)."
                    : "All active personal/academic repos match their remotes."
            ));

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
