using System.Globalization;
using System.Text;

namespace Dynamo;

public enum FieldKind { Text, Number, Date, Checkbox }

public sealed record FieldDefinition(long Id, string Name, FieldKind Kind, int DisplayOrder,
    bool IsActive, bool IsRequired, string DefaultValue)
{
    public FieldRule Rule { get; init; } = FieldRule.None;
    // ID-based DataTable/binding key, independent of Name (the literal user display name).
    // This is not a physical SQLite column: the EAV repository links FieldValues by FieldId.
    public string ColumnName => "F" + Id;
    public string TypeName => Kind switch { FieldKind.Text => "문자", FieldKind.Number => "실수", FieldKind.Date => "날짜", _ => "체크박스" };
    public string Label => $"{Name} · {TypeName}{(IsRequired ? " · 필수" : "")}{(IsActive ? "" : " · 비활성")}";
}

public static class DiaryValue
{
    public static string Normalize(FieldDefinition field, object? value, bool enforceRequired = true)
        => FieldValidation.Normalize(field, value, enforceRequired);
    public static string Format(object? value) => value is null or DBNull ? "" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    internal static string ParseType(FieldDefinition field, object? value, bool enforceRequired = true)
    {
        var text = value is null or DBNull ? "" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            if (enforceRequired && field.IsRequired) throw new ArgumentException($"{field.Name}: 필수 입력 항목입니다.");
            return "";
        }
        switch (field.Kind)
        {
            case FieldKind.Text: return text;
            case FieldKind.Number:
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number))
                    return number.ToString("R", CultureInfo.InvariantCulture);
                throw new ArgumentException($"{field.Name}: 유한한 실수를 입력해 주세요. 소수점은 '.'을 사용합니다.");
            case FieldKind.Date:
                if (DateTime.TryParseExact(text.Trim(), ["yyyy-MM-dd", "yyyy-M-d", "yyyy/MM/dd", "yyyy/M/d"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                throw new ArgumentException($"{field.Name}: 날짜는 yyyy-MM-dd 형식으로 입력해 주세요.");
            case FieldKind.Checkbox:
                if (bool.TryParse(text, out var flag)) return flag ? "true" : "false";
                if (text.Trim() is "1" or "예" or "Y" or "y") return "true";
                if (text.Trim() is "0" or "아니오" or "N" or "n") return "false";
                throw new ArgumentException($"{field.Name}: 체크박스 값은 true/false 또는 1/0을 사용합니다.");
            default: throw new ArgumentException("지원하지 않는 자료형입니다.");
        }
    }
}

// Excel uses quoted TSV for embedded tabs, newlines and double quotes.
public static class DiaryClipboard
{
    public static string Write(IEnumerable<IEnumerable<string>> rows) => string.Join("\r\n", rows.Select(row =>
        string.Join('\t', row.Select(value => value.IndexOfAny(['\t', '\r', '\n', '"']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value))));

    public static List<List<string>> Read(string text)
    {
        if (text.Length > 10_000_000) throw new ArgumentException("붙여넣기 데이터가 너무 큽니다. 나누어 붙여넣어 주세요.");
        var rows = new List<List<string>>(); var row = new List<string>(); var value = new StringBuilder();
        bool quoted = false, endedRow = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i]; endedRow = false;
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { value.Append('"'); i++; }
                    else quoted = false;
                }
                else value.Append(c);
            }
            else if (c == '"' && value.Length == 0) quoted = true;
            else if (c == '\t') { row.Add(value.ToString()); value.Clear(); }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(value.ToString()); value.Clear(); rows.Add(row); row = []; endedRow = true;
            }
            else value.Append(c);
        }
        if (quoted) throw new ArgumentException("붙여넣기 데이터의 따옴표가 닫히지 않았습니다.");
        if (!endedRow) { row.Add(value.ToString()); rows.Add(row); }
        if (rows.Count > 10000) throw new ArgumentException("한 번에 10,000행까지만 붙여넣을 수 있습니다.");
        return rows;
    }
}
