using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using DevCtl.Core.Models;
using DevCtl.Infrastructure.Execution;

namespace DevCtl.Infrastructure.Meridian;

/// <summary>
/// Discovers uv-managed and local Python environments, parses .dist-info/METADATA directly in C# (< 80 ms, cached),
/// and executes guarded `uv pip` operations via ArgumentList with strict PEP 508 validation.
/// </summary>
public sealed partial class PythonEnvService
{
    private readonly ConcurrentDictionary<string, (DateTime MtimeUtc, IReadOnlyList<PythonPackageInfo> Packages)> _pkgCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> MlPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "torch", "torchvision", "torchaudio", "timm", "transformers", "datasets", "safetensors",
        "scikit-learn", "xgboost", "lightgbm", "catboost", "faiss-cpu", "sentence-transformers",
        "huggingface-hub", "opencv-python", "pydicom", "albumentations", "wandb", "umap-learn", "numba"
    };

    private static readonly HashSet<string> CoreSciPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "numpy", "scipy", "pandas", "polars", "pyarrow", "fastparquet", "matplotlib", "seaborn",
        "pillow", "sympy", "statsmodels", "networkx", "astropy", "lightkurve", "astroquery", "tqdm"
    };

    private static readonly HashSet<string> ToolPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "ruff", "pytest", "prek", "nbstripout", "mlbridge", "kaggle", "uv", "typer", "rich",
        "jupyterlab", "ipykernel", "ipython", "pip", "setuptools", "wheel"
    };

    public IReadOnlyList<PythonEnvInfo> DiscoverEnvironments(string devRoot, IReadOnlyList<ProjectInfo>? projects = null)
    {
        var results = new List<PythonEnvInfo>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeProjects = (projects ?? Array.Empty<ProjectInfo>()).Where(p => !p.IsArchived).ToList();

        // 1. Canonical Universal dev\.venv
        var universalRoot = Path.Combine(devRoot, ".venv");
        if (Directory.Exists(universalRoot) && seenRoots.Add(universalRoot))
        {
            var bound = activeProjects
                .Where(p => p.Stack == ProjectStack.PythonMl && !p.Governance.HasLocalVenv)
                .Select(p => p.Name)
                .ToList();
            results.Add(InspectEnvironment("universal", "★ Universal dev\\.venv", universalRoot, "Universal", bound));
        }

        // 2. Project-scoped .venv directories
        foreach (var proj in activeProjects.Where(p => p.Governance.HasLocalVenv))
        {
            var localVenv = Path.Combine(proj.FullPath, ".venv");
            if (Directory.Exists(localVenv) && seenRoots.Add(localVenv))
            {
                results.Add(InspectEnvironment($"proj:{proj.Name}", $"{proj.Name} (.venv)", localVenv, "Scoped", new[] { proj.Name }));
            }
        }

        // 3. Global uv tools (e.g. mlbridge, ruff, kaggle)
        var uvToolsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "uv", "tools");
        if (Directory.Exists(uvToolsDir))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(uvToolsDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileName(dir);
                    if (string.IsNullOrWhiteSpace(name) || !seenRoots.Add(dir)) continue;
                    var py = Path.Combine(dir, "Scripts", "python.exe");
                    if (!File.Exists(py)) continue;
                    results.Add(InspectEnvironment($"tool:{name}", $"uv tool · {name}", dir, "uv Tool", Array.Empty<string>()));
                }
            }
            catch { }
        }

        return results;
    }

    public PythonEnvInfo InspectEnvironment(
        string id,
        string displayName,
        string rootPath,
        string kind,
        IReadOnlyList<string> boundProjects)
    {
        var sw = Stopwatch.StartNew();
        var pyExe = Path.Combine(rootPath, "Scripts", "python.exe");
        var pyVer = ReadPythonVersionFromCfg(rootPath);
        var sitePackages = Path.Combine(rootPath, "Lib", "site-packages");
        var packages = ReadSitePackagesMetadata(sitePackages);
        sw.Stop();

        return new PythonEnvInfo(
            Id: id,
            DisplayName: displayName,
            RootPath: rootPath,
            PythonExePath: pyExe,
            PythonVersion: pyVer,
            Kind: kind,
            PackageCount: packages.Count,
            BoundProjects: boundProjects,
            Packages: packages,
            ScanMs: Math.Round(sw.Elapsed.TotalMilliseconds, 1));
    }

    public IReadOnlyList<PythonPackageInfo> ReadSitePackagesMetadata(string sitePackagesDir)
    {
        if (!Directory.Exists(sitePackagesDir))
            return Array.Empty<PythonPackageInfo>();

        var dirMtime = Directory.GetLastWriteTimeUtc(sitePackagesDir);
        if (_pkgCache.TryGetValue(sitePackagesDir, out var cached) && cached.MtimeUtc == dirMtime)
            return cached.Packages;

        var list = new List<PythonPackageInfo>();
        try
        {
            foreach (var distDir in Directory.EnumerateDirectories(sitePackagesDir, "*.dist-info"))
            {
                var metaFile = Path.Combine(distDir, "METADATA");
                if (!File.Exists(metaFile)) continue;
                var parsed = ParseMetadataFile(metaFile);
                if (parsed is not null) list.Add(parsed);
            }
        }
        catch { }

        var sorted = list
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _pkgCache[sitePackagesDir] = (dirMtime, sorted);
        return sorted;
    }

    public static PythonPackageInfo? ParseMetadataFile(string metadataPath)
    {
        string? name = null;
        string? version = null;
        string summary = "";
        string license = "";
        var requires = new List<string>();

        try
        {
            using var reader = new StreamReader(metadataPath);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                // RFC-822 header block ends at first blank line (skip long markdown body for speed)
                if (line.Length == 0) break;
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;

                var key = line[..colon].Trim();
                var val = line[(colon + 1)..].Trim();

                if (key.Equals("Name", StringComparison.OrdinalIgnoreCase)) name = val;
                else if (key.Equals("Version", StringComparison.OrdinalIgnoreCase)) version = val;
                else if (key.Equals("Summary", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(summary)) summary = val;
                else if ((key.Equals("License", StringComparison.OrdinalIgnoreCase) || key.Equals("License-Expression", StringComparison.OrdinalIgnoreCase))
                         && string.IsNullOrEmpty(license) && val.Length <= 48) license = val;
                else if (key.Equals("Requires-Dist", StringComparison.OrdinalIgnoreCase))
                {
                    // Skip optional extras (`; extra == ...`) to keep runtime deps crisp
                    if (!val.Contains("extra ==", StringComparison.OrdinalIgnoreCase) &&
                        !val.Contains("extra==", StringComparison.OrdinalIgnoreCase))
                    {
                        var depName = ExtractDepName(val);
                        if (!string.IsNullOrEmpty(depName) && !requires.Contains(depName, StringComparer.OrdinalIgnoreCase))
                            requires.Add(depName);
                    }
                }
            }
        }
        catch
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(name)) return null;
        return new PythonPackageInfo(
            Name: name,
            Version: version ?? "?",
            Summary: summary,
            License: license,
            RequiresDist: requires,
            Category: ClassifyPackage(name));
    }

    public static bool IsSafePackageSpec(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return false;
        var s = spec.Trim();
        if (s.StartsWith('-') || s.Length > 120) return false;
        if (s.Contains("://", StringComparison.Ordinal) || s.Contains("..", StringComparison.Ordinal)) return false;
        return SafePep508Regex().IsMatch(s);
    }

    public async Task<(bool Ok, string Message, string Output)> InstallOrUpgradeAsync(
        string pythonExePath,
        string packageSpec,
        bool upgrade = false,
        Action<string>? onLine = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(pythonExePath))
            return (false, $"Target interpreter not found: {pythonExePath}", "");
        if (!IsSafePackageSpec(packageSpec))
            return (false, $"Rejected invalid package specifier '{packageSpec}'.", "");

        var args = new List<string> { "pip", "install", "--python", pythonExePath };
        if (upgrade) args.Add("--upgrade");
        args.Add(packageSpec.Trim());

        var res = await ProcessRunner.RunAsync("uv", args, Path.GetDirectoryName(pythonExePath), 180_000, redactOutput: true, onLine: onLine, ct: ct).ConfigureAwait(false);
        InvalidateCache();
        var combined = Combine(res);
        return (res.Ok, res.Ok ? $"{(upgrade ? "Upgraded" : "Installed")} {packageSpec.Trim()}" : FirstErr(res), combined);
    }

    public async Task<(bool Ok, string Message, string Output)> UninstallAsync(
        string pythonExePath,
        string packageName,
        Action<string>? onLine = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(pythonExePath))
            return (false, $"Target interpreter not found: {pythonExePath}", "");
        if (!IsSafePackageSpec(packageName))
            return (false, $"Rejected invalid package name '{packageName}'.", "");

        var args = new[] { "pip", "uninstall", "--python", pythonExePath, packageName.Trim() };
        var res = await ProcessRunner.RunAsync("uv", args, Path.GetDirectoryName(pythonExePath), 90_000, redactOutput: true, onLine: onLine, ct: ct).ConfigureAwait(false);
        InvalidateCache();
        var combined = Combine(res);
        return (res.Ok, res.Ok ? $"Uninstalled {packageName.Trim()}" : FirstErr(res), combined);
    }

    public async Task<(bool Ok, string Message, string Output)> CheckEnvironmentAsync(
        string pythonExePath,
        Action<string>? onLine = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(pythonExePath))
            return (false, $"Target interpreter not found: {pythonExePath}", "");

        var args = new[] { "pip", "check", "--python", pythonExePath };
        var res = await ProcessRunner.RunAsync("uv", args, Path.GetDirectoryName(pythonExePath), 30_000, redactOutput: true, onLine: onLine, ct: ct).ConfigureAwait(false);
        var combined = Combine(res);
        return (res.Ok, res.Ok ? "All package dependency constraints satisfied" : FirstErr(res), combined);
    }

    /// <summary>
    /// Explicitly checks outdated packages via `uv pip list --outdated --format json` (read-only, never auto-upgrades).
    /// </summary>
    public async Task<(bool Ok, Dictionary<string, OutdatedPackageInfo> Outdated, string Summary)> CheckOutdatedPackagesAsync(
        string pythonExePath,
        CancellationToken ct = default)
    {
        var map = new Dictionary<string, OutdatedPackageInfo>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(pythonExePath))
            return (false, map, $"Target interpreter not found: {pythonExePath}");

        var res = await ProcessRunner.RunAsync(
            "uv",
            new[] { "pip", "list", "--outdated", "--format", "json", "--python", pythonExePath },
            Path.GetDirectoryName(pythonExePath),
            timeoutMs: 45_000,
            redactOutput: true,
            ct: ct).ConfigureAwait(false);

        if (!res.Ok || string.IsNullOrWhiteSpace(res.StdOut))
            return (false, map, FirstErr(res));

        try
        {
            var idx = res.StdOut.IndexOf('[');
            if (idx < 0) return (true, map, "All packages are up to date.");
            using var doc = System.Text.Json.JsonDocument.Parse(res.StdOut[idx..]);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var name = el.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                var cur = el.TryGetProperty("version", out var vEl) ? vEl.GetString() ?? "" : "";
                var latest = el.TryGetProperty("latest_version", out var lEl) ? lEl.GetString() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(latest))
                    map[name.Trim().ToLowerInvariant().Replace('_', '-')] = new OutdatedPackageInfo(name, cur, latest);
            }
            return (true, map, map.Count == 0
                ? "All packages in dev\\.venv are up to date!"
                : $"Found {map.Count} outdated package(s) — click any ↑ node to review & update individually.");
        }
        catch (Exception ex)
        {
            return (false, map, $"Failed to parse outdated package list: {ex.Message}");
        }
    }

    public void InvalidateCache() => _pkgCache.Clear();

    private static string ReadPythonVersionFromCfg(string envRoot)
    {
        var cfg = Path.Combine(envRoot, "pyvenv.cfg");
        if (!File.Exists(cfg)) return "Python";
        try
        {
            foreach (var raw in File.ReadLines(cfg))
            {
                var idx = raw.IndexOf('=');
                if (idx <= 0) continue;
                var k = raw[..idx].Trim();
                if (k.Equals("version_info", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("version", StringComparison.OrdinalIgnoreCase))
                    return raw[(idx + 1)..].Trim();
            }
        }
        catch { }
        return "Python";
    }

    private static string ExtractDepName(string requiresDist)
    {
        var m = DepNameRegex().Match(requiresDist.Trim());
        return m.Success ? m.Groups[1].Value : "";
    }

    private static string ClassifyPackage(string name)
    {
        if (MlPackages.Contains(name)) return "ML / DL";
        if (CoreSciPackages.Contains(name)) return "Sci / Data";
        if (ToolPackages.Contains(name)) return "Tooling";
        return "Library";
    }

    private static string Combine(ProcessExecutionResult res)
        => string.Join("\n", new[] { res.StdOut, res.StdErr }.Where(s => !string.IsNullOrWhiteSpace(s)));

    private static string FirstErr(ProcessExecutionResult res)
        => Combine(res).Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? $"uv exited with code {res.ExitCode}";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._\-]*(?:\[[A-Za-z0-9._\-,]+\])?(?:(?:==|!=|>=|<=|~=|===|>|<)[A-Za-z0-9.*+\-_]+(?:,(?:==|!=|>=|<=|~=|===|>|<)[A-Za-z0-9.*+\-_]+)*)?$", RegexOptions.Compiled)]
    private static partial Regex SafePep508Regex();

    [GeneratedRegex(@"^([A-Za-z0-9][A-Za-z0-9._\-]*)", RegexOptions.Compiled)]
    private static partial Regex DepNameRegex();
}
