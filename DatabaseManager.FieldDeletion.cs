using System.ComponentModel;
using System.IO;
using Microsoft.Data.Sqlite;

namespace Dynamo;

public sealed class FieldDeletingEventArgs(long fieldId) : CancelEventArgs { public long FieldId { get; } = fieldId; }
public sealed class FieldDeletedEventArgs(FieldDeletionPlan plan, long revision) : EventArgs
{
    public FieldDeletionPlan Plan { get; } = plan;
    public long Revision { get; } = revision;
}
public sealed partial class DatabaseManager
{
    public event EventHandler<FieldDeletingEventArgs>? FieldDeleting;
    public event EventHandler<FieldDeletedEventArgs>? FieldDeleted;
    internal bool PrepareFieldDeletion(long id)
    {
        var args = new FieldDeletingEventArgs(id); FieldDeleting?.Invoke(this, args); return !args.Cancel;
    }
    internal List<string> PublishFieldDeletion(FieldDeletionPlan plan, long revision)
    {
        var warnings = new List<string>();
        foreach (var handler in FieldDeleted?.GetInvocationList() ?? [])
            try { ((EventHandler<FieldDeletedEventArgs>)handler)(this, new(plan, revision)); }
            catch (Exception error) { warnings.Add("삭제는 완료되었으나 화면 갱신 실패: " + error.Message); }
        return warnings;
    }
    internal static string BackupBeforeFieldDeletion(string path, long id, string? directory)
    {
        directory ??= Path.Combine(Path.GetDirectoryName(path)!, "Backups");
        Directory.CreateDirectory(directory);
        string target = Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(path)}.before-field-delete-{id}-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.db");
        // The caller holds a reserved write lock but has not written anything. A separate reader
        // avoids invoking sqlite3_backup on a connection with an active write transaction.
        string partial = target + ".partial";
        try
        {
            using (var reservation = new FileStream(partial, FileMode.CreateNew, FileAccess.Write)) { }
            using (var source = Open(path, SqliteOpenMode.ReadOnly))
            using (var backup = Open(partial, SqliteOpenMode.ReadWrite))
            {
                source.BackupDatabase(backup); // Includes committed WAL pages; no raw file copy.
                using var command = backup.CreateCommand(); command.CommandText = "PRAGMA integrity_check";
                if (!Equals(command.ExecuteScalar(), "ok")) throw new InvalidDataException("백업 무결성 검사 실패");
                command.CommandText = "PRAGMA foreign_key_check";
                using var reader = command.ExecuteReader();
                if (reader.Read()) throw new InvalidDataException("백업 외래 키 검증 실패");
            }
            File.Move(partial, target, false); // Only validated snapshots receive the .db name.
            return target;
        }
        catch (Exception error)
        { throw new InvalidOperationException($"백업 생성·검증에 실패하여 항목을 삭제하지 않았습니다.\n미완료 백업 경로: {partial}\n{error.Message}", error); }
    }
}
