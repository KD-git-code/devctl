using System.Collections.Concurrent;
using System.Text.Json;

namespace DevCtl.Infrastructure.Persistence;

/// <summary>
/// Native .NET 8 2-Tier Cache (L1 in-process RAM + L2 SQLite WAL `cache_entries` in devctl.db).
/// Eliminates redundant re-fetches across view transitions and cold starts with zero external daemon overhead.
/// </summary>
public sealed class DevCtlCacheService
{
    private sealed record L1Entry(object Value, DateTime ExpiresUtc);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly DevCtlDb _db;
    private readonly ConcurrentDictionary<string, L1Entry> _l1 = new(StringComparer.OrdinalIgnoreCase);

    public DevCtlCacheService(DevCtlDb db)
    {
        _db = db;
    }

    public bool TryGet<T>(string key, out T? value, out bool isStale, bool allowStale = true)
    {
        value = default;
        isStale = true;

        if (_l1.TryGetValue(key, out var hit) && hit.Value is T typed)
        {
            isStale = DateTime.UtcNow > hit.ExpiresUtc;
            if (!isStale || allowStale)
            {
                value = typed;
                return true;
            }
            return false;
        }

        try
        {
            if (_db.TryGetCacheEntry(key, out var json, out var diskExpired))
            {
                isStale = diskExpired;
                if (!diskExpired || allowStale)
                {
                    var deserialized = JsonSerializer.Deserialize<T>(json, JsonOpts);
                    if (deserialized is not null)
                    {
                        var l1Exp = diskExpired ? DateTime.UtcNow.AddSeconds(-1) : DateTime.UtcNow.AddMinutes(5);
                        _l1[key] = new L1Entry(deserialized, l1Exp);
                        value = deserialized;
                        return true;
                    }
                }
            }
        }
        catch { }

        return false;
    }

    public void Set<T>(string key, T value, TimeSpan ttl, bool persistToDisk = true)
    {
        if (value is null) return;
        _l1[key] = new L1Entry(value, DateTime.UtcNow.Add(ttl));

        if (!persistToDisk) return;
        try
        {
            var json = JsonSerializer.Serialize(value, JsonOpts);
            _db.SetCacheEntry(key, json, ttl);
        }
        catch { }
    }

    public void InvalidatePrefix(string prefix)
    {
        foreach (var k in _l1.Keys)
        {
            if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                _l1.TryRemove(k, out _);
        }
        try { _db.InvalidateCachePrefix(prefix); } catch { }
    }

    public void ClearAll()
    {
        _l1.Clear();
        try { _db.InvalidateCachePrefix(""); } catch { }
    }
}
