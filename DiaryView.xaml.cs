using System.Data;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Dynamo;

public partial class DiaryView : UserControl, IDisposable
{
    DatabaseManager? database;
    DiaryRepository? repository;
    int loadGeneration;
    bool disposed, rowHeaderSelection, deleting, saving;
    DispatcherOperation? pendingScroll;
    bool scrollOnActivation;
    readonly DataGridAutoFit columnAutoFit;
    public Task LoadingTask { get; private set; } = Task.CompletedTask;
    public bool IsLoading { get; private set; }
    public Func<int, int, bool>? DeleteConfirmation { get; set; }
    public Func<string, PendingChangesChoice>? LeavePrompt { get; set; }
    public Func<string, bool>? DiscardOnSaveFailurePrompt { get; set; }
    public DiaryViewModel? Model { get; private set; }
    public DiaryView()
    {
        InitializeComponent();
        columnAutoFit = new(DiaryGrid, () => !disposed && !IsLoading);
        EntryStartDate.SelectedDate = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        EntryEndDate.SelectedDate = DateTime.Today;
        Loaded += (_, _) => ScheduleScrollToLast();
        IsVisibleChanged += (_, _) => { if (IsVisible) { scrollOnActivation = true; ScheduleScrollToLast(); } };
    }
    public void AttachDatabase(DatabaseManager manager)
    {
        Dispose(); disposed = false; database = manager; repository = new(manager); Model = new(repository, sessionVisibilityOnly: true); DataContext = Model;
        manager.DatabaseChanged += DatabaseChanged;
        manager.FieldDeleted += FieldDeleted;
        if (manager.CurrentPath is not null) RefreshAsync(reset: true);
    }
    public void Dispose()
    {
        disposed = true; loadGeneration++; pendingScroll?.Abort(); columnAutoFit.Cancel();
        if (database is not null) { database.DatabaseChanged -= DatabaseChanged; database.FieldDeleted -= FieldDeleted; }
    }
    void FieldDeleted(object? sender, FieldDeletedEventArgs e) => Dispatcher.Invoke(() =>
    {
        if (!string.Equals(database?.CurrentPath,e.Plan.DatabasePath,StringComparison.OrdinalIgnoreCase)) return;
        loadGeneration++; pendingScroll?.Abort(); columnAutoFit.Cancel();
        IsLoading = false; DiaryActions.IsEnabled = DateActions.IsEnabled = DiaryGrid.IsEnabled = true;
        Model!.RefreshAfterFieldDeletion(e.Plan.FieldId); BuildColumns();
        EntryDateField.SelectedItem = Model.DateFields.FirstOrDefault(f => f.Id == Model.EntryRequest.DateFieldId);
        scrollOnActivation = true; ScheduleScrollToLast();
    });
    void DatabaseChanged(object? sender, EventArgs e) => Dispatcher.Invoke(() =>
    {
        Model!.Clear(); DiaryGrid.Columns.Clear(); RefreshAsync(reset: true);
    });
    public Task RefreshAsync(bool reset = false, DiaryEntryRequest? request = null)
    { return LoadingTask = LoadAsync(request ?? (reset ? new DiaryEntryRequest() : Model!.EntryRequest)); }
    async Task LoadAsync(DiaryEntryRequest request)
    {
        int generation = ++loadGeneration; var model = Model!; var source = repository!;
        string? expectedPath = database?.CurrentPath;
        IsLoading = true; DiaryActions.IsEnabled = DateActions.IsEnabled = DiaryGrid.IsEnabled = false;
        columnAutoFit.Cancel();
        model.Status = "시험일지를 불러오는 중입니다…";
        try
        {
            var snapshot = await Task.Run(() => source.LoadEntry(request));
            await Dispatcher.InvokeAsync(() =>
            {
                if (disposed || generation != loadGeneration || !ReferenceEquals(model, Model) ||
                    !string.Equals(snapshot.DatabasePath, expectedPath, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(database?.CurrentPath, expectedPath, StringComparison.OrdinalIgnoreCase)) return;
                model.ApplyEntrySnapshot(snapshot); BuildColumns();
                EntryDateField.SelectedItem = model.DateFields.FirstOrDefault(f => f.Id == model.EntryRequest.DateFieldId);
                scrollOnActivation = true;
            });
        }
        catch (Exception error)
        {
            await Dispatcher.InvokeAsync(() => { if (!disposed && generation == loadGeneration) model.Status = "시험일지 조회 실패: " + error.Message; });
        }
        finally
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (!disposed && generation == loadGeneration)
                {
                    IsLoading = false; DiaryActions.IsEnabled = DateActions.IsEnabled = DiaryGrid.IsEnabled = true;
                    ScheduleScrollToLast();
                    columnAutoFit.Resume();
                }
            });
        }
    }
    void ScheduleScrollToLast()
    {
        if (disposed || IsLoading || !IsVisible || !scrollOnActivation) return;
        pendingScroll?.Abort();
        pendingScroll = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (disposed || IsLoading || !IsVisible || !scrollOnActivation) return;
            scrollOnActivation = false;
            if (DiaryGrid.Items.Count > 0) DiaryGrid.ScrollIntoView(DiaryGrid.Items[DiaryGrid.Items.Count - 1]);
        }));
    }
    public void BuildColumns()
    {
        DiaryGrid.Columns.Clear();
        var idColumn = new DataGridTextColumn { Header = "ID", Binding = new Binding("[_id]"), SortMemberPath = "_id", IsReadOnly = true, Width = DataGridLength.Auto };
        UiTheme.StyleColumn(idColumn, FieldKind.Number); DiaryGrid.Columns.Add(idColumn);
        var dateFields = Model!.PersistedDateFields;
        foreach (var field in Model!.ActiveFields)
        {
            var column = FieldEditors.CreateColumn(field, dateFields); // 이름과 필수(*) 표시는 FieldHeaderTemplate이 그린다.
            column.Width = DataGridLength.Auto; column.SortMemberPath = field.ColumnName;
            DiaryGrid.Columns.Add(column);
        }
        columnAutoFit.Request();
    }
    void ShowError(Exception error)
    {
        if (Model is not null) Model.Status = error.Message;
        MessageBox.Show(Window.GetWindow(this), error.Message, "시험일지", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
    void Perform(Action action) { try { action(); } catch (Exception error) { ShowError(error); } }
    bool CommitEdits() => DiaryGrid.CommitEdit(DataGridEditingUnit.Cell, true) && DiaryGrid.CommitEdit(DataGridEditingUnit.Row, true);
    bool EnsureCommit()
    {
        if (IsLoading) return false;
        if (CommitEdits()) return true;
        if (Model is not null) Model.Status = "편집 중인 셀의 입력 오류를 먼저 수정해 주세요.";
        return false;
    }
    public bool ConfirmLeave(string? reason = null)
    {
        if (saving) return false; // 저장 중에는 화면 이동·경로 변경을 허용하지 않는다.
        if (IsLoading) return true;
        bool committed = CommitEdits();
        if (committed && Model?.IsDirty != true) return true;
        bool closing = string.Equals(reason, "프로그램을 종료합니다.", StringComparison.Ordinal);
        string promptReason = reason ?? "저장하지 않은 시험일지 변경 내용이 있습니다.";
        var choice = LeavePrompt?.Invoke(promptReason) ?? PromptLeave(promptReason, closing, !committed);
        if (choice == PendingChangesChoice.Cancel) return false;
        if (choice == PendingChangesChoice.Discard) { DiscardGridChanges(); return true; }
        if (!committed) return HandleLeaveSaveFailure("편집 중인 셀의 입력 오류가 있어 저장할 수 없습니다.", closing);
        try { Model!.Save(); BuildColumns(); return true; }
        catch (Exception error) { return HandleLeaveSaveFailure(error.Message, closing); }
    }
    void DiscardGridChanges()
    {
        DiaryGrid.CancelEdit(DataGridEditingUnit.Cell);
        DiaryGrid.CancelEdit(DataGridEditingUnit.Row);
        Model?.Discard();
        DiaryGrid.Items.Refresh();
    }
    bool HandleLeaveSaveFailure(string errorMessage, bool closing)
    {
        if (Model is not null) Model.Status = errorMessage;
        bool discard = DiscardOnSaveFailurePrompt?.Invoke(errorMessage) ??
            MessageBox.Show(Window.GetWindow(this),
                $"{errorMessage}\n\n저장하지 않고 미저장(빈) 변경 내용을 버린 채 {(closing ? "강제 종료" : "계속")}하시겠습니까?",
                "시험일지 저장 실패", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        if (!discard) return false;
        DiscardGridChanges();
        return true;
    }
    PendingChangesChoice PromptLeave(string reason, bool closing, bool hasUncommittedError)
    {
        var choice = PendingChangesChoice.Cancel;
        var dialog = new Window { Owner = Window.GetWindow(this), Title = "미저장 변경사항", Width = 500, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        var panel = new StackPanel { Margin = new Thickness(20) };
        string detail = hasUncommittedError ? "편집 중인 입력 오류가 있습니다. 어떻게 처리할까요?" : "저장하지 않은 변경 내용을 어떻게 처리할까요?";
        panel.Children.Add(new TextBlock { Text = $"{reason}\n{detail}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) });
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
    void ManageFields(object sender, RoutedEventArgs e)
    {
        if (!ConfirmLeave() || Model is null) return;
        // Refresh after the explicit save/discard choice so metadata edits never lose an unacknowledged draft.
        Perform(() =>
        {
            Model.Reload(); BuildColumns();
            var dialog = new FieldManagerWindow(Model) { Owner = Window.GetWindow(this) };
            dialog.ShowDialog(); BuildColumns(); scrollOnActivation = true; ScheduleScrollToLast();
        });
    }
    void AddRow(object sender, RoutedEventArgs e)
    {
        if (!EnsureCommit()) return;
        Perform(() =>
        {
            var row = Model!.AddRow();
            var view = Model.Rows.Cast<DataRowView>().Single(v => v.Row == row);
            DiaryGrid.CurrentCell = new DataGridCellInfo(view, DiaryGrid.Columns[1]);
            DiaryGrid.ScrollIntoView(view);
        });
    }
    List<DataRow> SelectedRows() => DiaryGrid.SelectedCells.Select(cell => cell.Item).Concat(DiaryGrid.SelectedItems.Cast<object>())
        .OfType<DataRowView>().Select(view => view.Row).Distinct().OrderBy(r => Model!.Rows.Cast<DataRowView>().ToList().FindIndex(v => v.Row == r)).ToList();
    void DeleteRows(object sender, RoutedEventArgs e) => RequestDeleteRows(SelectedRows());
    public bool RequestDeleteRows(IReadOnlyList<DataRow> selected)
    {
        if (deleting || !EnsureCommit()) return false;
        var rows = selected.Distinct().ToList(); if (rows.Count == 0) return false;
        deleting = true;
        try
        {
            int saved = rows.Count(r => !r.IsNull("_id")), unsaved = rows.Count - saved;
            bool confirmed = DeleteConfirmation?.Invoke(saved, unsaved) ?? MessageBox.Show(Window.GetWindow(this),
                $"선택한 {rows.Count}행(DB 저장 {saved}행, 미저장 {unsaved}행)을 삭제하시겠습니까?\n저장 버튼을 눌러야 DB에 반영됩니다.",
                "행 삭제", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
            if (!confirmed) return false;
            Model!.DeleteRows(rows); return true;
        }
        catch (Exception error) { ShowError(error); return false; }
        finally { deleting = false; }
    }
    void CopyRows(object sender, RoutedEventArgs e)
    {
        if (EnsureCommit()) Perform(() => Clipboard.SetText(Model!.CopyRows(SelectedRows())));
    }
    void PasteNewRows(object sender, RoutedEventArgs e)
    {
        if (EnsureCommit()) Perform(() =>
        {
            Model!.Paste(Clipboard.GetText(), [], 0, true);
            if (Model.Rows.Count > 0) DiaryGrid.ScrollIntoView(Model.Rows[Model.Rows.Count - 1]);
        });
    }
    async void SaveRows(object sender, RoutedEventArgs e)
    {
        if (saving || !EnsureCommit()) return;
        // 저장(DB 쓰기) 중에는 표와 버튼을 잠가 DataTable이 바뀌지 않게 하고 UI 스레드는 막지 않는다.
        saving = true; DiaryActions.IsEnabled = DateActions.IsEnabled = DiaryGrid.IsEnabled = false;
        try { await Model!.SaveAsync(); await RefreshAsync(); Model.Status = "시험일지를 저장했습니다."; }
        catch (Exception error) { ShowError(error); }
        finally
        {
            saving = false;
            if (!IsLoading) DiaryActions.IsEnabled = DateActions.IsEnabled = DiaryGrid.IsEnabled = true;
        }
    }
    async void ReloadRows(object sender, RoutedEventArgs e) { if (ConfirmLeave()) await RefreshAsync(); }
    async void SearchDates(object sender, RoutedEventArgs e)
    {
        try
        {
            if (EntryDateField.SelectedItem is not FieldDefinition field || EntryStartDate.SelectedDate is not DateTime start || EntryEndDate.SelectedDate is not DateTime end)
                throw new ArgumentException("날짜형 항목과 시작일·종료일을 선택해 주세요.");
            if (start > end) throw new ArgumentException("시작일은 종료일보다 늦을 수 없습니다.");
            if (ConfirmLeave()) await RefreshAsync(request: new(field.Id, start.Date, end.Date));
        }
        catch (Exception error) { ShowError(error); }
    }
    async void ResetDates(object sender, RoutedEventArgs e)
    { if (ConfirmLeave()) await RefreshAsync(request: new((EntryDateField.SelectedItem as FieldDefinition)?.Id)); }
    void DateError(object? sender, DatePickerDateValidationErrorEventArgs e)
    { e.ThrowException = false; if (Model is not null) Model.Status = "유효한 날짜를 입력해 주세요."; }
    void GridBeginningEdit(object sender, DataGridBeginningEditEventArgs e)
    {
        if (Model is not null) Model.Status = "편집 중 · 저장 버튼으로 DB에 반영합니다.";
    }
    void GridCellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit || e.Column.DisplayIndex == 0 || e.EditingElement is not TextBox editor) return;
        var field = Model!.ActiveFields[e.Column.DisplayIndex - 1];
        try { editor.Text = DiaryValue.Normalize(field, editor.Text, false); }
        catch (ArgumentException error) { e.Cancel = true; Model.Status = error.Message; editor.ToolTip = error.Message; }
    }
    bool IsEditingText(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is TextBoxBase) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }
    static T? Ancestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match) return match;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }
    void GridSelectionStarting(object sender, MouseButtonEventArgs e)
    {
        if (Ancestor<DataGridRowHeader>(e.OriginalSource as DependencyObject) is not null) rowHeaderSelection = true;
        else if (Ancestor<DataGridCell>(e.OriginalSource as DependencyObject) is not null) rowHeaderSelection = false;
    }
    public bool ProcessDeleteKey(DependencyObject? source, bool isRepeat = false)
    {
        if (IsEditingText(source)) return false;
        if (isRepeat || IsLoading) return true;
        if (!EnsureCommit()) return true;
        var fullRows = DiaryGrid.SelectedItems.OfType<DataRowView>().Select(v => v.Row).ToList();
        if ((rowHeaderSelection || Ancestor<DataGridRowHeader>(source) is not null) && fullRows.Count > 0)
            RequestDeleteRows(fullRows);
        else ClearSelectedCells();
        return true;
    }
    public string CopySelectionText()
    {
        var selected = DiaryGrid.SelectedCells.Where(cell => cell.Column.DisplayIndex > 0 && cell.Item is DataRowView).ToList();
        if (selected.Count == 0) return "";
        int min = selected.Min(cell => cell.Column.DisplayIndex), max = selected.Max(cell => cell.Column.DisplayIndex);
        var rows = Model!.Rows.Cast<DataRowView>().Where(row => selected.Any(cell => cell.Item == row));
        var fields = Model.ActiveFields;
        return DiaryClipboard.Write(rows.Select(row => Enumerable.Range(min, max - min + 1).Select(col =>
            selected.Any(cell => cell.Item == row && cell.Column.DisplayIndex == col) ? DiaryValue.Format(row[fields[col - 1].ColumnName]) : "")));
    }
    public void PasteTextAtCurrentCell(string text)
    {
        var visible = Model!.Rows.Cast<DataRowView>().ToList();
        int index = DiaryGrid.CurrentItem is DataRowView current ? visible.FindIndex(row => row.Row == current.Row) : visible.Count;
        int column = Math.Max(0, (DiaryGrid.CurrentColumn?.DisplayIndex ?? 1) - 1);
        Model.Paste(text, visible.Skip(Math.Max(0, index)).Select(v => v.Row).ToList(), column, false);
    }
    public void ClearSelectedCells() => Model!.ClearCells(DiaryGrid.SelectedCells.Where(cell => cell.Column.DisplayIndex > 0 && cell.Item is DataRowView)
        .Select(cell => (((DataRowView)cell.Item).Row, Model.ActiveFields[cell.Column.DisplayIndex - 1])));
    void GridKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete) { e.Handled = ProcessDeleteKey(e.OriginalSource as DependencyObject, e.IsRepeat); return; }
        if (IsEditingText(e.OriginalSource as DependencyObject)) return;
        bool control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (!(control && e.Key is Key.C or Key.V)) return;
        e.Handled = true;
        if (!EnsureCommit()) return;
        Perform(() =>
        {
            if (control && e.Key == Key.C)
            {
                var text = CopySelectionText();
                if (text.Length > 0) Clipboard.SetText(text);
            }
            else if (control && e.Key == Key.V)
            {
                PasteTextAtCurrentCell(Clipboard.GetText());
            }
        });
    }
}
