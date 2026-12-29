using Dynamo;
using System.Windows;
using System.Windows.Controls;
using System.Reflection;

static class Checks
{
    static int count;
    static void Equal(double actual, double expected) { count++; if (!double.IsFinite(actual) || Math.Abs(actual - expected) > 1e-9 * Math.Max(1, Math.Abs(expected))) throw new Exception($"{actual} != {expected}"); }
    [STAThread]
    static void Main(string[] args)
    {
        try { Run(args); }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    }
    static void Run(string[] args)
    {
        if (args.Length == 2 && args[0] == "--inspect-field-storage") { FieldDeletionChecks.Inspect(args[1]); return; }
        if (args.Length == 4 && args[0] == "--field-deletion-restart") { FieldDeletionChecks.Restart(args[1],long.Parse(args[2]),long.Parse(args[3])); return; }
        if (args.Length == 2 && args[0] == "--validation-restart-check") { ValidationChecks.CheckRestart(args[1]); return; }
        if (args.Length == 2 && args[0] == "--install-validation-schema") { ValidationChecks.MigrateFile(args[1], false); return; }
        if (args.Length == 2 && args[0] == "--install-validation-schema-remove-approved-history-protection") { ValidationChecks.MigrateFile(args[1], true); return; }
        if (args.Length == 2 && args[0] == "--inspect-random-diary-target") { RandomDiaryData.Inspect(args[1]); return; }
        if (args.Length == 2 && args[0] == "--seed-random-diary-target") { RandomDiaryData.Seed(args[1]); return; }
        if (args.Length == 2 && args[0] == "--create-sample-db")
        {
            SampleDatabase.Create(args[1]);
            return;
        }
        if (args.Length > 0 && args[0] == "--database-restart-check")
        {
            DatabaseChecks.CheckRestart(args[1], args[2]);
            return;
        }
        if (args.Length > 0 && args[0] == "--diary-restart-check")
        {
            DiaryChecks.CheckRestart(args[1]);
            return;
        }
        if (args.Length > 0 && args[0] == "--query-restart-check")
        {
            QueryChecks.CheckRestart(args[1], args[2]);
            return;
        }
        if (args.Length == 2 && args[0] == "--preview-dir") DiaryChecks.PreviewDirectory = args[1];
        var reference = new Dictionary<string, double> { ["energy"] = 50000, ["speed"] = 10, ["mass"] = 1000, ["distance"] = 25, ["deceleration"] = 2, ["radius"] = .5, ["torque"] = 1000 };
        string[][] groups = [["energy", "speed", "mass"], ["distance", "deceleration"], ["mass", "deceleration", "radius", "torque"]];
        for (int g = 0; g < 3; g++) foreach (var target in groups[g]) foreach (var key in reference.Keys) foreach (var unit in Calculator.Units[key].Keys)
        {
            var units = Calculator.Units.ToDictionary(p => p.Key, p => p.Value.Keys.First()); units[key] = unit;
            var values = reference.ToDictionary(p => p.Key, p => (double?)(p.Value / Calculator.Units[p.Key][units[p.Key]]));
            // Isolate each formula to prevent another group from filling its target first.
            if (g == 1) { values["energy"] = null; values["mass"] = null; }
            if (g == 2) { values["energy"] = null; values["speed"] = null; values["distance"] = null; }
            values[target] = null;
            Calculator.Resolve(values, units, [], g == 1, g == 2);
            Equal(values[target]!.Value * Calculator.Units[target][units[target]], reference[target]);
        }
        foreach (var (category, options) in Calculator.Conversions) foreach (var source in options.Keys) foreach (var target in options.Keys)
        { var result = Calculator.Convert(category, 123.45, source, target); Equal(Calculator.Convert(category, result, target, source), 123.45); }
        foreach (var unit in Calculator.Conversions["speed"].Keys)
        {
            double expected = Math.PI / Calculator.Conversions["speed"][unit];
            Equal(Calculator.Convert("speed", 60, "RPM", unit, 1), expected);
            Equal(Calculator.Convert("speed", expected, unit, "RPM", 1), 60);
        }
        Equal(Calculator.Convert("speed", 30, "RPM", "RPM"), 30);
        Equal(Calculator.Convert("temperature", 0, "°C", "°F"), 32);
        Equal(Calculator.Convert("pressure", 1, "MPa", "psi"), 145.03773773021683);
        try { Calculator.Convert("temperature", -274, "°C", "K"); throw new Exception("Absolute zero accepted"); } catch (ArgumentException) { count++; }
        if (Calculator.Format(1.005, 2) != "1.01" || Calculator.Format(-1.005, 2) != "-1.01") throw new Exception("Rounding");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Dynamo;component/Themes/DynaMate.xaml", UriKind.Relative) });
        try
        {
        if (args.Length > 0 && args[0] == "--spreadsheet-checks") { SpreadsheetChecks.Run(); return; }
        if (args.Length > 0 && args[0] == "--query-search-checks") { QuerySearchChecks.Run(); return; }
        if (args.Length > 0 && args[0] == "--grid-sizing-checks") { GridSizingChecks.Run(); return; }
        if (args.Length > 0 && args[0] == "--column-header-checks") { ColumnHeaderChecks.Run(); return; }
        if (args.Length > 0 && args[0] == "--field-deletion-checks") { FieldDeletionChecks.Run(); return; }
        var spinner = new NumericUpDown { Minimum = 0, Maximum = 4 };
        var up = (Button)spinner.FindName("UpButton");
        var down = (Button)spinner.FindName("DownButton");
        for (int i = 0; i < 6; i++) up.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Equal(spinner.Value, 4);
        if (up.IsEnabled) throw new Exception("Upper bound button enabled");
        down.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Equal(spinner.Value, 3);
        for (int i = 0; i < 6; i++) down.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Equal(spinner.Value, 0);
        if (down.IsEnabled) throw new Exception("Lower bound button enabled");
        spinner.Value = 99; Equal(spinner.Value, 4);
        spinner.Value = -1; Equal(spinner.Value, 0);
        SpreadsheetChecks.Run();
        DatabaseChecks.Run();
        DiaryChecks.Run();
        EntryChecks.Run();
        QueryChecks.Run();
        QuerySearchChecks.Run();
        GridSizingChecks.Run();
        ColumnHeaderChecks.Run();
        HeaderVirtualizationChecks.Run();
        FieldDeletionChecks.Run();
        ValidationChecks.Run();
        FieldManagerChecks.Run();
        HistoryChecks.Run();
        var window = new MainWindow(false); window.Show(); window.UpdateLayout();
        CheckSpeedCard(window);
        var appAssembly = typeof(MainWindow).Assembly;
        var informationalVersion = appAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        if (!Version.TryParse(informationalVersion, out var parsedVersion) || parsedVersion.Build < 0 || parsedVersion.Revision >= 0)
            throw new Exception("Application version must have Major.Minor.Patch components");
        var versionLabel = (TextBlock)window.FindName("ApplicationVersionLabel");
        if (versionLabel.Text != $"DynaMate v{informationalVersion}") throw new Exception("Status bar does not show assembly version");
        var executableInfo = System.Diagnostics.FileVersionInfo.GetVersionInfo(System.IO.Path.ChangeExtension(appAssembly.Location, ".exe"));
        if (executableInfo.FileVersion != informationalVersion + ".0" || executableInfo.ProductVersion != informationalVersion)
            throw new Exception("EXE file version or product version does not match assembly metadata");
        Console.WriteLine($"PASS: status bar '{versionLabel.Text}', EXE FileVersion={executableInfo.FileVersion}, ProductVersion={executableInfo.ProductVersion}.");
        var field = typeof(MainWindow).GetField("inputs", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var input = (Dictionary<string, TextBox>)field.GetValue(window)!;
        input["speed"].Text = "32.80839895013123"; input["mass"].Text = "2204.622621848776"; input["distance"].Text = "82.02099737532808"; input["radius"].Text = "19.68503937007874";
        typeof(MainWindow).GetMethod("Calculate", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null);
        var results = (Dictionary<string, TextBlock>)typeof(MainWindow).GetField("results", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
        if (!results["speed"].Text.Contains("RPM") || results["torque"].Text == "—") throw new Exception("UI chain failed");
        foreach (var key in reference.Keys) { typeof(MainWindow).GetMethod("ToggleGuide", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [key]); window.UpdateLayout(); }
        window.Close();
        Console.WriteLine($"PASS: {count} numeric checks, rounding, WPF creation, chained UI calculation, all formula guides.");
        }
        finally
        {
            foreach (Window open in app.Windows.Cast<Window>().ToArray())
                try { open.Close(); } catch { }
            try { EntryUiWait.Pump(); } catch { }
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            if (!dispatcher.HasShutdownStarted) dispatcher.InvokeShutdown();
        }
    }
    static void CheckSpeedCard(MainWindow window)
    {
        var cards = (StackPanel)window.FindName("ConversionCards");
        foreach (var card in cards.Children.OfType<Border>())
        {
            var cardGrid = (Grid)card.Child;
            if (cardGrid.RowDefinitions.Count != 2) throw new Exception("Each conversion card must start with a single row");
            if (cardGrid.Children.OfType<Button>().Any(b => Equals(b.Content, "−"))) throw new Exception("Initial row must not show remove button");
        }
        var grid = (Grid)((Border)cards.Children[0]).Child;
        var headerBar = grid.Children.OfType<DockPanel>().Single();
        var heading = headerBar.Children.OfType<StackPanel>().Single();
        var addButton = headerBar.Children.OfType<Button>().Single();
        var diameter = heading.Children.OfType<TextBox>().Single();
        var unit = heading.Children.OfType<ComboBox>().Single();
        if (diameter.Text != "120" || (string)unit.SelectedItem != "in") throw new Exception("Default RPM diameter");
        T Field<T>(int row, int col) where T : FrameworkElement =>
            grid.Children.OfType<T>().Single(c => Grid.GetRow(c) == row && Grid.GetColumn(c) == col);
        addButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (grid.RowDefinitions.Count != 3) throw new Exception("Add button should append a second row");
        if ((string)Field<ComboBox>(2, 1).SelectedItem != "ft/s" || (string)Field<ComboBox>(2, 4).SelectedItem != "mph")
            throw new Exception("Added speed row should cycle default unit pair");
        Field<ComboBox>(1, 1).SelectedItem = "RPM";
        Field<ComboBox>(2, 1).SelectedItem = "m/s";
        Field<ComboBox>(2, 4).SelectedItem = "RPM";
        Field<TextBox>(1, 0).Text = "60";
        Field<TextBox>(2, 0).Text = Math.PI.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        var forward = Field<TextBox>(1, 3);
        var reverse = Field<TextBox>(2, 3);
        var defaultSpeed = forward.Text;
        unit.SelectedItem = "m";
        diameter.Text = "3.048";
        if (forward.Text != defaultSpeed) throw new Exception("Equivalent diameter units");
        diameter.Text = "1";
        if (forward.Text != "3.14" || reverse.Text != "60.00") throw new Exception("Live RPM conversion");
        var decimals = (NumericUpDown)window.FindName("ConversionDecimals");
        int prevDecimals = decimals.Value;
        decimals.Value = 3;
        if (forward.Text != "3.142" || reverse.Text != "60.000") throw new Exception("Added row decimals update");
        decimals.Value = prevDecimals;
        foreach (string invalid in new[] { "", "0", "-1", "NaN" })
        {
            diameter.Text = invalid;
            if (forward.Text != "입력 확인" || reverse.Text != "입력 확인") throw new Exception("Invalid RPM diameter");
        }
        diameter.Text = "1";
        Field<ComboBox>(1, 1).SelectedItem = "km/h";
        Field<TextBox>(1, 0).Text = "36";
        if (forward.Text != "10.00") throw new Exception("Linear speed depends on diameter");
        addButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (grid.RowDefinitions.Count != 4) throw new Exception("Add button should append a third row");
        Field<TextBox>(3, 0).Text = "36";
        Field<Button>(2, 5).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (grid.RowDefinitions.Count != 3 || Field<TextBox>(2, 3).Text != "10.00")
            throw new Exception("Removing middle row should re-index remaining rows");
        Field<Button>(2, 5).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (grid.RowDefinitions.Count != 2 || grid.Children.OfType<Button>().Any(b => Equals(b.Content, "−")))
            throw new Exception("Removing added rows should restore initial single row");

        var pressureGrid = (Grid)((Border)cards.Children[1]).Child;
        var pressureAdd = pressureGrid.Children.OfType<DockPanel>().Single().Children.OfType<Button>().Single();
        pressureAdd.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (pressureGrid.RowDefinitions.Count != 3) throw new Exception("Pressure card add row");
        T PressureField<T>(int row, int col) where T : FrameworkElement =>
            pressureGrid.Children.OfType<T>().Single(c => Grid.GetRow(c) == row && Grid.GetColumn(c) == col);
        PressureField<ComboBox>(2, 1).SelectedItem = "MPa";
        PressureField<ComboBox>(2, 4).SelectedItem = "psi";
        PressureField<TextBox>(2, 0).Text = "1";
        if (PressureField<TextBox>(2, 3).Text != "145.04") throw new Exception("Added pressure row conversion");
        PressureField<Button>(2, 5).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (pressureGrid.RowDefinitions.Count != 2) throw new Exception("Pressure card remove row");
    }
}
