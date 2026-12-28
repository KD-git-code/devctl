using System.Text.RegularExpressions;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Execution;
using Tomlyn;
using Tomlyn.Model;

namespace DevCtl.Infrastructure.Integrations;

/// <summary>
/// First-class MLBridge / Kaggle integration powered by Tomlyn (.mlbridge.toml)
/// and the installed `mlbridge` CLI via ArgumentList (no duplicated Kaggle staging logic).
/// </summary>
public sealed partial class MlBridgeService
{
    private const string ConfigFileName = ".mlbridge.toml";

    public MlBridgeConfigModel? LoadConfig(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
            return null;

        var cfgPath = Path.Combine(projectRoot, ConfigFileName);
        if (!PathGuard.IsWithinRoot(projectRoot, cfgPath) || !File.Exists(cfgPath))
            return null;

        var raw = File.ReadAllText(cfgPath);
        return ParseConfig(projectRoot, cfgPath, raw);
    }

    public static MlBridgeConfigModel ParseConfig(string projectRoot, string configPath, string tomlContent)
    {
        var model = Toml.ToModel(tomlContent);

        var projTable = GetTable(model, "project");
        var kagTable = GetTable(model, "kaggle");
        var dsTable = GetTable(kagTable, "dataset");
        var kernelsTable = GetTable(kagTable, "kernels");
        var checksTable = GetTable(model, "checks");

        var projectName = GetString(projTable, "name", Path.GetFileName(projectRoot));
        var modelsDir = GetString(projTable, "models_dir", "models");

        var includes = GetStringList(dsTable, "include", new[] { "src", "notebooks" });
        var excludes = GetStringList(dsTable, "exclude", Array.Empty<string>());

        var dataset = new MlBridgeDatasetSpec(
            Id: GetString(dsTable, "id", ""),
            Title: GetString(dsTable, "title", projectName),
            License: GetString(dsTable, "license", "CC0-1.0"),
            Include: includes,
            Exclude: excludes);

        var kernels = new List<MlBridgeKernelSpec>();
        if (kernelsTable is not null)
        {
            foreach (var kv in kernelsTable)
            {
                if (kv.Value is not TomlTable kt) continue;
                kernels.Add(new MlBridgeKernelSpec(
                    Name: kv.Key,
                    Path: GetString(kt, "path", ""),
                    Id: GetString(kt, "id", ""),
                    Title: GetString(kt, "title", kv.Key),
                    EnableGpu: GetBool(kt, "enable_gpu", true),
                    EnableInternet: GetBool(kt, "enable_internet", true),
                    DatasetSources: GetStringList(kt, "dataset_sources", Array.Empty<string>())));
            }
        }

        var assets = ScanLocalAssets(projectRoot, includes);

        return new MlBridgeConfigModel(
            ConfigPath: configPath,
            ProjectName: projectName,
            ModelsDir: modelsDir,
            Dataset: dataset,
            Kernels: kernels,
            LintCmd: GetString(checksTable, "lint_cmd", ""),
            SmokeCmd: GetString(checksTable, "smoke_cmd", ""),
            LocalAssets: assets,
            HasMlBridgeCli: ProcessRunner.FindOnPath("mlbridge") is not null,
            HasKaggleCli: ProcessRunner.FindOnPath("kaggle") is not null);
    }

