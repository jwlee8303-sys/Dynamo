using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Dynamo;

public enum FieldInputMode { Free, Choice }
public sealed record FieldRule(FieldInputMode InputMode = FieldInputMode.Free, double? NumberMin = null, double? NumberMax = null,
    string? DateMin = null, string? DateMax = null, int? TextMaxLength = null, string? TextPattern = null, string AllowedValuesJson = "[]")
{
    public static FieldRule None { get; } = new();
    static readonly ConditionalWeakTable<FieldRule, string[]> Cache = new();
    public IReadOnlyList<string> AllowedValues => Cache.GetValue(this, r => JsonSerializer.Deserialize<string[]>(r.AllowedValuesJson) ?? []);
}

public static class FieldValidation
{
    public static string Normalize(FieldDefinition field, object? value, bool enforceRequired = true)
    {
        string text = DiaryValue.ParseType(field, value, enforceRequired);
        if (string.IsNullOrWhiteSpace(text)) return text;
        var rule = field.Rule;
        if (rule.InputMode == FieldInputMode.Choice && !rule.AllowedValues.Contains(text, StringComparer.Ordinal))
            throw new ArgumentException($"{field.Name}: 지정 목록에서만 선택할 수 있습니다.");
        if (field.Kind == FieldKind.Number)
        {
            double number = double.Parse(text, CultureInfo.InvariantCulture);
            if (rule.NumberMin is double min && number < min || rule.NumberMax is double max && number > max)
                throw new ArgumentException($"{field.Name}: 숫자 범위 {rule.NumberMin?.ToString(CultureInfo.InvariantCulture) ?? "제한 없음"} ~ {rule.NumberMax?.ToString(CultureInfo.InvariantCulture) ?? "제한 없음"}를 벗어났습니다.");
        }
        if (field.Kind == FieldKind.Date && (rule.DateMin is not null && string.CompareOrdinal(text, rule.DateMin) < 0 || rule.DateMax is not null && string.CompareOrdinal(text, rule.DateMax) > 0))
            throw new ArgumentException($"{field.Name}: 날짜 범위 {rule.DateMin ?? "제한 없음"} ~ {rule.DateMax ?? "제한 없음"}를 벗어났습니다.");
        if (field.Kind == FieldKind.Text)
        {
            if (rule.TextMaxLength is int length && text.Length > length) throw new ArgumentException($"{field.Name}: 문자는 최대 {length}자까지 입력할 수 있습니다.");
            if (!string.IsNullOrEmpty(rule.TextPattern))
            {
                try
                {
                    if (!Regex.IsMatch(text, "\\A(?:" + rule.TextPattern + ")\\z", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                        throw new ArgumentException($"{field.Name}: 지정한 문자 입력 형식과 일치하지 않습니다.");
                }
                catch (RegexMatchTimeoutException) { throw new ArgumentException($"{field.Name}: 입력 형식 검사 시간이 초과되었습니다."); }
            }
        }
        return text;
    }
    public static string? Error(FieldDefinition field, object? value)
    {
        try { Normalize(field, value); return null; }
        catch (Exception error) when (error is ArgumentException or RegexMatchTimeoutException) { return error.Message; }
    }
    public static void ValidateRule(FieldDefinition field)
    {
        var rule = field.Rule;
        if (!Enum.IsDefined(rule.InputMode)) throw new ArgumentException("올바른 입력 방식을 선택해 주세요.");
        if (rule.NumberMin.HasValue && !double.IsFinite(rule.NumberMin.Value) || rule.NumberMax.HasValue && !double.IsFinite(rule.NumberMax.Value) || rule.NumberMin > rule.NumberMax)
            throw new ArgumentException($"{field.Name}: 숫자 최소·최대값이 올바르지 않습니다.");
        foreach (string? bound in new[] { rule.DateMin, rule.DateMax })
            if (bound is not null && (!DateTime.TryParseExact(bound, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
                throw new ArgumentException($"{field.Name}: 날짜 제한은 yyyy-MM-dd 형식이어야 합니다.");
        if (rule.DateMin is not null && rule.DateMax is not null && string.CompareOrdinal(rule.DateMin, rule.DateMax) > 0)
            throw new ArgumentException($"{field.Name}: 날짜 최소값이 최대값보다 늦습니다.");
        if (rule.TextMaxLength < 0) throw new ArgumentException($"{field.Name}: 최대 길이는 0 이상이어야 합니다.");
        if (!string.IsNullOrEmpty(rule.TextPattern)) _ = new Regex("\\A(?:" + rule.TextPattern + ")\\z", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (rule.InputMode == FieldInputMode.Choice && rule.AllowedValues.Count == 0) throw new ArgumentException($"{field.Name}: 허용값을 하나 이상 추가해 주세요.");
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string value in rule.AllowedValues)
        {
            string normalized = Normalize(field with { Rule = rule with { InputMode = FieldInputMode.Free } }, value);
            if (string.IsNullOrWhiteSpace(value) || normalized != value || !unique.Add(normalized)) throw new ArgumentException($"{field.Name}: 허용값이 비어 있거나 중복되었거나 자료형 형식이 올바르지 않습니다.");
        }
    }
}
