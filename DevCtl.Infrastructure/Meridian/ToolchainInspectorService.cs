using System.Collections;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure.Execution;

namespace DevCtl.Infrastructure.Meridian;

/// <summary>
/// Inspects the installed CLI toolchain matrix, User PATH integrity, and masked Environment Variable vault.
/// Security: all sensitive env vars are masked at source via SecretRedactor (zero raw secret exposure).
/// </summary>
public sealed class ToolchainInspectorService
{
    private static readonly (string Name, string Role, string[] VersionArgs)[] ToolDefs =
    {
        ("pwsh", "PowerShell 7 Shell", new[] { "--version" }),
        ("uv", "Python Env & Package Manager", new[] { "--version" }),
        ("git", "Distributed VCS", new[] { "--version" }),
        ("delta", "Syntax Diff Engine", new[] { "--version" }),
        ("gh", "GitHub Official CLI", new[] { "--version" }),
        ("dotnet", ".NET 8 SDK", new[] { "--version" }),
        ("ruff", "Python Linter & Formatter", new[] { "--version" }),
        ("prek", "Fast Pre-Commit Hooks", new[] { "--version" }),
        ("nbstripout", "Notebook Output Filter", new[] { "--version" }),
        ("gsw", "Git Account Switcher", Array.Empty<string>()),
        ("mlbridge", "Local <-> Kaggle Bridge", new[] { "version" }),
        ("kaggle", "Kaggle Official CLI", new[] { "--version" }),
        ("rg", "Ripgrep Fast Search", new[] { "--version" }),
        ("zoxide", "Smart Directory Jumper", new[] { "--version" }),
        ("just", "Command Runner", new[] { "--version" })
    };

    private volatile IReadOnlyList<ToolchainToolInfo>? _cachedTools;

    public async Task<IReadOnlyList<ToolchainToolInfo>> InspectToolchainAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var cached = _cachedTools;
        if (!forceRefresh && cached is not null)
            return cached;

        using var sem = new SemaphoreSlim(6);
        var tasks = ToolDefs.Select(async def =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var path = ProcessRunner.FindOnPath(def.Name);
                if (path is null)
                    return new ToolchainToolInfo(def.Name, def.Role, false, "not found", "");

                if (def.VersionArgs.Length == 0)
                    return new ToolchainToolInfo(def.Name, def.Role, true, "local", path);

                var res = await ProcessRunner.RunAsync(def.Name, def.VersionArgs, timeoutMs: 2500, ct: ct).ConfigureAwait(false);
                var firstLine = (res.StdOut + "\n" + res.StdErr)
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Trim())
                    .FirstOrDefault(l => !l.StartsWith("Warning: Looks like", StringComparison.OrdinalIgnoreCase)) ?? "installed";

                // Trim verbose prefixes like "git version 2.49.0.windows.1" -> concise version
                if (firstLine.Length > 34) firstLine = firstLine[..34] + "…";
                return new ToolchainToolInfo(def.Name, def.Role, true, firstLine, path);
            }
            finally
            {
                sem.Release();
            }
        });

        _cachedTools = (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();
        return _cachedTools;
    }

    public static IReadOnlyList<MaskedEnvVarEntry> InspectEnvironmentVault()
    {
        var list = new List<MaskedEnvVarEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Collect(EnvironmentVariableTarget target, string scope)
        {
            try
            {
                foreach (DictionaryEntry de in Environment.GetEnvironmentVariables(target))
                {
                    var name = de.Key?.ToString() ?? "";
                    if (string.IsNullOrWhiteSpace(name) || name.Equals("Path", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!seen.Add($"{scope}:{name}")) continue;

                    var rawVal = de.Value?.ToString() ?? "";
                    bool sensitive = SecretRedactor.IsSensitiveEnvVarName(name);
                    var safeVal = sensitive
                        ? SecretRedactor.RedactEnvValue(name, rawVal)
                        : SecretRedactor.Redact(rawVal);

                    list.Add(new MaskedEnvVarEntry(name, safeVal, scope, sensitive));
                }
            }
            catch { }
        }

        if (OperatingSystem.IsWindows())
            Collect(EnvironmentVariableTarget.User, "User");
        Collect(EnvironmentVariableTarget.Process, "Process");

        return list
            .OrderByDescending(e => e.IsSensitive)
            .ThenBy(e => e.Scope, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static IReadOnlyList<PathEntryStatus> InspectUserPath()
    {
        var userPath = OperatingSystem.IsWindows()
            ? Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? ""
            : Environment.GetEnvironmentVariable("PATH") ?? "";
        var separator = OperatingSystem.IsWindows() ? ';' : Path.PathSeparator;
        return userPath
            .Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Select(dir => new PathEntryStatus(dir, Directory.Exists(dir)))
            .ToList();
    }
}
