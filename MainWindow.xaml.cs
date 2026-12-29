using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Reflection;

namespace Dynamo;

public partial class MainWindow : Window
{
    readonly string[] keys = ["energy", "speed", "mass", "distance", "deceleration", "radius", "torque"];
    readonly string[] names = ["운동에너지(KE)", "초기속도(v)", "등가관성중량(m)", "제동거리(s)", "감속도(a)", "회전반경(r)", "제동토크(T)"];
    readonly string[] defaults = ["MJ", "ft/s", "lbs", "ft", "ft/s^2", "in", "lbf·in"];
    readonly int[] decimals = [0, 2, 0, 0, 2, 1, 0];
    readonly Dictionary<string, TextBox> inputs = new();
    readonly Dictionary<string, ComboBox> units = new();
    readonly Dictionary<string, NumericUpDown> places = new();
    readonly Dictionary<string, TextBlock> results = new(), labels = new();
    readonly List<Action> conversionUpdates = new();
    readonly DispatcherTimer pulse = new() { Interval = TimeSpan.FromMilliseconds(550) };
    string? guideTarget;
    string[] dependencies = [];
    bool phase;
    bool ready;
    static SolidColorBrush Brush(string key) => UiTheme.Brush(key);
    public MainWindow() : this(true) { }
    public MainWindow(bool initializeDatabase)
    {
        InitializeComponent();
        var version = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(MainWindow).Assembly.GetName().Version?.ToString(3);
        ApplicationVersionLabel.Text = $"DynaMate v{version}";
        BuildDynamo();
        BuildConversions();
        DiaryEditor.AttachDatabase(App.Database);
        EquipmentHistory.AttachDatabase(App.Database);
        if (initializeDatabase) DiaryQuery.AttachDatabase(App.Database, App.Settings);
        InitializeQueryNavigation();
        ready = true;
        pulse.Tick += (_, _) => Highlight();
        SizeChanged += (_, _) => WindowSize.Text = $"{ActualWidth:0} × {ActualHeight:0} px";
        PreviewMouseDown += (_, e) => { if (e.OriginalSource is DependencyObject d) { while (d != null) { if (d is FrameworkElement f && f.Tag is string s && keys.Contains(s)) return; d = VisualTreeHelper.GetParent(d); } ClearGuide(); } };
        Closed += (_, _) => Spreadsheet.Dispose();
        Closed += (_, _) => pulse.Stop();
        Closed += (_, _) => DiaryEditor.Dispose();
        Closed += (_, _) => DiaryQuery.Dispose();
        Closed += (_, _) => EquipmentHistory.Dispose();
        Closing += (_, e) => { if (!DiaryQuery.ResolvePendingChanges("프로그램을 종료합니다.") || !DiaryEditor.ConfirmLeave("프로그램을 종료합니다.") || !EquipmentHistory.ConfirmLeave("프로그램을 종료합니다.") || !Spreadsheet.ConfirmClose()) e.Cancel = true; };
        if (initializeDatabase) Loaded += InitializeDatabase;
    }
    static void Add(Grid grid, UIElement item, int row, int col)
    {
        Grid.SetRow(item, row); Grid.SetColumn(item, col);
        if (item is FrameworkElement f) f.Margin = new Thickness(0, 0, col == grid.ColumnDefinitions.Count - 1 ? 0 : 12, 14);
        grid.Children.Add(item);
    }
    void BuildDynamo()
    {
        foreach (var width in new[] { new GridLength(146), new GridLength(1, GridUnitType.Star), new GridLength(105), new GridLength(1, GridUnitType.Star), new GridLength(64) }) DynamoGrid.ColumnDefinitions.Add(new() { Width = width });
        DynamoGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        string[] headings = ["항목", "입력값", "단위", "결과", "소수점"];
        for (int c = 0; c < 5; c++) Add(DynamoGrid, new TextBlock { Text = headings[c] }, 0, c);
        for (int i = 0; i < keys.Length; i++)
        {
            string k = keys[i];
            DynamoGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var label = new TextBlock { Text = names[i], VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand, Tag = k, ToolTip = "클릭하면 필요한 입력 항목과 수식을 표시합니다." };
            label.MouseLeftButtonDown += (_, _) => ToggleGuide(k); labels[k] = label;
            var input = new TextBox { MinWidth = 80, ToolTip = "값 입력 또는 비워두기" };
            System.Windows.Automation.AutomationProperties.SetName(input, names[i]);
            input.TextChanged += (_, _) => ClearResults(); input.KeyDown += (_, e) => { if (e.Key == Key.Enter) Calculate(); }; inputs[k] = input;
            var unit = new ComboBox { ItemsSource = Calculator.Units[k].Keys, SelectedItem = defaults[i] }; units[k] = unit;
            unit.SelectionChanged += (_, _) => { if (ready) Calculate(); };
            var result = new TextBlock { Text = "—", Padding = new Thickness(9), Background = Brush("ResultBrush"), Foreground = Brush("ResultTextBrush"), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right, Cursor = Cursors.Hand, Tag = k, ToolTip = k == "speed" ? "RPM은 지름 120인치(3.048 m) 드럼 기준입니다." : "클릭하면 수식을 표시합니다." };
            result.MouseLeftButtonDown += (_, _) => ToggleGuide(k); results[k] = result;
            var p = new NumericUpDown { Minimum = 0, Maximum = 4, Value = decimals[i] }; places[k] = p;
            System.Windows.Automation.AutomationProperties.SetName(p, $"{names[i]} 소수점 자릿수");
            p.ValueChanged += (_, _) => { if (ready) Calculate(); };
            Add(DynamoGrid, label, i + 1, 0); Add(DynamoGrid, input, i + 1, 1); Add(DynamoGrid, unit, i + 1, 2); Add(DynamoGrid, result, i + 1, 3); Add(DynamoGrid, p, i + 1, 4);
        }
    }
    void ClearResults() { foreach (var r in results.Values) r.Text = "—"; }
    void CalculateClick(object sender, RoutedEventArgs e) => Calculate();
    void Calculate()
    {
        ClearResults();
        var v = new Dictionary<string, double?>(); var invalid = new HashSet<string>();
        foreach (var k in keys)
        {
            if (string.IsNullOrWhiteSpace(inputs[k].Text)) v[k] = null;
            else if (Calculator.TryNumber(inputs[k].Text, out var number)) v[k] = number;
            else { v[k] = null; invalid.Add(k); results[k].Text = inputs[k].Text + " " + units[k].SelectedItem; }
        }
        var selected = units.ToDictionary(p => p.Key, p => (string)p.Value.SelectedItem);
        Calculator.Resolve(v, selected, invalid, new[] { "distance", "deceleration" }.Any(k => inputs[k].Text.Trim().Length > 0), new[] { "radius", "torque" }.Any(k => inputs[k].Text.Trim().Length > 0));
        foreach (var k in keys)
        {
            if (v[k] is not double value) continue;
            int digits = places[k].Value;
            results[k].Text = Calculator.Format(value, digits) + " " + selected[k];
            if (k == "speed") { double rpm = value * Calculator.Units[k][selected[k]] * 60 / (Math.PI * 3.048); if (double.IsFinite(rpm) && rpm >= 0) results[k].Text += $" ({Calculator.Format(rpm, digits)} RPM)"; }
        }
    }
    void ResetClick(object sender, RoutedEventArgs e) { ClearGuide(); foreach (var input in inputs.Values) input.Clear(); ClearResults(); inputs["energy"].Focus(); }
    void BuildConversions()
    {
        ConversionDecimals.ValueChanged += (_, _) => { foreach (var update in conversionUpdates) update(); };
        foreach (var (category, title) in Calculator.Names)
        {
            var grid = new Grid();
            foreach (var width in new[] { new GridLength(1, GridUnitType.Star), new GridLength(115), new GridLength(30), new GridLength(1, GridUnitType.Star), new GridLength(115), GridLength.Auto }) grid.ColumnDefinitions.Add(new() { Width = width });
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var heading = new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextBrush"), VerticalAlignment = VerticalAlignment.Center };
            FrameworkElement header = heading;
            TextBox? diameter = null;
            ComboBox? diameterUnit = null;
            IEnumerable<string> options = Calculator.Conversions[category].Keys;
            if (category == "speed")
            {
                options = options.Append("RPM").ToArray();
                var panel = new StackPanel { Orientation = Orientation.Horizontal };
                diameter = new TextBox { Text = "120", Width = 74, TextAlignment = TextAlignment.Right };
                diameterUnit = new ComboBox { ItemsSource = Calculator.Conversions["length"].Keys, SelectedItem = "in", Width = 74, Margin = new Thickness(4, 0, 0, 0) };
                System.Windows.Automation.AutomationProperties.SetName(diameter, "선속도 지름");
                System.Windows.Automation.AutomationProperties.SetName(diameterUnit, "지름 단위");
                panel.Children.Add(heading);
                panel.Children.Add(new TextBlock { Text = " (선속도 지름: ", VerticalAlignment = VerticalAlignment.Center });
                panel.Children.Add(diameter);
                panel.Children.Add(diameterUnit);
                panel.Children.Add(new TextBlock { Text = ")", VerticalAlignment = VerticalAlignment.Center });
                header = panel;
            }
            var addButton = new Button { Content = "+", Width = 34, MinHeight = 32, Height = 32, Padding = new Thickness(0), FontSize = 16, VerticalAlignment = VerticalAlignment.Center, ToolTip = $"{title} 환산 행 추가" };
            System.Windows.Automation.AutomationProperties.SetName(addButton, $"{title} 환산 행 추가");
            var headerBar = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 14) };
            DockPanel.SetDock(addButton, Dock.Right);
            headerBar.Children.Add(addButton);
            headerBar.Children.Add(header);
            Grid.SetRow(headerBar, 0); Grid.SetColumn(headerBar, 0); Grid.SetColumnSpan(headerBar, 6);
            grid.Children.Add(headerBar);

