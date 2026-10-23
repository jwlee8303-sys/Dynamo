using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

static class RandomDiaryData
{
    static readonly (string Name, string Type)[] Fields = [
        ("날짜", "Date"), ("시험번호", "Text"), ("장비(20T/40T)", "Text"), ("기종", "Text"),
        ("조건", "Text"), ("PID_Set(P)", "Number"), ("PID_Set(I)", "Number"), ("40T_LampTime", "Number")];
    static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.GetFullPath(path), Mode = mode, Pooling = false, ForeignKeys = true }.ToString());
        connection.Open(); return connection;
    }
    static SqliteCommand Command(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] args)
    {
        var command = c.CreateCommand(); command.Transaction = tx; command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
    public static void Inspect(string path)
    {
        using var c = Open(path, SqliteOpenMode.ReadOnly);
        using var tables = Command(c, null, "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name");
        using (var reader = tables.ExecuteReader()) while (reader.Read()) Console.WriteLine("TABLE " + reader.GetString(0));
        using var fields = Command(c, null, "SELECT Id,Name,DataType,DisplayOrder,IsActive,IsRequired,DefaultValue FROM FieldDefinitions ORDER BY DisplayOrder,Id");
        using (var reader = fields.ExecuteReader()) while (reader.Read())
            Console.WriteLine($"FIELD {reader.GetInt64(0)} | {reader.GetString(1)} | {reader.GetString(2)} | order={reader.GetInt32(3)} | active={reader.GetBoolean(4)} | required={reader.GetBoolean(5)} | default={reader.GetString(6)}");
        using var count = Command(c, null, "SELECT count(*) FROM DiaryRecords"); Console.WriteLine("RECORD COUNT " + count.ExecuteScalar());
    }
    public static void Seed(string path)
    {
        path = Path.GetFullPath(path);
        using var c = Open(path, SqliteOpenMode.ReadWrite);
        using (var rules = Command(c, null, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='FieldValidationRules'"))
            if (Convert.ToInt64(rules.ExecuteScalar()) > 0) throw new InvalidOperationException("입력 규칙이 설치된 DB에서는 시험일지 작성 화면의 공통 검증 저장 기능을 사용해 주세요.");
        // Never overwrite either the existing database or a previous backup.
        string backupPath = path + ".before-random-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8] + ".db";
        using (var reservation = new FileStream(backupPath, FileMode.CreateNew, FileAccess.Write)) { }
        using (var backup = Open(backupPath, SqliteOpenMode.ReadWrite)) c.BackupDatabase(backup);
        using (var backup = Open(backupPath, SqliteOpenMode.ReadOnly))
        using (var check = Command(backup, null, "PRAGMA integrity_check"))
            if (!Equals(check.ExecuteScalar(), "ok")) throw new InvalidDataException("Backup integrity check failed");
        Console.WriteLine("BACKUP " + backupPath);

        using var tx = c.BeginTransaction();
        using var before = Command(c, tx, "SELECT count(*) FROM DiaryRecords"); long beforeCount = Convert.ToInt64(before.ExecuteScalar());
        var existing = new List<(long Id, string Name, string Type, int Order)>();
        using (var read = Command(c, tx, "SELECT Id,Name,DataType,DisplayOrder FROM FieldDefinitions"))
        using (var reader = read.ExecuteReader()) while (reader.Read()) existing.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3)));
        int nextOrder = existing.Select(f => f.Order).DefaultIfEmpty(-1).Max() + 1;
        var ids = new List<long>();
        foreach (var (name, type) in Fields)
        {
            var matches = existing.Where(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count > 1) throw new InvalidOperationException("Duplicate existing field: " + name);
            if (matches.Count == 1)
            {
                if (matches[0].Type != type) throw new InvalidOperationException("Existing field type mismatch: " + name);
                ids.Add(matches[0].Id);
                using var activate = Command(c, tx, "UPDATE FieldDefinitions SET IsActive=1 WHERE Id=$id", ("$id", matches[0].Id)); activate.ExecuteNonQuery();
            }
            else
            {
                using var insert = Command(c, tx, "INSERT INTO FieldDefinitions(Name,DataType,DisplayOrder,IsActive,IsRequired,DefaultValue) VALUES($name,$type,$order,1,0,'') RETURNING Id", ("$name", name), ("$type", type), ("$order", nextOrder++));
                long id = Convert.ToInt64(insert.ExecuteScalar()); ids.Add(id);
                // Explicit blank values preserve old records if defaults are changed later.
                using var fill = Command(c, tx, "INSERT INTO FieldValues(RecordId,FieldId,Value) SELECT Id,$id,'' FROM DiaryRecords", ("$id", id)); fill.ExecuteNonQuery();
            }
        }
        var extraDefaults = new List<(long Id, string Value)>();
        using (var defaults = Command(c, tx, "SELECT Id,Name,DataType,IsRequired,DefaultValue FROM FieldDefinitions WHERE IsActive=1"))
        using (var reader = defaults.ExecuteReader()) while (reader.Read())
        {
            if (ids.Contains(reader.GetInt64(0))) continue;
            if (reader.GetBoolean(3) && string.IsNullOrWhiteSpace(reader.GetString(4)))
                throw new InvalidOperationException("Existing required field needs a default before seeding: " + reader.GetString(1));
            extraDefaults.Add((reader.GetInt64(0), reader.GetString(4)));
        }
        DateTime start = new(2026, 1, 1), end = DateTime.Today;
        if (end < start) throw new InvalidOperationException("Current date precedes requested start date");
        var random = new Random(); int days = (end - start).Days + 1;
        string batch = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var inserted = new List<long>();
        for (int i = 0; i < 120; i++)
        {
            string timestamp = DateTime.UtcNow.ToString("O");
            using var record = Command(c, tx, "INSERT INTO DiaryRecords(CreatedUtc,ModifiedUtc) VALUES($time,$time) RETURNING Id", ("$time", timestamp));
            long id = Convert.ToInt64(record.ExecuteScalar()); inserted.Add(id);
            string[] values = [
                start.AddDays(random.Next(days)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                $"TEST-2026-{batch}-{i + 1:000}", random.Next(2) == 0 ? "20T" : "40T",
                new[] { "MODEL-A", "MODEL-B", "MODEL-C", "MODEL-D" }[random.Next(4)],
                new[] { "표준", "저온", "고온", "고부하", "내구" }[random.Next(5)],
                Math.Round(0.1 + random.NextDouble() * 19.9, 3).ToString(CultureInfo.InvariantCulture),
                Math.Round(random.NextDouble() * 5, 3).ToString(CultureInfo.InvariantCulture),
                Math.Round(0.5 + random.NextDouble() * 29.5, 2).ToString(CultureInfo.InvariantCulture)];
            for (int f = 0; f < ids.Count; f++)
            {
                using var value = Command(c, tx, "INSERT INTO FieldValues(RecordId,FieldId,Value) VALUES($record,$field,$value)", ("$record", id), ("$field", ids[f]), ("$value", values[f])); value.ExecuteNonQuery();
            }
            foreach (var (fieldId, defaultValue) in extraDefaults)
            {
                using var value = Command(c, tx, "INSERT INTO FieldValues(RecordId,FieldId,Value) VALUES($record,$field,$value)", ("$record", id), ("$field", fieldId), ("$value", defaultValue)); value.ExecuteNonQuery();
            }
        }
        using var revision = Command(c, tx, "UPDATE DiarySchemaState SET Revision=Revision+1 WHERE Id=1"); revision.ExecuteNonQuery();
        using var count = Command(c, tx, "SELECT count(*) FROM DiaryRecords");
        if (Convert.ToInt64(count.ExecuteScalar()) != beforeCount + 120) throw new InvalidDataException("Record count mismatch");
        using var integrity = Command(c, tx, "PRAGMA integrity_check"); if (!Equals(integrity.ExecuteScalar(), "ok")) throw new InvalidDataException("Integrity check failed");
        using var foreignKeys = Command(c, tx, "PRAGMA foreign_key_check"); using (var reader = foreignKeys.ExecuteReader()) if (reader.Read()) throw new InvalidDataException("Foreign key check failed");
        tx.Commit();
        Console.WriteLine($"PASS: inserted 120 records; previous={beforeCount}; total={beforeCount + 120}; date range={start:yyyy-MM-dd}..{end:yyyy-MM-dd}; batch={batch}; IDs={inserted.First()}..{inserted.Last()}");
    }
}
