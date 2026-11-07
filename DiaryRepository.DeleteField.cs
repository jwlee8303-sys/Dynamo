using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Dynamo;

public sealed record FieldDeletionPlan(string DatabasePath, long FieldId, string Name, string StorageKind,
    string StorageColumn, long RecordsWithValues, long HistoryCount, long Revision, string Fingerprint)
{
    public bool IsEav => StorageKind == "EAV";
    public string StorageDescription => IsEav ? $"FieldValues.Value (EAV, FieldId={FieldId}의 값만 삭제)" : $"TestRecords.{StorageColumn}";
    public string Warning => $"현재 DB: {DatabasePath}\n삭제할 항목: {Name}\nFieldId: {FieldId}\n실제 SQLite 저장 위치: {StorageDescription}\n값이 있는 레코드: {RecordsWithValues}건\n관련 수정 이력: {HistoryCount}건 (보존)\n\n" +
        "영구 삭제하면 이 항목의 데이터와 입력 규칙이 제거됩니다. 프로그램에서 되돌릴 수 없습니다.\n삭제 직전 검증된 DB 백업을 생성하며, 복원하려면 해당 백업을 사용해야 합니다.\n다른 항목과 시험 기록 행은 유지합니다.\n\n정말 영구 삭제하시겠습니까?";
}
public sealed record FieldDeletionResult(string BackupPath, long Revision, IReadOnlyList<string> Warnings);

