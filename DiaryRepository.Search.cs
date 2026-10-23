using System.Data;
using System.Globalization;

namespace Dynamo;

public sealed partial class DiaryRepository
{
    // Read-only query path: no schema initialization or migration, including during auto-search.
    public DiaryQueryResult Query(DiaryQueryOptions options, CancellationToken cancellation = default, long? statisticsFieldId = null, bool statisticsOnly = false)
    {
        if (options.Start.Date > options.End.Date) throw new ArgumentException("시작일은 종료일보다 늦을 수 없습니다.");
        cancellation.ThrowIfCancellationRequested();
        return database.Execute(c =>
        {
            cancellation.ThrowIfCancellationRequested();
            c.CreateFunction<string?, double?>("dm_number", value => { cancellation.ThrowIfCancellationRequested(); return DiaryFilters.Number(value); }, true);
            c.CreateFunction<string?, string?>("dm_date", value => { cancellation.ThrowIfCancellationRequested(); return DiaryFilters.Date(value); }, true);
            c.CreateFunction<string?, long?>("dm_flag", DiaryFilters.Flag, true);
            c.CreateFunction<string?, string?>("dm_text", value => value?.ToUpperInvariant(), true);
            using var tx = c.BeginTransaction(deferred: true);
            var fields = ReadFields(c, tx).Where(f => f.IsActive).ToList(); var byId = fields.ToDictionary(f => f.Id);
            FieldDefinition Field(long id) => id == 0 ? new(0, "Id", FieldKind.Number, 0, true, false, "") :
                byId.TryGetValue(id, out var f) ? f : throw new ArgumentException("검색 대상 항목이 변경되었거나 유효하지 않습니다.");
            if (Field(options.DateFieldId).Kind != FieldKind.Date) throw new ArgumentException("날짜형 기준 항목을 선택해 주세요.");
            var parameters = new List<(string, object?)> { ("$date", options.DateFieldId), ("$start", options.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$end", options.End.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) };
            string from = " FROM DiaryRecords r JOIN FieldValues d ON d.RecordId=r.Id AND d.FieldId=$date";
            var where = new List<string> { "d.Value >= $start AND d.Value <= $end AND dm_date(d.Value) IS NOT NULL" };
            var aliases = new Dictionary<long, string> { [options.DateFieldId] = "d.Value" };
            string Raw(long id)
            {
                Field(id); // Only known definition IDs can participate; aliases are generated, never user identifiers.
                if (!aliases.TryGetValue(id, out var raw))
                {
                    string alias = "f" + aliases.Count, param = "$id" + aliases.Count;
                    from += $" LEFT JOIN FieldValues {alias} ON {alias}.RecordId=r.Id AND {alias}.FieldId={param}";
                    parameters.Add((param, id)); aliases[id] = raw = alias + ".Value";
                }
                return raw;
            }
            string Typed(long id) => id == 0 ? "r.Id" : Field(id).Kind switch {
                FieldKind.Number => "dm_number(" + Raw(id) + ")", FieldKind.Date => "dm_date(" + Raw(id) + ")",
                FieldKind.Checkbox => "dm_flag(" + Raw(id) + ")", _ => "dm_text(NULLIF(" + Raw(id) + ",''))"
            };
            foreach (var input in options.Filters ?? [])
            {
                var field = Field(input.FieldId); var filter = DiaryFilters.Validate(field, input); string expr = Typed(field.Id);
                string key = "$v" + parameters.Count, upper = key + "b";
                object Value(string text) => field.Kind == FieldKind.Number ? DiaryFilters.Number(text)!.Value : field.Kind == FieldKind.Text ? text.ToUpperInvariant() : text;
                parameters.Add((key, Value(filter.Value))); parameters.Add((upper, filter.Operator == DiaryFilterOperator.Between ? Value(filter.Upper) : ""));
                where.Add(filter.Operator switch {
                    DiaryFilterOperator.Contains => $"instr({expr},{key})>0", DiaryFilterOperator.StartsWith => $"instr({expr},{key})=1",
                    DiaryFilterOperator.Equal => $"{expr}={key}", DiaryFilterOperator.AtLeast => $"{expr}>={key}",
                    DiaryFilterOperator.AtMost => $"{expr}<={key}", DiaryFilterOperator.Between => $"{expr} BETWEEN {key} AND {upper}",
                    DiaryFilterOperator.True => $"{expr}=1", _ => $"{expr}=0"
                });
            }
            string sort = options.SortFieldId is null ? "d.Value" : options.SortFieldId == 0 ? "r.Id" : Typed(options.SortFieldId.Value);
            string? statsExpr = null;
            if (statisticsFieldId is long statsId)
            {
                if (Field(statsId).Kind != FieldKind.Number) throw new ArgumentException("통계 대상은 실수형 항목이어야 합니다.");
                statsExpr = Typed(statsId);
            }
            string matches = "SELECT r.Id" + from + " WHERE " + string.Join(" AND ", where);
            string order = $" ORDER BY ({sort}) IS NULL, {sort} {(options.Descending ? "DESC" : "ASC")},r.Id ASC";
            var table = CreateTable(fields);
            if (!statisticsOnly)
            {
                using (var command = Command(c, tx, matches + order, parameters.ToArray()))
                using (var reader = command.ExecuteReader())
                    while (reader.Read())
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var row = table.NewRow(); row["_id"] = reader.GetInt64(0); row["_key"] = Guid.NewGuid().ToString("N"); table.Rows.Add(row);
                    }
                var rows = table.Rows.Cast<DataRow>().ToDictionary(r => (long)r["_id"]);
                using (var command = Command(c, tx, "WITH Matches AS (" + matches + ") SELECT v.RecordId,v.FieldId,v.Value FROM FieldValues v JOIN Matches m ON m.Id=v.RecordId", parameters.ToArray()))
                using (var reader = command.ExecuteReader())
                    while (reader.Read())
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (byId.TryGetValue(reader.GetInt64(1), out var field)) rows[reader.GetInt64(0)][field.ColumnName] = reader.IsDBNull(2) ? DBNull.Value : CellValue(field, reader.GetString(2));
                    }
            }
            DiaryStatistics? statistics = null;
            if (statsExpr is not null)
            {
                long count = 0; double mean = 0, m2 = 0, min = double.PositiveInfinity, max = double.NegativeInfinity;
                using var command = Command(c, tx, "SELECT " + statsExpr + from + " WHERE " + string.Join(" AND ", where), parameters.ToArray());
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    cancellation.ThrowIfCancellationRequested(); if (reader.IsDBNull(0)) continue;
                    double value = reader.GetDouble(0); count++; min = Math.Min(min, value); max = Math.Max(max, value);
                    double delta = value - mean; mean += delta / count; m2 += delta * (value - mean);
                }
                statistics = count == 0 ? DiaryStatistics.Empty : new(count, min, max, mean, count > 1 ? Math.Sqrt(Math.Max(0, m2 / (count - 1))) : null);
            }
            var result = new DiaryQueryResult(fields, table, Revision(c, tx), database.CurrentPath!) { Statistics = statistics };
            cancellation.ThrowIfCancellationRequested(); tx.Commit(); table.AcceptChanges(); return result;
        });
    }
}
