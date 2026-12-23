using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace SoundVault.Setup;

/// <summary>
/// 增量更新（1.0.4.5）：把 `<版本>-patch.zip` 应用到已安装目录。
///
/// 补丁由 `SoundVault.Patch create` 生成：只含**变了的文件** + 删除清单 + SHA-256。
/// 装完之后会**重算 manifest.json**，这样下一版还能继续用增量。
///
/// 用法：`聲淵安裝程式.exe --patch D:\patch-1.0.4.6.zip [--dir 安装目录] [--yes]`
/// 不写 --dir 时从注册表 UninstallString 里读安装目录。
/// </summary>
internal static class Patcher
{
    /// <summary>应用补丁；返回一句话结果（给日志和完成页用）。</summary>
    public static string Apply(string patchPath, string installDir, Action<string>? log = null)
    {
        void Say(string s) => log?.Invoke(s);

        if (!File.Exists(patchPath)) throw new FileNotFoundException("补丁不存在", patchPath);

        installDir = installDir.TrimEnd('\\');

        if (!Directory.Exists(installDir)) throw new DirectoryNotFoundException("安装目录不存在：" + installDir);

        // 目标像不像声渊的安装目录（防止把补丁应用到错地方）
        if (!File.Exists(Path.Combine(installDir, "聲淵.exe")) &&
            !File.Exists(Path.Combine(installDir, "SoundVault.App.dll")))
            throw new InvalidOperationException("这个目录不像声渊的安装目录：" + installDir);

        using var zip = ZipFile.OpenRead(patchPath);

        var metaEntry = zip.GetEntry("patch.json")
                        ?? throw new InvalidOperationException("补丁里没有 patch.json（是不是拿错了文件）");

        List<string> changed, removed;

        using (var s = metaEntry.Open())
        using (var doc = JsonDocument.Parse(s))
        {
            changed = doc.RootElement.GetProperty("changed").EnumerateArray().Select(e => e.GetString() ?? "").ToList();
            removed = doc.RootElement.GetProperty("removed").EnumerateArray().Select(e => e.GetString() ?? "").ToList();
        }

        int done = 0, del = 0;

        foreach (var rel in changed)
        {
            var entry = zip.GetEntry("files/" + rel);

            if (entry is null)
            {
                Say("补丁缺文件，跳过：" + rel);
                continue;
            }

            var target = Path.Combine(installDir, rel.Replace('/', '\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            // 先写临时文件再替换：中途断电不会留下半个 dll
            var tmp = target + ".new";
            entry.ExtractToFile(tmp, overwrite: true);
            File.Move(tmp, target, overwrite: true);
            done++;
        }

        foreach (var rel in removed)
        {
            var target = Path.Combine(installDir, rel.Replace('/', '\\'));

            if (!File.Exists(target)) continue;

            File.Delete(target);
            del++;
        }

        RecomputeManifest(installDir, changed, removed);
        Say($"补丁应用完成：更新 {done} 个文件，删除 {del} 个");

        return $"更新 {done} 个文件 / 删除 {del} 个";
    }

    /// <summary>重算 manifest.json（下次增量要用它）。</summary>
    private static void RecomputeManifest(string dir, List<string> changed, List<string> removed)
    {
        var list = new List<object>();

        // 清單決定解除安裝會刪什麼：只列聲淵自己的檔案，不能把使用者放進來的檔案也收進去
        var gone = removed.Select(r => InstallLayout.ResolveProgramFile(dir, r)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = InstallLayout.ProgramFiles(dir)
            .Concat(changed.Select(r => InstallLayout.ResolveProgramFile(dir, r)).OfType<string>().Where(File.Exists))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(f => !gone.Contains(f))
            .ToList();

        foreach (var f in files)
        {
            var rel = Path.GetRelativePath(dir, f).Replace('\\', '/');

            // 清单自己不入清单（否则每次都变）
            if (rel.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)) continue;

            using var sha = SHA256.Create();
            using var fs = File.OpenRead(f);
            var hash = Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();

            list.Add(new { Path = rel, Size = new FileInfo(f).Length, Sha = hash });
        }

        var json = JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        File.WriteAllText(Path.Combine(dir, "manifest.json"), json);
    }
}
