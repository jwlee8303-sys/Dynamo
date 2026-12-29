using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace Dynamo;

public partial class MainWindow
{
    bool databaseInitialized;

    bool ConfirmFolder(string folder) => MessageBox.Show(this,
        $"폴더가 없습니다. 생성하시겠습니까?\n\n{folder}", "DB 폴더 생성", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    bool ConfirmDatabase(string path) => MessageBox.Show(this,
        $"새로운 빈 DB를 생성하시겠습니까?\n\n{path}", "DB 생성", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    void InitializeDatabase(object sender, RoutedEventArgs e)
    {
        if (databaseInitialized) return;
        databaseInitialized = true;
        App.Database.DatabaseChanged += DatabasePathChanged;
        Closed += (_, _) => App.Database.DatabaseChanged -= DatabasePathChanged;
        try
        {
            DatabaseFolderInput.Text = DatabaseSettings.DefaultFolder;
            DatabaseFolderInput.Text = new DatabaseSettings().LoadFolder();
            AllowQueryEditingOption.IsChecked = App.Settings.AllowQueryEditing;
            App.Database.Initialize(ConfirmFolder, ConfirmDatabase);
            if (App.Database.CurrentPath is null)
                DatabaseSettingsStatus.Text = "DB 연결을 취소했습니다. 설정에서 저장 위치를 선택해 주세요.";
        }
        catch (Exception error)
        {
            ShowDatabaseError(new IOException(error.Message + "\n\n쓰기 권한이 없는 폴더라면 설정 탭에서 쓸 수 있는 DB 저장 폴더(예: 사용자 폴더)를 지정해 주세요.", error));
        }
        UpdateDatabaseDisplay();
    }

    void DatabasePathChanged(object? sender, EventArgs e)
    {
        // Diary/list screens can subscribe to App.Database.DatabaseChanged and reload via Execute.
        UpdateDatabaseDisplay();
    }

    void UpdateDatabaseDisplay()
    {
        CurrentDatabasePath.Text = App.Database.CurrentPath ?? "연결되지 않음";
        CopyDatabaseOption.IsEnabled = App.Database.CurrentPath is not null;
        if (App.Database.CurrentPath is null && CopyDatabaseOption.IsChecked == true)
            EmptyDatabaseOption.IsChecked = true;
    }

    void BrowseDatabaseFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "SQLite DB 저장 폴더 선택", Multiselect = false };
        if (Directory.Exists(DatabaseFolderInput.Text)) dialog.InitialDirectory = DatabaseFolderInput.Text;
        if (dialog.ShowDialog(this) == true) DatabaseFolderInput.Text = dialog.FolderName;
    }

    bool changingDatabase;

    async void SaveDatabaseSettings(object sender, RoutedEventArgs e)
    {
        if (changingDatabase) return;
        try
        {
            var folder = DatabaseSettings.NormalizeFolder(DatabaseFolderInput.Text);
            if (string.Equals(App.Database.CurrentPath, Path.Combine(folder, "TestDiary.db"), StringComparison.OrdinalIgnoreCase))
            {
                DatabaseSettingsStatus.Text = "이미 적용된 DB 저장 위치입니다.";
                return;
            }
            var mode = ExistingDatabaseOption.IsChecked == true ? DatabaseChangeMode.UseExisting
                : EmptyDatabaseOption.IsChecked == true ? DatabaseChangeMode.CreateEmpty : DatabaseChangeMode.CopyCurrent;
            if (!DiaryQuery.ResolvePendingChanges("DB 저장 경로를 변경합니다.") || !DiaryEditor.ConfirmLeave("DB 저장 경로를 변경합니다.") || !EquipmentHistory.ConfirmLeave("DB 저장 경로를 변경합니다.")) return;
            // 백업·무결성 검사 동안 창 전체 조작을 막는다. 다른 화면이 DB 잠금을 기다리며 UI를 멈추는 일을 방지한다.
            changingDatabase = true; MainTabs.IsEnabled = false;
            DatabaseSettingsStatus.Text = "DB 경로를 변경하는 중입니다. 완료될 때까지 기다려 주세요…";
            // 확인 대화상자는 백그라운드 스레드에서 호출되므로 UI 스레드로 전달한다.
            bool changed = await App.Database.ChangeFolderAsync(folder, mode,
                path => Dispatcher.Invoke(() => ConfirmFolder(path)), path => Dispatcher.Invoke(() => ConfirmDatabase(path)));
            if (!changed)
            {
                DatabaseSettingsStatus.Text = "변경을 취소했습니다. 현재 DB와 저장 설정을 유지합니다.";
                return;
            }
            DatabaseFolderInput.Text = folder;
            DatabaseSettingsStatus.Text = "DB 연결과 설정 저장을 완료했습니다. 다음 실행에도 이 경로를 사용합니다.";
        }
        catch (Exception error) { ShowDatabaseError(error); }
        finally { changingDatabase = false; MainTabs.IsEnabled = true; }
        UpdateDatabaseDisplay();
    }

    void ShowDatabaseError(Exception error)
    {
        DatabaseSettingsStatus.Text = "DB 설정을 적용하지 못했습니다. 기존 연결과 저장된 경로를 유지합니다.";
        MessageBox.Show(this, $"{DatabaseSettingsStatus.Text}\n\n{error.Message}", "DB 설정 오류", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
