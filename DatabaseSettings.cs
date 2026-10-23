using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dynamo;

public sealed class DatabaseSettings
{
    static readonly object Gate = new();
    public event EventHandler? Changed;
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TestDiary", "Data");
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
