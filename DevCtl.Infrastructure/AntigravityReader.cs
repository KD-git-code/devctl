using System.Text.Json;
using DevCtl.Core.Models;
using Microsoft.Data.Sqlite;

namespace DevCtl.Infrastructure;

public sealed class AntigravityReader
{
    private readonly string _antigravityDataDir;
    private readonly string _antigravityConfigDir;

    public AntigravityReader(string antigravityDataDir, string antigravityConfigDir)
    {
        _antigravityDataDir = antigravityDataDir;
        _antigravityConfigDir = antigravityConfigDir;
    }

    /// <summary>Reads ~/.gemini/config/projects/*.json returning map of projectId -> normalized folder path.</summary>
    public Dictionary<string, string> ReadProjectPathMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var projectsDir = Path.Combine(_antigravityConfigDir, "projects");
        if (!Directory.Exists(projectsDir)) return map;

        foreach (var file in Directory.EnumerateFiles(projectsDir, "*.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                if (!root.TryGetProperty("id", out var idEl)) continue;
                var id = idEl.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(id)) continue;

                if (root.TryGetProperty("projectResources", out var pr) &&
                    pr.TryGetProperty("resources", out var resources) &&
                    resources.ValueKind == JsonValueKind.Array)
                {
                    foreach (var res in resources.EnumerateArray())
                    {
                        string? uri = null;
                        if (res.TryGetProperty("folderUri", out var fUri))
                            uri = fUri.GetString();
                        else if (res.TryGetProperty("gitFolder", out var gf) && gf.TryGetProperty("folderUri", out var gfUri))
                            uri = gfUri.GetString();

                        var norm = NormalizeFileUri(uri);
                        if (!string.IsNullOrEmpty(norm))
                        {
                            map[id] = norm;
                            break;
                        }
                    }
                }
            }
            catch
            {
                // Ignore malformed project JSONs
            }
        }
        return map;
    }

    public IReadOnlyList<AntigravityConversation> ReadAllConversations(bool topLevelOnly = true)
        => TryReadAllConversations(topLevelOnly) ?? Array.Empty<AntigravityConversation>();

    public IReadOnlyList<AntigravityConversation>? TryReadAllConversations(bool topLevelOnly = true)
    {
        var dbPath = Path.Combine(_antigravityDataDir, "conversation_summaries.db");
        if (!File.Exists(dbPath))
            return Array.Empty<AntigravityConversation>();

        var projectMap = ReadProjectPathMap();

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var list = new List<AntigravityConversation>();
            try
            {
                var connStr = new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                    DefaultTimeout = 3
                }.ToString();

                using var con = new SqliteConnection(connStr);
                con.Open();

                using var cmd = con.CreateCommand();
                cmd.CommandText = topLevelOnly
                    ? """
                      SELECT conversation_id, title, preview, step_count, last_modified_time,
                             workspace_uris, status, project_id, not_fully_idle
                      FROM conversation_summaries
                      WHERE COALESCE(parent_conversation_id, '') = ''
                      ORDER BY last_modified_time DESC
                      """
                    : """
                      SELECT conversation_id, title, preview, step_count, last_modified_time,
                             workspace_uris, status, project_id, not_fully_idle
                      FROM conversation_summaries
                      ORDER BY last_modified_time DESC
                      """;

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.IsDBNull(0) ? "" : reader.GetString(0);
                    var title = reader.IsDBNull(1) ? "" : reader.GetString(1).Trim();
                    var preview = reader.IsDBNull(2) ? "" : reader.GetString(2).Trim();
                    var stepCount = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
                    var modRaw = reader.IsDBNull(4) ? "" : reader.GetString(4);
                    var wsRaw = reader.IsDBNull(5) ? "" : reader.GetString(5);
                    var status = reader.IsDBNull(6) ? "" : reader.GetString(6);
                    var projId = reader.IsDBNull(7) ? "" : reader.GetString(7);
                    var notIdle = !reader.IsDBNull(8) && reader.GetInt32(8) != 0;

                    if (string.IsNullOrWhiteSpace(title))
                    {
                        title = string.IsNullOrWhiteSpace(preview)
                            ? $"Conversation {id[..Math.Min(8, id.Length)]}"
                            : (preview.Length > 72 ? preview[..72] + "..." : preview);
                    }

                    DateTime.TryParse(modRaw, out var modUtc);
                    var firstWsUri = ExtractFirstUri(wsRaw);
                    var normPath = NormalizeFileUri(firstWsUri);
                    if (string.IsNullOrEmpty(normPath) && projectMap.TryGetValue(projId, out var mappedPath))
                        normPath = mappedPath;

                    var brainDir = Path.Combine(_antigravityDataDir, "brain", id);

                    list.Add(new AntigravityConversation(
                        ConversationId: id,
                        Title: title,
                        Preview: preview,
                        StepCount: stepCount,
                        LastModifiedUtc: modUtc,
                        Status: status,
                        ProjectId: projId,
                        WorkspaceUri: firstWsUri,
                        NormalizedWorkspacePath: normPath,
                        IsActive: notIdle,
                        BrainDirPath: brainDir
                    ));
                }
                return list;
            }
            catch (SqliteException) when (attempt == 0)
            {
                Thread.Sleep(200);
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    public static string ExtractFirstUri(string rawWorkspaceUris)
    {
        if (string.IsNullOrWhiteSpace(rawWorkspaceUris)) return "";
        var trimmed = rawWorkspaceUris.Trim();
        if (trimmed.StartsWith('['))
        {
            try
            {
                var arr = JsonSerializer.Deserialize<string[]>(trimmed);
                if (arr is { Length: > 0 }) return arr[0] ?? "";
            }
            catch { }
        }
        var first = trimmed.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return first.Trim('"', '\'', ' ', '[', ']');
    }

    public static string NormalizeFileUri(string? uriOrPath)
    {
        if (string.IsNullOrWhiteSpace(uriOrPath)) return "";
        var s = uriOrPath.Trim();
        try
        {
            if (s.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                s = Uri.UnescapeDataString(s);
                if (s.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                    s = s[8..];
                else
                    s = s[7..];
            }
            s = s.Replace('/', '\\').TrimEnd('\\');
            if (s.Length >= 2 && s[1] == ':')
                return Path.GetFullPath(s).TrimEnd('\\');
            return s;
        }
        catch
        {
            return s.Replace('/', '\\').TrimEnd('\\');
        }
    }
}
