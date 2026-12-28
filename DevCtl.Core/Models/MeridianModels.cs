namespace DevCtl.Core.Models;

public sealed record TelemetrySample(
    DateTime TimestampLocal,
    double RamPercent,
    double RamUsedGb,
    double RamTotalGb,
    double CommitPercent,
    double CpuPercent,
    int GpuVramUsedMb,
    int GpuVramTotalMb,
    int GpuTempC,
    int GpuUtilPercent,
    bool GpuActive
);

public sealed record ProcessRamGroup(
    string ProcessName,
    int InstanceCount,
    double WorkingSetMb
);

public sealed record PythonPackageInfo(
    string Name,
    string Version,
    string Summary,
    string License,
    IReadOnlyList<string> RequiresDist,
    string Category
);

public sealed record PythonEnvInfo(
    string Id,
    string DisplayName,
    string RootPath,
    string PythonExePath,
    string PythonVersion,
    string Kind,
    int PackageCount,
    IReadOnlyList<string> BoundProjects,
    IReadOnlyList<PythonPackageInfo> Packages,
    double ScanMs
);

public sealed record KaggleKernelSummary(
    string Ref,
    string Title,
    string Author,
    string LastRunTime,
    int TotalVotes,
    string Status = "UNKNOWN",
    string StatusDetail = ""
);

public sealed record KaggleLogEntry(
    double TimeSec,
    string Stream,
    string Message,
    bool IsNoise
)
{
    public string Formatted => TimeSec > 0
        ? $"[{TimeSec,7:F1}s {(Stream.Equals("stderr", StringComparison.OrdinalIgnoreCase) ? "ERR" : "OUT")}] {Message}"
        : Message;
}

public sealed record ToolchainToolInfo(
    string Name,
    string Role,
    bool Installed,
    string Version,
    string ResolvedPath
);

public sealed record MaskedEnvVarEntry(
    string Name,
    string ValueRedacted,
    string Scope,
    bool IsSensitive
);

public sealed record PathEntryStatus(
    string DirectoryPath,
    bool Exists
);
