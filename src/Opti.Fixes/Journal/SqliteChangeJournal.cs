using System.Globalization;
using Opti.Core.Fixes;
using Opti.Core.Json;
using Microsoft.Data.Sqlite;

namespace Opti.Fixes.Journal;

internal enum ChangeReadbackEvidence { Unknown = 0, Verified = 1 }

/// <summary>Persisted marker from the original application, not an observation of current state.</summary>
public enum HistoricalReadbackMark { Unknown, VerifiedAtOriginalWrite }
public sealed record HistoricalJournalRow(ChangeRecord Record, HistoricalReadbackMark Readback);

/// <summary>Журнал изменений в SQLite (C:\ProgramData\Opti\journal.db).</summary>
public sealed class SqliteChangeJournal : IChangeJournal, IDisposable
{
    private readonly SqliteConnection _db;
    private const string Columns = "id,fix_id,type,target,before_json,after_json,ts,session_id,rolled_back,rolled_back_at,previous_json";
    private const string ReadbackColumn = "readback_evidence";
    private const string ReadbackDefinition = ReadbackColumn + " INTEGER NOT NULL DEFAULT 0";
    private sealed record Layer(StateValue Value, long? ParentId);

    public SqliteChangeJournal(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Exec("PRAGMA journal_mode=WAL;");
        Exec("PRAGMA synchronous=FULL;");
        Exec($"""
            CREATE TABLE IF NOT EXISTS changes(
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              fix_id TEXT NOT NULL,
              type TEXT NOT NULL,
              target TEXT NOT NULL COLLATE NOCASE,
              before_json TEXT NOT NULL,
              after_json TEXT NOT NULL,
              ts TEXT NOT NULL,
              session_id TEXT NOT NULL,
              rolled_back INTEGER NOT NULL DEFAULT 0,
              rolled_back_at TEXT NULL,
              previous_json TEXT NULL,
              {ReadbackDefinition});
            CREATE INDEX IF NOT EXISTS ix_changes_target ON changes(type, target);
            CREATE TABLE IF NOT EXISTS sessions(
              session_id TEXT PRIMARY KEY,
              started_at TEXT NOT NULL,
              goal TEXT NULL,
              restore_point TEXT NULL,
              notes TEXT NULL);
            """);
        EnsureChangeColumns();
    }

    private void EnsureChangeColumns()
    {
        if (HasChangeColumn("previous_json") && HasChangeColumn(ReadbackColumn)) return;

        // Повторная проверка и ALTER идут под одним write lock для двух первых открытий старой БД.
        using var tx = _db.BeginTransaction(deferred: false);
        // Старый before_json — исходное значение всей цепочки. Не выдаём его за снимок каждого шага.
        if (!HasChangeColumn("previous_json", tx)) Exec("ALTER TABLE changes ADD COLUMN previous_json TEXT NULL", tx);
        // Исторические и новые записи отражают намерение, но не подтверждённое чтение.
        if (!HasChangeColumn(ReadbackColumn, tx)) Exec($"ALTER TABLE changes ADD COLUMN {ReadbackDefinition}", tx);
        tx.Commit();
    }

    private bool HasChangeColumn(string name, SqliteTransaction? tx = null)
    {
        using var check = _db.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "SELECT EXISTS(SELECT 1 FROM pragma_table_info('changes') WHERE name = $name)";
        check.Parameters.AddWithValue("$name", name);
        return (long)check.ExecuteScalar()! == 1;
    }

