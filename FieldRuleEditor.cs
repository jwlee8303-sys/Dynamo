using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace Dynamo;

public sealed class FieldRuleEditor : StackPanel
{
    readonly ComboBox mode = new() { ItemsSource = new[] { "자유 입력", "지정 목록에서만 선택" }, SelectedIndex = 0 };
    readonly TextBox min = new(), max = new(), length = new(), pattern = new(), allowedText = new();
    readonly DatePicker dateMin = new(), dateMax = new();
    readonly ObservableCollection<string> values = [];
    readonly ListBox list = new() { Height = 100 };
    readonly StackPanel numberPanel = new(), datePanel = new(), textPanel = new(), choicePanel = new();
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    FieldKind kind;
    // Raw UI state also preserves incomplete/invalid bounds and an allowed value not yet added.
    public string DraftState => JsonSerializer.Serialize(new {
        kind, Mode = mode.SelectedIndex, Min = min.Text, Max = max.Text,
        DateMin = dateMin.Text, DateMax = dateMax.Text, Length = length.Text, Pattern = pattern.Text,
        Values = values.ToArray(), PendingValue = allowedText.Text == list.SelectedItem?.ToString() ? "" : allowedText.Text
    });
    public FieldRuleEditor()
    {
        Children.Add(new TextBlock { Text = "입력 제한", FontWeight = FontWeights.SemiBold, FontSize = 16, Margin = new Thickness(0, 18, 0, 8) });
        Children.Add(mode); Add(numberPanel, "숫자 최소값 (빈칸: 제한 없음)", min); Add(numberPanel, "숫자 최대값", max);
        Add(datePanel, "날짜 최소값", dateMin); Add(datePanel, "날짜 최대값", dateMax);
        Add(textPanel, "문자 최대 길이 (빈칸: 제한 없음)", length); Add(textPanel, "문자 입력 형식 (정규식 · 전체 문자열 검사)", pattern);
        pattern.ToolTip = "예: [A-Z0-9-]+ 는 영문 대문자·숫자·하이픈만 허용합니다. 빈칸은 제한 없음입니다.";
        list.ItemsSource = values; list.SelectionChanged += (_, _) => { if (list.SelectedItem is string value) allowedText.Text = value; };
        Add(choicePanel, "허용값 (순서대로 표시)", list); choicePanel.Children.Add(allowedText);
        var actions = new WrapPanel();
        actions.Children.Add(Button("추가", () => Put(false))); actions.Children.Add(Button("수정", () => Put(true)));
        actions.Children.Add(Button("삭제", () => { if (list.SelectedIndex >= 0) values.RemoveAt(list.SelectedIndex); }));
        actions.Children.Add(Button("위로", () => Move(-1))); actions.Children.Add(Button("아래로", () => Move(1)));
        choicePanel.Children.Add(actions);
        Children.Add(numberPanel); Children.Add(datePanel); Children.Add(textPanel); Children.Add(choicePanel); Children.Add(status);
        mode.SelectionChanged += (_, _) => ShowPanels(); SetKind(FieldKind.Text);
    }
    static void Add(Panel panel, string caption, FrameworkElement control)
    { panel.Children.Add(new TextBlock { Text = caption, Margin = new Thickness(0, 8, 0, 4) }); panel.Children.Add(control); }
    Button Button(string title, Action action)
    {
        var button = new Button { Content = title, Margin = new Thickness(0, 6, 6, 0), Padding = new Thickness(10, 6, 10, 6) };
        button.Click += (_, _) => { try { action(); status.Text = ""; } catch (Exception error) { status.Text = error.Message; } }; return button;
    }
    public void SetKind(FieldKind fieldKind) { kind = fieldKind; ShowPanels(); }
    void ShowPanels()
    {
        numberPanel.Visibility = kind == FieldKind.Number ? Visibility.Visible : Visibility.Collapsed;
        datePanel.Visibility = kind == FieldKind.Date ? Visibility.Visible : Visibility.Collapsed;
        textPanel.Visibility = kind == FieldKind.Text ? Visibility.Visible : Visibility.Collapsed;
        choicePanel.Visibility = mode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    }
    public void LoadRule(FieldRule rule)
    {
        mode.SelectedIndex = (int)rule.InputMode;
        min.Text = rule.NumberMin?.ToString(CultureInfo.InvariantCulture) ?? ""; max.Text = rule.NumberMax?.ToString(CultureInfo.InvariantCulture) ?? "";
        dateMin.SelectedDate = ParseDate(rule.DateMin); dateMax.SelectedDate = ParseDate(rule.DateMax);
        length.Text = rule.TextMaxLength?.ToString(CultureInfo.InvariantCulture) ?? ""; pattern.Text = rule.TextPattern ?? "";
        values.Clear(); foreach (string value in rule.AllowedValues) values.Add(value); allowedText.Clear(); status.Text = "";
    }
    static DateTime? ParseDate(string? text) => text is null ? null : DateTime.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    static double? Number(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value)) throw new ArgumentException("숫자 제한에는 유한한 실수를 입력해 주세요.");
        return value;
    }
    public FieldRule BuildRule()
    {
        int? maxLength = null;
        if (kind == FieldKind.Text && !string.IsNullOrWhiteSpace(length.Text))
        { if (!int.TryParse(length.Text, out var result) || result < 0) throw new ArgumentException("문자 최대 길이는 0 이상의 정수여야 합니다."); maxLength = result; }
        return new((FieldInputMode)mode.SelectedIndex, kind == FieldKind.Number ? Number(min.Text) : null, kind == FieldKind.Number ? Number(max.Text) : null,
            kind == FieldKind.Date ? dateMin.SelectedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
            kind == FieldKind.Date ? dateMax.SelectedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
            maxLength, kind == FieldKind.Text && !string.IsNullOrEmpty(pattern.Text) ? pattern.Text : null, JsonSerializer.Serialize(values));
    }
    void Put(bool update)
    {
        if (update && list.SelectedIndex < 0) throw new ArgumentException("수정할 허용값을 선택해 주세요.");
        var field = new FieldDefinition(0, "허용값", kind, 0, true, true, "") { Rule = BuildRule() with { InputMode = FieldInputMode.Free, AllowedValuesJson = "[]" } };
        string value = FieldValidation.Normalize(field, allowedText.Text.Trim());
        int index = update ? list.SelectedIndex : -1;
        if (values.Where((_, i) => i != index).Any(item => item.Equals(value, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("이미 등록된 허용값입니다.");
        if (update) values[index] = value; else values.Add(value);
        list.SelectedIndex = update ? index : values.Count - 1;
    }
    void Move(int delta)
    { int index = list.SelectedIndex; if (index >= 0 && index + delta >= 0 && index + delta < values.Count) { values.Move(index, index + delta); list.SelectedIndex = index + delta; } }
}
