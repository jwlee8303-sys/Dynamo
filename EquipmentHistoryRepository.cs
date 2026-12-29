using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace Dynamo;

// 장비이력 한 건. Images는 photo 폴더에 저장된 파일 이름 목록이다.
public sealed record HistoryEntry(long Id, string Date, string Content, IReadOnlyList<string> Images);

// 저장할 이미지. StoredName은 이미 photo 폴더에 있는 파일, SourcePath는 새로 첨부한 원본 파일이다.
public sealed record HistoryImageInput(string? StoredName, string? SourcePath);

// 장비이력(일자·내용·이미지)을 SQLite에 저장하고, 이미지 파일은 DB 폴더의 photo 폴더에 보관한다.
// 테이블은 처음 저장할 때 만든다. 조회만 할 때는 DB를 변경하지 않는다.
public sealed class EquipmentHistoryRepository(DatabaseManager database)
{
    public const string DateFormat = "yyyy-MM-dd";
    public static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff"];
    public static bool IsImageFile(string path) => ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    // 이미지 보관 폴더: 현재 DB 파일이 있는 폴더의 photo
    public string PhotoFolder => Path.Combine(Path.GetDirectoryName(database.CurrentPath ?? throw new InvalidOperationException("연결된 DB가 없습니다. 설정에서 DB를 선택해 주세요."))!, "photo");

    // 파일 이름만(경로 없이) 있고 이미지 확장자인 경우에만 photo 폴더 안의 전체 경로를 돌려준다. 그 밖의 값은 null.
    public string? ResolvePhoto(string name) =>
        name.Length > 0 && Path.GetFileName(name) == name && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && IsImageFile(name) ? Path.Combine(PhotoFolder, name) : null;

