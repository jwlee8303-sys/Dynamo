using System.Windows.Controls;
using System.Windows.Threading;

namespace Dynamo;

// Used only by the diary grids. No LayoutUpdated loop or off-screen cell realization.
internal sealed class DataGridAutoFit
{
    readonly DataGrid grid;
    readonly Func<bool> ready;
    DispatcherOperation? operation;
    bool requested;

    public DataGridAutoFit(DataGrid grid, Func<bool> ready)
    {
        this.grid = grid; this.ready = ready;
        grid.Loaded += (_, _) => Resume();
        grid.IsVisibleChanged += (_, _) => Resume();
    }
    public void Request() { requested = true; Resume(); }
    public void Cancel() { requested = false; operation?.Abort(); operation = null; }
    public void Resume()
    {
        if (!requested || !grid.IsLoaded || !grid.IsVisible || !ready()) return;
        operation?.Abort();
        // DataBind, Render and Loaded run before ContextIdle. Coalesce multiple column rebuilds.
        operation = grid.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            operation = null;
            if (!requested || !grid.IsLoaded || !grid.IsVisible || !ready()) return;
            requested = false;
            grid.UpdateLayout();
            // This is exactly WPF DataGridColumnHeader.OnGripperDoubleClicked's width reset.
            foreach (var column in grid.Columns) column.Width = DataGridLength.Auto;
        }));
    }
}
