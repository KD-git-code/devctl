using System.Text.RegularExpressions;
using DevCtl.Core.Models;
using DevCtl.Core.Platform;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Execution;

namespace DevCtl.Infrastructure.Meridian;

/// <summary>
/// Creates project-scoped uv virtual environments with version-locked packages.
/// - When target Python minor version matches the workspace shared .venv, writes a single-line `.pth` file
///   pointing to dev\.venv\Lib\site-packages so locked local packages override seamlessly while all
///   other global packages (torch, CUDA, numpy) remain importable with zero duplication.
/// - When target Python minor version differs (e.g. 3.11 vs 3.14), global pool inheritance is disabled
///   automatically to prevent C-ABI crashes, and an isolated requirements.txt is written & installed cleanly.
/// </summary>
public sealed partial class ScopedVenvService
{
    public const string GlobalPoolPthFileName = "_devctl_global_pool.pth";

    public static string ExtractMinorVersion(string? versionText)
    {
        if (string.IsNullOrWhiteSpace(versionText)) return "";
        var m = MinorVersionRegex().Match(versionText);
        return m.Success ? $"{m.Groups[1].Value}.{m.Groups[2].Value}" : versionText.Trim();
    }

    [GeneratedRegex(@"(\d+)\.(\d+)", RegexOptions.Compiled)]
    private static partial Regex MinorVersionRegex();

    public static bool IsAbiCompatibleWithGlobalPool(string? requestedPythonVersion, string? globalVenvPythonVersion)
    {
        var req = ExtractMinorVersion(requestedPythonVersion);
        var glob = ExtractMinorVersion(globalVenvPythonVersion);
        if (string.IsNullOrWhiteSpace(req) || string.IsNullOrWhiteSpace(glob)) return false;
        return req.Equals(glob, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses & strictly validates a requirements.txt file (or raw text) into appendable package rows.
    /// Rejects shell metacharacters, pip option flags (--extra-index-url, -e, etc.), URLs, and path traversals.
    /// </summary>
    public static (bool Ok, List<ScopedVenvPackageEntry> Entries, List<string> Errors) ParseRequirementsText(string? rawText)
    {
        var entries = new List<ScopedVenvPackageEntry>();
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(rawText))
            return (true, entries, errors);

        var lines = rawText.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var lineNo = i + 1;
            var stripped = lines[i].Split('#')[0].Trim();
            if (string.IsNullOrWhiteSpace(stripped)) continue;

            if (stripped.StartsWith('-'))
            {
                errors.Add($"Line {lineNo}: pip option flags ('{stripped}') are blocked for safety — list package specs only.");
                continue;
            }

            if (stripped.Contains(';', StringComparison.Ordinal))
            {
                errors.Add($"Line {lineNo}: semicolons / environment markers ('{stripped}') are blocked — use pure package==version specifiers.");
                continue;
            }

            if (!PythonEnvService.IsSafePackageSpec(stripped))
            {
                errors.Add($"Line {lineNo}: invalid PEP 508 package specifier '{stripped}'.");
                continue;
            }

            var opIdx = stripped.IndexOfAny(new[] { '=', '>', '<', '~', '!' });
            var name = (opIdx > 0 ? stripped[..opIdx] : stripped).Trim();
            var ver = (opIdx > 0 ? stripped[opIdx..] : "").Trim();
            entries.Add(new ScopedVenvPackageEntry(name, ver));
        }

        return (errors.Count == 0, entries, errors);
    }