    public StateValue? GetActiveOriginal(ChangeType type, string target)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT before_json FROM changes WHERE type=$t AND target=$g AND rolled_back=0 ORDER BY id LIMIT 1";
        cmd.Parameters.AddWithValue("$t", type.ToString());
        cmd.Parameters.AddWithValue("$g", target);
        return cmd.ExecuteScalar() is string json ? OptiJson.Deserialize<StateValue>(json) : null;
    }

    public ChangeRecord? GetActiveLatest(ChangeType type, string target)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM changes WHERE type=$t AND target=$g AND rolled_back=0 ORDER BY id DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$t", type.ToString());
        cmd.Parameters.AddWithValue("$g", target);
        using var rd = cmd.ExecuteReader();
        return rd.Read() ? ReadRecord(rd) : null;
    }

    public long Append(ChangeRecord r)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO changes(fix_id,type,target,before_json,after_json,ts,session_id,previous_json)
            VALUES($f,$t,$g,$b,$a,$ts,$s,$p) RETURNING id;
            """;
        cmd.Parameters.AddWithValue("$f", r.FixId);
        cmd.Parameters.AddWithValue("$t", r.Type.ToString());
        cmd.Parameters.AddWithValue("$g", r.Target);
        cmd.Parameters.AddWithValue("$b", OptiJson.Serialize(r.Before));
        cmd.Parameters.AddWithValue("$p", r.Previous is null ? DBNull.Value : OptiJson.Serialize(new Layer(r.Previous, r.ParentId)));
        cmd.Parameters.AddWithValue("$a", OptiJson.Serialize(r.After));
        cmd.Parameters.AddWithValue("$ts", r.Timestamp.ToString("O"));
        cmd.Parameters.AddWithValue("$s", r.SessionId);

        // Последний номер в соединении не доказывает, что вставка состоялась именно сейчас.
        // Только подтверждённая и зафиксированная строка разрешает ChangeContext менять настройку.
        using var tx = _db.BeginTransaction();
        cmd.Transaction = tx;
        var insertedId = cmd.ExecuteScalar();
        ChangeRecord? saved = null;
        if (insertedId is long id && id > 0)
        {
            using var read = _db.CreateCommand();
            read.Transaction = tx;
            read.CommandText = $"SELECT {Columns} FROM changes WHERE id=$id";
            read.Parameters.AddWithValue("$id", id);
            using var reader = read.ExecuteReader();
            if (reader.Read()) saved = ReadRecord(reader);
        }
        var verifiedId = VerifyAppend(insertedId, r, saved);
        tx.Commit();
        return verifiedId;
    }

    // Подтверждение должно совпасть с запросом целиком, включая регистр адреса и родительский слой.
    internal static long VerifyAppend(object? insertedId, ChangeRecord requested, ChangeRecord? saved)
    {
        if (insertedId is not long id || id <= 0 || saved is not { RolledBack: false, RolledBackAt: null } ||
            requested.RolledBack || requested.RolledBackAt is not null || saved.Id != id ||
            !SameChangeContents(requested, saved))
            throw new InvalidDataException("Журнал не подтвердил новую запись изменения.");
        return id;
    }

    private static bool SameChangeContents(ChangeRecord expected, ChangeRecord saved) =>
        saved.SessionId == expected.SessionId && saved.FixId == expected.FixId &&
        saved.Type == expected.Type && saved.Target == expected.Target && saved.Timestamp.EqualsExact(expected.Timestamp) &&
        saved.Before == expected.Before && saved.Previous == expected.Previous && saved.ParentId == expected.ParentId &&
        saved.After == expected.After;

    /// <summary>Исторический факт чтения для точного текущего слоя, а не проверка наличия значения сейчас.</summary>
    internal ChangeReadbackEvidence? GetReadbackEvidence(ChangeRecord expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return ReadCurrentEvidence(expected, null);
    }

    /// <summary>Заносит независимо прочитанное вызывающим кодом значение только для того же активного намерения.
    /// При неизвестном, несопоставимом или устаревшем наблюдении никакие данные не меняются.</summary>
    internal bool TryMarkVerifiedReadback(ChangeRecord expected, StateValue observed)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(observed);
        return observed == expected.After && TryMarkCurrentReadback(expected);
    }

    /// <summary>Сохраняет подтверждение, полученное от существующего readback бэкенда (включая сравнение байтов файла).</summary>
    internal bool TryMarkVerifiedReadback(VerifiedPostWriteReadback readback)
    {
        ArgumentNullException.ThrowIfNull(readback);
        return TryMarkCurrentReadback(readback.CopyJournalIntent());
    }

    private bool TryMarkCurrentReadback(ChangeRecord expected)
    {
        if (expected.Id <= 0 || expected.RolledBack) return false;

        using var tx = _db.BeginTransaction(deferred: false);
        var previous = ReadCurrentEvidence(expected, tx);
        if (previous is null) return false;
        if (previous == ChangeReadbackEvidence.Verified) return true;

        using var update = _db.CreateCommand();
        update.Transaction = tx;
        update.CommandText = $"UPDATE changes SET {ReadbackColumn}=$verified WHERE id=$id AND rolled_back=0 AND {ReadbackColumn}=$unknown";
        update.Parameters.AddWithValue("$id", expected.Id);
        update.Parameters.AddWithValue("$verified", (int)ChangeReadbackEvidence.Verified);
        update.Parameters.AddWithValue("$unknown", (int)ChangeReadbackEvidence.Unknown);
        if (update.ExecuteNonQuery() != 1 || ReadCurrentEvidence(expected, tx) != ChangeReadbackEvidence.Verified)
            throw new InvalidDataException("Журнал не подтвердил отметку повторного чтения.");
        tx.Commit();
        return true;
    }

    private ChangeReadbackEvidence? ReadCurrentEvidence(ChangeRecord expected, SqliteTransaction? tx)
    {
        if (expected.Id <= 0 || expected.RolledBack) return null;
        using var read = _db.CreateCommand();
        read.Transaction = tx;
        read.CommandText = $"SELECT {Columns},{ReadbackColumn} FROM changes WHERE type=$type AND target=$target AND rolled_back=0 ORDER BY id DESC LIMIT 1";
        read.Parameters.AddWithValue("$type", expected.Type.ToString());
        read.Parameters.AddWithValue("$target", expected.Target);
        using var rd = read.ExecuteReader();
        if (!rd.Read()) return null;
        var saved = ReadRecord(rd);
        if (saved.Id != expected.Id || !SameChangeContents(expected, saved)) return null;
        return rd.GetValue(rd.GetOrdinal(ReadbackColumn)) switch
        {
            (long)ChangeReadbackEvidence.Unknown => ChangeReadbackEvidence.Unknown,
            (long)ChangeReadbackEvidence.Verified => ChangeReadbackEvidence.Verified,
            _ => throw new InvalidDataException("Неизвестная отметка повторного чтения в журнале."),
        };
    }

    public void Remove(long recordId)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "DELETE FROM changes WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", recordId);
        cmd.ExecuteNonQuery();
    }

    public void MarkRolledBack(long recordId, DateTimeOffset at) => MarkRolledBack([recordId], at);

    public void MarkRolledBack(IEnumerable<long> recordIds, DateTimeOffset at)
    {
        using var tx = _db.BeginTransaction();
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE changes SET rolled_back=1, rolled_back_at=$at WHERE id=$id";
        var id = cmd.Parameters.Add("$id", SqliteType.Integer);
        cmd.Parameters.AddWithValue("$at", at.ToString("O"));
        foreach (var recordId in recordIds)
        {
            id.Value = recordId;
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidDataException("Запись не найдена в журнале.");
        }
        tx.Commit();
    }

    public IReadOnlyList<ChangeRecord> GetAll()
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM changes ORDER BY id";
        return ReadRecords(cmd);
    }

    /// <summary>One read-only historical snapshot; the marker and exact row come
    /// from the same SQLite result. Retired/superseded rows retain only their past
    /// evidence. No backend setting is read and no rollback authority is conferred.</summary>
    public IReadOnlyList<HistoricalJournalRow> GetAllWithHistoricalReadback()
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = $"SELECT {Columns},{ReadbackColumn} FROM changes ORDER BY id";
        using var reader = cmd.ExecuteReader();
        var rows = new List<HistoricalJournalRow>();
        while (reader.Read())
        {
            var record = ReadRecord(reader);
            var mark = reader.GetValue(reader.GetOrdinal(ReadbackColumn)) is long value && value==(long)ChangeReadbackEvidence.Verified
                ? HistoricalReadbackMark.VerifiedAtOriginalWrite : HistoricalReadbackMark.Unknown;
            rows.Add(new(record,mark));
        }
        return rows;
    }

    public IReadOnlyList<ChangeRecord> GetActiveRegistryLayers()
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM changes WHERE type=$t AND rolled_back=0 ORDER BY id";
        cmd.Parameters.AddWithValue("$t", ChangeType.Registry.ToString());
        return ReadRecords(cmd);
    }

    private static IReadOnlyList<ChangeRecord> ReadRecords(SqliteCommand cmd)
    {
        using var rd = cmd.ExecuteReader();
        var list = new List<ChangeRecord>();
        while (rd.Read()) list.Add(ReadRecord(rd));
        return list;
    }

    private static ChangeRecord ReadRecord(SqliteDataReader rd)
    {
        var layer = rd.IsDBNull(10) ? null : OptiJson.Deserialize<Layer>(rd.GetString(10));
        return new ChangeRecord
        {
            Id = rd.GetInt64(0),
            FixId = rd.GetString(1),
            Type = Enum.Parse<ChangeType>(rd.GetString(2)),
            Target = rd.GetString(3),
            Before = OptiJson.Deserialize<StateValue>(rd.GetString(4)),
            Previous = layer?.Value,
            ParentId = layer?.ParentId,
            After = OptiJson.Deserialize<StateValue>(rd.GetString(5)),
            Timestamp = DateTimeOffset.Parse(rd.GetString(6), CultureInfo.InvariantCulture),
            SessionId = rd.GetString(7),
            RolledBack = rd.GetInt64(8) != 0,
            RolledBackAt = rd.IsDBNull(9) ? null : DateTimeOffset.Parse(rd.GetString(9), CultureInfo.InvariantCulture),
        };
    }

    public void SaveSession(SessionInfo s)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO sessions(session_id,started_at,goal,restore_point,notes) VALUES($id,$at,$g,$rp,$n)
            ON CONFLICT(session_id) DO UPDATE SET goal=excluded.goal, restore_point=excluded.restore_point, notes=excluded.notes;
            """;
        cmd.Parameters.AddWithValue("$id", s.SessionId);
        cmd.Parameters.AddWithValue("$at", s.StartedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$g", (object?)s.Goal ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rp", (object?)s.RestorePoint ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$n", (object?)s.Notes ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<SessionInfo> GetSessions()
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT session_id,started_at,goal,restore_point,notes FROM sessions ORDER BY started_at";
        using var rd = cmd.ExecuteReader();
        var list = new List<SessionInfo>();
        while (rd.Read())
            list.Add(new SessionInfo
            {
                SessionId = rd.GetString(0),
                StartedAt = DateTimeOffset.Parse(rd.GetString(1), CultureInfo.InvariantCulture),
                Goal = rd.IsDBNull(2) ? null : rd.GetString(2),
                RestorePoint = rd.IsDBNull(3) ? null : rd.GetString(3),
                Notes = rd.IsDBNull(4) ? null : rd.GetString(4),
            });
        return list;
    }

    private void Exec(string sql, SqliteTransaction? tx = null)
    {
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _db.Dispose();
}
