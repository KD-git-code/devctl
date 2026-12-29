using System.Diagnostics;
using System.Text;
using DevCtl.Core.Security;

namespace DevCtl.Infrastructure.Execution;

public sealed record ProcessExecutionResult(
    int ExitCode,
    string StdOut,
    string StdErr,
    double DurationSec,
    bool TimedOut = false,
    bool Cancelled = false
)
{
    public bool Ok => ExitCode == 0 && !TimedOut && !Cancelled;
}

/// <summary>
/// Hardened process execution engine.
/// Strictly uses ProcessStartInfo.ArgumentList (never flat shell string interpolation),
/// never invokes cmd.exe /c, streams redacted lines, and kills process trees on timeout/cancel.
/// </summary>
public static class ProcessRunner
{
    /// <summary>
    /// Runs a read-only Git command with `--no-optional-locks` and `GIT_OPTIONAL_LOCKS=0`
    /// so background status/diff/log polling NEVER creates `.git/index.lock`.
    /// </summary>
    public static Task<ProcessExecutionResult> RunGitReadOnlyAsync(
        IReadOnlyList<string> gitArgs,
        string workingDirectory,
        int timeoutMs = 6000,
        bool redactOutput = true,
        CancellationToken ct = default)
    {
        var fullArgs = new List<string>(gitArgs.Count + 1) { "--no-optional-locks" };
        fullArgs.AddRange(gitArgs);
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GIT_OPTIONAL_LOCKS"] = "0",
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GCM_INTERACTIVE"] = "never"
        };
        return RunAsync("git", fullArgs, workingDirectory, timeoutMs, redactOutput, envOverrides: env, ct: ct);
    }

    public static async Task<ProcessExecutionResult> RunAsync(
        string executable,
        IReadOnlyList<string> args,
        string? workingDirectory = null,
        int timeoutMs = 15_000,
        bool redactOutput = true,
        Action<string>? onLine = null,
        string? standardInput = null,
        IReadOnlyDictionary<string, string>? envOverrides = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var resolvedExe = File.Exists(executable) ? executable : (FindOnPath(executable) ?? executable);
            var psi = new ProcessStartInfo
            {
                FileName = resolvedExe,
                WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = standardInput is not null,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                StandardInputEncoding = standardInput is not null ? Encoding.UTF8 : null,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            // Prevent Windows Python cp1252 ('charmap') crashes AND disable stdout block-buffering
            // so live streaming Python CLIs (e.g. `kaggle kernels logs -f`) flush every line immediately!
            psi.Environment["PYTHONUTF8"] = "1";
            psi.Environment["PYTHONIOENCODING"] = "utf-8:replace";
            psi.Environment["PYTHONUNBUFFERED"] = "1";

            // Prevent surprise Git Credential Manager modal popups on background/unattended Git calls
            var exeLeaf = Path.GetFileNameWithoutExtension(resolvedExe);
            if (exeLeaf.Equals("git", StringComparison.OrdinalIgnoreCase))
            {
                psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
                psi.Environment["GCM_INTERACTIVE"] = "never";
            }

            if (envOverrides is not null)
            {
                foreach (var kv in envOverrides)
                    psi.Environment[kv.Key] = kv.Value;
            }

            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = new Process { StartInfo = psi };
            if (!proc.Start())
                return new ProcessExecutionResult(-1, "", "Failed to start process.", sw.Elapsed.TotalSeconds);

            var outLines = new List<string>();
            var errLines = new List<string>();

            // Start timeout & stream readers BEFORE writing stdin so a stalled child process cannot deadlock RunAsync
            using var timeoutCts = new CancellationTokenSource(timeoutMs);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            var readOut = ReadStreamAsync(proc.StandardOutput, outLines, redactOutput, onLine, linkedCts.Token);
            var readErr = ReadStreamAsync(proc.StandardError, errLines, redactOutput, onLine, linkedCts.Token);

            bool timedOut = false;
            bool cancelled = false;

            try
            {
                if (standardInput is not null)
                {
                    await proc.StandardInput.WriteAsync(standardInput.AsMemory(), linkedCts.Token).ConfigureAwait(false);
                    await proc.StandardInput.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                    proc.StandardInput.Close();
                }

                await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                timedOut = timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested;
                cancelled = ct.IsCancellationRequested;
                try { proc.Kill(entireProcessTree: true); } catch { }
            }

            try { await Task.WhenAll(readOut, readErr).ConfigureAwait(false); } catch { }
            sw.Stop();

            var rawOut = string.Join("\n", outLines).Trim();
            var rawErr = string.Join("\n", errLines).Trim();
            var stdout = redactOutput ? SecretRedactor.Redact(rawOut) : rawOut;
            var stderr = redactOutput ? SecretRedactor.Redact(rawErr) : rawErr;
            int exitCode = timedOut ? -2 : cancelled ? -3 : proc.ExitCode;

            return new ProcessExecutionResult(exitCode, stdout, stderr, Math.Round(sw.Elapsed.TotalSeconds, 2), timedOut, cancelled);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var msg = redactOutput ? SecretRedactor.Redact(ex.Message) : ex.Message;
            return new ProcessExecutionResult(-1, "", msg, Math.Round(sw.Elapsed.TotalSeconds, 2));
        }
    }

    private static async Task ReadStreamAsync(
        StreamReader reader,
        List<string> sink,
        bool redact,
        Action<string>? onLine,
        CancellationToken ct)
    {
        bool inPemBlock = false;
        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            if (line is null) break;

            string safe;
            if (redact)
            {
                if (line.Contains("-----BEGIN ", StringComparison.Ordinal) && line.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
                {
                    inPemBlock = true;
                    safe = "[REDACTED PRIVATE KEY BLOCK]";
                }
                else if (inPemBlock)
                {
                    if (line.Contains("-----END ", StringComparison.Ordinal) && line.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
                        inPemBlock = false;
                    continue;
                }
                else
                {
                    safe = SecretRedactor.Redact(line);
                }
            }
            else
            {
                safe = line;
            }

            lock (sink) sink.Add(safe);
            onLine?.Invoke(safe);
        }
    }

    public static string? FindOnPath(string exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName))
            return null;

        if (OperatingSystem.IsWindows())
        {
            var combined = string.Join(";",
                Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? "",
                Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine) ?? "",
                Environment.GetEnvironmentVariable("PATH") ?? "");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hasExt = Path.HasExtension(exeName);
            var exts = hasExt ? new[] { "" } : new[] { ".exe", ".cmd", ".bat", ".ps1", "" };
            foreach (var rawDir in combined.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var dir = Environment.ExpandEnvironmentVariables(rawDir).TrimEnd('\\');
                if (!seen.Add(dir) || !Directory.Exists(dir)) continue;
                foreach (var ext in exts)
                {
                    var candidate = Path.Combine(dir, exeName.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? exeName : exeName + ext);
                    if (File.Exists(candidate))
                        return candidate;
                }
            }
            return null;
        }

        // Linux / macOS POSIX PATH resolution (splits by ':', checks ~/.local/bin & execute mode bit)
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var posixDirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Concat(new[] { Path.Combine(home, ".local", "bin"), "/usr/local/bin", "/usr/bin", "/bin" });

        var seenPosix = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawDir in posixDirs)
        {
            var dir = rawDir.TrimEnd('/');
            if (string.IsNullOrEmpty(dir) || !seenPosix.Add(dir) || !Directory.Exists(dir)) continue;
            var candidate = Path.Combine(dir, exeName);
            if (!File.Exists(candidate)) continue;
            try
            {
#pragma warning disable CA1416
                var mode = File.GetUnixFileMode(candidate);
                const UnixFileMode execBits = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
                if ((mode & execBits) != 0)
                    return candidate;
#pragma warning restore CA1416
            }
            catch
            {
                return candidate;
            }
        }
        return null;
    }
}
