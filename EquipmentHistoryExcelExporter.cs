using System.Globalization;
using System.IO;
using ClosedXML.Excel;

namespace Dynamo;

public static class EquipmentHistoryExcelExporter
{
    // 조회된 장비이력을 .xlsx로 저장한다. 사용자 입력은 수식이 아닌 문자열로만 기록한다.
    public static void Export(string path, IReadOnlyList<HistoryEntry> entries)
    {
        if (!Path.GetExtension(path).Equals(".xlsx", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException(".xlsx 파일을 선택해 주세요.");
        if (entries.Count == 0) throw new ArgumentException("내보낼 장비이력이 없습니다. 먼저 조회해 주세요.");
        if (entries.Count >= 1048576) throw new ArgumentException("Excel의 행 한도를 초과했습니다.");
        using var book = new XLWorkbook(); var sheet = book.AddWorksheet("장비이력");
        string[] headers = ["일자", "내용", "첨부 이미지"];
        for (int c = 0; c < headers.Length; c++) sheet.Cell(1, c + 1).Value = headers[c];
        for (int r = 0; r < entries.Count; r++)
        {
            var entry = entries[r];
            var date = sheet.Cell(r + 2, 1);
            date.Value = DateTime.ParseExact(entry.Date, EquipmentHistoryRepository.DateFormat, CultureInfo.InvariantCulture);
            date.Style.DateFormat.Format = "yyyy-mm-dd";
            sheet.Cell(r + 2, 2).Value = entry.Content;
            sheet.Cell(r + 2, 3).Value = string.Join("\n", entry.Images);
        }
        var header = sheet.Range(1, 1, 1, headers.Length);
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#172437"); header.Style.Font.FontColor = XLColor.White; header.Style.Font.Bold = true;
        var body = sheet.Range(2, 1, entries.Count + 1, headers.Length);
        body.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top; body.Style.Alignment.WrapText = true;
        sheet.Column(1).Width = 14; sheet.Column(2).Width = 70; sheet.Column(3).Width = 34;
        sheet.Range(1, 1, entries.Count + 1, headers.Length).SetAutoFilter(); sheet.SheetView.FreezeRows(1);
        sheet.Rows(2, entries.Count + 1).AdjustToContents();
        // 같은 폴더의 임시 파일에 먼저 써서 실패해도 기존 통합 문서가 손상되지 않게 한다.
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, ".history-export-" + Guid.NewGuid().ToString("N") + ".xlsx");
        try { book.SaveAs(temporary); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
