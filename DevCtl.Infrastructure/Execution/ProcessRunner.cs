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
    public static async Task<ProcessExecutionResult> RunAsync(
        string executable,
        IReadOnlyList<string> args,
        string? workingDirectory = null,
        int timeoutMs = 15_000,
        bool redactOutput = true,
        Action<string>? onLine = null,
        string? standardInput = null,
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

            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = new Process { StartInfo = psi };
            if (!proc.Start())
                return new ProcessExecutionResult(-1, "", "Failed to start process.", sw.Elapsed.TotalSeconds);

            if (standardInput is not null)
            {
                await proc.StandardInput.WriteAsync(standardInput).ConfigureAwait(false);
                proc.StandardInput.Close();
            }

            var outLines = new List<string>();
            var errLines = new List<string>();

            var readOut = ReadStreamAsync(proc.StandardOutput, outLines, redactOutput, onLine, ct);
            var readErr = ReadStreamAsync(proc.StandardError, errLines, redactOutput, onLine, ct);

            using var timeoutCts = new CancellationTokenSource(timeoutMs);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            bool timedOut = false;
            bool cancelled = false;

            try
            {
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
}
