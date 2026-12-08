using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Microsoft.Data.Sqlite;

namespace Kronos.Infrastructure.Persistence;

/// <summary>Base SQLite locale : source de vérité, utilisable sans réseau.</summary>
public sealed class SqliteKronosStore :
    ITimeEntryRepository, IWorkItemRepository, IConnectorRepository, IMeetingRepository, IAiSessionRepository,
    IWorkloadRepository, ISettingsStore, IRuntimeStateStore, IAlertLog
{
    private const string SettingsKey = "settings";
    private const string RunningTimerKey = "runtime.timer";
    private const string LastCallSyncKey = "runtime.lastCallSync";
    private const string LastBalancedDayKey = "runtime.lastBalancedDay";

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

        // v5 : temps de travail des agents d'IA
        Exec(c, """
            CREATE TABLE IF NOT EXISTS ai_sessions (
                id TEXT PRIMARY KEY, tool TEXT NOT NULL, external_id TEXT NOT NULL UNIQUE, session_key TEXT NOT NULL,
                start_at TEXT NOT NULL, end_at TEXT NOT NULL, active_s INTEGER NOT NULL, folder TEXT NOT NULL,
                branch TEXT NOT NULL, title TEXT NOT NULL, ticket_hint TEXT NULL, status INTEGER NOT NULL, time_entry_id TEXT NULL);
            CREATE INDEX IF NOT EXISTS ix_ai_sessions_start ON ai_sessions(start_at);
            """);

        // v6 : correction des temps envoyés et historique des saisies
        AddColumnIfMissing(c, "entries", "sent_json", "TEXT NULL");
        AddColumnIfMissing(c, "entries", "deleted", "INTEGER NOT NULL DEFAULT 0");

        // v7 : tickets en cache qui ne sont plus proposés (clos, réaffectés)
        AddColumnIfMissing(c, "work_items", "active", "INTEGER NOT NULL DEFAULT 1");

        // v8 : temps de reprise après une réunion
        AddColumnIfMissing(c, "meetings", "refocus_s", "INTEGER NULL");
        Exec(c, """
            CREATE TABLE IF NOT EXISTS entry_history (
                id TEXT PRIMARY KEY, entry_id TEXT NOT NULL, at TEXT NOT NULL, kind INTEGER NOT NULL, description TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_entry_history_entry ON entry_history(entry_id, at);
            """);

        // v9 : plan de charge (prévisionnel par projet et par jour)
        Exec(c, """
            CREATE TABLE IF NOT EXISTS planned_loads (
                id TEXT PRIMARY KEY, project TEXT NOT NULL, date TEXT NOT NULL, planned_s INTEGER NOT NULL, note TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_planned_loads_date ON planned_loads(date);
            """);

        HideForeignAzureDevOpsItems(c);
    }

    /// <summary>
    /// Azure DevOps : un ticket d'un autre projet de la même organisation a pu être mis en cache sous chaque connecteur
    /// (recherche par numéro non filtrée). On ne le propose plus que sous le connecteur de son projet ; la ligne est
    /// conservée pour les saisies qui y font référence.
    /// </summary>
    private static void HideForeignAzureDevOpsItems(SqliteConnection c)
    {
        var projects = new List<(string Id, string Project)>();
        using (var read = Command(c, "SELECT id, project FROM connectors WHERE type = 'azure-devops'"))
        using (var r = read.ExecuteReader())
            while (r.Read()) projects.Add((r.GetString(0), Uri.UnescapeDataString(r.GetString(1).Trim())));

        foreach (var (id, project) in projects)
        {
            if (project.Length == 0) continue;
            using var hide = Command(c,
                "UPDATE work_items SET active = 0 WHERE connector_id = $c AND active = 1 AND project <> '' AND lower(project) <> lower($p)",
                ("$c", id), ("$p", project));
            hide.ExecuteNonQuery();
        }
    }

    private static void AddColumnIfMissing(SqliteConnection c, string table, string column, string definition)
    {
        using var check = Command(c, $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $n", ("$n", column));
        if (Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
            Exec(c, $"ALTER TABLE {table} ADD COLUMN {column} {definition}");
    }

    // ---------- Saisies ----------

    public Task<IReadOnlyList<TimeEntry>> GetEntriesAsync(DateOnly from, DateOnly to) =>
        QueryAsync($"SELECT {EntryColumns} FROM entries WHERE deleted = 0 AND date >= $from AND date <= $to ORDER BY date, start",
            ReadEntry, ("$from", D(from)), ("$to", D(to)));

    public Task<IReadOnlyList<TimeEntry>> GetEntriesBySyncStatusAsync(SyncStatus status) =>
        QueryAsync($"SELECT {EntryColumns} FROM entries WHERE sync_status = $s ORDER BY date", ReadEntry, ("$s", (int)status));

    public async Task<TimeEntry?> GetEntryAsync(Guid id) =>
        (await QueryAsync($"SELECT {EntryColumns} FROM entries WHERE id = $id", ReadEntry, ("$id", id.ToString()))).FirstOrDefault();

    private const string EntryColumns = """
        id, date, start, duration_s, work_item_key, work_item_label, project, connector_id, comment, source,
        sync_status, remote_id, sync_error, updated_at, sent_json, deleted
        """;

    public Task SaveEntryAsync(TimeEntry e) => ExecAsync($"""
        INSERT INTO entries ({EntryColumns}) VALUES ($id,$date,$start,$dur,$wik,$wil,$proj,$con,$com,$src,$sync,$rid,$err,$upd,$sent,$del)
        ON CONFLICT(id) DO UPDATE SET date=$date, start=$start, duration_s=$dur, work_item_key=$wik,
            work_item_label=$wil, project=$proj, connector_id=$con, comment=$com, source=$src, sync_status=$sync,
            remote_id=$rid, sync_error=$err, updated_at=$upd, sent_json=$sent, deleted=$del
        """,
        ("$id", e.Id.ToString()), ("$date", D(e.Date)), ("$start", T(e.Start)), ("$dur", (long)e.Duration.TotalSeconds),
        ("$wik", e.WorkItemKey), ("$wil", e.WorkItemLabel), ("$proj", e.Project), ("$con", e.ConnectorId.ToString()),
        ("$com", e.Comment), ("$src", (int)e.Source), ("$sync", (int)e.SyncStatus), ("$rid", e.RemoteId),
        ("$err", e.SyncError), ("$upd", T(e.UpdatedAt)),
        ("$sent", e.Sent is null ? null : JsonSerializer.Serialize(e.Sent)), ("$del", e.IsDeleted ? 1 : 0));

    public Task DeleteEntryAsync(Guid id) => ExecAsync("DELETE FROM entries WHERE id = $id", ("$id", id.ToString()));

    public Task AddEntryChangeAsync(EntryChange h) => ExecAsync(
        "INSERT INTO entry_history (id, entry_id, at, kind, description) VALUES ($id, $e, $at, $k, $d)",
        ("$id", h.Id.ToString()), ("$e", h.EntryId.ToString()), ("$at", T(h.At)), ("$k", (int)h.Kind), ("$d", h.Description));

    public Task<IReadOnlyList<EntryChange>> GetEntryChangesAsync(Guid entryId) => QueryAsync(
        "SELECT id, entry_id, at, kind, description FROM entry_history WHERE entry_id = $e ORDER BY at, rowid",
        r => new EntryChange
        {
            Id = Guid.Parse(r.GetString(0)),
            EntryId = Guid.Parse(r.GetString(1)),
            At = ParseT(r, 2) ?? default,
            Kind = (EntryChangeKind)r.GetInt32(3),
            Description = r.GetString(4),
        },
        ("$e", entryId.ToString()));

    private static TimeEntry ReadEntry(SqliteDataReader r)
    {
        var e = ReadEntryColumns(r);
        e.Sent = r.IsDBNull(14) ? null : JsonSerializer.Deserialize<SentTime>(r.GetString(14));
        e.IsDeleted = r.GetInt64(15) != 0;
        // Saisies envoyées avant la v6 : l'outil contient ce que la saisie décrit.
        if (e.Sent is null && e.SyncStatus == SyncStatus.Synced && e.BelongsRemote)
            e.Sent = SentTime.Of(e, e.RemoteId ?? "");
        return e;
    }

    private static TimeEntry ReadEntryColumns(SqliteDataReader r) => new()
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
            return QueryAsync("SELECT * FROM work_items WHERE active = 1 ORDER BY last_used IS NULL, last_used DESC, title LIMIT $l",
                ReadWorkItem, ("$l", limit));
        return QueryAsync("""
            SELECT * FROM work_items
            WHERE active = 1 AND (external_id LIKE $t OR title LIKE $t OR project LIKE $t OR reference LIKE $t)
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

    public async Task RetainWorkItemsAsync(Guid connectorId, IReadOnlyCollection<string> keys)
    {
        await using var c = Open();
        await using var tx = c.BeginTransaction();
        await using (var hide = Command(c, "UPDATE work_items SET active = 0 WHERE connector_id = $c", ("$c", connectorId.ToString())))
        {
            hide.Transaction = tx;
            await hide.ExecuteNonQueryAsync();
        }
        foreach (var key in keys)
        {
            await using var show = Command(c, "UPDATE work_items SET active = 1 WHERE key = $k", ("$k", key));
            show.Transaction = tx;
            await show.ExecuteNonQueryAsync();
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
        QueryAsync("SELECT id, start_at, end_at, title, participants, status, time_entry_id, external_id, source, refocus_s FROM meetings WHERE start_at >= $f AND start_at < $t ORDER BY start_at DESC", r => new DetectedMeeting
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
            Refocus = r.IsDBNull(9) ? null : TimeSpan.FromSeconds(r.GetInt64(9)),
        }, ("$f", T(from.ToDateTime(TimeOnly.MinValue))), ("$t", T(to.AddDays(1).ToDateTime(TimeOnly.MinValue))));

    public Task SaveMeetingAsync(DetectedMeeting m) => ExecAsync("""
        INSERT INTO meetings (id, start_at, end_at, title, participants, status, time_entry_id, external_id, source, refocus_s)
        VALUES ($id,$s,$e,$t,$p,$st,$te,$x,$src,$rf)
        ON CONFLICT(id) DO UPDATE SET start_at=$s, end_at=$e, title=$t, participants=$p, status=$st, time_entry_id=$te,
            external_id=$x, source=$src, refocus_s=$rf
        """,
        ("$id", m.Id.ToString()), ("$s", T(m.Start)), ("$e", T(m.End)), ("$t", m.Title), ("$p", m.Participants),
        ("$st", (int)m.Status), ("$te", m.TimeEntryId?.ToString()), ("$x", m.ExternalId), ("$src", (int)m.Source),
        ("$rf", m.Refocus is { } rf ? (long)rf.TotalSeconds : null));

    // ---------- Sessions d'IA ----------

    public Task<IReadOnlyList<AiSession>> GetAiSessionsAsync(DateOnly from, DateOnly to) =>
        QueryAsync("""
            SELECT id, tool, external_id, session_key, start_at, end_at, active_s, folder, branch, title, ticket_hint, status, time_entry_id
            FROM ai_sessions WHERE start_at >= $f AND start_at < $t ORDER BY start_at DESC
            """, r => new AiSession
        {
            Id = Guid.Parse(r.GetString(0)),
            Tool = r.GetString(1),
            ExternalId = r.GetString(2),
            SessionKey = r.GetString(3),
            Start = ParseT(r, 4)!.Value,
            End = ParseT(r, 5)!.Value,
            Active = TimeSpan.FromSeconds(r.GetInt64(6)),
            Folder = r.GetString(7),
            Branch = r.GetString(8),
            Title = r.GetString(9),
            TicketHint = r.IsDBNull(10) ? null : r.GetString(10),
            Status = (AiSessionStatus)r.GetInt32(11),
            TimeEntryId = r.IsDBNull(12) ? null : Guid.Parse(r.GetString(12)),
        }, ("$f", T(from.ToDateTime(TimeOnly.MinValue))), ("$t", T(to.AddDays(1).ToDateTime(TimeOnly.MinValue))));

    public Task SaveAiSessionAsync(AiSession a) => ExecAsync("""
        INSERT INTO ai_sessions (id, tool, external_id, session_key, start_at, end_at, active_s, folder, branch, title, ticket_hint, status, time_entry_id)
        VALUES ($id,$tool,$x,$k,$s,$e,$a,$f,$b,$t,$h,$st,$te)
        ON CONFLICT(id) DO UPDATE SET tool=$tool, external_id=$x, session_key=$k, start_at=$s, end_at=$e, active_s=$a,
            folder=$f, branch=$b, title=$t, ticket_hint=$h, status=$st, time_entry_id=$te
        """,
        ("$id", a.Id.ToString()), ("$tool", a.Tool), ("$x", a.ExternalId), ("$k", a.SessionKey), ("$s", T(a.Start)), ("$e", T(a.End)),
        ("$a", (long)a.Active.TotalSeconds), ("$f", a.Folder), ("$b", a.Branch), ("$t", a.Title), ("$h", a.TicketHint),
        ("$st", (int)a.Status), ("$te", a.TimeEntryId?.ToString()));

    // ---------- Plan de charge ----------

    public Task<IReadOnlyList<PlannedLoad>> GetPlannedLoadsAsync(DateOnly from, DateOnly to) =>
        QueryAsync("SELECT id, project, date, planned_s, note FROM planned_loads WHERE date >= $f AND date <= $t ORDER BY date, project",
            r => new PlannedLoad
            {
                Id = Guid.Parse(r.GetString(0)),
                Project = r.GetString(1),
                Date = DateOnly.ParseExact(r.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                Planned = TimeSpan.FromSeconds(r.GetInt64(3)),
                Note = r.GetString(4),
            }, ("$f", D(from)), ("$t", D(to)));

    public Task SavePlannedLoadAsync(PlannedLoad p) => ExecAsync("""
        INSERT INTO planned_loads (id, project, date, planned_s, note) VALUES ($id,$p,$d,$s,$n)
        ON CONFLICT(id) DO UPDATE SET project=$p, date=$d, planned_s=$s, note=$n
        """,
        ("$id", p.Id.ToString()), ("$p", p.Project), ("$d", D(p.Date)), ("$s", (long)p.Planned.TotalSeconds), ("$n", p.Note));

    public Task DeletePlannedLoadAsync(Guid id) => ExecAsync("DELETE FROM planned_loads WHERE id = $id", ("$id", id.ToString()));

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

    public async Task<DateOnly?> GetLastBalancedDayAsync() =>
        await GetValueAsync(LastBalancedDayKey) is { Length: > 0 } s
            ? DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;

    public Task SetLastBalancedDayAsync(DateOnly day) => SetValueAsync(LastBalancedDayKey, D(day));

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
