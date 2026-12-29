using System.Net.Http;
using System.Text;
using System.Text.Json;
using DevCtl.Core.Models;
using DevCtl.Infrastructure.Persistence;

namespace DevCtl.Infrastructure.Intelligence;

/// <summary>
/// Privacy-preserving, explicitly triggered OSV.dev batch vulnerability advisory scanner.
/// Security: NEVER runs automatically without user click; sends ONLY (package name, ecosystem, version)
/// — never file paths, repository names, usernames, or secrets. Results cached 24h in DevCtlCacheService (L1 + L2 SQLite).
/// </summary>
public sealed class OsvAdvisoryService
{
    public const string CacheKey = "intelligence.osv.v1";
    private const string EndpointUrl = "https://api.osv.dev/v1/querybatch";
    private const int MaxResponseBytes = 4 * 1024 * 1024;

    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    static OsvAdvisoryService()
    {
        var ver = typeof(OsvAdvisoryService).Assembly.GetName().Version?.ToString(3) ?? "0.9.5";
        SharedHttp.DefaultRequestHeaders.UserAgent.ParseAdd($"DevCtl-Intelligence/{ver}");
    }

    public Dictionary<string, List<OsvAdvisoryItem>> LoadCached(DevCtlCacheService cache)
    {
        if (cache.TryGet<Dictionary<string, List<OsvAdvisoryItem>>>(CacheKey, out var cached, out _, allowStale: true) &&
            cached is not null)
            return cached;
        return new Dictionary<string, List<OsvAdvisoryItem>>(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<(bool Ok, Dictionary<string, List<OsvAdvisoryItem>> Advisories, string Summary)> ScanPackagesAsync(
        IReadOnlyList<GraphNodeModel> packageNodes,
        DevCtlCacheService cache,
        CancellationToken ct = default)
    {
        var scannable = packageNodes
            .Where(n => n.Kind == GraphNodeKind.Package && !string.IsNullOrWhiteSpace(n.Version) && MapEcosystem(n.Ecosystem) is not null)
            .DistinctBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (scannable.Count == 0)
            return (true, new Dictionary<string, List<OsvAdvisoryItem>>(StringComparer.OrdinalIgnoreCase), "No versioned packages to scan.");

        var results = new Dictionary<string, List<OsvAdvisoryItem>>(StringComparer.OrdinalIgnoreCase);
        int totalFindings = 0;

        try
        {
            // Batch in chunks of 80 to stay well within OSV.dev batch limits
            for (int offset = 0; offset < scannable.Count; offset += 80)
            {
                var batch = scannable.Skip(offset).Take(80).ToList();
                var payload = BuildBatchRequestJson(batch);

                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var resp = await SharedHttp.PostAsync(EndpointUrl, content, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return (false, LoadCached(cache), $"OSV.dev returned HTTP {(int)resp.StatusCode}");

                if (resp.Content.Headers.ContentLength > MaxResponseBytes)
                    return (false, LoadCached(cache), "OSV.dev response exceeded 4 MB safety cap.");

                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (body.Length > MaxResponseBytes)
                    return (false, LoadCached(cache), "OSV.dev response exceeded 4 MB safety cap.");
                var parsed = ParseBatchResponse(batch, body);
                foreach (var kv in parsed)
                {
                    if (kv.Value.Count > 0)
                    {
                        results[kv.Key] = kv.Value;
                        totalFindings += kv.Value.Count;
                    }
                }
            }

            cache.Set(CacheKey, results, TimeSpan.FromHours(24), persistToDisk: true);
            var msg = totalFindings == 0
                ? $"OSV.dev: 0 known advisories across {scannable.Count} packages (cached 24h)"
                : $"OSV.dev: {totalFindings} advisory(ies) across {results.Count} of {scannable.Count} packages (cached 24h)";
            return (true, results, msg);
        }
        catch (OperationCanceledException)
        {
            return (false, LoadCached(cache), "OSV.dev scan cancelled.");
        }
        catch (Exception ex)
        {
            return (false, LoadCached(cache), $"OSV.dev scan unavailable: {ex.Message}");
        }
    }

    public static string? MapEcosystem(GraphEcosystem eco) => eco switch
    {
        GraphEcosystem.Python => "PyPI",
        GraphEcosystem.DotNet => "NuGet",
        GraphEcosystem.WebNode => "npm",
        _ => null
    };

    public static string BuildBatchRequestJson(IReadOnlyList<GraphNodeModel> batch)
    {
        var queries = batch.Select(n => new
        {
            version = CleanVersionForOsv(n.Version),
            package = new
            {
                name = n.Label,
                ecosystem = MapEcosystem(n.Ecosystem) ?? "PyPI"
            }
        });
        return JsonSerializer.Serialize(new { queries });
    }

    public static Dictionary<string, List<OsvAdvisoryItem>> ParseBatchResponse(
        IReadOnlyList<GraphNodeModel> batch,
        string responseJson)
    {
        var map = new Dictionary<string, List<OsvAdvisoryItem>>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(responseJson);
        if (!doc.RootElement.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return map;

        int i = 0;
        foreach (var item in arr.EnumerateArray())
        {
            if (i >= batch.Count) break;
            var node = batch[i++];
            if (!item.TryGetProperty("vulns", out var vulns) || vulns.ValueKind != JsonValueKind.Array)
                continue;

            var list = new List<OsvAdvisoryItem>();
            foreach (var v in vulns.EnumerateArray())
            {
                var id = v.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(id)) continue;
                var summary = v.TryGetProperty("summary", out var sumEl) ? sumEl.GetString() ?? "" : "";
                var severity = "ADVISORY";
                if (v.TryGetProperty("database_specific", out var dbSpec) &&
                    dbSpec.TryGetProperty("severity", out var sevEl))
                    severity = sevEl.GetString()?.ToUpperInvariant() ?? "ADVISORY";

                list.Add(new OsvAdvisoryItem(
                    Id: id,
                    Summary: string.IsNullOrWhiteSpace(summary) ? $"Security advisory {id}" : summary,
                    Severity: severity,
                    FixedVersion: "",
                    Url: $"https://osv.dev/vulnerability/{Uri.EscapeDataString(id)}"));
            }

            if (list.Count > 0)
                map[node.Id] = list;
        }
        return map;
    }

    private static string CleanVersionForOsv(string v)
        => v.Trim().TrimStart('^', '~', '=', '>', '<', ' ');
}
