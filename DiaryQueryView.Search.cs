using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Dynamo;

public partial class DiaryQueryView
{
    readonly Dictionary<long, DiaryFilter> columnFilters = [];
    readonly SemaphoreSlim queryGate = new(1, 1);
    CancellationTokenSource? queryCancellation;
    long queryGeneration;
    bool queryLoading;
    long? sortField;
    bool sortDescending;
    DiaryQueryOptions? lastApplied;
    string? statisticsKey;
    QueryControls? appliedControls;
    string? loadedSignature;
    string DatabaseSignature()
    {
        string path = database?.CurrentPath ?? "";
        string Stamp(string file) { var info = new FileInfo(file); return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : ""; }
        return path.Length == 0 ? "" : path + Stamp(path) + Stamp(path + "-wal");
    }
    public Task QueryTask { get; private set; } = Task.CompletedTask;
    public int CompletedQueries { get; private set; }
    sealed record OperatorItem(DiaryFilterOperator Value) { public string Label => DiaryFilters.Label(Value); }
    sealed record QueryControls(long? Date, DateTime? Start, DateTime? End, long? Search, DiaryFilterOperator? Operator, string Value, string Upper);
    QueryControls Controls() => new((DateField.SelectedItem as FieldDefinition)?.Id, StartDate.SelectedDate, EndDate.SelectedDate,
        (SearchField.SelectedItem as FieldDefinition)?.Id, (SearchOperator.SelectedItem as OperatorItem)?.Value, SearchValue.Text, SearchUpper.Text);
    void RestoreControls(QueryControls state)
    {
        changingConditions = true;
        try
        {
            DateField.SelectedItem = Model!.DateFields.FirstOrDefault(f => f.Id == state.Date);
            StartDate.SelectedDate = state.Start; EndDate.SelectedDate = state.End;
            SearchField.SelectedItem = Model.SearchFields.FirstOrDefault(f => f.Id == state.Search); SetSearchOperators();
            SearchOperator.SelectedItem = SearchOperator.Items.OfType<OperatorItem>().FirstOrDefault(i => i.Value == state.Operator);
            SearchValue.Text = state.Value; SearchUpper.Text = state.Upper; UpdateSearchInputs();
        }
        finally { changingConditions = false; }
    }
    void SetSearchOperators()
    {
        SearchOperator.ItemsSource = SearchField.SelectedItem is FieldDefinition field
            ? DiaryFilters.Operators(field.Kind).Select(op => new OperatorItem(op)).ToArray() : [];
        SearchOperator.SelectedIndex = SearchOperator.Items.Count > 0 ? 0 : -1;
    }
    void UpdateSearchInputs()
    {
        var op = (SearchOperator.SelectedItem as OperatorItem)?.Value;
        SearchUpperPanel.Visibility = op == DiaryFilterOperator.Between ? Visibility.Visible : Visibility.Collapsed;
        SearchValue.IsEnabled = SearchField.SelectedItem is FieldDefinition f && f.Kind != FieldKind.Checkbox;
    }
    void SearchFieldChanged(object sender, SelectionChangedEventArgs e)
    {
        if (changingConditions) return;
        changingConditions = true;
        try { SetSearchOperators(); SearchValue.Clear(); SearchUpper.Clear(); UpdateSearchInputs(); }
        finally { changingConditions = false; }
        ConditionsEdited();
    }
    void SearchConditionChanged(object sender, SelectionChangedEventArgs e)
    { if (changingConditions) return; UpdateSearchInputs(); ConditionsEdited(); }
    void SearchTextChanged(object sender, TextChangedEventArgs e) { if (!changingConditions) ConditionsEdited(); }
    void SearchKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; Search(sender, e); } }
    void ResetSearch(object sender, RoutedEventArgs e)
    {
        var before = Controls();
        changingConditions = true;
        try { SearchField.SelectedIndex = -1; SetSearchOperators(); SearchValue.Clear(); SearchUpper.Clear(); UpdateSearchInputs(); }
        finally { changingConditions = false; }
        if (!PrepareConditions()) { RestoreControls(before); return; }
        ScheduleQuery(true);
    }
    void ConditionsEdited()
    {
        if (changingConditions || Model is null) return;
        CancelQuery();
        if (PrepareConditions()) ScheduleQuery(true);
    }
    bool PrepareConditions()
    {
        if (Model is null) return false;
        var requested = Controls();
        if (!ResolvePendingChanges("조회 검색·필터·정렬 조건을 변경합니다."))
        { if (appliedControls is not null) RestoreControls(appliedControls); return false; }
        RestoreControls(requested); return true;
    }
    DiaryQueryOptions ReadOptions()
    {
        if (DateField.SelectedItem is not FieldDefinition date || StartDate.SelectedDate is not DateTime start || EndDate.SelectedDate is not DateTime end)
            throw new ArgumentException("날짜형 기준 항목과 유효한 시작일·종료일을 선택해 주세요. 기존 결과를 유지합니다.");
        foreach (var picker in new[] { StartDate, EndDate })
            if (!string.IsNullOrWhiteSpace(picker.Text) && !DateTime.TryParse(picker.Text, CultureInfo.CurrentCulture, DateTimeStyles.None, out _))
                throw new ArgumentException("유효한 날짜를 입력해 주세요. 기존 결과를 유지합니다.");
        if (start.Date > end.Date) throw new ArgumentException("시작일은 종료일보다 늦을 수 없습니다. 기존 결과를 유지합니다.");
        var filters = columnFilters.Values.ToList();
        if (SearchField.SelectedItem is FieldDefinition field && SearchOperator.SelectedItem is OperatorItem item
            && (field.Kind == FieldKind.Checkbox || !string.IsNullOrWhiteSpace(SearchValue.Text) || !string.IsNullOrWhiteSpace(SearchUpper.Text)))
            filters.Add(DiaryFilters.Validate(field, new(field.Id, item.Value, SearchValue.Text, SearchUpper.Text)));
        return new(date.Id, start.Date, end.Date, filters.ToArray(), sortField, sortDescending);
    }
    void CancelQuery()
    {
        columnAutoFit.Cancel();
        queryLoading = false;
        queryGeneration++;
        queryCancellation?.Cancel(); queryCancellation?.Dispose(); queryCancellation = null;
    }
    string StatsKey(DiaryQueryOptions options, long? id) => JsonSerializer.Serialize(new { options.DateFieldId, options.Start, options.End, options.Filters, Statistics = id });
    void Applied(DiaryQueryOptions options)
    {
        lastApplied = options; queriedField = options.DateFieldId; queriedStart = options.Start; queriedEnd = options.End;
        AcceptConditions(); appliedControls = Controls();
        statisticsKey = StatsKey(options, (StatisticsField.SelectedItem as FieldDefinition)?.Id);
        loadedSignature = DatabaseSignature();
    }
    void RefreshMetadata()
    {
        var controls = Controls(); long? statistic = (StatisticsField.SelectedItem as FieldDefinition)?.Id;
        Model!.LoadDefinitions(); changingConditions = true;
        controls = controls with {
            Date = Model.DateFields.Any(f => f.Id == controls.Date) ? controls.Date : Model.DateFields.FirstOrDefault()?.Id,
            Search = Model.SearchFields.Any(f => f.Id == controls.Search) ? controls.Search : null
        };
        if (controls.Search is null) controls = controls with { Operator = null, Value = "", Upper = "" };
        try
        {
            DateField.ItemsSource = Model.DateFields; SearchField.ItemsSource = Model.SearchFields;
            StatisticsField.ItemsSource = Model.SearchFields.Where(f => f.Kind == FieldKind.Number).ToList();
            StatisticsField.SelectedItem = StatisticsField.Items.OfType<FieldDefinition>().FirstOrDefault(f => f.Id == statistic);
            if (statistic is not null && StatisticsField.SelectedItem is null) StatisticsField.SelectedIndex = StatisticsField.Items.Count > 0 ? 0 : -1;
            foreach (long id in columnFilters.Keys.Where(id => id != 0 && !Model.SearchFields.Any(f => f.Id == id)).ToArray()) columnFilters.Remove(id);
        }
        finally { changingConditions = false; }
        RestoreControls(controls);
    }
    void ScheduleQuery(bool debounce, bool force = false, bool statisticsOnly = false, bool autoFitColumns = true)
    {
        CancelQuery(); if (Model is null || database?.CurrentPath is null) return;
        DiaryQueryOptions options;
        try { options = ReadOptions(); }
        catch (Exception error) { Model.Status = error.Message; return; }
        long? statsId = (StatisticsField.SelectedItem as FieldDefinition)?.Id;
        string key = StatsKey(options, statsId);
        bool calculateStats = force || key != statisticsKey;
        queryLoading = true;
        statisticsOnly = statisticsOnly && Model.Result is not null && lastApplied is not null && StatsKey(options, null) == StatsKey(lastApplied, null);
        var source = queryCancellation = new CancellationTokenSource(); long generation = queryGeneration;
        var token = source.Token;
        var model = Model; string path = database.CurrentPath;
        QueryTask = ExecuteAsync();
        async Task ExecuteAsync()
        {
            bool entered = false;
            try
            {
                if (debounce) await Task.Delay(300, token);
                await queryGate.WaitAsync(token); entered = true;
                await Dispatcher.InvokeAsync(() => { if (generation == queryGeneration && model == Model) model.Status = "조회 중…"; });
                var result = await model.FetchAsync(options, token, calculateStats ? statsId : null, statisticsOnly);
                await Dispatcher.InvokeAsync(() =>
                {
                    if (generation != queryGeneration || model != Model || database?.CurrentPath != path || model.IsDirty) return;
                    if (statisticsOnly) { model.ApplyStatistics(result.Statistics); statisticsKey = key; model.Status = $"최종 검색 결과 통계 갱신 · {model.Count}건"; return; }
                    bool changedColumns = model.Result is null || !model.Result.Fields.SequenceEqual(result.Fields);
                    model.Apply(result, options.Start, options.End, calculateStats); Applied(options); CompletedQueries++;
                    BuildColumns(autoFitColumns || changedColumns); RefreshAccess();
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { await Dispatcher.InvokeAsync(() => { if (generation == queryGeneration && model == Model) model.Status = "조회 실패: " + error.Message; }); }
            finally
            {
                if (entered) queryGate.Release();
                await Dispatcher.InvokeAsync(() => { if (generation == queryGeneration) { queryLoading = false; columnAutoFit.Resume(); } }, System.Windows.Threading.DispatcherPriority.Background);
            }
        }
    }
    void BeginningEdit(object sender, DataGridBeginningEditEventArgs e) => CancelQuery();
    void StatisticsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (changingConditions || Model is null) return;
        if (PrepareConditions()) ScheduleQuery(true, statisticsOnly: true);
    }
    void GridSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (!PrepareConditions()) return;
        long id = columnFields[e.Column]?.Id ?? 0;
        if (sortField != id) { sortField = id; sortDescending = false; }
        else if (!sortDescending) sortDescending = true;
        else { sortField = null; sortDescending = false; }
        ScheduleQuery(false, autoFitColumns: false);
    }
    void ConfigureHeader(DataGridColumn column, FieldDefinition? field)
    {
        long id = field?.Id ?? 0;
        column.CanUserSort = true;
        column.SortDirection = sortField == id ? sortDescending ? ListSortDirection.Descending : ListSortDirection.Ascending : null;
        string name = field?.Name ?? "Id";
        var filterField = field ?? new FieldDefinition(0, name, FieldKind.Number, 0, true, false, "");
        var header = new DockPanel { LastChildFill = true };
        var button = new Button { Content = columnFilters.ContainsKey(id) ? "▼●" : "▽", ToolTip = name + " 컬럼 필터",
            Padding = new Thickness(4, 1, 4, 1), Margin = new Thickness(6, 0, 0, 0), MinHeight = 0, MinWidth = 0 };
        button.Foreground = UiTheme.Brush(columnFilters.ContainsKey(id) ? "TextBrush" : "MutedBrush");
        button.Click += (_, e) => { e.Handled = true; ShowColumnFilter(filterField, button); };
        DockPanel.SetDock(button, Dock.Right); header.Children.Add(button);
        if (sortField == id)
        {
            var direction = new TextBlock { Text = sortDescending ? "↓" : "↑", Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(direction, Dock.Right); header.Children.Add(direction);
        }
        header.Children.Add(FieldEditors.HeaderLabel(name));
        column.Header = header;
    }
    public void SetColumnFilter(DiaryFilter filter)
    {
        var field = filter.FieldId == 0 ? new FieldDefinition(0, "Id", FieldKind.Number, 0, true, false, "") :
            Model!.SearchFields.SingleOrDefault(f => f.Id == filter.FieldId) ?? throw new ArgumentException("유효하지 않은 필터 항목입니다.");
        var validated = DiaryFilters.Validate(field, filter);
        if (!PrepareConditions()) return;
        columnFilters[filter.FieldId] = validated; ScheduleQuery(true); RefreshHeaders();
    }
    public void RemoveColumnFilter(long fieldId)
    {
        if (!PrepareConditions()) return;
        columnFilters.Remove(fieldId); ScheduleQuery(true); RefreshHeaders();
    }
    void ClearColumnFilters(object sender, RoutedEventArgs e)
    {
        if (!PrepareConditions()) return;
        columnFilters.Clear(); ScheduleQuery(true); RefreshHeaders();
    }
    void RefreshHeaders() { foreach (var pair in columnFields) ConfigureHeader(pair.Key, pair.Value); }
    void ShowColumnFilter(FieldDefinition field, Button owner)
    {
        var panel = new StackPanel { Margin = new Thickness(12), Width = 250 };
        panel.Children.Add(new TextBlock { Text = field.Name + " · 컬럼 필터", FontWeight = FontWeights.SemiBold });
        var mode = new ComboBox { ItemsSource = DiaryFilters.Operators(field.Kind).Select(op => new OperatorItem(op)).ToArray(), DisplayMemberPath = "Label", SelectedIndex = 0, Margin = new Thickness(0, 8, 0, 6) };
        var value = new TextBox { ToolTip = "날짜 yyyy-MM-dd / 실수 소수점 '.'", Margin = new Thickness(0, 0, 0, 6) };
        var upper = new TextBox { ToolTip = "범위 종료값", Margin = new Thickness(0, 0, 0, 6) };
        void Inputs() { value.Visibility = field.Kind == FieldKind.Checkbox ? Visibility.Collapsed : Visibility.Visible; upper.Visibility = (mode.SelectedItem as OperatorItem)?.Value == DiaryFilterOperator.Between ? Visibility.Visible : Visibility.Collapsed; }
        if (columnFilters.TryGetValue(field.Id, out var filter)) { mode.SelectedItem = mode.Items.OfType<OperatorItem>().First(i => i.Value == filter.Operator); value.Text = filter.Value; upper.Text = filter.Upper; }
        mode.SelectionChanged += (_, _) => Inputs(); Inputs();
        panel.Children.Add(mode); panel.Children.Add(value); panel.Children.Add(upper);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = UiTheme.Brush("ErrorBrush") }; panel.Children.Add(error);
        var menu = new ContextMenu { StaysOpen = true }; var host = new MenuItem { StaysOpenOnClick = true, Header = panel }; menu.Items.Add(host);
        var apply = new Button { Content = "필터 적용", Margin = new Thickness(0, 6, 0, 0) };
        apply.Click += (_, _) => { try { SetColumnFilter(new(field.Id, ((OperatorItem)mode.SelectedItem).Value, value.Text, upper.Text)); menu.IsOpen = false; } catch (Exception ex) { error.Text = ex.Message; } };
        var clear = new Button { Content = "이 컬럼 필터 해제", Margin = new Thickness(0, 6, 0, 0) };
        clear.Click += (_, _) => { RemoveColumnFilter(field.Id); menu.IsOpen = false; };
        panel.Children.Add(apply); panel.Children.Add(clear); menu.PlacementTarget = owner; menu.Placement = PlacementMode.Bottom; menu.IsOpen = true;
    }
}
