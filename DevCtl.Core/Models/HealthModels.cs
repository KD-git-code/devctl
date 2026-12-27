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
    double UsedPercent
);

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
    IReadOnlyList<DoctorCheckResult> Checks
)
{
    public int PassCount => Checks.Count(c => c.Severity == DoctorSeverity.Pass);
    public int WarnCount => Checks.Count(c => c.Severity == DoctorSeverity.Warn);
    public int FailCount => Checks.Count(c => c.Severity == DoctorSeverity.Fail);
}

public sealed record DevCtlConfig(
    string DevRoot,
    string VaultsRoot,
    string AntigravityDataDir,
    string AntigravityConfigDir,
    string MlBridgeDbPath
)
{
    public static DevCtlConfig CreateDefault()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new DevCtlConfig(
            DevRoot: Path.Combine(home, "dev"),
            VaultsRoot: Path.Combine(home, "Vaults"),
            AntigravityDataDir: Path.Combine(home, ".gemini", "antigravity"),
            AntigravityConfigDir: Path.Combine(home, ".gemini", "config"),
            MlBridgeDbPath: Path.Combine(home, ".local", "share", "mlbridge", "runs.db")
        );
    }
}