public sealed partial class DiaryRepository
{
    static string Identifier(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0')) throw new InvalidOperationException("유효하지 않은 SQLite 식별자입니다.");
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
    static bool TableExists(SqliteConnection c, SqliteTransaction tx, string table)
    { using var cmd = Command(c, tx, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name=$name", ("$name", table)); return Convert.ToInt64(cmd.ExecuteScalar()) == 1; }
    static Dictionary<string, bool> Columns(SqliteConnection c, SqliteTransaction tx, string table)
    {
        var columns = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        using var cmd = Command(c, tx, "SELECT name,pk FROM pragma_table_xinfo($table)", ("$table", table));
        using var reader = cmd.ExecuteReader(); while (reader.Read()) columns[reader.GetString(0)] = reader.GetInt64(1) != 0;
        return columns;
    }
    static string RowsJson(SqliteConnection c, SqliteTransaction tx, string sql, params (string, object?)[] parameters)
    {
        using var cmd = Command(c, tx, sql, parameters); using var reader = cmd.ExecuteReader(); var rows = new List<object?[]>();
        while (reader.Read()) rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? null : reader.GetValue(i)).ToArray());
        return JsonSerializer.Serialize(new { Columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray(), Rows = rows });
    }
    static void ForeignKeysValid(SqliteConnection c, SqliteTransaction tx)
    { using var cmd = Command(c, tx, "PRAGMA foreign_key_check"); using var reader = cmd.ExecuteReader(); if (reader.Read()) throw new InvalidDataException("기존 DB 또는 삭제 결과에 외래 키 문제가 있어 삭제를 중단했습니다."); }
    static long Scalar(SqliteConnection c, SqliteTransaction tx, string sql, params (string, object?)[] parameters)
    { using var cmd = Command(c, tx, sql, parameters); return Convert.ToInt64(cmd.ExecuteScalar()); }
    static bool ReservedName(string name) => new[] { "Id", "RecordId", "_id", "_key", "CreatedUtc", "ModifiedUtc" }.Contains(name, StringComparer.OrdinalIgnoreCase);
    static void ValidateDeletionReferences(SqliteConnection c, SqliteTransaction tx, bool eav)
    {
        var tables = new List<string>();
        using (var cmd = Command(c, tx, "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'"))
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) tables.Add(reader.GetString(0));
        var managed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "FieldValues", "FieldValidationRules", "FieldAllowedValues" };
        foreach (string table in tables)
        {
            using var cmd = Command(c, tx, "SELECT \"table\",\"from\",\"to\" FROM pragma_foreign_key_list($table)", ("$table", table));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetString(0).Equals("FieldDefinitions", StringComparison.OrdinalIgnoreCase) &&
                    (!managed.Contains(table) || !reader.GetString(1).Equals("FieldId", StringComparison.OrdinalIgnoreCase) ||
                     (!reader.IsDBNull(2) && !reader.GetString(2).Equals("Id", StringComparison.OrdinalIgnoreCase))))
                    throw new InvalidOperationException($"{table}의 외래 키가 FieldDefinitions를 참조합니다. 이력을 포함한 참조 데이터를 보존하며 삭제할 수 없어 중단했습니다. DB를 재구성하지 않았습니다.");
                if (managed.Contains(reader.GetString(0)))
                    throw new InvalidOperationException($"{table}가 삭제할 값 또는 입력 규칙 테이블을 참조합니다. 참조 관계를 임의로 변경하지 않고 삭제를 중단했습니다.");
            }
        }
        var affected = new HashSet<string>(managed, StringComparer.OrdinalIgnoreCase) { "FieldDefinitions", eav ? "FieldValues" : "TestRecords" };
        using var triggers = Command(c, tx, "SELECT name,tbl_name FROM sqlite_master WHERE type='trigger'"); using var rows = triggers.ExecuteReader();
        while (rows.Read()) if (affected.Contains(rows.GetString(1)))
            throw new InvalidOperationException($"삭제 대상에 기존 Trigger '{rows.GetString(0)}'가 있어 안전한 삭제를 보장할 수 없습니다. Trigger와 DB는 변경하지 않았습니다.");
    }
    static FieldDeletionPlan DescribeDeletion(SqliteConnection c, SqliteTransaction tx, string path, long id)
    {
        if (id <= 0) throw new ArgumentException("ID·기본키 등 시스템 컬럼은 삭제할 수 없습니다.");
        var definitions = Columns(c, tx, "FieldDefinitions");
        if (!definitions.ContainsKey("Id") || !definitions.ContainsKey("Name")) throw new InvalidOperationException("지원하지 않는 항목 정의 구조입니다.");
        string name;
        using (var cmd = Command(c, tx, "SELECT Name FROM FieldDefinitions WHERE Id=$id", ("$id", id)))
            name = cmd.ExecuteScalar() as string ?? throw new ArgumentException("삭제할 사용자 정의 항목이 없거나 이미 삭제되었습니다.");
        bool eav = TableExists(c, tx, "FieldValues") && TableExists(c, tx, "DiaryRecords") && !definitions.ContainsKey("ColumnName");
        string storage = "Value";
        if (eav)
        {
            var values = Columns(c, tx, "FieldValues");
            if (!new[] { "RecordId", "FieldId", "Value" }.All(values.ContainsKey)) throw new InvalidOperationException("지원하지 않는 EAV 구조입니다.");
        }
        else
        {
            if (!definitions.ContainsKey("ColumnName") || !TableExists(c, tx, "TestRecords") || TableExists(c, tx, "FieldValues"))
                throw new InvalidOperationException("저장 방식이 모호하거나 FieldId와 실제 컬럼의 명시적 연결이 없습니다. DB를 재구성하거나 추측하여 삭제하지 않습니다.");
            using var cmd = Command(c, tx, "SELECT ColumnName FROM FieldDefinitions WHERE Id=$id", ("$id", id));
            storage = cmd.ExecuteScalar() as string ?? throw new InvalidOperationException("실제 컬럼 이름이 없습니다.");
            var physical = Columns(c, tx, "TestRecords");
            if (!physical.TryGetValue(storage, out bool primary) || primary || ReservedName(storage) || !physical.ContainsKey("Id"))
                throw new InvalidOperationException("시스템 필수 컬럼이거나 실제 사용자 컬럼을 확인할 수 없어 삭제할 수 없습니다.");
            if (Scalar(c, tx, "SELECT count(*) FROM FieldDefinitions WHERE ColumnName=$column COLLATE NOCASE", ("$column", storage)) != 1)
                throw new InvalidOperationException("여러 FieldId가 같은 실제 컬럼을 참조하여 삭제할 수 없습니다.");
        }
        ValidateDeletionReferences(c, tx, eav); ForeignKeysValid(c, tx);
        long count = eav ? Scalar(c, tx, "SELECT count(DISTINCT RecordId) FROM FieldValues WHERE FieldId=$id AND Value IS NOT NULL AND trim(CAST(Value AS TEXT))<>''", ("$id", id))
            : Scalar(c, tx, $"SELECT count(*) FROM TestRecords WHERE {Identifier(storage)} IS NOT NULL AND trim(CAST({Identifier(storage)} AS TEXT))<>''");
        long history = TableExists(c, tx, "RecordChangeHistory") ? Scalar(c, tx, "SELECT count(*) FROM RecordChangeHistory WHERE FieldId=$id", ("$id", id)) : 0;
        var parts = new List<string> {
            RowsJson(c,tx,"SELECT type,name,tbl_name,sql FROM sqlite_master ORDER BY type,name"),
            RowsJson(c,tx,"SELECT * FROM FieldDefinitions WHERE Id=$id",("$id",id)),
            eav ? RowsJson(c,tx,"SELECT * FROM FieldValues WHERE FieldId=$id ORDER BY RecordId",("$id",id)) : RowsJson(c,tx,$"SELECT Id,{Identifier(storage)} FROM TestRecords ORDER BY Id")
        };
        foreach (string table in new[] { "FieldValidationRules", "FieldAllowedValues", "RecordChangeHistory" })
            if (TableExists(c, tx, table)) parts.Add(RowsJson(c, tx, $"SELECT * FROM {Identifier(table)} WHERE FieldId=$id ORDER BY " + (table == "RecordChangeHistory" ? "Id" : table == "FieldAllowedValues" ? "DisplayOrder" : "FieldId"), ("$id", id)));
        string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));
        return new(path, id, name, eav ? "EAV" : "Columns", storage, count, history, Revision(c, tx), fingerprint);
    }
    public bool PrepareFieldDeletion(long id) => database.PrepareFieldDeletion(id);
    public FieldDeletionPlan InspectFieldDeletion(long id, long? expectedRevision = null) => database.Execute(c =>
    {
        using var tx = c.BeginTransaction(deferred: true); if (expectedRevision is long revision) CheckRevision(c, tx, revision);
        var plan = DescribeDeletion(c, tx, database.CurrentPath!, id); tx.Commit(); return plan;
    });
    static string PreservedDeletionData(SqliteConnection c, SqliteTransaction tx, FieldDeletionPlan plan)
    {
        var parts = new List<string>();
        foreach (string table in new[] { "FieldDefinitions", "FieldValidationRules", "FieldAllowedValues" })
            if (TableExists(c, tx, table)) parts.Add(RowsJson(c, tx, $"SELECT * FROM {Identifier(table)} WHERE {(table == "FieldDefinitions" ? "Id" : "FieldId")}<>$id ORDER BY " +
                (table == "FieldDefinitions" ? "Id" : table == "FieldAllowedValues" ? "FieldId,DisplayOrder" : "FieldId"), ("$id", plan.FieldId)));
        if (TableExists(c, tx, "RecordChangeHistory")) parts.Add(RowsJson(c, tx, "SELECT * FROM RecordChangeHistory ORDER BY Id"));
        if (plan.IsEav)
        {
            parts.Add(RowsJson(c, tx, "SELECT * FROM DiaryRecords ORDER BY Id"));
            parts.Add(RowsJson(c, tx, "SELECT * FROM FieldValues WHERE FieldId<>$id ORDER BY RecordId,FieldId", ("$id", plan.FieldId)));
        }
        else parts.Add(RowsJson(c, tx, "SELECT " + string.Join(',', Columns(c, tx, "TestRecords").Keys.Where(n => !n.Equals(plan.StorageColumn,StringComparison.OrdinalIgnoreCase)).Select(Identifier)) + " FROM TestRecords ORDER BY Id"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));
    }
    public FieldDeletionResult? DeleteField(FieldDeletionPlan plan, Func<FieldDeletionPlan, bool> confirm, string? backupDirectory = null)
    {
        if (plan.FieldId <= 0) throw new ArgumentException("시스템 컬럼은 삭제할 수 없습니다.");
        if (!database.PrepareFieldDeletion(plan.FieldId) || !confirm(plan)) return null;
        var result = ExecuteFieldDeletion(plan, backupDirectory);
        return result with { Warnings = database.PublishFieldDeletion(plan, result.Revision) };
    }
    // 확인 대화상자와 화면 이벤트는 UI 스레드에서, 백업·삭제는 백그라운드에서 실행한다.
    public async Task<FieldDeletionResult?> DeleteFieldAsync(FieldDeletionPlan plan, Func<FieldDeletionPlan, bool> confirm, string? backupDirectory = null)
    {
        if (plan.FieldId <= 0) throw new ArgumentException("시스템 컬럼은 삭제할 수 없습니다.");
        if (!database.PrepareFieldDeletion(plan.FieldId) || !confirm(plan)) return null;
        var result = await Task.Run(() => ExecuteFieldDeletion(plan, backupDirectory));
        return result with { Warnings = database.PublishFieldDeletion(plan, result.Revision) };
    }
    FieldDeletionResult ExecuteFieldDeletion(FieldDeletionPlan plan, string? backupDirectory) =>
        database.Execute(c =>
        {
            if (!string.Equals(database.CurrentPath, plan.DatabasePath, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("DB 경로가 변경되었습니다. 삭제 대상을 다시 확인해 주세요.");
            using var tx = c.BeginTransaction(deferred: false); // Reserve the writer before backup; no DML before verified backup.
            var current = DescribeDeletion(c, tx, database.CurrentPath!, plan.FieldId);
            if (current != plan) throw new InvalidOperationException("확인 이후 항목·값·이력 또는 DB 구조가 변경되었습니다. 다시 확인 후 삭제해 주세요.");
            string preserved = PreservedDeletionData(c, tx, plan);
            string backup = DatabaseManager.BackupBeforeFieldDeletion(plan.DatabasePath, plan.FieldId, backupDirectory);
            try
            {
            if (plan.HistoryCount > 0)
            {
                Run(c, tx, """
                    CREATE TABLE IF NOT EXISTS DeletedFieldDefinitions (
                      FieldId INTEGER PRIMARY KEY, Name TEXT NOT NULL, StorageKind TEXT NOT NULL, StorageColumn TEXT NOT NULL,
                      DefinitionJson TEXT NOT NULL, RuleJson TEXT NOT NULL, AllowedValuesJson TEXT NOT NULL, DeletedUtc TEXT NOT NULL);
                    """);
                Run(c, tx, "INSERT INTO DeletedFieldDefinitions(FieldId,Name,StorageKind,StorageColumn,DefinitionJson,RuleJson,AllowedValuesJson,DeletedUtc) VALUES($id,$name,$kind,$column,$definition,$rule,$allowed,$time)",
                    ("$id",plan.FieldId),("$name",plan.Name),("$kind",plan.StorageKind),("$column",plan.StorageColumn),
                    ("$definition",RowsJson(c,tx,"SELECT * FROM FieldDefinitions WHERE Id=$id",("$id",plan.FieldId))),
                    ("$rule",TableExists(c,tx,"FieldValidationRules")?RowsJson(c,tx,"SELECT * FROM FieldValidationRules WHERE FieldId=$id",("$id",plan.FieldId)):"[]"),
                    ("$allowed",TableExists(c,tx,"FieldAllowedValues")?RowsJson(c,tx,"SELECT * FROM FieldAllowedValues WHERE FieldId=$id ORDER BY DisplayOrder",("$id",plan.FieldId)):"[]"),
                    ("$time",DateTime.UtcNow.ToString("O")));
            }
            if (plan.IsEav) Run(c, tx, "DELETE FROM FieldValues WHERE FieldId=$id", ("$id",plan.FieldId));
            else Run(c, tx, "ALTER TABLE TestRecords DROP COLUMN " + Identifier(plan.StorageColumn));
            foreach (string table in new[] { "FieldAllowedValues", "FieldValidationRules" })
                if (TableExists(c,tx,table)) Run(c,tx,$"DELETE FROM {Identifier(table)} WHERE FieldId=$id",("$id",plan.FieldId));
            Run(c,tx,"DELETE FROM FieldDefinitions WHERE Id=$id",("$id",plan.FieldId));
            Run(c,tx,"UPDATE DiarySchemaState SET Revision=Revision+1 WHERE Id=1");
            if (preserved != PreservedDeletionData(c,tx,plan)) throw new InvalidDataException("다른 항목·레코드·수정 이력 보존 검증에 실패해 삭제를 롤백했습니다.");
            ForeignKeysValid(c,tx);
            using (var check=Command(c,tx,"PRAGMA integrity_check")) if (!Equals(check.ExecuteScalar(),"ok")) throw new InvalidDataException("삭제 검증에 실패해 롤백했습니다.");
            long revision=Revision(c,tx); tx.Commit(); return new FieldDeletionResult(backup,revision,[]);
            }
            catch (Exception error)
            {
                tx.Rollback();
                throw new InvalidOperationException($"항목 삭제에 실패하여 DB 변경을 롤백했습니다.\n삭제 전 백업: {backup}\n{error.Message}", error);
            }
        });
}
