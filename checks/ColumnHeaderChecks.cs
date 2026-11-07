using System.Data;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using ClosedXML.Excel;
using Dynamo;

static class ColumnHeaderChecks
{
    static int count;
    static void Assert(bool condition, string reason) { count++; if (!condition) throw new Exception(reason); }
    static IEnumerable<T> Children<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T found) yield return found;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in Children<T>(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }
    static void Layout(Window window) { EntryUiWait.Pump(); window.UpdateLayout(); window.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle); window.UpdateLayout(); }
    static void Preview(Window window, string filename)
    {
        if (DiaryChecks.PreviewDirectory is null) return;
        var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);bitmap.Render(window);
        var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream=File.Create(Path.Combine(DiaryChecks.PreviewDirectory,filename));encoder.Save(stream);
    }
    static string[] RenderedNames(DataGrid grid, DataGridColumn column)
    {
        var header = Children<DataGridColumnHeader>(grid).Single(h => ReferenceEquals(h.Column,column));
        return Children<TextBlock>(header).Select(t => new TextRange(t.ContentStart,t.ContentEnd).Text).ToArray();
    }
    static DataGridColumn Column(DataGrid grid, FieldDefinition field) => grid.Columns.Single(c => c.SortMemberPath == field.ColumnName);
    static void CheckNames(DataGrid grid, IEnumerable<FieldDefinition> fields)
    {
        foreach (var field in fields)
        {
            string[] names = RenderedNames(grid,Column(grid,field));
            Assert(names.Contains(field.Name), $"Literal rendered name expected '{field.Name}', got [{string.Join(" | ",names)}]");
            Assert(!Children<AccessText>(Children<DataGridColumnHeader>(grid).Single(h=>ReferenceEquals(h.Column,Column(grid,field)))).Any(a=>a.Text.Contains(field.Name)), "User display name must not become access-key markup");
        }
    }
    static string Dump(DatabaseManager db) => db.Execute(c =>
    {
        var rows = new List<string>();
        foreach(string table in new[]{"DiaryRecords","FieldValues","RecordChangeHistory"})
        {
            using var cmd=c.CreateCommand(); cmd.CommandText="SELECT * FROM "+table+(table=="FieldValues"?" ORDER BY RecordId,FieldId":" ORDER BY Id");
            using var reader=cmd.ExecuteReader(); while(reader.Read()) rows.Add(table+JsonSerializer.Serialize(Enumerable.Range(0,reader.FieldCount).Select(reader.GetValue).ToArray()));
        }
        return string.Join('\n',rows);
    });
    public static void Run()
    {
        string root=Path.Combine(Path.GetTempPath(),"DynamoColumnHeaders-"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var settings=new DatabaseSettings(Path.Combine(root,"settings.json")); var db=new DatabaseManager(settings);
        using var entry=new DiaryView(); using var query=new DiaryQueryView();
        var tabs=new TabControl(); tabs.Items.Add(new TabItem{Header="작성",Content=entry}); tabs.Items.Add(new TabItem{Header="조회",Content=query});
        var window=new Window{Content=tabs,Width=1450,Height=850,ShowInTaskbar=false};
        try
        {
            db.ChangeFolder(Path.Combine(root,"data"),DatabaseChangeMode.CreateEmpty,_=>true,_=>true);
            var repo=new DiaryRepository(db); var writer=new DiaryViewModel(repo); writer.Reload();
            writer.SaveFields([new(-1,"시험_일자",FieldKind.Date,0,true,true,"2026-01-01"),new(-2,"PID_Set(P)",FieldKind.Number,1,true,true,"0"),
                new(-3,"PIDSet(P)",FieldKind.Number,2,true,false,"0"),new(-4,"__기종_이름_",FieldKind.Text,3,true,false,""),new(-5,"조건__문자",FieldKind.Text,4,true,false,"")]);
            writer.Paste("2026-01-01\t1\t100\tKF_21\t조건_A\r\n2026-01-02\t2\t200\tKF_21\t조건_B",[],0,true); writer.Save(); var fields=writer.Fields;
            string dataBefore=Dump(db);
            entry.AttachDatabase(db);query.AttachDatabase(db,settings);window.Show();EntryUiWait.Wait(entry.LoadingTask);EntryUiWait.Wait(query.QueryTask);Layout(window);
            var entryGrid=(DataGrid)entry.FindName("DiaryGrid");var queryGrid=(DataGrid)query.FindName("QueryGrid");
            CheckNames(entryGrid,fields);
            Preview(window,"headers-entry.png");
            tabs.SelectedIndex=1;query.ExecuteQuery(fields[0].Id,new(2026,1,1),new(2026,1,31));Layout(window);CheckNames(queryGrid,fields);
            Preview(window,"headers-query.png");
            Assert(Dump(db)==dataBefore,"Header rendering does not change data or history");
            var filterButton=Children<Button>(Children<DataGridColumnHeader>(queryGrid).Single(h=>ReferenceEquals(h.Column,Column(queryGrid,fields[1])))).Single();
            Assert((string)filterButton.ToolTip=="PID_Set(P) 컬럼 필터","Filter button uses literal display name");
            filterButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Layout(window);
            var menus=PresentationSource.CurrentSources.Cast<PresentationSource>().Where(s=>s.RootVisual is not null).SelectMany(s=>Children<ContextMenu>(s.RootVisual)).ToList();
            Assert(menus.SelectMany(m=>Children<TextBlock>(m)).Any(t=>t.Text=="PID_Set(P) · 컬럼 필터"),"Filter menu title matches literal header name");
            foreach(var menu in menus)menu.IsOpen=false;
            foreach(var field in fields)
            {
                var column=Column(queryGrid,field);
                if(column is DataGridBoundColumn bound)Assert(((System.Windows.Data.Binding)bound.Binding).Path.Path=="["+field.ColumnName+"]","Binding uses ID-based key, never name");
            }
            typeof(DiaryQueryView).GetMethod("GridSorting",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(query,[queryGrid,new DataGridSortingEventArgs(Column(queryGrid,fields[1]))]);EntryUiWait.Wait(query.QueryTask);Layout(window);
            CheckNames(queryGrid,fields);
            Assert((long)query.Model!.Result!.Table.Rows[0]["_id"]==1,"Underscore field sorting uses correct identity");
            query.SetColumnFilter(new(fields[1].Id,DiaryFilterOperator.Equal,"2"));EntryUiWait.Wait(query.QueryTask);
            Assert(query.Model.Count==1&&(long)query.Model.Result!.Table.Rows[0]["_id"]==2,"Underscore filter targets correct field ID");
            query.RemoveColumnFilter(fields[1].Id);EntryUiWait.Wait(query.QueryTask);
            // Existing DB forbids duplicate names. Simulate a display-name collision in the UI snapshot only.
            var result=query.Model.Result!;int first=result.Fields.FindIndex(f=>f.Id==fields[1].Id), second=result.Fields.FindIndex(f=>f.Id==fields[2].Id);
            result.Fields[first]=result.Fields[first] with{Name="동일_표시"};result.Fields[second]=result.Fields[second] with{Name="동일_표시"};
            query.BuildColumns();Layout(window);
            var a=Column(queryGrid,fields[1]);var b=Column(queryGrid,fields[2]);
            Assert(!ReferenceEquals(a,b)&&a.SortMemberPath!=b.SortMemberPath,"Same display name keeps separate ID-bound columns");
            var map=(Dictionary<DataGridColumn,FieldDefinition?>)typeof(DiaryQueryView).GetField("columnFields",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(query)!;
            Assert(map[a]!.Id==fields[1].Id&&map[b]!.Id==fields[2].Id,"Query/filter mapping uses field identity despite duplicate labels");
            query.SetColumnFilter(new(fields[2].Id,DiaryFilterOperator.Equal,"100"));EntryUiWait.Wait(query.QueryTask);
            Assert(query.Model.Count==1&&(long)query.Model.Result!.Table.Rows[0]["_id"]==1,"Duplicate label cannot redirect filter");
            query.RemoveColumnFilter(fields[2].Id);EntryUiWait.Wait(query.QueryTask);
            query.TrySetEditingAllowed(true);query.Model.Result!.Table.Rows[0][fields[1].ColumnName]="3.5";query.SaveConfirmation=_=>true;
            Assert(query.SaveWithConfirmation(),"Underscore field edit saves");EntryUiWait.Wait(query.QueryTask);
            var saved=repo.Query(fields[0].Id,new(2026,1,1),new(2026,1,31));
            var savedRow=saved.Table.Rows.Cast<DataRow>().Single(r=>(long)r["_id"]==1);
            Assert(savedRow[fields[1].ColumnName].ToString()=="3.5"&&savedRow[fields[2].ColumnName].ToString()=="100","Editing similar names modifies only the intended ID");
            queryGrid.SelectedCells.Clear();foreach(var row in queryGrid.Items.OfType<DataRowView>())foreach(var column in queryGrid.Columns)queryGrid.SelectedCells.Add(new DataGridCellInfo(row,column));
            var copied=DiaryClipboard.Read(query.CopySelectionText());Assert(copied.Count==2&&copied.Any(r=>r.Contains("3.5")&&r.Contains("100")),"Query copy retains ID-mapped values");
            string file=Path.Combine(root,"headers.xlsx");DiaryExcelExporter.Export(file,queryGrid.Items.OfType<DataRowView>().Select(r=>r.Row),query.VisibleColumns());
            using(var book=new XLWorkbook(file))Assert(book.Worksheet(1).Cell(1,3).GetString()=="PID_Set(P)"&&book.Worksheet(1).Cell(1,4).GetString()=="PIDSet(P)","Export preserves distinct exact display names");
            writer.Reload();string beforeRename=Dump(db);writer.SaveFields(writer.Fields.Select(f=>f.Id==fields[1].Id?f with{Name="PID__Set_P_"}:f).ToList());
            Assert(Dump(db)==beforeRename,"Rename preserves field values, records and history");
            writer.Reload();writer.SaveFields(writer.Fields.Append(new FieldDefinition(-1,"새_항목(μ)",FieldKind.Text,5,true,false,"x_y")).ToList());
            EntryUiWait.Wait(entry.RefreshAsync());query.RefreshDatabase();EntryUiWait.Wait(query.QueryTask);query.ExecuteQuery(fields[0].Id,new(2026,1,1),new(2026,1,31));Layout(window);
            var current=repo.LoadDefinitions();CheckNames(queryGrid,current);tabs.SelectedIndex=0;Layout(window);CheckNames(entryGrid,current);
            Assert(current.Single(f=>f.Id==fields[1].Id).Name=="PID__Set_P_","Rename retains original field ID");
            string entryCopy=entry.Model!.CopyRows(entry.Model.Table.Rows.Cast<DataRow>());Assert(DiaryClipboard.Read(entryCopy).Any(r=>r.Contains("3.5")&&r.Contains("100")),"Authoring copy remains mapped after rename/add/requery");
            Console.WriteLine($"PASS: {count} column-header checks (rendered underscores, filter title, ID mapping, duplicate labels, sort/edit/save, XLSX/TSV, rename and dynamic fields).");
        }
        finally{entry.Dispose();query.Model?.Discard();query.Dispose();window.Close();Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();Directory.Delete(root,true);}
    }
}
