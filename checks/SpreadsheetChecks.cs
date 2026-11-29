using ClosedXML.Excel;
using Dynamo;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using unvell.ReoGrid;

static class SpreadsheetChecks
{
    public static void Run()
    {
        using var view = new SpreadsheetView();
        var window = new Window { Content = view, Width = 680, Height = 440 };
        window.Show();
        window.UpdateLayout();
        var grid = (ReoGridControl)view.FindName("GridEditor");
        var sheet = grid.CurrentWorksheet;
        var formula = (TextBox)view.FindName("Formula");
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.xlsx");
        try
        {
            sheet.SelectionRange = new RangePosition("A1:C5");
            if (sheet.SelectionRange.Rows != 5 || sheet.SelectionRange.Cols != 3) throw new Exception("Range selection");
            sheet["A1"] = 1;
            sheet["A2"] = 2;
            sheet.FocusPos = new CellPosition("B1");
            if (!sheet.StartEdit() || Keyboard.FocusedElement is not TextBox editor) throw new Exception("Inline editor");
            editor.Text = "=SUM(";
            editor.CaretIndex = editor.Text.Length;
            grid.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent, Source = grid });
            sheet.SelectionRange = new RangePosition("A1:A2");
            grid.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Mouse.MouseUpEvent, Source = grid });
            if (!sheet.IsEditing || sheet.EditingCell.Position.ToAddress() != "B1" || sheet.CellEditText != "=SUM(A1:A2")
                throw new Exception("Mouse range reference did not return to the originating cell: " + sheet.CellEditText);
            sheet.CellEditText += ")/9";
            sheet.EndEdit(EndEditReason.NormalFinish);
            sheet["C1"] = "=B1*3";
            if (sheet.GetCellText(0,1) != "0.33" || sheet.GetCellData<double>("C1") != 1)
                throw new Exception($"Precision: {sheet.GetCellText(0,1)}, {sheet.GetCellData("C1")}");
            sheet["A1"] = 4;
            if (sheet.GetCellText(0,1) != "0.67" || sheet.GetCellData<double>("C1") != 2)
                throw new Exception("Dependent recalculation");
            sheet.FocusPos = new CellPosition("C1");
            if (formula.Text != "=B1*3") throw new Exception("Formula bar selection");
            sheet.StartEdit("discard");
            sheet.EndEdit(EndEditReason.Cancel);
            if (sheet.GetCellFormula("C1") != "B1*3") throw new Exception("Cancelled edit");
            sheet["D1"] = "시험";
            sheet.FocusPos = new CellPosition("D2");
            formula.Focus();
            formula.Text = "=A2*2";
            grid.Focus();
            if (sheet.GetCellData<double>("D2") != 4) throw new Exception("Formula bar commit");
            grid.Undo();
            if (sheet.GetCellData("D2") != null) throw new Exception("Undo of formula bar entry");
            sheet.AutoFillSerial("C1", "C2:C3");
            if (sheet.GetCellFormula("C2") != "B2*3") throw new Exception("Fill handle relative reference");
            sheet["E1"] = "=E1";
            if (sheet.GetCell("E1").FormulaStatus == unvell.ReoGrid.Formula.FormulaStatus.Normal)
                throw new Exception("Circular reference not detected");
            sheet["E1"] = 0;
            view.SaveWorkbook(path);
            using var book = new XLWorkbook(path);
            var saved = book.Worksheet(1);
            if (saved.Cell("D1").GetString() != "시험" || saved.Cell("B1").FormulaA1 != "SUM(A1:A2)/9"
                || saved.Cell("B1").Style.NumberFormat.Format != "0.##") throw new Exception("Export round trip");
            saved.Cell("A1").Value = 7;
            book.RecalculateAllFormulas();
            if (saved.Cell("C1").GetDouble() != 3) throw new Exception("Exported formula recalculation");
        }
        finally { File.Delete(path); window.Close(); }
        var release = PortableRelease.Parse("""{"tag_name":"v1.2.1","assets":[{"name":"DynaMate.exe","browser_download_url":"https://github.com/jwlee8303-sys/Dynamo/releases/download/v1.2.1/DynaMate.exe"}]}""");
        if (release.Version != new Version(1, 2, 1) || release.Download is null ||
            PortableRelease.Parse("""{"tag_name":"v1.2.1","assets":[]}""").Download is not null)
            throw new Exception("Portable release asset selection");
        Console.WriteLine("PASS: ReoGrid WPF editing, range selection, formula bar, precision, XLSX and portable asset selection.");
    }
}
