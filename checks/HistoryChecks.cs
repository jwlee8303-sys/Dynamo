using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClosedXML.Excel;
using Dynamo;

static class HistoryChecks
{
    static int count;
    static void Assert(bool condition, string message) { count++; if (!condition) throw new Exception(message); }
    static long Scalar(DatabaseManager db, string sql) => db.Execute(c => { using var cmd = c.CreateCommand(); cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar()); });

    // 색이 다른 작은 PNG를 만든다. 색이 다르면 파일 내용도 다르다.
    static string MakePng(string folder, string name, byte shade)
    {
        Directory.CreateDirectory(folder);
        var pixels = Enumerable.Repeat(shade, 8 * 8 * 4).ToArray();
        var source = BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgra32, null, pixels, 8 * 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(source));
        var path = Path.Combine(folder, name);
        using (var stream = File.Create(path)) encoder.Save(stream);
        return path;
    }
    static HistoryImageInput Source(string path) => new(null, path);
    static HistoryImageInput Stored(string name) => new(name, null);

    public static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "DynamoHistoryChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var db = new DatabaseManager(new DatabaseSettings(Path.Combine(root, "settings.json")));
            db.ChangeFolder(Path.Combine(root, "data"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
            var repo = new EquipmentHistoryRepository(db);
            string photo = Path.Combine(root, "data", "photo");
            Assert(repo.PhotoFolder == photo, "Photo folder is the photo folder next to the DB");

            // 조회만으로는 DB 구조를 바꾸지 않는다.
            Assert(repo.Search(null, null).Count == 0, "Empty database returns no history");
            Assert(Scalar(db, "SELECT count(*) FROM sqlite_master WHERE name LIKE 'EquipmentHistory%'") == 0, "Searching never creates tables");
            Assert(!Directory.Exists(photo), "Searching never creates the photo folder");

            string srcA = Path.Combine(root, "src-a"), srcB = Path.Combine(root, "src-b"), srcC = Path.Combine(root, "src-c");
            string a1 = MakePng(srcA, "정비.png", 10), a2 = MakePng(srcB, "정비.png", 200), a3 = MakePng(srcC, "정비.png", 90);

            // 새 이력 + 이미지 1장: 원래 이름으로 photo 폴더에 저장된다.
            long first = repo.Save(null, new(2026, 10, 10), "첫 점검\n두 번째 줄", [Source(a1)]);
            string firstImage = repo.Search(null, null).Single().Images.Single();
            Assert(Regex.IsMatch(firstImage, @"^20261010_\d{6}\.png$"), "Image is always renamed to entry date and upload time: " + firstImage);
            Assert(File.ReadAllBytes(Path.Combine(photo, firstImage)).SequenceEqual(File.ReadAllBytes(a1)) && File.Exists(a1) && !File.Exists(Path.Combine(photo, "정비.png")), "Stored copy matches, original is untouched and the original name is not used");
            var loaded = repo.Search(null, null).Single();
            Assert(loaded.Id == first && loaded.Date == "2026-10-10" && loaded.Content == "첫 점검\n두 번째 줄", "Saved entry reloads with content");

            // photo 폴더에 같은 이름이 있으면 "이력 일자_업로드 시간" 이름으로 저장한다. 기존 파일은 덮어쓰지 않는다.
            long second = repo.Save(null, new(2026, 10, 12), "두 번째", [Source(a2)]);
            var secondImage = repo.Search(null, null).Single(e => e.Id == second).Images.Single();
            Assert(Regex.IsMatch(secondImage, @"^20261012_\d{6}\.png$"), "Second entry uses its own date in the name: " + secondImage);
            Assert(File.ReadAllBytes(Path.Combine(photo, firstImage)).SequenceEqual(File.ReadAllBytes(a1)), "Existing photo is never overwritten");
            Assert(File.ReadAllBytes(Path.Combine(photo, secondImage)).SequenceEqual(File.ReadAllBytes(a2)), "Renamed file holds the new image");

            // 같은 순간에 같은 이름이 또 겹쳐도 서로 다른 파일로 저장된다.
            long third = repo.Save(null, new(2026, 10, 12), "세 번째", [Source(a3), Source(a2)]);
            var thirdImages = repo.Search(null, null).Single(e => e.Id == third).Images;
            Assert(thirdImages.Count == 2 && thirdImages.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2 && thirdImages.All(n => File.Exists(Path.Combine(photo, n))), "Uploads in the same second get distinct names");

            // 이미 photo 폴더 안에 있는 파일은 복사하지 않고 그대로 참조한다.
            int before = Directory.GetFiles(photo).Length;
            long fourth = repo.Save(null, new(2026, 10, 13), "기존 파일 재첨부", [Source(Path.Combine(photo, firstImage))]);
            var fourthImage = repo.Search(null, null).Single(e => e.Id == fourth).Images.Single();
            Assert(Directory.GetFiles(photo).Length == before + 1 && fourthImage != firstImage && Regex.IsMatch(fourthImage, @"^20261013_\d{6}\.png$") && File.Exists(Path.Combine(photo, firstImage)), "File already in photo folder is copied under a new name; the old name stays");

            // 수정: 내용·일자 변경, 이미지 제거 및 유지. 제거한 이미지 파일은 남는다.
            repo.Save(first, new(2026, 10, 11), "수정된 점검", [Stored(secondImage)]);
            var edited = repo.Search(null, null).Single(e => e.Id == first);
            Assert(edited.Date == "2026-10-11" && edited.Content == "수정된 점검" && edited.Images.SequenceEqual([secondImage]), "Edit changes date, content and attached images");
            Assert(File.Exists(Path.Combine(photo, firstImage)), "Detached image file stays in the photo folder");

            // 기간 조회: 양끝 포함, 한쪽만 지정, 최신순, 잘못된 기간.
            Assert(repo.Search(new(2026, 10, 12), new(2026, 10, 12)).Select(e => e.Id).OrderBy(i => i).SequenceEqual(new[] { second, third }.OrderBy(i => i)), "Period search is inclusive");
            Assert(repo.Search(new(2026, 10, 12), null).Count == 3 && repo.Search(null, new(2026, 10, 11)).Count == 1, "Open-ended periods work");
            Assert(repo.Search(null, null).Select(e => e.Date).SequenceEqual(repo.Search(null, null).Select(e => e.Date).OrderByDescending(d => d)), "Results are newest first");
            bool rejected = false; try { repo.Search(new(2026, 10, 13), new(2026, 10, 1)); } catch (ArgumentException) { rejected = true; }
            Assert(rejected, "Start after end is rejected");

            // 실패하면 이번 저장에서 복사한 파일을 정리하고 DB는 그대로다.
            int files = Directory.GetFiles(photo).Length; long rows = Scalar(db, "SELECT count(*) FROM EquipmentHistory");
            rejected = false; try { repo.Save(999999, new(2026, 10, 14), "없는 이력", [Source(MakePng(srcA, "신규.png", 33))]); } catch (InvalidOperationException) { rejected = true; }
            Assert(rejected && Directory.GetFiles(photo).Length == files && Scalar(db, "SELECT count(*) FROM EquipmentHistory") == rows, "Failed save removes copied files and writes nothing");
            rejected = false; try { repo.Save(null, new(2026, 10, 14), "누락 파일", [Source(MakePng(srcA, "복사됨.png", 44)), Source(Path.Combine(srcA, "없는파일.png"))]); } catch (FileNotFoundException) { rejected = true; }
            Assert(rejected && Directory.GetFiles(photo).Length == files, "A missing second file rolls back the first copied file");
            rejected = false; try { repo.Save(null, new(2026, 10, 14), "형식", [Source(Path.Combine(root, "memo.txt"))]); } catch (Exception) { rejected = true; }
            Assert(rejected, "Non-image or missing source is rejected");
            rejected = false; try { repo.Save(null, new(2026, 10, 14), "  ", []); } catch (ArgumentException) { rejected = true; }
            Assert(rejected, "Empty entry is rejected");
            rejected = false; try { repo.Save(null, default, "날짜 없음", []); } catch (ArgumentException) { rejected = true; }
            Assert(rejected, "Default empty date is rejected");

            // 삭제: 이력만 지우고 이미지 파일은 둔다.
            repo.Delete(third);
            Assert(repo.Search(null, null).All(e => e.Id != third) && Scalar(db, $"SELECT count(*) FROM EquipmentHistoryImages WHERE HistoryId={third}") == 0, "Delete removes the entry and its image rows");
            Assert(thirdImages.All(n => File.Exists(Path.Combine(photo, n))), "Delete keeps image files");

            // Excel 내보내기: 수식처럼 보이는 입력은 문자열로 남는다.
            repo.Save(null, new(2026, 10, 15), "=1+1", []);
            var entries = repo.Search(null, null);
            string xlsx = Path.Combine(root, "history.xlsx");
            EquipmentHistoryExcelExporter.Export(xlsx, entries);
            using (var book = new XLWorkbook(xlsx))
            {
                var sheet = book.Worksheet("장비이력");
                Assert(sheet.Cell(1, 1).GetString() == "일자" && sheet.Cell(1, 2).GetString() == "내용" && sheet.Cell(1, 3).GetString() == "첨부 이미지", "Excel headers");
                Assert(sheet.LastRowUsed()!.RowNumber() == entries.Count + 1, "Excel has one row per entry");
                Assert(sheet.Cell(2, 1).GetDateTime() == new DateTime(2026, 10, 15) && sheet.Cell(2, 2).GetString() == "=1+1" && !sheet.Cell(2, 2).HasFormula, "Excel keeps the date and treats text as text");
            }
            rejected = false; try { EquipmentHistoryExcelExporter.Export(xlsx, []); } catch (ArgumentException) { rejected = true; }
            Assert(rejected, "Exporting nothing is rejected");

            // DB 파일 이름 검증: 경로·상위 폴더·비이미지 확장자는 열거나 미리보기하지 않는다.
            Assert(repo.ResolvePhoto(firstImage) == Path.Combine(photo, firstImage), "A plain stored image name resolves inside the photo folder");
            foreach (var bad in new[] { @"..\..\evil.png", @"C:\Windows\System32\calc.exe", "sub/evil.png", "evil.exe", "", "a:b.png" })
                Assert(repo.ResolvePhoto(bad) is null, "Unsafe stored name is rejected: " + bad);
            rejected = false; try { repo.Save(null, new(2026, 10, 16), "나쁜 이름", [Stored(@"..\evil.png")]); } catch (ArgumentException) { rejected = true; }
            Assert(rejected, "Saving a path-like stored name is rejected");

            // DB 폴더를 복사로 옮기면 첨부 이미지도 새 폴더의 photo로 따라가야 한다.
            string moved = Path.Combine(root, "moved");
            Assert(db.ChangeFolder(moved, DatabaseChangeMode.CopyCurrent, _ => true, _ => true), "DB copy to a new folder");
            var movedRepo = new EquipmentHistoryRepository(db);
            Assert(movedRepo.PhotoFolder == Path.Combine(moved, "photo"), "Photo folder follows the DB folder");
            var movedEntries = movedRepo.Search(null, null);
            Assert(movedEntries.Count == entries.Count && movedEntries.SelectMany(e => e.Images).All(n => File.Exists(Path.Combine(moved, "photo", n))), "Attached images are copied together with the DB");
            Assert(Directory.GetFiles(Path.Combine(root, "data", "photo")).Length == Directory.GetFiles(Path.Combine(moved, "photo")).Length, "Every photo file was carried over; the original folder is kept");

            UiChecks(root);
            Console.WriteLine($"PASS: {count} equipment history checks (schema on first save, photo storage and rename, rollback cleanup, period search, edit, delete, XLSX, UI attach/save).");
        }
        finally
        {
            if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) && Path.GetFileName(root).StartsWith("DynamoHistoryChecks-")) Directory.Delete(root, true);
        }
    }

    static T Get<T>(object owner, string field) where T : class =>
        (T)(owner.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(owner) ?? throw new MissingFieldException(field));

    static void UiChecks(string root)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        try
        {
            var db = new DatabaseManager(new DatabaseSettings(Path.Combine(root, "ui-settings.json")));
            db.ChangeFolder(Path.Combine(root, "ui-data"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
            var repo = new EquipmentHistoryRepository(db);
            using var view = new EquipmentHistoryView(); view.AttachDatabase(db); EntryUiWait.Wait(view.LoadingTask);
            var content = (TextBox)view.FindName("ContentBox"); var date = (DatePicker)view.FindName("EntryDate");
            var list = (ListBox)view.FindName("HistoryList"); var imagesPanel = (ItemsControl)view.FindName("ImageList");
            var save = (Button)view.FindName("SaveButton"); var delete = (Button)view.FindName("DeleteButton");
            var addImages = typeof(EquipmentHistoryView).GetMethod("AddImages", BindingFlags.Instance | BindingFlags.NonPublic)!;
            void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert(list.Items.Count == 0 && !delete.IsEnabled && !view.IsDirty, "New view starts with an empty list and clean editor");
            content.Text = "날짜 없는 입력"; date.SelectedDate = null;
            var readEditor = typeof(EquipmentHistoryView).GetMethod("ReadEditor", BindingFlags.Instance | BindingFlags.NonPublic)!;
            bool uiDateRejected = false;
            try { readEditor.Invoke(view, null); } catch (TargetInvocationException ex) when (ex.InnerException is ArgumentException) { uiDateRejected = true; }
            Assert(uiDateRejected && list.Items.Count == 0 && repo.Search(null, null).Count == 0, "UI save without date is blocked");
            view.LeavePrompt = _ => PendingChangesChoice.Discard;
            Assert(view.ConfirmLeave("프로그램을 종료합니다.") && !view.IsDirty && repo.Search(null, null).Count == 0, "History force-close discards blank-date draft");
            content.Text = "빈 날짜"; date.SelectedDate = null;
            view.LeavePrompt = _ => PendingChangesChoice.Save;
            view.DiscardOnSaveFailurePrompt = _ => true;
            Assert(view.ConfirmLeave("프로그램을 종료합니다.") && !view.IsDirty && repo.Search(null, null).Count == 0, "History force-close discards after save failure");
            view.LeavePrompt = null; view.DiscardOnSaveFailurePrompt = null;
            content.Text = "화면에서 입력"; date.SelectedDate = new DateTime(2026, 11, 2);
            Assert(view.IsDirty, "Editing marks the view dirty");
            string src = MakePng(Path.Combine(root, "ui-src"), "현장.png", 77); string text = Path.Combine(root, "ui-src", "메모.txt"); File.WriteAllText(text, "x");
            addImages.Invoke(view, [new[] { src, text, Path.Combine(root, "ui-src", "없음.png") }]);
            Assert(imagesPanel.Items.Count == 1, "Only the valid image is attached (drop/browse path)");
            addImages.Invoke(view, [new[] { src }]);
            Assert(imagesPanel.Items.Count == 1, "The same image is not attached twice");

            Click(save); EntryUiWait.Wait(view.OperationTask);
            Assert(Directory.Exists(repo.PhotoFolder) && Directory.GetFiles(repo.PhotoFolder).Length == 1, "Saving stores the attached image in the photo folder");
            Assert(list.Items.Count == 1 && !view.IsDirty && delete.IsEnabled && list.SelectedItem is not null, "Saved entry appears selected and clean");
            Assert(imagesPanel.Items.Count == 1 && Regex.IsMatch(((HistoryImageItem)imagesPanel.Items[0]!).StoredName ?? "", @"^20261102_\d{6}\.png$"), "Attached image is renamed to entry date and upload time");

            // 기간 밖 일자로 저장해도 방금 저장한 이력이 목록에 보인다.
            ((DatePicker)view.FindName("StartDate")).SelectedDate = new DateTime(2026, 11, 1); ((DatePicker)view.FindName("EndDate")).SelectedDate = new DateTime(2026, 11, 30);
            typeof(EquipmentHistoryView).GetMethod("Search", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(view, [view, new RoutedEventArgs()]); EntryUiWait.Wait(view.LoadingTask);
            Assert(list.Items.Count == 1, "Period search shows the entry inside the range");
            list.SelectedIndex = 0;
            Assert(content.Text == "화면에서 입력" && date.SelectedDate == new DateTime(2026, 11, 2) && !view.IsDirty, "Selecting an entry shows it for editing");
            content.Text = "수정함"; date.SelectedDate = new DateTime(2026, 12, 5);
            Click(save); EntryUiWait.Wait(view.OperationTask);
            Assert(list.Items.Count == 1 && content.Text == "수정함" && repo.Search(null, null).Single().Date == "2026-12-05", "Editing outside the searched period widens the list so the entry stays visible");

            Assert(delete.IsEnabled, "Delete is available for a saved entry");
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }
}
