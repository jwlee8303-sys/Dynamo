using System.Globalization;
using System.IO;
using ClosedXML.Excel;

namespace Dynamo;

public sealed class SpreadsheetModel : IDisposable
{
    readonly XLWorkbook book = new();
    readonly IXLWorksheet sheet;
    readonly Dictionary<string, string> inputs = new();

    public SpreadsheetModel() => sheet = book.AddWorksheet("엑셀시트");
    public bool Modified { get; private set; }
    public string Input(string address) => inputs.GetValueOrDefault(address, "");
    public string Display(string address) =>
        inputs.ContainsKey(address) ? sheet.Cell(address).Value.ToString(CultureInfo.CurrentCulture) : "";

    public void Set(string address, string input)
    {
        string previous = Input(address);
        if (previous == input) return;
        var cell = sheet.Cell(address);
        try
        {
            Write(cell, input);
            // Evaluate before accepting the edit so invalid syntax and cycles can be reverted.
            if (cell.HasFormula) _ = cell.Value;
        }
        catch (Exception error)
        {
            Write(cell, previous);
            throw new ArgumentException("수식을 계산할 수 없습니다. 구문과 순환 참조를 확인하세요.", error);
        }
        if (input.Length == 0) inputs.Remove(address);
        else inputs[address] = input;
        Modified = true;
    }

    static void Write(IXLCell cell, string input)
    {
        cell.Clear(XLClearOptions.Contents);
        if (input.Length == 0) return;
        if (input.StartsWith('='))
        {
            if (string.IsNullOrWhiteSpace(input[1..])) throw new FormatException();
            cell.FormulaA1 = input[1..];
        }
        else if (double.TryParse(input, NumberStyles.Float, CultureInfo.CurrentCulture, out var value)
            && double.IsFinite(value)) cell.Value = value;
        else cell.Value = input;
    }

    public void Export(string path)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $"{Guid.NewGuid():N}.xlsx");
        try
        {
            book.CalculateMode = XLCalculateMode.Auto;
            book.FullCalculationOnLoad = true;
            book.SaveAs(temporary);
            File.Move(temporary, path, true);
            Modified = false;
        }
        finally { File.Delete(temporary); }
    }

    public void Dispose() => book.Dispose();
}
