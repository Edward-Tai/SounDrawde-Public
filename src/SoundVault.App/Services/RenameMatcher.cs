using System.IO;

namespace SoundVault.App.Services;

/// <summary>磁碟或索引中的檔案大小與修改時間戳記。</summary>
public readonly record struct FileStamp(string Path, long Size, long Mtime);

/// <summary>偵測到的改名或搬移配對。</summary>
public readonly record struct RenamePair(string OldPath, string NewPath);

/// <summary>
/// 差異掃描時的改名／搬移配對器：
/// 以「檔案大小 + 修改時間戳記」進行三層嚴格 1 對 1 唯一配對（任何重複鍵皆跳過，杜絕誤配）。
/// </summary>
public static class RenameMatcher
{
    public static List<RenamePair> Match(IReadOnlyList<FileStamp> vanished, IReadOnlyList<FileStamp> added)
    {
        var result = new List<RenamePair>();
        if (vanished.Count == 0 || added.Count == 0) return result;

        var usedOld = new HashSet<int>();
        var usedNew = new HashSet<int>();

        void RunPass<TKey>(Func<FileStamp, TKey> keySelector) where TKey : notnull
        {
            var oldMap = new Dictionary<TKey, int>();
            for (int i = 0; i < vanished.Count; i++)
            {
                if (usedOld.Contains(i) || vanished[i].Size <= 0) continue;
                var k = keySelector(vanished[i]);
                if (oldMap.ContainsKey(k)) oldMap[k] = -1; // 非唯一 → 標記為模糊鍵
                else oldMap[k] = i;
            }

            var newMap = new Dictionary<TKey, int>();
            for (int j = 0; j < added.Count; j++)
            {
                if (usedNew.Contains(j) || added[j].Size <= 0) continue;
                var k = keySelector(added[j]);
                if (newMap.ContainsKey(k)) newMap[k] = -1;
                else newMap[k] = j;
            }

            foreach (var kv in oldMap)
            {
                if (kv.Value < 0) continue;
                if (!newMap.TryGetValue(kv.Key, out int nj) || nj < 0) continue;
                int oi = kv.Value;
                usedOld.Add(oi);
                usedNew.Add(nj);
                result.Add(new RenamePair(vanished[oi].Path, added[nj].Path));
            }
        }

        // ① 檔名 + Size + Mtime（最常見於資料夾改名或整包搬移）
        RunPass(s => (FileName: Path.GetFileName(s.Path).ToLowerInvariant(), s.Size, s.Mtime));
        // ② 同目錄 + 副檔名 + Size + Mtime（同資料夾內音檔改名）
        RunPass(s => (Dir: (Path.GetDirectoryName(s.Path) ?? "").ToLowerInvariant(),
            Ext: Path.GetExtension(s.Path).ToLowerInvariant(), s.Size, s.Mtime));
        // ③ 副檔名 + Size + Mtime（跨資料夾搬移兼改名）
        RunPass(s => (Ext: Path.GetExtension(s.Path).ToLowerInvariant(), s.Size, s.Mtime));

        return result;
    }

    /// <summary>
    /// 從檔案改名配對推導一對一改名的資料夾對應（僅當舊資料夾內所有已配對檔案皆指向同一新資料夾時收錄）。
    /// </summary>
    public static Dictionary<string, string> InferDirRenames(IReadOnlyList<RenamePair> pairs, string scopeRoot)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (pairs.Count == 0) return map;

