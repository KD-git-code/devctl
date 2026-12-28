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
    public string DbPath { get; }

    public DevCtlDb(string? customPath = null)
    {
        DbPath = customPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DevCtl", "devctl.db");

        var dir = Path.GetDirectoryName(DbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        InitializeSchema();
    }

    private SqliteConnection OpenConnection()
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
        var con = new SqliteConnection(cs);
        con.Open();
        using var pragma = con.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
        pragma.ExecuteNonQuery();
        return con;
    }

    private void InitializeSchema()
    {
        using var con = OpenConnection();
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
            """;
        cmd.ExecuteNonQuery();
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

        return new ProjectTaskItem(id, norm, cleanTitle, cleanGroup, false, null, now, now);
    }

    public bool ToggleProjectTask(string taskId, bool isCompleted)
    {
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "UPDATE project_tasks SET is_completed = $c, updated_utc = $u WHERE id = $id";
        cmd.Parameters.AddWithValue("$c", isCompleted ? 1 : 0);
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", taskId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool UpdateProjectTask(string taskId, string title, string groupName)
    {
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "UPDATE project_tasks SET title = $t, group_name = $g, updated_utc = $u WHERE id = $id";
        cmd.Parameters.AddWithValue("$t", (title ?? "").Trim());
        cmd.Parameters.AddWithValue("$g", string.IsNullOrWhiteSpace(groupName) ? "General" : groupName.Trim());
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", taskId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool DeleteProjectTask(string taskId)
    {
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "DELETE FROM project_tasks WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", taskId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool LinkTaskDashId(string taskId, Guid? taskDashTaskId)
    {
        using var con = OpenConnection();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "UPDATE project_tasks SET taskdash_id = $td, updated_utc = $u WHERE id = $id";
        cmd.Parameters.AddWithValue("$td", taskDashTaskId.HasValue ? taskDashTaskId.Value.ToString("D") : DBNull.Value);
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", taskId);
        return cmd.ExecuteNonQuery() > 0;
    }

    private static string NormalizeProjectPath(string p)
    {
        try { return Path.GetFullPath(p).TrimEnd('\\', '/'); }
        catch { return (p ?? "").Trim(); }
    }
}
