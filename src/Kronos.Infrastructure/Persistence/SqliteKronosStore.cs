using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Microsoft.Data.Sqlite;

namespace Kronos.Infrastructure.Persistence;

/// <summary>Base SQLite locale : source de vérité, utilisable sans réseau.</summary>
public sealed class SqliteKronosStore :
    ITimeEntryRepository, IWorkItemRepository, IConnectorRepository, IMeetingRepository,
    ISettingsStore, IRuntimeStateStore, IAlertLog
{
    private const string SettingsKey = "settings";
    private const string RunningTimerKey = "runtime.timer";
    private const string LastCallSyncKey = "runtime.lastCallSync";

    /// <summary>Types numériques de la v1 → identifiants de descripteurs.</summary>
    private static readonly string[] LegacyKinds = ["", "jira", "azure-devops", "kantree", "zoho-projects"];
    private readonly string _connectionString;
    private readonly ISecretProtector _protector;

    public SqliteKronosStore(string databasePath, ISecretProtector protector)
    {
        _protector = protector;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();
        Migrate();
    }

    private void Migrate()
    {
        using var c = Open();
        Exec(c, """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS entries (
                id TEXT PRIMARY KEY, date TEXT NOT NULL, start TEXT NULL, duration_s INTEGER NOT NULL,
                work_item_key TEXT NULL, work_item_label TEXT NOT NULL, project TEXT NOT NULL, connector_id TEXT NOT NULL,
                comment TEXT NOT NULL, source INTEGER NOT NULL, sync_status INTEGER NOT NULL,
                remote_id TEXT NULL, sync_error TEXT NULL, updated_at TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_entries_date ON entries(date);
            CREATE INDEX IF NOT EXISTS ix_entries_sync ON entries(sync_status);
            CREATE TABLE IF NOT EXISTS work_items (
                key TEXT PRIMARY KEY, connector_id TEXT NOT NULL, external_id TEXT NOT NULL, title TEXT NOT NULL,
                project TEXT NOT NULL, status TEXT NOT NULL, url TEXT NOT NULL, last_used TEXT NULL);
            CREATE TABLE IF NOT EXISTS connectors (
                id TEXT PRIMARY KEY, name TEXT NOT NULL, kind INTEGER NOT NULL, base_url TEXT NOT NULL,
                project TEXT NOT NULL, user_name TEXT NOT NULL, secret TEXT NOT NULL, work_item_type TEXT NOT NULL,
                enabled INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS meetings (
                id TEXT PRIMARY KEY, start_at TEXT NOT NULL, end_at TEXT NOT NULL, title TEXT NOT NULL,
                participants TEXT NOT NULL, status INTEGER NOT NULL, time_entry_id TEXT NULL);
            CREATE INDEX IF NOT EXISTS ix_meetings_start ON meetings(start_at);
            CREATE TABLE IF NOT EXISTS kv (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS alert_log (rule_id TEXT NOT NULL, date TEXT NOT NULL, PRIMARY KEY (rule_id, date));
            """);

        // v2 : réunions issues de Microsoft Graph
        AddColumnIfMissing(c, "meetings", "external_id", "TEXT NULL");
        AddColumnIfMissing(c, "meetings", "source", "INTEGER NOT NULL DEFAULT 0");
        Exec(c, "CREATE INDEX IF NOT EXISTS ix_meetings_external ON meetings(external_id)");

        // v3 : connecteurs Kantree / Zoho
        AddColumnIfMissing(c, "connectors", "options", "TEXT NOT NULL DEFAULT ''");
        AddColumnIfMissing(c, "work_items", "reference", "TEXT NULL");

        // v4 : type de connecteur textuel (registre extensible)
        AddColumnIfMissing(c, "connectors", "type", "TEXT NOT NULL DEFAULT ''");
        for (int i = 1; i < LegacyKinds.Length; i++)
            Exec(c, $"UPDATE connectors SET type = '{LegacyKinds[i]}' WHERE type = '' AND kind = {i}");
    }

    private static void AddColumnIfMissing(SqliteConnection c, string table, string column, string definition)
    {
        using var check = Command(c, $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $n", ("$n", column));
        if (Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
            Exec(c, $"ALTER TABLE {table} ADD COLUMN {column} {definition}");
    }

    // ---------- Saisies ----------

    public Task<IReadOnlyList<TimeEntry>> GetEntriesAsync(DateOnly from, DateOnly to) =>
        QueryAsync("SELECT * FROM entries WHERE date >= $from AND date <= $to ORDER BY date, start",
            ReadEntry, ("$from", D(from)), ("$to", D(to)));

    public Task<IReadOnlyList<TimeEntry>> GetEntriesBySyncStatusAsync(SyncStatus status) =>
        QueryAsync("SELECT * FROM entries WHERE sync_status = $s ORDER BY date", ReadEntry, ("$s", (int)status));

    public async Task<TimeEntry?> GetEntryAsync(Guid id) =>
        (await QueryAsync("SELECT * FROM entries WHERE id = $id", ReadEntry, ("$id", id.ToString()))).FirstOrDefault();

    public Task SaveEntryAsync(TimeEntry e) => ExecAsync("""
        INSERT INTO entries VALUES ($id,$date,$start,$dur,$wik,$wil,$proj,$con,$com,$src,$sync,$rid,$err,$upd)
        ON CONFLICT(id) DO UPDATE SET date=$date, start=$start, duration_s=$dur, work_item_key=$wik,
            work_item_label=$wil, project=$proj, connector_id=$con, comment=$com, source=$src, sync_status=$sync,
            remote_id=$rid, sync_error=$err, updated_at=$upd
        """,
        ("$id", e.Id.ToString()), ("$date", D(e.Date)), ("$start", T(e.Start)), ("$dur", (long)e.Duration.TotalSeconds),
        ("$wik", e.WorkItemKey), ("$wil", e.WorkItemLabel), ("$proj", e.Project), ("$con", e.ConnectorId.ToString()),
        ("$com", e.Comment), ("$src", (int)e.Source), ("$sync", (int)e.SyncStatus), ("$rid", e.RemoteId),
        ("$err", e.SyncError), ("$upd", T(e.UpdatedAt)));

    public Task DeleteEntryAsync(Guid id) => ExecAsync("DELETE FROM entries WHERE id = $id", ("$id", id.ToString()));

    private static TimeEntry ReadEntry(SqliteDataReader r) => new()
    {
        Id = Guid.Parse(r.GetString(0)),
        Date = DateOnly.ParseExact(r.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture),
        Start = ParseT(r, 2),
        Duration = TimeSpan.FromSeconds(r.GetInt64(3)),
        WorkItemKey = r.IsDBNull(4) ? null : r.GetString(4),
        WorkItemLabel = r.GetString(5),
        Project = r.GetString(6),
        ConnectorId = Guid.Parse(r.GetString(7)),
        Comment = r.GetString(8),
        Source = (EntrySource)r.GetInt32(9),
        SyncStatus = (SyncStatus)r.GetInt32(10),
        RemoteId = r.IsDBNull(11) ? null : r.GetString(11),
        SyncError = r.IsDBNull(12) ? null : r.GetString(12),
        UpdatedAt = ParseT(r, 13) ?? default,
    };

    // ---------- Tickets ----------

    public Task<IReadOnlyList<WorkItem>> SearchWorkItemsAsync(string? text, int limit = 30)
    {
        if (string.IsNullOrWhiteSpace(text))
            return QueryAsync("SELECT * FROM work_items ORDER BY last_used IS NULL, last_used DESC, title LIMIT $l",
                ReadWorkItem, ("$l", limit));
        return QueryAsync("""
            SELECT * FROM work_items
            WHERE external_id LIKE $t OR title LIKE $t OR project LIKE $t OR reference LIKE $t
            ORDER BY last_used IS NULL, last_used DESC, title LIMIT $l
            """, ReadWorkItem, ("$t", $"%{text.Trim()}%"), ("$l", limit));
    }

    public async Task<WorkItem?> GetWorkItemAsync(string key) =>
        (await QueryAsync("SELECT * FROM work_items WHERE key = $k", ReadWorkItem, ("$k", key))).FirstOrDefault();

    public async Task SaveWorkItemsAsync(IEnumerable<WorkItem> items)
    {
        await using var c = Open();
        await using var tx = c.BeginTransaction();
        foreach (var w in items)
        {
            await using var cmd = Command(c, """
                INSERT INTO work_items (key, connector_id, external_id, title, project, status, url, last_used, reference)
                VALUES ($k,$c,$e,$t,$p,$s,$u,$lu,$r)
                ON CONFLICT(key) DO UPDATE SET title=$t, project=$p, status=$s, url=$u,
                    last_used = COALESCE($lu, work_items.last_used), reference = COALESCE($r, work_items.reference)
                """,
                ("$k", w.Key), ("$c", w.ConnectorId.ToString()), ("$e", w.ExternalId), ("$t", w.Title),
                ("$p", w.Project), ("$s", w.Status), ("$u", w.Url), ("$lu", T(w.LastUsed)), ("$r", w.Reference));
            cmd.Transaction = tx;
            await cmd.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }

    public async Task<int> NextLocalWorkItemNumberAsync()
    {
        await using var c = Open();
        await using var cmd = Command(c, """
            SELECT COALESCE(MAX(CAST(SUBSTR(external_id, 5) AS INTEGER)), 0) FROM work_items
            WHERE connector_id = $c AND external_id LIKE 'LOC-%'
            """, ("$c", ConnectorConfig.LocalId.ToString()));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) + 1;
    }

    private static WorkItem ReadWorkItem(SqliteDataReader r) => new()
    {
        ConnectorId = Guid.Parse(r.GetString(1)),
        ExternalId = r.GetString(2),
        Title = r.GetString(3),
        Project = r.GetString(4),
        Status = r.GetString(5),
        Url = r.GetString(6),
        LastUsed = ParseT(r, 7),
        Reference = r.IsDBNull(8) ? null : r.GetString(8),
    };

    // ---------- Connecteurs ----------

    public Task<IReadOnlyList<ConnectorConfig>> GetConnectorsAsync() =>
        QueryAsync("SELECT id, name, type, base_url, project, user_name, secret, work_item_type, enabled, options FROM connectors ORDER BY name", r => new ConnectorConfig
        {
            Id = Guid.Parse(r.GetString(0)),
            Name = r.GetString(1),
            Type = r.GetString(2),
            BaseUrl = r.GetString(3),
            Project = r.GetString(4),
            UserName = r.GetString(5),
            Secret = _protector.Unprotect(r.GetString(6)),
            DefaultWorkItemType = r.GetString(7),
            Enabled = r.GetInt32(8) == 1,
            Options = ReadOptions(_protector.Unprotect(r.GetString(9))),
        });

    private static Dictionary<string, string> ReadOptions(string json)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return options;
        try
        {
            foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? []) options[k] = v;
        }
        catch (JsonException) { }
        return options;
    }

    public Task SaveConnectorAsync(ConnectorConfig c) => ExecAsync("""
        INSERT INTO connectors (id, name, kind, type, base_url, project, user_name, secret, work_item_type, enabled, options)
        VALUES ($id,$n,0,$k,$u,$p,$un,$s,$t,$e,$o)
        ON CONFLICT(id) DO UPDATE SET name=$n, type=$k, base_url=$u, project=$p, user_name=$un, secret=$s,
            work_item_type=$t, enabled=$e, options=$o
        """,
        ("$id", c.Id.ToString()), ("$n", c.Name), ("$k", c.Type), ("$u", c.BaseUrl.Trim().TrimEnd('/')),
        ("$p", c.Project.Trim()), ("$un", c.UserName.Trim()), ("$s", _protector.Protect(c.Secret)),
        ("$t", string.IsNullOrWhiteSpace(c.DefaultWorkItemType) ? "Task" : c.DefaultWorkItemType.Trim()),
        ("$e", c.Enabled ? 1 : 0),
        ("$o", c.Options.Count == 0 ? "" : _protector.Protect(JsonSerializer.Serialize(c.Options))));

    public Task DeleteConnectorAsync(Guid id) => ExecAsync("DELETE FROM connectors WHERE id = $id", ("$id", id.ToString()));

    // ---------- Réunions ----------

    public Task<IReadOnlyList<DetectedMeeting>> GetMeetingsAsync(DateOnly from, DateOnly to) =>
        QueryAsync("SELECT id, start_at, end_at, title, participants, status, time_entry_id, external_id, source FROM meetings WHERE start_at >= $f AND start_at < $t ORDER BY start_at DESC", r => new DetectedMeeting
        {
            Id = Guid.Parse(r.GetString(0)),
            Start = ParseT(r, 1)!.Value,
            End = ParseT(r, 2)!.Value,
            Title = r.GetString(3),
            Participants = r.GetString(4),
            Status = (MeetingStatus)r.GetInt32(5),
            TimeEntryId = r.IsDBNull(6) ? null : Guid.Parse(r.GetString(6)),
            ExternalId = r.IsDBNull(7) ? null : r.GetString(7),
            Source = (MeetingSource)r.GetInt32(8),
        }, ("$f", T(from.ToDateTime(TimeOnly.MinValue))), ("$t", T(to.AddDays(1).ToDateTime(TimeOnly.MinValue))));

    public Task SaveMeetingAsync(DetectedMeeting m) => ExecAsync("""
        INSERT INTO meetings (id, start_at, end_at, title, participants, status, time_entry_id, external_id, source)
        VALUES ($id,$s,$e,$t,$p,$st,$te,$x,$src)
        ON CONFLICT(id) DO UPDATE SET start_at=$s, end_at=$e, title=$t, participants=$p, status=$st, time_entry_id=$te,
            external_id=$x, source=$src
        """,
        ("$id", m.Id.ToString()), ("$s", T(m.Start)), ("$e", T(m.End)), ("$t", m.Title), ("$p", m.Participants),
        ("$st", (int)m.Status), ("$te", m.TimeEntryId?.ToString()), ("$x", m.ExternalId), ("$src", (int)m.Source));

    // ---------- Paramètres & alertes ----------

    public async Task<KronosSettings> GetSettingsAsync()
    {
        var json = await GetValueAsync(SettingsKey);
        return json is null ? new KronosSettings() : JsonSerializer.Deserialize<KronosSettings>(json) ?? new KronosSettings();
    }

    public Task SaveSettingsAsync(KronosSettings settings) => SetValueAsync(SettingsKey, JsonSerializer.Serialize(settings));

    // ---------- État d'exécution ----------

    public async Task<RunningTimer?> GetRunningTimerAsync()
    {
        var json = await GetValueAsync(RunningTimerKey);
        if (json is not null) return json.Length == 0 ? null : JsonSerializer.Deserialize<RunningTimer>(json);

        // Reprise de la v1 : le chronomètre était stocké dans les préférences.
        var legacy = await GetValueAsync(SettingsKey);
        var node = legacy is null ? null : JsonNode.Parse(legacy)?["RunningTimer"];
        return node is null ? null : node.Deserialize<RunningTimer>();
    }

    public Task SetRunningTimerAsync(RunningTimer? timer) =>
        SetValueAsync(RunningTimerKey, timer is null ? "" : JsonSerializer.Serialize(timer));

    public async Task<DateTime?> GetLastCallSyncAsync() =>
        await GetValueAsync(LastCallSyncKey) is { Length: > 0 } s
            ? DateTime.ParseExact(s, "yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture)
            : null;

    public Task SetLastCallSyncAsync(DateTime value) => SetValueAsync(LastCallSyncKey, T(value)!);

    private async Task<string?> GetValueAsync(string key)
    {
        await using var c = Open();
        await using var cmd = Command(c, "SELECT value FROM kv WHERE key = $k", ("$k", key));
        return await cmd.ExecuteScalarAsync() as string;
    }

    private Task SetValueAsync(string key, string value) =>
        ExecAsync("INSERT INTO kv VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = $v", ("$k", key), ("$v", value));

    // ---------- Alertes ----------

    public async Task<bool> WasAlertSentAsync(Guid ruleId, DateOnly date)
    {
        await using var c = Open();
        await using var cmd = Command(c, "SELECT COUNT(*) FROM alert_log WHERE rule_id = $r AND date = $d",
            ("$r", ruleId.ToString()), ("$d", D(date)));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) > 0;
    }

    public Task MarkAlertSentAsync(Guid ruleId, DateOnly date) =>
        ExecAsync("INSERT OR IGNORE INTO alert_log VALUES ($r, $d)", ("$r", ruleId.ToString()), ("$d", D(date)));

    // ---------- Outillage ----------

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    private static SqliteCommand Command(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = Command(c, sql);
        cmd.ExecuteNonQuery();
    }

    private async Task ExecAsync(string sql, params (string, object?)[] args)
    {
        await using var c = Open();
        await using var cmd = Command(c, sql, args);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<IReadOnlyList<T>> QueryAsync<T>(string sql, Func<SqliteDataReader, T> map, params (string, object?)[] args)
    {
        await using var c = Open();
        await using var cmd = Command(c, sql, args);
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<T>();
        while (await r.ReadAsync()) list.Add(map(r));
        return list;
    }

    private static string D(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string? T(DateTime? t) => t?.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static DateTime? ParseT(SqliteDataReader r, int i) =>
        r.IsDBNull(i) ? null : DateTime.ParseExact(r.GetString(i), "yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);
}