        string normScope = NormalizeDir(scopeRoot);
        var perOldDir = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in pairs)
        {
            string oldDir = NormalizeDir(Path.GetDirectoryName(p.OldPath) ?? "");
            string newDir = NormalizeDir(Path.GetDirectoryName(p.NewPath) ?? "");
            if (oldDir.Length == 0 || newDir.Length == 0) continue;
            if (!perOldDir.TryGetValue(oldDir, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                perOldDir[oldDir] = set;
            }
            set.Add(newDir);
        }

        foreach (var kv in perOldDir)
        {
            if (kv.Value.Count != 1) continue;
            string newDir = kv.Value.First();
            if (string.Equals(kv.Key, newDir, StringComparison.OrdinalIgnoreCase)) continue;
            if (normScope.Length > 0 && (!IsUnder(kv.Key, normScope) || !IsUnder(newDir, normScope))) continue;
            map[kv.Key] = newDir;
        }

        return map;
    }

    private static string NormalizeDir(string dir) => dir.TrimEnd('\\', '/');

    private static bool IsUnder(string dir, string root) =>
        string.Equals(dir, root, StringComparison.OrdinalIgnoreCase)
        || dir.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>依檔案與目錄改名對照表重新映射路徑（支援精確匹配與目錄前綴替換）。</summary>
    public static bool TryRemapPath(
        string path,
        IReadOnlyDictionary<string, string>? fileMap,
        IReadOnlyDictionary<string, string>? dirMap,
        out string mapped)
    {
        mapped = path;
        if (string.IsNullOrEmpty(path)) return false;

        if (fileMap is not null && fileMap.TryGetValue(path, out var directFile) && !string.IsNullOrEmpty(directFile))
        {
            if (string.Equals(path, directFile, StringComparison.Ordinal)) return false;
            mapped = directFile;
            return true;
        }

        if (dirMap is null || dirMap.Count == 0) return false;

        string norm = NormalizeDir(path);
        if (dirMap.TryGetValue(norm, out var exactDir) && !string.IsNullOrEmpty(exactDir))
        {
            if (string.Equals(path, exactDir, StringComparison.Ordinal)) return false;
            mapped = exactDir;
            return true;
        }

        string? bestOld = null;
        string? bestNew = null;
        foreach (var kv in dirMap)
        {
            string oldDir = NormalizeDir(kv.Key);
            if (oldDir.Length == 0) continue;
            if (!path.StartsWith(oldDir + "\\", StringComparison.OrdinalIgnoreCase)) continue;
            if (bestOld is null || oldDir.Length > bestOld.Length)
            {
                bestOld = oldDir;
                bestNew = NormalizeDir(kv.Value);
            }
        }

        if (bestOld is null || bestNew is null) return false;
        string candidate = bestNew + path[bestOld.Length..];
        if (string.Equals(path, candidate, StringComparison.Ordinal)) return false;
        mapped = candidate;
        return true;
    }

    /// <summary>批次遷移清單內的檔案或資料夾路徑，保持去重。</summary>
    public static int MigratePathList(
        IList<string> paths,
        IReadOnlyDictionary<string, string>? fileMap,
        IReadOnlyDictionary<string, string>? dirMap)
    {
        if (paths.Count == 0) return 0;
        int changed = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var updated = new List<string>(paths.Count);
        bool anyChange = false;

        foreach (var p in paths)
        {
            if (TryRemapPath(p, fileMap, dirMap, out var next))
            {
                anyChange = true;
                changed++;
                if (seen.Add(next)) updated.Add(next);
            }
            else if (seen.Add(p))
            {
                updated.Add(p);
            }
        }

        if (!anyChange) return 0;
        paths.Clear();
        foreach (var item in updated) paths.Add(item);
        return changed;
    }

    /// <summary>批次遷移以檔案或資料夾路徑為 Key 的字典項目。</summary>
    public static int MigratePathDict<T>(
        IDictionary<string, T> dict,
        IReadOnlyDictionary<string, string>? fileMap,
        IReadOnlyDictionary<string, string>? dirMap)
    {
        if (dict.Count == 0) return 0;
        var moves = new List<(string OldKey, string NewKey, T Val)>();
        foreach (var kv in dict)
        {
            if (TryRemapPath(kv.Key, fileMap, dirMap, out var next))
                moves.Add((kv.Key, next, kv.Value));
        }
        if (moves.Count == 0) return 0;

        foreach (var (oldKey, _, _) in moves)
            dict.Remove(oldKey);
        foreach (var (_, newKey, val) in moves)
            dict[newKey] = val;

        return moves.Count;
    }
}
