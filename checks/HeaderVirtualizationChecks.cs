using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Dynamo;

// 열 가상화가 켜진 표에서 가로 스크롤을 반복해도 열 머리글 제목이 사라지지 않는지 확인한다.
static class HeaderVirtualizationChecks
{
    static int count;
    static void Assert(bool condition, string message) { count++; if (!condition) throw new Exception(message); }
    static IEnumerable<T> All<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) yield return found;
            foreach (var nested in All<T>(child)) yield return nested;
        }
    }
    static void Layout(Window window) { EntryUiWait.Pump(); window.UpdateLayout(); window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); window.UpdateLayout(); }

    // 화면에 보이는 머리글 중 자기 열 이름을 그리지 못한 머리글 이름 목록
    static List<string> BlankHeaders(DataGrid grid) => All<DataGridColumnHeader>(grid)
        .Where(h => h.Column is not null && h.IsVisible && h.ActualWidth > 0)
        .Select(h => h.Column.Header?.ToString() ?? "")
        .Where(name => name.Length > 0)
        .Where(name => !All<DataGridColumnHeader>(grid).Any(h => h.Column?.Header?.ToString() == name && All<TextBlock>(h).Any(t => t.Text == name && t.IsVisible && t.ActualWidth > 0)))
        .ToList();

    static void ScrollAndCheck(Window window, DataGrid grid, string tab)
    {
        Assert(grid.EnableColumnVirtualization, tab + ": column virtualization stays enabled");
        var viewer = All<ScrollViewer>(grid).First();
        Assert(viewer.ScrollableWidth > 0, tab + ": test needs horizontal scrolling");
        Assert(grid.Columns.Where(c => c.Header is not string).All(c => c.Header is not DependencyObject && c.HeaderTemplate is not null), tab + ": headers are data rendered by a template, never shared visuals");
        for (int step = 0; step < 30; step++)
        {
            viewer.ScrollToHorizontalOffset(step % 2 == 0 ? viewer.ScrollableWidth * ((step / 2) % 6 + 1) / 6.0 : 0);
            Layout(window);
            var blank = BlankHeaders(grid);
            Assert(blank.Count == 0, $"{tab}: header text disappeared after scroll step {step}: {string.Join(", ", blank)}");
        }
    }

    public static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "DynamoHeaderVirtualization-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        Window? window = null;
        DiaryView? entry = null;
        DiaryQueryView? query = null;
        try
        {
            var settings = new DatabaseSettings(Path.Combine(root, "settings.json"));
            var db = new DatabaseManager(settings);
            db.ChangeFolder(Path.Combine(root, "data"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
            var writer = new DiaryViewModel(new DiaryRepository(db)); writer.Reload();
            var definitions = new List<FieldDefinition> { new(-1, "시험일", FieldKind.Date, 0, true, true, "") };
            string[] names = ["시험명", "장비 구분", "시험 조건", "측정값 A", "측정값 B", "측정값 C", "담당자", "비고 사항", "검토 결과", "승인 여부", "확인자", "장비 번호", "온도_상한", "습도"];
            for (int i = 0; i < names.Length; i++) definitions.Add(new(-(i + 2), names[i], i is >= 3 and <= 5 ? FieldKind.Number : FieldKind.Text, i + 1, true, i % 3 == 0, ""));
            writer.SaveFields(definitions);
            for (int r = 0; r < 5; r++)
            {
                var row = writer.AddRow();
                foreach (var field in writer.ActiveFields)
                    row[field.ColumnName] = field.Kind == FieldKind.Date ? $"2026-10-0{r + 1}" : field.Kind == FieldKind.Number ? (r + 1.5).ToString(System.Globalization.CultureInfo.InvariantCulture) : $"{field.Name} 내용 {r + 1}";
            }
            writer.Save();

            entry = new DiaryView(); query = new DiaryQueryView();
            var tabs = new TabControl();
            tabs.Items.Add(new TabItem { Header = "작성", Content = entry }); tabs.Items.Add(new TabItem { Header = "조회", Content = query });
            window = new Window { Width = 800, Height = 600, Content = tabs }; window.Show();
            entry.AttachDatabase(db); EntryUiWait.Wait(entry.LoadingTask); Layout(window);
            ScrollAndCheck(window, (DataGrid)entry.FindName("DiaryGrid"), "Entry");

            tabs.SelectedIndex = 1; query.AttachDatabase(db, settings); Layout(window);
            query.ExecuteQuery(writer.Fields[0].Id, new(2026, 10, 1), new(2026, 10, 31)); EntryUiWait.Wait(query.QueryTask); Layout(window);
            var queryGrid = (DataGrid)query.FindName("QueryGrid");
            ScrollAndCheck(window, queryGrid, "Query");

            // 템플릿 버튼으로 바꾼 뒤에도 필터 버튼이 동작하고 정렬은 바뀌지 않아야 한다.
            var viewer = All<ScrollViewer>(queryGrid).First(); viewer.ScrollToHorizontalOffset(0); Layout(window);
            var column = queryGrid.Columns.First(c => c.Header?.ToString() == "시험명");
            var header = All<DataGridColumnHeader>(queryGrid).Single(h => ReferenceEquals(h.Column, column));
            var button = All<Button>(header).Single();
            var sortBefore = queryGrid.Columns.Select(c => c.SortDirection).ToArray();
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); Layout(window);
            var menus = PresentationSource.CurrentSources.Cast<PresentationSource>().Where(s => s.RootVisual is not null).SelectMany(s => All<ContextMenu>(s.RootVisual)).ToList();
            Assert(menus.SelectMany(m => All<TextBlock>(m)).Any(t => t.Text == "시험명 · 컬럼 필터"), "Template filter button opens the column filter");
            Assert(queryGrid.Columns.Select(c => c.SortDirection).SequenceEqual(sortBefore), "Filter button click does not sort the column");
            foreach (var menu in menus) menu.IsOpen = false;
            Console.WriteLine($"PASS: {count} header virtualization checks (entry/query headers survive repeated horizontal scrolling, filter button via template).");
        }
        finally
        {
            entry?.Dispose();
            query?.Dispose();
            window?.Close();
            SynchronizationContext.SetSynchronizationContext(previous);
            if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) && Path.GetFileName(root).StartsWith("DynamoHeaderVirtualization-")) Directory.Delete(root, true);
        }
    }
}
