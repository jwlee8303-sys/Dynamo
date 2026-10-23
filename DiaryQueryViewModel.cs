using System.ComponentModel;
using System.Data;
using System.Runtime.CompilerServices;

namespace Dynamo;

public sealed class DiaryQueryViewModel(DiaryRepository repository, DatabaseSettings settings) : INotifyPropertyChanged
{
    public DiaryQueryResult? Result { get; private set; }
    public List<FieldDefinition> DateFields { get; private set; } = [];
    public List<FieldDefinition> SearchFields { get; private set; } = [];
    public DiaryStatistics? Statistics { get; private set; }
    public string StatisticsText => Statistics?.Summary ?? "숫자형 통계 대상 항목을 선택해 주세요.";
    public DataView? Rows => Result?.Table.DefaultView;
    public int Count => Result?.Table.Rows.Count ?? 0;
    public int ChangedRowCount => Result?.ChangedRowCount ?? 0;
    public bool IsDirty => ChangedRowCount > 0;
    public bool CanEdit => settings.AllowQueryEditing;
    string status = "날짜형 항목과 기간을 선택한 뒤 조회해 주세요.";
    public string Status { get => status; set { status = value; Notify(); } }
    public event PropertyChangedEventHandler? PropertyChanged;
    void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    public void LoadDefinitions()
    {
        SearchFields = repository.LoadDefinitions().Where(f => f.IsActive).ToList();
        DateFields = SearchFields.Where(f => f.Kind == FieldKind.Date).ToList();
        Notify(nameof(DateFields));
    }
    public void Clear()
    {
        Result = null; Statistics = null; Notify(nameof(StatisticsText)); Notify(nameof(Rows)); Notify(nameof(Count)); Notify(nameof(ChangedRowCount));
    }
    public void Query(long fieldId, DateTime start, DateTime end)
    {
        Apply(repository.Query(new DiaryQueryOptions(fieldId, start, end)), start, end);
    }
    public Task<DiaryQueryResult> FetchAsync(DiaryQueryOptions options, CancellationToken cancellation, long? statisticsId, bool statisticsOnly = false) =>
        Task.Run(() => repository.Query(options, cancellation, statisticsId, statisticsOnly), cancellation);
    public void ApplyStatistics(DiaryStatistics? statistics) { Statistics = statistics; Notify(nameof(StatisticsText)); }
    public DiaryQueryResult Fetch(DiaryQueryOptions options, long? statisticsId = null) => repository.Query(options, default, statisticsId);
    public void Apply(DiaryQueryResult result, DateTime start, DateTime end, bool replaceStatistics = true)
    {
        Result = result;
        if (replaceStatistics) { Statistics = result.Statistics; Notify(nameof(StatisticsText)); }
        Result.Table.ColumnChanged += (_, _) => Notify(nameof(ChangedRowCount));
        Result.Table.RowChanged += (_, _) => Notify(nameof(ChangedRowCount));
        Notify(nameof(Rows)); Notify(nameof(Count)); Notify(nameof(ChangedRowCount));
        Status = $"조회 {Count}건 · {start:yyyy-MM-dd} ~ {end:yyyy-MM-dd} (양 끝 날짜 포함)";
    }
    public int Save()
    {
        if (Result is null) return 0;
        int count = repository.SaveQueryChanges(Result, settings);
        Notify(nameof(ChangedRowCount)); Status = $"{count}행의 변경 내용과 수정 이력을 저장했습니다."; return count;
    }
    public void Discard()
    {
        Result?.Table.RejectChanges(); Notify(nameof(ChangedRowCount));
    }
}
