using System.Text.Json;
using System.Text.RegularExpressions;
using DevCtl.Core.Models;
using DevCtl.Infrastructure.Execution;

namespace DevCtl.Infrastructure.Integrations;

/// <summary>
/// Official Kaggle CLI live connector (zero local ports, ArgumentList only, SecretRedactor active).
/// Supports listing authenticated user kernels (`kaggle kernels list --mine --format json`),
/// querying worker status (`kaggle kernels status`), and live-streaming execution logs (`kaggle kernels logs -f`).
/// </summary>
public sealed partial class KaggleConnectorService
{
    private static readonly string[] PydevdNoiseMarkers =
    {
        "Debugger warning: It seems that frozen modules are being used",
        "make the debugger miss breakpoints. Please pass -Xfrozen_modules=off",
        "to python to disable frozen modules.",
        "Debugging will proceed. Set PYDEVD_DISABLE_FILE_VALIDATION=1"
    };

    public static bool IsValidKernelSlug(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return false;
        var s = slug.Trim();
        if (s.StartsWith('-') || s.Contains("..", StringComparison.Ordinal)) return false;
        return KernelSlugRegex().IsMatch(s);
    }

    public static bool HasKaggleCli => ProcessRunner.FindOnPath("kaggle") is not null;

    public async Task<IReadOnlyList<KaggleKernelSummary>> ListMyKernelsAsync(
        int limit = 15,
        bool probeTopStatuses = true,
        int statusCount = 6,
        CancellationToken ct = default)
    {
        var clamped = Math.Clamp(limit, 1, 50);

        // Fast path: use `mlbridge kernels --statuses N --json` (ONE Python process + ONE Kaggle API session = ~4x faster!)
        if (ProcessRunner.FindOnPath("mlbridge") is not null)
        {
            var mlArgs = new List<string> { "kernels", "--limit", clamped.ToString(), "--json" };
            if (probeTopStatuses && statusCount > 0)
            {
                mlArgs.Add("--statuses");
                mlArgs.Add(Math.Clamp(statusCount, 1, 15).ToString());
            }

            var mlRes = await ProcessRunner.RunAsync("mlbridge", mlArgs, timeoutMs: 30_000, redactOutput: true, ct: ct).ConfigureAwait(false);
            if (mlRes.Ok && !string.IsNullOrWhiteSpace(mlRes.StdOut))
            {
                var parsed = ParseKernelListJson(mlRes.StdOut);
                if (parsed.Count > 0)
                    return parsed;
            }
        }

        if (!HasKaggleCli)
            return Array.Empty<KaggleKernelSummary>();

        var res = await ProcessRunner.RunAsync(
            "kaggle",
            new[] { "kernels", "list", "--mine", "--page-size", clamped.ToString(), "--sort-by", "dateRun", "--format", "json" },
            timeoutMs: 18_000,
            redactOutput: true,
            ct: ct).ConfigureAwait(false);

        if (!res.Ok || string.IsNullOrWhiteSpace(res.StdOut))
            return Array.Empty<KaggleKernelSummary>();

        var list = ParseKernelListJson(res.StdOut);
        if (!probeTopStatuses || list.Count == 0)
            return list;

        // Concurrently probe live status of top N most-recently-run kernels (polite bounded concurrency)
        var probeCount = Math.Min(Math.Clamp(statusCount, 1, 10), list.Count);
        var tasks = Enumerable.Range(0, probeCount).Select(async idx =>
        {
            var (st, detail) = await GetKernelStatusAsync(list[idx].Ref, ct).ConfigureAwait(false);
            return (idx, st, detail);
        });

        var updated = list.ToList();
        foreach (var (idx, st, detail) in await Task.WhenAll(tasks).ConfigureAwait(false))
            updated[idx] = updated[idx] with { Status = st, StatusDetail = detail };

        return updated;
    }

    public async Task<(string Status, string Detail)> GetKernelStatusAsync(string kernelSlug, CancellationToken ct = default)
    {
        if (!IsValidKernelSlug(kernelSlug))
            return ("INVALID", "Rejected invalid Kaggle kernel slug.");
        if (!HasKaggleCli)
            return ("UNAVAILABLE", "kaggle CLI not found on PATH.");

        var res = await ProcessRunner.RunAsync(
            "kaggle",
            new[] { "kernels", "status", kernelSlug.Trim() },
            timeoutMs: 12_000,
            redactOutput: true,
            ct: ct).ConfigureAwait(false);

        return ParseStatusOutput(res.StdOut + "\n" + res.StdErr, res.Ok);
    }

