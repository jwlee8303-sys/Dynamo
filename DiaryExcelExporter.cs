using System.Data;
using System.Globalization;
using System.IO;
using ClosedXML.Excel;

namespace Dynamo;

public sealed record DiaryExportColumn(string Key, string Header, FieldKind Kind);

public static class DiaryExcelExporter
{
    public static void Export(string path, IEnumerable<DataRow> source, IReadOnlyList<DiaryExportColumn> columns)
    {
        if (columns.Count == 0) throw new ArgumentException("내보낼 표시 열을 하나 이상 선택해 주세요.");
        if (!Path.GetExtension(path).Equals(".xlsx", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException(".xlsx 파일을 선택해 주세요.");
        var rows = source.ToList();
        if (rows.Count >= 1048576 || columns.Count > 16384) throw new ArgumentException("Excel의 행 또는 열 한도를 초과했습니다.");
        using var book = new XLWorkbook(); var sheet = book.AddWorksheet("시험일지 조회");
        for (int c = 0; c < columns.Count; c++)
        {
            var column = columns[c]; sheet.Cell(1, c + 1).Value = column.Header;
            for (int r = 0; r < rows.Count; r++)
            {
                var raw = rows[r][column.Key]; if (raw is DBNull || raw is null || raw.ToString() == "") continue;
                var cell = sheet.Cell(r + 2, c + 1); string text = Convert.ToString(raw, CultureInfo.InvariantCulture)!;
                switch (column.Kind)
                {
                    case FieldKind.Number:
                        var number = double.Parse(text, CultureInfo.InvariantCulture);
                        if (!double.IsFinite(number)) throw new ArgumentException("내보낼 숫자에 유한하지 않은 값이 있습니다.");
                        cell.Value = number; break;
                    case FieldKind.Date:
                        cell.Value = DateTime.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture); cell.Style.DateFormat.Format = "yyyy-mm-dd"; break;
                    case FieldKind.Checkbox: cell.Value = Convert.ToBoolean(raw, CultureInfo.InvariantCulture); break;
                    default: cell.Value = text; break; // Never interpret user text as a formula.
                }
            }
        }
        var header = sheet.Range(1, 1, 1, columns.Count);
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#594078"); header.Style.Font.FontColor = XLColor.White; header.Style.Font.Bold = true;
        sheet.Range(1, 1, rows.Count + 1, columns.Count).SetAutoFilter(); sheet.SheetView.FreezeRows(1);
        sheet.Columns(1, columns.Count).AdjustToContents();
        foreach (var column in sheet.Columns(1, columns.Count)) column.Width = Math.Clamp(column.Width + 2, 12, 60);
        // Write to a sibling file first so a failed export cannot damage an existing workbook.
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, ".diary-export-" + Guid.NewGuid().ToString("N") + ".xlsx");
        try { book.SaveAs(temporary); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
