using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Dynamo;

// 목록에 보여 줄 한 줄
public sealed class HistoryRow(HistoryEntry entry)
{
    public HistoryEntry Entry { get; } = entry;
    public string DateText => Entry.Date;
    public string Summary
    {
        get { var first = Entry.Content.Split('\n')[0].Trim(); return first.Length == 0 ? "(내용 없음)" : first; }
    }
    public string ImageText => Entry.Images.Count == 0 ? "" : $"이미지 {Entry.Images.Count}";
}

// 편집 중인 첨부 이미지 한 장. 이미 저장된 파일(StoredName)이거나 새로 첨부한 원본 파일(SourcePath)이다.
public sealed class HistoryImageItem
{
    public string? StoredName { get; private init; }
    public string? SourcePath { get; private init; }
    public string FullPath { get; private init; } = "";
    public ImageSource? Thumbnail { get; private init; }
    public string DisplayName => StoredName ?? Path.GetFileName(SourcePath!);
    public string StateText => SourcePath is not null ? "저장 시 추가" : File.Exists(FullPath) ? "저장됨" : "파일 없음";

    // fullPath가 null이면 DB의 파일 이름이 안전하지 않다는 뜻이다. 열거나 미리보기하지 않는다.
    public static HistoryImageItem FromStored(string name, string? fullPath) => new() { StoredName = name, FullPath = fullPath ?? "", Thumbnail = fullPath is null ? null : LoadThumbnail(fullPath) };
    public static HistoryImageItem FromSource(string fullPath) => new() { SourcePath = fullPath, FullPath = fullPath, Thumbnail = LoadThumbnail(fullPath) };

    // 파일을 잠그지 않도록 메모리로 읽고, 작은 크기로 디코딩한다. 이미지가 아니면 null.
    static ImageSource? LoadThumbnail(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.DecodePixelWidth = 300; bitmap.UriSource = new Uri(path);
            bitmap.EndInit(); bitmap.Freeze();
            return bitmap;
        }
        catch { return null; }
    }
}

public partial class EquipmentHistoryView : UserControl, IDisposable
{
    readonly ObservableCollection<HistoryImageItem> images = [];
    DatabaseManager? database;
    EquipmentHistoryRepository? repository;
    List<HistoryEntry> shown = [];
    DateTime? shownStart, shownEnd;
    long? currentId;
    bool dirty, loading, saving, selecting, disposed;
    int generation;
    public Task LoadingTask { get; private set; } = Task.CompletedTask;
    public Task OperationTask { get; private set; } = Task.CompletedTask;
    public Func<string, PendingChangesChoice>? LeavePrompt { get; set; }
    public Func<string, bool>? DiscardOnSaveFailurePrompt { get; set; }
    public bool IsDirty => dirty;

    public EquipmentHistoryView()
    {
        InitializeComponent();
        ImageList.ItemsSource = images;
        images.CollectionChanged += (_, _) => { DropHint.Visibility = images.Count == 0 ? Visibility.Visible : Visibility.Collapsed; MarkDirty(); };
        ResetEditor();
    }

    public void AttachDatabase(DatabaseManager manager)
    {
        if (database is not null) database.DatabaseChanged -= DatabaseChanged;
        disposed = false; database = manager; repository = new(manager);
        manager.DatabaseChanged += DatabaseChanged;
        if (manager.CurrentPath is not null) _ = LoadAsync(null, null);
    }
    public void Dispose()
    {
        disposed = true; generation++;
        if (database is not null) database.DatabaseChanged -= DatabaseChanged;
    }
    // DB 경로가 바뀌면 편집 내용과 목록을 새 DB 기준으로 다시 불러온다. 미저장 확인은 경로 변경 쪽에서 이미 거친다.
    void DatabaseChanged(object? sender, EventArgs e) => Dispatcher.Invoke(() =>
    {
        generation++; ResetEditor(); shown = []; HistoryList.ItemsSource = null;
        StartDate.SelectedDate = EndDate.SelectedDate = null;
        _ = LoadAsync(null, null);
    });

