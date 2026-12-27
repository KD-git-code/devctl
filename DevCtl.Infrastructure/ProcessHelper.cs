using System.Diagnostics;

namespace DevCtl.Infrastructure;

public static class ProcessHelper
{
    public static async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(
        string fileName,
        string arguments,
        string? workingDirectory = null,
        int timeoutMs = 8000,
        CancellationToken ct = default)
    {
        try
        {
            using var proc = new Process();
            proc.StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            if (!proc.Start())
                return (-1, "", "Failed to start process.");

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);

            try
            {
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (-2, "", "Timed out");
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return (proc.ExitCode, stdout.Trim(), stderr.Trim());
        }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }
    }

    public static string? FindOnPath(string exeName)
    {
        var combined = string.Join(";",
            Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? "",
            Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine) ?? "",
            Environment.GetEnvironmentVariable("PATH") ?? "");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exts = new[] { "", ".exe", ".cmd", ".bat", ".ps1" };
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
