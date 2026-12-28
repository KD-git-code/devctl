using DevCtl.Core.Models;
using DevCtl.Core.Security;
using Microsoft.Data.Sqlite;

namespace DevCtl.Infrastructure.Persistence;

/// <summary>
/// Unified local SQLite WAL store at %LOCALAPPDATA%\DevCtl\devctl.db.
/// Replaces ad-hoc JSON writes for audit logs, trust state, project metadata,
/// command MRU history, and project tasks (TaskDash bridge ready).
/// </summary>
public sealed class DevCtlDb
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
}
