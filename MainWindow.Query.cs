using System.Windows;

namespace Dynamo;

public partial class MainWindow
{
    object? activeTab;
    bool changingTab;
    void InitializeQueryNavigation()
    {
        activeTab = MainTabs.SelectedItem;
        MainTabs.SelectionChanged += (_, e) =>
        {
            if (changingTab || !ReferenceEquals(e.Source, MainTabs)) return;
            var next = MainTabs.SelectedItem;
            if (ReferenceEquals(activeTab, QueryTab) && !ReferenceEquals(next, QueryTab)
                && !DiaryQuery.ResolvePendingChanges("다른 탭으로 이동합니다."))
            {
                changingTab = true; MainTabs.SelectedItem = activeTab; changingTab = false; return;
            }
            // 장비이력 탭에서 저장하지 않은 변경이 있으면 다른 탭으로 나가기 전에 확인한다.
            if (ReferenceEquals(activeTab, HistoryTab) && !ReferenceEquals(next, HistoryTab) && !EquipmentHistory.ConfirmLeave())
            {
                changingTab = true; MainTabs.SelectedItem = activeTab; changingTab = false; return;
            }
            activeTab = next;
            if (ReferenceEquals(next, QueryTab)) DiaryQuery.RefreshWhenActivated();
        };
    }
    void ChangeQueryEditing(object sender, RoutedEventArgs e)
    {
        try
        {
            bool previous = App.Settings.AllowQueryEditing;
            bool requested = AllowQueryEditingOption.IsChecked == true;
            if (!DiaryQuery.TrySetEditingAllowed(requested))
            { AllowQueryEditingOption.IsChecked = previous; return; }
        }
        catch (Exception error)
        {
            try { AllowQueryEditingOption.IsChecked = App.Settings.AllowQueryEditing; } catch { AllowQueryEditingOption.IsChecked = false; }
            MessageBox.Show(this, error.Message, "설정 저장 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
