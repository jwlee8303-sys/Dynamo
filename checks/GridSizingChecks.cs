using System.ComponentModel;
using System.Data;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Dynamo;

static class GridSizingChecks
{
    static int count;
    static void Assert(bool value, string reason) { count++; if (!value) throw new Exception(reason); }
    static void Layout(Window window)
    {
        EntryUiWait.Pump(); window.UpdateLayout();
        window.Dispatcher.Invoke(() => {}, DispatcherPriority.ApplicationIdle); window.UpdateLayout();
    }
    static IEnumerable<T> Children<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T found) yield return found;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in Children<T>(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }
    static void NativeComparison(DataGrid grid, Window window)
    {
        Layout(window);
        Assert(grid.Columns.All(c => c.Width.IsAuto), "All column widths use WPF Auto");
        var expected = grid.Columns.Select(c => c.ActualWidth).ToArray();
        foreach (var column in grid.Columns) column.Width = 350;
        Layout(window);
        // WPF OnGripperDoubleClicked performs this exact reset; no mouse events are synthesized.
        foreach (var column in grid.Columns) column.Width = DataGridLength.Auto;
        Layout(window);
        Assert(grid.Columns.Select((c, i) => Math.Abs(c.ActualWidth - expected[i]) < 1).All(same => same), "Auto-fit equals native double-click width reset");
        Assert(grid.CanUserResizeColumns && grid.Columns.All(c => c.CanUserResize), "Manual resizing remains enabled");
    }
    public static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "DynamoGridSizing-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var settings = new DatabaseSettings(Path.Combine(root, "settings.json")); var db = new DatabaseManager(settings);
        using var entry = new DiaryView(); using var query = new DiaryQueryView();
        var tabs = new TabControl(); tabs.Items.Add(new TabItem { Header = "작성", Content = entry }); tabs.Items.Add(new TabItem { Header = "조회", Content = query });
        var window = new Window { Content = tabs, Width = 1100, Height = 850, ShowInTaskbar = false };
        try
        {
            db.ChangeFolder(Path.Combine(root,"data"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
            var writer = new DiaryViewModel(new DiaryRepository(db)); writer.Reload();
            writer.SaveFields([new(-1,"일자",FieldKind.Date,0,true,false,""),new(-2,"기종",FieldKind.Text,1,true,false,""),new(-3,"실수",FieldKind.Number,2,true,false,"")]);
            var fields = writer.Fields;
            for (int i=0;i<80;i++) { var row=writer.AddRow(); row[fields[0].ColumnName]="2026-01-01"; row[fields[1].ColumnName]="KF-21 시험 기록"; row[fields[2].ColumnName]="1234.56789"; }
            writer.Save();
            entry.AttachDatabase(db); query.AttachDatabase(db,settings); window.Show();
            EntryUiWait.Wait(entry.LoadingTask); EntryUiWait.Wait(query.QueryTask); Layout(window);
            var entryGrid=(DataGrid)entry.FindName("DiaryGrid"); var queryGrid=(DataGrid)query.FindName("QueryGrid");
            NativeComparison(entryGrid,window);
            Assert(entryGrid.Columns[0].ActualWidth < 65 && entryGrid.Columns[2].ActualWidth < 150,"Authoring removes fixed ID/text width padding");
            entryGrid.Columns[2].Width=321; entryGrid.SelectedCells.Add(new DataGridCellInfo(entryGrid.Items[0],entryGrid.Columns[2])); Layout(window);
            Assert(entryGrid.Columns[2].Width.IsAbsolute && entryGrid.Columns[2].ActualWidth==321,"Row/cell selection preserves manual authoring width");
            entryGrid.Items.SortDescriptions.Add(new SortDescription("_id",ListSortDirection.Descending)); Layout(window);
            Assert(entryGrid.Columns[2].Width.IsAbsolute && entryGrid.Columns[2].ActualWidth==321,"Authoring sort preserves manual width");
            EntryUiWait.Wait(entry.RefreshAsync()); Layout(window); Assert(entryGrid.Columns.All(c=>c.Width.IsAuto),"Authoring requery resets all widths");

            query.ExecuteQuery(fields[0].Id,new(2026,1,1),new(2026,1,31));
            queryGrid.Columns[2].Width=333; query.BuildColumns(); // Pending while the tab is hidden.
            Assert(queryGrid.ItemContainerGenerator.ContainerFromIndex(0) is null,"Hidden grid does not force row realization for sizing");
            tabs.SelectedIndex=1; Layout(window); NativeComparison(queryGrid,window);
            Assert(queryGrid.Items.Count==80 && Children<DataGridRow>(queryGrid).Count()<80,"Query auto-fit retains row virtualization");
            Assert(queryGrid.EnableRowVirtualization && queryGrid.EnableColumnVirtualization,"Both virtualization settings retained");
            queryGrid.Columns[2].Width=345; queryGrid.SelectedCells.Add(new DataGridCellInfo(queryGrid.Items[0],queryGrid.Columns[2])); Layout(window);
            Assert(queryGrid.Columns[2].ActualWidth==345,"Query selection preserves manual width");
            typeof(DiaryQueryView).GetMethod("GridSorting",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(query,[queryGrid,new DataGridSortingEventArgs(queryGrid.Columns[0])]);
            EntryUiWait.Wait(query.QueryTask); Layout(window);
            Assert(queryGrid.Columns[2].Width.IsAbsolute && queryGrid.Columns[2].ActualWidth==345,"SQL sort preserves manual query width");
            query.ExecuteQuery(fields[0].Id,new(2026,1,1),new(2026,1,31)); Layout(window);
            Assert(queryGrid.Columns.All(c=>c.Width.IsAuto) && queryGrid.Columns[2].ActualWidth<345,"Query requery restores compact widths");
            NativeComparison(queryGrid,window);
            writer.Reload(); writer.SaveFields(writer.Fields.Append(new FieldDefinition(-1,"동적 추가 항목",FieldKind.Text,3,true,false,"새 값")).ToList());
            EntryUiWait.Wait(entry.RefreshAsync()); query.RefreshDatabase(); EntryUiWait.Wait(query.QueryTask);
            query.ExecuteQuery(fields[0].Id,new(2026,1,1),new(2026,1,31)); Layout(window);
            Assert(queryGrid.Columns.Count==5 && queryGrid.Columns.All(c=>c.Width.IsAuto),"Dynamic query columns auto-fit");
            tabs.SelectedIndex=0; Layout(window);
            Assert(entryGrid.Columns.Count==5 && entryGrid.Columns.All(c=>c.Width.IsAuto),"Dynamic authoring columns auto-fit on activation");
            db.Execute(c=> { using var cmd=c.CreateCommand();cmd.CommandText="UPDATE FieldValues SET Value=$v WHERE FieldId=$f AND RecordId IN(1,80)";cmd.Parameters.AddWithValue("$v",new string('W',240));cmd.Parameters.AddWithValue("$f",fields[1].Id);cmd.ExecuteNonQuery();return 0; });
            EntryUiWait.Wait(entry.RefreshAsync()); Layout(window);
            Assert(entryGrid.Columns[2].ActualWidth>entryGrid.ActualWidth && Children<ScrollViewer>(entryGrid).First().ScrollableWidth>0,"Wide auto-fit authoring column permits horizontal scrolling");
            tabs.SelectedIndex=1; query.ExecuteQuery(fields[0].Id,new(2026,1,1),new(2026,1,31)); Layout(window);
            Assert(queryGrid.Columns[2].ActualWidth>queryGrid.ActualWidth && Children<ScrollViewer>(queryGrid).First().ScrollableWidth>0,"Wide auto-fit query column permits horizontal scrolling");
            Console.WriteLine($"PASS: {count} grid sizing checks (native Auto comparison, deferred/hidden layout, date/number/text, manual widths, sorting, dynamic columns and virtualization).");
        }
        finally { query.Model?.Discard(); entry.Dispose(); query.Dispose(); window.Close(); Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(root,true); }
    }
}
