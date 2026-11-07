using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Dynamo;

// DataGrid에서 Shift+마우스 휠로 가로 스크롤한다. 열이 화면보다 넓어 가로 스크롤이 필요할 때만 동작한다.
public static class GridHorizontalScroll
{
    public static void Enable(DataGrid grid) => grid.PreviewMouseWheel += (_, e) =>
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) || Find(grid) is not { ScrollableWidth: > 0 } viewer) return;
        viewer.ScrollToHorizontalOffset(viewer.HorizontalOffset - e.Delta);
        e.Handled = true;
    };

    static ScrollViewer? Find(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer viewer) return viewer;
            if (Find(child) is { } found) return found;
        }
        return null;
    }
}
