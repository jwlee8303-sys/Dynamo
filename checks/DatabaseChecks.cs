using System.IO;
using System.Text;
using Dynamo;
using Microsoft.Data.Sqlite;
using System.Diagnostics;

static class DatabaseChecks
{
    static int count;
    static void Assert(bool condition, string message)
    {
        count++;
        if (!condition) throw new Exception(message);
    }
    static void Fails(Action action, string message)
    {
        try { action(); }
        catch { count++; return; }
        throw new Exception(message);
    }
    static void Sql(DatabaseManager db, string sql) => db.Execute(c =>
    {
        using var command = c.CreateCommand(); command.CommandText = sql;
        return command.ExecuteNonQuery();
    });
    static long Scalar(DatabaseManager db, string sql) => db.Execute(c =>
    {
        using var command = c.CreateCommand(); command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    });

    public static void CheckRestart(string settingsFile, string expectedFolder)
    {
        var db = new DatabaseManager(new DatabaseSettings(settingsFile));
        if (!db.Initialize(_ => false, _ => false) || db.CurrentPath != Path.Combine(expectedFolder, "TestDiary.db")
            || Scalar(db, "SELECT count(*) FROM Diary") != 2)
            throw new Exception("Separate process could not restore DB settings and data");
        Console.WriteLine("PASS: saved settings and data restored in a separate process.");
    }

