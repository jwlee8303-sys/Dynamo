using System.Data;
using System.Globalization;

namespace Dynamo;

public sealed class DiaryQueryResult(List<FieldDefinition> fields, DataTable table, long revision, string databasePath)
{
    public List<FieldDefinition> Fields { get; } = fields;
    public DataTable Table { get; } = table;
    public long Revision { get; set; } = revision;
    public string DatabasePath { get; } = databasePath;
    public DiaryStatistics? Statistics { get; init; }
    public static bool CellChanged(DataRow row, string column) => row.HasVersion(DataRowVersion.Original)
        && !Equals(row[column], row[column, DataRowVersion.Original]);
    public int ChangedRowCount => Table.Rows.Cast<DataRow>().Count(row => row.RowState == DataRowState.Modified && Fields.Any(f => CellChanged(row, f.ColumnName)));
}

public sealed partial class DiaryRepository
{
    public List<FieldDefinition> LoadDefinitions()
    {
        EnsureSchema();
        return database.Execute(c =>
        {
            using var tx = c.BeginTransaction(); var fields = ReadFields(c, tx); tx.Commit(); return fields;
        });
    }

    public DiaryQueryResult Query(long dateFieldId, DateTime start, DateTime end)
    {
        if (start.Date > end.Date) throw new ArgumentException("시작일은 종료일보다 늦을 수 없습니다.");
        EnsureSchema();
        return database.Execute(c =>
        {
            using var tx = c.BeginTransaction();
            var fields = ReadFields(c, tx).Where(f => f.IsActive).ToList();
            if (!fields.Any(f => f.Id == dateFieldId && f.Kind == FieldKind.Date))
                throw new ArgumentException("조회 기준으로 활성 날짜형 항목을 선택해 주세요.");
            var table = CreateTable(fields);
            const string matches = """
                SELECT r.Id, d.Value AS QueryDate FROM DiaryRecords r
                JOIN FieldValues d ON d.RecordId=r.Id AND d.FieldId=$field
                WHERE d.Value >= $start AND d.Value <= $end
                  AND length(d.Value)=10 AND date(d.Value)=d.Value
                """;
            var parameters = new (string, object?)[] { ("$field", dateFieldId), ("$start", start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$end", end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) };
            using (var command = Command(c, tx, matches + " ORDER BY d.Value,r.Id", parameters))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                {
                    var row = table.NewRow(); row["_id"] = reader.GetInt64(0); row["_key"] = Guid.NewGuid().ToString("N");
                    table.Rows.Add(row);
                }
            var rows = table.Rows.Cast<DataRow>().ToDictionary(r => (long)r["_id"]);
            var byId = fields.ToDictionary(f => f.Id);
            using (var command = Command(c, tx, "WITH Matches AS (" + matches + ") SELECT v.RecordId,v.FieldId,v.Value FROM FieldValues v JOIN Matches m ON m.Id=v.RecordId", parameters))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                    if (byId.TryGetValue(reader.GetInt64(1), out var field)) rows[reader.GetInt64(0)][field.ColumnName] = CellValue(field, reader.GetString(2));
            var result = new DiaryQueryResult(fields, table, Revision(c, tx), database.CurrentPath!);
            tx.Commit(); table.AcceptChanges(); return result;
        });
    }

    public int SaveQueryChanges(DiaryQueryResult result, DatabaseSettings settings)
    {
        if (!settings.AllowQueryEditing) throw new InvalidOperationException("시험일지 조회 데이터 수정 허용이 OFF입니다.");
        var changed = result.Table.Rows.Cast<DataRow>().Where(r => r.RowState == DataRowState.Modified).ToList();
        if (result.Table.Rows.Cast<DataRow>().Any(r => r.RowState is DataRowState.Added or DataRowState.Deleted))
            throw new InvalidOperationException("조회 화면에서는 기존 행만 수정할 수 있습니다.");
        var changes = new List<(DataRow Row, FieldDefinition Field, string Value)>();
        foreach (var row in changed)
        {
            if (!Equals(row["_id"], row["_id", DataRowVersion.Original])) throw new InvalidOperationException("기록 ID는 변경할 수 없습니다.");
            int rowNumber = result.Table.Rows.IndexOf(row) + 1;
            var normalized = new string[result.Fields.Count];
            for (int i = 0; i < result.Fields.Count; i++)
            {
                var field = result.Fields[i];
                string value;
                try { value = DiaryValue.Normalize(field, row[field.ColumnName]); }
                catch (ArgumentException error) { throw new ArgumentException($"{rowNumber}행: {error.Message}"); }
                normalized[i] = value;
                if (DiaryQueryResult.CellChanged(row, field.ColumnName)) changes.Add((row, field, value));
            }
            EnsureRowHasDate(rowNumber, result.Fields, normalized);
        }
        // Match ChangeFolder's lock ordering: DB operation first, settings permission second.
        int count = database.Execute(c => settings.WithQueryEditPermission(() =>
        {
            if (!string.Equals(result.DatabasePath, database.CurrentPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("DB 경로가 변경되었습니다. 다시 조회해 주세요.");
            using var tx = c.BeginTransaction(); CheckRevision(c, tx, result.Revision);
            var fields = ReadFields(c, tx).Where(f => f.IsActive).ToList();
            if (!fields.SequenceEqual(result.Fields)) throw new InvalidOperationException("입력 항목이 변경되었습니다. 다시 조회해 주세요.");
            var modifiedIds = new HashSet<long>(); string now = DateTime.UtcNow.ToString("O");
            foreach (var (row, field, value) in changes)
            {
                long id = (long)row["_id"];
                using var read = Command(c, tx, "SELECT v.Value FROM DiaryRecords r LEFT JOIN FieldValues v ON v.RecordId=r.Id AND v.FieldId=$field WHERE r.Id=$id", ("$field", field.Id), ("$id", id));
                var old = read.ExecuteScalar();
                if (old is null) throw new InvalidOperationException("수정할 기록이 없습니다. 다시 조회해 주세요.");
                string? oldText = old is DBNull ? null : (string)old;
                string expected = DiaryValue.Format(row[field.ColumnName, DataRowVersion.Original]);
                string comparable = field.Kind == FieldKind.Checkbox ? DiaryValue.Format(CellValue(field, oldText ?? "")) : oldText ?? "";
                if (comparable != expected) throw new InvalidOperationException("다른 작업에서 값이 변경되었습니다. 다시 조회해 주세요.");
                string oldCanonical;
                try { oldCanonical = DiaryValue.ParseType(field, oldText, false); } catch (ArgumentException) { oldCanonical = oldText ?? ""; }
                if (oldCanonical == value) continue;
                Run(c, tx, "INSERT INTO FieldValues(RecordId,FieldId,Value) VALUES($id,$field,$value) ON CONFLICT(RecordId,FieldId) DO UPDATE SET Value=excluded.Value",
                    ("$id", id), ("$field", field.Id), ("$value", value));
                Run(c, tx, "INSERT INTO RecordChangeHistory(RecordId,FieldId,OldValue,NewValue,ChangedUtc) VALUES($id,$field,$old,$new,$time)",
                    ("$id", id), ("$field", field.Id), ("$old", oldText), ("$new", value), ("$time", now));
                modifiedIds.Add(id);
            }
            foreach (long id in modifiedIds) Run(c, tx, "UPDATE DiaryRecords SET ModifiedUtc=$time WHERE Id=$id", ("$time", now), ("$id", id));
            if (modifiedIds.Count > 0) Run(c, tx, "UPDATE DiarySchemaState SET Revision=Revision+1 WHERE Id=1");
            tx.Commit(); return modifiedIds.Count;
        }));
        foreach (var (row, field, value) in changes) row[field.ColumnName] = CellValue(field, value);
        result.Table.AcceptChanges();
        if (count > 0) result.Revision++;
        return count;
    }
}
