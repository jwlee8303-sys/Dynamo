using System.Data;
using System.Globalization;

namespace Dynamo;

public sealed record DiaryEntryRequest(long? DateFieldId = null, DateTime? Start = null, DateTime? End = null);
public sealed record DiaryEntrySnapshot(DiarySnapshot Snapshot, DiaryEntryRequest Request, string DatabasePath);

public sealed partial class DiaryRepository
{
    // A separate reader keeps the lookup tab's queries and stored activation flags unchanged.
    public DiaryEntrySnapshot LoadEntry(DiaryEntryRequest request)
    {
        if (request.Start.HasValue != request.End.HasValue || request.Start?.Date > request.End?.Date)
            throw new ArgumentException("시작일과 종료일을 확인해 주세요. 시작일은 종료일보다 늦을 수 없습니다.");
        bool initialized = database.Execute(c =>
        {
            using var command = Command(c, null, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='FieldDefinitions'");
            return Convert.ToInt64(command.ExecuteScalar()) > 0;
        });
        if (!initialized) LoadDefinitions(); // Preserve the existing initialization behavior for a new, empty DB.
        return database.Execute<DiaryEntrySnapshot>(c =>
        {
            using var tx = c.BeginTransaction(deferred: true);
            var fields = new List<FieldDefinition>();
            using (var command = Command(c, tx, "SELECT Id,Name,DataType,DisplayOrder,IsActive,IsRequired,DefaultValue FROM FieldDefinitions ORDER BY DisplayOrder,Id"))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                {
                    if (reader.GetInt64(0) <= 0 || string.IsNullOrWhiteSpace(reader.GetString(1)) ||
                        !Enum.TryParse<FieldKind>(reader.GetString(2), out var kind) || !Enum.IsDefined(kind)) continue;
                    fields.Add(new(reader.GetInt64(0), reader.GetString(1), kind, reader.GetInt32(3), reader.GetBoolean(4), reader.GetBoolean(5), reader.GetString(6)));
                }
            fields = WithRules(c, tx, fields);
            var dates = fields.Where(f => f.Kind == FieldKind.Date).ToList();
            var date = dates.FirstOrDefault(f => f.Id == request.DateFieldId)
                ?? dates.FirstOrDefault(f => f.Name == "일자") ?? dates.FirstOrDefault(f => f.Name == "날짜")
                ?? dates.FirstOrDefault(f => f.Name == "시험일") ?? dates.FirstOrDefault();
            if (request.Start.HasValue && date is null) throw new ArgumentException("기간 조회에 사용할 날짜형 항목이 없습니다.");
            var applied = request with { DateFieldId = date?.Id };
            const string candidate = """
                WITH Candidates AS (
                  SELECT r.Id, CASE WHEN length(v.Value)=10 AND date(v.Value) IS NOT NULL AND date(v.Value)=v.Value
                    THEN v.Value END AS EntryDate
                  FROM DiaryRecords r LEFT JOIN FieldValues v ON v.RecordId=r.Id AND v.FieldId=$field
                ), Picked AS (
                """;
            var sql = candidate + (request.Start.HasValue
                ? "SELECT Id,EntryDate FROM Candidates WHERE EntryDate >= $start AND EntryDate <= $end) "
                : "SELECT Id,EntryDate FROM Candidates ORDER BY EntryDate IS NULL,EntryDate DESC,Id DESC LIMIT 5) ");
            var parameters = new (string, object?)[] {
                ("$field", date?.Id), ("$start", request.Start?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                ("$end", request.End?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) };
            // NULL dates appear before valid dates in the selected set, leaving the newest record last.
            var table = CreateTable(fields.Select(f => f with { IsActive = true }));
            using (var command = Command(c, tx, sql + "SELECT Id FROM Picked ORDER BY EntryDate,Id", parameters))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                {
                    var row = table.NewRow(); row["_id"] = reader.GetInt64(0); row["_key"] = Guid.NewGuid().ToString("N");
                    foreach (var field in fields) row[field.ColumnName] = CellValue(field, field.DefaultValue);
                    table.Rows.Add(row);
                }
            var rows = table.Rows.Cast<DataRow>().ToDictionary(r => (long)r["_id"]);
            var byId = fields.ToDictionary(f => f.Id);
            using (var command = Command(c, tx, sql + "SELECT v.RecordId,v.FieldId,v.Value FROM FieldValues v JOIN Picked p ON p.Id=v.RecordId", parameters))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                    if (byId.TryGetValue(reader.GetInt64(1), out var field)) rows[reader.GetInt64(0)][field.ColumnName] = CellValue(field, reader.GetString(2));
            var snapshot = new DiarySnapshot(fields, table, Revision(c, tx), false);
            tx.Commit(); table.AcceptChanges(); return new(snapshot, applied, database.CurrentPath!);
        });
    }
}
