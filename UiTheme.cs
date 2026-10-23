using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Dynamo;

// Presentation-only helpers for controls whose columns are created at runtime.
public static class UiTheme
{
    public static SolidColorBrush Brush(string key) => (SolidColorBrush)Application.Current.FindResource(key);
    public static Style Style(string key) => (Style)Application.Current.FindResource(key);
    public static void StyleColumn(DataGridBoundColumn column, FieldKind kind)
    {
        if (column is DataGridTextColumn text)
        {
            text.ElementStyle = Style(kind == FieldKind.Number ? "GridNumberStyle" : "GridTextStyle");
            text.EditingElementStyle = Style(kind == FieldKind.Number ? "GridNumberEditorStyle" : "GridEditorStyle");
        }
        if (column is DataGridCheckBoxColumn checkbox)
        {
            checkbox.ElementStyle = Style("GridCheckBoxStyle");
            checkbox.EditingElementStyle = Style("GridCheckBoxEditorStyle");
        }
    }
}
