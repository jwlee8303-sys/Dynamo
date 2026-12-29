using System.Data;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Dynamo;

public sealed record DiarySnapshot(List<FieldDefinition> Fields, DataTable Table, long Revision, bool HasLegacyRecords);

public sealed partial class DiaryRepository(DatabaseManager database)
{
    static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string, object?)[] values)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
    static void Run(SqliteConnection c, SqliteTransaction tx, string sql, params (string, object?)[] values)
    { using var command = Command(c, tx, sql, values); command.ExecuteNonQuery(); }

    void EnsureSchema() => database.Execute(c =>
    {
        using var tx = c.BeginTransaction();
        Run(c, tx, """
            CREATE TABLE IF NOT EXISTS FieldDefinitions (
              Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL COLLATE NOCASE UNIQUE,
              DataType TEXT NOT NULL CHECK(DataType IN ('Text','Number','Date','Checkbox')),
              DisplayOrder INTEGER NOT NULL, IsActive INTEGER NOT NULL CHECK(IsActive IN (0,1)),
              IsRequired INTEGER NOT NULL CHECK(IsRequired IN (0,1)), DefaultValue TEXT NOT NULL DEFAULT '');
            CREATE TABLE IF NOT EXISTS DiaryRecords (
              Id INTEGER PRIMARY KEY AUTOINCREMENT, CreatedUtc TEXT NOT NULL, ModifiedUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS FieldValues (
              RecordId INTEGER NOT NULL REFERENCES DiaryRecords(Id) ON DELETE CASCADE,
              FieldId INTEGER NOT NULL REFERENCES FieldDefinitions(Id), Value TEXT NOT NULL,
              PRIMARY KEY(RecordId, FieldId));
            CREATE INDEX IF NOT EXISTS IX_FieldValues_FieldId ON FieldValues(FieldId);
            CREATE INDEX IF NOT EXISTS IX_FieldValues_Date ON FieldValues(FieldId,Value,RecordId);
            CREATE TABLE IF NOT EXISTS RecordChangeHistory (
              Id INTEGER PRIMARY KEY AUTOINCREMENT, RecordId INTEGER NOT NULL,
              FieldId INTEGER NOT NULL, OldValue TEXT, NewValue TEXT NOT NULL, ChangedUtc TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_RecordChangeHistory_Record ON RecordChangeHistory(RecordId,Id);
            CREATE TABLE IF NOT EXISTS DiarySchemaState (Id INTEGER PRIMARY KEY CHECK(Id=1), Version INTEGER NOT NULL, Revision INTEGER NOT NULL);
            INSERT OR IGNORE INTO DiarySchemaState VALUES(1,1,0);
            """);
        using var version = Command(c, tx, "SELECT Version FROM DiarySchemaState WHERE Id=1");
        if (Convert.ToInt64(version.ExecuteScalar()) is not (1 or 2)) throw new InvalidOperationException("지원하지 않는 시험일지 DB 버전입니다.");
        tx.Commit(); return 0;
    });

    static List<FieldDefinition> ReadFields(SqliteConnection c, SqliteTransaction tx)
    {
        using var command = Command(c, tx, "SELECT Id,Name,DataType,DisplayOrder,IsActive,IsRequired,DefaultValue FROM FieldDefinitions ORDER BY DisplayOrder,Id");
        using var reader = command.ExecuteReader(); var fields = new List<FieldDefinition>();
        while (reader.Read()) fields.Add(new(reader.GetInt64(0), reader.GetString(1), Enum.Parse<FieldKind>(reader.GetString(2)), reader.GetInt32(3), reader.GetBoolean(4), reader.GetBoolean(5), reader.GetString(6)));
        reader.Close(); return WithRules(c, tx, fields);
    }

    static long Revision(SqliteConnection c, SqliteTransaction tx)
    { using var command = Command(c, tx, "SELECT Revision FROM DiarySchemaState WHERE Id=1"); return Convert.ToInt64(command.ExecuteScalar()); }
    static void CheckRevision(SqliteConnection c, SqliteTransaction tx, long expected)
    { if (Revision(c, tx) != expected) throw new InvalidOperationException("다른 작업에서 DB가 변경되었습니다. 현재 내용을 별도로 복사한 뒤 다시 조회해 주세요."); }

    public DiarySnapshot Load()
    {
        EnsureSchema();
        return database.Execute(c =>
        {
            using var tx = c.BeginTransaction();
            var fields = ReadFields(c, tx); var table = CreateTable(fields);
            using (var command = Command(c, tx, "SELECT Id FROM DiaryRecords ORDER BY Id"))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                {
                    var row = table.NewRow(); row["_id"] = reader.GetInt64(0); row["_key"] = Guid.NewGuid().ToString("N");
                    foreach (var field in fields.Where(f => f.IsActive)) row[field.ColumnName] = CellValue(field, field.DefaultValue);
                    table.Rows.Add(row);
                }
            var byId = table.Rows.Cast<DataRow>().ToDictionary(r => (long)r["_id"]);
            var active = fields.Where(f => f.IsActive).ToDictionary(f => f.Id);
            using (var command = Command(c, tx, "SELECT RecordId,FieldId,Value FROM FieldValues"))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                    if (byId.TryGetValue(reader.GetInt64(0), out var row) && active.TryGetValue(reader.GetInt64(1), out var field))
                        row[field.ColumnName] = CellValue(field, reader.GetString(2));
            using var legacy = Command(c, tx, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='TestRecords'");
            var snapshot = new DiarySnapshot(fields, table, Revision(c, tx), Convert.ToInt64(legacy.ExecuteScalar()) > 0);
            tx.Commit(); table.AcceptChanges(); return snapshot;
        });
    }

    public static object CellValue(FieldDefinition field, string value)
    {
        if (field.Kind != FieldKind.Checkbox) return value;
        if (string.IsNullOrEmpty(value)) return DBNull.Value;
        try { return bool.Parse(DiaryValue.ParseType(field, value, false)); }
        catch (ArgumentException) { return value; } // Keep invalid external data visible to validation, never silently replace it.
    }

    public static DataTable CreateTable(IEnumerable<FieldDefinition> fields)
    {
        var table = new DataTable(); table.Columns.Add("_id", typeof(long)); table.Columns.Add("_key", typeof(string));
        foreach (var field in fields.Where(f => f.IsActive)) table.Columns.Add(field.ColumnName, field.Kind == FieldKind.Checkbox ? typeof(object) : typeof(string));
        return table;
    }

    public void SaveFields(IReadOnlyList<FieldDefinition> fields, long expectedRevision, bool allowRuleConflicts = false)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            if (string.IsNullOrWhiteSpace(field.Name) || !names.Add(field.Name.Trim())) throw new ArgumentException("항목 이름은 비어 있거나 중복될 수 없습니다. 비활성 항목의 이름도 확인해 주세요.");
            if (!Enum.IsDefined(field.Kind)) throw new ArgumentException("올바른 자료형을 선택해 주세요.");
            FieldValidation.ValidateRule(field);
            DiaryValue.Normalize(field, field.DefaultValue, false);
        }
        database.Execute(c =>
        {
            using var tx = c.BeginTransaction(); CheckRevision(c, tx, expectedRevision);
            var existing = ReadFields(c, tx);
            if (fields.Any(f => f.Rule != FieldRule.None) && !RulesInstalled(c, tx))
                throw new InvalidOperationException("입력 규칙 저장을 위한 DB 마이그레이션이 아직 승인·적용되지 않았습니다.");
            var conflicts = Conflicts(c, tx, fields, existing);
            if (conflicts.Count > 0 && !allowRuleConflicts) throw new InvalidOperationException($"새 규칙과 충돌하는 기존 값이 {conflicts.Count}개 있습니다. 충돌 내역을 확인한 뒤 적용해 주세요.");
            if (existing.Any(old => !fields.Any(f => f.Id == old.Id))) throw new ArgumentException("기존 항목은 삭제하지 말고 비활성화해 주세요.");
            if (fields.Where(f => f.Id > 0).GroupBy(f => f.Id).Any(g => g.Count() != 1)) throw new ArgumentException("항목 ID가 중복됩니다.");
            foreach (var field in fields.Where(f => f.Id > 0))
                if (existing.SingleOrDefault(f => f.Id == field.Id) is not { } old || old.Kind != field.Kind)
                    throw new ArgumentException("저장된 항목의 자료형은 변경할 수 없습니다. 새 항목을 추가해 주세요.");
            // Temporary unique names allow swaps without violating the DB uniqueness constraint.
            foreach (var field in existing) Run(c, tx, "UPDATE FieldDefinitions SET Name=$name WHERE Id=$id", ("$name", "__rename_" + Guid.NewGuid().ToString("N")), ("$id", field.Id));
            for (int i = 0; i < fields.Count; i++)
            {
                var field = fields[i]; var value = DiaryValue.Normalize(field, field.DefaultValue, false);
                using var write = Command(c, tx, field.Id > 0
                    ? "UPDATE FieldDefinitions SET Name=$name,DisplayOrder=$order,IsActive=$active,IsRequired=$required,DefaultValue=$default WHERE Id=$id"
                    : "INSERT INTO FieldDefinitions(Name,DataType,DisplayOrder,IsActive,IsRequired,DefaultValue) VALUES($name,$type,$order,$active,$required,$default) RETURNING Id",
                    ("$id", field.Id), ("$name", field.Name.Trim()), ("$type", field.Kind.ToString()), ("$order", i), ("$active", field.IsActive), ("$required", field.IsRequired), ("$default", value));
                if (field.Id > 0) { write.ExecuteNonQuery(); SaveRule(c, tx, field.Id, field.Rule); }
                else
                {
                    long newId = Convert.ToInt64(write.ExecuteScalar());
                    SaveRule(c, tx, newId, field.Rule);
                    // Materialize the initial default for existing records once. Later default changes
                    // affect newly added rows, not previously saved records.
                    Run(c, tx, "INSERT INTO FieldValues(RecordId,FieldId,Value) SELECT Id,$field,$value FROM DiaryRecords",
                        ("$field", newId), ("$value", value));
                }
            }
            Run(c, tx, "UPDATE DiarySchemaState SET Revision=Revision+1 WHERE Id=1"); tx.Commit(); return 0;
        });
    }

    // 저장 계획: UI 스레드에서 DataTable을 읽어 만든다. DB 쓰기 단계는 DataTable에 접근하지 않는다.
    sealed record RowSavePlan(List<FieldDefinition> Active, List<DataRow> Rows, List<(long? Id, bool Unchanged)> Meta, List<string[]> Values);

    internal static void EnsureRowHasDate(int rowNumber, IReadOnlyList<FieldDefinition> activeFields, IReadOnlyList<string> values)
    {
        var dates = new List<(FieldDefinition Field, int Index)>();
        for (int i = 0; i < activeFields.Count; i++)
            if (activeFields[i].Kind == FieldKind.Date) dates.Add((activeFields[i], i));
        if (dates.Count == 0)
            throw new ArgumentException("날짜형 항목이 없어 저장할 수 없습니다. 항목 관리에서 날짜형 항목을 추가하거나 활성화한 뒤 날짜를 입력해 주세요.");
        if (dates.Any(d => DateTime.TryParseExact(values[d.Index], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
            return;
        string names = string.Join(", ", dates.Select(d => d.Field.Name));
        string guidance = dates.Count == 1
            ? "날짜 정보가 입력되지 않아 저장할 수 없습니다. 날짜를 입력해 주세요."
            : "날짜 정보가 입력되지 않아 저장할 수 없습니다. 날짜 항목 중 하나 이상에 날짜를 입력해 주세요.";
        throw new ArgumentException($"{rowNumber}행: {names}: {guidance}");
    }

    static RowSavePlan PlanRows(DataTable table, IReadOnlyList<FieldDefinition> fields)
    {
        var active = fields.Where(f => f.IsActive).ToList();
        var rows = table.Rows.Cast<DataRow>().Where(r => r.RowState != DataRowState.Deleted).ToList();
        // Validate the complete batch before changing persistent state.
        var values = rows.Select((row, index) =>
        {
            if (row.RowState == DataRowState.Unchanged)
                return active.Select(field => DiaryValue.Format(row[field.ColumnName])).ToArray();
            var normalized = active.Select(field =>
            {
                try { return DiaryValue.Normalize(field, row[field.ColumnName]); }
                catch (ArgumentException error) { throw new ArgumentException($"{index + 1}행: {error.Message}"); }
            }).ToArray();
            EnsureRowHasDate(index + 1, active, normalized);
            return normalized;
        }).ToList();
        var meta = rows.Select(r => (r.IsNull("_id") ? (long?)null : (long)r["_id"], r.RowState == DataRowState.Unchanged)).ToList();
        return new(active, rows, meta, values);
    }

    List<long> WriteRows(RowSavePlan plan, IReadOnlyCollection<long> deletedIds, long expectedRevision) => database.Execute(c =>
    {
        var (active, _, meta, values) = plan;
        using var tx = c.BeginTransaction(); CheckRevision(c, tx, expectedRevision);
        var currentFields = ReadFields(c, tx).ToDictionary(f => f.Id);
        foreach (var field in active)
            if (!currentFields.TryGetValue(field.Id, out var current) || !current.IsActive || current.Kind != field.Kind || current.Rule != field.Rule || current.IsRequired != field.IsRequired)
                throw new InvalidOperationException("입력 항목 또는 검증 규칙이 변경되었습니다. 다시 조회해 주세요.");
        for (int i = 0; i < meta.Count; i++)
            if (meta[i].Id is null || !meta[i].Unchanged)
                EnsureRowHasDate(i + 1, active, values[i]);
        var ids = new List<long>();
        foreach (long id in deletedIds) Run(c, tx, "DELETE FROM DiaryRecords WHERE Id=$id", ("$id", id));
        string now = DateTime.UtcNow.ToString("O");
        for (int i = 0; i < meta.Count; i++)
        {
            long id;
            if (meta[i].Id is null)
            {
                using var insert = Command(c, tx, "INSERT INTO DiaryRecords(CreatedUtc,ModifiedUtc) VALUES($now,$now) RETURNING Id", ("$now", now));
                id = Convert.ToInt64(insert.ExecuteScalar());
            }
            else
            {
                id = meta[i].Id!.Value;
                if (meta[i].Unchanged) { ids.Add(id); continue; }
                using var update = Command(c, tx, "UPDATE DiaryRecords SET ModifiedUtc=$now WHERE Id=$id", ("$now", now), ("$id", id));
                if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("수정할 행이 DB에 없습니다. 다시 조회해 주세요.");
            }
            ids.Add(id);
            for (int f = 0; f < active.Count; f++)
                Run(c, tx, "INSERT INTO FieldValues(RecordId,FieldId,Value) VALUES($record,$field,$value) ON CONFLICT(RecordId,FieldId) DO UPDATE SET Value=excluded.Value",
                    ("$record", id), ("$field", active[f].Id), ("$value", values[i][f]));
        }
        Run(c, tx, "UPDATE DiarySchemaState SET Revision=Revision+1 WHERE Id=1"); tx.Commit(); return ids;
    });

    // Apply generated IDs only after commit, so retries cannot duplicate an already saved row.
    static void ApplySavedRows(DataTable table, RowSavePlan plan, List<long> committedIds)
    {
        var (active, rows, _, values) = plan;
        for (int i = 0; i < rows.Count; i++)
        {
            rows[i]["_id"] = committedIds[i];
            for (int f = 0; f < active.Count; f++) rows[i][active[f].ColumnName] = CellValue(active[f], values[i][f]);
        }
        table.AcceptChanges();
    }

    public void SaveRows(DataTable table, IReadOnlyList<FieldDefinition> fields, IReadOnlyCollection<long> deletedIds, long expectedRevision)
    {
        var plan = PlanRows(table, fields);
        ApplySavedRows(table, plan, WriteRows(plan, deletedIds, expectedRevision));
    }

    // DB 쓰기를 백그라운드에서 실행한다. 계획과 반영은 호출한 UI 스레드에서 수행한다.
    public async Task SaveRowsAsync(DataTable table, IReadOnlyList<FieldDefinition> fields, IReadOnlyCollection<long> deletedIds, long expectedRevision)
    {
        var plan = PlanRows(table, fields);
        var ids = await Task.Run(() => WriteRows(plan, deletedIds, expectedRevision));
        ApplySavedRows(table, plan, ids);
    }

    // Unknown legacy schemas are never rewritten. Provide a read-only compatibility view instead.
    public DataTable LoadLegacyRecords() => database.Execute(c =>
    {
        using var command = Command(c, null, "SELECT * FROM TestRecords");
        using var reader = command.ExecuteReader(); var table = new DataTable(); table.Load(reader); return table;
    });
}
