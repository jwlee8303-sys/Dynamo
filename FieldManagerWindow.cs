using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Text.Json;

namespace Dynamo;

public sealed class FieldManagerWindow : Window
{
    readonly DiaryViewModel model;
    readonly ObservableCollection<FieldDefinition> fields;
    readonly ListBox list = new() { DisplayMemberPath = "Label", MinHeight = 120, Height = 160, MaxHeight = 160 };
    readonly TextBox name = new(), defaultValue = new();
    readonly ComboBox type = new() { ItemsSource = new[] { "문자", "실수", "날짜", "체크박스" }, SelectedIndex = 0 };
    readonly CheckBox required = new() { Content = "필수 입력" }, active = new() { Content = "활성 항목", IsChecked = true };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    readonly FieldRuleEditor rules = new();
    readonly Button applyButton, deleteButton;
    FieldDefinition? editingField;
    bool dirty, changingSelection;
    string formBaseline = "";
    public Func<string, bool>? DiscardConfirmation { get; set; }
    public Func<string, bool>? DeletionConfirmation { get; set; }
    bool HasFormEdits => CaptureForm() != formBaseline;
    string CaptureForm() => JsonSerializer.Serialize(new { Name = name.Text, Type = type.SelectedIndex, Required = required.IsChecked,
        Active = active.IsChecked, Default = defaultValue.Text, Rules = rules.DraftState });
    public FieldManagerWindow(DiaryViewModel model)
    {
        this.model = model; fields = new(model.Fields);
        applyButton = Button("항목 추가", ApplyCurrent);
        deleteButton = Button("항목삭제", DeleteSelected);
        deleteButton.ToolTip = "선택 항목을 영구 삭제합니다. 확인 후 백업하고 즉시 DB에 반영합니다.";
        applyButton.ToolTip = "입력 내용을 항목 목록에 적용합니다. DB에 반영하려면 전체 저장을 누르세요.";
        if (model.SessionVisibilityOnly) active.Content = "현재 실행에서 표시";
        Title = "항목관리"; Width = 600; Height = 720; MinWidth = 480; MinHeight = 500;
        SetResourceReference(StyleProperty, typeof(Window));
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "항목 추가 · 이름 변경 · 순서 변경", FontSize = 20, Margin = new Thickness(0, 0, 0, 12) });
        list.ItemsSource = fields; list.SelectionChanged += (_, _) => SelectionChanged(); panel.Children.Add(list);
        var order = new WrapPanel();
        order.Children.Add(Button("위로", () => Move(-1))); order.Children.Add(Button("아래로", () => Move(1)));
        order.Children.Add(Button("신규 항목", NewItem)); panel.Children.Add(order);
        AddLabel(panel, "항목 이름", name); AddLabel(panel, "자료형 (저장된 항목은 변경 불가)", type);
        panel.Children.Add(required); panel.Children.Add(active); AddLabel(panel, "기본값 (날짜 yyyy-MM-dd, 체크박스 true/false)", defaultValue);
        type.SelectionChanged += (_, _) => rules.SetKind((FieldKind)Math.Max(0, type.SelectedIndex));
        panel.Children.Add(rules);
        if (!model.CanSaveValidationRules) panel.Children.Add(new TextBlock { Text = "입력 규칙의 DB 저장은 운영 DB 마이그레이션 승인·적용 후 사용할 수 있습니다. 기존 항목과 데이터는 자동 변경하지 않습니다.", TextWrapping = TextWrapping.Wrap, Foreground = UiTheme.Brush("WarningBrush"), Margin = new Thickness(0, 8, 0, 0) });
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(applyButton);
        actions.Children.Add(Button("선택 항목 비활성화", Deactivate));
        actions.Children.Add(deleteButton);
        actions.Children.Add(Button("전체 저장", Save));
        panel.Children.Add(new TextBlock { Text = model.SessionVisibilityOnly
            ? "항목 추가/수정은 목록에 적용하고, 전체 저장은 DB에 반영합니다. 신규 항목은 선택과 입력을 초기화합니다. 표시 상태는 이번 실행에만 적용되며 기존 값은 보존합니다."
            : "항목 추가/수정은 목록에 적용하고, 전체 저장은 DB에 반영합니다. 신규 항목은 선택과 입력을 초기화합니다. 비활성화해도 기존 값은 보존됩니다.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
        panel.Children.Add(status);
        panel.Children.Add(new TextBlock { Text = "항목삭제는 비활성화와 달리 확인 후 즉시 영구 삭제합니다. 전체 저장과 별도로 실행되며, 삭제 전 DB 백업을 보존합니다.", TextWrapping = TextWrapping.Wrap, Foreground = UiTheme.Brush("WarningBrush") });
        var layout = new DockPanel();
        var footer = new Border { Background = UiTheme.Brush("SurfaceBrush"), BorderBrush = UiTheme.Brush("LineBrush"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(20, 10, 20, 16), Child = actions };
        DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }); Content = layout;
        Closing += (_, e) =>
        {
            if ((dirty || HasFormEdits) && !ConfirmDiscard("DB에 저장하지 않은 항목 목록과 적용 전 입력을 버리고 닫으시겠습니까?")) e.Cancel = true;
        };
        LoadForm(null);
    }
    static void AddLabel(Panel panel, string label, Control input)
    { panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 10, 0, 4) }); panel.Children.Add(input); }
    Button Button(string title, Action action)
    {
        var button = new Button { Content = title, Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 6, 6, 0) };
        if (title == "전체 저장") button.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
        else if (title is "선택 항목 비활성화" or "항목삭제") button.SetResourceReference(StyleProperty, "DangerButtonStyle");
        button.Click += (_, _) => { try { action(); } catch (Exception error) { status.Text = error.Message; } }; return button;
    }
    bool ConfirmDiscard(string reason) => DiscardConfirmation?.Invoke(reason) ??
        MessageBox.Show(this, reason, "항목관리 · 미적용 변경사항", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
    void SetSelection(FieldDefinition? field)
    {
        changingSelection = true;
        try { list.SelectedItem = field; }
        finally { changingSelection = false; }
    }
    void SelectionChanged()
    {
        if (changingSelection) return;
        var target = list.SelectedItem as FieldDefinition;
        if (HasFormEdits && !ConfirmDiscard("아직 항목 목록에 적용하지 않은 입력을 버리고 다른 항목을 선택하시겠습니까?"))
        { SetSelection(editingField); return; }
        LoadForm(target);
    }
    void NewItem()
    {
        if (HasFormEdits && !ConfirmDiscard("아직 항목 목록에 적용하지 않은 입력을 버리고 신규 항목을 작성하시겠습니까?")) return;
        SetSelection(null); LoadForm(null); status.Text = "신규 입력 모드 · 입력 후 항목 추가를 누르세요. 기존 목록은 유지됩니다.";
    }
    void LoadForm(FieldDefinition? field)
    {
        editingField = field;
        if (field is null)
        {
            name.Clear(); defaultValue.Clear(); type.IsEnabled = true; type.SelectedIndex = 0;
            required.IsChecked = false; active.IsChecked = true; rules.SetKind(FieldKind.Text); rules.LoadRule(FieldRule.None);
        }
        else
        {
            name.Text = field.Name; type.SelectedIndex = (int)field.Kind; type.IsEnabled = field.Id <= 0;
            required.IsChecked = field.IsRequired; active.IsChecked = field.IsActive; defaultValue.Text = field.DefaultValue;
            rules.SetKind(field.Kind); rules.LoadRule(field.Rule);
        }
        applyButton.Content = field is null ? "항목 추가" : "항목 수정";
        deleteButton.IsEnabled = field is not null;
        formBaseline = CaptureForm();
    }
    void ApplyCurrent()
    {
        if (editingField is null) Add(); else Update();
    }
    FieldDefinition FromForm(long id, int order)
    {
        string text = name.Text.Trim();
        if (text.Length == 0 || fields.Any(f => f.Id != id && f.Name.Equals(text, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("항목 이름이 비어 있거나 중복됩니다.");
        var field = new FieldDefinition(id, text, (FieldKind)type.SelectedIndex, order, active.IsChecked == true, required.IsChecked == true, defaultValue.Text) { Rule = rules.BuildRule() };
        FieldValidation.ValidateRule(field);
        return field with { DefaultValue = DiaryValue.Normalize(field, field.DefaultValue, false) };
    }
    void Add()
    {
        long id = Math.Min(0, fields.Select(f => f.Id).DefaultIfEmpty(0).Min()) - 1;
        var field = FromForm(id, fields.Count);
        changingSelection = true;
        try { fields.Add(field); list.SelectedItem = field; }
        finally { changingSelection = false; }
        LoadForm(field);
        dirty = true; status.Text = "항목을 목록에 추가했습니다. 전체 저장으로 DB에 반영해 주세요.";
    }
    void Update()
    {
        if (editingField is not FieldDefinition selected) throw new ArgumentException("수정할 항목을 선택해 주세요.");
        int i = fields.IndexOf(selected);
        if (i < 0) throw new InvalidOperationException("수정할 항목이 목록에 없습니다.");
        var field = FromForm(selected.Id, i);
        changingSelection = true;
        try { fields[i] = field; list.SelectedItem = field; }
        finally { changingSelection = false; }
        LoadForm(field); dirty = true; status.Text = "항목을 목록에서 수정했습니다. 전체 저장으로 DB에 반영해 주세요.";
    }
    void Deactivate()
    {
        if (editingField is null) { status.Text = "비활성화할 항목을 선택해 주세요."; return; }
        if (HasFormEdits && !ConfirmDiscard("적용 전 입력을 버리고 선택 항목을 비활성화하시겠습니까?")) return;
        int index = fields.IndexOf(editingField); var field = editingField with { IsActive = false };
        changingSelection = true;
        try { fields[index] = field; list.SelectedItem = field; }
        finally { changingSelection = false; }
        LoadForm(field); dirty = true;
    }
    void Move(int delta)
    {
        int i = list.SelectedIndex;
        if (i < 0 || i + delta < 0 || i + delta >= fields.Count) return;
        changingSelection = true;
        try { fields.Move(i, i + delta); list.SelectedItem = editingField; }
        finally { changingSelection = false; }
        dirty = true;
    }
    bool ConfirmDelete(string warning) => DeletionConfirmation?.Invoke(warning) ??
        MessageBox.Show(this, warning, "항목 영구 삭제", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    // 삭제(백업 포함)가 진행 중인지 확인하거나 완료를 기다릴 때 사용한다.
    public Task DeletionTask { get; private set; } = Task.CompletedTask;
    void DeleteSelected() => DeletionTask = DeleteSelectedAsync();
    async Task DeleteSelectedAsync()
    {
        try
        {
            if (editingField is not { } selected) return;
            if (HasFormEdits && !ConfirmDiscard("선택 항목의 미적용 입력을 버리고 영구 삭제를 준비하시겠습니까?")) return;
            FieldDeletionResult? result = null;
            if (selected.Id <= 0)
            {
                if (!ConfirmDelete($"미저장 항목: {selected.Name}\n아직 실제 SQLite 컬럼이나 값이 없습니다. 이 신규 항목을 목록에서 제거할까요?")) return;
            }
            else
            {
                var plan = model.PreviewFieldDeletion(selected.Id); if (plan is null) return;
                // 확인 대화상자는 UI 스레드에서 먼저 처리되고, 백업·삭제 동안만 창을 잠근다.
                result = await model.DeleteFieldAsync(plan, p =>
                {
                    if (!ConfirmDelete(p.Warning)) return false;
                    IsEnabled = false; status.Text = "백업을 만들고 항목을 삭제하는 중입니다…";
                    return true;
                });
                if (result is null) return;
            }
            changingSelection = true;
            try { list.SelectedItem = null; fields.Remove(selected); }
            finally { changingSelection = false; }
            LoadForm(null); dirty = !fields.SequenceEqual(model.Fields);
            status.Text = result is null ? "미저장 신규 항목을 목록에서 제거했습니다." :
                $"'{selected.Name}' 항목 영구 삭제 완료.\n백업: {result.BackupPath}" + (result.Warnings.Count == 0 ? "" : "\n" + string.Join("\n", result.Warnings));
        }
        catch (Exception error) { status.Text = error.Message; }
        finally { IsEnabled = true; }
    }
    void Save()
    {
        if (HasFormEdits)
        { status.Text = $"입력 내용을 먼저 '{applyButton.Content}' 버튼으로 목록에 적용한 뒤 전체 저장을 눌러 주세요."; return; }
        var conflicts = model.PreviewRuleConflicts(fields.ToList());
        if (conflicts.Count > 0 && MessageBox.Show(this, $"기존 데이터 {conflicts.Count}개가 새 규칙과 충돌합니다. 기존 값은 수정하지 않고 경고로 표시합니다. 규칙을 적용할까요?\n\n" +
            string.Join("\n", conflicts.Take(8).Select(c => $"기록 ID {c.RecordId} · {c.Reason}")), "입력 규칙 충돌", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        model.SaveFields(fields.ToList(), allowRuleConflicts: conflicts.Count > 0); dirty = false; DialogResult = true;
    }
}
