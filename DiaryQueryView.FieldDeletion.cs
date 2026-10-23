using System.Windows;

namespace Dynamo;

public partial class DiaryQueryView
{
    void FieldDeleting(object? sender, FieldDeletingEventArgs e) => Dispatcher.Invoke(() =>
    {
        if (e.Cancel) return;
        CancelQuery(); if (!ResolvePendingChanges("입력 항목을 영구 삭제하기 전에 조회 탭의 변경사항을 처리합니다.")) e.Cancel = true;
    });
    void FieldDeleted(object? sender, FieldDeletedEventArgs e) => Dispatcher.Invoke(() =>
    {
        if (!string.Equals(database?.CurrentPath,e.Plan.DatabasePath,StringComparison.OrdinalIgnoreCase)) return;
        CancelQuery(); long id = e.Plan.FieldId;
        columnFilters.Remove(id); if (sortField == id) { sortField = null; sortDescending = false; }
        foreach (var column in columnFields.Where(p => p.Value?.Id == id).Select(p => p.Key).ToArray())
        { QueryGrid.Columns.Remove(column); columnFields.Remove(column); }
        Model?.Result?.Fields.RemoveAll(f => f.Id == id);
        if (Model?.Result?.Table.Columns.Contains("F" + id) == true) Model.Result.Table.Columns.Remove("F" + id);
        Exception? settingsError = null;
        try
        {
            var hidden = settings!.HiddenQueryFields(e.Plan.DatabasePath);
            if (hidden.Remove(id)) settings.SaveHiddenQueryFields(e.Plan.DatabasePath, hidden);
        }
        catch (Exception error) { settingsError = error; }
        RefreshMetadata(); Model!.ApplyStatistics(null); UpdateVisibleColumnCount();
        if (Model.DateFields.Count == 0)
        {
            Model.Clear(); QueryGrid.Columns.Clear(); columnFields.Clear(); UpdateVisibleColumnCount(); RefreshAccess();
            Model.Status = "활성 날짜형 항목이 없어 기간 조회를 할 수 없습니다. 다른 시험 기록과 이력은 유지됩니다.";
        }
        else
        {
            QueryGrid.IsReadOnly = true; SaveChangesButton.IsEnabled = false;
            ScheduleQuery(false, force: true);
        }
        if (settingsError is not null) throw new InvalidOperationException("열 표시 설정에서 삭제 항목을 정리하지 못했습니다. 다른 설정은 유지했습니다.", settingsError);
    });
}
