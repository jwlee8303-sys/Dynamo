using System.ComponentModel;
using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Dynamo;

public sealed class DiaryViewModel : INotifyPropertyChanged
{
    readonly DiaryRepository repository;
    readonly HashSet<long> deletedIds = [];
    readonly Dictionary<string, HashSet<long>> sessionHiddenFields = new(StringComparer.OrdinalIgnoreCase);
    List<FieldDefinition> storedFields = [];
    string? entryDatabasePath;
    public bool SessionVisibilityOnly { get; }
    public DiaryEntryRequest EntryRequest { get; private set; } = new();
    public List<FieldDefinition> DateFields => Fields.Where(f => f.Kind == FieldKind.Date).ToList();
    public List<FieldDefinition> Fields { get; private set; } = [];
    public List<FieldDefinition> ActiveFields => Fields.Where(f => f.IsActive).OrderBy(f => f.DisplayOrder).ToList();
    public DataTable Table { get; private set; } = DiaryRepository.CreateTable([]);
    public DataView Rows => Table.DefaultView;
    public long Revision { get; private set; }
    public bool HasLegacyRecords { get; private set; }
    public bool IsDirty => deletedIds.Count > 0 || Table.Rows.Cast<DataRow>().Any(row => row.RowState != DataRowState.Unchanged);
    string status = "설정에서 DB를 연결해 주세요.";
    public string Status { get => status; set { status = value; Notify(); } }
    public event PropertyChangedEventHandler? PropertyChanged;
    public DiaryViewModel(DiaryRepository repository, bool sessionVisibilityOnly = false)
    { this.repository = repository; SessionVisibilityOnly = sessionVisibilityOnly; }
    void Notify([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));

    public void Reload()
    {
        if (SessionVisibilityOnly) { ApplyEntrySnapshot(repository.LoadEntry(EntryRequest)); return; }
        var snapshot = repository.Load();
        ApplySnapshot(snapshot);
    }
    public void ApplyEntrySnapshot(DiaryEntrySnapshot entry)
    {
        storedFields = entry.Snapshot.Fields; entryDatabasePath = entry.DatabasePath; EntryRequest = entry.Request;
        if (!sessionHiddenFields.TryGetValue(entry.DatabasePath, out var hidden))
            sessionHiddenFields[entry.DatabasePath] = hidden = [];
        ApplySnapshot(entry.Snapshot with { Fields = storedFields.Select(f => f with { IsActive = !hidden.Contains(f.Id) }).ToList() });
        Status = EntryRequest.Start.HasValue
            ? Table.Rows.Count == 0 ? "기간에 해당하는 시험일지가 없습니다." : $"기간 조회 {Table.Rows.Count}건 · 날짜·ID 오름차순"
            : EntryRequest.DateFieldId is null ? $"날짜형 항목 없음 · ID 기준 최근 {Table.Rows.Count}건"
            : $"최근 {Table.Rows.Count}건 (최대 5건) · 최신 기록이 마지막 행에 표시됩니다.";
    }
    void ApplySnapshot(DiarySnapshot snapshot)
    {
        Fields = snapshot.Fields; Table = snapshot.Table; Revision = snapshot.Revision; HasLegacyRecords = snapshot.HasLegacyRecords;
        deletedIds.Clear();
        Table.ColumnChanged += (_, _) => Notify(nameof(IsDirty));
        Table.RowChanged += (_, _) => Notify(nameof(IsDirty));
        Table.RowDeleted += (_, _) => Notify(nameof(IsDirty));
        Notify(nameof(Fields)); Notify(nameof(ActiveFields)); Notify(nameof(Rows)); Notify(nameof(IsDirty)); Notify(nameof(HasLegacyRecords));
        Notify(nameof(DateFields));
        Status = $"{Table.Rows.Count}행 · 항목 {ActiveFields.Count}개 · 조회 완료";
    }

