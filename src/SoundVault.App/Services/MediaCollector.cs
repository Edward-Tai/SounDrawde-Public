using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace SoundVault.App.Services;

/// <summary>
/// 需求 4.2（B 方案）：把选中的素材**复制**到用户指定目录，并生成清单 CSV。
/// 只复制、不动原文件；同内容按 SHA-256 去重（同一批重复的、以及以前收集过的都不再复制）。
/// </summary>
public static class MediaCollector
{
    public const string ManifestName = "_素材清单.csv";

    public sealed class Result
    {
        public int Copied { get; set; }
        public int Reused { get; set; }
        public int Failed { get; set; }
        public string Folder { get; set; } = "";
        public string ManifestPath { get; set; } = "";
        public List<string> Errors { get; } = new();
    }

    public static Result Collect(IEnumerable<string> sources, string destDir,
                                Action<int, int>? progress = null)
    {
        var result = new Result { Folder = destDir };

        if (string.IsNullOrWhiteSpace(destDir)) throw new InvalidOperationException("没有指定目标文件夹");
        Directory.CreateDirectory(destDir);

        var files = sources.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // 哈希(前16位) → 副本文件名：先装已有清单，再加本批
        var byHash = LoadExisting(destDir);
        var rows = new List<string>();
        int done = 0;

        foreach (var src in files)
        {
            done++;
            progress?.Invoke(done, files.Count);

            try
            {
                string hash = HashOf(src);
                string key = ShortHash(hash);

                if (byHash.TryGetValue(key, out string? existing))
                {
                    rows.Add(Row(src, existing, new FileInfo(src).Length, hash));
                    result.Reused++;
                    continue;
                }

                string name = UniqueName(destDir, Path.GetFileName(src));
                File.Copy(src, Path.Combine(destDir, name), overwrite: false);

                byHash[key] = name;
                rows.Add(Row(src, name, new FileInfo(src).Length, hash));
                result.Copied++;
            }
            catch (Exception ex)
            {
                result.Failed++;
                result.Errors.Add(Path.GetFileName(src) + "：" + ex.Message);
                Log.Warn("收集", "复制失败 " + src, ex);
            }
        }

        string manifest = Path.Combine(destDir, ManifestName);

        // 追加：保留之前收集过的行，再加这批
        var sb = new StringBuilder();
        if (!File.Exists(manifest)) sb.AppendLine("原名,原路径,副本文件名,字节,SHA256前16,时间");
        else
        {
            var old = File.ReadAllText(manifest);
            if (old.Length > 0) sb.Append(old.EndsWith("\n") ? old : old + Environment.NewLine);
        }

        foreach (var r in rows) sb.AppendLine(r);

        File.WriteAllText(manifest, sb.ToString(), new UTF8Encoding(true));
        result.ManifestPath = manifest;

        return result;
    }

    private static string ShortHash(string hash) => hash.Substring(0, Math.Min(16, hash.Length));

    /// <summary>读目标目录里已有的清单，建立「SHA256 前 16 位 → 副本文件名」。</summary>
    private static Dictionary<string, string> LoadExisting(string dir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string manifest = Path.Combine(dir, ManifestName);
        if (!File.Exists(manifest)) return map;

        try
        {
            foreach (var line in File.ReadAllLines(manifest).Skip(1))
            {
                var parts = SplitCsv(line);
                if (parts.Count < 5) continue;

                string copy = parts[2];
                string hash = parts[4];
                if (hash.Length > 0 && File.Exists(Path.Combine(dir, copy))) map[hash] = copy;
            }
        }
        catch { /* 清单坏了就当没有 */ }

        return map;
    }

    /// <summary>极简 CSV 拆分：认双引号包裹与 "" 转义。</summary>
    private static List<string> SplitCsv(string line)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];

            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else sb.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { list.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }

        list.Add(sb.ToString());
        return list;
    }

    private static string Row(string src, string copyName, long bytes, string hash)
        => string.Join(",",
            Csv(Path.GetFileName(src)),
            Csv(src),
            Csv(copyName),
            bytes.ToString(CultureInfo.InvariantCulture),
            Csv(ShortHash(hash)),
            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));

    private static string Csv(string v) => "\"" + (v ?? "").Replace("\"", "\"\"") + "\"";

    private static string HashOf(string path)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    private static string UniqueName(string dir, string fileName)
    {
        if (!File.Exists(Path.Combine(dir, fileName))) return fileName;

        string baseName = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);

        for (int i = 2; i < 999; i++)
        {
            string candidate = $"{baseName}_{i}{ext}";
            if (!File.Exists(Path.Combine(dir, candidate))) return candidate;
        }

        return $"{baseName}_{Guid.NewGuid():N}{ext}";
    }
}
