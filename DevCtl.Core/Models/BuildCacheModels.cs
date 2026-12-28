namespace DevCtl.Core.Models;

public sealed record RepoCacheDirectory(
    string RelativePath,
    string CacheType,
    long SizeBytes
)
{
    public double SizeMb => Math.Round(SizeBytes / (1024.0 * 1024.0), 1);
}

public sealed record RepoCacheFootprint(
    string ProjectName,
    string ProjectPath,
    long TotalBytes,
    int DirectoryCount,
    IReadOnlyList<RepoCacheDirectory> Directories
)
{
    public double TotalMb => Math.Round(TotalBytes / (1024.0 * 1024.0), 1);
    public string SizeLabel => TotalMb >= 1024 ? $"{TotalMb / 1024.0:F2} GB" : $"{TotalMb:F1} MB";
}

public sealed record WorkspaceCacheReport(
    DateTime ScannedUtc,
    long TotalReclaimableBytes,
    IReadOnlyList<RepoCacheFootprint> Projects
)
{
    public double TotalMb => Math.Round(TotalReclaimableBytes / (1024.0 * 1024.0), 1);
    public string TotalLabel => TotalMb >= 1024 ? $"{TotalMb / 1024.0:F2} GB" : $"{TotalMb:F0} MB";
}