    public async Task<(bool Ok, string Message)> StreamKernelLogsAsync(
        string kernelSlug,
        bool follow,
        Action<KaggleLogEntry> onEntry,
        CancellationToken ct = default)
    {
        if (!IsValidKernelSlug(kernelSlug))
            return (false, $"Rejected invalid Kaggle kernel slug '{kernelSlug}'.");
        if (!HasKaggleCli)
            return (false, "kaggle CLI not found on PATH.");

        var args = follow
            ? new[] { "kernels", "logs", "-f", kernelSlug.Trim() }
            : new[] { "kernels", "logs", kernelSlug.Trim() };

        var res = await ProcessRunner.RunAsync(
            "kaggle",
            args,
            timeoutMs: follow ? 3_600_000 : 25_000,
            redactOutput: true,
            onLine: rawLine =>
            {
                var entry = ParseLogLine(rawLine);
                if (entry is not null)
                    onEntry(entry);
            },
            ct: ct).ConfigureAwait(false);

        if (res.Cancelled)
            return (true, "Log stream stopped.");
        return (res.Ok, res.Ok ? "Log stream finished." : $"kaggle logs exited with code {res.ExitCode}");
    }

    public static IReadOnlyList<KaggleKernelSummary> ParseKernelListJson(string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
            return Array.Empty<KaggleKernelSummary>();

        var idx = rawOutput.IndexOf('[');
        if (idx < 0) return Array.Empty<KaggleKernelSummary>();

        try
        {
            using var doc = JsonDocument.Parse(rawOutput[idx..]);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return Array.Empty<KaggleKernelSummary>();

            var list = new List<KaggleKernelSummary>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var r = el.TryGetProperty("ref", out var pRef) ? pRef.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(r)) continue;
                var title = el.TryGetProperty("title", out var pTitle) ? pTitle.GetString() ?? r : r;
                var author = el.TryGetProperty("author", out var pAuth) ? pAuth.GetString() ?? "" : "";
                var lastRun = el.TryGetProperty("lastRunTime", out var pRun) ? pRun.GetString() ?? "" : "";
                var votes = el.TryGetProperty("totalVotes", out var pVotes) && pVotes.TryGetInt32(out var v) ? v : 0;
                var status = el.TryGetProperty("status", out var pSt) ? (pSt.GetString() ?? "UNKNOWN") : "UNKNOWN";
                var detail = el.TryGetProperty("statusDetail", out var pDet) ? (pDet.GetString() ?? "") : "";
                list.Add(new KaggleKernelSummary(r, title, author, lastRun, votes, status, detail));
            }
            return list;
        }
        catch
        {
            return Array.Empty<KaggleKernelSummary>();
        }
    }

    public static (string Status, string Detail) ParseStatusOutput(string rawOutput, bool exitOk)
    {
        var lines = (rawOutput ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l) && !l.StartsWith("Warning: Looks like you're using an outdated", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var detail = lines.FirstOrDefault() ?? (exitOk ? "OK" : "Error");
        var m = WorkerStatusRegex().Match(detail);
        if (m.Success)
            return (m.Groups[1].Value.ToUpperInvariant(), detail);

        var m2 = QuotedStatusRegex().Match(detail);
        if (m2.Success)
        {
            var token = m2.Groups[1].Value.Split('.').Last().ToUpperInvariant();
            return (token, detail);
        }

        return (exitOk ? "UNKNOWN" : "ERROR", detail);
    }

    public static KaggleLogEntry? ParseLogLine(string? rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine)) return null;
        var s = rawLine.Trim();
        if (s is "[" or "]" || s.StartsWith("Warning: Looks like you're using an outdated", StringComparison.OrdinalIgnoreCase))
            return null;

        var cand = s.TrimStart('[', ',').TrimEnd(',', ']').Trim();
        if (cand.StartsWith('{') && cand.EndsWith('}'))
        {
            try
            {
                using var doc = JsonDocument.Parse(cand);
                var root = doc.RootElement;
                if (root.TryGetProperty("data", out var pData))
                {
                    var text = (pData.GetString() ?? "").TrimEnd('\r', '\n');
                    var stream = root.TryGetProperty("stream_name", out var pStream) ? pStream.GetString() ?? "stdout" : "stdout";
                    var t = root.TryGetProperty("time", out var pTime) && pTime.TryGetDouble(out var tv) ? tv : 0.0;
                    return new KaggleLogEntry(t, stream, text, IsPydevdNoise(text));
                }
            }
            catch { }
        }

        return new KaggleLogEntry(0, "stdout", s, IsPydevdNoise(s));
    }

    public static bool IsPydevdNoise(string text)
        => PydevdNoiseMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"^[A-Za-z0-9._\-]+/[A-Za-z0-9._\-]+(?:/\d+)?$", RegexOptions.Compiled)]
    private static partial Regex KernelSlugRegex();

    [GeneratedRegex(@"KernelWorkerStatus\.([A-Za-z_]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex WorkerStatusRegex();

    [GeneratedRegex(@"has status\s+""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex QuotedStatusRegex();
}
