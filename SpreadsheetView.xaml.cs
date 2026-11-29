using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.ComponentModel;

namespace Dynamo;

public partial class SpreadsheetView : UserControl, IDisposable
{
    const int RowCount = 200, ColumnCount = 26;
    readonly SpreadsheetModel model = new();
    readonly Row[] rows;
    string selected = "A1";

    sealed class Row(SpreadsheetModel model, int number) : INotifyPropertyChanged
    {
        public int Number { get; } = number;
        public string this[int column] => model.Display(CellAddress(Number, column));
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Refresh() => PropertyChanged?.Invoke(this, new("Item[]"));
    }

    static string CellAddress(int row, int column) => $"{(char)('A' + column)}{row}";

    public SpreadsheetView()
    {
        InitializeComponent();
        rows = Enumerable.Range(1, RowCount).Select(n => new Row(model, n)).ToArray();
        for (int i = 0; i < ColumnCount; i++)
            Cells.Columns.Add(new DataGridTextColumn { Header = ((char)('A' + i)).ToString(),
                Width = 88, Binding = new Binding($"[{i}]") { Mode = BindingMode.OneWay } });
        Cells.ItemsSource = rows;
        Cells.CurrentCell = new(rows[0], Cells.Columns[0]);
        Address.Text = selected;
    }

    void LoadingRow(object sender, DataGridRowEventArgs e) => e.Row.Header = ((Row)e.Row.Item).Number;
    void CellChanged(object? sender, EventArgs e)
    {
        if (Cells.CurrentCell.Item is not Row row || Cells.CurrentCell.Column?.Header is not string columnName) return;
        var next = $"{columnName}{row.Number}";
        if (next == selected) return;
        if (!Apply())
        {
            int column = selected[0] - 'A', index = int.Parse(selected[1..]) - 1;
            Cells.CurrentCell = new(rows[index], Cells.Columns[column]);
            return;
        }
        Address.Text = selected = next;
        Formula.Text = model.Input(next);
    }

    bool Apply()
    {
        if (model.Input(selected) == Formula.Text) return true;
        try
        {
            model.Set(selected, Formula.Text);
            foreach (var row in rows) row.Refresh();
            return true;
        }
        catch (ArgumentException error)
        {
            MessageBox.Show(error.Message, "엑셀시트", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    void ApplyClick(object sender, RoutedEventArgs e) => Apply();
    void FormulaKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; if (Apply()) Cells.Focus(); }
        if (e.Key == Key.Escape) { Formula.Text = model.Input(selected); Cells.Focus(); e.Handled = true; }
    }
    void EditCell(object sender, MouseButtonEventArgs e) { Formula.Focus(); Formula.SelectAll(); }
    void StartTyping(object sender, TextCompositionEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text)) return;
        Formula.Focus(); Formula.Text = e.Text; Formula.CaretIndex = Formula.Text.Length; e.Handled = true;
    }
    void GridKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F2) { Formula.Focus(); Formula.SelectAll(); e.Handled = true; }
        if (e.Key == Key.Delete) { Formula.Clear(); Apply(); e.Handled = true; }
    }

    void ExportClick(object sender, RoutedEventArgs e) => Export();
    bool Export()
    {
        if (!Apply()) return false;
        var dialog = new SaveFileDialog { Filter = "Excel 통합 문서 (*.xlsx)|*.xlsx", FileName = "엑셀시트.xlsx" };
        if (dialog.ShowDialog() != true) return false;
        try { model.Export(dialog.FileName); return true; }
        catch (Exception error) { MessageBox.Show(error.Message, "내보내기 실패"); return false; }
    }

    public bool ConfirmClose()
    {
        if (!model.Modified && model.Input(selected) == Formula.Text) return true;
        return MessageBox.Show("엑셀시트 변경 내용을 Excel 파일로 저장할까요?", "엑셀시트",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => Export(),
            MessageBoxResult.No => true,
            _ => false
        };
    }
    public void Dispose() => model.Dispose();
}
