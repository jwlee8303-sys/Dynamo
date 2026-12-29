using System.Data;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace Dynamo;

public static class FieldEditors
{
    static Binding BindingFor(FieldDefinition field, IValueConverter? converter = null)
    {
        var binding = new Binding("[" + field.ColumnName + "]") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus,
            ValidatesOnExceptions = true, NotifyOnValidationError = true, Converter = converter };
        binding.ValidationRules.Add(new CellRule(field)); return binding;
    }
    public static DataGridColumn CreateColumn(FieldDefinition field, IReadOnlyList<FieldDefinition>? activeDateFields = null)
    {
        DataGridColumn column;
        if (field.Rule.InputMode == FieldInputMode.Choice || field.Kind == FieldKind.Date)
        {
            var display = new FrameworkElementFactory(typeof(TextBlock));
            display.SetValue(FrameworkElement.StyleProperty, UiTheme.Style(field.Kind == FieldKind.Number ? "GridNumberStyle" : "GridTextStyle"));
            display.SetBinding(TextBlock.TextProperty, new Binding("[" + field.ColumnName + "]"));
            FrameworkElementFactory editor;
            if (field.Rule.InputMode == FieldInputMode.Choice)
            {
                editor = new(typeof(ComboBox)); editor.SetValue(ComboBox.IsEditableProperty, false);
                editor.SetValue(ItemsControl.ItemsSourceProperty, field.Rule.AllowedValues);
                editor.SetBinding(ComboBox.SelectedItemProperty, BindingFor(field, new ChoiceConverter(field)));
            }
            else
            {
                editor = new(typeof(DatePicker));
                editor.SetBinding(DatePicker.SelectedDateProperty, BindingFor(field, new DateConverter(field)));
            }
            editor.SetValue(FrameworkElement.MinHeightProperty, 0d);
            column = new DataGridTemplateColumn { CellTemplate = new DataTemplate { VisualTree = display }, CellEditingTemplate = new DataTemplate { VisualTree = editor } };
        }
        else
        {
            DataGridBoundColumn bound = field.Kind == FieldKind.Checkbox
                ? new DataGridCheckBoxColumn { Binding = BindingFor(field), IsThreeState = true }
                : new DataGridTextColumn { Binding = BindingFor(field) };
            UiTheme.StyleColumn(bound, field.Kind); column = bound;
        }
        column.SortMemberPath = field.ColumnName;
        // 문자열 머리글은 밑줄이 접근키로 바뀌고, 화면 요소 머리글은 열 가상화 중 사라질 수 있으므로 데이터+템플릿을 쓴다.
        bool requiredHeader = field.IsRequired || (field.Kind == FieldKind.Date && activeDateFields?.Count == 1);
        column.Header = new FieldHeader(field.Name, requiredHeader);
        column.HeaderTemplate = (DataTemplate)Application.Current.FindResource("FieldHeaderTemplate");
        var style = new Style(typeof(DataGridCell), (Style)Application.Current.FindResource(typeof(DataGridCell)));
        AddErrorPresentation(style, field, activeDateFields); column.CellStyle = style; return column;
    }
    static MultiBinding ErrorBinding(FieldDefinition field, bool text, IReadOnlyList<FieldDefinition>? activeDateFields)
    {
        var binding = new MultiBinding { Converter = new ErrorConverter(field, text, activeDateFields) };
        binding.Bindings.Add(new Binding()); binding.Bindings.Add(new Binding("[" + field.ColumnName + "]"));
        if (field.Kind == FieldKind.Date && activeDateFields is not null)
            foreach (var other in activeDateFields)
                if (other.Id != field.Id) binding.Bindings.Add(new Binding("[" + other.ColumnName + "]"));
        return binding;
    }
    public static void AddErrorPresentation(Style style, FieldDefinition field, IReadOnlyList<FieldDefinition>? activeDateFields = null)
    {
        style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, ErrorBinding(field, true, activeDateFields)));
        var trigger = new DataTrigger { Binding = ErrorBinding(field, false, activeDateFields), Value = true };
        trigger.Setters.Add(new Setter(Control.BackgroundProperty, UiTheme.Brush("DangerSurfaceBrush")));
        trigger.Setters.Add(new Setter(Control.BorderBrushProperty, UiTheme.Brush("ErrorBrush")));
        style.Triggers.Add(trigger);
    }
    sealed class ErrorConverter(FieldDefinition field, bool text, IReadOnlyList<FieldDefinition>? activeDateFields) : IMultiValueConverter
    {
        public object? Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            string? error = null;
            if (values[0] is DataRowView row)
            {
                error = FieldValidation.Error(field, row[field.ColumnName]);
                if (error is null && field.Kind == FieldKind.Date && activeDateFields is { Count: > 0 })
                {
                    bool hasValidDate = activeDateFields.Any(df =>
                        row.Row.Table.Columns.Contains(df.ColumnName) &&
                        DateTime.TryParseExact(DiaryValue.Format(row[df.ColumnName]), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
                    if (!hasValidDate)
                        error = activeDateFields.Count == 1
                            ? $"{field.Name}: 날짜 정보가 입력되지 않아 저장할 수 없습니다. 날짜를 입력해 주세요."
                            : $"{field.Name}: 날짜 정보가 입력되지 않아 저장할 수 없습니다. 날짜 항목 중 하나 이상에 날짜를 입력해 주세요.";
                }
            }
            return text ? error : error is not null;
        }
        public object[] ConvertBack(object value, Type[] types, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
    sealed class CellRule(FieldDefinition field) : ValidationRule
    {
        public override ValidationResult Validate(object value, CultureInfo cultureInfo)
        {
            try { FieldValidation.Normalize(field, value is DateTime date ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : value, false); return ValidationResult.ValidResult; }
            catch (ArgumentException error) { return new(false, error.Message); }
        }
    }
    sealed class ChoiceConverter(FieldDefinition field) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        { try { return DiaryValue.ParseType(field, value, false); } catch { return DiaryValue.Format(value); } }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => DiaryRepository.CellValue(field, FieldValidation.Normalize(field, value, false));
    }
    sealed class DateConverter(FieldDefinition field) : IValueConverter
    {
        public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) => DateTime.TryParseExact(DiaryValue.Format(value), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => FieldValidation.Normalize(field, value is DateTime date ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "", false);
    }
}
