using System.Data;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Dynamo;

static class QueryChecks
{
    static int count;
    static void Assert(bool value, string message) { count++; if (!value) throw new Exception(message); }
    static void Fails(Action action, string message) { try { action(); } catch { count++; return; } throw new Exception(message); }
    static object? Sql(DatabaseManager db, string text) => db.Execute(c => { using var cmd = c.CreateCommand(); cmd.CommandText = text; return cmd.ExecuteScalar(); });
    public static void CheckRestart(string settingsPath, string dbPath)
    {
        var settings = new DatabaseSettings(settingsPath);
        Assert(settings.AllowQueryEditing, "Restart edit setting");
        Assert(settings.HiddenQueryFields(dbPath).Contains(3), "Restart column setting");
        var db = new DatabaseManager(settings); Assert(db.Initialize(_ => false, _ => false), "Restart DB");
        Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM RecordChangeHistory")) > 0, "Restart history persistence");
        Console.WriteLine("PASS: query settings, hidden columns and edit history restored in a separate process.");
    }
    public static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "DynamoQueryChecks-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var settings = new DatabaseSettings(Path.Combine(root, "settings.json"));
            var db = new DatabaseManager(settings); db.ChangeFolder(Path.Combine(root, "data"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
            var path = db.CurrentPath!;
            var json = JsonNode.Parse(File.ReadAllText(settings.FilePath))!; json["KeepUnknownSetting"] = "preserved"; File.WriteAllText(settings.FilePath, json.ToJsonString());
            Assert(!settings.AllowQueryEditing, "Editing defaults OFF for old JSON");
            var repo = new DiaryRepository(db); var writer = new DiaryViewModel(repo); writer.Reload();
            writer.SaveFields([
                new(-1, "시험일", FieldKind.Date, 0, true, true, "2026-10-22"),
                new(-2, "검토일", FieldKind.Date, 1, true, false, ""),
                new(-3, "시험명", FieldKind.Text, 2, true, true, "시험"),
                new(-4, "측정값", FieldKind.Number, 3, true, false, "1.5"),
                new(-5, "합격", FieldKind.Checkbox, 4, true, false, "false")]);
            writer.Paste("2026-10-31\t2026-10-22\t끝일\t10.5\ttrue\r\n2026-10-22\t2026-10-01\t동일일 A\t2.25\tfalse\r\n2026-10-01\t2026-11-01\t시작일\t3.5\ttrue\r\n2026-10-22\t2026-10-31\t동일일 B\t4.75\tfalse\r\n2026-11-01\t2026-10-22\t기간외\t5\ttrue", [], 0, true);
            writer.Save();
            var fields = writer.ActiveFields; var date = fields[0]; var review = fields[1]; var text = fields[2]; var number = fields[3]; var flag = fields[4];
            DateTime start = new(2026, 10, 1), end = new(2026, 10, 31);
            var result = repo.Query(date.Id, start, end);
            Assert(result.Table.Rows.Count == 4, "Both endpoints included, out-of-period excluded");
            Assert(result.Table.Rows.Cast<DataRow>().Select(r => (long)r["_id"]).SequenceEqual(new long[] { 3, 2, 4, 1 }), "Date then ID SQL order");
            Assert(repo.Query(date.Id, start, start).Table.Rows.Count == 1, "Same-day inclusive query");
            Assert(repo.Query(review.Id, new(2026, 10, 22), new(2026, 10, 22)).Table.Rows.Count == 2, "Second date field query");
            Assert(repo.Query(date.Id, new(2040, 1, 1), new(2040, 1, 31)).Table.Rows.Count == 0, "Empty query is valid");
            Fails(() => repo.Query(date.Id, end, start), "Reversed dates rejected");
            Fails(() => repo.Query(number.Id, start, end), "Non-date field rejected");
            result.Table.Rows[0][text.ColumnName] = "OFF 우회 시도";
            Fails(() => repo.SaveQueryChanges(result, settings), "OFF blocks repository writes");
            Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM RecordChangeHistory")) == 0, "OFF makes no history");
            Assert(repo.Query(date.Id, start, end).Table.Rows[0][text.ColumnName].ToString() == "시작일", "OFF preserves DB");
            settings.SetAllowQueryEditing(true); settings.SaveHiddenQueryFields(path, [text.Id]); settings.SaveFolder(Path.GetDirectoryName(path)!);
            Assert(settings.AllowQueryEditing && new DatabaseSettings(settings.FilePath).HiddenQueryFields(path).Contains(text.Id), "Settings updates preserve each other");
            Assert(JsonNode.Parse(File.ReadAllText(settings.FilePath))!["KeepUnknownSetting"]!.GetValue<string>() == "preserved", "Unknown JSON preserved");
            Assert(settings.HiddenQueryFields(Path.Combine(root, "other.db")).Count == 0, "Hidden fields scoped per database");
            result = repo.Query(date.Id, start, end); long id = (long)result.Table.Rows[0]["_id"];
            result.Table.Rows[0][text.ColumnName] = "수정 ' 값"; result.Table.Rows[0][number.ColumnName] = "99.25";
            Assert(result.ChangedRowCount == 1, "Two edited cells count as one row");
            Assert(repo.SaveQueryChanges(result, settings) == 1, "ON save updates one existing row");
            Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == 5, "Query edit creates no records");
            Assert(repo.Query(date.Id, start, end).Table.Rows[0][text.ColumnName].ToString() == "수정 ' 값", "Saved value re-queried");
            Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM RecordChangeHistory")) == 2, "One history entry per edited cell");
            db.Execute(c =>
            {
                using var command = c.CreateCommand(); command.CommandText = "SELECT RecordId,FieldId,OldValue,NewValue,ChangedUtc FROM RecordChangeHistory ORDER BY Id";
                using var reader = command.ExecuteReader(); reader.Read();
                Assert(reader.GetInt64(0) == id && reader.GetInt64(1) == text.Id && reader.GetString(2) == "시작일" && reader.GetString(3) == "수정 ' 값" && DateTime.TryParse(reader.GetString(4), out _), "History has IDs, before/after values and timestamp"); return 0;
            });
            Assert(!result.Table.Rows.Cast<DataRow>().Any(r => r.RowState != DataRowState.Unchanged), "Successful save accepts snapshot");
            Assert(repo.SaveQueryChanges(result, settings) == 0 && Convert.ToInt64(Sql(db, "SELECT count(*) FROM RecordChangeHistory")) == 2, "Repeat save does not duplicate history");
            result = repo.Query(date.Id, start, end); result.Table.Rows[0][text.ColumnName] = "";
            Fails(() => repo.SaveQueryChanges(result, settings), "Required validation");
            result.Table.RejectChanges(); result.Table.Rows[0][date.ColumnName] = "2026-02-30";
            Fails(() => repo.SaveQueryChanges(result, settings), "Invalid date validation");
            result.Table.RejectChanges(); result.Table.Rows[0][number.ColumnName] = "NaN";
            Fails(() => repo.SaveQueryChanges(result, settings), "Invalid number validation");
            result.Table.RejectChanges(); result.Table.Rows[0]["_id"] = 999L;
            Fails(() => repo.SaveQueryChanges(result, settings), "ID modification rejected");
            result.Table.RejectChanges(); result.Table.Rows.Add(result.Table.NewRow());
            Fails(() => repo.SaveQueryChanges(result, settings), "Query inserts rejected");
            result = repo.Query(date.Id, start, end); result.Table.Rows[0].Delete();
            Fails(() => repo.SaveQueryChanges(result, settings), "Query deletes rejected");
            result = repo.Query(date.Id, start, end); result.Table.Rows[0][text.ColumnName] = "blocked change"; result.Table.Rows[1][text.ColumnName] = "blocked change";
            Sql(db, "CREATE UNIQUE INDEX FailHistory ON RecordChangeHistory(NewValue) WHERE NewValue='blocked change';");
            Fails(() => repo.SaveQueryChanges(result, settings), "History failure aborts transaction");
            Assert(repo.Query(date.Id, start, end).Table.Rows[0][text.ColumnName].ToString() == "수정 ' 값" && Convert.ToInt64(Sql(db, "SELECT count(*) FROM RecordChangeHistory")) == 2, "Data and history both roll back");
            Assert(result.ChangedRowCount == 2, "Failed save retains pending edits"); Sql(db, "DROP INDEX FailHistory;");
            Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM sqlite_master WHERE type='trigger'")) == 0, "New DB has no SQLite triggers");
            Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM RecordChangeHistory")) == 2, "History preserved after failure");
            var stale = repo.Query(date.Id, start, end); var current = repo.Query(date.Id, start, end);
            current.Table.Rows[0][text.ColumnName] = "latest"; repo.SaveQueryChanges(current, settings);
            stale.Table.Rows[0][text.ColumnName] = "stale"; Fails(() => repo.SaveQueryChanges(stale, settings), "Concurrent snapshot cannot overwrite");
            var replay = repo.Query(date.Id, start, end);
            var alternate = Path.Combine(root, "alternate"); db.ChangeFolder(alternate, DatabaseChangeMode.CopyCurrent, _ => true, _ => true);
            replay.Table.Rows[0][text.ColumnName] = "wrong database"; Fails(() => repo.SaveQueryChanges(replay, settings), "Old path snapshot cannot update new DB");
            db.ChangeFolder(Path.GetDirectoryName(path)!, DatabaseChangeMode.UseExisting, _ => true, _ => true);
            var moved = repo.Query(date.Id, start, end); moved.Table.Rows[0][date.ColumnName] = "2026-11-02";
            repo.SaveQueryChanges(moved, settings);
            Assert(repo.Query(date.Id, start, end).Table.Rows.Count == 3, "Editing the query date refreshes range membership");
            var outside = repo.Query(date.Id, new(2026, 11, 2), new(2026, 11, 2)); outside.Table.Rows[0][date.ColumnName] = "2026-10-01"; repo.SaveQueryChanges(outside, settings);
            ExportChecks(root, repo.Query(date.Id, start, end), fields, db);
            // Non-required single date field still cannot be cleared via query edit save.
            var optDb = new DatabaseManager(new DatabaseSettings(Path.Combine(root, "optdate-settings.json")));
            optDb.ChangeFolder(Path.Combine(root, "optdate"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
            var optSettings = new DatabaseSettings(Path.Combine(root, "optdate-settings.json"));
            var optRepo = new DiaryRepository(optDb); var optWriter = new DiaryViewModel(optRepo); optWriter.Reload();
            optWriter.SaveFields([new(-1, "시험일", FieldKind.Date, 0, true, false, ""), new(-2, "비고", FieldKind.Text, 1, true, false, "")]);
            var optDate = optWriter.Fields[0];
            optWriter.Paste("2026-10-10\t메모", [], 0, true); optWriter.Save();
            optSettings.SetAllowQueryEditing(true);
            var optQuery = optRepo.Query(optDate.Id, new(2026, 10, 1), new(2026, 10, 31));
            optQuery.Table.Rows[0][optDate.ColumnName] = "";
            Fails(() => optRepo.SaveQueryChanges(optQuery, optSettings), "Clearing non-required single date in query edit must fail");
            Assert(Convert.ToString(Sql(optDb, $"SELECT Value FROM FieldValues WHERE RecordId=1 AND FieldId={optDate.Id}")) == "2026-10-10", "Blocked query date clear preserves DB value");
            Assert(Convert.ToInt64(Sql(optDb, "SELECT count(*) FROM RecordChangeHistory")) == 0, "Blocked query date clear writes no history");
            UiChecks(db, settings, date, text, number, start, end);
            settings.SetAllowQueryEditing(true); settings.SaveHiddenQueryFields(path, [3]);
            var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add("--query-restart-check"); info.ArgumentList.Add(settings.FilePath); info.ArgumentList.Add(path);
            using (var child = Process.Start(info)!)
            {
                if (!child.WaitForExit(15000)) { child.Kill(true); throw new Exception("Query restart timed out"); }
                Assert(child.ExitCode == 0, child.StandardError.ReadToEnd()); Console.Write(child.StandardOutput.ReadToEnd());
            }
            Console.WriteLine($"PASS: {count} query checks (SQL periods, columns, TSV, XLSX, access policy, history, rollback, pending changes, restart).");
        }
        finally
        {
            if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) && Path.GetFileName(root).StartsWith("DynamoQueryChecks-")) Directory.Delete(root, true);
        }
    }
    static void ExportChecks(string root, DiaryQueryResult result, List<FieldDefinition> fields, DatabaseManager db)
    {
        string file = Path.Combine(root, "query.xlsx"); long history = Convert.ToInt64(Sql(db, "SELECT count(*) FROM RecordChangeHistory"));
        var columns = new[] { new DiaryExportColumn(fields[2].ColumnName, fields[2].Name, FieldKind.Text), new DiaryExportColumn(fields[0].ColumnName, fields[0].Name, FieldKind.Date), new DiaryExportColumn(fields[3].ColumnName, fields[3].Name, FieldKind.Number), new DiaryExportColumn(fields[4].ColumnName, fields[4].Name, FieldKind.Checkbox) };
        result.Table.Rows[0][fields[2].ColumnName] = "=1+1";
        DiaryExcelExporter.Export(file, result.Table.Rows.Cast<DataRow>(), columns);
        using (var book = new XLWorkbook(file))
        {
            var sheet = book.Worksheet(1);
            Assert(sheet.LastRowUsed()!.RowNumber() == 5 && sheet.LastColumnUsed()!.ColumnNumber() == 4, "XLSX all queried rows and only requested columns");
            Assert(sheet.Cell(1, 1).GetString() == "시험명" && sheet.Cell(1, 2).GetString() == "시험일", "XLSX header and visible column order");
            Assert(sheet.Cell(2, 1).GetString() == "=1+1" && !sheet.Cell(2, 1).HasFormula, "User text is not an Excel formula");
            Assert(sheet.Cell(2, 2).DataType == XLDataType.DateTime && sheet.Cell(2, 3).DataType == XLDataType.Number && sheet.Cell(2, 4).DataType == XLDataType.Boolean, "XLSX typed cells");
            Assert(sheet.AutoFilter.IsEnabled && sheet.Cell(1, 1).Style.Font.Bold && sheet.Column(1).Width >= 12, "XLSX filter/style/width");
        }
        using (var package = SpreadsheetDocument.Open(file, false)) Assert(!new OpenXmlValidator().Validate(package).Any(), "XLSX OpenXML validation");
        if (DiaryChecks.PreviewDirectory is not null)
        {
            Directory.CreateDirectory(DiaryChecks.PreviewDirectory);
            File.Copy(file, Path.Combine(DiaryChecks.PreviewDirectory, "query-export.xlsx"), true);
        }
        Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM RecordChangeHistory")) == history && Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == 5, "Export does not write DB");
        string empty = Path.Combine(root, "empty.xlsx"); DiaryExcelExporter.Export(empty, [], columns);
        using (var book = new XLWorkbook(empty)) Assert(book.Worksheet(1).LastRowUsed()!.RowNumber() == 1, "Empty query exports headers");
        string blocked = Path.Combine(root, "blocked.xlsx"); Directory.CreateDirectory(blocked);
        Fails(() => DiaryExcelExporter.Export(blocked, [], columns), "Export path error surfaced");
        using (var locked = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None)) Fails(() => DiaryExcelExporter.Export(file, [], columns), "Locked workbook failure surfaced");
        using (var book = new XLWorkbook(file)) Assert(book.Worksheet(1).LastRowUsed()!.RowNumber() == 5, "Failed export preserves existing workbook");
    }
    static void UiChecks(DatabaseManager db, DatabaseSettings settings, FieldDefinition date, FieldDefinition text, FieldDefinition number, DateTime start, DateTime end)
    {
        var main = new MainWindow(false); var view = (DiaryQueryView)main.FindName("DiaryQuery"); view.AttachDatabase(db, settings);
        var tabs = (TabControl)main.FindName("MainTabs"); var queryTab = (TabItem)main.FindName("QueryTab");
        try
        {
            main.Show(); tabs.SelectedItem = queryTab; view.ExecuteQuery(date.Id, start, end); main.UpdateLayout();
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind); main.UpdateLayout();
            var grid = (DataGrid)view.FindName("QueryGrid");
            Assert(grid.Items.Count == 4, $"Query UI binding: model={view.Model!.Count}, grid={grid.Items.Count}, status={view.Model.Status}");
            Assert(((ComboBox)view.FindName("DateField")).Items.Count == 2, "UI date field selector");
            settings.SetAllowQueryEditing(false); Assert(grid.IsReadOnly && !((Button)view.FindName("SaveChangesButton")).IsEnabled, "OFF immediately locks UI");
            grid.CurrentCell = new DataGridCellInfo(grid.Items[0], grid.Columns[1]); Assert(!grid.BeginEdit(), "Read-only editor cannot begin");
            view.SetVisibleFields([date.Id, text.Id, number.Id]);
            Assert(grid.Columns[0].Visibility == Visibility.Collapsed && grid.Columns[2].Visibility == Visibility.Collapsed, "Hide columns");
            view.BuildColumns(); Assert(grid.Columns[0].Visibility == Visibility.Collapsed, "Column settings restored on rebuild");
            foreach (var row in grid.Items.OfType<DataRowView>().Take(2)) foreach (var column in grid.Columns.Where(c => c.Visibility == Visibility.Visible)) grid.SelectedCells.Add(new DataGridCellInfo(row, column));
            var tsv = DiaryClipboard.Read(view.CopySelectionText());
            Assert(tsv.Count == 2 && tsv[0].Count == 3 && tsv[0][0] == "2026-10-01" && tsv[0][2] == "99.25", "Read-only multicell TSV keeps displayed values/order, excludes hidden columns");
            if (DiaryChecks.PreviewDirectory is not null) File.WriteAllText(Path.Combine(DiaryChecks.PreviewDirectory, "query-clipboard.tsv"), view.CopySelectionText());
            var oldClipboard = Clipboard.GetDataObject();
            try
            {
                Assert(ApplicationCommands.Copy.CanExecute(null, grid), "Ctrl+C copy command enabled while read-only");
                ApplicationCommands.Copy.Execute(null, grid);
                Assert(Clipboard.GetText() == view.CopySelectionText(), "Copy command writes TSV to Windows clipboard");
            }
            finally { if (oldClipboard is not null) Clipboard.SetDataObject(oldClipboard, true); else Clipboard.Clear(); }
            // Same TSV parser as Excel-compatible paste: dates and numbers survive transport.
            Assert(DiaryClipboard.Read(DiaryClipboard.Write(tsv)).SelectMany(x => x).SequenceEqual(tsv.SelectMany(x => x)), "Excel-compatible TSV roundtrip");
            view.SetVisibleFields(view.Model!.Result!.Fields.Select(f => f.Id).Prepend(0L)); Assert(grid.Columns.All(c => c.Visibility == Visibility.Visible), "Show columns again");
            view.TrySetEditingAllowed(true); Assert(!grid.IsReadOnly, "ON immediately enables editing");
            var numberColumn = grid.Columns[4]; grid.CurrentCell = new DataGridCellInfo(grid.Items[0], numberColumn); grid.ScrollIntoView(grid.Items[0], numberColumn); grid.Focus();
            Assert(grid.BeginEdit(), "Begin query edit"); main.UpdateLayout(); var editor = numberColumn.GetCellContent(grid.Items[0]) as TextBox;
            Assert(editor is not null, "Query text editor created"); editor!.Text = "123.5";
            Assert(grid.CommitEdit(DataGridEditingUnit.Cell, true) && grid.CommitEdit(DataGridEditingUnit.Row, true), "Valid query edit commits binding");
            Assert(view.Model.ChangedRowCount == 1, "UI dirty row count"); main.UpdateLayout(); main.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            var cell = FindParent<DataGridCell>(numberColumn.GetCellContent(grid.Items[0]));
            Assert(cell?.Background is SolidColorBrush brush && brush.Color == Color.FromRgb(255, 238, 179), "Edited cell highlighted");
            view.PendingChangesPrompt = (_, _) => PendingChangesChoice.Cancel;
            var startPicker = (DatePicker)view.FindName("StartDate"); var oldStart = startPicker.SelectedDate; startPicker.SelectedDate = start.AddDays(2);
            Assert(startPicker.SelectedDate == oldStart && view.Model.IsDirty, "Cancel condition change retains edit and old dates");
            tabs.SelectedIndex = 0; Assert(ReferenceEquals(tabs.SelectedItem, queryTab), "Cancel tab change stays on query");
            main.Close(); Assert(main.IsVisible, "Cancel exit keeps window open");
            Assert(!view.TrySetEditingAllowed(false) && settings.AllowQueryEditing && view.Model.IsDirty, "Cancel OFF keeps permission and draft");
            view.PendingChangesPrompt = (_, _) => PendingChangesChoice.Discard;
            Assert(view.TrySetEditingAllowed(false) && !settings.AllowQueryEditing && !view.Model.IsDirty && grid.IsReadOnly, "Discard then OFF");
            view.TrySetEditingAllowed(true); view.Model.Result!.Table.Rows[0][text.ColumnName] = "UI saved";
            view.SaveConfirmation = n => { Assert(n == 1, "Save confirms changed row count"); return true; };
            Assert(view.SaveWithConfirmation() && !view.Model.IsDirty, "Confirmed save refreshes query");
            Assert(view.Model.Result!.Table.Rows[0][text.ColumnName].ToString() == "UI saved", "Saved UI result restored");
            view.Model.Result.Table.Rows[0][text.ColumnName] = "Save on OFF"; view.PendingChangesPrompt = (_, _) => PendingChangesChoice.Save;
            Assert(view.TrySetEditingAllowed(false) && !view.Model.IsDirty && grid.IsReadOnly, "Save then OFF");
            view.TrySetEditingAllowed(true); view.Model.Result.Table.Rows[0][text.ColumnName] = "Discard on tab"; view.PendingChangesPrompt = (_, _) => PendingChangesChoice.Discard;
            tabs.SelectedIndex = 0; Assert(tabs.SelectedIndex == 0 && !view.Model.IsDirty, "Discard on tab navigation");
            tabs.SelectedItem = queryTab; view.ExecuteQuery(date.Id, start, end);
            view.Model.Result!.Table.Rows[0][text.ColumnName] = "";
            view.PendingChangesPrompt = (_, _) => PendingChangesChoice.Save;
            view.DiscardOnSaveFailurePrompt = _ => true;
            Assert(view.ResolvePendingChanges("프로그램을 종료합니다.") && !view.Model.IsDirty, "Query force-close discards after validation failure");
            view.DiscardOnSaveFailurePrompt = null;
            view.ExecuteQuery(date.Id, start, end);
            Assert(view.Model.Result!.Table.Rows[0][text.ColumnName].ToString() == "Save on OFF", "Force-closed query keeps original DB value");
            ((DatePicker)view.FindName("StartDate")).SelectedDate = start; ((DatePicker)view.FindName("EndDate")).SelectedDate = end;
            view.ExecuteQuery(date.Id, start, end);
            if (DiaryChecks.PreviewDirectory is not null)
            {
                Directory.CreateDirectory(DiaryChecks.PreviewDirectory); main.UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)main.ActualWidth, (int)main.ActualHeight, 96, 96, PixelFormats.Pbgra32); bitmap.Render(main);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine(DiaryChecks.PreviewDirectory, "query-tab.png")); encoder.Save(stream);
            }
        }
        finally { view.Model?.Discard(); view.PendingChangesPrompt = (_, _) => PendingChangesChoice.Discard; main.Close(); }
    }
    static T? FindParent<T>(DependencyObject? item) where T : DependencyObject
    { while (item is not null) { if (item is T match) return match; item = VisualTreeHelper.GetParent(item); } return null; }
}
