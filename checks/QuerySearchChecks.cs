using System.ComponentModel;
using System.Data;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using ClosedXML.Excel;
using Dynamo;

static class QuerySearchChecks
{
    static int count;
    static void Assert(bool value, string reason) { count++; if (!value) throw new Exception(reason); }
    static void Near(double? actual, double expected, string reason) => Assert(actual.HasValue && Math.Abs(actual.Value - expected) < 1e-8 * Math.Max(1, Math.Abs(expected)), reason);
    static void Fails(Action action, string reason) { try { action(); } catch (ArgumentException) { count++; return; } throw new Exception(reason); }
    static T Control<T>(DiaryQueryView view, string name) => (T)view.FindName(name);
    static void Invoke(object target, string method, params object[] args) => target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    static long[] Ids(DiaryQueryResult result) => result.Table.Rows.Cast<DataRow>().Select(r => (long)r["_id"]).ToArray();
    static string Snapshot(DatabaseManager db) => db.Execute(c =>
    {
        var result = new List<string>();
        foreach (string sql in new[] { "SELECT type,name,sql FROM sqlite_master ORDER BY type,name", "SELECT * FROM DiarySchemaState", "SELECT * FROM DiaryRecords ORDER BY Id", "SELECT * FROM FieldValues ORDER BY RecordId,FieldId", "SELECT * FROM RecordChangeHistory ORDER BY Id" })
        {
            using var cmd = c.CreateCommand(); cmd.CommandText = sql; using var r = cmd.ExecuteReader();
            while (r.Read()) result.Add(JsonSerializer.Serialize(Enumerable.Range(0, r.FieldCount).Select(r.GetValue).ToArray()));
        }
        return string.Join('\n', result);
    });
    public static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "DynamoQuerySearch-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var settings = new DatabaseSettings(Path.Combine(root, "settings.json")); var db = new DatabaseManager(settings);
            db.ChangeFolder(Path.Combine(root, "data"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
            var repo = new DiaryRepository(db); var writer = new DiaryViewModel(repo); writer.Reload();
            writer.SaveFields([new(-1,"일자",FieldKind.Date,0,true,false,""),new(-2,"제품명",FieldKind.Text,1,true,false,""),
                new(-3,"수치",FieldKind.Number,2,true,false,""),new(-4,"확인",FieldKind.Checkbox,3,true,false,""),new(-5,"다른 날짜",FieldKind.Date,4,true,false,"")]);
            var f = writer.Fields; long date = f[0].Id, text = f[1].Id, number = f[2].Id, flag = f[3].Id;
            double[] values = [2,4,4,4,5,5,7,9];
            for (int i = 0; i < 12; i++)
            {
                var row = writer.AddRow(); row[f[0].ColumnName] = i == 11 ? "2026-02-01" : $"2026-01-{i+1:00}";
                row[f[1].ColumnName] = i switch { 0 => "KF-21", 1 => "kf-21", 2 => "KFx", 3 => "가나다", 4 => "100%_literal", 5 => "' OR 1=1 --", _ => "다른 제품" };
                row[f[2].ColumnName] = i < 8 ? values[i].ToString(CultureInfo.InvariantCulture) : i == 11 ? "1000" : "";
                row[f[3].ColumnName] = i % 2 == 0; row[f[4].ColumnName] = "2026-03-01";
            }
            writer.Save();
            db.Execute(c => { using var cmd = c.CreateCommand(); cmd.CommandText = "DELETE FROM FieldValues WHERE RecordId=9 AND FieldId=$n; UPDATE FieldValues SET Value='not-a-number' WHERE RecordId=11 AND FieldId=$n"; cmd.Parameters.AddWithValue("$n", number); cmd.ExecuteNonQuery(); return 0; });
            string before = Snapshot(db);
            var options = new DiaryQueryOptions(date, new(2026,1,1),new(2026,1,31));
            var result = repo.Query(options, statisticsFieldId:number);
            Assert(result.Table.Rows.Count == 11 && Ids(result).First() == 1 && Ids(result).Last() == 11, "Inclusive dates and default date/ID order");
            var stats = result.Statistics!; Assert(stats.Count == 8, "NULL, empty and invalid numbers excluded");
            Near(stats.Min,2,"MIN"); Near(stats.Max,9,"MAX"); Near(stats.Average,5,"AVG"); Near(stats.SampleDeviation,Math.Sqrt(32.0/7),"Sample N-1 deviation");
            var one = repo.Query(options with { Start=new(2026,1,1),End=new(2026,1,1) }, statisticsFieldId:number).Statistics!;
            Assert(one.Count == 1 && one.SampleDeviation is null, "Single number has no sample deviation");
            var none = repo.Query(options with { Start=new(2026,1,9) }, statisticsFieldId:number).Statistics!;
            Assert(none == DiaryStatistics.Empty && none.Summary.Contains("—"), "No valid numbers renders dashes");
            DiaryQueryResult Filter(params DiaryFilter[] filters) => repo.Query(options with { Filters=filters });
            Assert(Ids(Filter(new DiaryFilter(text,DiaryFilterOperator.Contains,"kf"))).SequenceEqual(new long[]{1,2,3}), "Case-insensitive contains");
            Assert(Ids(Filter(new DiaryFilter(text,DiaryFilterOperator.Equal,"KF-21"))).SequenceEqual(new long[]{1,2}), "Case-insensitive exact");
            Assert(Filter(new DiaryFilter(text,DiaryFilterOperator.StartsWith,"KF-")).Table.Rows.Count == 2, "Starts with");
            Assert(Filter(new DiaryFilter(text,DiaryFilterOperator.Contains,"%_")).Table.Rows.Count == 1, "LIKE wildcard characters treated literally");
            Assert(Filter(new DiaryFilter(text,DiaryFilterOperator.Equal,"' OR 1=1 --")).Table.Rows.Count == 1, "Parameterized quote/injection search");
            Assert(Ids(Filter(new DiaryFilter(text,DiaryFilterOperator.Contains,"kf"), new(number,DiaryFilterOperator.AtLeast,"4"), new(flag,DiaryFilterOperator.True))).SequenceEqual(new long[]{3}), "Date AND primary search AND multiple column filters");
            Assert(Filter(new DiaryFilter(number,DiaryFilterOperator.Between,"4","5")).Table.Rows.Count == 5, "Numeric range");
            Assert(Filter(new DiaryFilter(date,DiaryFilterOperator.Between,"2026-01-02","2026-01-03")).Table.Rows.Count == 2, "Column date range includes both ends");
            Assert(Filter(new DiaryFilter(flag,DiaryFilterOperator.False)).Table.Rows.Count == 5, "False checkbox");
            Assert(Filter(new DiaryFilter(0,DiaryFilterOperator.AtMost,"2")).Table.Rows.Count == 2, "ID column filter");
            Fails(()=>Filter(new DiaryFilter(number,DiaryFilterOperator.Equal,"NaN")),"Invalid numeric search");
            Fails(()=>Filter(new DiaryFilter(date,DiaryFilterOperator.Equal,"2026-02-30")),"Invalid date search");
            Fails(()=>Filter(new DiaryFilter(number,DiaryFilterOperator.Between,"9","1")),"Reversed range");
            Fails(()=>Filter(new DiaryFilter(999999,DiaryFilterOperator.Equal,"x")),"Unknown definition rejected");
            Fails(()=>repo.Query(options with { SortFieldId=999999 }),"Unknown sort rejected");
            Fails(()=>repo.Query(options with { Start=new(2027,1,1) }),"Reversed date range");
            Fails(()=>repo.Query(options, statisticsFieldId:text),"Non-number statistics rejected");
            Assert(Ids(repo.Query(options with { SortFieldId=0,Descending=true })).SequenceEqual(Enumerable.Range(1,11).Reverse().Select(i=>(long)i)),"ID sorts as integer");
            Assert(Ids(repo.Query(options with { SortFieldId=number,Descending=true })).Take(8).SequenceEqual(new long[]{8,7,5,6,2,3,4,1}),"Numeric order and ascending ID ties");
            Assert(Ids(repo.Query(options with { SortFieldId=number })).TakeLast(3).SequenceEqual(new long[]{9,10,11}),"Invalid/empty/NULL sort last");
            Assert(Ids(repo.Query(options with { SortFieldId=date,Descending=true })).First()==11,"Date sort");
            Assert(Ids(repo.Query(options with { SortFieldId=text })).First()==6,"Text sort");
            Assert(repo.Query(options with { DateFieldId=f[4].Id,Start=new(2026,3,1),End=new(2026,3,1) }).Table.Rows.Count==12,"Multiple date fields use selected basis");
            using(var cancelled = new CancellationTokenSource()) { cancelled.Cancel(); try { repo.Query(options,cancelled.Token); throw new Exception("Cancellation ignored"); } catch(OperationCanceledException) { count++; } }
            Assert(Snapshot(db)==before,"Read-only search/sort/filter/stats change no schema, records or history");
            UiChecks(db,settings,options,f,root);
            LargeStats(db,repo,date,number);
            Console.WriteLine($"PASS: {count} advanced query checks (SQL AND filters, typed sorting, debounce/latest request, statistics, edit protection, layout and export).");
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(root,true); }
    }
    static void UiChecks(DatabaseManager db, DatabaseSettings settings, DiaryQueryOptions options, List<FieldDefinition> fields, string root)
    {
        var view = new DiaryQueryView(); var window = new Window { Content=view, Width=1200,Height=850 };
        view.AttachDatabase(db,settings);
        try
        {
            window.Show(); EntryUiWait.Wait(view.QueryTask); view.ExecuteQuery(options.DateFieldId,options.Start,options.End); window.UpdateLayout();
            var grid=Control<DataGrid>(view,"QueryGrid"); var start=Control<DatePicker>(view,"StartDate"); var end=Control<DatePicker>(view,"EndDate");
            int completed=view.CompletedQueries; view.RefreshWhenActivated(); EntryUiWait.Pump();
            Assert(view.CompletedQueries==completed,"First tab activation does not duplicate initial load");
            start.SelectedDate=new(2026,1,2); start.SelectedDate=new(2026,1,3); end.SelectedDate=new(2026,1,5);
            EntryUiWait.Wait(view.QueryTask);
            Assert(view.Model!.Count==3 && view.CompletedQueries==completed+1,$"Rapid date changes debounce to one query: count={view.Model.Count}, completed={view.CompletedQueries}, before={completed}, start={start.SelectedDate}, end={end.SelectedDate}, status={view.Model.Status}");
            var previous=view.Model.Result; start.SelectedDate=new(2027,1,1); EntryUiWait.Wait(view.QueryTask);
            Assert(ReferenceEquals(previous,view.Model.Result) && view.Model.Status.Contains("늦을"),"Invalid range retains results");
            start.SelectedDate=null; EntryUiWait.Wait(view.QueryTask);
            Assert(ReferenceEquals(previous,view.Model.Result),"Missing date retains results");
            start.SelectedDate=options.Start; end.SelectedDate=options.End; EntryUiWait.Wait(view.QueryTask);
            var search=Control<ComboBox>(view,"SearchField"); var value=Control<TextBox>(view,"SearchValue");
            search.SelectedItem=view.Model.SearchFields.Single(f=>f.Id==fields[1].Id); value.Text="KF"; EntryUiWait.Wait(view.QueryTask);
            Assert(view.Model.Count==3,"Primary field search automatically queries");
            view.SetColumnFilter(new DiaryFilter(fields[2].Id,DiaryFilterOperator.AtLeast,"4"));
            view.SetColumnFilter(new DiaryFilter(fields[3].Id,DiaryFilterOperator.True)); EntryUiWait.Wait(view.QueryTask);
            Assert(view.Model.Count==1 && (long)view.Model.Result!.Table.Rows[0]["_id"]==3,"Primary and multiple header filters combine");
            Near(view.Model.Statistics!.Average,4,"Filtered statistics");
            Invoke(view,"ClearColumnFilters",view,new RoutedEventArgs()); EntryUiWait.Wait(view.QueryTask);
            Assert(view.Model.Count==3 && value.Text=="KF" && start.SelectedDate==options.Start,"Clear column filters preserves search/date");
            Invoke(view,"ResetSearch",view,new RoutedEventArgs()); EntryUiWait.Wait(view.QueryTask);
            Assert(view.Model.Count==11 && start.SelectedDate==options.Start,"Search reset preserves dates");
            grid.Columns[2].Width=222; grid.Columns[2].DisplayIndex=1;
            var numericColumn=grid.Columns.Single(c=>c.SortMemberPath==fields[2].ColumnName);
            var summary=view.Model.Statistics;
            void Sort(DataGridColumn column) { Invoke(view,"GridSorting",grid,new DataGridSortingEventArgs(column)); EntryUiWait.Wait(view.QueryTask); }
            Sort(numericColumn);
            Assert(grid.Columns.Single(c=>c.SortMemberPath==fields[2].ColumnName).SortDirection==ListSortDirection.Ascending,"Sort ascending arrow");
            Assert(ReferenceEquals(summary,view.Model.Statistics),"Sort avoids statistics recalculation");
            Sort(grid.Columns.Single(c=>c.SortMemberPath==fields[2].ColumnName));
            Assert((long)view.Model.Result!.Table.Rows[0]["_id"]==8,"Second click numeric descending");
            Sort(grid.Columns.Single(c=>c.SortMemberPath==fields[2].ColumnName));
            Assert((long)view.Model.Result!.Table.Rows[0]["_id"]==1 && grid.Columns.All(c=>c.SortDirection is null),"Third click restores default order");
            Assert(grid.Columns.Single(c=>c.SortMemberPath==fields[1].ColumnName).Width.Value==222 && grid.Columns.Single(c=>c.SortMemberPath==fields[1].ColumnName).DisplayIndex==1,"Column width/order retained after reload");
            Sort(grid.Columns[0]); Sort(grid.Columns[0]);
            Assert((long)view.Model.Result!.Table.Rows[0]["_id"]==11 && grid.Columns[0].SortDirection==ListSortDirection.Descending,"ID header sorting safely uses integer IDs");
            var sameTable=view.Model.Result.Table; Control<ComboBox>(view,"StatisticsField").SelectedIndex=-1; EntryUiWait.Wait(view.QueryTask);
            Assert(ReferenceEquals(sameTable,view.Model.Result.Table),"Statistics selection does not reload DataGrid");
            Control<ComboBox>(view,"StatisticsField").SelectedIndex=0; EntryUiWait.Wait(view.QueryTask);
            Assert(ReferenceEquals(sameTable,view.Model.Result.Table) && view.Model.Statistics!.Count==8,"Statistics-only query includes all filtered rows");
            int old=view.CompletedQueries; value.Text="a"; value.Text="ab"; value.Text="abc"; // No selected search field: one debounced request.
            EntryUiWait.Wait(view.QueryTask); Assert(view.CompletedQueries==old+1,"Search typing debounce");
            search.SelectedItem=view.Model.SearchFields.Single(f=>f.Id==fields[1].Id); value.Text="KF";
            var stale=view.QueryTask; value.Text="가나다"; var latest=view.QueryTask;
            EntryUiWait.Wait(latest); EntryUiWait.Wait(stale);
            Assert(view.Model.Count==1 && (long)view.Model.Result!.Table.Rows[0]["_id"]==4,"Superseded request cannot replace latest result");
            settings.SetAllowQueryEditing(true); view.Model.Result!.Table.Rows[0][fields[1].ColumnName]="draft";
            view.PendingChangesPrompt=(_,_)=>PendingChangesChoice.Cancel; value.Text="KF";
            Assert(view.Model.IsDirty && value.Text=="가나다","Cancel search restores controls and protects edits");
            view.PendingChangesPrompt=(_,_)=>PendingChangesChoice.Discard; value.Text="KF"; EntryUiWait.Wait(view.QueryTask);
            Assert(!view.Model.IsDirty && view.Model.Count==3,"Discard search uses existing pending-change rule");
            view.Model.Result!.Table.Rows[0][fields[2].ColumnName]="3"; view.SaveConfirmation=_=>true;
            Assert(view.SaveWithConfirmation(),"Query edit saves through original transaction/history path"); EntryUiWait.Wait(view.QueryTask);
            Near(view.Model.Statistics!.Average,3,"Save refreshes filtered statistics");
            settings.SetAllowQueryEditing(false);
            Assert(grid.IsReadOnly,"OFF remains read-only with new features");
            grid.SelectedCells.Clear(); foreach(var row in grid.Items.OfType<DataRowView>()) foreach(var column in grid.Columns) grid.SelectedCells.Add(new DataGridCellInfo(row,column));
            Assert(DiaryClipboard.Read(view.CopySelectionText()).Count==3,"Multicell TSV copies final filtered rows");
            string excel=Path.Combine(root,"filtered.xlsx"); DiaryExcelExporter.Export(excel,grid.Items.OfType<DataRowView>().Select(r=>r.Row),view.VisibleColumns());
            using(var book=new XLWorkbook(excel)) { Assert(book.Worksheet(1).LastRowUsed()!.RowNumber()==4,"Export contains all matching rows, no statistics row"); Assert(book.Worksheet(1).Cell(2,1).GetDouble()==3,"Export preserves descending ID sort"); }
            window.UpdateLayout(); var expander=Find<Expander>(view).Single(); var point=expander.TranslatePoint(new Point(),view);
            grid.ScrollIntoView(grid.Items[grid.Items.Count-1]); window.UpdateLayout();
            Assert(expander.TranslatePoint(new Point(),view)==point && Grid.GetRow((UIElement)expander.Parent)==2,"Summary remains outside scrolling DataGrid");
            Assert(grid.EnableRowVirtualization && grid.EnableColumnVirtualization,"DataGrid virtualization retained");
            var historyBefore = db.Execute(c => { using var cmd=c.CreateCommand(); cmd.CommandText="SELECT count(*) FROM RecordChangeHistory"; return Convert.ToInt64(cmd.ExecuteScalar()); });
            db.Execute(c => { using var cmd=c.CreateCommand(); cmd.CommandText="UPDATE FieldValues SET Value='20' WHERE RecordId=1 AND FieldId=$n"; cmd.Parameters.AddWithValue("$n",fields[2].Id); cmd.ExecuteNonQuery(); return 0; });
            view.RefreshWhenActivated(); EntryUiWait.Wait(view.QueryTask);
            Near(view.Model.Statistics!.Average,9,"External edit detected on activation and statistics refreshed");
            Assert(db.Execute(c => { using var cmd=c.CreateCommand(); cmd.CommandText="SELECT count(*) FROM RecordChangeHistory"; return Convert.ToInt64(cmd.ExecuteScalar()); })==historyBefore,"External edit creates no history");
            view.TrySetEditingAllowed(true); view.Model.Result!.Table.Rows[0][fields[2].ColumnName]="6";
            view.PendingChangesPrompt=(_,_)=>PendingChangesChoice.Save;
            Sort(grid.Columns.Single(c=>c.SortMemberPath==fields[2].ColumnName));
            Near(view.Model.Statistics!.Average,10,"Save while changing only sort invalidates statistics cache");
            Assert(Ids(view.Model.Result!).SequenceEqual(new long[]{2,3,1}),"Numeric ascending places 20 after 4 and 6");
            view.TrySetEditingAllowed(false);
            if(DiaryChecks.PreviewDirectory is not null)
            {
                window.UpdateLayout(); window.Dispatcher.Invoke(()=>{},DispatcherPriority.Render);
                var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32); bitmap.Render(window);
                var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                using var stream=File.Create(Path.Combine(DiaryChecks.PreviewDirectory,"query-search.png")); encoder.Save(stream);
            }
        }
        finally { view.Model?.Discard(); view.Dispose(); window.Close(); }
    }
    static IEnumerable<T> Find<T>(DependencyObject root) where T:DependencyObject
    {
        if(root is T item)yield return item;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++) foreach(var child in Find<T>(VisualTreeHelper.GetChild(root,i)))yield return child;
    }
    static void LargeStats(DatabaseManager db,DiaryRepository repo,long date,long number)
    {
        db.Execute(c=>
        {
            using var tx=c.BeginTransaction();
            for(int i=1;i<=1200;i++)
            {
                using var cmd=c.CreateCommand(); cmd.Transaction=tx; cmd.CommandText="INSERT INTO DiaryRecords(CreatedUtc,ModifiedUtc) VALUES('test','test') RETURNING Id"; long id=(long)cmd.ExecuteScalar()!;
                cmd.CommandText="INSERT INTO FieldValues(RecordId,FieldId,Value) VALUES($r,$d,'2026-12-01'),($r,$n,$v)"; cmd.Parameters.AddWithValue("$r",id); cmd.Parameters.AddWithValue("$d",date); cmd.Parameters.AddWithValue("$n",number); cmd.Parameters.AddWithValue("$v",i.ToString(CultureInfo.InvariantCulture)); cmd.ExecuteNonQuery();
            }
            tx.Commit();return 0;
        });
        var result=repo.Query(new(date,new(2026,12,1),new(2026,12,31)),statisticsFieldId:number,statisticsOnly:true);
        Assert(result.Table.Rows.Count==0 && result.Statistics!.Count==1200,"Statistics-only scans all 1200 matches without loading rows");
        Near(result.Statistics!.Average,600.5,"Large full-set AVG"); Near(result.Statistics.SampleDeviation,Math.Sqrt(1200.0*1201/12),"Stable full-set sample deviation");
    }
}