    string Status { set => StatusText.Text = value; }
    void ShowError(Exception error)
    {
        Status = error.Message;
        MessageBox.Show(Window.GetWindow(this), error.Message, "장비이력", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
    void SetBusy(bool busy) => SearchBar.IsEnabled = EditorPanel.IsEnabled = ActionPanel.IsEnabled = HistoryList.IsEnabled = !busy;
    void MarkDirty() { if (!loading) dirty = true; }
    void EditorChanged(object sender, EventArgs e) => MarkDirty();
    void DateError(object? sender, DatePickerDateValidationErrorEventArgs e) { e.ThrowException = false; Status = "유효한 날짜를 입력해 주세요."; }

    // ---- 목록 조회 ----
    Task LoadAsync(DateTime? start, DateTime? end, long? select = null) => LoadingTask = LoadCoreAsync(start, end, select);
    async Task LoadCoreAsync(DateTime? start, DateTime? end, long? select)
    {
        if (repository is null) return;
        int mine = ++generation; var repo = repository; SetBusy(true); Status = "장비이력을 불러오는 중입니다…";
        try
        {
            var result = await Task.Run(() => repo.Search(start, end));
            if (disposed || mine != generation) return;
            BindList(result, start, end, select);
        }
        catch (Exception error) { if (!disposed && mine == generation) { shown = []; HistoryList.ItemsSource = null; Status = "장비이력 조회 실패: " + error.Message; } }
        finally { if (!disposed && mine == generation) SetBusy(false); }
    }
    List<HistoryRow> Rows => (HistoryList.ItemsSource as List<HistoryRow>) ?? [];
    void BindList(List<HistoryEntry> result, DateTime? start, DateTime? end, long? select)
    {
        shown = result; shownStart = start; shownEnd = end;
        var rows = result.Select(entry => new HistoryRow(entry)).ToList();
        selecting = true;
        try { HistoryList.ItemsSource = rows; HistoryList.SelectedItem = select is long id ? rows.FirstOrDefault(r => r.Entry.Id == id) : null; }
        finally { selecting = false; }
        string period = start is null && end is null ? "전체 기간"
            : $"{(start.HasValue ? start.Value.ToString("yyyy-MM-dd") : "처음")} ~ {(end.HasValue ? end.Value.ToString("yyyy-MM-dd") : "끝")}";
        Status = result.Count == 0 ? $"{period}에 해당하는 장비이력이 없습니다." : $"{period} · {result.Count}건";
    }

    async void Search(object sender, RoutedEventArgs e)
    {
        try
        {
            DateTime? start = StartDate.SelectedDate?.Date, end = EndDate.SelectedDate?.Date;
            if (start > end) throw new ArgumentException("시작일은 종료일보다 늦을 수 없습니다.");
            if (!ConfirmLeave()) return;
            ResetEditor(); await LoadAsync(start, end);
        }
        catch (Exception error) { ShowError(error); }
    }
    async void ShowAll(object sender, RoutedEventArgs e)
    {
        if (!ConfirmLeave()) return;
        StartDate.SelectedDate = EndDate.SelectedDate = null; ResetEditor(); await LoadAsync(null, null);
    }

    // ---- 선택·편집 ----
    void HistorySelected(object sender, SelectionChangedEventArgs e)
    {
        if (selecting || loading || HistoryList.SelectedItem is not HistoryRow row) return;
        long target = row.Entry.Id;
        if (!ConfirmLeave())
        {
            selecting = true;
            try { HistoryList.SelectedItem = Rows.FirstOrDefault(r => r.Entry.Id == currentId); } finally { selecting = false; }
            return;
        }
        // 미저장 변경을 저장했다면 목록이 새로 만들어졌을 수 있으므로 ID로 다시 찾는다.
        var current = Rows.FirstOrDefault(r => r.Entry.Id == target) ?? row;
        selecting = true;
        try { HistoryList.SelectedItem = current; } finally { selecting = false; }
        ShowEntry(current.Entry);
    }
    void ShowEntry(HistoryEntry entry)
    {
        loading = true;
        try
        {
            currentId = entry.Id;
            EntryDate.SelectedDate = DateTime.ParseExact(entry.Date, EquipmentHistoryRepository.DateFormat, CultureInfo.InvariantCulture);
            ContentBox.Text = entry.Content;
            images.Clear();
            foreach (var name in entry.Images) images.Add(HistoryImageItem.FromStored(name, repository!.ResolvePhoto(name)));
            EditorMode.Text = $"이력 #{entry.Id} 수정 중"; DeleteButton.IsEnabled = true;
        }
        finally { loading = false; dirty = false; }
    }
    void ResetEditor()
    {
        loading = true;
        try
        {
            currentId = null; EntryDate.SelectedDate = DateTime.Today; ContentBox.Text = ""; images.Clear();
            EditorMode.Text = "새 이력"; DeleteButton.IsEnabled = false;
        }
        finally { loading = false; dirty = false; }
    }
    void NewEntry(object sender, RoutedEventArgs e)
    {
        if (!ConfirmLeave()) return;
        selecting = true;
        try { HistoryList.SelectedItem = null; } finally { selecting = false; }
        ResetEditor(); Status = "새 이력을 입력합니다. 저장 버튼을 눌러야 반영됩니다.";
    }

    // 편집 내용을 버리고 마지막으로 저장된 상태로 되돌린다.
    void RevertEditor()
    {
        if (shown.FirstOrDefault(entry => entry.Id == currentId) is { } saved) ShowEntry(saved); else ResetEditor();
    }
    // 저장한 일자가 현재 조회 기간 밖이면 방금 저장한 이력이 보이도록 전체 기간으로 넓힌다.
    (DateTime? Start, DateTime? End) FilterContaining(DateTime date)
    {
        DateTime? start = shownStart, end = shownEnd;
        if ((start.HasValue && date < start.Value.Date) || (end.HasValue && date > end.Value.Date))
        { start = end = null; StartDate.SelectedDate = EndDate.SelectedDate = null; }
        return (start, end);
    }

    // 저장하지 않은 변경이 있으면 저장·버리기·취소를 묻는다. false면 이동·종료를 취소해야 한다.
    public bool ConfirmLeave(string? reason = null)
    {
        if (saving) return false;
        if (!dirty || repository is null) return true;
        bool closing = string.Equals(reason, "프로그램을 종료합니다.", StringComparison.Ordinal);
        string promptReason = reason ?? "저장하지 않은 장비이력 변경 내용이 있습니다.";
        var choice = LeavePrompt?.Invoke(promptReason) ?? PromptLeave(promptReason, closing);
        if (choice == PendingChangesChoice.Cancel) return false;
        if (choice == PendingChangesChoice.Discard) { RevertEditor(); return true; }
        try
        {
            var (date, content, inputs) = ReadEditor();
            long saved = repository.Save(currentId, date, content, inputs);
            currentId = saved; dirty = false;
            var (start, end) = FilterContaining(date);
            var result = repository.Search(start, end);
            BindList(result, start, end, saved);
            if (result.FirstOrDefault(entry => entry.Id == saved) is { } savedEntry) ShowEntry(savedEntry); else ResetEditor();
            return true;
        }
        catch (Exception error)
        {
            Status = error.Message;
            bool discard = DiscardOnSaveFailurePrompt?.Invoke(error.Message) ??
                MessageBox.Show(Window.GetWindow(this),
                    $"{error.Message}\n\n저장하지 않고 미저장 변경 내용을 버린 채 {(closing ? "강제 종료" : "계속")}하시겠습니까?",
                    "장비이력 저장 실패", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
            if (!discard) return false;
            RevertEditor();
            return true;
        }
    }
    PendingChangesChoice PromptLeave(string reason, bool closing)
    {
        var choice = PendingChangesChoice.Cancel;
        var dialog = new Window { Owner = Window.GetWindow(this), Title = "장비이력 변경 내용", Width = 500, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = $"{reason}\n저장하지 않은 변경 내용을 어떻게 처리할까요?", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) });
        var options = closing
            ? new[] { ("저장 후 종료", PendingChangesChoice.Save), ("저장하지 않고 강제 종료", PendingChangesChoice.Discard), ("돌아가기 (종료 취소)", PendingChangesChoice.Cancel) }
            : new[] { ("저장 후 계속", PendingChangesChoice.Save), ("저장하지 않고 버리고 계속", PendingChangesChoice.Discard), ("돌아가기 (작업 취소)", PendingChangesChoice.Cancel) };
        foreach (var (label, value) in options)
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 4, 0, 0), Padding = new Thickness(12, 8, 12, 8) };
            if (value == PendingChangesChoice.Save) button.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
            else if (value == PendingChangesChoice.Discard) button.SetResourceReference(StyleProperty, "DangerButtonStyle");
            button.Click += (_, _) => { choice = value; dialog.DialogResult = true; }; panel.Children.Add(button);
        }
        dialog.Content = panel; dialog.ShowDialog(); return choice;
    }
    (DateTime Date, string Content, List<HistoryImageInput> Images) ReadEditor()
    {
        if (EntryDate.IsLoaded)
        {
            if (string.IsNullOrWhiteSpace(EntryDate.Text)) throw new ArgumentException("일자를 선택해 주세요.");
            if (!DateTime.TryParse(EntryDate.Text, CultureInfo.CurrentCulture, DateTimeStyles.None, out _))
                throw new ArgumentException("유효한 날짜를 입력해 주세요.");
        }
        if (EntryDate.SelectedDate is not DateTime date) throw new ArgumentException("일자를 선택해 주세요.");
        return (date.Date, ContentBox.Text, images.Select(i => new HistoryImageInput(i.StoredName, i.SourcePath)).ToList());
    }

    // ---- 저장·삭제 ----
    void SaveClick(object sender, RoutedEventArgs e) => OperationTask = SaveAsync();
    async Task SaveAsync()
    {
        if (saving || repository is null) return;
        try
        {
            var (date, content, inputs) = ReadEditor(); var repo = repository; long? id = currentId;
            saving = true; SetBusy(true); Status = "저장 중입니다…";
            long saved = await Task.Run(() => repo.Save(id, date, content, inputs));
            currentId = saved; dirty = false;
            // 저장한 일자가 현재 조회 기간 밖이면 방금 저장한 이력이 보이도록 전체 기간으로 다시 조회한다.
            var (start, end) = FilterContaining(date);
            var result = await Task.Run(() => repo.Search(start, end));
            BindList(result, start, end, saved);
            if (result.FirstOrDefault(entry => entry.Id == saved) is { } savedEntry) ShowEntry(savedEntry);
            Status = $"장비이력을 저장했습니다. · {result.Count}건";
        }
        catch (Exception error) { ShowError(error); }
        finally { saving = false; SetBusy(false); }
    }
    void DeleteClick(object sender, RoutedEventArgs e) => OperationTask = DeleteAsync();
    async Task DeleteAsync()
    {
        if (saving || currentId is not long id || repository is null) return;
        if (MessageBox.Show(Window.GetWindow(this), "선택한 장비이력을 삭제하시겠습니까?\n첨부했던 이미지 파일은 photo 폴더에 그대로 남습니다.", "장비이력 삭제",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            var repo = repository; saving = true; SetBusy(true); Status = "삭제 중입니다…";
            await Task.Run(() => repo.Delete(id));
            ResetEditor();
            var result = await Task.Run(() => repo.Search(shownStart, shownEnd));
            BindList(result, shownStart, shownEnd, null);
            Status = $"장비이력을 삭제했습니다. · {result.Count}건";
        }
        catch (Exception error) { ShowError(error); }
        finally { saving = false; SetBusy(false); }
    }

    // ---- 이미지 첨부 ----
    void AddImageClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "첨부할 이미지 선택", Multiselect = true, Filter = "이미지 파일|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff|모든 파일|*.*" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) AddImages(dialog.FileNames);
    }
    static bool HasFiles(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.FileDrop);
    // 파일을 끌어 올 때만 가로채고, 텍스트 끌어놓기는 입력 상자가 그대로 처리한다.
    void EditorDragOver(object sender, DragEventArgs e)
    {
        if (!HasFiles(e)) return;
        e.Effects = DragDropEffects.Copy; e.Handled = true;
    }
    void EditorDrop(object sender, DragEventArgs e)
    {
        if (!HasFiles(e)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) AddImages(files);
        e.Handled = true;
    }
    void AddImages(IEnumerable<string> paths)
    {
        int added = 0; var skipped = new List<string>();
        foreach (var path in paths)
        {
            string name = Path.GetFileName(path);
            try
            {
                var full = Path.GetFullPath(path);
                if (!File.Exists(full)) { skipped.Add($"{name}(파일이 아님)"); continue; }
                if (!EquipmentHistoryRepository.IsImageFile(full)) { skipped.Add($"{name}(지원하지 않는 형식)"); continue; }
                if (images.Any(i => string.Equals(i.FullPath, full, StringComparison.OrdinalIgnoreCase))) { skipped.Add($"{name}(이미 첨부됨)"); continue; }
                var item = HistoryImageItem.FromSource(full);
                if (item.Thumbnail is null) { skipped.Add($"{name}(읽을 수 없는 이미지)"); continue; }
                images.Add(item); added++;
            }
            catch (Exception) { skipped.Add($"{name}(오류)"); }
        }
        Status = (added > 0 ? $"이미지 {added}개를 첨부했습니다. 저장하면 photo 폴더에 보관됩니다." : "첨부된 이미지가 없습니다.")
            + (skipped.Count > 0 ? " 제외: " + string.Join(", ", skipped) : "");
    }
    void RemoveImage(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is HistoryImageItem item) images.Remove(item);
    }
    void OpenImage(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || ((FrameworkElement)sender).DataContext is not HistoryImageItem item) return;
        try
        {
            if (item.FullPath.Length == 0 || !EquipmentHistoryRepository.IsImageFile(item.FullPath) || !File.Exists(item.FullPath))
                throw new FileNotFoundException("이미지 파일을 찾을 수 없거나 열 수 없는 파일입니다.", item.FullPath);
            Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
        }
        catch (Exception error) { Status = "이미지를 열지 못했습니다: " + error.Message; }
    }

    // ---- Excel 내보내기 ----
    void Export(object sender, RoutedEventArgs e) => OperationTask = ExportAsync();
    async Task ExportAsync()
    {
        if (saving) return;
        if (shown.Count == 0) { Status = "내보낼 장비이력이 없습니다. 먼저 조회해 주세요."; return; }
        try
        {
            var dialog = new SaveFileDialog { Filter = "Excel 통합 문서 (*.xlsx)|*.xlsx", DefaultExt = ".xlsx", AddExtension = true, FileName = $"장비이력_{DateTime.Now:yyyyMMdd}.xlsx", OverwritePrompt = true };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            var snapshot = shown.ToList(); var file = dialog.FileName;
            saving = true; SetBusy(true); Status = "Excel 파일을 만드는 중입니다…";
            await Task.Run(() => EquipmentHistoryExcelExporter.Export(file, snapshot));
            Status = $"{snapshot.Count}건을 Excel로 내보냈습니다. DB 데이터는 변경되지 않았습니다.";
        }
        catch (Exception error) { ShowError(error); }
        finally { saving = false; SetBusy(false); }
    }
}
