using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ClosedXML.Excel;
using Microsoft.Win32;
using unvell.ReoGrid;
using unvell.ReoGrid.DataFormat;
using unvell.ReoGrid.Actions;
using unvell.ReoGrid.IO;

namespace Dynamo;

public partial class SpreadsheetView : UserControl, IDisposable
{
    Worksheet Sheet => GridEditor.CurrentWorksheet;
    bool modified;
    CellPosition barPosition;
    ReferenceEdit? picking;
    record ReferenceEdit(CellPosition Origin, string Text, int Start, int Length, bool FromBar);
    string? lastReferenceText;
    int lastReferenceStart, lastReferenceEnd;

    // Keep the original number for calculations. Only substitute the numeric result's display text.
    sealed class ResultFormatter(IDataFormatter standard) : IDataFormatter
    {
        public bool PerformTestFormat() => standard.PerformTestFormat();
        public string FormatCell(Cell cell)
        {
            string formatted = standard.FormatCell(cell);
            return formatted != null && cell.HasFormula && cell.Data is double value
                ? value.ToString("0.##", CultureInfo.CurrentCulture) : formatted!;
        }
    }

    public SpreadsheetView()
    {
        InitializeComponent();
        var formats = DataFormatterManager.Instance.DataFormatters;
        if (formats[CellDataFormatFlag.General] is not ResultFormatter)
            formats[CellDataFormatFlag.General] = new ResultFormatter(formats[CellDataFormatFlag.General]);
        GridEditor.SheetTabVisible = false;
        Sheet.Name = "엑셀시트";
        Sheet.SelectionMode = WorksheetSelectionMode.Range;
        Sheet.CellDataChanged += (_, _) => { modified = true; RefreshBar(); };
        Sheet.RangeDataChanged += (_, _) => { modified = true; RefreshBar(); };
        GridEditor.ActionPerformed += (_, _) => modified = true;
        GridEditor.Undid += (_, _) => { modified = true; RefreshBar(); };
        GridEditor.Redid += (_, _) => { modified = true; RefreshBar(); };
        Sheet.SelectionRangeChanged += (_, _) => RefreshBar();
        Sheet.FocusPosChanged += (_, _) => RefreshBar();
        Sheet.CellEditTextChanging += (_, e) => { if (picking == null) Formula.Text = e.Text; };
        Sheet.AfterCellEdit += (_, _) => Dispatcher.BeginInvoke(RefreshBar, DispatcherPriority.Background);
        RefreshBar();
    }

    string Raw(CellPosition pos)
    {
        var cell = Sheet.GetCell(pos);
        return cell?.HasFormula == true ? "=" + cell.Formula : Convert.ToString(cell?.Data, CultureInfo.CurrentCulture) ?? "";
    }

    void RefreshBar()
    {
        if (picking != null || Formula.IsKeyboardFocusWithin || Sheet.IsEditing) return;
        barPosition = Sheet.FocusPos;
        Address.Text = Sheet.SelectionRange.ToAddress();
        Formula.Text = Raw(barPosition);
    }

    void CommitBar()
    {
        if (Formula.Text != Raw(barPosition)) GridEditor.DoAction(new SetCellDataAction(barPosition, Formula.Text));
    }

