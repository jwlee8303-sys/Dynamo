using System.IO;
using Microsoft.Data.Sqlite;

namespace Dynamo;

public enum DatabaseChangeMode { CopyCurrent, UseExisting, CreateEmpty }

// All CRUD must execute through this service. Connections never remain open between operations.
// The gate prevents a path switch from overlapping a CRUD operation or transaction.
public sealed partial class DatabaseManager
{
    readonly object gate = new();
    readonly DatabaseSettings settings;
    bool busy;
    public string? CurrentPath { get; private set; }
    public event EventHandler? DatabaseChanged;
    public DatabaseManager(DatabaseSettings settings) => this.settings = settings;

    static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, ForeignKeys = true, DefaultTimeout = 5
        }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    static void Validate(string path)
    {
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            Span<byte> header = stackalloc byte[16];
            if (file.Read(header) != 16 || !header.SequenceEqual("SQLite format 3\0"u8))
                throw new InvalidDataException("올바른 SQLite DB 파일이 아닙니다.");
        }
        using var connection = Open(path, SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        if (!Equals(command.ExecuteScalar(), "ok")) throw new InvalidDataException("DB 무결성 검사에 실패했습니다.");
    }

    static void CheckWritable(string folder)
    {
        var probe = Path.Combine(folder, ".testdiary-write-" + Guid.NewGuid().ToString("N"));
        using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        stream.WriteByte(0);
        stream.Flush(true);
    }

    public T Execute<T>(Func<SqliteConnection, T> operation)
    {
        lock (gate)
        {
            if (busy) throw new InvalidOperationException("DB 경로를 변경하는 중입니다.");
            if (CurrentPath is null) throw new InvalidOperationException("연결된 DB가 없습니다. 설정에서 DB를 선택해 주세요.");
            busy = true;
            try
            {
                using var connection = Open(CurrentPath, SqliteOpenMode.ReadWrite);
                return operation(connection);
            }
            finally { busy = false; }
        }
    }

    public bool Initialize(Func<string, bool> confirmFolder, Func<string, bool> confirmDatabase)
    {
        var folder = settings.LoadFolder();
        var mode = File.Exists(Path.Combine(folder, "TestDiary.db")) ? DatabaseChangeMode.UseExisting : DatabaseChangeMode.CreateEmpty;
        return ChangeFolder(folder, mode, confirmFolder, confirmDatabase);
    }

    public bool ChangeFolder(string folder, DatabaseChangeMode mode, Func<string, bool> confirmFolder, Func<string, bool> confirmDatabase)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        folder = DatabaseSettings.NormalizeFolder(folder);
        var target = Path.Combine(folder, "TestDiary.db");
        lock (gate)
        {
            if (busy) throw new InvalidOperationException("DB 작업 중에는 경로를 변경할 수 없습니다.");
            if (string.Equals(CurrentPath, target, StringComparison.OrdinalIgnoreCase)) return false;
            busy = true;
            string? temporary = null;
            try
            {
                if (!Directory.Exists(folder))
                {
                    if (!confirmFolder(folder)) return false;
                    Directory.CreateDirectory(folder);
                }
                CheckWritable(folder);
                if (mode == DatabaseChangeMode.UseExisting)
                {
                    if (!File.Exists(target)) throw new FileNotFoundException("선택한 폴더에 TestDiary.db가 없습니다.", target);
                    Validate(target);
                }
                else
                {
                    if (File.Exists(target) || File.Exists(target + "-wal") || File.Exists(target + "-shm") || File.Exists(target + "-journal"))
                        throw new IOException("대상 DB 또는 SQLite 보조 파일이 이미 있습니다. 기존 DB 사용 또는 다른 폴더를 선택해 주세요. 기존 파일은 덮어쓰지 않습니다.");
                    if (mode == DatabaseChangeMode.CopyCurrent && CurrentPath is null)
                        throw new InvalidOperationException("복사할 현재 DB가 없습니다.");
                    if (mode == DatabaseChangeMode.CreateEmpty && !confirmDatabase(target)) return false;
                    temporary = Path.Combine(folder, ".testdiary-" + Guid.NewGuid().ToString("N") + ".db");
                    // No application CRUD connection is open here. Only scoped backup connections are opened.
                    using (var destination = Open(temporary, SqliteOpenMode.ReadWriteCreate))
                    {
                        if (mode == DatabaseChangeMode.CopyCurrent)
                        {
                            Validate(CurrentPath!);
                            using var source = Open(CurrentPath!, SqliteOpenMode.ReadOnly);
                            source.BackupDatabase(destination);
                        }
                        else
                        {
                            using var command = destination.CreateCommand();
                            command.CommandText = "VACUUM;";
                            command.ExecuteNonQuery();
                        }
                    }
                    Validate(temporary);
                    File.Move(temporary, target, false);
                    temporary = null;
                }
                using (var connection = Open(target, SqliteOpenMode.ReadWrite))
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = "BEGIN IMMEDIATE; ROLLBACK;";
                    command.ExecuteNonQuery();
                }
                // Persist only after validation. If this fails, the old path remains active;
                // any newly created destination is preserved for recovery, never deleted.
                settings.SaveFolder(folder);
                CurrentPath = target;
            }
            finally
            {
                busy = false;
                if (temporary is not null && File.Exists(temporary)) File.Delete(temporary);
            }
        }
        DatabaseChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }
}
