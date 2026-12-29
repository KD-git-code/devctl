using DevCtl.Core.Models;
using DevCtl.Core.Security;
using Microsoft.Data.Sqlite;

namespace DevCtl.Infrastructure.Persistence;

/// <summary>
/// Unified local SQLite WAL store at %LOCALAPPDATA%\DevCtl\devctl.db.
/// Replaces ad-hoc JSON writes for audit logs, trust state, project metadata,
/// command MRU history, and project tasks (TaskDash bridge ready).
/// </summary>
public sealed class DevCtlDb : IProjectTaskStore
{
    private readonly object _writeLock = new();
    private int _cachedOpenTaskCount = -1;
    public string DbPath { get; }

    public DevCtlDb(string? customPath = null)
    {
        DbPath = customPath ?? Path.Combine(DevCtlConfig.ResolveDataDirectory(), "devctl.db");

        var dir = Path.GetDirectoryName(DbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        InitializeSchema();
    }

    private SqliteConnection OpenConnection(bool setWal = false)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 5
        }.ToString();
        var con = new SqliteConnection(cs);
        con.Open();
        using var pragma = con.CreateCommand();
        pragma.CommandText = setWal
            ? "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;"
            : "PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return con;
    }

    private T WithWriteRetry<T>(Func<T> action)
    {
        lock (_writeLock)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try { return action(); }
                catch (SqliteException ex) when ((ex.SqliteErrorCode == 5 || ex.SqliteErrorCode == 6) && attempt < 2)
                {
                    Thread.Sleep(120 * (attempt + 1));
                }
            }
            return action();
        }
    }

    private void WithWriteRetry(Action action)
    {
        WithWriteRetry(() => { action(); return 0; });
    }

    private void InitializeSchema()
    {
        using var con = OpenConnection(setWal: true);
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS app_preferences (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS project_meta (
                project_name TEXT PRIMARY KEY COLLATE NOCASE,
                project_path TEXT NOT NULL DEFAULT '',
                is_pinned INTEGER NOT NULL DEFAULT 0,
                is_archived INTEGER NOT NULL DEFAULT 0,
                trust_state TEXT NOT NULL DEFAULT 'Untrusted',
                note TEXT NOT NULL DEFAULT '',
                last_opened_utc TEXT NOT NULL DEFAULT '',
                updated_utc TEXT NOT NULL DEFAULT ''
            );

            CREATE TABLE IF NOT EXISTS audit_log (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                timestamp_utc TEXT NOT NULL,
                command_id TEXT NOT NULL,
                category TEXT NOT NULL,
                target TEXT NOT NULL,
                risk_level TEXT NOT NULL,
                privilege TEXT NOT NULL DEFAULT 'asInvoker',
                args_redacted TEXT NOT NULL DEFAULT '',
                outcome TEXT NOT NULL,
                exit_code INTEGER NOT NULL DEFAULT 0,
                duration_sec REAL NOT NULL DEFAULT 0.0,
                summary_redacted TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS idx_audit_time ON audit_log(timestamp_utc DESC);

            CREATE TABLE IF NOT EXISTS command_usage (
                command_id TEXT PRIMARY KEY,
                use_count INTEGER NOT NULL DEFAULT 0,
                last_used_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS project_tasks (
                id TEXT PRIMARY KEY,
                project_path TEXT NOT NULL COLLATE NOCASE,
                title TEXT NOT NULL,
                group_name TEXT NOT NULL DEFAULT 'General',
                is_completed INTEGER NOT NULL DEFAULT 0,
                taskdash_id TEXT,
                created_utc TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_tasks_proj ON project_tasks(project_path);

            CREATE TABLE IF NOT EXISTS operations_history (
                id TEXT PRIMARY KEY,
                command_id TEXT NOT NULL,
                display_name TEXT NOT NULL,
                category TEXT NOT NULL,
                target TEXT NOT NULL,
                risk_level TEXT NOT NULL,
                state TEXT NOT NULL,
                started_utc TEXT NOT NULL,
                finished_utc TEXT,
                duration_sec REAL NOT NULL DEFAULT 0.0,
                exit_code INTEGER NOT NULL DEFAULT 0,
                status_message TEXT NOT NULL DEFAULT '',
                command_preview TEXT NOT NULL DEFAULT '',
                output_redacted TEXT NOT NULL DEFAULT '',
                summary_redacted TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS idx_ops_started ON operations_history(started_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_ops_cmd_tgt ON operations_history(command_id, target, started_utc DESC);

            CREATE TABLE IF NOT EXISTS cache_entries (
                cache_key TEXT PRIMARY KEY,
                payload_json TEXT NOT NULL,
                updated_utc TEXT NOT NULL,
                expires_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS graph_node_positions (
                graph_scope TEXT NOT NULL,
                node_id TEXT NOT NULL,
                pos_x REAL NOT NULL,
                pos_y REAL NOT NULL,
                updated_utc TEXT NOT NULL,
                PRIMARY KEY (graph_scope, node_id)
            );

            CREATE TABLE IF NOT EXISTS project_clusters (
                id TEXT PRIMARY KEY COLLATE NOCASE,
                name TEXT NOT NULL,
                color_hex TEXT NOT NULL,
                default_subdir TEXT NOT NULL DEFAULT 'systems',
                is_built_in INTEGER NOT NULL DEFAULT 0,
                sort_order INTEGER NOT NULL DEFAULT 100
            );
            """;
        cmd.ExecuteNonQuery();

        TryAddColumn(con, "project_meta", "primary_cluster_id", "TEXT NOT NULL DEFAULT ''");
        TryAddColumn(con, "project_meta", "secondary_cluster_id", "TEXT NOT NULL DEFAULT ''");
        TryAddColumn(con, "project_meta", "gsw_profile", "TEXT NOT NULL DEFAULT ''");

        SeedBuiltInClusters(con);
    }

    private static void TryAddColumn(SqliteConnection con, string table, string col, string colDef)
    {
        try
        {
            using var c = con.CreateCommand();
            c.CommandText = $"ALTER TABLE {table} ADD COLUMN {col} {colDef};";
            c.ExecuteNonQuery();
        }
        catch { }
    }

    private static void SeedBuiltInClusters(SqliteConnection con)
    {
        foreach (var cl in ClusterCatalog.BuiltInDefaults())
        {
            using var c = con.CreateCommand();
            c.CommandText = """
                INSERT OR IGNORE INTO project_clusters(id, name, color_hex, default_subdir, is_built_in, sort_order)
                VALUES ($id, $n, $col, $sub, 1, $ord)
                """;
            c.Parameters.AddWithValue("$id", cl.Id);
            c.Parameters.AddWithValue("$n", cl.Name);
            c.Parameters.AddWithValue("$col", cl.ColorHex);
            c.Parameters.AddWithValue("$sub", cl.DefaultSubdir);
            c.Parameters.AddWithValue("$ord", cl.SortOrder);
            c.ExecuteNonQuery();
        }
    }

    // ==================== PREFERENCES ====================

    public string? GetPreference(string key)
    {
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_preferences WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public string GetPreference(string key, string defaultValue) => GetPreference(key) ?? defaultValue;

    public void SetPreference(string key, string value)
    {
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_preferences(key, value) VALUES ($k, $v)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    // ==================== PROJECT TRUST & METADATA ====================

    public ProjectTrustState GetTrustState(string projectName)
    {
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT trust_state FROM project_meta WHERE project_name = $n";
        cmd.Parameters.AddWithValue("$n", projectName);
        var raw = cmd.ExecuteScalar() as string;
        return Enum.TryParse<ProjectTrustState>(raw, ignoreCase: true, out var parsed)
            ? parsed
            : ProjectTrustState.Untrusted;
    }

    public Dictionary<string, ProjectTrustState> GetAllTrustStates()
    {
        var map = new Dictionary<string, ProjectTrustState>(StringComparer.OrdinalIgnoreCase);
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT project_name, trust_state FROM project_meta";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var name = r.GetString(0);
            if (Enum.TryParse<ProjectTrustState>(r.GetString(1), ignoreCase: true, out var st))
                map[name] = st;
        }
        return map;
    }

    public void SetTrustState(string projectName, string projectPath, ProjectTrustState state)
    {
        var now = DateTime.UtcNow.ToString("O");
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            INSERT INTO project_meta(project_name, project_path, trust_state, updated_utc)
            VALUES ($n, $p, $t, $u)
            ON CONFLICT(project_name) DO UPDATE SET
                project_path = CASE WHEN excluded.project_path <> '' THEN excluded.project_path ELSE project_meta.project_path END,
                trust_state = excluded.trust_state,
                updated_utc = excluded.updated_utc
            """;
        cmd.Parameters.AddWithValue("$n", projectName);
        cmd.Parameters.AddWithValue("$p", projectPath);
        cmd.Parameters.AddWithValue("$t", state.ToString());
        cmd.Parameters.AddWithValue("$u", now);
        cmd.ExecuteNonQuery();
    }

    // ==================== AUDIT LOG ====================

    public long LogAudit(
        string commandId,
        string category,
        string target,
        CommandRiskLevel risk,
        string argsRaw,
        string outcome,
        int exitCode,
        double durationSec,
        string summaryRaw,
        string privilege = "asInvoker")
    {
        var now = DateTime.UtcNow.ToString("O");
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            INSERT INTO audit_log(
                timestamp_utc, command_id, category, target, risk_level,
                privilege, args_redacted, outcome, exit_code, duration_sec, summary_redacted
            ) VALUES ($ts, $cid, $cat, $tgt, $risk, $priv, $args, $out, $code, $dur, $sum);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$ts", now);
        cmd.Parameters.AddWithValue("$cid", commandId);
        cmd.Parameters.AddWithValue("$cat", category);
        cmd.Parameters.AddWithValue("$tgt", target);
        cmd.Parameters.AddWithValue("$risk", risk.ToString());
        cmd.Parameters.AddWithValue("$priv", privilege);
        cmd.Parameters.AddWithValue("$args", SecretRedactor.Redact(argsRaw));
        cmd.Parameters.AddWithValue("$out", outcome);
        cmd.Parameters.AddWithValue("$code", exitCode);
        cmd.Parameters.AddWithValue("$dur", Math.Round(durationSec, 2));
        cmd.Parameters.AddWithValue("$sum", SecretRedactor.Redact(summaryRaw));
        var scalar = cmd.ExecuteScalar();
        return scalar is long id ? id : Convert.ToInt64(scalar);
    }

    public IReadOnlyList<AuditLogEntry> ReadAuditLog(int limit = 100, string? search = null)
    {
        var list = new List<AuditLogEntry>();
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();

        if (string.IsNullOrWhiteSpace(search))
        {
            cmd.CommandText = """
                SELECT id, timestamp_utc, command_id, category, target, risk_level,
                       privilege, args_redacted, outcome, exit_code, duration_sec, summary_redacted
                FROM audit_log
                ORDER BY id DESC
                LIMIT $lim
                """;
        }
        else
        {
            cmd.CommandText = """
                SELECT id, timestamp_utc, command_id, category, target, risk_level,
                       privilege, args_redacted, outcome, exit_code, duration_sec, summary_redacted
                FROM audit_log
                WHERE command_id LIKE $q OR category LIKE $q OR target LIKE $q OR summary_redacted LIKE $q OR outcome LIKE $q
                ORDER BY id DESC
                LIMIT $lim
                """;
            cmd.Parameters.AddWithValue("$q", $"%{search.Trim()}%");
        }
        cmd.Parameters.AddWithValue("$lim", limit);

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            DateTime.TryParse(r.GetString(1), out var dt);
            list.Add(new AuditLogEntry(
                Id: r.GetInt64(0),
                TimestampUtc: dt.ToUniversalTime(),
                CommandId: r.GetString(2),
                Category: r.GetString(3),
                Target: r.GetString(4),
                RiskLevel: r.GetString(5),
                Privilege: r.GetString(6),
                ArgsRedacted: r.GetString(7),
                Outcome: r.GetString(8),
                ExitCode: r.GetInt32(9),
                DurationSec: r.GetDouble(10),
                SummaryRedacted: r.GetString(11)
            ));
        }
        return list;
    }

    // ==================== COMMAND USAGE MRU ====================

    public void RecordCommandUse(string commandId)
    {
        var now = DateTime.UtcNow.ToString("O");
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            INSERT INTO command_usage(command_id, use_count, last_used_utc)
            VALUES ($id, 1, $ts)
            ON CONFLICT(command_id) DO UPDATE SET
                use_count = command_usage.use_count + 1,
                last_used_utc = excluded.last_used_utc
            """;
        cmd.Parameters.AddWithValue("$id", commandId);
        cmd.Parameters.AddWithValue("$ts", now);
        cmd.ExecuteNonQuery();
    }

    public Dictionary<string, CommandUsageStat> GetCommandUsageStats()
    {
        var map = new Dictionary<string, CommandUsageStat>(StringComparer.OrdinalIgnoreCase);
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT command_id, use_count, last_used_utc FROM command_usage";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = r.GetString(0);
            DateTime.TryParse(r.GetString(2), out var dt);
            map[id] = new CommandUsageStat(id, r.GetInt32(1), dt.ToUniversalTime());
        }
        return map;
    }

    // ==================== PROJECT TASKS (TASKDASH BRIDGE READY) ====================

    public IReadOnlyList<ProjectTaskItem> GetProjectTasks(string projectPath)
    {
        var list = new List<ProjectTaskItem>();
        var norm = NormalizeProjectPath(projectPath);
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT id, project_path, title, group_name, is_completed, taskdash_id, created_utc, updated_utc
            FROM project_tasks
            WHERE project_path = $p
            ORDER BY is_completed ASC, group_name ASC, created_utc DESC
            """;
        cmd.Parameters.AddWithValue("$p", norm);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            DateTime.TryParse(r.GetString(6), out var created);
            DateTime.TryParse(r.GetString(7), out var updated);
            Guid? tdGuid = !r.IsDBNull(5) && Guid.TryParse(r.GetString(5), out var parsedGuid) ? parsedGuid : null;
            list.Add(new ProjectTaskItem(
                Id: r.GetString(0),
                ProjectPath: r.GetString(1),
                Title: r.GetString(2),
                GroupName: r.GetString(3),
                IsCompleted: r.GetInt32(4) != 0,
                TaskDashTaskId: tdGuid,
                CreatedUtc: created.ToUniversalTime(),
                UpdatedUtc: updated.ToUniversalTime()));
        }
        return list;
    }

    public ProjectTaskItem AddProjectTask(string projectPath, string title, string groupName = "General")
    {
        var id = Guid.NewGuid().ToString("D");
        var norm = NormalizeProjectPath(projectPath);
        var cleanTitle = (title ?? "").Trim();
        var cleanGroup = string.IsNullOrWhiteSpace(groupName) ? "General" : groupName.Trim();
        var now = DateTime.UtcNow;
        var iso = now.ToString("O");

        WithWriteRetry(() =>
        {
            using var con = OpenConnection();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """
                INSERT INTO project_tasks(id, project_path, title, group_name, is_completed, taskdash_id, created_utc, updated_utc)
                VALUES ($id, $p, $t, $g, 0, NULL, $c, $u)
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$p", norm);
            cmd.Parameters.AddWithValue("$t", cleanTitle);
            cmd.Parameters.AddWithValue("$g", cleanGroup);
            cmd.Parameters.AddWithValue("$c", iso);
            cmd.Parameters.AddWithValue("$u", iso);
            cmd.ExecuteNonQuery();
        });
        _cachedOpenTaskCount = -1;

        return new ProjectTaskItem(id, norm, cleanTitle, cleanGroup, false, null, now, now);
    }

    public bool ToggleProjectTask(string taskId, bool isCompleted)
    {
        var ok = WithWriteRetry(() =>
        {
            using var con = OpenConnection();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "UPDATE project_tasks SET is_completed = $c, updated_utc = $u WHERE id = $id";
            cmd.Parameters.AddWithValue("$c", isCompleted ? 1 : 0);
            cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$id", taskId);
            return cmd.ExecuteNonQuery() > 0;
        });
        _cachedOpenTaskCount = -1;
        return ok;
    }

    public bool UpdateProjectTask(string taskId, string title, string groupName)
    {
        return WithWriteRetry(() =>
        {
            using var con = OpenConnection();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "UPDATE project_tasks SET title = $t, group_name = $g, updated_utc = $u WHERE id = $id";
            cmd.Parameters.AddWithValue("$t", (title ?? "").Trim());
            cmd.Parameters.AddWithValue("$g", string.IsNullOrWhiteSpace(groupName) ? "General" : groupName.Trim());
            cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$id", taskId);
            return cmd.ExecuteNonQuery() > 0;
        });
    }

    public bool DeleteProjectTask(string taskId)
    {
        var ok = WithWriteRetry(() =>
        {
            using var con = OpenConnection();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "DELETE FROM project_tasks WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", taskId);
            return cmd.ExecuteNonQuery() > 0;
        });
        _cachedOpenTaskCount = -1;
        return ok;
    }

    public bool LinkTaskDashId(string taskId, Guid? taskDashTaskId)
    {
        return WithWriteRetry(() =>
        {
            using var con = OpenConnection();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "UPDATE project_tasks SET taskdash_id = $td, updated_utc = $u WHERE id = $id";
            cmd.Parameters.AddWithValue("$td", taskDashTaskId.HasValue ? taskDashTaskId.Value.ToString("D") : DBNull.Value);
            cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$id", taskId);
            return cmd.ExecuteNonQuery() > 0;
        });
    }

    public int GetTotalOpenTaskCount()
    {
        // Synchronize cache read/populate with _writeLock so concurrent Add/Toggle/Delete cannot leave a stale count
        lock (_writeLock)
        {
            if (_cachedOpenTaskCount >= 0) return _cachedOpenTaskCount;
            using var con = OpenConnection();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM project_tasks WHERE is_completed = 0";
            var count = Convert.ToInt32(cmd.ExecuteScalar());
            _cachedOpenTaskCount = count;
            return count;
        }
    }

    private static string NormalizeProjectPath(string p)
    {
        try { return Path.GetFullPath(p).TrimEnd('\\', '/'); }
        catch { return (p ?? "").Trim(); }
    }

    // ==================== PERSISTENT OPERATIONS HISTORY ====================

    public void SaveOperation(OperationSnapshot op, int maxRetained = 100)
    {
        const int maxOutputChars = 131_072; // 128 KB cap per op to keep devctl.db lean
        var joinedOutput = string.Join("\n", op.OutputLines);
        if (joinedOutput.Length > maxOutputChars)
            joinedOutput = joinedOutput[..maxOutputChars] + "\n... [truncated at 128 KB]";

        var safeOutput = SecretRedactor.Redact(joinedOutput);
        var safePreview = SecretRedactor.Redact(op.CommandPreview);
        var safeSummary = SecretRedactor.Redact(op.Summary);
        var safeStatus = SecretRedactor.Redact(op.StatusMessage);

        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            INSERT INTO operations_history(
                id, command_id, display_name, category, target, risk_level, state,
                started_utc, finished_utc, duration_sec, exit_code, status_message,
                command_preview, output_redacted, summary_redacted
            ) VALUES (
                $id, $cid, $name, $cat, $tgt, $risk, $st,
                $start, $fin, $dur, $code, $msg,
                $prev, $out, $sum
            )
            ON CONFLICT(id) DO UPDATE SET
                state = excluded.state,
                finished_utc = excluded.finished_utc,
                duration_sec = excluded.duration_sec,
                exit_code = excluded.exit_code,
                status_message = excluded.status_message,
                output_redacted = excluded.output_redacted,
                summary_redacted = excluded.summary_redacted;

            DELETE FROM operations_history
            WHERE id NOT IN (
                SELECT id FROM operations_history ORDER BY started_utc DESC LIMIT $keep
            );
            """;
        cmd.Parameters.AddWithValue("$id", op.Id);
        cmd.Parameters.AddWithValue("$cid", op.CommandId);
        cmd.Parameters.AddWithValue("$name", op.DisplayName);
        cmd.Parameters.AddWithValue("$cat", op.Category);
        cmd.Parameters.AddWithValue("$tgt", op.Target);
        cmd.Parameters.AddWithValue("$risk", op.RiskLevel.ToString());
        cmd.Parameters.AddWithValue("$st", op.State.ToString());
        cmd.Parameters.AddWithValue("$start", op.StartedUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$fin", op.FinishedUtc.HasValue ? op.FinishedUtc.Value.ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("$dur", Math.Round(op.DurationSec, 2));
        cmd.Parameters.AddWithValue("$code", op.ExitCode);
        cmd.Parameters.AddWithValue("$msg", safeStatus);
        cmd.Parameters.AddWithValue("$prev", safePreview);
        cmd.Parameters.AddWithValue("$out", safeOutput);
        cmd.Parameters.AddWithValue("$sum", safeSummary);
        cmd.Parameters.AddWithValue("$keep", Math.Clamp(maxRetained, 10, 500));
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<OperationSnapshot> LoadRecentOperations(int limit = 80)
    {
        var list = new List<OperationSnapshot>();
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT id, command_id, display_name, category, target, risk_level, state,
                   started_utc, finished_utc, duration_sec, exit_code, status_message,
                   command_preview, output_redacted, summary_redacted
            FROM operations_history
            ORDER BY started_utc DESC
            LIMIT $lim
            """;
        cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 200));

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            Enum.TryParse<CommandRiskLevel>(r.GetString(5), true, out var risk);
            Enum.TryParse<OperationState>(r.GetString(6), true, out var state);
            // Any op that was still Running when the app crashed/closed is marked Cancelled
            if (state is OperationState.Queued or OperationState.Running)
                state = OperationState.Cancelled;

            DateTime.TryParse(r.GetString(7), out var started);
            DateTime? finished = !r.IsDBNull(8) && DateTime.TryParse(r.GetString(8), out var finDt)
                ? finDt.ToUniversalTime() : null;

            var rawOut = r.GetString(13);
            var lines = string.IsNullOrEmpty(rawOut)
                ? Array.Empty<string>()
                : rawOut.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();

            list.Add(new OperationSnapshot(
                Id: r.GetString(0),
                CommandId: r.GetString(1),
                DisplayName: r.GetString(2),
                Category: r.GetString(3),
                Target: r.GetString(4),
                RiskLevel: risk,
                State: state,
                StartedUtc: started.ToUniversalTime(),
                FinishedUtc: finished,
                DurationSec: r.GetDouble(9),
                ExitCode: r.GetInt32(10),
                ProgressPercent: state == OperationState.Succeeded ? 100 : null,
                StatusMessage: r.GetString(11),
                CommandPreview: r.GetString(12),
                OutputLines: lines,
                Summary: r.GetString(14)));
        }
        return list;
    }

    public int ClearCompletedOperationsHistory()
    {
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "DELETE FROM operations_history";
        return cmd.ExecuteNonQuery();
    }

    public string? FindOperationOutputForAudit(string commandId, string target, DateTime auditUtc)
    {
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT output_redacted, started_utc
            FROM operations_history
            WHERE command_id = $cid AND target = $tgt
            ORDER BY ABS(strftime('%s', started_utc) - strftime('%s', $ts)) ASC
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$cid", commandId);
        cmd.Parameters.AddWithValue("$tgt", target);
        cmd.Parameters.AddWithValue("$ts", auditUtc.ToUniversalTime().ToString("O"));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        if (DateTime.TryParse(r.GetString(1), out var opStart))
        {
            // Only match if within 10 minutes of the audit event
            if (Math.Abs((auditUtc.ToUniversalTime() - opStart.ToUniversalTime()).TotalMinutes) > 10)
                return null;
        }
        return r.GetString(0);
    }

    // ==================== L2 PERSISTENT CACHE ENTRIES ====================

    public void SetCacheEntry(string key, string payloadJson, TimeSpan ttl)
    {
        var now = DateTime.UtcNow;
        WithWriteRetry(() =>
        {
            using var con = OpenConnection();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """
                INSERT INTO cache_entries(cache_key, payload_json, updated_utc, expires_utc)
                VALUES ($k, $p, $u, $e)
                ON CONFLICT(cache_key) DO UPDATE SET
                    payload_json = excluded.payload_json,
                    updated_utc = excluded.updated_utc,
                    expires_utc = excluded.expires_utc
                """;
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$p", payloadJson);
            cmd.Parameters.AddWithValue("$u", now.ToString("O"));
            cmd.Parameters.AddWithValue("$e", now.Add(ttl).ToString("O"));
            cmd.ExecuteNonQuery();
        });
    }

    public bool TryGetCacheEntry(string key, out string payloadJson, out bool isExpired)
    {
        payloadJson = "";
        isExpired = true;
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT payload_json, expires_utc FROM cache_entries WHERE cache_key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return false;
        payloadJson = r.GetString(0);
        if (DateTime.TryParse(r.GetString(1), out var exp))
            isExpired = DateTime.UtcNow > exp.ToUniversalTime();
        return true;
    }

    public int InvalidateCachePrefix(string prefix)
    {
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "DELETE FROM cache_entries WHERE cache_key LIKE $p";
        cmd.Parameters.AddWithValue("$p", prefix + "%");
        return cmd.ExecuteNonQuery();
    }

    // ==================== INTELLIGENCE GRAPH PERSISTED NODE POSITIONS ====================

    public Dictionary<string, (double X, double Y)> LoadNodePositions(string graphScope = "default")
    {
        var map = new Dictionary<string, (double X, double Y)>(StringComparer.OrdinalIgnoreCase);
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT node_id, pos_x, pos_y FROM graph_node_positions WHERE graph_scope = $s";
        cmd.Parameters.AddWithValue("$s", graphScope);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            map[r.GetString(0)] = (r.GetDouble(1), r.GetDouble(2));
        return map;
    }

    public void SaveNodePosition(string nodeId, double x, double y, string graphScope = "default")
    {
        WithWriteRetry(() =>
        {
            using var con = OpenConnection();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """
                INSERT INTO graph_node_positions(graph_scope, node_id, pos_x, pos_y, updated_utc)
                VALUES ($s, $id, $x, $y, $u)
                ON CONFLICT(graph_scope, node_id) DO UPDATE SET
                    pos_x = excluded.pos_x,
                    pos_y = excluded.pos_y,
                    updated_utc = excluded.updated_utc
                """;
            cmd.Parameters.AddWithValue("$s", graphScope);
            cmd.Parameters.AddWithValue("$id", nodeId);
            cmd.Parameters.AddWithValue("$x", Math.Round(x, 1));
            cmd.Parameters.AddWithValue("$y", Math.Round(y, 1));
            cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        });
    }

    public int ClearNodePositions(string graphScope = "default")
    {
        return WithWriteRetry(() =>
        {
            using var con = OpenConnection();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "DELETE FROM graph_node_positions WHERE graph_scope = $s";
            cmd.Parameters.AddWithValue("$s", graphScope);
            return cmd.ExecuteNonQuery();
        });
    }

    // ==================== CUSTOM PROJECT CLUSTERS & PROJECT METADATA ====================

    public IReadOnlyList<ProjectClusterDefinition> GetClusters()
    {
        var list = new List<ProjectClusterDefinition>();
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, color_hex, default_subdir, is_built_in, sort_order
            FROM project_clusters
            ORDER BY sort_order ASC, name ASC
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new ProjectClusterDefinition(
                Id: r.GetString(0),
                Name: r.GetString(1),
                ColorHex: r.GetString(2),
                DefaultSubdir: r.GetString(3),
                IsBuiltIn: r.GetInt32(4) != 0,
                SortOrder: r.GetInt32(5)));
        }
        return list.Count > 0 ? list : ClusterCatalog.BuiltInDefaults();
    }

    public (bool Ok, string Message, ProjectClusterDefinition? Saved) UpsertCluster(
        string name,
        string? colorHex = null,
        string? defaultSubdir = null,
        string? existingId = null)
    {
        var cleanName = (name ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanName) || cleanName.Length > 32)
            return (false, "Cluster name must be 1–32 characters.", null);

        var id = string.IsNullOrWhiteSpace(existingId) ? ClusterCatalog.NormalizeId(cleanName) : existingId.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(id) || id.Length > 32)
            return (false, "Cluster name must include letters or digits.", null);

        var existing = GetClusters();
        var match = existing.FirstOrDefault(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        var chosenColor = ClusterCatalog.IsValidHexColor(colorHex)
            ? colorHex!.Trim().ToUpperInvariant()
            : match?.ColorHex ?? ClusterCatalog.PickUniqueRandomColor(existing.Select(c => c.ColorHex));

        var subdir = string.IsNullOrWhiteSpace(defaultSubdir)
            ? (match?.DefaultSubdir ?? "systems")
            : defaultSubdir.Trim().Trim('\\', '/');
        if (subdir.Contains("..", StringComparison.Ordinal))
            return (false, "Invalid folder subdirectory.", null);

        int sortOrder = match?.SortOrder ?? (existing.Count > 0 ? existing.Max(c => c.SortOrder) + 1 : 10);
        bool isBuiltIn = match?.IsBuiltIn ?? false;

        WithWriteRetry(() =>
        {
            using var con = OpenConnection();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """
                INSERT INTO project_clusters(id, name, color_hex, default_subdir, is_built_in, sort_order)
                VALUES ($id, $n, $col, $sub, $bi, $ord)
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    color_hex = excluded.color_hex,
                    default_subdir = excluded.default_subdir
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$n", cleanName);
            cmd.Parameters.AddWithValue("$col", chosenColor);
            cmd.Parameters.AddWithValue("$sub", subdir);
            cmd.Parameters.AddWithValue("$bi", isBuiltIn ? 1 : 0);
            cmd.Parameters.AddWithValue("$ord", sortOrder);
            cmd.ExecuteNonQuery();
        });

        var saved = new ProjectClusterDefinition(id, cleanName, chosenColor, subdir, isBuiltIn, sortOrder);
        return (true, $"Saved cluster '{cleanName}' ({chosenColor})", saved);
    }

    public (bool Ok, string Message) DeleteCluster(string id)
    {
        var clean = (id ?? "").Trim().ToLowerInvariant();
        var match = GetClusters().FirstOrDefault(c => c.Id.Equals(clean, StringComparison.OrdinalIgnoreCase));
        if (match is null) return (false, $"Cluster '{clean}' not found.");
        if (match.IsBuiltIn) return (false, $"Built-in cluster '{match.Name}' cannot be deleted (customize its color instead).");

        WithWriteRetry(() =>
        {
            using var con = OpenConnection();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """
                DELETE FROM project_clusters WHERE id = $id;
                UPDATE project_meta SET primary_cluster_id = '' WHERE primary_cluster_id = $id;
                UPDATE project_meta SET secondary_cluster_id = '' WHERE secondary_cluster_id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", clean);
            cmd.ExecuteNonQuery();
        });
        return (true, $"Deleted custom cluster '{match.Name}'");
    }

    public sealed record ProjectMetaRecord(
        ProjectTrustState TrustState,
        string PrimaryClusterId,
        string SecondaryClusterId,
        string GswProfile
    );

    public Dictionary<string, ProjectMetaRecord> GetAllProjectMeta()
    {
        var map = new Dictionary<string, ProjectMetaRecord>(StringComparer.OrdinalIgnoreCase);
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT project_name, trust_state, primary_cluster_id, secondary_cluster_id, gsw_profile FROM project_meta";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var trust = Enum.TryParse<ProjectTrustState>(r.GetString(1), true, out var ts) ? ts : ProjectTrustState.Untrusted;
            map[r.GetString(0)] = new ProjectMetaRecord(
                TrustState: trust,
                PrimaryClusterId: r.IsDBNull(2) ? "" : r.GetString(2),
                SecondaryClusterId: r.IsDBNull(3) ? "" : r.GetString(3),
                GswProfile: r.IsDBNull(4) ? "" : r.GetString(4));
        }
        return map;
    }

    public void SetProjectClusters(string projectName, string projectPath, string? primaryClusterId, string? secondaryClusterId)
    {
        var p = (primaryClusterId ?? "").Trim().ToLowerInvariant();
        var s = (secondaryClusterId ?? "").Trim().ToLowerInvariant();
        if (s.Equals(p, StringComparison.OrdinalIgnoreCase)) s = "";

        WithWriteRetry(() =>
        {
            using var con = OpenConnection();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """
                INSERT INTO project_meta(project_name, project_path, primary_cluster_id, secondary_cluster_id, updated_utc)
                VALUES ($n, $path, $p, $s, $u)
                ON CONFLICT(project_name) DO UPDATE SET
                    project_path = CASE WHEN excluded.project_path <> '' THEN excluded.project_path ELSE project_meta.project_path END,
                    primary_cluster_id = excluded.primary_cluster_id,
                    secondary_cluster_id = excluded.secondary_cluster_id,
                    updated_utc = excluded.updated_utc
                """;
            cmd.Parameters.AddWithValue("$n", projectName);
            cmd.Parameters.AddWithValue("$path", projectPath);
            cmd.Parameters.AddWithValue("$p", p);
            cmd.Parameters.AddWithValue("$s", s);
            cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        });
    }

    public void SetProjectGswProfile(string projectName, string projectPath, string? gswProfileId)
    {
        var g = (gswProfileId ?? "").Trim().ToLowerInvariant();
        WithWriteRetry(() =>
        {
            using var con = OpenConnection();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """
                INSERT INTO project_meta(project_name, project_path, gsw_profile, updated_utc)
                VALUES ($n, $path, $g, $u)
                ON CONFLICT(project_name) DO UPDATE SET
                    project_path = CASE WHEN excluded.project_path <> '' THEN excluded.project_path ELSE project_meta.project_path END,
                    gsw_profile = excluded.gsw_profile,
                    updated_utc = excluded.updated_utc
                """;
            cmd.Parameters.AddWithValue("$n", projectName);
            cmd.Parameters.AddWithValue("$path", projectPath);
            cmd.Parameters.AddWithValue("$g", g);
            cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        });
    }

    // ==================== MODULAR CONFIG, CONNECTORS & IDENTITY MODE ====================

    public GitIdentityMode GetGitIdentityMode()
    {
        var raw = GetPreference("git.identity_mode", "gsw");
        return string.Equals(raw, "gcm", StringComparison.OrdinalIgnoreCase)
            ? GitIdentityMode.NativeGcm
            : GitIdentityMode.Gsw;
    }

    public void SetGitIdentityMode(GitIdentityMode mode)
        => SetPreference("git.identity_mode", mode == GitIdentityMode.NativeGcm ? "gcm" : "gsw");

    public bool IsConnectorEnabled(string connectorId, bool defaultEnabled = true)
    {
        var key = $"connector.{connectorId.Trim().ToLowerInvariant()}.enabled";
        var raw = GetPreference(key, defaultEnabled ? "true" : "false");
        return !string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase);
    }

    public void SetConnectorEnabled(string connectorId, bool enabled)
    {
        var key = $"connector.{connectorId.Trim().ToLowerInvariant()}.enabled";
        SetPreference(key, enabled ? "true" : "false");
    }

    public string? GetConfiguredDevRoot()
    {
        var v = GetPreference("workspace.dev_root", "").Trim();
        return string.IsNullOrWhiteSpace(v) ? null : v;
    }

    public void SetConfiguredDevRoot(string devRoot)
        => SetPreference("workspace.dev_root", (devRoot ?? "").Trim());

    public string? GetConfiguredVaultsRoot()
    {
        var v = GetPreference("workspace.vaults_root", "").Trim();
        return string.IsNullOrWhiteSpace(v) ? null : v;
    }

    public void SetConfiguredVaultsRoot(string vaultsRoot)
        => SetPreference("workspace.vaults_root", (vaultsRoot ?? "").Trim());

    public bool IsOnboardingCompleted()
        => string.Equals(GetPreference("onboarding.completed", "false"), "true", StringComparison.OrdinalIgnoreCase);

    public void SetOnboardingCompleted(bool completed)
        => SetPreference("onboarding.completed", completed ? "true" : "false");

    public bool ShouldShowFirstRunOnboarding()
    {
        if (IsOnboardingCompleted())
            return false;

        // Upgrade-safe: if this DB already contains user data or a configured dev root,
        // mark onboarding completed automatically so existing users never see a surprise wizard.
        bool isExistingUser = !string.IsNullOrWhiteSpace(GetConfiguredDevRoot());
        if (!isExistingUser)
        {
            using var con = OpenConnection();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """
                SELECT (EXISTS (SELECT 1 FROM project_meta LIMIT 1))
                    OR (EXISTS (SELECT 1 FROM audit_log LIMIT 1))
                """;
            var scalar = cmd.ExecuteScalar();
            isExistingUser = scalar is long l ? l != 0 : scalar is int i && i != 0;
        }

        if (isExistingUser)
        {
            SetOnboardingCompleted(true);
            return false;
        }

        return true;
    }
}
