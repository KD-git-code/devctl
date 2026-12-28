using DevCtl.Core.Models;
using DevCtl.Core.Security;

namespace DevCtl.Infrastructure.Meridian;

/// <summary>
/// Safe per-repository build & lint cache footprint inspector and guarded sweeper.
/// Security: strictly allowlists regenerable cache folder names ONLY — never touches .git, .venv, models/, data/, or source files.
/// </summary>
public sealed class BuildCacheService
{
    private static readonly HashSet<string> SafeCacheDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "__pycache__", ".ruff_cache", ".pytest_cache", ".mypy_cache", ".next", "TestResults"
    };

    private static readonly HashSet<string> NeverDescendInto = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".venv", "venv", "node_modules", "models", "data", "archive", "artifacts"
    };

    public static bool IsAllowedCacheDirectoryName(string? dirName)
        => !string.IsNullOrWhiteSpace(dirName) && SafeCacheDirNames.Contains(dirName.Trim());

    public WorkspaceCacheReport ScanWorkspace(IReadOnlyList<ProjectInfo> projects)
    {
        var list = new List<RepoCacheFootprint>();
        long grandTotal = 0;

        foreach (var proj in projects.Where(p => !p.IsArchived && Directory.Exists(p.FullPath)))
        {
            var fp = ScanProject(proj.Name, proj.FullPath);
            if (fp.TotalBytes > 0)
            {
                list.Add(fp);
                grandTotal += fp.TotalBytes;
            }
        }

        var ordered = list.OrderByDescending(p => p.TotalBytes).ToList();
        return new WorkspaceCacheReport(DateTime.UtcNow, grandTotal, ordered);
    }

    public RepoCacheFootprint ScanProject(string projectName, string projectRoot)
    {
        var found = new List<RepoCacheDirectory>();
        long total = 0;

        void Walk(string dir, int depth)
        {
            if (depth > 5) return;
            IEnumerable<string> subs;
            try { subs = Directory.EnumerateDirectories(dir); }
            catch { return; }

            foreach (var sub in subs)
            {
                var leaf = Path.GetFileName(sub);
                if (string.IsNullOrWhiteSpace(leaf) || NeverDescendInto.Contains(leaf))
                    continue;

                if (SafeCacheDirNames.Contains(leaf))
                {
                    var bytes = ComputeDirectorySize(sub);
                    if (bytes > 0)
                    {
                        var rel = Path.GetRelativePath(projectRoot, sub);
                        found.Add(new RepoCacheDirectory(rel, leaf, bytes));
                        total += bytes;
                    }
                    continue; // Do not descend inside a matched cache dir
                }

                Walk(sub, depth + 1);
            }
        }

        Walk(projectRoot, 0);
        return new RepoCacheFootprint(
            ProjectName: projectName,
            ProjectPath: projectRoot,
            TotalBytes: total,
            DirectoryCount: found.Count,
            Directories: found.OrderByDescending(d => d.SizeBytes).ToList());
    }

    public (bool Ok, long ReclaimedBytes, int DeletedDirs, int SkippedLocked, string Summary) CleanProjectCaches(
        string projectRoot,
        Action<string>? onLine = null)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
            return (false, 0, 0, 0, "Project directory does not exist.");

        var fp = ScanProject(Path.GetFileName(projectRoot), projectRoot);
        if (fp.Directories.Count == 0)
            return (true, 0, 0, 0, "No regenerable build/lint caches found.");

        long reclaimed = 0;
        int deleted = 0;
        int skipped = 0;

        foreach (var entry in fp.Directories)
        {
            var full = Path.GetFullPath(Path.Combine(projectRoot, entry.RelativePath));
            var leaf = Path.GetFileName(full);

            // Double security guardrail before any deletion
            if (!PathGuard.IsWithinRoot(projectRoot, full) || !IsAllowedCacheDirectoryName(leaf))
            {
                onLine?.Invoke($"  [BLOCKED] Skipped unsafe path: {entry.RelativePath}");
                skipped++;
                continue;
            }

            try
            {
                Directory.Delete(full, recursive: true);
                reclaimed += entry.SizeBytes;
                deleted++;
                onLine?.Invoke($"  ✓ Deleted {entry.RelativePath} ({entry.SizeMb:F1} MB)");
            }
            catch (Exception ex)
            {
                skipped++;
                onLine?.Invoke($"  ⚠ Skipped locked dir {entry.RelativePath}: {ex.Message}");
            }
        }

        var reclaimedMb = Math.Round(reclaimed / (1024.0 * 1024.0), 1);
        var msg = skipped > 0
            ? $"Reclaimed {reclaimedMb:F1} MB ({deleted} dir(s) removed, {skipped} locked/skipped)"
            : $"Reclaimed {reclaimedMb:F1} MB across {deleted} cache dir(s)";
        return (deleted > 0 || skipped == 0, reclaimed, deleted, skipped, msg);
    }

    private static long ComputeDirectorySize(string path)
    {
        long sum = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { sum += new FileInfo(f).Length; } catch { }
            }
        }
        catch { }
        return sum;
    }
}