    public static (bool Ok, List<ScopedVenvPackageEntry> Entries, List<string> Errors) ParseRequirementsFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return (false, new(), new() { "Requirements file does not exist." });
        var ext = Path.GetExtension(filePath);
        if (!ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".in", StringComparison.OrdinalIgnoreCase))
            return (false, new(), new() { "Only .txt or .in requirements files are supported." });
        var info = new FileInfo(filePath);
        if (info.Length > 512 * 1024)
            return (false, new(), new() { "Requirements file exceeds 512 KB safety limit." });

        return ParseRequirementsText(File.ReadAllText(filePath));
    }

    public async Task<(bool Ok, string Message, string Output)> CreateScopedVenvAsync(
        string devRoot,
        ScopedVenvRequest req,
        string? globalVenvPythonVersion = null,
        Action<string>? onLine = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.ProjectPath) || !Directory.Exists(req.ProjectPath))
            return (false, "Target repository folder does not exist.", "");

        if (!PathGuard.IsWithinRoot(devRoot, req.ProjectPath))
            return (false, "Blocked: target repository escapes canonical dev root.", "");

        var pyVer = (req.PythonVersion ?? "").Trim();
        if (string.IsNullOrWhiteSpace(pyVer) || !pyVer.All(c => char.IsDigit(c) || c == '.'))
            return (false, $"Invalid Python version '{pyVer}' (expected e.g. 3.14 or 3.11).", "");

        // Validate every requested package row strictly
        var specs = new List<string>();
        foreach (var pkg in req.Packages)
        {
            if (string.IsNullOrWhiteSpace(pkg.Name)) continue;
            var spec = pkg.ToPep508Spec();
            if (!PythonEnvService.IsSafePackageSpec(spec))
                return (false, $"Rejected invalid package specification '{spec}'.", "");
            specs.Add(spec);
        }

        var venvDir = Path.Combine(req.ProjectPath, ".venv");
        var outLines = new List<string>();
        void Log(string line) { outLines.Add(line); onLine?.Invoke(line); }

        Log($"Creating scoped uv venv at {venvDir} (Python {pyVer})…");
        var venvRes = await ProcessRunner.RunAsync(
            "uv",
            new[] { "venv", venvDir, "--python", pyVer, "--clear" },
            req.ProjectPath,
            timeoutMs: 120_000,
            redactOutput: true,
            onLine: Log,
            ct: ct).ConfigureAwait(false);

        if (!venvRes.Ok)
            return (false, $"uv venv failed: {FirstLine(venvRes.StdErr, $"exit {venvRes.ExitCode}")}", string.Join("\n", outLines));

        var sitePackages = PlatformEnv.GetVenvSitePackagesDir(venvDir);
        var pthPath = Path.Combine(sitePackages, GlobalPoolPthFileName);
        var globalSitePackages = PlatformEnv.GetVenvSitePackagesDir(Path.Combine(devRoot, ".venv"));

        bool abiCompatible = string.IsNullOrWhiteSpace(globalVenvPythonVersion) ||
                             IsAbiCompatibleWithGlobalPool(pyVer, globalVenvPythonVersion);
        bool effectiveInherit = req.InheritGlobalPool && abiCompatible && Directory.Exists(globalSitePackages);

        if (effectiveInherit)
        {
            Directory.CreateDirectory(sitePackages);
            await File.WriteAllTextAsync(pthPath, globalSitePackages + "\n", ct).ConfigureAwait(false);
            Log($"✓ Linked global dev\\.venv pool via {GlobalPoolPthFileName} (local version-locked packages take priority).");
        }
        else
        {
            if (File.Exists(pthPath)) File.Delete(pthPath);
            Log(req.InheritGlobalPool && !abiCompatible
                ? $"ℹ Disabled global dev\\.venv pool inheritance (Python {pyVer} ABI differs from global {globalVenvPythonVersion})."
                : "ℹ Created isolated scoped .venv (global pool inheritance disabled).");
        }

        // Persist clean requirements.scoped.txt (or requirements.txt for isolated diff-version venvs)
        if (specs.Count > 0)
        {
            var reqFileName = effectiveInherit ? "requirements.scoped.txt" : "requirements.txt";
            var reqFilePath = Path.Combine(req.ProjectPath, reqFileName);
            await File.WriteAllLinesAsync(reqFilePath, specs, ct).ConfigureAwait(false);
            Log($"✓ Wrote {specs.Count} version-locked spec(s) to {reqFileName}");

            var venvPy = PlatformEnv.GetVenvPythonPath(venvDir);
            var installArgs = new List<string> { "pip", "install", "--python", venvPy };
            installArgs.AddRange(specs);

            Log($"Installing {specs.Count} locked package(s) into scoped .venv…");
            var instRes = await ProcessRunner.RunAsync(
                "uv",
                installArgs,
                req.ProjectPath,
                timeoutMs: 240_000,
                redactOutput: true,
                onLine: Log,
                ct: ct).ConfigureAwait(false);

            if (!instRes.Ok)
                return (false, $"venv created, but uv pip install failed: {FirstLine(instRes.StdErr, $"exit {instRes.ExitCode}")}", string.Join("\n", outLines));
        }

        var modeNote = effectiveInherit ? "+ global dev\\.venv pool" : "isolated";
        var summary = $"Scoped .venv ready for {req.ProjectName} (Py {pyVer}, {specs.Count} locked pkg(s), {modeNote})";
        Log($"✓ {summary}");
        return (true, summary, string.Join("\n", outLines));
    }

    private static string FirstLine(string s, string fallback)
        => (s ?? "").Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? fallback;
}
