using System.Globalization;

namespace Dynamo;

public enum DiaryFilterOperator { Contains, Equal, StartsWith, AtLeast, AtMost, Between, True, False }
public sealed record DiaryFilter(long FieldId, DiaryFilterOperator Operator, string Value = "", string Upper = "");
public sealed record DiaryQueryOptions(long DateFieldId, DateTime Start, DateTime End,
    IReadOnlyList<DiaryFilter>? Filters = null, long? SortFieldId = null, bool Descending = false);
public sealed record DiaryStatistics(long Count, double? Min, double? Max, double? Average, double? SampleDeviation)
{
    public static DiaryStatistics Empty { get; } = new(0, null, null, null, null);
    static string Display(double? value) => value?.ToString("G12", CultureInfo.InvariantCulture) ?? "—";
    public string Summary => $"MAX {Display(Max)}    MIN {Display(Min)}    AVG {Display(Average)}    STDEV.S {Display(SampleDeviation)}    COUNT {Count}";
}

public static class DiaryFilters
{
    public static DiaryFilterOperator[] Operators(FieldKind kind) => kind switch {
        FieldKind.Text => [DiaryFilterOperator.Contains, DiaryFilterOperator.Equal, DiaryFilterOperator.StartsWith],
        FieldKind.Number => [DiaryFilterOperator.Equal, DiaryFilterOperator.AtLeast, DiaryFilterOperator.AtMost, DiaryFilterOperator.Between],
        FieldKind.Date => [DiaryFilterOperator.Equal, DiaryFilterOperator.Between],
        _ => [DiaryFilterOperator.True, DiaryFilterOperator.False]
    };
    public static string Label(DiaryFilterOperator op) => op switch {
        DiaryFilterOperator.Contains => "포함", DiaryFilterOperator.Equal => "일치", DiaryFilterOperator.StartsWith => "시작 문자",
        DiaryFilterOperator.AtLeast => "이상", DiaryFilterOperator.AtMost => "이하", DiaryFilterOperator.Between => "범위 / 기간",
        DiaryFilterOperator.True => "참", _ => "거짓"
    };
    public static double? Number(string? text) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && double.IsFinite(n) ? n : null;
    public static string? Date(string? text) => DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
    public static long? Flag(string? text) => text?.Trim().ToLowerInvariant() switch { "true" or "1" or "y" or "예" => 1, "false" or "0" or "n" or "아니오" => 0, _ => null };
    public static DiaryFilter Validate(FieldDefinition field, DiaryFilter filter)
    {
        if (!Operators(field.Kind).Contains(filter.Operator)) throw new ArgumentException($"{field.Name}: 지원하지 않는 검색 조건입니다.");
        if (field.Kind == FieldKind.Checkbox) return filter;
        string Parse(string value) => field.Kind switch {
            FieldKind.Number => Number(value)?.ToString("R", CultureInfo.InvariantCulture) ?? throw new ArgumentException($"{field.Name}: 검색값은 유한한 실수여야 합니다."),
            FieldKind.Date => Date(value) ?? throw new ArgumentException($"{field.Name}: 검색 날짜는 yyyy-MM-dd 형식이어야 합니다."),
            _ => value
        };
        var result = filter with { Value = Parse(filter.Value), Upper = filter.Operator == DiaryFilterOperator.Between ? Parse(filter.Upper) : "" };
        if (filter.Operator == DiaryFilterOperator.Between && (field.Kind == FieldKind.Number
            ? Number(result.Value) > Number(result.Upper) : string.CompareOrdinal(result.Value, result.Upper) > 0))
            throw new ArgumentException($"{field.Name}: 범위의 시작값이 종료값보다 큽니다.");
        return result;
    }
}