    public void Clear()
    {
        Fields = []; Table = DiaryRepository.CreateTable([]); deletedIds.Clear(); HasLegacyRecords = false;
        storedFields = []; entryDatabasePath = null; EntryRequest = new();
        Notify(nameof(ActiveFields)); Notify(nameof(DateFields)); Notify(nameof(Rows)); Notify(nameof(IsDirty)); Notify(nameof(HasLegacyRecords));
    }

    // 저장 대상 항목. 화면에서만 숨긴 항목(세션 숨김)도 DB에서 활성이면 저장·검증 대상에 포함한다.
    IEnumerable<FieldDefinition> PersistedActiveFields => SessionVisibilityOnly ? storedFields.Where(f => f.IsActive) : ActiveFields;
    public List<FieldDefinition> PersistedDateFields => PersistedActiveFields.Where(f => f.Kind == FieldKind.Date).ToList();
    IReadOnlyList<FieldDefinition> SaveTargetFields => SessionVisibilityOnly ? storedFields : Fields;

    DataRow NewDraft()
    {
        var row = Table.NewRow(); row["_key"] = Guid.NewGuid().ToString("N");
        // 숨긴 항목도 기본값을 채워 저장 시 기본값 기록과 필수 검증이 우회되지 않게 한다.
        foreach (var field in PersistedActiveFields) row[field.ColumnName] = DiaryRepository.CellValue(field, field.DefaultValue);
        return row;
    }
    // 숨긴 항목이 원인인 검증 오류에는 해결 방법을 덧붙인다.
    ArgumentException WithHiddenHint(ArgumentException error)
    {
        if (!SessionVisibilityOnly) return error;
        var hidden = storedFields.Where(f => f.IsActive && !Fields.Any(v => v.Id == f.Id && v.IsActive)).Select(f => f.Name);
        return hidden.Any(name => error.Message.Contains(name, StringComparison.OrdinalIgnoreCase))
            ? new ArgumentException(error.Message + "\n숨긴 항목이 원인입니다. 항목 관리에서 해당 항목을 표시하고 값을 입력해 주세요.", error) : error;
    }
    public DataRow AddRow()
    {
        if (ActiveFields.Count == 0) throw new InvalidOperationException("먼저 입력 항목을 추가해 주세요.");
        var row = NewDraft(); Table.Rows.Add(row); Notify(nameof(IsDirty)); Status = "새 행을 추가했습니다. 저장 버튼으로 반영해 주세요."; return row;
    }
    public void DeleteRows(IEnumerable<DataRow> selected)
    {
        foreach (var row in selected.Distinct().ToList())
        {
            if (!row.IsNull("_id")) deletedIds.Add((long)row["_id"]);
            Table.Rows.Remove(row);
        }
        Notify(nameof(IsDirty)); Status = "행 삭제를 예약했습니다. 저장 전에는 DB에 반영되지 않습니다.";
    }
    public void ClearCells(IEnumerable<(DataRow Row, FieldDefinition Field)> cells)
    {
        foreach (var (row, field) in cells) row[field.ColumnName] = field.Kind == FieldKind.Checkbox ? DBNull.Value : "";
        Notify(nameof(IsDirty));
    }
    public void Discard()
    {
        deletedIds.Clear();
        Table.RejectChanges();
        Notify(nameof(IsDirty));
        Status = "저장하지 않은 변경 내용을 취소했습니다.";
    }
    public void Save()
    {
        if (!IsDirty) { Status = "저장할 변경 내용이 없습니다."; return; }
        try { repository.SaveRows(Table, SaveTargetFields, deletedIds, Revision); }
        catch (ArgumentException error) { throw WithHiddenHint(error); }
        deletedIds.Clear(); Revision++;
        if (!SessionVisibilityOnly) Reload();
        Status = "시험일지를 저장했습니다.";
    }
    // UI 스레드를 막지 않는 저장. 호출하는 화면은 저장 중 표·버튼 조작을 막아야 한다.
    public async Task SaveAsync()
    {
        if (!IsDirty) { Status = "저장할 변경 내용이 없습니다."; return; }
        Status = "저장 중입니다…";
        try { await repository.SaveRowsAsync(Table, SaveTargetFields, deletedIds.ToArray(), Revision); }
        catch (ArgumentException error) { throw WithHiddenHint(error); }
        deletedIds.Clear(); Revision++;
        if (!SessionVisibilityOnly) ApplySnapshot(await Task.Run(repository.Load));
        Status = "시험일지를 저장했습니다.";
    }
    public List<RuleConflict> PreviewRuleConflicts(IReadOnlyList<FieldDefinition> fields) => repository.PreviewRuleConflicts(fields);
    public bool CanSaveValidationRules => repository.CanSaveRules;
    public FieldDeletionPlan? PreviewFieldDeletion(long id)
    {
        if (IsDirty) throw new InvalidOperationException("시험일지 행 변경 내용을 먼저 저장하거나 취소해 주세요.");
        if (!repository.PrepareFieldDeletion(id)) return null;
        Reload(); // A pending lookup edit may have been saved during preparation.
        return repository.InspectFieldDeletion(id, Revision);
    }
    public FieldDeletionResult? DeleteField(FieldDeletionPlan plan, Func<FieldDeletionPlan, bool> confirm)
    {
        if (IsDirty) throw new InvalidOperationException("시험일지 행 변경 내용을 먼저 저장하거나 취소해 주세요.");
        var result = repository.DeleteField(plan, confirm);
        if (result is not null && Revision != result.Revision)
            try { RefreshAfterFieldDeletion(plan.FieldId); }
            catch (Exception error) { result = result with { Warnings = result.Warnings.Append("삭제는 완료되었으나 작성 데이터 재조회 실패: " + error.Message).ToArray() }; }
        return result;
    }
    public async Task<FieldDeletionResult?> DeleteFieldAsync(FieldDeletionPlan plan, Func<FieldDeletionPlan, bool> confirm)
    {
        if (IsDirty) throw new InvalidOperationException("시험일지 행 변경 내용을 먼저 저장하거나 취소해 주세요.");
        var result = await repository.DeleteFieldAsync(plan, confirm);
        if (result is not null && Revision != result.Revision)
            try { RefreshAfterFieldDeletion(plan.FieldId); }
            catch (Exception error) { result = result with { Warnings = result.Warnings.Append("삭제는 완료되었으나 작성 데이터 재조회 실패: " + error.Message).ToArray() }; }
        return result;
    }
    public void RefreshAfterFieldDeletion(long id)
    {
        if (entryDatabasePath is not null && sessionHiddenFields.TryGetValue(entryDatabasePath, out var hidden)) hidden.Remove(id);
        if (EntryRequest.DateFieldId == id)
            EntryRequest = Fields.Any(f => f.Id != id && f.Kind == FieldKind.Date)
                ? EntryRequest with { DateFieldId = null } : new();
        Reload();
    }
    public void SaveFields(IReadOnlyList<FieldDefinition> fields, bool allowRuleConflicts = false)
    {
        if (IsDirty) throw new InvalidOperationException("행 변경 내용을 먼저 저장하거나 다시 조회해 주세요.");
        if (SessionVisibilityOnly)
        {
            if (entryDatabasePath is null) throw new InvalidOperationException("연결된 DB가 없습니다.");
            var persisted = fields.Select((f, index) => f with {
                Name = f.Name.Trim(), DisplayOrder = index,
                IsActive = storedFields.FirstOrDefault(old => old.Id == f.Id)?.IsActive ?? true
            }).ToList();
            if (!persisted.SequenceEqual(storedFields)) repository.SaveFields(persisted, Revision, allowRuleConflicts);
            // Resolve IDs after adding/renaming fields. Visibility itself is never persisted.
            var actual = repository.LoadDefinitions();
            var hiddenNames = fields.Where(f => !f.IsActive).Select(f => f.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            sessionHiddenFields[entryDatabasePath] = actual.Where(f => hiddenNames.Contains(f.Name)).Select(f => f.Id).ToHashSet();
            Reload(); return;
        }
        repository.SaveFields(fields, Revision, allowRuleConflicts); Reload();
    }
    public string CopyRows(IEnumerable<DataRow> rows) => DiaryClipboard.Write(rows.Select(row => ActiveFields.Select(f => DiaryValue.Format(row[f.ColumnName]))));

    public void Paste(string text, IReadOnlyList<DataRow> targetRows, int startField, bool append)
    {
        if (text.Length == 0) return;
        var fields = ActiveFields;
        if (fields.Count == 0) throw new InvalidOperationException("먼저 입력 항목을 추가해 주세요.");
        if (startField < 0 || startField >= fields.Count) throw new ArgumentException("붙여넣을 시작 셀을 선택해 주세요.");
        var matrix = DiaryClipboard.Read(text);
        var normalized = new List<object[]>();
        for (int r = 0; r < matrix.Count; r++)
        {
            if (matrix[r].Count + startField > fields.Count) throw new ArgumentException($"{r + 1}행의 열 수가 입력 항목 수를 초과합니다. ID와 열 제목은 제외하고 복사해 주세요.");
            normalized.Add(matrix[r].Select((value, col) =>
            {
                var field = fields[startField + col];
                try { return DiaryRepository.CellValue(field, DiaryValue.Normalize(field, value, false)); }
                catch (ArgumentException error) { throw new ArgumentException($"붙여넣기 {r + 1}행 {col + 1}열: {error.Message}"); }
            }).ToArray());
        }
        // All cells are validated before the first row is changed.
        for (int r = 0; r < normalized.Count; r++)
        {
            var row = !append && r < targetRows.Count ? targetRows[r] : NewDraft();
            for (int col = 0; col < normalized[r].Length; col++) row[fields[startField + col].ColumnName] = normalized[r][col];
            if (row.RowState == DataRowState.Detached) Table.Rows.Add(row);
        }
        Notify(nameof(IsDirty)); Status = $"{normalized.Count}행을 붙여넣었습니다. 저장 버튼으로 반영해 주세요.";
    }

    public void Filter(FieldDefinition? field, string operation, string query)
    {
        if (field is null || string.IsNullOrEmpty(query)) { Rows.RowFilter = ""; Status = $"전체 {Table.Rows.Count}행"; return; }
        var normalized = operation == "포함" ? query : DiaryValue.Normalize(field, query);
        if (operation is ">=" or "<=" && field.Kind is not (FieldKind.Number or FieldKind.Date))
            throw new ArgumentException("범위 비교는 실수와 날짜 항목에서만 사용할 수 있습니다.");
        var matching = new List<string>();
        foreach (DataRow row in Table.Rows)
        {
            var value = DiaryValue.Normalize(field, row[field.ColumnName], false);
            bool match;
            if (operation == "포함") match = value.Contains(query, StringComparison.OrdinalIgnoreCase);
            else if (operation == "같음") match = value.Equals(normalized, StringComparison.OrdinalIgnoreCase);
            else
            {
                if (value.Length == 0) continue;
                int compare = field.Kind == FieldKind.Number ? double.Parse(value, CultureInfo.InvariantCulture).CompareTo(double.Parse(normalized, CultureInfo.InvariantCulture)) : string.CompareOrdinal(value, normalized);
                match = operation == ">=" ? compare >= 0 : compare <= 0;
            }
            if (match) matching.Add("'" + row["_key"] + "'");
        }
        Rows.RowFilter = matching.Count == 0 ? "1=0" : "[_key] IN (" + string.Join(',', matching) + ")";
        Status = $"검색 결과 {Rows.Count}행 / 전체 {Table.Rows.Count}행 · 변경 후 검색 버튼을 다시 누르면 결과가 갱신됩니다.";
    }
}
