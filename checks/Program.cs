using Dynamo;
using System.Windows;
using System.Windows.Controls;
using System.Reflection;

static class Checks
{
    static int count;
    static void Equal(double actual, double expected) { count++; if (!double.IsFinite(actual) || Math.Abs(actual - expected) > 1e-9 * Math.Max(1, Math.Abs(expected))) throw new Exception($"{actual} != {expected}"); }
    [STAThread]
    static void Main()
    {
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
        Equal(Calculator.Convert("temperature", 0, "°C", "°F"), 32);
        Equal(Calculator.Convert("pressure", 1, "MPa", "psi"), 145.03773773021683);
        try { Calculator.Convert("temperature", -274, "°C", "K"); throw new Exception("Absolute zero accepted"); } catch (ArgumentException) { count++; }
        if (Calculator.Format(1.005, 2) != "1.01" || Calculator.Format(-1.005, 2) != "-1.01") throw new Exception("Rounding");
        var app = new Application();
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
        var window = new MainWindow(); window.Show(); window.UpdateLayout();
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
}
