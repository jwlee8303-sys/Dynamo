using System.Data;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Dynamo;

static class DiaryChecks
{
    static int count;
    public static string? PreviewDirectory { get; set; }
    static void Assert(bool value, string message) { count++; if (!value) throw new Exception(message); }
    static void Fails(Action action, string message)
    {
        try { action(); } catch { count++; return; }
        throw new Exception(message);
    }
    static object? Sql(DatabaseManager db, string text) => db.Execute(c =>
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = text; return cmd.ExecuteScalar();
    });
    static FieldDefinition Field(long id, string name, FieldKind kind, int order, bool required = false, string initial = "")
        => new(id, name, kind, order, true, required, initial);
    public static void CheckRestart(string settingsPath)
    {
        var db = new DatabaseManager(new DatabaseSettings(settingsPath));
        Assert(db.Initialize(_ => false, _ => false), "Restart DB connection");
        var vm = new DiaryViewModel(new DiaryRepository(db)); vm.Reload();
        Assert(vm.Fields.Count == 4 && vm.Table.Rows.Count == 4, "Restart restores fields and rows");
        Assert(vm.Fields[0].Name == "이름 변경" && vm.Fields[1].Kind == FieldKind.Date, "Restart restores rename and ordering");
        Assert(vm.Table.Rows.Cast<DataRow>().All(row => !row.IsNull("_id")), "Restart restores IDs");
        Console.WriteLine("PASS: diary fields, order and records restored in a separate process.");
    }
    public static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "DynamoDiaryChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var settings = new DatabaseSettings(Path.Combine(root, "settings.json"));
            var db = new DatabaseManager(settings);
            db.ChangeFolder(Path.Combine(root, "data"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
            Sql(db, "CREATE TABLE TestRecords(LegacyId INTEGER, Memo TEXT); INSERT INTO TestRecords VALUES(7,'원본 시험일지');");
            var repo = new DiaryRepository(db); var vm = new DiaryViewModel(repo); vm.Reload();
            Assert(vm.HasLegacyRecords && repo.LoadLegacyRecords().Rows[0]["Memo"].ToString() == "원본 시험일지", "Legacy read-only compatibility");
            vm.SaveFields([Field(-1, "시험명", FieldKind.Text, 0, true, "시험"), Field(-2, "측정값", FieldKind.Number, 1, false, "1.5"),
                Field(-3, "시험일", FieldKind.Date, 2, true, "2026-10-22"), Field(-4, "합격", FieldKind.Checkbox, 3, true, "false")]);
            Assert(vm.Fields.Count == 4 && vm.Fields.Select(f => f.Id).Distinct().Count() == 4 && vm.Fields.All(f => f.Id > 0), "Generated field IDs");
            var text = vm.Fields[0]; var number = vm.Fields[1]; var date = vm.Fields[2]; var check = vm.Fields[3];
            var duplicate = vm.Fields.Append(Field(-1, "시험명", FieldKind.Text, 4)).ToList();
            Fails(() => vm.SaveFields(duplicate), "Duplicate names must fail");
            Fails(() => vm.SaveFields(vm.Fields.Select(f => f.Id == number.Id ? f with { DefaultValue = "NaN" } : f).ToList()), "Invalid default must fail");
            var row = vm.AddRow();
            Assert(row[text.ColumnName].ToString() == "시험" && row[number.ColumnName].ToString() == "1.5" && Equals(row[check.ColumnName], false), "Typed defaults");
            row[text.ColumnName] = "O'Brien'; DROP TABLE TestRecords; --";
            vm.Save();
            Assert(vm.Table.Rows.Count == 1 && !vm.IsDirty, "Create persists and clears dirty state");
            long firstId = (long)vm.Table.Rows[0]["_id"];
            Assert(repo.LoadLegacyRecords().Rows.Count == 1, "SQL parameterization preserves legacy table");
            vm.Table.Rows[0][number.ColumnName] = "2.75"; vm.Save();
            Assert((long)vm.Table.Rows[0]["_id"] == firstId && vm.Table.Rows[0][number.ColumnName].ToString() == "2.75", "Update retains record ID");
            vm.Paste("복사 A\t3.25\t2026-10-23\tTRUE\r\n복사 B\t4.5\t2026/10/24\t0\r\n", [], 0, true);
            Assert(vm.Table.Rows.Count == 3 && vm.Table.Rows[1].IsNull("_id"), "Excel multirow paste generates drafts");
            Assert(vm.Table.Rows[2][date.ColumnName].ToString() == "2026-10-24" && Equals(vm.Table.Rows[1][check.ColumnName], true), "Pasted date and bool normalized");
            var before = vm.CopyRows(vm.Table.Rows.Cast<DataRow>());
            Fails(() => vm.Paste("정상\t2\t2026-10-25\t1\r\n오류\tabc\t2026-10-25\t1", vm.Table.Rows.Cast<DataRow>().ToList(), 0, false), "Invalid paste must fail");
            Assert(before == vm.CopyRows(vm.Table.Rows.Cast<DataRow>()), "Failed paste is atomic in memory");
            Fails(() => vm.Paste("이름\t1\t2026-02-30\t1", [], 0, true), "Invalid calendar date");
            Fails(() => vm.Paste("이름\tInfinity\t2026-10-22\t1", [], 0, true), "Nonfinite number");
            Fails(() => vm.Paste("이름\t1\t2026-10-22\tmaybe", [], 0, true), "Invalid boolean");
            Fails(() => vm.Paste("ID\t이름\t1\t2026-10-22\t1", [], 0, true), "Excess columns rejected");
            vm.Paste("", [], 0, true); Assert(vm.Table.Rows.Count == 3, "Empty clipboard no-op");
            vm.Save();
            string copy = vm.CopyRows([vm.Table.Rows[1]]);
            Assert(DiaryClipboard.Read(copy)[0].Count == 4, "Copy excludes ID");
            vm.Paste(copy, [], 0, true); vm.Save();
            Assert(vm.Table.Rows.Cast<DataRow>().Select(r => (long)r["_id"]).Distinct().Count() == 4, "Copied rows get unique IDs");
            var quoted = new[] { new[] { "tab\tnewline\n\"quote\"", "", "last" }, new[] { "둘째", "value", "" } };
            Assert(DiaryClipboard.Read(DiaryClipboard.Write(quoted)).SelectMany(r => r).SequenceEqual(quoted.SelectMany(r => r)), "Quoted TSV roundtrip");
            Fails(() => DiaryClipboard.Read("\"unclosed"), "Malformed quoted paste");
            vm.SaveFields([text with { Name = "이름 변경" }, date, number, check]);
            Assert(vm.Fields[0].Id == text.Id && vm.Fields[1].Id == date.Id && vm.Table.Rows[0][text.ColumnName].ToString()!.StartsWith("O'Brien"), "Rename/reorder preserves data links");
            vm.SaveFields(vm.Fields.Select(f => f.Id == number.Id ? f with { IsActive = false } : f).ToList());
            Assert(vm.ActiveFields.Count == 3 && !vm.Table.Columns.Contains(number.ColumnName), "Deactivate hides column");
            Assert(Convert.ToInt64(Sql(db, $"SELECT count(*) FROM FieldValues WHERE FieldId={number.Id}")) == 4, "Inactive values retained");
            vm.SaveFields(vm.Fields.Select(f => f.Id == number.Id ? f with { IsActive = true } : f).ToList());
            Assert(vm.Table.Rows[0][number.ColumnName].ToString() == "2.75", "Reactivation restores values");
            Fails(() => vm.SaveFields(vm.Fields.Where(f => f.Id != number.Id).ToList()), "Physical field deletion prevented");
            Fails(() => vm.SaveFields(vm.Fields.Select(f => f.Id == number.Id ? f with { Kind = FieldKind.Text } : f).ToList()), "Type change cannot corrupt saved values");
            vm.Filter(number, ">=", "3"); Assert(vm.Rows.Count == 3, "Numeric filter");
            vm.Filter(date, "<=", "2026-10-23"); Assert(vm.Rows.Count == 3, "Date filter");
            vm.Filter(text, "포함", "O'Brien"); Assert(vm.Rows.Count == 1, "Text search with quote");
            vm.Filter(check, "같음", "true"); Assert(vm.Rows.Count == 2, "Checkbox filter");
            vm.Filter(null, "포함", ""); Assert(vm.Rows.Count == 4, "Clear filter");
            // Verify settings + diary persistence in a fresh process, not only a new object.
            var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add("--diary-restart-check"); info.ArgumentList.Add(settings.FilePath);
            using (var child = Process.Start(info)!)
            {
                if (!child.WaitForExit(15000)) { child.Kill(true); throw new Exception("Diary restart timed out"); }
                Assert(child.ExitCode == 0, child.StandardError.ReadToEnd()); Console.Write(child.StandardOutput.ReadToEnd());
            }
            // Fail after a deletion and earlier row updates to prove the transaction rolls back all changes.
            var revision = vm.Revision;
            Sql(db, $"CREATE UNIQUE INDEX FailDiaryValue ON FieldValues(Value) WHERE FieldId={text.Id} AND Value='FAIL';");
            vm.DeleteRows([vm.Table.Rows[3]]); vm.Table.Rows[0][text.ColumnName] = "FAIL"; vm.Table.Rows[1][text.ColumnName] = "FAIL";
            Fails(vm.Save, "Injected write error");
            var intact = repo.Load();
            Assert(intact.Table.Rows.Count == 4 && intact.Table.Rows[0][text.ColumnName].ToString()!.StartsWith("O'Brien") && intact.Revision == revision, "Rollback preserves updates, deletes and revision");
            Assert(vm.IsDirty, "Failed save retains draft"); Sql(db, "DROP INDEX FailDiaryValue;"); vm.Reload();
            vm.Table.Rows[0][text.ColumnName] = ""; Fails(vm.Save, "Required field validation"); vm.Reload();
            var stale = new DiaryViewModel(repo); stale.Reload();
            vm.Table.Rows[0][text.ColumnName] = "latest"; vm.Save();
            stale.Table.Rows[0][text.ColumnName] = "stale"; Fails(stale.Save, "Stale save must not overwrite another writer");
            vm.Reload(); Assert(vm.Table.Rows[0][text.ColumnName].ToString() == "latest", "Concurrent data protected");
            var savedCount = vm.Table.Rows.Count;
            vm.DeleteRows([vm.Table.Rows[3]]); Assert(repo.Load().Table.Rows.Count == savedCount, "Delete pending until save");
            vm.Save(); Assert(vm.Table.Rows.Count == savedCount - 1, "Delete persisted");
            Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM FieldValues v LEFT JOIN DiaryRecords r ON r.Id=v.RecordId WHERE r.Id IS NULL")) == 0, "Cascade leaves no orphan values");
            Fails(() => Sql(db, "INSERT INTO FieldValues VALUES(99999,99999,'orphan')"), "Foreign key enforcement");
            // A newly added field's default is stored once; changing the default must not rewrite old records.
            vm.SaveFields(vm.Fields.Append(Field(-1, "장비", FieldKind.Text, 4, false, "기존장비")).ToList());
            var equipment = vm.Fields.Last();
            vm.SaveFields(vm.Fields.Select(f => f.Id == equipment.Id ? f with { DefaultValue = "새장비" } : f).ToList());
            Assert(vm.Table.Rows.Cast<DataRow>().All(r => r[equipment.ColumnName].ToString() == "기존장비"), "Changed default preserves old values");
            var draft = vm.AddRow(); Assert(draft[equipment.ColumnName].ToString() == "새장비", "New rows use new default"); vm.Reload();
            UiChecks(db, root);
            Assert(repo.LoadLegacyRecords().Rows.Count == 1 && repo.LoadLegacyRecords().Rows[0]["Memo"].ToString() == "원본 시험일지", "Legacy data unchanged after all operations");
            Console.WriteLine($"PASS: {count} diary checks (fields, clipboard, CRUD, filters, restart, rollback, foreign keys, WPF bindings and DB switch).");
        }
        finally
        {
            if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) && Path.GetFileName(root).StartsWith("DynamoDiaryChecks-")) Directory.Delete(root, true);
        }
    }
    static void UiChecks(DatabaseManager db, string root)
    {
        using var view = new DiaryView(); view.AttachDatabase(db);
        var window = new Window { Content = view, Width = 800, Height = 700, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
        try
        {
            window.Show(); EntryUiWait.Wait(view.LoadingTask); window.UpdateLayout();
            var grid = (DataGrid)view.FindName("DiaryGrid");
            var model = view.Model!;
            Assert(grid.Columns.Count == model.ActiveFields.Count + 1 && grid.Items.Count == model.Table.Rows.Count, "Dynamic WPF columns and rows bound");
            Assert(grid.Columns.OfType<DataGridCheckBoxColumn>().Count() == 1, "Checkbox editor generated");
            Assert(grid.Columns[0].SortMemberPath == "_id", "ID column exposes the actual sortable member");
            grid.Items.SortDescriptions.Add(new System.ComponentModel.SortDescription(grid.Columns[0].SortMemberPath, System.ComponentModel.ListSortDirection.Descending));
            Assert((long)((DataRowView)grid.Items[0])["_id"] == model.Table.Rows.Cast<DataRow>().Max(r => (long)r["_id"]), "ID descending sort uses numeric record IDs");
            grid.Items.SortDescriptions.Clear();
            Assert(grid.EnableRowVirtualization && grid.EnableColumnVirtualization && ScrollViewer.GetCanContentScroll(grid), "DataGrid virtualization enabled");
            for (int i = 0; i < 500; i++) model.AddRow();
            window.UpdateLayout();
            Assert(grid.ItemContainerGenerator.ContainerFromIndex(0) is not null && grid.ItemContainerGenerator.ContainerFromIndex(grid.Items.Count - 1) is null, "Large table virtualizes rows outside viewport");
            model.Reload(); view.BuildColumns(); window.UpdateLayout();
            grid.SelectedCells.Add(new DataGridCellInfo(grid.Items[0], grid.Columns[0]));
            grid.SelectedCells.Add(new DataGridCellInfo(grid.Items[0], grid.Columns[1]));
            grid.SelectedCells.Add(new DataGridCellInfo(grid.Items[1], grid.Columns[1]));
            Assert(DiaryClipboard.Read(view.CopySelectionText()).Count == 2 && DiaryClipboard.Read(view.CopySelectionText())[0].Count == 1, "Grid selection copy excludes ID");
            grid.CurrentCell = new DataGridCellInfo(grid.Items[0], grid.Columns[1]);
            view.PasteTextAtCurrentCell("UI A\r\nUI B");
            Assert(model.Table.Rows[0][model.ActiveFields[0].ColumnName].ToString() == "UI A" && model.Table.Rows[1][model.ActiveFields[0].ColumnName].ToString() == "UI B", "Grid current-cell multirow paste");
            view.ClearSelectedCells(); Assert(model.Table.Rows[0][model.ActiveFields[0].ColumnName].ToString() == "", "Grid Delete clears selected editable cells");
            Assert(!model.Table.Rows[0].IsNull("_id"), "Grid Delete preserves ID");
            model.Reload(); view.BuildColumns(); window.UpdateLayout();
            // Exercise a real editor binding and the edit-ending validation path.
            grid.CurrentCell = new DataGridCellInfo(grid.Items[0], grid.Columns[3]);
            grid.ScrollIntoView(grid.Items[0], grid.Columns[3]); grid.Focus();
            Assert(grid.BeginEdit(), "Begin numeric cell edit"); window.UpdateLayout();
            var editor = grid.Columns[3].GetCellContent(grid.Items[0]) as TextBox;
            Assert(editor is not null, "Numeric cell text editor");
            editor!.Text = "not-a-number";
            Assert(!grid.CommitEdit(DataGridEditingUnit.Cell, true), "Invalid numeric UI edit blocked");
            editor.Text = "12.5";
            Assert(grid.CommitEdit(DataGridEditingUnit.Cell, true) && grid.CommitEdit(DataGridEditingUnit.Row, true), "Valid numeric UI edit committed");
            Assert(model.Table.Rows[0][model.ActiveFields[2].ColumnName].ToString() == "12.5", "Cell binding updates viewmodel");
            model.Reload(); view.BuildColumns();
            var oldPath = db.CurrentPath;
            db.ChangeFolder(Path.Combine(root, "switched"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
            EntryUiWait.Wait(view.LoadingTask);
            Assert(view.Model!.Fields.Count == 0 && grid.Items.Count == 0, "DB switch reloads new table");
            db.ChangeFolder(Path.GetDirectoryName(oldPath!)!, DatabaseChangeMode.UseExisting, _ => true, _ => true);
            EntryUiWait.Wait(view.LoadingTask);
            Assert(grid.Items.Count == 3 && view.Model!.Fields.Count == 5, "Switch back restores original table");
            if (PreviewDirectory is not null) RenderPreviews(db);
        }
        finally { window.Close(); }
    }

    static void RenderPreviews(DatabaseManager db)
    {
        Directory.CreateDirectory(PreviewDirectory!);
        var main = new MainWindow(false);
        var view = (DiaryView)main.FindName("DiaryEditor"); view.AttachDatabase(db);
        var tabs = ((DockPanel)main.Content).Children.OfType<TabControl>().Single();
        tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header, "시험일지 작성")).IsSelected = true;
        try
        {
            main.Show(); EntryUiWait.Wait(view.LoadingTask); main.UpdateLayout();
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            Render(main, "diary-tab.png");
            foreach (var tab in tabs.Items.OfType<TabItem>().Where(tab => !Equals(tab.Header, "시험일지 조회")))
            {
                tab.IsSelected = true; main.UpdateLayout(); main.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
                var filename = tab.Header?.ToString() switch { "다이나모" => "calculation-tab.png", "단위환산" => "conversion-tab.png", "설정" => "settings-tab.png", _ => "diary-tab.png" };
                Render(main, filename);
            }
            var fields = new FieldManagerWindow(view.Model!) { Owner = main };
            try { fields.Show(); fields.UpdateLayout(); Render(fields, "diary-fields.png"); }
            finally { fields.Close(); }
        }
        finally { main.Close(); }
    }
    static void Render(Window window, string filename)
    {
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(PreviewDirectory!, filename)); encoder.Save(stream);
    }
}