    public static IReadOnlyList<MlBridgeLocalAsset> ScanLocalAssets(string projectRoot, IReadOnlyList<string> includes)
    {
        var list = new List<MlBridgeLocalAsset>();
        if (!Directory.Exists(projectRoot)) return list;

        var seenNotebooks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawInc in includes)
        {
            var rel = rawInc.Trim().TrimStart('/', '\\');
            if (string.IsNullOrEmpty(rel)) continue;
            var full = Path.Combine(projectRoot, rel);
            if (!PathGuard.IsWithinRoot(projectRoot, full)) continue;

            if (Directory.Exists(full))
            {
                int count = 0;
                try
                {
                    foreach (var f in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
                    {
                        if (f.Contains("__pycache__", StringComparison.OrdinalIgnoreCase) ||
                            f.Contains(".ipynb_checkpoints", StringComparison.OrdinalIgnoreCase))
                            continue;
                        count++;
                        if (f.EndsWith(".ipynb", StringComparison.OrdinalIgnoreCase))
                        {
                            var nbRel = Path.GetRelativePath(projectRoot, f).Replace('\\', '/');
                            if (seenNotebooks.Add(nbRel))
                                list.Add(new MlBridgeLocalAsset(nbRel, "Notebook", 1, true));
                        }
                    }
                }
                catch { }
                list.Add(new MlBridgeLocalAsset(rel.Replace('\\', '/'), "Folder", count, true));
            }
            else if (File.Exists(full))
            {
                var kind = full.EndsWith(".ipynb", StringComparison.OrdinalIgnoreCase) ? "Notebook" : "File";
                list.Add(new MlBridgeLocalAsset(rel.Replace('\\', '/'), kind, 1, true));
            }
            else
            {
                list.Add(new MlBridgeLocalAsset(rel.Replace('\\', '/'), "Missing", 0, false));
            }
        }

        return list
            .OrderBy(a => a.Kind == "Folder" ? 0 : a.Kind == "Notebook" ? 1 : a.Kind == "File" ? 2 : 3)
            .ThenBy(a => a.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<(bool Ok, string Message, string Output)> InitAsync(
        string projectRoot,
        string kaggleUser = "krishnealdutta",
        string? slug = null,
        Action<string>? onLine = null,
        CancellationToken ct = default)
    {
        if (!IsSafeSlugToken(kaggleUser))
            return (false, $"Rejected invalid Kaggle username '{kaggleUser}'.", "");

        var args = new List<string> { "init", "--user", kaggleUser.Trim() };
        if (!string.IsNullOrWhiteSpace(slug))
        {
            if (!IsSafeSlugToken(slug))
                return (false, $"Rejected invalid slug '{slug}'.", "");
            args.Add("--slug");
            args.Add(slug.Trim());
        }

        return await RunMlBridgeAsync(projectRoot, args, timeoutMs: 15_000, onLine, ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string Message, string Output)> PushDatasetAsync(
        string projectRoot,
        string message = "Sync code & notebooks",
        bool dryRun = false,
        bool skipChecks = false,
        bool createNew = false,
        Action<string>? onLine = null,
        CancellationToken ct = default)
    {
        var cleanMsg = string.IsNullOrWhiteSpace(message) ? "Sync code & notebooks" : message.Trim();
        var args = new List<string> { "push", "-m", cleanMsg };
        if (dryRun) args.Add("--dry-run");
        if (skipChecks) args.Add("--skip-checks");
        if (createNew) args.Add("--create");

        return await RunMlBridgeAsync(projectRoot, args, timeoutMs: 120_000, onLine, ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string Message, string Output)> PushKernelAsync(
        string projectRoot,
        string kernelName,
        bool dryRun = false,
        Action<string>? onLine = null,
        CancellationToken ct = default)
    {
        if (!IsSafeSlugToken(kernelName))
            return (false, $"Rejected invalid kernel name '{kernelName}'.", "");

        var args = new List<string> { "push-kernel", kernelName.Trim() };
        if (dryRun) args.Add("--dry-run");

        return await RunMlBridgeAsync(projectRoot, args, timeoutMs: 90_000, onLine, ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string Message, string Output)> PullKernelOutputsAsync(
        string projectRoot,
        string kernelSlug,
        string? tag = null,
        Action<string>? onLine = null,
        CancellationToken ct = default)
    {
        if (!IsSafeKaggleSlug(kernelSlug))
            return (false, $"Rejected invalid Kaggle kernel slug '{kernelSlug}'.", "");

        var args = new List<string> { "pull", kernelSlug.Trim() };
        if (!string.IsNullOrWhiteSpace(tag))
        {
            if (!IsSafeSlugToken(tag))
                return (false, $"Rejected invalid tag '{tag}'.", "");
            args.Add("--tag");
            args.Add(tag.Trim());
        }

        return await RunMlBridgeAsync(projectRoot, args, timeoutMs: 180_000, onLine, ct).ConfigureAwait(false);
    }

    public static bool IsSafeKaggleSlug(string? s)
        => !string.IsNullOrWhiteSpace(s) && !s.Trim().StartsWith('-') && !s.Contains("..") && SafeSlugRegex().IsMatch(s.Trim());

    public static bool IsSafeSlugToken(string? s)
        => !string.IsNullOrWhiteSpace(s) && !s.Trim().StartsWith('-') && SafeTokenRegex().IsMatch(s.Trim());

    private static async Task<(bool Ok, string Message, string Output)> RunMlBridgeAsync(
        string projectRoot,
        IReadOnlyList<string> args,
        int timeoutMs,
        Action<string>? onLine,
        CancellationToken ct)
    {
        var exe = ProcessRunner.FindOnPath("mlbridge");
        if (exe is null)
            return (false, "mlbridge CLI not found on PATH.", "Install from C:\\Users\\Hp\\dev\\systems\\mlbridge.");

        var res = await ProcessRunner.RunAsync(exe, args, projectRoot, timeoutMs, redactOutput: true, onLine: onLine, ct: ct)
            .ConfigureAwait(false);

        var combined = string.Join("\n", new[] { res.StdOut, res.StdErr }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var first = combined.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim()
                    ?? (res.Ok ? "mlbridge completed" : $"mlbridge exited with code {res.ExitCode}");
        if (first.Length > 140) first = first[..140] + "…";
        return (res.Ok, first, combined);
    }

    private static TomlTable? GetTable(TomlTable? parent, string key)
        => parent is not null && parent.TryGetValue(key, out var val) && val is TomlTable t ? t : null;

    private static string GetString(TomlTable? table, string key, string fallback)
        => table is not null && table.TryGetValue(key, out var val) && val is not null ? val.ToString() ?? fallback : fallback;

    private static bool GetBool(TomlTable? table, string key, bool fallback)
        => table is not null && table.TryGetValue(key, out var val) && val is bool b ? b : fallback;

    private static IReadOnlyList<string> GetStringList(TomlTable? table, string key, IReadOnlyList<string> fallback)
    {
        if (table is null || !table.TryGetValue(key, out var val) || val is not TomlArray arr)
            return fallback;
        var list = new List<string>(arr.Count);
        foreach (var item in arr)
            if (item is not null && !string.IsNullOrWhiteSpace(item.ToString()))
                list.Add(item.ToString()!);
        return list;
    }

    [GeneratedRegex(@"^[A-Za-z0-9._/\-]+$", RegexOptions.Compiled)]
    private static partial Regex SafeSlugRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._\-]+$", RegexOptions.Compiled)]
    private static partial Regex SafeTokenRegex();
}
