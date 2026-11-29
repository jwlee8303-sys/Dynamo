using System.Globalization;
using System.Text.Json;

namespace Dynamo;

public static class Calculator
{
    static readonly JsonElement Data = JsonDocument.Parse(typeof(Calculator).Assembly.GetManifestResourceStream("Dynamo.units.json")!).RootElement;
    public static readonly Dictionary<string, Dictionary<string, double>> Units = ReadUnits("units");
    public static readonly Dictionary<string, Dictionary<string, double>> Conversions = ReadUnits("conversion");
    public static readonly Dictionary<string, string> Names = Data.GetProperty("names").Deserialize<Dictionary<string, string>>()!;
    public static readonly Dictionary<string, string[][]> Defaults = Data.GetProperty("defaults").Deserialize<Dictionary<string, string[][]>>()!;
    static Dictionary<string, Dictionary<string, double>> ReadUnits(string key) => Data.GetProperty(key).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.EnumerateObject().ToDictionary(u => u.Name, u => u.Value.ValueKind == JsonValueKind.Null ? 0 : u.Value.GetDouble()));
    public static bool TryNumber(string text, out double value) => double.TryParse(text.Trim(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    public static string Format(double value, int places)
    {
        if (Math.Abs(value) < 7.9e28 && decimal.TryParse(value.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return decimal.Round(number, places, MidpointRounding.AwayFromZero).ToString("N" + places, CultureInfo.InvariantCulture);
        return Math.Round(value, places, MidpointRounding.AwayFromZero).ToString("N" + places, CultureInfo.InvariantCulture);
    }
    public static double Convert(string category, double number, string source, string target, double diameterMeters = double.NaN)
    {
        if (!double.IsFinite(number)) throw new ArgumentException("유한한 숫자를 입력해 주세요.");
        double result;
        if (category == "temperature")
        {
            var c = source == "°C" ? number : source == "°F" ? (number - 32) / 1.8 : number - 273.15;
            if (c < -273.15 - 1e-10) throw new ArgumentException("절대영도보다 낮은 온도입니다.");
            c = Math.Max(c, -273.15);
            result = target == "°C" ? c : target == "°F" ? c * 1.8 + 32 : c + 273.15;
        }
        else if (category == "speed" && (source == "RPM" || target == "RPM"))
        {
            if (source == target) return number;
            if (!double.IsFinite(diameterMeters) || diameterMeters <= 0)
                throw new ArgumentException("선속도 지름에 0보다 큰 유한한 값을 입력해 주세요.");
            double metersPerSecondPerRpm = (Math.PI / 60) * diameterMeters;
            result = source == "RPM"
                ? number * (metersPerSecondPerRpm / Conversions["speed"][target])
                : number * (Conversions["speed"][source] / metersPerSecondPerRpm);
        }
        else result = number * (Conversions[category][source] / Conversions[category][target]);
        if (!double.IsFinite(result)) throw new ArgumentException("계산 가능한 숫자 범위를 벗어났습니다.");
        return result;
    }
    public static void Resolve(Dictionary<string, double?> values, Dictionary<string, string> units, HashSet<string> invalid, bool braking, bool torque)
    {
        string[][] groups = [["energy", "speed", "mass"], ["speed", "distance", "deceleration"], ["mass", "deceleration", "radius", "torque"]];
        for (var pass = 0; pass < 7; pass++)
        {
            var changed = false;
            for (int g = 0; g < groups.Length; g++)
            {
                var keys = groups[g];
                if ((g == 1 && !braking) || (g == 2 && !torque) || keys.Any(invalid.Contains)) continue;
                var missing = keys.Where(k => values[k] is null).ToArray();
                if (missing.Length != 1 || (g == 1 && missing[0] == "speed")) continue;
                var si = keys.Where(k => values[k] != null).ToDictionary(k => k, k => values[k]!.Value * Units[k][units[k]]);
                if (si.Values.Any(v => !double.IsFinite(v) || (g == 0 ? v < 0 : v <= 0))) continue;
                string target = missing[0];
                double result;
                if (g == 0) result = target switch { "energy" => .5 * si["mass"] * Math.Pow(si["speed"], 2), "speed" => Math.Sqrt(2 * si["energy"] / si["mass"]), _ => 2 * si["energy"] / Math.Pow(si["speed"], 2) };
                else if (g == 1) result = Math.Pow(si["speed"], 2) / (2 * si[target == "distance" ? "deceleration" : "distance"]);
                else result = target == "torque" ? si["mass"] * si["deceleration"] * si["radius"] : si["torque"] / keys.Where(k => k != target && k != "torque").Select(k => si[k]).Aggregate(1.0, (a, b) => a * b);
                result /= Units[target][units[target]];
                if (!double.IsFinite(result) || (g != 0 && result <= 0) || (result == 0 && si.Values.All(v => v > 0))) continue;
                values[target] = result;
                changed = true;
            }
            if (!changed) break;
        }
    }
}
