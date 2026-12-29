using System.Diagnostics;
using System.IO;
using DevCtl.Core.Models;

namespace DevCtl.Infrastructure.Meridian;

public sealed record LanguageLocStat(string Language, int Files, int CodeLines);

public sealed record RepoLocSummary(
    string ProjectName,
    string ProjectPath,
    int TotalFiles,
    int TotalCodeLines,
    IReadOnlyList<LanguageLocStat> TopLanguages)
{
    public string ShortLocLabel => CodeMetricsService.FormatLoc(TotalCodeLines);
}

public sealed record WorkspaceLocReport(
    DateTime ScannedUtc,
    double ScanMs,
    int TotalFiles,
    int TotalCodeLines,
    IReadOnlyList<LanguageLocStat> TopLanguages,
    IReadOnlyList<RepoLocSummary> Projects)
{
    public string ShortLocLabel => CodeMetricsService.FormatLoc(TotalCodeLines);

    public string TooltipBreakdown
    {
        get
        {
            if (TopLanguages.Count == 0)
                return $"No countable source files found (scanned in {ScanMs:F0} ms)";

            var parts = TopLanguages
                .Take(6)
                .Select(l => $"{l.Language} {CodeMetricsService.FormatLoc(l.CodeLines)}");
            return $"{string.Join(" · ", parts)} (scanned in {ScanMs:F0} ms)";
        }
    }
}

/// <summary>
/// Fast native C# one-shot code-line counter (zero perl.exe dependency).
/// Skips build artifacts, caches, large files (&gt;1 MB), minified assets, and lockfiles,
/// counting non-empty, non-single-line-comment lines to closely match cloc code counts.
/// </summary>
public static class CodeMetricsService
{
    private const long MaxFileBytes = 1024 * 1024;

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", ".venv", "venv", "__pycache__",
        ".next", "dist", "build", "models", "data", ".ruff_cache", ".pytest_cache",
        ".mypy_cache", "TestResults", ".vs", ".idea", "coverage"
    };

    private static readonly HashSet<string> SkippedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json", "uv.lock", "pnpm-lock.yaml"
    };

    private static readonly Dictionary<string, string> ExtensionLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "C#",
        [".xaml"] = "XAML",
        [".py"] = "Python",
        [".ts"] = "TypeScript",
        [".tsx"] = "TypeScript",
        [".js"] = "JavaScript",
        [".jsx"] = "JavaScript",
        [".mjs"] = "JavaScript",
        [".css"] = "CSS",
        [".scss"] = "CSS",
        [".html"] = "HTML",
        [".ps1"] = "PowerShell",
        [".sql"] = "SQL",
        [".rs"] = "Rust",
        [".cpp"] = "C/C++",
        [".c"] = "C/C++",
        [".h"] = "C/C++",
        [".hpp"] = "C/C++",
        [".go"] = "Go",
        [".md"] = "Markdown",
        [".json"] = "JSON",
        [".toml"] = "Config",
        [".yaml"] = "Config",
        [".yml"] = "Config"
    };

    public static WorkspaceLocReport ScanWorkspace(IReadOnlyList<ProjectInfo> projects)
    {
        var sw = Stopwatch.StartNew();
        var repoSummaries = new List<RepoLocSummary>();
        var workspaceLangs = new Dictionary<string, (int Files, int Lines)>(StringComparer.OrdinalIgnoreCase);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int totalFiles = 0;
        int totalLines = 0;

        foreach (var project in projects)
        {
            if (project.IsArchived || string.IsNullOrWhiteSpace(project.FullPath))
                continue;
            if (!seenPaths.Add(project.FullPath) || !Directory.Exists(project.FullPath))
                continue;

            var summary = ScanRepository(project.Name, project.FullPath);
            repoSummaries.Add(summary);
            totalFiles += summary.TotalFiles;
            totalLines += summary.TotalCodeLines;

            foreach (var lang in summary.TopLanguages)
            {
                workspaceLangs.TryGetValue(lang.Language, out var cur);
                workspaceLangs[lang.Language] = (cur.Files + lang.Files, cur.Lines + lang.CodeLines);
            }
        }

        sw.Stop();

        var topLangs = workspaceLangs
            .Select(kv => new LanguageLocStat(kv.Key, kv.Value.Files, kv.Value.Lines))
            .OrderByDescending(l => l.CodeLines)
            .ThenBy(l => l.Language, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var orderedProjects = repoSummaries
            .OrderByDescending(r => r.TotalCodeLines)
            .ThenBy(r => r.ProjectName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new WorkspaceLocReport(
            DateTime.UtcNow,
            sw.Elapsed.TotalMilliseconds,
            totalFiles,
            totalLines,
            topLangs,
            orderedProjects);
    }

    public static RepoLocSummary ScanRepository(string projectName, string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
            return new RepoLocSummary(projectName, rootPath, 0, 0, Array.Empty<LanguageLocStat>());

        var langStats = new Dictionary<string, (int Files, int Lines)>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(rootPath);

        int totalFiles = 0;
        int totalLines = 0;

        while (stack.Count > 0)
        {
            var dir = stack.Pop();

            try
            {
                foreach (var subDir in Directory.EnumerateDirectories(dir))
                {
                    var leaf = Path.GetFileName(subDir);
                    if (!string.IsNullOrWhiteSpace(leaf) && !SkippedDirectories.Contains(leaf))
                        stack.Push(subDir);
                }
            }
            catch
            {
                // Ignore inaccessible directories
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir);
            }
            catch
            {
                continue;
            }

            foreach (var filePath in files)
            {
                var fileName = Path.GetFileName(filePath);
                if (string.IsNullOrWhiteSpace(fileName) || SkippedFileNames.Contains(fileName))
                    continue;
                if (fileName.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase) ||
                    fileName.EndsWith(".min.css", StringComparison.OrdinalIgnoreCase))
                    continue;

                var ext = Path.GetExtension(fileName);
                if (string.IsNullOrEmpty(ext) || !ExtensionLanguages.TryGetValue(ext, out var language))
                    continue;

                try
                {
                    var info = new FileInfo(filePath);
                    if (!info.Exists || info.Length == 0 || info.Length > MaxFileBytes)
                        continue;

                    int lines = CountCodeLines(filePath);
                    totalFiles++;
                    totalLines += lines;

                    langStats.TryGetValue(language, out var cur);
                    langStats[language] = (cur.Files + 1, cur.Lines + lines);
                }
                catch
                {
                    // Skip unreadable or vanished files
                }
            }
        }

        var topLangs = langStats
            .Select(kv => new LanguageLocStat(kv.Key, kv.Value.Files, kv.Value.Lines))
            .OrderByDescending(l => l.CodeLines)
            .ThenBy(l => l.Language, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new RepoLocSummary(projectName, rootPath, totalFiles, totalLines, topLangs);
    }

    public static string FormatLoc(int lines)
    {
        if (lines >= 1_000_000)
            return $"{lines / 1_000_000.0:F1}M";
        if (lines >= 1_000)
            return $"{lines / 1_000.0:F1}k";
        return lines.ToString("N0");
    }

    private static int CountCodeLines(string filePath)
    {
        int count = 0;
        using var reader = new StreamReader(filePath);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var span = line.AsSpan().TrimStart();
            if (span.IsEmpty)
                continue;
            if (span.StartsWith("//") || span.StartsWith("#") || span.StartsWith("--"))
                continue;
            count++;
        }
        return count;
    }
}
