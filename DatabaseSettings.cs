using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dynamo;

public sealed class DatabaseSettings
{
    static readonly object Gate = new();
    public event EventHandler? Changed;
    // 실행 파일 옆 "data" 폴더 (휴대용 위치)
    public static string PortableFolder => Path.Combine(AppContext.BaseDirectory, "data");
    // 이전 버전의 기본 위치 (사용자별 쓰기 가능 저장소)
    public static string LegacyFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TestDiary", "Data");

    // 설정 파일이 없을 때의 기본 DB 폴더. 우선순위:
    // 1) 실행 폴더\data에 DB가 있으면 사용, 2) 이전 위치에 기존 DB가 있으면 재연결(빈 DB 생성 방지),
    // 3) 실행 폴더\data에 쓸 수 있으면 사용, 4) 쓸 수 없으면(예: Program Files) 이전 위치로 대체
    public static string DefaultFolder
    {
        get
        {
            if (File.Exists(Path.Combine(PortableFolder, "TestDiary.db"))) return PortableFolder;
            if (File.Exists(Path.Combine(LegacyFolder, "TestDiary.db"))) return LegacyFolder;
            return CanCreateFolder(PortableFolder) ? PortableFolder : LegacyFolder;
        }
    }

    // 폴더를 만들 수 있는지(가장 가까운 기존 상위 폴더에 쓸 수 있는지) 확인한다. 폴더는 만들지 않는다.
    static bool CanCreateFolder(string folder)
    {
        try
        {
            var probeFolder = folder;
            while (!Directory.Exists(probeFolder))
                probeFolder = Path.GetDirectoryName(probeFolder) ?? throw new DirectoryNotFoundException(folder);
            var probe = Path.Combine(probeFolder, ".testdiary-probe-" + Guid.NewGuid().ToString("N"));
            using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            stream.WriteByte(0);
            return true;
        }
        catch { return false; }
    }
    public string FilePath { get; }
    public DatabaseSettings(string? filePath = null) => FilePath = filePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TestDiary", "settings.json");

    public string LoadFolder()
    {
        if (!File.Exists(FilePath)) return DefaultFolder;
        var settings = JsonSerializer.Deserialize<StoredSettings>(File.ReadAllText(FilePath));
        if (settings is null) throw new InvalidDataException("설정 파일이 올바르지 않습니다.");
        return NormalizeFolder(settings.DatabaseFolder);
    }

    public static string NormalizeFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
            throw new ArgumentException("DB 저장 폴더의 전체 경로를 지정해 주세요.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    }

    public void SaveFolder(string folder)
    {
        Update(json => json["DatabaseFolder"] = NormalizeFolder(folder));
    }

    JsonObject ReadJson() => File.Exists(FilePath)
        ? JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject ?? throw new InvalidDataException("설정 파일이 올바르지 않습니다.")
        : new JsonObject { ["DatabaseFolder"] = DefaultFolder };

    public bool AllowQueryEditing
    {
        get { lock (Gate) return ReadJson()["AllowQueryEditing"]?.GetValue<bool>() ?? false; }
    }
    public void SetAllowQueryEditing(bool value) => Update(json => json["AllowQueryEditing"] = value);
    public T WithQueryEditPermission<T>(Func<T> operation)
    {
        lock (Gate)
        {
            if (!AllowQueryEditing) throw new InvalidOperationException("시험일지 조회 데이터 수정 허용이 OFF입니다.");
            return operation();
        }
    }
    static string DatabaseKey(string databasePath) => Path.GetFullPath(databasePath).ToUpperInvariant();
    public HashSet<long> HiddenQueryFields(string databasePath)
    {
        lock (Gate)
        {
            var array = ReadJson()["HiddenQueryFields"]?[DatabaseKey(databasePath)] as JsonArray;
            return array is null ? [] : array.Select(item => item!.GetValue<long>()).ToHashSet();
        }
    }
    public void SaveHiddenQueryFields(string databasePath, IEnumerable<long> ids) => Update(json =>
    {
        var fields = json["HiddenQueryFields"] as JsonObject;
        if (fields is null) { fields = new JsonObject(); json["HiddenQueryFields"] = fields; }
        fields[DatabaseKey(databasePath)] = new JsonArray(ids.Distinct().Select(id => JsonValue.Create(id)).ToArray());
    });
    void Update(Action<JsonObject> update)
    {
        lock (Gate)
        {
            var json = ReadJson(); update(json); WriteJson(json);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
    void WriteJson(JsonObject json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, json, new JsonSerializerOptions { WriteIndented = true });
                stream.Flush(true);
            }
            File.Move(temporary, FilePath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    sealed record StoredSettings(string DatabaseFolder);
}
