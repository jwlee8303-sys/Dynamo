using System.Data;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Dynamo;

static class EntryChecks
{
    static int count;
    static void Assert(bool condition, string message) { count++; if (!condition) throw new Exception(message); }
    static void Fails(Action action, string message) { try { action(); } catch { count++; return; } throw new Exception(message); }
    static object? Sql(DatabaseManager db, string text) => db.Execute(c => { using var cmd = c.CreateCommand(); cmd.CommandText = text; return cmd.ExecuteScalar(); });
    static long[] Ids(DataTable table) => table.Rows.Cast<DataRow>().Select(r => (long)r["_id"]).ToArray();
    static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    public static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "DynamoEntryChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var db = new DatabaseManager(new DatabaseSettings(Path.Combine(root, "settings.json")));
            db.ChangeFolder(Path.Combine(root, "data"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
            var repo = new DiaryRepository(db); var writer = new DiaryViewModel(repo); writer.Reload();
            writer.SaveFields([
                new(-1, "시험일", FieldKind.Date, 0, true, false, ""), new(-2, "일자", FieldKind.Date, 1, true, false, ""),
                new(-3, "내용", FieldKind.Text, 2, true, true, "기본"), new(-4, "값", FieldKind.Number, 3, true, false, "1.5"),
                new(-5, "보존 항목", FieldKind.Text, 4, true, false, "보존 기본값")]);
            var fields = writer.Fields; long dayId = fields[1].Id, hiddenId = fields[4].Id;
            string[] dates = ["2026-10-10", "2026-10-01", "", "2026-10-08", "2026-10-10", "2026-10-09", "2026-10-07", "2026-10-10", ""];
            writer.Paste(DiaryClipboard.Write(dates.Select((date, i) => new[] { "2026-01-01", date, "기록 " + (i + 1), (i + 1).ToString(), "보존 " + (i + 1) })), [], 0, true); writer.Save();
            writer.SaveFields(writer.Fields.Select(f => f.Id == hiddenId ? f with { IsActive = false } : f).ToList());
            Sql(db, "CREATE TABLE TestRecords(Id INTEGER PRIMARY KEY, Memo TEXT); INSERT INTO TestRecords VALUES(42,'원본 유지');");
            string beforeHash = Hash(db.CurrentPath!);
            var recent = repo.LoadEntry(new());
            Assert(recent.Request.DateFieldId == dayId, "일자 is preferred over another date field");
            Assert(Ids(recent.Snapshot.Table).SequenceEqual(new long[] { 4, 6, 1, 5, 8 }), "Latest five selected by date/ID descending then displayed ascending");
            Assert((long)recent.Snapshot.Table.Rows[^1]["_id"] == 8, "Newest tie has highest ID and appears last");
            var period = repo.LoadEntry(new(dayId, new(2026, 10, 7), new(2026, 10, 10)));
            Assert(Ids(period.Snapshot.Table).SequenceEqual(new long[] { 7, 4, 6, 1, 5, 8 }), "Inclusive period returns all six matching rows");
            Assert(repo.LoadEntry(new(dayId, new(2030, 1, 1), new(2030, 1, 2))).Snapshot.Table.Rows.Count == 0, "Empty period succeeds");
            Assert(repo.LoadEntry(new(fields[0].Id, new(2026, 1, 1), new(2026, 1, 1))).Snapshot.Table.Rows.Count == 9, "Multiple date criteria independent");
            Fails(() => repo.LoadEntry(new(dayId, new(2026, 10, 10), new(2026, 10, 1))), "Reversed period rejected");
            Assert(Hash(db.CurrentPath!) == beforeHash, "Entry reads do not change schema or DB bytes");

            var model = new DiaryViewModel(repo, sessionVisibilityOnly: true); model.Reload();
            Assert(model.ActiveFields.Count == 5 && model.Fields.Single(f => f.Id == hiddenId).IsActive, "New session displays previously DB-inactive field");
            Assert(Convert.ToInt64(Sql(db, $"SELECT IsActive FROM FieldDefinitions WHERE Id={hiddenId}")) == 0, "DB inactive flag remains unchanged");
            model.SaveFields(model.Fields.Select(f => f.Id == hiddenId ? f with { IsActive = false } : f).ToList());
            Assert(model.ActiveFields.Count == 4 && Hash(db.CurrentPath!) == beforeHash, "Session-only hide does not write to DB");
            model.Reload(); Assert(model.ActiveFields.Count == 4, "Hidden column remains hidden on reload");
            model.ApplyEntrySnapshot(repo.LoadEntry(new(dayId, new(2026, 10, 1), new(2026, 10, 31))));
            Assert(model.ActiveFields.Count == 4, "Hidden column remains hidden during period search");
            var restarted = new DiaryViewModel(repo, sessionVisibilityOnly: true); restarted.Reload();
            Assert(restarted.ActiveFields.Count == 5, "New session resets visibility");
            Assert(repo.Query(dayId, new(2026, 10, 1), new(2026, 10, 31)).Fields.Count == 4, "Lookup tab still respects stored inactive flag");
            Assert(repo.Load().Table.Rows.Count == 9, "Common load still returns all rows");

            // A partial working set must never imply deletion of records not displayed.
            restarted.Table.Rows[0][fields[2].ColumnName] = "부분 수정"; restarted.Save();
            Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == 9, "Saving five-row working set preserves all records");
            Assert(repo.LoadEntry(new()).Snapshot.Table.Rows[0][fields[2].ColumnName].ToString() == "부분 수정", "Edited loaded row persists");
            Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM RecordChangeHistory")) == 0, "Authoring edit does not add lookup history");
            restarted.Reload();
            var newRow = restarted.AddRow(); newRow[fields[1].ColumnName] = "2026-10-10"; newRow[fields[2].ColumnName] = "추가 행";
            restarted.Save(); Assert(!newRow.IsNull("_id") && Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == 10, "New row gets ID without duplicating existing rows");
            restarted.Reload(); string copied = restarted.CopyRows([restarted.Table.Rows[^1]]);
            restarted.Paste(copied, [], 0, true); restarted.Save();
            Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == 11, "Copy/paste append saves new record");
            restarted.Reload(); int beforeCount = restarted.Table.Rows.Count;
            restarted.DeleteRows([restarted.Table.Rows[0]]); restarted.Table.Rows[0][fields[2].ColumnName] = "";
            Fails(restarted.Save, "Validation blocks a mixed delete/update batch");
            Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == 11, "Failed partial save preserves all DB records");
            restarted.Reload();
            var savedId = (long)restarted.Table.Rows[0]["_id"]; restarted.DeleteRows([restarted.Table.Rows[0]]); restarted.Save();
            Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == 10 && Convert.ToInt64(Sql(db, $"SELECT count(*) FROM DiaryRecords WHERE Id={savedId}")) == 0, "Explicit selected row deletion persists alone");
            Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords WHERE Id IN (2,3,7,9)")) == 4, "Undisplayed rows remain intact");
            Assert(repo.LoadLegacyRecords().Rows[0]["Memo"].ToString() == "원본 유지", "Legacy TestRecords data remains intact");
            SmallDatabaseChecks(root);
            HiddenFieldChecks(root);
            RequiredDateSaveChecks(root);
            AsyncSaveAndFolderChecks(root);
            DefaultFolderChecks();
            UiChecks(db, fields, root);
            Console.WriteLine($"PASS: {count} entry checks (recent five, period SQL, session visibility, partial save, Delete, async loading and scrolling).");
        }
        finally
        {
            if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) && Path.GetFileName(root).StartsWith("DynamoEntryChecks-")) Directory.Delete(root, true);
        }
    }

    // 화면에서만 숨긴 항목도 신규 행 저장 시 기본값이 기록되고 필수 검증이 적용되어야 한다.
    static void HiddenFieldChecks(string root)
    {
        var db = new DatabaseManager(new DatabaseSettings(Path.Combine(root, "hidden-settings.json")));
        db.ChangeFolder(Path.Combine(root, "hidden"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
        var repo = new DiaryRepository(db); var writer = new DiaryViewModel(repo); writer.Reload();
        writer.SaveFields([
            new(-1, "일자", FieldKind.Date, 0, true, false, ""), new(-2, "숨김기본", FieldKind.Text, 1, true, false, "기본값A"),
            new(-3, "숨김필수", FieldKind.Text, 2, true, true, "기본값R")]);
        var fields = writer.Fields;
        var model = new DiaryViewModel(repo, sessionVisibilityOnly: true); model.Reload();
        model.SaveFields(model.Fields.Select(f => f.Id == fields[1].Id || f.Id == fields[2].Id ? f with { IsActive = false } : f).ToList());
        Assert(model.ActiveFields.Count == 1, "Two fields hidden for the session");
        var row = model.AddRow(); row[model.ActiveFields[0].ColumnName] = "2026-10-10"; model.Save();
        Assert(Convert.ToString(Sql(db, $"SELECT Value FROM FieldValues WHERE FieldId={fields[1].Id}")) == "기본값A", "Hidden field default is stored for a new row");
        Assert(Convert.ToString(Sql(db, $"SELECT Value FROM FieldValues WHERE FieldId={fields[2].Id}")) == "기본값R", "Hidden required default is stored for a new row");
        Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM FieldValues")) == 3, "Every persisted-active field is stored");

        // 기본값 없는 필수 항목을 숨기면 값 없이 저장되지 않아야 한다.
        writer.Reload();
        writer.SaveFields([.. writer.Fields, new(-4, "숨김필수빈값", FieldKind.Text, 3, true, true, "")], allowRuleConflicts: true);
        var strict = new DiaryViewModel(repo, sessionVisibilityOnly: true); strict.Reload();
        long strictId = strict.Fields.Single(f => f.Name == "숨김필수빈값").Id;
        strict.SaveFields(strict.Fields.Select(f => f.Id == strictId ? f with { IsActive = false } : f).ToList());
        var bad = strict.AddRow(); bad[strict.ActiveFields[0].ColumnName] = "2026-10-11";
        long before = Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords"));
        bool rejected = false; string message = "";
        try { strict.Save(); } catch (ArgumentException error) { rejected = true; message = error.Message; }
        Assert(rejected && message.Contains("숨긴 항목"), "Hidden required field blocks save with a hint");
        Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == before, "Rejected save writes nothing");
    }

    // 비동기 저장·경로 변경이 동기 경로와 같은 결과를 내고 이벤트는 호출 스레드에서 발생해야 한다.
    static void AsyncSaveAndFolderChecks(string root)
    {
        var db = new DatabaseManager(new DatabaseSettings(Path.Combine(root, "async-settings.json")));
        db.ChangeFolder(Path.Combine(root, "async-a"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
        var repo = new DiaryRepository(db); var model = new DiaryViewModel(repo); model.Reload();
        model.SaveFields([new(-1, "일자", FieldKind.Date, 0, true, false, ""), new(-2, "내용", FieldKind.Text, 1, true, false, "")]);
        model.AddRow(); model.Table.Rows[0][model.ActiveFields[0].ColumnName] = "2026-10-10"; model.Table.Rows[0][model.ActiveFields[1].ColumnName] = "비동기";
        EntryUiWait.Wait(model.SaveAsync());
        Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == 1 && !model.IsDirty && !model.Table.Rows[0].IsNull("_id"), "Async save writes, assigns IDs and clears dirty state");

        int thread = Environment.CurrentManagedThreadId, eventThread = -1;
        db.DatabaseChanged += (_, _) => eventThread = Environment.CurrentManagedThreadId;
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
        try
        {
            var task = db.ChangeFolderAsync(Path.Combine(root, "async-b"), DatabaseChangeMode.CopyCurrent, _ => true, _ => true);
            EntryUiWait.Wait(task);
            Assert(task.Result && db.CurrentPath!.Contains("async-b") && eventThread == thread, "Async folder change copies the DB and raises DatabaseChanged on the caller thread");
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == 1, "Copied DB keeps the saved record");
    }

    // 기본 DB 폴더 결정: 쓸 수 있는 실행 폴더 우선, 기존 DB 재연결, 항상 전체 경로 반환.
    static void DefaultFolderChecks()
    {
        string folder = DatabaseSettings.DefaultFolder;
        Assert(Path.IsPathFullyQualified(folder) && (folder == DatabaseSettings.PortableFolder || folder == DatabaseSettings.LegacyFolder), "Default folder is the portable or legacy location");
        if (File.Exists(Path.Combine(DatabaseSettings.PortableFolder, "TestDiary.db"))) Assert(folder == DatabaseSettings.PortableFolder, "Existing portable DB wins");
        else if (File.Exists(Path.Combine(DatabaseSettings.LegacyFolder, "TestDiary.db"))) Assert(folder == DatabaseSettings.LegacyFolder, "Existing legacy DB is reconnected instead of creating an empty DB");
    }

    // 날짜 정보가 누락된 행은 필수 설정·세션 숨김 여부와 무관하게 저장할 수 없어야 한다.
    static void RequiredDateSaveChecks(string root)
    {
        var db = new DatabaseManager(new DatabaseSettings(Path.Combine(root, "reqdate-settings.json")));
        db.ChangeFolder(Path.Combine(root, "reqdate"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
        var repo = new DiaryRepository(db); var writer = new DiaryViewModel(repo); writer.Reload();
        writer.SaveFields([new(-1, "날짜", FieldKind.Date, 0, true, false, ""), new(-2, "내용", FieldKind.Text, 1, true, false, "메모")]);
        var dateField = writer.Fields[0]; var textField = writer.Fields[1];

        // 1. 단일 비필수 날짜 항목: 빈 날짜 신규 행 Save / SaveAsync 차단
        var draft = writer.AddRow(); draft[textField.ColumnName] = "빈 날짜";
        Fails(writer.Save, "Blank date row must be blocked on Save");
        bool asyncRejected = false;
        try { EntryUiWait.Wait(writer.SaveAsync()); } catch (ArgumentException) { asyncRejected = true; }
        Assert(asyncRejected, "Blank date row must be blocked on SaveAsync");
        Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == 0, "Blocked save leaves DB empty");

        // 날짜 입력 후 저장 성공
        draft[dateField.ColumnName] = "2026-10-15";
        writer.Save();
        Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == 1, "Valid date row saves");

        // 기존 행의 날짜를 비운 뒤 저장 차단
        writer.ClearCells([(writer.Table.Rows[0], dateField)]);
        Fails(writer.Save, "Clearing date on existing row must be blocked");
        Assert(Convert.ToString(Sql(db, $"SELECT Value FROM FieldValues WHERE RecordId=1 AND FieldId={dateField.Id}")) == "2026-10-15", "Blocked edit preserves stored date");

        // 다중 행 붙여넣기 중 일부 날짜가 비어 있으면 전체 원자적 차단
        writer.Reload();
        writer.Paste("2026-10-16\t정상\r\n\t누락", [], 0, true);
        Fails(writer.Save, "Paste batch with blank date must fail atomically");
        Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == 1, "Atomic paste failure preserves DB count");

        // 세션 숨김으로 날짜 항목을 숨긴 상태에서도 저장 차단 + 숨긴 항목 힌트 포함
        var session = new DiaryViewModel(repo, sessionVisibilityOnly: true); session.Reload();
        session.SaveFields(session.Fields.Select(f => f.Id == dateField.Id ? f with { IsActive = false } : f).ToList());
        var hiddenDraft = session.AddRow(); hiddenDraft[textField.ColumnName] = "숨김 상태";
        bool hiddenRejected = false; string hiddenMessage = "";
        try { session.Save(); } catch (ArgumentException error) { hiddenRejected = true; hiddenMessage = error.Message; }
        Assert(hiddenRejected && hiddenMessage.Contains("숨긴 항목"), "Hidden date field blocks save with hint");
        Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == 1, "Hidden date rejection writes nothing");

        // 레거시 날짜 누락 행이 DB에 이미 있을 때: 수정하지 않으면 다른 정상 행 추가·삭제 허용, 수정 시 날짜 필수
        Sql(db, $"INSERT INTO DiaryRecords(Id,CreatedUtc,ModifiedUtc) VALUES(2,'2026-10-01T00:00:00Z','2026-10-01T00:00:00Z'); INSERT INTO FieldValues(RecordId,FieldId,Value) VALUES(2,{dateField.Id},''),(2,{textField.Id},'레거시');");
        writer.Reload();
        var normal = writer.AddRow(); normal[dateField.ColumnName] = "2026-10-17"; normal[textField.ColumnName] = "정상 추가";
        writer.Save();
        Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == 3, "Unchanged legacy blank-date row does not block adding valid row");
        writer.DeleteRows([writer.Table.Rows.Cast<DataRow>().Single(r => (long)r["_id"] == 3)]);
        writer.Save();
        Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == 2, "Unchanged legacy blank-date row does not block deletion");
        var legacyRow = writer.Table.Rows.Cast<DataRow>().Single(r => (long)r["_id"] == 2);
        legacyRow[textField.ColumnName] = "레거시 수정";
        Fails(writer.Save, "Modifying legacy blank-date row without adding date must fail");
        legacyRow[dateField.ColumnName] = "2026-10-18";
        writer.Save();
        Assert(Convert.ToString(Sql(db, $"SELECT Value FROM FieldValues WHERE RecordId=2 AND FieldId={dateField.Id}")) == "2026-10-18", "Supplying date allows saving legacy row");

        // WPF UI 검증: 비필수 단일 날짜 항목도 머리글 '*' 표시, 빈 날짜 셀 빨간 경고 및 툴팁
        Sql(db, $"INSERT INTO DiaryRecords(Id,CreatedUtc,ModifiedUtc) VALUES(3,'2026-10-01T00:00:00Z','2026-10-01T00:00:00Z'); INSERT INTO FieldValues(RecordId,FieldId,Value) VALUES(3,{dateField.Id},''),(3,{textField.Id},'경고표시');");
        using (var view = new DiaryView())
        {
            var window = new Window { Content = view, Width = 800, Height = 500, ShowInTaskbar = false };
            try
            {
                view.AttachDatabase(db); window.Show(); EntryUiWait.Wait(view.LoadingTask); window.UpdateLayout();
                var grid = (DataGrid)view.FindName("DiaryGrid");
                var dateColumn = grid.Columns.Single(c => c.SortMemberPath == dateField.ColumnName);
                Assert(((FieldHeader)dateColumn.Header).RequiredVisibility == Visibility.Visible, "Single active date field header displays required marker");
                var blankItem = grid.Items.OfType<DataRowView>().Single(r => (long)r["_id"] == 3);
                grid.ScrollIntoView(blankItem, dateColumn); window.UpdateLayout();
                var content = dateColumn.GetCellContent(blankItem);
                DataGridCell? cell = null;
                for (DependencyObject? cur = content; cur is not null; cur = VisualTreeHelper.GetParent(cur))
                    if (cur is DataGridCell found) { cell = found; break; }
                Assert(cell is not null && cell.ToolTip is string tip && tip.Contains("날짜") && cell.Background is SolidColorBrush brush && brush.Color == UiTheme.Brush("DangerSurfaceBrush").Color,
                    "Blank date cell shows warning background and tooltip even when IsRequired is false");

                // 강제 종료(폐기) 검증: 빈 날짜 신규 행 추가 후 Discard -> 미저장 폐기 및 종료 허용
                long dbCountBefore = Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords"));
                view.Model!.AddRow();
                view.LeavePrompt = _ => PendingChangesChoice.Discard;
                Assert(view.ConfirmLeave("프로그램을 종료합니다.") && !view.Model.IsDirty, "Force-close discards blank-date draft row");
                Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == dbCountBefore, "Force-close writes nothing to DB");

                // 저장 선택 후 날짜 누락으로 저장 실패 시: 아니요 -> 종료 유지, 예 -> 폐기 후 강제 종료
                view.Model.AddRow();
                view.LeavePrompt = _ => PendingChangesChoice.Save;
                string failureMsg = "";
                view.DiscardOnSaveFailurePrompt = msg => { failureMsg = msg; return false; };
                Assert(!view.ConfirmLeave("프로그램을 종료합니다.") && failureMsg.Contains("날짜") && view.Model.IsDirty, "Declining discard on save failure keeps window open");
                view.DiscardOnSaveFailurePrompt = _ => true;
                Assert(view.ConfirmLeave("프로그램을 종료합니다.") && !view.Model.IsDirty, "Accepting discard on save failure allows force-close");
                Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == dbCountBefore, "Force-close after save failure writes nothing to DB");
            }
            finally { window.Close(); }
        }

        // 미커밋 숫자 입력 오류 상태에서도 강제 종료가 가능해야 한다.
        var errDb = new DatabaseManager(new DatabaseSettings(Path.Combine(root, "errclose-settings.json")));
        errDb.ChangeFolder(Path.Combine(root, "errclose"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
        var errWriter = new DiaryViewModel(new DiaryRepository(errDb)); errWriter.Reload();
        errWriter.SaveFields([new(-1, "날짜", FieldKind.Date, 0, true, false, "2026-10-01"), new(-2, "측정값", FieldKind.Number, 1, true, false, "1")]);
        errWriter.AddRow(); errWriter.Save();
        using (var errView = new DiaryView())
        {
            var errWindow = new Window { Content = errView, Width = 800, Height = 500, ShowInTaskbar = false };
            try
            {
                errView.AttachDatabase(errDb); errWindow.Show(); EntryUiWait.Wait(errView.LoadingTask); errWindow.UpdateLayout();
                var grid = (DataGrid)errView.FindName("DiaryGrid");
                var numCol = grid.Columns[2];
                grid.CurrentCell = new DataGridCellInfo(grid.Items[0], numCol); grid.Focus();
                Assert(grid.BeginEdit(), "Begin numeric edit for force-close check"); errWindow.UpdateLayout();
                var editor = (TextBox)numCol.GetCellContent(grid.Items[0]); editor.Text = "bad-number";
                errView.LeavePrompt = _ => PendingChangesChoice.Discard;
                Assert(errView.ConfirmLeave("프로그램을 종료합니다.") && !errView.Model!.IsDirty, "Uncommitted invalid numeric edit still allows force-close");
            }
            finally { errWindow.Close(); }
        }

        // 2. 다중 비필수 날짜 항목: 둘 다 비면 차단, 하나만 입력해도 허용
        var multiDb = new DatabaseManager(new DatabaseSettings(Path.Combine(root, "multidate-settings.json")));
        multiDb.ChangeFolder(Path.Combine(root, "multidate"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
        var multiWriter = new DiaryViewModel(new DiaryRepository(multiDb)); multiWriter.Reload();
        multiWriter.SaveFields([new(-1, "시험일", FieldKind.Date, 0, true, false, ""), new(-2, "검토일", FieldKind.Date, 1, true, false, ""), new(-3, "내용", FieldKind.Text, 2, true, false, "")]);
        var mf = multiWriter.Fields;
        var mrow = multiWriter.AddRow(); mrow[mf[2].ColumnName] = "모두 빈 날짜";
        Fails(multiWriter.Save, "All-blank multiple date fields must fail");
        mrow[mf[0].ColumnName] = "2026-10-20";
        multiWriter.Save();
        Assert(Convert.ToInt64(Sql(multiDb, "SELECT count(*) FROM DiaryRecords")) == 1, "One populated date among multiple date fields saves");

        // 3. 활성 날짜형 항목이 0개인 경우: 신규/수정 차단, 기존 행 삭제만 허용
        multiWriter.SaveFields(multiWriter.Fields.Select(f => f.Kind == FieldKind.Date ? f with { IsActive = false } : f).ToList());
        multiWriter.AddRow();
        Fails(multiWriter.Save, "Adding row with zero active date fields must fail");
        multiWriter.Reload();
        multiWriter.Table.Rows[0][mf[2].ColumnName] = "수정";
        Fails(multiWriter.Save, "Editing row with zero active date fields must fail");
        multiWriter.Reload();
        multiWriter.DeleteRows([multiWriter.Table.Rows[0]]);
        multiWriter.Save();
        Assert(Convert.ToInt64(Sql(multiDb, "SELECT count(*) FROM DiaryRecords")) == 0, "Delete-only save succeeds even with zero active date fields");
    }

    static void SmallDatabaseChecks(string root)
    {
        var db = new DatabaseManager(new DatabaseSettings(Path.Combine(root, "small-settings.json")));
        db.ChangeFolder(Path.Combine(root, "small"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
        var repo = new DiaryRepository(db); var writer = new DiaryViewModel(repo); writer.Reload();
        writer.SaveFields([new(-1, "日付", FieldKind.Date, 0, true, false, ""), new(-2, "文字", FieldKind.Text, 1, true, false, "")]);
        writer.Paste("\t空欄\r\n2026-10-10\t新規\r\n2026-10-01\t過去", [], 0, true);
        Fails(writer.Save, "Blank date row must be rejected on save");
        // Seed one legacy blank-date row directly via SQL to verify LoadEntry ordering.
        var sf = writer.Fields;
        Sql(db, $"INSERT INTO DiaryRecords(Id,CreatedUtc,ModifiedUtc) VALUES(1,'2026-10-01T00:00:00Z','2026-10-01T00:00:00Z'); INSERT INTO FieldValues(RecordId,FieldId,Value) VALUES(1,{sf[0].Id},''),(1,{sf[1].Id},'空欄');");
        writer.Reload();
        writer.Paste("2026-10-10\t新規\r\n2026-10-01\t過去", [], 0, true); writer.Save();
        Assert(Ids(repo.LoadEntry(new()).Snapshot.Table).SequenceEqual(new long[] { 1, 3, 2 }), "Fewer than five rows show blank dates first and newest last");
        var noDate = new DiaryViewModel(repo); noDate.Reload();
        // Invalid metadata is excluded, not resurrected or rewritten by the authoring reader.
        Sql(db, "PRAGMA ignore_check_constraints=ON; UPDATE FieldDefinitions SET DataType='Invalid' WHERE Id=1; PRAGMA ignore_check_constraints=OFF;");
        var snapshot = repo.LoadEntry(new());
        Assert(snapshot.Snapshot.Fields.Count == 1 && snapshot.Request.DateFieldId is null, "Invalid field type is not restored");
        Assert(Ids(snapshot.Snapshot.Table).SequenceEqual(new long[] { 1, 2, 3 }), "No valid date field falls back to ascending recent IDs");
        Assert(Equals(Sql(db, "SELECT DataType FROM FieldDefinitions WHERE Id=1"), "Invalid"), "Invalid metadata is not silently repaired");
    }

    static void UiChecks(DatabaseManager db, List<FieldDefinition> fields, string root)
    {
        using var view = new DiaryView(); view.AttachDatabase(db);
        var tabs = new TabControl(); var entryTab = new TabItem { Header = "시험일지 작성", Content = view }; tabs.Items.Add(entryTab); tabs.Items.Add(new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } });
        var window = new Window { Content = tabs, Width = 900, Height = 650, ShowInTaskbar = false };
        try
        {
            window.Show(); EntryUiWait.Wait(view.LoadingTask); window.UpdateLayout();
            var model = view.Model!; var grid = (DataGrid)view.FindName("DiaryGrid");
            Assert(!Children<TextBlock>(view).Any(t => t.Text == "시험일지 작성"), "Body title removed, tab header retained");
            Assert(Equals(entryTab.Header, "시험일지 작성") && view.FindName("FilterField") is null, "Tab name unchanged and legacy filter UI removed");
            Assert(!Children<Button>(view).Any(b => Equals(b.Content, "기존 TestRecords 보기")), "Legacy view button removed");
            Assert(grid.Items.Count == 5 && ((ComboBox)view.FindName("EntryDateField")).SelectedItem is FieldDefinition selected && selected.Name == "일자", "Initial five rows and preferred date field");
            var start = (DatePicker)view.FindName("EntryStartDate"); var end = (DatePicker)view.FindName("EntryEndDate");
            start.SelectedDate = new(2026, 10, 1); end.SelectedDate = new(2026, 10, 31);
            Button(view, "날짜 조회").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); EntryUiWait.Wait(view.LoadingTask);
            Assert(grid.Items.Count > 5 && model.EntryRequest.Start.HasValue, "Date search button returns unlimited matching rows");
            Button(view, "초기화").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); EntryUiWait.Wait(view.LoadingTask);
            Assert(grid.Items.Count == 5 && model.EntryRequest.Start is null, "Reset restores recent five");
            start.SelectedDate = new(2030, 1, 1); end.SelectedDate = new(2030, 1, 2);
            Button(view, "날짜 조회").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); EntryUiWait.Wait(view.LoadingTask);
            Assert(grid.Items.Count == 0 && model.Status.Contains("없습니다"), "Empty period displays notice without scroll errors");
            Button(view, "초기화").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); EntryUiWait.Wait(view.LoadingTask);

            int prompts = 0; view.DeleteConfirmation = (_, _) => { prompts++; return true; };
            grid.UnselectAll(); grid.UnselectAllCells();
            var row = (DataRowView)grid.Items[0]; var textColumn = grid.Columns[3];
            grid.SelectedCells.Add(new DataGridCellInfo(row, textColumn));
            Assert(view.ProcessDeleteKey(grid) && grid.Items.Count == 5 && prompts == 0, "Cell-only Delete never deletes rows");
            EntryUiWait.Wait(view.RefreshAsync());
            row = (DataRowView)grid.Items[0]; grid.CurrentCell = new DataGridCellInfo(row, textColumn = grid.Columns[3]); grid.Focus();
            Assert(grid.BeginEdit(), "Begin authoring text edit"); window.UpdateLayout();
            var editor = (TextBox)textColumn.GetCellContent(row); editor.Text = "ABCDE"; editor.Select(1, 1);
            Assert(!view.ProcessDeleteKey(editor), "Editing textbox keeps native Delete handling");
            EditingCommands.Delete.Execute(null, editor);
            Assert(editor.Text == "ACDE" && grid.Items.Count == 5, "Native text deletion changes characters only");
            grid.CancelEdit(DataGridEditingUnit.Cell); grid.CancelEdit(DataGridEditingUnit.Row); EntryUiWait.Wait(view.RefreshAsync());

            var savedRows = model.Rows.Cast<DataRowView>().Take(2).ToList(); var draft = model.AddRow(); var draftView = model.Rows.Cast<DataRowView>().Single(v => v.Row == draft);
            grid.UnselectAllCells(); grid.UnselectAll(); foreach (var item in savedRows.Append(draftView)) grid.SelectedItems.Add(item);
            window.UpdateLayout();
            var header = Children<DataGridRowHeader>((DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(savedRows[0])).First();
            header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent });
            // The synthetic click has no physical Ctrl modifier; build the equivalent extended selection explicitly.
            grid.UnselectAllCells(); grid.UnselectAll(); foreach (var item in savedRows.Append(draftView)) grid.SelectedItems.Add(item);
            int savedConfirmed = 0, unsavedConfirmed = 0;
            view.DeleteConfirmation = (saved, unsaved) => { prompts++; savedConfirmed = saved; unsavedConfirmed = unsaved; return false; };
            int before = grid.Items.Count; view.ProcessDeleteKey(grid);
            Assert(savedConfirmed == 2 && unsavedConfirmed == 1 && grid.Items.Count == before, $"Row-header Delete confirms saved/new counts and cancellation preserves rows (saved={savedConfirmed},new={unsavedConfirmed},selected={grid.SelectedItems.Count})");
            int afterCancel = prompts; view.ProcessDeleteKey(grid, isRepeat: true);
            Assert(prompts == afterCancel, "Repeated Delete key does not repeat confirmation");
            view.DeleteConfirmation = (_, _) => { prompts++; return true; };
            long storedBefore = Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords"));
            view.ProcessDeleteKey(grid);
            Assert(grid.Items.Count == before - 3 && Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == storedBefore, "Confirmed Delete removes saved/new drafts without immediate DB writes");
            model.Save(); Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM DiaryRecords")) == storedBefore - 2, "Save deletes only the two persisted selected records");
            EntryUiWait.Wait(view.RefreshAsync());
            grid.UnselectAllCells(); grid.SelectedCells.Add(new DataGridCellInfo(grid.Items[0], grid.Columns[3]));
            int buttonPrompts = prompts; Button(view, "행 삭제").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert(prompts == buttonPrompts + 1, "Delete button uses the same confirmation callback");
            EntryUiWait.Wait(view.RefreshAsync()); // Discard the test's unsaved deletion reservation.

            var writer = new DiaryViewModel(new DiaryRepository(db)); writer.Reload();
            writer.Paste(DiaryClipboard.Write(Enumerable.Range(0, 400).Select(i => new[] { "2026-01-01", "2026-10-10", "대량 " + i, "1.5" })), [], 0, true); writer.Save();
            var load = view.RefreshAsync(request: new(fields[1].Id, new(2026, 10, 1), new(2026, 10, 31)));
            Assert(view.IsLoading && !load.IsCompleted, "Period loading yields instead of blocking UI");
            bool dispatcherRan = false; window.Dispatcher.BeginInvoke(new Action(() => dispatcherRan = true));
            EntryUiWait.Wait(load); window.UpdateLayout(); EntryUiWait.Pump();
            var scroll = Children<ScrollViewer>(grid).First();
            Assert(dispatcherRan && grid.Items.Count > 400, "UI dispatcher stays responsive during large period search");
            Assert(scroll.VerticalOffset > 0 && grid.ItemContainerGenerator.ContainerFromIndex(grid.Items.Count - 1) is not null, "Auto-scroll realizes the final row after search");
            Assert(grid.EnableRowVirtualization && grid.ItemContainerGenerator.ContainerFromIndex(0) is null, "Large results remain virtualized");
            scroll.ScrollToTop(); EntryUiWait.Pump(); window.UpdateLayout(); EntryUiWait.Pump();
            Assert(scroll.VerticalOffset == 0, "Manual scrolling is not repeatedly overridden");
            tabs.SelectedIndex = 1; EntryUiWait.Pump(); tabs.SelectedIndex = 0; EntryUiWait.Pump(); window.UpdateLayout(); EntryUiWait.Pump();
            Assert(scroll.VerticalOffset > 0, "Reactivating authoring tab scrolls to final row once");
        }
        finally { window.Close(); }
    }
    static Button Button(DependencyObject root, string content) => Children<Button>(root).First(b => Equals(b.Content, content));
    static IEnumerable<T> Children<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i); if (child is T match) yield return match;
            foreach (var descendant in Children<T>(child)) yield return descendant;
        }
    }
}
