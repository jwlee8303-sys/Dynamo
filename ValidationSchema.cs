using System.IO;
using Microsoft.Data.Sqlite;

namespace Dynamo;

public static class ValidationSchema
{
    // Explicit maintenance operation only. Application startup never calls this method.
    public static string Install(DatabaseManager database, bool removeApprovedHistoryProtectionTriggers = false) => database.Execute(c =>
    {
        string path = database.CurrentPath!;
        // 쓰기 예약을 먼저 확보한다. 이후 다른 프로세스는 백업~마이그레이션 사이에 쓸 수 없으므로
        // 백업이 마이그레이션 직전 데이터 전체를 담는다.
        using var tx = c.BeginTransaction(deferred: false);
        using (var version = c.CreateCommand())
        {
            version.Transaction = tx;
            version.CommandText = "SELECT Version FROM DiarySchemaState WHERE Id=1";
            long current = Convert.ToInt64(version.ExecuteScalar());
            if (current == 2) return "이미 입력 규칙 스키마가 설치되어 있습니다.";
            if (current != 1) throw new InvalidOperationException("지원하지 않는 DB 스키마 버전입니다.");
        }
        string backupPath = path + ".before-validation-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8] + ".db";
        using (var reservation = new FileStream(backupPath, FileMode.CreateNew, FileAccess.Write)) { }
        // 쓰기 트랜잭션이 열린 연결에서 백업 API를 쓰지 않도록 별도의 읽기 연결을 사용한다.
        using (var source = DatabaseManager.Open(path, SqliteOpenMode.ReadOnly))
        using (var backup = DatabaseManager.Open(backupPath, SqliteOpenMode.ReadWrite))
        {
            source.BackupDatabase(backup);
            using var integrity = backup.CreateCommand(); integrity.CommandText = "PRAGMA integrity_check";
            if (!Equals(integrity.ExecuteScalar(), "ok")) throw new InvalidDataException("백업 무결성 검사에 실패했습니다.");
        }
        long[] Counts()
        {
            return new[] { "DiaryRecords", "FieldValues", "RecordChangeHistory" }.Select(table =>
            { using var count = c.CreateCommand(); count.Transaction = tx; count.CommandText = "SELECT count(*) FROM " + table; return Convert.ToInt64(count.ExecuteScalar()); }).ToArray();
        }
        var before = Counts();
        using var command = c.CreateCommand(); command.Transaction = tx;
        command.CommandText = """
            CREATE TABLE FieldValidationRules (
              FieldId INTEGER PRIMARY KEY REFERENCES FieldDefinitions(Id) ON DELETE CASCADE,
              InputMode TEXT NOT NULL CHECK(InputMode IN ('Free','Choice')),
              NumberMin REAL, NumberMax REAL, DateMin TEXT, DateMax TEXT, TextMaxLength INTEGER, TextPattern TEXT,
              CHECK(NumberMin IS NULL OR NumberMax IS NULL OR NumberMin<=NumberMax),
              CHECK(DateMin IS NULL OR DateMax IS NULL OR DateMin<=DateMax), CHECK(TextMaxLength IS NULL OR TextMaxLength>=0));
            CREATE TABLE FieldAllowedValues (
              FieldId INTEGER NOT NULL REFERENCES FieldDefinitions(Id) ON DELETE CASCADE,
              DisplayOrder INTEGER NOT NULL, Value TEXT NOT NULL COLLATE NOCASE,
              PRIMARY KEY(FieldId,Value), UNIQUE(FieldId,DisplayOrder));
            UPDATE DiarySchemaState SET Version=2,Revision=Revision+1 WHERE Id=1;
            """;
        command.ExecuteNonQuery();
        if (removeApprovedHistoryProtectionTriggers)
        {
            command.CommandText = "DROP TRIGGER IF EXISTS PreserveRecordChangeHistoryDelete; DROP TRIGGER IF EXISTS PreserveRecordChangeHistoryUpdate;"; command.ExecuteNonQuery();
        }
        if (!Counts().SequenceEqual(before)) throw new InvalidDataException("마이그레이션 중 기존 데이터 수가 변경되었습니다.");
        command.CommandText = "PRAGMA integrity_check"; if (!Equals(command.ExecuteScalar(), "ok")) throw new InvalidDataException("마이그레이션 검증에 실패했습니다.");
        command.CommandText = "PRAGMA foreign_key_check"; using (var reader = command.ExecuteReader()) if (reader.Read()) throw new InvalidDataException("외래 키 검증에 실패했습니다.");
        tx.Commit(); return backupPath;
    });
}