    static SqliteCommand Command(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] values)
    {
        var command = c.CreateCommand(); command.Transaction = tx; command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
    static bool TablesExist(SqliteConnection c)
    {
        using var command = Command(c, null, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('EquipmentHistory','EquipmentHistoryImages')");
        return Convert.ToInt64(command.ExecuteScalar()) == 2;
    }
    static void EnsureSchema(SqliteConnection c, SqliteTransaction tx)
    {
        using var command = Command(c, tx, """
            CREATE TABLE IF NOT EXISTS EquipmentHistory (
              Id INTEGER PRIMARY KEY AUTOINCREMENT, EntryDate TEXT NOT NULL, Content TEXT NOT NULL,
              CreatedUtc TEXT NOT NULL, ModifiedUtc TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_EquipmentHistory_Date ON EquipmentHistory(EntryDate,Id);
            CREATE TABLE IF NOT EXISTS EquipmentHistoryImages (
              Id INTEGER PRIMARY KEY AUTOINCREMENT,
              HistoryId INTEGER NOT NULL REFERENCES EquipmentHistory(Id) ON DELETE CASCADE,
              FileName TEXT NOT NULL, DisplayOrder INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_EquipmentHistoryImages_History ON EquipmentHistoryImages(HistoryId,DisplayOrder);
            """);
        command.ExecuteNonQuery();
    }

    // 기간(양끝 포함)으로 조회한다. 시작·종료 중 하나만 주면 한쪽이 열린 기간이다. 최신 일자가 먼저 나온다.
    public List<HistoryEntry> Search(DateTime? start, DateTime? end)
    {
        if (start.HasValue && end.HasValue && start.Value.Date > end.Value.Date)
            throw new ArgumentException("시작일은 종료일보다 늦을 수 없습니다.");
        return database.Execute(c =>
        {
            var entries = new List<HistoryEntry>();
            if (!TablesExist(c)) return entries;
            using var tx = c.BeginTransaction(deferred: true);
            (string, object?)[] parameters = [("$start", start?.ToString(DateFormat, CultureInfo.InvariantCulture)), ("$end", end?.ToString(DateFormat, CultureInfo.InvariantCulture))];
            const string filter = "($start IS NULL OR EntryDate>=$start) AND ($end IS NULL OR EntryDate<=$end)";
            var images = new Dictionary<long, List<string>>();
            using (var command = Command(c, tx, $"SELECT HistoryId,FileName FROM EquipmentHistoryImages WHERE HistoryId IN (SELECT Id FROM EquipmentHistory WHERE {filter}) ORDER BY HistoryId,DisplayOrder,Id", parameters))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                {
                    long id = reader.GetInt64(0);
                    if (!images.TryGetValue(id, out var list)) images[id] = list = [];
                    list.Add(reader.GetString(1));
                }
            using (var command = Command(c, tx, $"SELECT Id,EntryDate,Content FROM EquipmentHistory WHERE {filter} ORDER BY EntryDate DESC,Id DESC", parameters))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                    entries.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), images.TryGetValue(reader.GetInt64(0), out var names) ? names : []));
            tx.Commit();
            return entries;
        });
    }

    // 이력을 저장하고 ID를 반환한다. id가 null이면 새로 만들고, 아니면 해당 이력을 수정한다.
    // 새로 첨부한 이미지는 DB에 반영하기 직전에 photo 폴더로 복사한다. DB 저장이 실패하면 이번에 복사한 파일은 지운다.
    public long Save(long? id, DateTime date, string content, IReadOnlyList<HistoryImageInput> images)
    {
        if (date == default) throw new ArgumentException("일자를 선택해 주세요.");
        content ??= "";
        if (string.IsNullOrWhiteSpace(content) && images.Count == 0) throw new ArgumentException("내용을 입력하거나 이미지를 첨부해 주세요.");
        string day = date.ToString(DateFormat, CultureInfo.InvariantCulture);
        var copied = new List<string>(); var names = new List<string>();
        try
        {
            foreach (var image in images)
            {
                if (image.SourcePath is { } source) names.Add(StoreImage(source, PhotoFolder, date, DateTime.Now, copied));
                else if (image.StoredName is { } stored && stored.Length > 0 && Path.GetFileName(stored) == stored && IsImageFile(stored)) names.Add(stored);
                else throw new ArgumentException("이미지 정보가 올바르지 않습니다.");
            }
            return database.Execute(c =>
            {
                using var tx = c.BeginTransaction();
                EnsureSchema(c, tx);
                string now = DateTime.UtcNow.ToString("O"); long rowId;
                if (id is null)
                {
                    using var insert = Command(c, tx, "INSERT INTO EquipmentHistory(EntryDate,Content,CreatedUtc,ModifiedUtc) VALUES($date,$content,$now,$now) RETURNING Id",
                        ("$date", day), ("$content", content), ("$now", now));
                    rowId = Convert.ToInt64(insert.ExecuteScalar());
                }
                else
                {
                    rowId = id.Value;
                    using var update = Command(c, tx, "UPDATE EquipmentHistory SET EntryDate=$date,Content=$content,ModifiedUtc=$now WHERE Id=$id",
                        ("$date", day), ("$content", content), ("$now", now), ("$id", rowId));
                    if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("수정할 이력이 DB에 없습니다. 다시 조회해 주세요.");
                    using var clear = Command(c, tx, "DELETE FROM EquipmentHistoryImages WHERE HistoryId=$id", ("$id", rowId));
                    clear.ExecuteNonQuery();
                }
                for (int i = 0; i < names.Count; i++)
                {
                    using var insertImage = Command(c, tx, "INSERT INTO EquipmentHistoryImages(HistoryId,FileName,DisplayOrder) VALUES($id,$name,$order)",
                        ("$id", rowId), ("$name", names[i]), ("$order", i));
                    insertImage.ExecuteNonQuery();
                }
                tx.Commit(); return rowId;
            });
        }
        catch
        {
            foreach (var file in copied) { try { File.Delete(file); } catch { /* 정리 실패는 원래 오류를 가리지 않는다 */ } }
            throw;
        }
    }

    // 이력 한 건을 삭제한다. 첨부 이미지 파일은 다른 이력이 참조할 수 있으므로 photo 폴더에 그대로 둔다.
    public void Delete(long id) => database.Execute(c =>
    {
        if (!TablesExist(c)) return 0;
        using var tx = c.BeginTransaction();
        using var command = Command(c, tx, "DELETE FROM EquipmentHistory WHERE Id=$id", ("$id", id));
        command.ExecuteNonQuery(); tx.Commit(); return 0;
    });

    // 원본 이미지를 photo 폴더에 복사하고 저장된 파일 이름을 반환한다.
    // - 파일 이름은 항상 "이력 일자_업로드 시간(yyyyMMdd_HHmmss)"으로 바꾼다. 같은 이름이 있으면 _2, _3…을 붙인다.
    // - 원본이 이미 photo 폴더에 다른 이름으로 있어도 새 이름으로 복사한다. 기존 파일은 이름을 바꾸거나 덮어쓰지 않는다
    //   (다른 이력이 그 파일을 참조할 수 있기 때문이다).
    internal static string StoreImage(string sourcePath, string photoFolder, DateTime entryDate, DateTime uploadTime, List<string> copied)
    {
        var source = Path.GetFullPath(sourcePath);
        if (!File.Exists(source)) throw new FileNotFoundException("첨부할 이미지 파일을 찾을 수 없습니다.", source);
        if (!IsImageFile(source)) throw new ArgumentException($"지원하지 않는 이미지 형식입니다: {Path.GetFileName(source)}");
        Directory.CreateDirectory(photoFolder);
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(photoFolder));

        string extension = Path.GetExtension(source);
        string stamp = $"{entryDate:yyyyMMdd}_{uploadTime:HHmmss}";
        var candidates = new List<string> { stamp + extension };
        candidates.AddRange(Enumerable.Range(2, 998).Select(n => $"{stamp}_{n}{extension}"));
        foreach (var name in candidates)
        {
            var target = Path.Combine(folder, name);
            if (File.Exists(target)) continue;
            FileStream destination;
            try { destination = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
            catch (IOException) when (File.Exists(target)) { continue; } // 동시에 같은 이름이 만들어진 경우 다음 이름을 시도한다.
            copied.Add(target);
            using (destination)
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            { input.CopyTo(destination); destination.Flush(true); }
            return name;
        }
        throw new IOException("photo 폴더에 저장할 수 있는 파일 이름을 찾지 못했습니다.");
    }
}
