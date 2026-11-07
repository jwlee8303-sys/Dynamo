using System.Windows;
using System.Windows.Media;

namespace Dynamo;

// DataGrid 열 머리글에 넣는 데이터. 화면 모양은 테마의 HeaderTemplate이 머리글마다 새로 만든다.
// 머리글에 화면 요소(TextBlock 등)를 직접 넣으면 열 가상화가 머리글을 다시 만들 때
// 요소가 이전 머리글에 붙어 있어 제목이 비어 보이므로, 데이터만 넣는다.

// 작성 탭: 항목 이름과 필수 표시(*)
public sealed class FieldHeader(string name, bool required)
{
    public string Name { get; } = name;
    public Visibility RequiredVisibility { get; } = required ? Visibility.Visible : Visibility.Collapsed;
    public override string ToString() => Name;
}

// 조회 탭: 항목 이름, 정렬 방향, 컬럼 필터 버튼
public sealed class FilterHeader(string name, FieldDefinition field, bool filtered, string? sortGlyph)
{
    public string Name { get; } = name;
    public FieldDefinition Field { get; } = field;
    public string FilterGlyph { get; } = filtered ? "▼●" : "▽";
    public string FilterToolTip { get; } = name + " 컬럼 필터";
    public Brush FilterBrush { get; } = UiTheme.Brush(filtered ? "TextBrush" : "MutedBrush");
    public string SortGlyph { get; } = sortGlyph ?? "";
    public Visibility SortVisibility { get; } = sortGlyph is null ? Visibility.Collapsed : Visibility.Visible;
    public override string ToString() => Name;
}
