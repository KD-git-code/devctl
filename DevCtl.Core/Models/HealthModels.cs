namespace DevCtl.Core.Models;

public enum DoctorSeverity
{
    Pass,
    Warn,
    Fail
}

public sealed record DoctorCheckResult(
    string Category,
    string Name,
    DoctorSeverity Severity,
    string Summary,
    string Detail = ""
);

public sealed record DriveHealth(
    string DriveLetter,
    double TotalGb,
    double FreeGb,
    double UsedPercent,
    string VolumeLabel = ""
)
{
    /// <summary>Human-friendly storage label (e.g. "System (C:)", "Drive D:", or "/home").</summary>
    public string DisplayLabel => !string.IsNullOrWhiteSpace(VolumeLabel)
        ? $"{VolumeLabel} ({DriveLetter})"
        : DriveLetter.Contains(':') ? $"Drive {DriveLetter}" : DriveLetter;
}

public sealed record GpuHealth(
    bool Available,
    string Name,
    int MemoryUsedMb,
    int MemoryTotalMb,
    int TemperatureC,
    int UtilizationPercent
)
{
    public double MemoryUsedPercent => MemoryTotalMb > 0 ? Math.Round(100.0 * MemoryUsedMb / MemoryTotalMb, 1) : 0;

    /// <summary>Compact display name stripped of marketing boilerplate (e.g. "RTX 4050 Laptop" or "Integrated GPU").</summary>
    public string ShortName
    {
        get
        {
            if (!Available || string.IsNullOrWhiteSpace(Name)) return "Integrated / No GPU";
            var n = Name
                .Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase)
                .Replace(" Laptop GPU", "", StringComparison.OrdinalIgnoreCase)
                .Replace("AMD Radeon ", "Radeon ", StringComparison.OrdinalIgnoreCase)
                .Trim();
            return n.Length > 22 ? n[..22] : n;
        }
    }
}

public sealed record SystemHealthSnapshot(
    DateTime CapturedAtLocal,
    double RamUsedGb,
    double RamTotalGb,
    double RamUsedPercent,
    double CommitUsedGb,
    double CommitTotalGb,
    double CommitUsedPercent,
    IReadOnlyList<DriveHealth> Drives,
    GpuHealth Gpu,
    IReadOnlyList<DoctorCheckResult> Checks,
    string MachineName = ""
)
{
    public string EffectiveMachineName => string.IsNullOrWhiteSpace(MachineName) ? Environment.MachineName : MachineName;
    public int PassCount => Checks.Count(c => c.Severity == DoctorSeverity.Pass);
    public int WarnCount => Checks.Count(c => c.Severity == DoctorSeverity.Warn);
    public int FailCount => Checks.Count(c => c.Severity == DoctorSeverity.Fail);
}

/// <summary>Abstraction for OS storage enumeration (enables deterministic multi-drive unit testing).</summary>
public interface IStorageProvider
{
    IReadOnlyList<DriveHealth> GetFixedDrives();
}

/// <summary>Abstraction for discrete GPU probing (enables deterministic NVIDIA / Integrated / No-GPU testing).</summary>
public interface IGpuProvider
{
    Task<GpuHealth> ProbeAsync(CancellationToken ct = default);
}

public sealed record DevCtlConfig(
    string DevRoot,
    string VaultsRoot,
    string AntigravityDataDir,
    string AntigravityConfigDir,
    string MlBridgeDbPath
)
{
    /// <summary>
    /// Resolves DevCtl's persistent app-data directory, honoring `DEVCTL_DATA_DIR` for isolated clean-profile testing.
    /// </summary>
    public static string ResolveDataDirectory()
    {
        var envOverride = Environment.GetEnvironmentVariable("DEVCTL_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envOverride))
            return Path.GetFullPath(envOverride.Trim());
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DevCtl");
    }

    public static DevCtlConfig CreateDefault(string? devRootOverride = null, string? vaultsRootOverride = null)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var devRoot = !string.IsNullOrWhiteSpace(devRootOverride)
            ? devRootOverride.Trim()
            : DetectDefaultWorkspaceRoot(home);
        var vaultsRoot = !string.IsNullOrWhiteSpace(vaultsRootOverride)
            ? vaultsRootOverride.Trim()
            : Path.Combine(home, "Vaults");

        return new DevCtlConfig(
            DevRoot: devRoot,
            VaultsRoot: vaultsRoot,
            AntigravityDataDir: Path.Combine(home, ".gemini", "antigravity"),
            AntigravityConfigDir: Path.Combine(home, ".gemini", "config"),
            MlBridgeDbPath: Path.Combine(home, ".local", "share", "mlbridge", "runs.db")
        );
    }

    private static string DetectDefaultWorkspaceRoot(string home)
    {
        foreach (var candidate in new[] { "dev", "Projects", "projects", "code", "repos" })
        {
            var full = Path.Combine(home, candidate);
            if (Directory.Exists(full)) return full;
        }
        return Path.Combine(home, "dev");
    }
}
