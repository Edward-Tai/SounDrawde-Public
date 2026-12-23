using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SoundVault.App.Models;

namespace SoundVault.App.Services;

/// <summary>
/// 動態資料夾群組解析器（純邏輯）：
/// 群組掛載資料夾時只儲存 Collection.Folders，不把音檔逐條複製進 Paths；
/// 顯示計數、子資料夾展開與單條排除皆以記憶體目錄索引即時計算。
/// </summary>
public static class GroupFolderResolver
{
    public static string NormalizeDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return "";
        var s = dir.Trim().Replace('/', '\\');
        if (s.Length == 2 && s[1] == ':' && char.IsLetter(s[0]))
            return s + "\\";
        if (s.Length >= 3 && s[1] == ':' && s[2] == '\\' && s[3..].Trim('\\').Length == 0)
            return $"{s[0]}:\\";
        return s.TrimEnd('\\');
    }

    public static bool IsDriveRoot(string norm) =>
        norm.Length == 3 && char.IsLetter(norm[0]) && norm[1] == ':' && norm[2] == '\\';

    public static bool IsUnderOrSame(string? path, string? dir)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(dir)) return false;
        var normDir = NormalizeDir(dir);
        var normPath = path.Trim().Replace('/', '\\');
        if (string.Equals(normPath.TrimEnd('\\'), normDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return true;
        var prefix = IsDriveRoot(normDir) ? normDir : normDir + "\\";
        return normPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>去重並移除已被同集合中祖先資料夾涵蓋的子資料夾（保留相對順序）。</summary>
    public static List<string> PruneNestedFolders(IEnumerable<string> folders)
    {
        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in folders)
        {
            var norm = NormalizeDir(raw);
            if (norm.Length == 0 || !seen.Add(norm)) continue;
            unique.Add(norm);
        }

        if (unique.Count <= 1) return unique;

        var result = new List<string>(unique.Count);
        foreach (var d in unique)
        {
            bool coveredByAncestor = false;
            foreach (var other in unique)
            {
                if (string.Equals(d, other, StringComparison.OrdinalIgnoreCase)) continue;
                if (other.Length < d.Length && IsUnderOrSame(d, other))
                {
                    coveredByAncestor = true;
                    break;
                }
            }
            if (!coveredByAncestor)
                result.Add(d);
        }
        return result;
    }

    /// <summary>計算群組（含子樹）的唯一有效音檔總數。</summary>
    public static int CountCollectionTotal(
        IReadOnlyList<string> paths,
        IReadOnlyList<string> folders,
        IReadOnlyList<string> excludedPaths,
        Func<string, int> countDir)
    {
        var topFolders = PruneNestedFolders(folders);
        var excludedSet = BuildPathSet(excludedPaths);

        int folderNet = 0;
        if (topFolders.Count > 0)
        {
            int rawSum = 0;
            foreach (var f in topFolders)
                rawSum += Math.Max(0, countDir(f));

            int excludedInFolders = 0;
            if (excludedSet.Count > 0)
            {
                foreach (var ex in excludedSet)
                {
                    if (IsInAnyFolder(ex, topFolders))
                        excludedInFolders++;
                }
            }
            folderNet = Math.Max(0, rawSum - excludedInFolders);
        }

        int looseCount = 0;
        if (paths.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in paths)
            {
                if (string.IsNullOrWhiteSpace(p) || !seen.Add(p)) continue;
                if (excludedSet.Contains(p)) continue;
                if (topFolders.Count > 0 && IsInAnyFolder(p, topFolders)) continue;
                looseCount++;
            }
        }

        return folderNet + looseCount;
    }

    /// <summary>計算群組在指定資料夾範圍（含其子樹）內的有效音檔數。</summary>
    public static int CountUnderDir(
        string dir,
        IReadOnlyList<string> paths,
        IReadOnlyList<string> folders,
        IReadOnlyList<string> excludedPaths,
        Func<string, int> countDir,
        CollectionDirIndex? pathIndex = null)
    {
        var normDir = NormalizeDir(dir);
        if (normDir.Length == 0) return 0;

        var topFolders = PruneNestedFolders(folders);
        bool fullyMounted = topFolders.Any(f => IsUnderOrSame(normDir, f));
        if (fullyMounted)
        {
            int total = Math.Max(0, countDir(normDir));
            if (excludedPaths.Count > 0)
            {
                var excludedSet = BuildPathSet(excludedPaths);
                int cut = 0;
                foreach (var ex in excludedSet)
                {
                    if (IsUnderOrSame(ex, normDir))
                        cut++;
                }
                total = Math.Max(0, total - cut);
            }
            return total;
        }

        var subMounted = topFolders.Where(f => IsUnderOrSame(f, normDir)).ToList();
        if (subMounted.Count == 0 && excludedPaths.Count == 0 && pathIndex is not null)
            return pathIndex.TotalCount(normDir);

        var excludedAll = BuildPathSet(excludedPaths);
        int sum = 0;
        foreach (var f in subMounted)
            sum += Math.Max(0, countDir(f));

        if (sum > 0 && excludedAll.Count > 0)
        {
            int cut = 0;
            foreach (var ex in excludedAll)
            {
                if (IsInAnyFolder(ex, subMounted))
                    cut++;
            }
            sum = Math.Max(0, sum - cut);
        }

        if (paths.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in paths)
            {
                if (string.IsNullOrWhiteSpace(p) || !seen.Add(p)) continue;
                if (!IsUnderOrSame(p, normDir)) continue;
                if (excludedAll.Contains(p)) continue;
                if (subMounted.Count > 0 && IsInAnyFolder(p, subMounted)) continue;
                sum++;
            }
        }

        return sum;
    }

    /// <summary>取得群組在指定資料夾下的所有有效直接子目錄（合併動態掛載與散音檔路徑）。</summary>
    public static List<string> GetDirectSubDirs(
        string dir,
        IReadOnlyList<string> paths,
        IReadOnlyList<string> folders,
        IReadOnlyList<string> excludedPaths,
        Func<string, IReadOnlyList<string>> getDbSubDirs,
        Func<string, int> countDir,
        CollectionDirIndex? pathIndex,
        IComparer<string>? comparer = null)
    {
        var normDir = NormalizeDir(dir);
        if (normDir.Length == 0) return new List<string>();

        var topFolders = PruneNestedFolders(folders);
        bool fullyMounted = topFolders.Any(f => IsUnderOrSame(normDir, f));

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string candidate)
        {
            var norm = NormalizeDir(candidate);
            if (norm.Length == 0 || !seen.Add(norm)) return;
            if (excludedPaths.Count > 0)
            {
                if (CountUnderDir(norm, paths, folders, excludedPaths, countDir, pathIndex) <= 0)
                    return;
            }
            result.Add(norm);
        }

        if (fullyMounted)
        {
            foreach (var sub in getDbSubDirs(normDir))
                TryAdd(sub);
        }

        if (pathIndex is not null)
        {
            foreach (var sub in pathIndex.DirectSubDirs(normDir))
                TryAdd(sub);
        }

        if (result.Count > 1)
        {
            var cmp = comparer ?? StringComparer.OrdinalIgnoreCase;
            result.Sort((a, b) => cmp.Compare(Path.GetFileName(a), Path.GetFileName(b)));
        }

        return result;
    }

    /// <summary>
    /// 深度模式的範圍：要連同子資料夾一起讀的目錄，以及不在這些目錄裡的散音檔。
    /// dir 為空代表整個群組；已排除的音檔不會出現在散音檔中，目錄內的仍須由呼叫端濾掉。
    /// </summary>
    public static (List<string> Dirs, List<string> LoosePaths) DeepScope(
        string? dir,
        IReadOnlyList<string> paths,
        IReadOnlyList<string> folders,
        IReadOnlyList<string> excludedPaths)
    {
        var normDir = NormalizeDir(dir);
        var dirs = PruneNestedFolders(folders);
        if (normDir.Length > 0)
        {
            dirs = dirs.Any(f => IsUnderOrSame(normDir, f))
                ? new List<string> { normDir }
                : dirs.Where(f => IsUnderOrSame(f, normDir)).ToList();
        }

        var excluded = BuildPathSet(excludedPaths);
        var loose = BuildPathSet(paths)
            .Where(p => !excluded.Contains(p)
                        && (normDir.Length == 0 || IsUnderOrSame(p, normDir))
                        && !IsInAnyFolder(p, dirs))
            .ToList();
        return (dirs, loose);
    }

    public static bool HasSubDirs(
        string dir,
        IReadOnlyList<string> paths,
        IReadOnlyList<string> folders,
        IReadOnlyList<string> excludedPaths,
        Func<string, IReadOnlyList<string>> getDbSubDirs,
        Func<string, int> countDir,
        CollectionDirIndex? pathIndex)
    {
        var normDir = NormalizeDir(dir);
        if (normDir.Length == 0) return false;

        var topFolders = PruneNestedFolders(folders);
        bool fullyMounted = topFolders.Any(f => IsUnderOrSame(normDir, f));

        if (excludedPaths.Count == 0)
        {
            if (fullyMounted && getDbSubDirs(normDir).Count > 0) return true;
            if (pathIndex is not null && pathIndex.HasSubDirs(normDir)) return true;
            return false;
        }

        return GetDirectSubDirs(normDir, paths, folders, excludedPaths, getDbSubDirs, countDir, pathIndex).Count > 0;
    }

    private static HashSet<string> BuildPathSet(IReadOnlyList<string> items)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (!string.IsNullOrWhiteSpace(item))
                set.Add(item);
        }
        return set;
    }

    private static bool IsInAnyFolder(string path, IReadOnlyList<string> folders)
    {
        foreach (var f in folders)
        {
            if (IsUnderOrSame(path, f))
                return true;
        }
        return false;
    }
}
