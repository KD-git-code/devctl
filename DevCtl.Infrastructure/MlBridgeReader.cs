using DevCtl.Core.Models;
using Microsoft.Data.Sqlite;

namespace DevCtl.Infrastructure;

public sealed class MlBridgeReader
{
    private readonly string _dbPath;

    public MlBridgeReader(string dbPath)
    {
        _dbPath = dbPath;
    }

    public IReadOnlyList<MlBridgeRunInfo> ReadRecentRuns(int limit = 100)
        => TryReadRecentRuns(limit) ?? Array.Empty<MlBridgeRunInfo>();

    public IReadOnlyList<MlBridgeRunInfo>? TryReadRecentRuns(int limit = 100)
    {
        if (!File.Exists(_dbPath))
            return Array.Empty<MlBridgeRunInfo>();

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var result = new List<MlBridgeRunInfo>();
            try
            {
                var connStr = new SqliteConnectionStringBuilder
                {
                    DataSource = _dbPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                    DefaultTimeout = 3
                }.ToString();

                using var con = new SqliteConnection(connStr);
                con.Open();

                using var cmd = con.CreateCommand();
                cmd.CommandText = """
                    SELECT id, created_at, project, action, tag, git_sha, git_dirty,
                           kaggle_ref, artifact_path, status, duration_sec
                    FROM runs
                    ORDER BY id DESC
                    LIMIT $limit
                    """;
                cmd.Parameters.AddWithValue("$limit", limit);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    result.Add(new MlBridgeRunInfo(
                        Id: r.GetInt64(0),
                        CreatedAtUtc: r.IsDBNull(1) ? "" : r.GetString(1),
                        Project: r.IsDBNull(2) ? "" : r.GetString(2),
                        Action: r.IsDBNull(3) ? "" : r.GetString(3),
                        Tag: r.IsDBNull(4) ? "" : r.GetString(4),
                        GitSha: r.IsDBNull(5) ? "" : r.GetString(5),
                        GitDirty: !r.IsDBNull(6) && r.GetInt32(6) != 0,
                        KaggleRef: r.IsDBNull(7) ? "" : r.GetString(7),
                        ArtifactPath: r.IsDBNull(8) ? "" : r.GetString(8),
                        Status: r.IsDBNull(9) ? "" : r.GetString(9),
                        DurationSec: r.IsDBNull(10) ? 0.0 : r.GetDouble(10)
                    ));
                }
                return result;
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
}
