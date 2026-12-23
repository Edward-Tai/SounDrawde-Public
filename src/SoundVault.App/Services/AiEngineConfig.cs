using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SoundVault.App.Services;

/// <summary>
/// 聲淵交給 AI 引擎的設定（&lt;資料資料夾&gt;\ai\config.json）：音效庫清單與索引位置。
/// 引擎資料夾自帶 config.json 時（開發機）不使用這份，維持原本的單一音效庫與既有索引。
/// </summary>
public static class AiEngineConfig
{
    public sealed class Library
    {
        /// <summary>索引裡代表這個庫的名稱；磁碟機代號或位置改變時維持不變，索引才能沿用。</summary>
        [JsonPropertyName("key")] public string Key { get; set; } = "";
        [JsonPropertyName("path")] public string Path { get; set; } = "";
    }

    private sealed class Payload
    {
        [JsonPropertyName("index_dir")] public string IndexDir { get; set; } = "";
        [JsonPropertyName("libraries")] public List<Library> Libraries { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static bool IsManaged(string engineDir) => !File.Exists(Path.Combine(engineDir, "config.json"));

    public static string ConfigPathIn(string dataDir) => Path.Combine(dataDir, "ai", "config.json");

    public static string IndexDirIn(string dataDir) => Path.Combine(dataDir, "ai", "index");

    /// <summary>寫入設定；內容沒變就不動檔案。</summary>
    public static void Save(string dataDir, IEnumerable<string> roots)
    {
        string path = ConfigPathIn(dataDir);
        string old = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";
        List<Library> previous = new();
        try { if (old.Length > 0) previous = JsonSerializer.Deserialize<Payload>(old)?.Libraries ?? new(); }
        catch (JsonException) { }

        string text = JsonSerializer.Serialize(
            new Payload { IndexDir = IndexDirIn(dataDir), Libraries = AssignKeys(previous, roots) }, Json);
        if (text == old) return;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// 決定每個音效庫的索引名稱：同路徑沿用舊名；路徑變了但資料夾同名，視為搬移也沿用；其餘用資料夾名，重複就加編號。
    /// </summary>
    public static List<Library> AssignKeys(IReadOnlyList<Library> previous, IEnumerable<string> roots)
    {
        var paths = roots
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var result = paths.Select(p => new Library
        {
            Path = p,
            Key = previous.FirstOrDefault(o => SamePath(o.Path, p))?.Key ?? ""
        }).ToList();
        var used = new HashSet<string>(result.Select(l => l.Key).Where(k => k.Length > 0), StringComparer.OrdinalIgnoreCase);

        foreach (var lib in result.Where(l => l.Key.Length == 0))
        {
            string name = NameOf(lib.Path);
            string? moved = previous.FirstOrDefault(o => !used.Contains(o.Key)
                && string.Equals(NameOf(o.Path), name, StringComparison.OrdinalIgnoreCase))?.Key;
            string key = moved ?? name;
            for (int i = 2; used.Contains(key); i++) key = $"{name} ({i})";
            lib.Key = key;
            used.Add(key);
        }
        return result;
    }

    private static string Normalize(string path)
    {
        string p = path.Trim().Replace('/', '\\').TrimEnd('\\');
        return p.EndsWith(':') ? p + "\\" : p;
    }

    private static bool SamePath(string a, string b) => string.Equals(Normalize(a), b, StringComparison.OrdinalIgnoreCase);

    private static string NameOf(string path)
    {
        string p = path.TrimEnd('\\');
        string name = p[(p.LastIndexOf('\\') + 1)..].TrimEnd(':').Replace("#t=", "_");   // #t= 是片段時間的分隔記號
        return name.Length == 0 ? "Library" : name;
    }
}