            var rows = new List<List<UIElement>>();
            var defaults = Calculator.Defaults[category];
            int nextDefault = 0;
            void AddRow(bool removable)
            {
                var pair = defaults[nextDefault++ % defaults.Length];
                int rowIndex = rows.Count + 1;
                grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
                var input = new TextBox { TextAlignment = TextAlignment.Right };
                var output = new TextBox { IsReadOnly = true, Background = Brush("ResultBrush"), Foreground = Brush("ResultTextBrush"), FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Right };
                var source = new ComboBox { ItemsSource = options, SelectedItem = pair[0] };
                var target = new ComboBox { ItemsSource = options, SelectedItem = pair[1] };
                var arrow = new TextBlock { Text = "→", VerticalAlignment = VerticalAlignment.Center };
                void Update()
                {
                    output.Clear(); output.ToolTip = null;
                    if (string.IsNullOrWhiteSpace(input.Text)) return;
                    try
                    {
                        if (!Calculator.TryNumber(input.Text, out var number)) throw new ArgumentException("올바른 유한한 숫자를 입력해 주세요.");
                        double meters = double.NaN;
                        if (diameter != null && diameterUnit?.SelectedItem is string unit && Calculator.TryNumber(diameter.Text, out var size))
                            meters = size * Calculator.Conversions["length"][unit];
                        var converted = Calculator.Convert(category, number, (string)source.SelectedItem, (string)target.SelectedItem, meters);
                        output.Text = Calculator.Format(converted, ConversionDecimals.Value);
                    }
                    catch (ArgumentException error) { output.Text = "입력 확인"; output.ToolTip = error.Message; }
                }
                Action updateAction = Update;
                TextChangedEventHandler? diameterTextChanged = null;
                SelectionChangedEventHandler? diameterUnitChanged = null;
                input.TextChanged += (_, _) => Update();
                source.SelectionChanged += (_, _) => Update();
                target.SelectionChanged += (_, _) => Update();
                conversionUpdates.Add(updateAction);
                if (diameter != null) { diameterTextChanged = (_, _) => Update(); diameter.TextChanged += diameterTextChanged; }
                if (diameterUnit != null) { diameterUnitChanged = (_, _) => Update(); diameterUnit.SelectionChanged += diameterUnitChanged; }
                Add(grid, input, rowIndex, 0); Add(grid, source, rowIndex, 1); Add(grid, arrow, rowIndex, 2); Add(grid, output, rowIndex, 3); Add(grid, target, rowIndex, 4);
                target.Margin = new Thickness(0, 0, 0, 14);
                var rowElements = new List<UIElement> { input, source, arrow, output, target };
                if (removable)
                {
                    var removeButton = new Button { Content = "−", Width = 34, MinHeight = 38, Padding = new Thickness(0), FontSize = 16, Margin = new Thickness(8, 0, 0, 14), ToolTip = $"{title} 환산 행 삭제" };
                    System.Windows.Automation.AutomationProperties.SetName(removeButton, $"{title} 환산 행 삭제");
                    Grid.SetRow(removeButton, rowIndex); Grid.SetColumn(removeButton, 5);
                    grid.Children.Add(removeButton);
                    rowElements.Add(removeButton);
                    removeButton.Click += (_, _) =>
                    {
                        conversionUpdates.Remove(updateAction);
                        if (diameter != null && diameterTextChanged != null) diameter.TextChanged -= diameterTextChanged;
                        if (diameterUnit != null && diameterUnitChanged != null) diameterUnit.SelectionChanged -= diameterUnitChanged;
                        foreach (var element in rowElements) grid.Children.Remove(element);
                        rows.Remove(rowElements);
                        grid.RowDefinitions.RemoveAt(grid.RowDefinitions.Count - 1);
                        for (int i = 0; i < rows.Count; i++)
                            foreach (var element in rows[i]) Grid.SetRow(element, i + 1);
                    };
                }
                rows.Add(rowElements);
            }
            addButton.Click += (_, _) => AddRow(removable: true);
            AddRow(removable: false);
            ConversionCards.Children.Add(new Border { Child = grid, Background = Brush("SurfaceBrush"), BorderBrush = Brush("LineBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 2), Margin = new Thickness(0, 0, 0, 12) });
        }
    }
    record Route(string[] Dependencies, string Formula);
    static readonly Dictionary<string, Route[]> Routes = new()
    {
        ["energy"] = [new(["mass", "speed"], "KE = ½ × m × v²")],
        ["speed"] = [new(["energy", "mass"], "v = √(2 × KE / m)")],
        ["mass"] = [new(["energy", "speed"], "m = 2 × KE / v²"), new(["torque", "deceleration", "radius"], "m = T / (a × r)")],
        ["distance"] = [new(["speed", "deceleration"], "s = v² / (2 × a)")],
        ["deceleration"] = [new(["speed", "distance"], "a = v² / (2 × s)"), new(["torque", "mass", "radius"], "a = T / (m × r)")],
        ["radius"] = [new(["torque", "mass", "deceleration"], "r = T / (m × a)")],
        ["torque"] = [new(["mass", "deceleration", "radius"], "T = m × a × r")]
    };
    void ToggleGuide(string key)
    {
        var previous = guideTarget; ClearGuide(); if (previous == key) return;
        guideTarget = key;
        var route = Routes[key].OrderByDescending(r => r.Dependencies.Count(k => inputs[k].Text.Trim().Length > 0 || results[k].Text != "—") / (double)r.Dependencies.Length).First();
        dependencies = route.Dependencies;
        GuideText.Text = $"{names[Array.IndexOf(keys, key)]} 계산: {route.Formula}\n필요한 항목: {string.Join(" · ", dependencies.Select(k => names[Array.IndexOf(keys, k)]))}\n수식 기준 단위: KE[J], m[kg], v[m/s], s·r[m], a[m/s²], T[N·m]. 선택 단위는 자동 환산합니다.";
        Guide.Visibility = Visibility.Visible; Highlight(); pulse.Start();
    }
    void Highlight() { phase = !phase; foreach (var k in dependencies) { var b = Brush(phase ? "SelectionBrush" : "ResultBrush"); labels[k].Background = b; inputs[k].Background = b; units[k].Background = b; results[k].Background = b; } }
    void ClearGuide() { pulse.Stop(); foreach (var k in dependencies) { labels[k].Background = Brushes.Transparent; inputs[k].Background = Brush("SurfaceBrush"); units[k].ClearValue(Control.BackgroundProperty); results[k].Background = Brush("ResultBrush"); } guideTarget = null; dependencies = []; phase = false; Guide.Visibility = Visibility.Collapsed; }
}
