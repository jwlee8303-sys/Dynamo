using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Dynamo;

public sealed record RuleConflict(long RecordId, string FieldName, string Reason);
public sealed partial class DiaryRepository
{
    static bool RulesInstalled(SqliteConnection c, SqliteTransaction? tx)
    { using var command = Command(c, tx, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='FieldValidationRules'"); return Convert.ToInt64(command.ExecuteScalar()) == 1; }
    public bool CanSaveRules => database.Execute(c => RulesInstalled(c, null));
    static List<FieldDefinition> WithRules(SqliteConnection c, SqliteTransaction tx, List<FieldDefinition> fields)
    {
        if (!RulesInstalled(c, tx)) return fields;
        var rules = new Dictionary<long, FieldRule>(); var allowed = new Dictionary<long, List<string>>();
        using (var command = Command(c, tx, "SELECT FieldId,Value FROM FieldAllowedValues ORDER BY FieldId,DisplayOrder"))
        using (var reader = command.ExecuteReader()) while (reader.Read())
        { long id = reader.GetInt64(0); if (!allowed.TryGetValue(id, out var list)) allowed[id] = list = []; list.Add(reader.GetString(1)); }
        using (var command = Command(c, tx, "SELECT FieldId,InputMode,NumberMin,NumberMax,DateMin,DateMax,TextMaxLength,TextPattern FROM FieldValidationRules"))
        using (var reader = command.ExecuteReader()) while (reader.Read())
        {
            long id = reader.GetInt64(0);
            rules[id] = new(Enum.Parse<FieldInputMode>(reader.GetString(1)), reader.IsDBNull(2) ? null : reader.GetDouble(2), reader.IsDBNull(3) ? null : reader.GetDouble(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), JsonSerializer.Serialize(allowed.GetValueOrDefault(id) ?? []));
        }
        return fields.Select(f => rules.TryGetValue(f.Id, out var rule) ? f with { Rule = rule } : f).ToList();
    }
    static void SaveRule(SqliteConnection c, SqliteTransaction tx, long id, FieldRule rule)
    {
        if (!RulesInstalled(c, tx))
        {
            if (rule != FieldRule.None) throw new InvalidOperationException("입력 규칙을 저장하려면 DB 백업과 승인된 입력 규칙 마이그레이션이 먼저 필요합니다.");
            return;
        }
        Run(c, tx, """
            INSERT INTO FieldValidationRules(FieldId,InputMode,NumberMin,NumberMax,DateMin,DateMax,TextMaxLength,TextPattern)
            VALUES($id,$mode,$min,$max,$dmin,$dmax,$len,$pattern) ON CONFLICT(FieldId) DO UPDATE SET
            InputMode=excluded.InputMode,NumberMin=excluded.NumberMin,NumberMax=excluded.NumberMax,
            DateMin=excluded.DateMin,DateMax=excluded.DateMax,TextMaxLength=excluded.TextMaxLength,TextPattern=excluded.TextPattern
            """, ("$id", id), ("$mode", rule.InputMode.ToString()), ("$min", rule.NumberMin), ("$max", rule.NumberMax),
            ("$dmin", rule.DateMin), ("$dmax", rule.DateMax), ("$len", rule.TextMaxLength), ("$pattern", rule.TextPattern));
        Run(c, tx, "DELETE FROM FieldAllowedValues WHERE FieldId=$id", ("$id", id));
        for (int i = 0; i < rule.AllowedValues.Count; i++) Run(c, tx, "INSERT INTO FieldAllowedValues(FieldId,DisplayOrder,Value) VALUES($id,$order,$value)", ("$id", id), ("$order", i), ("$value", rule.AllowedValues[i]));
    }
    static List<RuleConflict> Conflicts(SqliteConnection c, SqliteTransaction tx, IReadOnlyList<FieldDefinition> requested, List<FieldDefinition> current)
    {
        var conflicts = new List<RuleConflict>();
        foreach (var field in requested)
        {
            var old = current.FirstOrDefault(f => f.Id == field.Id);
            if (old is not null && old.Rule == field.Rule && old.IsRequired == field.IsRequired) continue;
            using var command = Command(c, tx, "SELECT r.Id,v.Value FROM DiaryRecords r LEFT JOIN FieldValues v ON v.RecordId=r.Id AND v.FieldId=$field", ("$field", field.Id));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                object value = old is null ? field.DefaultValue : reader.GetValue(1);
                var error = FieldValidation.Error(field, value);
                if (error is not null) conflicts.Add(new(reader.GetInt64(0), field.Name, error));
            }
        }
        return conflicts;
    }
    public List<RuleConflict> PreviewRuleConflicts(IReadOnlyList<FieldDefinition> requested) => database.Execute(c =>
    {
        using var tx = c.BeginTransaction(deferred: true); var result = Conflicts(c, tx, requested, ReadFields(c, tx)); tx.Commit(); return result;
    });
}
