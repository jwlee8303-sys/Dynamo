using System.Data;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace Dynamo;

public static class FieldEditors
{
    // String headers become AccessText in WPF and consume underscores. Names are literal text.
    public static TextBlock HeaderLabel(string displayName) => new() { Text = displayName, VerticalAlignment = VerticalAlignment.Center };
    static Binding BindingFor(FieldDefinition field, IValueConverter? converter = null)
    {
        var binding = new Binding("[" + field.ColumnName + "]") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus,
            ValidatesOnExceptions = true, NotifyOnValidationError = true, Converter = converter };
        binding.ValidationRules.Add(new CellRule(field)); return binding;
    }
    public static DataGridColumn CreateColumn(FieldDefinition field)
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
        column.Header = HeaderLabel(field.Name);
        var style = new Style(typeof(DataGridCell), (Style)Application.Current.FindResource(typeof(DataGridCell)));
        AddErrorPresentation(style, field); column.CellStyle = style; return column;
    }
    static MultiBinding ErrorBinding(FieldDefinition field, bool text)
    {
        var binding = new MultiBinding { Converter = new ErrorConverter(field, text) };
        binding.Bindings.Add(new Binding()); binding.Bindings.Add(new Binding("[" + field.ColumnName + "]")); return binding;
    }
    public static void AddErrorPresentation(Style style, FieldDefinition field)
    {
        style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, ErrorBinding(field, true)));
        var trigger = new DataTrigger { Binding = ErrorBinding(field, false), Value = true };
        trigger.Setters.Add(new Setter(Control.BackgroundProperty, UiTheme.Brush("DangerSurfaceBrush")));
        trigger.Setters.Add(new Setter(Control.BorderBrushProperty, UiTheme.Brush("ErrorBrush")));
        style.Triggers.Add(trigger);
    }
    sealed class ErrorConverter(FieldDefinition field, bool text) : IMultiValueConverter
    {
        public object? Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            var error = values[0] is DataRowView row ? FieldValidation.Error(field, row[field.ColumnName]) : null;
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