    void FormulaLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (picking == null && !Sheet.IsEditing) CommitBar();
    }

    void FormulaKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Tab or Key.Escape)) return;
        e.Handled = true;
        if (e.Key == Key.Escape) Formula.Text = Raw(barPosition);
        else CommitBar();
        GridEditor.Focus();
        if (e.Key != Key.Escape) MoveAfterEntry(e.Key);
        RefreshBar();
    }

    void SheetKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Tab) || Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        if (Sheet.IsEditing) Sheet.EndEdit(EndEditReason.NormalFinish);
        MoveAfterEntry(e.Key);
        e.Handled = true;
    }

    void MoveAfterEntry(Key key)
    {
        bool reverse = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (key == Key.Enter)
        {
            if (reverse) Sheet.MoveSelectionUp(); else Sheet.MoveSelectionDown();
        }
        else if (reverse) Sheet.MoveSelectionLeft(); else Sheet.MoveSelectionRight();
    }

    // V3 commits its editor on focus loss. Stash the draft before normal mouse selection,
    // then reopen the originating editor with the selected address on mouse-up.
    void BeginReference(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || !ReferenceEquals(e.OriginalSource, GridEditor)) return;
        var input = Keyboard.FocusedElement as TextBox;
        bool fromBar = ReferenceEquals(input, Formula);
        if (input == null || (!fromBar && !Sheet.IsEditing) || !input.Text.StartsWith('=')) return;
        int start = input.SelectionStart, length = input.SelectionLength;
        if (length == 0 && input.Text == lastReferenceText && start == lastReferenceEnd)
        {
            start = lastReferenceStart;
            length = lastReferenceEnd - start;
        }
        else if (length == 0 && !"=+-*/^(,:&<>".Contains(input.Text[..start].TrimEnd().LastOrDefault())) return;
        picking = new(fromBar ? barPosition : Sheet.EditingCell.Position, input.Text, start, length, fromBar);
        if (Sheet.IsEditing) Sheet.EndEdit(EndEditReason.Cancel);
    }

    void FinishReference(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || picking is not { } draft) return;
        var range = Sheet.SelectionRange;
        string address = range.Rows == 1 && range.Cols == 1
            ? new CellPosition(range.Row, range.Col).ToAddress()
            : range.ToAddress();
        string text = draft.Text.Remove(draft.Start, draft.Length).Insert(draft.Start, address);
        picking = null;
        Sheet.SelectionRange = new RangePosition(draft.Origin.Row, draft.Origin.Col, 1, 1);
        Sheet.FocusPos = draft.Origin;
        barPosition = draft.Origin;
        Address.Text = draft.Origin.ToAddress();
        Formula.Text = text;
        if (draft.FromBar) Formula.Focus();
        else Sheet.StartEdit(draft.Origin, text);
        if (Keyboard.FocusedElement is TextBox input) input.Select(draft.Start + address.Length, 0);
        lastReferenceText = text;
        lastReferenceStart = draft.Start;
        lastReferenceEnd = draft.Start + address.Length;
    }

    void ExportClick(object sender, RoutedEventArgs e) => Export();
    bool Export()
    {
        var dialog = new SaveFileDialog { Filter = "Excel 통합 문서 (*.xlsx)|*.xlsx", FileName = "엑셀시트.xlsx" };
        if (dialog.ShowDialog() != true) return false;
        try { SaveWorkbook(dialog.FileName); return true; }
        catch (Exception error) { MessageBox.Show(error.Message, "내보내기 실패"); return false; }
    }

    public void SaveWorkbook(string path)
    {
        if (Formula.IsKeyboardFocusWithin) CommitBar();
        if (Sheet.IsEditing) Sheet.EndEdit(EndEditReason.NormalFinish);
        string temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $"{Guid.NewGuid():N}.xlsx");
        try
        {
            using var stream = new MemoryStream();
            GridEditor.Save(stream, FileFormat.Excel2007);
            // V3 does not serialize the display formatter. Add the matching Excel number format.
            using var source = new MemoryStream(stream.ToArray());
            using var book = new XLWorkbook(source);
            foreach (var cell in book.Worksheet(1).CellsUsed().Where(c => c.HasFormula))
                cell.Style.NumberFormat.Format = "0.##";
            book.CalculateMode = XLCalculateMode.Auto;
            book.FullCalculationOnLoad = true;
            book.SaveAs(temp);
            File.Move(temp, path, true);
            modified = false;
        }
        finally { File.Delete(temp); }
    }

    public bool ConfirmClose()
    {
        if (!modified && !Sheet.IsEditing && (!Formula.IsKeyboardFocusWithin || Formula.Text == Raw(barPosition))) return true;
        return MessageBox.Show("엑셀시트 변경 내용을 Excel 파일로 저장할까요?", "엑셀시트",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => Export(),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    public void Dispose() => GridEditor.Dispose();
}
