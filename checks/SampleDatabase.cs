using System.Data;
using System.Globalization;
using System.IO;
using Dynamo;

static class SampleDatabase
{
    public static void Create(string destination)
    {
        string root = DatabaseSettings.NormalizeFolder(destination);
        if (File.Exists(root) || Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new IOException("샘플 DB는 새 폴더 또는 빈 폴더에만 생성합니다. 기존 파일은 변경하지 않습니다.");

        var settings = new DatabaseSettings(Path.Combine(root, "settings.json"));
        var database = new DatabaseManager(settings);
        string dataFolder = Path.Combine(root, "Data");
        database.ChangeFolder(dataFolder, DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
        var repository = new DiaryRepository(database);
        var writer = new DiaryViewModel(repository); writer.Reload();
        writer.SaveFields([
            new(-1, "시험일", FieldKind.Date, 0, true, true, ""),
            new(-2, "검토일", FieldKind.Date, 1, true, true, ""),
            new(-3, "시험명", FieldKind.Text, 2, true, true, "샘플 시험"),
            new(-4, "측정값", FieldKind.Number, 3, true, true, "0"),
            new(-5, "담당자", FieldKind.Text, 4, true, false, "테스트 담당자"),
            new(-6, "합격", FieldKind.Checkbox, 5, true, true, "false"),
            new(-7, "이전 비고", FieldKind.Text, 6, true, false, "")]);

        DateTime month = new(DateTime.Today.Year, DateTime.Today.Month, 1);
        var fields = writer.ActiveFields;
        var rows = Enumerable.Range(0, 32).Select(i => new[]
        {
            month.AddDays(i - 4).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            month.AddDays(i - 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            $"샘플 시험 {i + 1:00}",
            (10.0 + i * 1.25).ToString("R", CultureInfo.InvariantCulture),
            i % 2 == 0 ? "테스트 담당자 A" : "테스트 담당자 B",
            i % 3 == 0 ? "false" : "true",
            $"비활성화 후에도 보존되는 값 {i + 1:00}"
        });
        writer.Paste(DiaryClipboard.Write(rows), [], 0, true); writer.Save();
        writer.SaveFields(writer.Fields.Select(f => f.Id == fields[6].Id ? f with { IsActive = false } : f).ToList());

        database.Execute(c =>
        {
            using var command = c.CreateCommand();
            command.CommandText = "CREATE TABLE TestRecords(Id INTEGER PRIMARY KEY, Memo TEXT NOT NULL); INSERT INTO TestRecords(Memo) VALUES($memo)";
            command.Parameters.AddWithValue("$memo", "기존 TestRecords 호환 조회용 샘플입니다."); command.ExecuteNonQuery(); return 0;
        });

        // Exercise the actual query-save path so the sample includes consistent edit history.
        settings.SetAllowQueryEditing(true);
        var query = repository.Query(fields[0].Id, month.AddDays(-4), month.AddDays(27));
        query.Table.Rows[0][fields[3].ColumnName] = "10.5";
        query.Table.Rows[1][fields[4].ColumnName] = "테스트 담당자 C";
        repository.SaveQueryChanges(query, settings);
        settings.SetAllowQueryEditing(false);

        var reloadedSettings = new DatabaseSettings(settings.FilePath);
        var restarted = new DatabaseManager(reloadedSettings);
        if (!restarted.Initialize(_ => false, _ => false)) throw new InvalidOperationException("샘플 DB 재연결에 실패했습니다.");
        var restored = new DiaryRepository(restarted).Load();
        if (restored.Fields.Count != 7 || restored.Table.Rows.Count != 32 || reloadedSettings.AllowQueryEditing || !restored.HasLegacyRecords)
            throw new InvalidOperationException("샘플 DB 구조 또는 설정 검증에 실패했습니다.");
        restarted.Execute(c =>
        {
            using var command = c.CreateCommand(); command.CommandText = "PRAGMA integrity_check";
            if (!Equals(command.ExecuteScalar(), "ok")) throw new InvalidDataException("샘플 DB 무결성 검사에 실패했습니다.");
            command.CommandText = "SELECT count(*) FROM RecordChangeHistory";
            if (Convert.ToInt64(command.ExecuteScalar()) != 2) throw new InvalidDataException("샘플 수정 이력 검사에 실패했습니다.");
            command.CommandText = "SELECT count(*) FROM FieldValues WHERE FieldId=$field";
            command.Parameters.AddWithValue("$field", fields[6].Id);
            if (Convert.ToInt64(command.ExecuteScalar()) != 32) throw new InvalidDataException("비활성 항목의 값 보존 검사에 실패했습니다.");
            return 0;
        });

        string instructions = $"""
            # 시험일지 샘플 데이터베이스

            DB: {restarted.CurrentPath}
            독립 설정 파일: {settings.FilePath}

            샘플 기록 32행 / 활성 항목 6개 / 비활성 항목 1개 / 수정 이력 2건 / 기존 TestRecords 1행
            시험일: {month.AddDays(-4):yyyy-MM-dd} ~ {month.AddDays(27):yyyy-MM-dd}
            검토일: {month.AddDays(-1):yyyy-MM-dd} ~ {month.AddDays(30):yyyy-MM-dd}
            조회 수정 허용 기본값: OFF

            앱에서 열기:
            1. 설정 탭의 DB 폴더를 위 DB의 Data 폴더로 선택합니다.
            2. '선택한 폴더의 기존 TestDiary.db 사용'을 선택하고 설정을 저장합니다.
            3. 시험일지 조회에서 기준 날짜 항목과 기간을 지정합니다.
            4. 수정을 시험하려면 설정의 '시험일지 조회 데이터 수정 허용'을 켭니다.

            이 파일들은 샘플용이며 실제 사용자 설정 파일이나 기존 DB는 변경하지 않았습니다.
            샘플 생성 명령을 같은 폴더에 다시 실행하면 기존 파일 보호를 위해 거절합니다.
            """;
        File.WriteAllText(Path.Combine(root, "SAMPLE.md"), instructions);
        Console.WriteLine($"SAMPLE DB: {restarted.CurrentPath}");
        Console.WriteLine($"PASS: sample database, 32 rows, 7 definitions, 2 history entries, integrity and restart verified; query editing OFF.");
    }
}
