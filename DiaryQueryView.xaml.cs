using System.Data;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace Dynamo;

public enum PendingChangesChoice { Save, Discard, Cancel }

public partial class DiaryQueryView : UserControl, IDisposable
{
    DatabaseManager? database;
    DatabaseSettings? settings;
    bool changingConditions;
    long? acceptedField, queriedField;
    DateTime? acceptedStart, acceptedEnd;
    DateTime queriedStart, queriedEnd;
    readonly Dictionary<DataGridColumn, FieldDefinition?> columnFields = [];
    readonly DataGridAutoFit columnAutoFit;
    readonly HashSet<DataGridColumn> countedColumns = [];
    readonly DependencyPropertyDescriptor columnVisibility = DependencyPropertyDescriptor.FromProperty(DataGridColumn.VisibilityProperty, typeof(DataGridColumn));
    bool trackingColumnCounts;
    public DiaryQueryViewModel? Model { get; private set; }
    // The same decision path is used by controls and integration tests.
    public Func<string, int, PendingChangesChoice>? PendingChangesPrompt { get; set; }
    public Func<string, bool>? DiscardOnSaveFailurePrompt { get; set; }
    public Func<int, bool>? SaveConfirmation { get; set; }
    public DiaryQueryView()
    {
        InitializeComponent();
        GridHorizontalScroll.Enable(QueryGrid); // 열이 많으면 Shift+휠로도 가로 이동
        QueryGrid.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler(HeaderFilterClick));
        columnAutoFit = new(QueryGrid, () => !queryLoading);
        QueryGrid.Columns.CollectionChanged += (_, _) => TrackVisibleColumnCount();
        Loaded += (_, _) => StartColumnCounting();
        Unloaded += (_, _) => StopColumnCounting();
        StartColumnCounting();
        QueryGrid.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy,
            (_, e) => { CopyToClipboard(); e.Handled = true; },
            (_, e) => { e.CanExecute = QueryGrid.SelectedCells.Any(cell => cell.Column.Visibility == Visibility.Visible); e.Handled = true; }));
    }
    public void AttachDatabase(DatabaseManager manager, DatabaseSettings userSettings)
    {
        Dispose(); database = manager; settings = userSettings;
        StartColumnCounting();
        loadedSignature = null;
        Model = new(new DiaryRepository(manager), userSettings); DataContext = Model;
        manager.DatabaseChanged += DatabaseChanged; userSettings.Changed += SettingsChanged;
        manager.FieldDeleting += FieldDeleting; manager.FieldDeleted += FieldDeleted;
        RefreshAccess(); if (manager.CurrentPath is not null) RefreshDatabase();
    }
    public void Dispose()
    {
        CancelQuery();
        StopColumnCounting();
        if (database is not null) { database.DatabaseChanged -= DatabaseChanged; database.FieldDeleting -= FieldDeleting; database.FieldDeleted -= FieldDeleted; }
        if (settings is not null) settings.Changed -= SettingsChanged;
    }
    void DatabaseChanged(object? sender, EventArgs e) => Dispatcher.Invoke(RefreshDatabase);
    void SettingsChanged(object? sender, EventArgs e) => Dispatcher.Invoke(RefreshAccess);
    public void RefreshAccess()
    {
        try
        {
            bool allowed = settings?.AllowQueryEditing == true;
            QueryGrid.IsReadOnly = !allowed; SaveChangesButton.IsEnabled = allowed && Model?.Result is not null;
            AccessLabel.Text = allowed ? "수정 허용 ON" : "읽기 전용 · 수정 허용 OFF";
        }
        catch (Exception error) { QueryGrid.IsReadOnly = true; SaveChangesButton.IsEnabled = false; if (Model is not null) Model.Status = error.Message; }
    }
    public void RefreshDatabase()
    {
        if (Model is null) return;
        changingConditions = true;
        try
        {
            Model.Clear(); QueryGrid.Columns.Clear(); columnFields.Clear(); queriedField = null;
            UpdateVisibleColumnCount();
            CancelQuery(); columnFilters.Clear(); sortField = null; lastApplied = null;
            Model.LoadDefinitions(); DateField.ItemsSource = Model.DateFields;
            SearchField.ItemsSource = Model.SearchFields; SearchField.SelectedIndex = -1;
            SearchOperator.ItemsSource = null; SearchValue.Clear(); SearchUpper.Clear();
            StatisticsField.ItemsSource = Model.SearchFields.Where(f => f.Kind == FieldKind.Number).ToList();
            StatisticsField.SelectedIndex = StatisticsField.Items.Count > 0 ? 0 : -1;
            DateField.SelectedItem = Model.DateFields.FirstOrDefault(f => f.Id == acceptedField) ?? Model.DateFields.FirstOrDefault();
            StartDate.SelectedDate ??= new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            EndDate.SelectedDate ??= DateTime.Today;
            AcceptConditions();
            if (acceptedField is not null) ScheduleQuery(false);
            else Model.Status = "활성 날짜형 항목이 없습니다. 시험일지 작성의 항목 관리에서 날짜형 항목을 추가해 주세요.";
        }
        catch (Exception error) { Model.Status = "조회 실패: " + error.Message; }
        finally { changingConditions = false; RefreshAccess(); }
    }
    public void RefreshWhenActivated()
    {
        // Attachment already performs the initial query; activation must not enqueue it again.
        try
        {
            if (database?.CurrentPath is not null && Model?.IsDirty != true && QueryTask.IsCompleted && loadedSignature != DatabaseSignature())
            { RefreshMetadata(); ScheduleQuery(false, force: true); }
        }
        catch (Exception error) { if (Model is not null) Model.Status = "조회 준비 실패: " + error.Message; }
    }
    void AcceptConditions()
    {
        acceptedField = (DateField.SelectedItem as FieldDefinition)?.Id; acceptedStart = StartDate.SelectedDate; acceptedEnd = EndDate.SelectedDate;
    }
    void ConditionsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (changingConditions || Model is null) return;
        ConditionsEdited();
    }
    void DateError(object? sender, DatePickerDateValidationErrorEventArgs e)
    { e.ThrowException = false; CancelQuery(); if (Model is not null) Model.Status = "유효한 날짜를 입력해 주세요. 기존 결과를 유지합니다."; }
    void ShowError(Exception error)
    {
        if (Model is not null) Model.Status = error.Message;
        MessageBox.Show(Window.GetWindow(this), error.Message, "시험일지 조회", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
    void Run(Action action) { try { action(); } catch (Exception error) { ShowError(error); } }
    bool Commit() => QueryGrid.CommitEdit(DataGridEditingUnit.Cell, true) && QueryGrid.CommitEdit(DataGridEditingUnit.Row, true);
    public void ExecuteQuery(long fieldId, DateTime start, DateTime end)
    {
        CancelQuery();
        changingConditions = true;
        try { DateField.SelectedItem = Model!.DateFields.FirstOrDefault(f => f.Id == fieldId); StartDate.SelectedDate = start; EndDate.SelectedDate = end; }
        finally { changingConditions = false; }
        var options = ReadOptions();
        Model!.Apply(Model.Fetch(options, (StatisticsField.SelectedItem as FieldDefinition)?.Id), start, end);
        Applied(options); BuildColumns(); RefreshAccess();
    }
    void Search(object sender, RoutedEventArgs e)
    {
        if (PrepareConditions()) ScheduleQuery(false, force: true);
    }
    public void BuildColumns(bool autoFit = true)
    {
        // An unopened tab can still have DisplayIndex=-1; use its collection order until measured.
        var layout = columnFields.ToDictionary(pair => pair.Value?.Id ?? 0, pair =>
            (pair.Key.Width, DisplayIndex: pair.Key.DisplayIndex >= 0 ? pair.Key.DisplayIndex : QueryGrid.Columns.IndexOf(pair.Key)));
        QueryGrid.Columns.Clear(); columnFields.Clear(); UpdateVisibleColumnCount(); if (Model?.Result is null) return;
        var hidden = settings!.HiddenQueryFields(Model.Result.DatabasePath);
        var id = new DataGridTextColumn { Header = "Id", Binding = new Binding("[_id]"), SortMemberPath = "_id", IsReadOnly = true, Width = DataGridLength.Auto, Visibility = hidden.Contains(0) ? Visibility.Collapsed : Visibility.Visible };
        UiTheme.StyleColumn(id, FieldKind.Number);
        QueryGrid.Columns.Add(id); columnFields[id] = null;
        var dateFields = Model.Result.Fields.Where(f => f.Kind == FieldKind.Date).ToList();
        foreach (var field in Model.Result.Fields)
        {
            var column = FieldEditors.CreateColumn(field, dateFields);
            column.Width = DataGridLength.Auto; column.Visibility = hidden.Contains(field.Id) ? Visibility.Collapsed : Visibility.Visible;
            var style = new Style(typeof(DataGridCell), column.CellStyle);
            var highlight = new DataTrigger { Value = true };
            // A MultiBinding supplies both the row and the current cell value so each edit re-evaluates the highlight.
            var multi = new MultiBinding { Converter = new ModifiedCellConverter(field.ColumnName) };
            multi.Bindings.Add(new Binding()); multi.Bindings.Add(new Binding("[" + field.ColumnName + "]"));
            highlight.Binding = multi; highlight.Setters.Add(new Setter(DataGridCell.BackgroundProperty, UiTheme.Brush("ModifiedCellBrush")));
            highlight.Setters.Add(new Setter(DataGridCell.ForegroundProperty, UiTheme.Brush("TextBrush"))); style.Triggers.Add(highlight); column.CellStyle = style;
            FieldEditors.AddErrorPresentation(style, field, dateFields);
            QueryGrid.Columns.Add(column); columnFields[column] = field;
        }
        foreach (var (column, field) in columnFields)
        {
            long key = field?.Id ?? 0;
            if (layout.TryGetValue(key, out var saved)) column.Width = saved.Width;
            ConfigureHeader(column, field);
        }
        foreach (var pair in columnFields.OrderBy(p => layout.TryGetValue(p.Value?.Id ?? 0, out var saved) ? saved.DisplayIndex : int.MaxValue))
            if (layout.TryGetValue(pair.Value?.Id ?? 0, out var saved)) pair.Key.DisplayIndex = Math.Min(saved.DisplayIndex, QueryGrid.Columns.Count - 1);
        UpdateVisibleColumnCount();
        if (autoFit) columnAutoFit.Request();
    }
    sealed class ModifiedCellConverter(string column) : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) => values[0] is DataRowView row && DiaryQueryResult.CellChanged(row.Row, column);
        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
    public void SetVisibleFields(IEnumerable<long> visibleIds)
    {
        if (Model?.Result is null) return;
        var visible = visibleIds.ToHashSet();
        settings!.SaveHiddenQueryFields(Model.Result.DatabasePath, Model.Result.Fields.Select(f => f.Id).Prepend(0L).Where(id => !visible.Contains(id)));
        foreach (var (column, field) in columnFields) column.Visibility = visible.Contains(field?.Id ?? 0) ? Visibility.Visible : Visibility.Collapsed;
        UpdateVisibleColumnCount();
        columnAutoFit.Request();
    }
    void StartColumnCounting() { trackingColumnCounts = true; TrackVisibleColumnCount(); }
    void StopColumnCounting()
    {
        trackingColumnCounts = false;
        foreach (var column in countedColumns) columnVisibility.RemoveValueChanged(column, ColumnVisibilityChanged);
        countedColumns.Clear();
    }
    void TrackVisibleColumnCount()
    {
        foreach (var removed in countedColumns.Where(c => !QueryGrid.Columns.Contains(c)).ToArray())
        { columnVisibility.RemoveValueChanged(removed, ColumnVisibilityChanged); countedColumns.Remove(removed); }
        if (trackingColumnCounts)
            foreach (var column in QueryGrid.Columns)
                if (countedColumns.Add(column)) columnVisibility.AddValueChanged(column, ColumnVisibilityChanged);
        UpdateVisibleColumnCount();
    }
    void ColumnVisibilityChanged(object? sender, EventArgs e) => UpdateVisibleColumnCount();
    void UpdateVisibleColumnCount() => ChooseColumnsButton.Content = $"표시 열 선택 ({QueryGrid.Columns.Count(c => c.Visibility == Visibility.Visible)}/{QueryGrid.Columns.Count})";
    void ChooseColumns(object sender, RoutedEventArgs e)
    {
        if (Model?.Result is null || !Commit()) return;
        var panel = new StackPanel { Margin = new Thickness(16) }; var boxes = new List<(long Id, CheckBox Box)>();
        foreach (var column in QueryGrid.Columns.OrderBy(c => c.DisplayIndex))
        {
            var box = new CheckBox { Content = columnFields[column]?.Name ?? "Id", IsChecked = column.Visibility == Visibility.Visible, Margin = new Thickness(0, 4, 0, 4) };
            boxes.Add((columnFields[column]?.Id ?? 0, box)); panel.Children.Add(box);
        }
        var dialog = new Window { Owner = Window.GetWindow(this), Title = "표시 열 선택", Width = 340, Height = 420, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var apply = new Button { Content = "적용", Margin = new Thickness(0, 14, 0, 0), Padding = new Thickness(12, 8, 12, 8) };
        apply.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
        apply.Click += (_, _) => Run(() => { SetVisibleFields(boxes.Where(x => x.Box.IsChecked == true).Select(x => x.Id)); dialog.DialogResult = true; });
        panel.Children.Add(apply); dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; dialog.ShowDialog();
    }
    public List<DiaryExportColumn> VisibleColumns() => QueryGrid.Columns.Where(c => c.Visibility == Visibility.Visible).OrderBy(c => c.DisplayIndex)
        .Select(c => new DiaryExportColumn(columnFields[c]?.ColumnName ?? "_id", columnFields[c]?.Name ?? "Id", columnFields[c]?.Kind ?? FieldKind.Number)).ToList();
    static string DisplayValue(DataRowView row, string key)
    {
        var value = row[key]; if (value is DBNull) return "";
        return value is bool flag ? flag ? "TRUE" : "FALSE" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    }
    public string CopySelectionText()
    {
        var selected = QueryGrid.SelectedCells.Where(c => c.Item is DataRowView && c.Column.Visibility == Visibility.Visible).ToList();
        if (selected.Count == 0) return "";
        var columns = QueryGrid.Columns.Where(c => c.Visibility == Visibility.Visible && c.DisplayIndex >= selected.Min(s => s.Column.DisplayIndex) && c.DisplayIndex <= selected.Max(s => s.Column.DisplayIndex)).OrderBy(c => c.DisplayIndex).ToList();
        var rows = QueryGrid.Items.OfType<DataRowView>().Where(r => selected.Any(s => s.Item == r));
        return DiaryClipboard.Write(rows.Select(row => columns.Select(column => selected.Any(s => s.Item == row && s.Column == column) ? DisplayValue(row, columnFields[column]?.ColumnName ?? "_id") : "")));
    }
    void GridKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.C || !Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        if (e.OriginalSource is TextBoxBase) return;
        e.Handled = true; CopyToClipboard();
    }
    void CopyToClipboard() => Run(() => { if (!Commit()) return; var text = CopySelectionText(); if (text.Length > 0) Clipboard.SetText(text); });
    bool exporting;
    async void Export(object sender, RoutedEventArgs e)
    {
        if (exporting) return;
        await QueryTask;
        try
        {
            if (!Commit() || Model?.Result is null) return;
            var dialog = new SaveFileDialog { Filter = "Excel 통합 문서 (*.xlsx)|*.xlsx", DefaultExt = ".xlsx", AddExtension = true, FileName = $"시험일지_{queriedStart:yyyyMMdd}_{queriedEnd:yyyyMMdd}.xlsx", OverwritePrompt = true };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            // UI 요소와 DataTable은 UI 스레드에서 읽고, 파일 생성만 백그라운드에서 실행한다.
            // 작업 스레드가 셀 값을 읽는 동안 변경 취소·저장이 같은 테이블을 바꾸지 않도록 값을 복사해 둔다.
            var source = QueryGrid.Items.OfType<DataRowView>().Select(r => r.Row).ToList();
            var snapshotTable = source.Count > 0 ? source[0].Table!.Clone() : new System.Data.DataTable();
            foreach (var row in source) snapshotTable.ImportRow(row);
            var rows = snapshotTable.Rows.Cast<System.Data.DataRow>().ToList();
            var columns = VisibleColumns(); var file = dialog.FileName;
            exporting = true; QueryGrid.IsEnabled = false; Model.Status = "Excel 파일을 만드는 중입니다…";
            await Task.Run(() => DiaryExcelExporter.Export(file, rows, columns));
            Model.Status = $"{Model.Count}건을 Excel로 내보냈습니다. DB 데이터는 변경되지 않았습니다.";
        }
        catch (Exception error) { ShowError(error); }
        finally { exporting = false; QueryGrid.IsEnabled = true; }
    }
    void CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit || !columnFields.TryGetValue(e.Column, out var field) || field is null || e.EditingElement is not TextBox box) return;
        try { box.Text = DiaryValue.Normalize(field, box.Text, false); }
        catch (Exception error) { e.Cancel = true; Model!.Status = error.Message; box.ToolTip = error.Message; }
    }
    public bool SaveWithConfirmation(bool alreadyConfirmed = false)
    {
        if (!Commit()) { Model!.Status = "편집 중인 셀의 입력 오류를 수정해 주세요."; return false; }
        if (Model?.IsDirty != true) return true;
        if (!alreadyConfirmed && !(SaveConfirmation?.Invoke(Model.ChangedRowCount) ?? MessageBox.Show(Window.GetWindow(this), $"수정된 {Model.ChangedRowCount}행을 저장하고 이력을 기록하시겠습니까?", "변경사항 저장", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)) return false;
        try
        {
            int count = Model.Save();
            statisticsKey = null;
            if (lastApplied is not null) ScheduleQuery(false, force: true);
            Model.Status = $"{count}행의 변경 내용과 수정 이력을 저장했습니다."; return true;
        }
        catch (Exception error) { ShowError(error); return false; }
    }
    void SaveChanges(object sender, RoutedEventArgs e) => SaveWithConfirmation();
    public bool ResolvePendingChanges(string reason)
    {
        bool committed = Commit();
        if (committed && Model?.IsDirty != true) return true;
        bool closing = string.Equals(reason, "프로그램을 종료합니다.", StringComparison.Ordinal);
        var choice = PendingChangesPrompt?.Invoke(reason, Math.Max(1, Model?.ChangedRowCount ?? 0)) ?? Prompt(reason, Math.Max(1, Model?.ChangedRowCount ?? 0));
        if (choice == PendingChangesChoice.Cancel) return false;
        if (choice == PendingChangesChoice.Save)
        {
            string? errorMessage = null;
            if (!committed) errorMessage = "편집 중인 셀의 입력 오류가 있어 저장할 수 없습니다.";
            else
            {
                try
                {
                    int count = Model!.Save();
                    statisticsKey = null;
                    if (lastApplied is not null) ScheduleQuery(false, force: true);
                    Model.Status = $"{count}행의 변경 내용과 수정 이력을 저장했습니다.";
                    return true;
                }
                catch (Exception error) { errorMessage = error.Message; }
            }
            if (Model is not null) Model.Status = errorMessage;
            if (PendingChangesPrompt is not null && DiscardOnSaveFailurePrompt is null)
            {
                ShowError(new InvalidOperationException(errorMessage));
                return false;
            }
            bool discard = DiscardOnSaveFailurePrompt?.Invoke(errorMessage) ??
                MessageBox.Show(Window.GetWindow(this),
                    $"{errorMessage}\n\n저장하지 않고 수정 내용을 버린 채 {(closing ? "강제 종료" : "계속")}하시겠습니까?",
                    "시험일지 조회 저장 실패", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
            if (!discard) return false;
        }
        QueryGrid.CancelEdit(DataGridEditingUnit.Cell); QueryGrid.CancelEdit(DataGridEditingUnit.Row); Model?.Discard(); QueryGrid.Items.Refresh(); return true;
    }
    public bool TrySetEditingAllowed(bool allowed)
    {
        if (!allowed && !ResolvePendingChanges("조회 데이터 수정 허용을 OFF로 전환합니다.")) return false;
        settings!.SetAllowQueryEditing(allowed); return true;
    }
    PendingChangesChoice Prompt(string reason, int count)
    {
        var choice = PendingChangesChoice.Cancel;
        bool closing = string.Equals(reason, "프로그램을 종료합니다.", StringComparison.Ordinal);
        var dialog = new Window { Owner = Window.GetWindow(this), Title = "미저장 변경사항", Width = 500, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = $"{reason}\n수정 중인 {count}행을 어떻게 처리할까요?", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) });
        var options = closing
            ? new[] { ("저장 후 종료", PendingChangesChoice.Save), ("저장하지 않고 강제 종료", PendingChangesChoice.Discard), ("돌아가기 (종료 취소)", PendingChangesChoice.Cancel) }
            : new[] { ("저장 후 계속", PendingChangesChoice.Save), ("변경 취소 후 계속", PendingChangesChoice.Discard), ("돌아가기 (작업 취소)", PendingChangesChoice.Cancel) };
        foreach (var (label, value) in options)
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 4, 0, 0), Padding = new Thickness(12, 8, 12, 8) };
            if (value == PendingChangesChoice.Save) button.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
            else if (value == PendingChangesChoice.Discard) button.SetResourceReference(StyleProperty, "DangerButtonStyle");
            button.Click += (_, _) => { choice = value; dialog.DialogResult = true; }; panel.Children.Add(button);
        }
        dialog.Content = panel; dialog.ShowDialog(); return choice;
    }
}
