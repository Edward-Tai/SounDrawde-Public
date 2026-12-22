using System;
using System.Collections.Generic;
using System.IO;

namespace SoundVault.App.Services;

/// <summary>
/// 搜尋結果所在資料夾（含上層祖先）計算與路徑範圍比對工具。
/// 獨立為純邏輯靜態類別，供主程式左側欄標記與單元測試共用。
/// </summary>
public static class SearchHitFolders
{
    /// <summary>規範化目錄路徑（去掉尾斜線，但保留磁碟機根目錄如 C:\）。</summary>
    public static string NormalizeDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var trimmed = path.Trim();
        if (trimmed.Length <= 3) return trimmed;
        return trimmed.TrimEnd('\\', '/');
    }

    /// <summary>
    /// 收集所有命中音檔的所在目錄及其往上一路的祖先目錄（含磁碟機根目錄）。
    /// </summary>
    public static HashSet<string> CollectHitDirectories(IEnumerable<string> filePaths)
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (filePaths is null) return dirs;

        foreach (var raw in filePaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;

            string? cur = NormalizeDir(Path.GetDirectoryName(raw));
            while (!string.IsNullOrEmpty(cur))
            {
                // 若該祖先目錄已在集合中，更上層的祖先也必定已加入，可提早結束
                if (!dirs.Add(cur)) break;

                string? parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent)) break;
                parent = NormalizeDir(parent);
                if (string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase)) break;
                cur = parent;
            }
        }

        return dirs;
    }

    /// <summary>判斷指定目錄是否包含（直接或間接）搜尋命中的音檔。</summary>
    public static bool HasHitDir(IReadOnlySet<string>? hitDirs, string? dirPath)
    {
        if (hitDirs is null || hitDirs.Count == 0 || string.IsNullOrWhiteSpace(dirPath))
            return false;

        return hitDirs.Contains(NormalizeDir(dirPath));
    }

    /// <summary>判斷 path 是否位於 dir 內或與 dir 相同（避免 C:\SFX\Dog 誤配 C:\SFX\Dogs）。</summary>
    public static bool IsUnderOrSame(string? path, string? dir)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(dir))
            return false;

        var normPath = NormalizeDir(path);
        var normDir = NormalizeDir(dir);
        if (string.IsNullOrEmpty(normPath) || string.IsNullOrEmpty(normDir))
            return false;

        if (string.Equals(normPath, normDir, StringComparison.OrdinalIgnoreCase))
            return true;

        var prefix = normDir.EndsWith('\\') || normDir.EndsWith('/')
            ? normDir
            : normDir + "\\";

        return normPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