    public static void Run()
    {
        // Isolated fixture; never reads or changes the user's real settings or DB.
        var root = Path.Combine(Path.GetTempPath(), "DynamoDatabaseChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var settings = new DatabaseSettings(Path.Combine(root, "settings.json"));
            Assert(settings.LoadFolder() == DatabaseSettings.DefaultFolder, "Default folder");
            var db = new DatabaseManager(settings);
            var a = Path.Combine(root, "A"); var b = Path.Combine(root, "B");
            var confirmations = 0; var changes = 0;
            db.DatabaseChanged += (_, _) => changes++;
            Assert(!db.ChangeFolder(a, DatabaseChangeMode.CreateEmpty, _ => false, _ => true), "Folder cancel");
            Assert(!Directory.Exists(a) && db.CurrentPath is null && !File.Exists(settings.FilePath), "Cancel preserves state");
            Assert(!db.ChangeFolder(a, DatabaseChangeMode.CreateEmpty, _ => true, _ => false), "DB creation cancel");
            Assert(!File.Exists(Path.Combine(a, "TestDiary.db")), "Cancel creates no DB");
            Assert(db.ChangeFolder(a, DatabaseChangeMode.CreateEmpty, _ => true, _ => { confirmations++; return true; }), "Create DB");
            Assert(confirmations == 1 && changes == 1, "Confirmation and refresh event");
            Sql(db, "CREATE TABLE Diary (Id INTEGER PRIMARY KEY, Note TEXT NOT NULL); INSERT INTO Diary(Note) VALUES ('시험 기록');");
            Assert(Scalar(db, "SELECT count(*) FROM Diary") == 1, "Create/read through manager");
            Sql(db, "UPDATE Diary SET Note='수정된 기록' WHERE Id=1;");
            Assert(Scalar(db, "SELECT count(*) FROM Diary WHERE Note='수정된 기록'") == 1, "Update through manager");
            Sql(db, "INSERT INTO Diary(Note) VALUES ('삭제할 기록'); DELETE FROM Diary WHERE Id=2;");
            Assert(Scalar(db, "SELECT count(*) FROM Diary") == 1, "Delete through manager");
            // Include committed WAL content that a raw file copy could miss.
            using (var walWriter = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db.CurrentPath, Pooling = false }.ToString()))
            {
                walWriter.Open();
                using var command = walWriter.CreateCommand(); command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; INSERT INTO Diary(Note) VALUES ('WAL 기록');";
                command.ExecuteNonQuery();
                Assert(new FileInfo(db.CurrentPath + "-wal").Length > 0, "WAL fixture contains committed data");
                Assert(db.ChangeFolder(b, DatabaseChangeMode.CopyCurrent, _ => true, _ => throw new Exception("Copy should not ask for empty creation")), "Backup and switch");
                Assert(Scalar(db, "SELECT count(*) FROM Diary WHERE Note='WAL 기록'") == 1, "Backup includes uncheckpointed WAL data");
            }
            Assert(Scalar(db, "SELECT count(*) FROM Diary") == 2 && File.Exists(Path.Combine(a, "TestDiary.db")), "Backup data preserved and original retained");
            var restarted = new DatabaseManager(new DatabaseSettings(settings.FilePath));
            Assert(restarted.Initialize(_ => throw new Exception("Folder already exists"), _ => throw new Exception("DB already exists")), "Restart saved folder");
            Assert(restarted.CurrentPath == db.CurrentPath && Scalar(restarted, "SELECT count(*) FROM Diary") == 2, "Restart data preserved");
            var restartInfo = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            restartInfo.ArgumentList.Add("--database-restart-check");
            restartInfo.ArgumentList.Add(settings.FilePath);
            restartInfo.ArgumentList.Add(b);
            using (var child = Process.Start(restartInfo)!)
            {
                if (!child.WaitForExit(15000))
                {
                    child.Kill(true);
                    throw new Exception("Separate-process restart timed out");
                }
                Assert(child.ExitCode == 0, "Separate-process restart failed: " + child.StandardError.ReadToEnd());
                Console.Write(child.StandardOutput.ReadToEnd());
            }
            Assert(!db.ChangeFolder(Path.Combine(b, "."), DatabaseChangeMode.CreateEmpty, _ => throw new Exception(), _ => throw new Exception()), "Same path no-op");
            Assert(changes == 2, "No refresh on unchanged path");
            var original = File.ReadAllBytes(Path.Combine(a, "TestDiary.db"));
            Fails(() => db.ChangeFolder(a, DatabaseChangeMode.CopyCurrent, _ => true, _ => true), "Must refuse overwrite on copy");
            Fails(() => db.ChangeFolder(a, DatabaseChangeMode.CreateEmpty, _ => true, _ => true), "Must refuse overwrite on empty creation");
            Assert(File.ReadAllBytes(Path.Combine(a, "TestDiary.db")).SequenceEqual(original), "Original not overwritten");
            Assert(db.CurrentPath == Path.Combine(b, "TestDiary.db") && settings.LoadFolder() == b, "Failure preserves current and saved path");
            var bad = Path.Combine(root, "Invalid"); Directory.CreateDirectory(bad);
            File.WriteAllText(Path.Combine(bad, "TestDiary.db"), "This is not SQLite", Encoding.UTF8);
            Fails(() => db.ChangeFolder(bad, DatabaseChangeMode.UseExisting, _ => true, _ => true), "Invalid DB rejected");
            Fails(() => db.ChangeFolder("relative", DatabaseChangeMode.CreateEmpty, _ => true, _ => true), "Relative path rejected");
            var locked = Path.Combine(root, "Locked"); Directory.CreateDirectory(locked);
            File.Copy(Path.Combine(a, "TestDiary.db"), Path.Combine(locked, "TestDiary.db"));
            using (var file = new FileStream(Path.Combine(locked, "TestDiary.db"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Fails(() => db.ChangeFolder(locked, DatabaseChangeMode.UseExisting, _ => true, _ => true), "Locked DB rejected");
            Assert(db.ChangeFolder(a, DatabaseChangeMode.UseExisting, _ => true, _ => true), "Switch to existing DB");
            Assert(Scalar(db, "SELECT count(*) FROM Diary") == 2, "Existing DB data retained");
            var empty = Path.Combine(root, "Empty");
            Assert(db.ChangeFolder(empty, DatabaseChangeMode.CreateEmpty, _ => true, _ => true), "Switch to empty DB");
            Assert(Scalar(db, "SELECT count(*) FROM sqlite_master WHERE type='table'") == 0, "New DB has no old data");
            Assert(Scalar(restarted, "SELECT count(*) FROM Diary") == 2, "Old DB still readable");
            // Force settings save to fail after backup: old connection and old setting must survive.
            var failureSettings = new DatabaseSettings(Path.Combine(root, "blocked-settings"));
            var failureDb = new DatabaseManager(failureSettings);
            failureDb.ChangeFolder(b, DatabaseChangeMode.UseExisting, _ => true, _ => true);
            using (var lockedSettings = new FileStream(failureSettings.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                Fails(() => failureDb.ChangeFolder(Path.Combine(root, "FailedSave"), DatabaseChangeMode.CopyCurrent, _ => true, _ => true), "Settings persistence failure");
            Assert(failureDb.CurrentPath == Path.Combine(b, "TestDiary.db") && Scalar(failureDb, "SELECT count(*) FROM Diary") == 2, "Save failure retains working DB");
            Assert(failureSettings.LoadFolder() == b, "Save failure retains settings JSON");
            // A failed backup must not publish a destination or change settings.
            var blockedCopy = Path.Combine(root, "BlockedCopy");
            using (var lockedSource = new FileStream(failureDb.CurrentPath!, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Fails(() => failureDb.ChangeFolder(blockedCopy, DatabaseChangeMode.CopyCurrent, _ => true, _ => true), "Locked source backup failure");
            Assert(!File.Exists(Path.Combine(blockedCopy, "TestDiary.db")) && failureSettings.LoadFolder() == b && failureDb.CurrentPath == Path.Combine(b, "TestDiary.db"), "Backup failure leaves old DB and setting intact");
            var inaccessible = Path.Combine(root, "not-a-folder"); File.WriteAllText(inaccessible, "fixture");
            Fails(() => db.ChangeFolder(inaccessible, DatabaseChangeMode.CreateEmpty, _ => true, _ => true), "Unusable folder rejected");
            var invalidSettings = new DatabaseSettings(Path.Combine(root, "invalid.json")); File.WriteAllText(invalidSettings.FilePath, "{");
            Fails(() => invalidSettings.LoadFolder(), "Corrupt settings must not silently reset");
            Console.WriteLine($"PASS: {count} database checks (CRUD, backup, restart, cancellation, overwrite protection, invalid/locked DB, settings rollback).");
        }
        finally
        {
            // Only delete the unique temporary fixture created above.
            if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) && Path.GetFileName(root).StartsWith("DynamoDatabaseChecks-"))
                Directory.Delete(root, true);
        }
    }
}
