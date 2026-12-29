using System.Diagnostics;
using DevCtl.Core.Models;
using DevCtl.Core.Security;

namespace DevCtl.Infrastructure.Meridian;

/// <summary>
/// Safe per-repository build & lint cache footprint inspector and guarded sweeper.
/// Security: strictly allowlists regenerable cache folder names ONLY — never touches .git, .venv, models/, data/, or source files,
/// AND refuses to scan or delete any `bin` directory containing the currently running DevCtl binary, any active process executable,
/// or any live shim target referenced under %USERPROFILE%\.local\bin\.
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

    public WorkspaceCacheReport ScanWorkspace(IReadOnlyList<ProjectInfo> projects, IReadOnlyList<string>? extraProtectedPaths = null)
    {
        var protectedPaths = CollectProtectedPaths(extraProtectedPaths);
        var list = new List<RepoCacheFootprint>();
        long grandTotal = 0;

        foreach (var proj in projects.Where(p => !p.IsArchived && Directory.Exists(p.FullPath)))
        {
            var fp = ScanProject(proj.Name, proj.FullPath, protectedPaths);
            if (fp.TotalBytes > 0)
            {
                list.Add(fp);
                grandTotal += fp.TotalBytes;
            }
        }

        var ordered = list.OrderByDescending(p => p.TotalBytes).ToList();
        return new WorkspaceCacheReport(DateTime.UtcNow, grandTotal, ordered);
    }

    public RepoCacheFootprint ScanProject(string projectName, string projectRoot, IReadOnlyList<string>? protectedPaths = null)
    {
        var activeProtected = protectedPaths ?? CollectProtectedPaths(null);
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

                // Never traverse or delete Windows junctions / symlinks (blocks junction-escape attacks)
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                        continue;
                }
                catch { continue; }

                if (SafeCacheDirNames.Contains(leaf))
                {
                    // Never mark or delete a `bin` directory that hosts the running app, an active process, or a .local\bin shim
                    if (leaf.Equals("bin", StringComparison.OrdinalIgnoreCase) && IsProtectedDirectory(sub, activeProtected))
                        continue;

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
        Action<string>? onLine = null,
        IReadOnlyList<string>? extraProtectedPaths = null)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
            return (false, 0, 0, 0, "Project directory does not exist.");

        var protectedPaths = CollectProtectedPaths(extraProtectedPaths);
        var fp = ScanProject(Path.GetFileName(projectRoot), projectRoot, protectedPaths);
        if (fp.Directories.Count == 0)
            return (true, 0, 0, 0, "No safe regenerable build/lint caches found (active runtime binaries preserved).");

        long reclaimed = 0;
        int deleted = 0;
        int skipped = 0;

        foreach (var entry in fp.Directories)
        {
            var full = Path.GetFullPath(Path.Combine(projectRoot, entry.RelativePath));
            var leaf = Path.GetFileName(full);

            // Quadruple security & self-protection guardrail before any deletion (root boundary, allowlist, reparse-point, active runtime)
            if (!PathGuard.IsWithinRoot(projectRoot, full) || !IsAllowedCacheDirectoryName(leaf))
            {
                onLine?.Invoke($"  [BLOCKED] Skipped unsafe path: {entry.RelativePath}");
                skipped++;
                continue;
            }

            try
            {
                if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                {
                    onLine?.Invoke($"  [BLOCKED] Skipped symlink/junction: {entry.RelativePath}");
                    skipped++;
                    continue;
                }
            }
            catch
            {
                skipped++;
                continue;
            }

            if (leaf.Equals("bin", StringComparison.OrdinalIgnoreCase) && IsProtectedDirectory(full, protectedPaths))
            {
                onLine?.Invoke($"  [PROTECTED] Preserved active runtime/shim binary dir: {entry.RelativePath}");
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
            ? $"Reclaimed {reclaimedMb:F1} MB ({deleted} dir(s) removed, {skipped} protected/locked)"
            : $"Reclaimed {reclaimedMb:F1} MB across {deleted} cache dir(s)";
        return (deleted > 0 || skipped == 0, reclaimed, deleted, skipped, msg);
    }

    public static bool IsProtectedDirectory(string candidateDir, IReadOnlyList<string> protectedPaths)
    {
        if (string.IsNullOrWhiteSpace(candidateDir) || protectedPaths.Count == 0) return false;
        string normCand;
        try { normCand = Path.GetFullPath(candidateDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return true; }

        var prefix = normCand + Path.DirectorySeparatorChar;
        foreach (var raw in protectedPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                var normProt = Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (normProt.Equals(normCand, StringComparison.OrdinalIgnoreCase) ||
                    normProt.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }
        }
        return false;
    }

    private static IReadOnlyList<string> CollectProtectedPaths(IReadOnlyList<string>? extraProtectedPaths)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            try { set.Add(Path.GetFullPath(p)); } catch { }
        }

        // 1. Always protect the currently running DevCtl binary & its sibling CLI/UI release directories
        TryAdd(AppContext.BaseDirectory);
        TryAdd(Environment.ProcessPath);

        // 2. Protect any currently running user-space process executable directory
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    var fn = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(fn))
                        TryAdd(Path.GetDirectoryName(fn));
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }

        // 3. Protect any binary directory directly targeted by a shim in %USERPROFILE%\.local\bin\ (*.cmd / *.bat / *.ps1)
        try
        {
            var localBin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");
            if (Directory.Exists(localBin))
            {
                foreach (var shim in Directory.EnumerateFiles(localBin, "*.*")
                    .Where(f => f.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)))
                {
                    try
                    {
                        var text = File.ReadAllText(shim);
                        // Extract quoted or whitespace-delimited .exe / .dll paths referenced by local shims
                        foreach (var token in text.Split(new[] { '"', '\'', '\r', '\n', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            if ((token.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                                 token.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) &&
                                Path.IsPathRooted(token))
                            {
                                var dir = Path.GetDirectoryName(token);
                                TryAdd(dir);
                                // If shim targets DevCtl.Cli\bin\..., also protect sibling DevCtl.UI\bin\...
                                if (!string.IsNullOrEmpty(dir) && dir.Contains("DevCtl.Cli", StringComparison.OrdinalIgnoreCase))
                                    TryAdd(dir.Replace("DevCtl.Cli", "DevCtl.UI", StringComparison.OrdinalIgnoreCase));
                            }
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }

        if (extraProtectedPaths is not null)
        {
            foreach (var p in extraProtectedPaths)
                TryAdd(p);
        }

        return set.ToList();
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
