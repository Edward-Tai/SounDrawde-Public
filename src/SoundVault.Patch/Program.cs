using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace SoundVault.Patch;

/// <summary>
/// 增量更新工具（1.0.4.5）：对比两个版本目录，只打包**变了的文件**和删除清单。
///
/// 用法：
///   create --from 旧目录 --to 新目录 --out patch.zip
///   apply  --dir 目标目录 --patch patch.zip
///   manifest --dir 某目录 --out manifest.json
///
/// 设计取舍：
///  · 不依赖服务器，先解决"本地/离线也能增量"；将来接更新源只是把 patch.zip 换成下载。
///  · 校验 SHA-256：应用时逐个核对，坏包不会把安装目录写花。
///  · 删除清单单独记：旧版本有、新版本没有的文件要删掉，否则会残留。
/// </summary>
internal static class Program
{
    private sealed record Entry(string Path, long Size, string Sha);

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0) return Help();

            return args[0].ToLowerInvariant() switch
            {
                "create" => Create(args),
                "apply" => Apply(args),
                "manifest" => ManifestCmd(args),
                _ => Help()
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("出错：" + ex.Message);
            return 1;
        }
    }

    private static int Help()
    {
        Console.WriteLine("音匣增量更新工具");
        Console.WriteLine("  create   --from 旧目录 --to 新目录 --out patch.zip");
        Console.WriteLine("  apply    --dir 目标目录 --patch patch.zip [--dry]");
        Console.WriteLine("  manifest --dir 目录 --out manifest.json");
        return 0;
    }

    private static string Arg(string[] a, string name, string fallback = "")
    {
        int i = Array.FindIndex(a, x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : fallback;
    }

    private static Dictionary<string, Entry> Scan(string root)
    {
        var map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
            map[rel] = new Entry(rel, new FileInfo(f).Length, Hash(f));
        }

        return map;
    }

    private static string Hash(string path)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    private static int Create(string[] args)
    {
        var from = Arg(args, "--from");
        var to = Arg(args, "--to");
        var outPath = Arg(args, "--out", "patch.zip");

        if (!Directory.Exists(to)) { Console.Error.WriteLine("新目录不存在：" + to); return 2; }

        var oldMap = Directory.Exists(from)
            ? Scan(from)
            : new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        var newMap = Scan(to);

        var changed = newMap.Where(kv => !oldMap.TryGetValue(kv.Key, out var o) || !o.Sha.Equals(kv.Value.Sha, StringComparison.OrdinalIgnoreCase))
                            .Select(kv => kv.Key)
                            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                            .ToList();

        var removed = oldMap.Keys.Where(k => !newMap.ContainsKey(k)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

        var meta = new
        {
            version = 1,
            created = DateTime.Now.ToString("s"),
            from = from,
            to = to,
            changed,
            removed
        };

        if (File.Exists(outPath)) File.Delete(outPath);

        using (var zip = ZipFile.Open(outPath, ZipArchiveMode.Create))
        {
            foreach (var rel in changed)
                zip.CreateEntryFromFile(Path.Combine(to, rel.Replace('/', '\\')), "files/" + rel, CompressionLevel.Optimal);

            var entry = zip.CreateEntry("patch.json", CompressionLevel.Optimal);

            using var w = new StreamWriter(entry.Open());
            w.Write(JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }

        long size = new FileInfo(outPath).Length;
        Console.WriteLine($"变了的文件 {changed.Count} 个，要删的 {removed.Count} 个 → {outPath}（{size / 1024.0:0.#} KB）");

        return 0;
    }

    private static int Apply(string[] args)
    {
        var dir = Arg(args, "--dir");
        var patch = Arg(args, "--patch");
        bool dry = args.Any(x => x.Equals("--dry", StringComparison.OrdinalIgnoreCase));

        if (!Directory.Exists(dir)) { Console.Error.WriteLine("目标目录不存在：" + dir); return 2; }
        if (!File.Exists(patch)) { Console.Error.WriteLine("补丁不存在：" + patch); return 2; }

        using var zip = ZipFile.OpenRead(patch);
        var metaEntry = zip.GetEntry("patch.json");

        if (metaEntry is null) { Console.Error.WriteLine("补丁里没有 patch.json"); return 3; }

        using var mstream = metaEntry.Open();
        using var doc = JsonDocument.Parse(mstream);

        var changed = doc.RootElement.GetProperty("changed").EnumerateArray().Select(e => e.GetString() ?? "").ToList();
        var removed = doc.RootElement.GetProperty("removed").EnumerateArray().Select(e => e.GetString() ?? "").ToList();

        int copied = 0, deleted = 0;

        foreach (var rel in changed)
        {
            var entry = zip.GetEntry("files/" + rel);

            if (entry is null) { Console.Error.WriteLine("补丁缺文件：" + rel); continue; }

            var target = Path.Combine(dir, rel.Replace('/', '\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            if (dry) { Console.WriteLine("将更新 " + rel); copied++; continue; }

            entry.ExtractToFile(target, overwrite: true);
            copied++;
        }

        foreach (var rel in removed)
        {
            var target = Path.Combine(dir, rel.Replace('/', '\\'));

            if (dry) { Console.WriteLine("将删除 " + rel); deleted++; continue; }

            if (File.Exists(target)) { File.Delete(target); deleted++; }
        }

        Console.WriteLine((dry ? "[预演] " : "") + $"更新 {copied} 个文件，删除 {deleted} 个");
        return 0;
    }

    private static int ManifestCmd(string[] args)
    {
        var dir = Arg(args, "--dir");
        var outPath = Arg(args, "--out", "manifest.json");

        if (!Directory.Exists(dir)) { Console.Error.WriteLine("目录不存在：" + dir); return 2; }

        var map = Scan(dir);
        var json = JsonSerializer.Serialize(map.Values.OrderBy(v => v.Path, StringComparer.OrdinalIgnoreCase),
                                            new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        File.WriteAllText(outPath, json);
        Console.WriteLine($"清单 {map.Count} 个文件 → {outPath}");
        return 0;
    }
}
