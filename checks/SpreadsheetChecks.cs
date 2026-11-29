using ClosedXML.Excel;
using Dynamo;
using System.IO;

static class SpreadsheetChecks
{
    public static void Run()
    {
        using var view = new SpreadsheetView();
        var window = new System.Windows.Window { Content = view, Width = 640, Height = 400 };
        window.Show();
        window.UpdateLayout();
        var grid = (System.Windows.Controls.DataGrid)view.FindName("Cells");
        var formula = (System.Windows.Controls.TextBox)view.FindName("Formula");
        formula.Text = "3";
        grid.CurrentCell = new(grid.Items[0], grid.Columns[1]);
        formula.Text = "=A1*2";
        grid.CurrentCell = new(grid.Items[1], grid.Columns[1]);
        window.UpdateLayout();
        var value = (System.Windows.Controls.TextBlock)grid.Columns[1].GetCellContent(grid.Items[0]);
        if (value.Text != "6") throw new Exception("Worksheet grid result: " + value.Text);
        grid.CurrentCell = new(grid.Items[0], grid.Columns[1]);
        if (formula.Text != "=A1*2") throw new Exception("Worksheet formula bar selection");
        window.Close();
        using var model = new SpreadsheetModel();
        model.Set("A1", "2");
        model.Set("A2", "4");
        model.Set("B1", "=A1*A2");
        model.Set("C1", "=SUM(A1:A2)+AVERAGE(A1:A2)+MIN(A1:A2)+MAX(A1:A2)+B1");
        if (model.Display("C1") != "23") throw new Exception("Initial formula value");
        model.Set("A1", "6");
        if (model.Display("C1") != "49") throw new Exception("Dependent recalculation");
        try { model.Set("A1", "=B1"); throw new Exception("Cycle accepted"); }
        catch (ArgumentException) { }
        if (model.Display("C1") != "49") throw new Exception("Cycle recovery");
        model.Set("D1", "시험");
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.xlsx");
        try
        {
            model.Export(path);
            using var book = new XLWorkbook(path);
            var sheet = book.Worksheet(1);
            if (sheet.Cell("D1").GetString() != "시험" || sheet.Cell("B1").FormulaA1 != "A1*A2" ||
                sheet.Cell("C1").GetDouble() != 49 || model.Modified) throw new Exception("Export round trip");
            sheet.Cell("A2").Value = 2;
            if (sheet.Cell("C1").GetDouble() != 32) throw new Exception("Exported formula recalculation");
        }
        finally { File.Delete(path); }

        var release = PortableRelease.Parse("""{"tag_name":"v1.2.1","assets":[{"name":"DynaMate.exe","browser_download_url":"https://github.com/jwlee8303-sys/Dynamo/releases/download/v1.2.1/DynaMate.exe"}]}""");
        if (release.Version != new Version(1, 2, 1) || release.Download is null ||
            PortableRelease.Parse("""{"tag_name":"v1.2.1","assets":[]}""").Download is not null)
            throw new Exception("Portable release asset selection");
        Console.WriteLine("PASS: spreadsheet recalculation, cycles, XLSX round trip and portable asset selection.");
    }
}
