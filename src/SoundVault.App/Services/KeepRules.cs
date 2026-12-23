using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SoundVault.App.Services;

/// <summary>
/// 重複音檔「智慧勾選」的保留規則（使用者設定，僅本機、不同步：各台電腦的資料夾位置可能不同）。
/// 先比資料夾，再依序比其他條件；只決定每組建議保留哪一份，不影響「每組至少留一份」的保護。
/// </summary>
public sealed class KeepRules
{
    public const string SampleRate = "sampleRate", Bits = "bits", Rating = "rating", Tags = "tags", ShortPath = "shortPath";

    /// <summary>全部條件，也是預設順序。</summary>
    public static readonly IReadOnlyList<string> AllCriteria = new[] { SampleRate, Bits, Rating, Tags, ShortPath };

    /// <summary>優先保留的資料夾，越前面越優先。含路徑分隔符號的比對該位置，否則比對任一層的資料夾名稱。</summary>
    public List<string> KeepFolders { get; set; } = new();
    /// <summary>優先刪除的資料夾，越前面越先刪。</summary>
    public List<string> DropFolders { get; set; } = new();
    /// <summary>啟用的其他條件，依優先順序；沒列出的不比較。</summary>
    public List<string> Criteria { get; set; } = new(AllCriteria);
    /// <summary>條件都相同時隨機留一份；否則固定依路徑排序留同一份。</summary>
    public bool RandomTie { get; set; }
    /// <summary>聲學近似的結果也套用資料夾規則（音質可能不同，預設不套用）。</summary>
    public bool FoldersForAcoustic { get; set; }

    /// <summary>要保留的項目索引；沒有項目時為 -1。</summary>
    public int PickKeepIndex(IReadOnlyList<DuplicateEntry> entries, bool exact, Random? rng = null)
    {
        if (entries.Count == 0) return -1;
        bool folders = exact || FoldersForAcoustic;
        var ranks = entries.Select(e => folders ? FolderRank(e.Path) : 0).ToList();

        var best = new List<int> { 0 };
        for (int i = 1; i < entries.Count; i++)
        {
            int cmp = ranks[i].CompareTo(ranks[best[0]]);
            if (cmp == 0) cmp = CompareCriteria(entries[i], entries[best[0]]);
            if (cmp > 0) best.Clear();
            if (cmp >= 0) best.Add(i);
        }
        return RandomTie
            ? best[(rng ?? Random.Shared).Next(best.Count)]
            : best.OrderBy(i => entries[i].Path, StringComparer.OrdinalIgnoreCase).First();
    }

    /// <summary>正數＝優先保留、負數＝優先刪除、0＝沒有規則；同時符合兩邊時以保留為準。</summary>
    public int FolderRank(string path)
    {
        int k = KeepFolders.FindIndex(r => Matches(r, path));
        if (k >= 0) return KeepFolders.Count - k;
        int d = DropFolders.FindIndex(r => Matches(r, path));
        return d >= 0 ? d - DropFolders.Count : 0;
    }

    public static bool Matches(string rule, string path)
    {
        if (string.IsNullOrWhiteSpace(rule)) return false;
        string dir = (Path.GetDirectoryName(path) ?? "").Replace('/', '\\');
        if (rule.IndexOfAny(new[] { '\\', '/' }) >= 0)
            return (dir.TrimEnd('\\') + "\\").StartsWith(
                rule.Replace('/', '\\').TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        return dir.Split('\\').Contains(rule, StringComparer.OrdinalIgnoreCase);
    }

    private int CompareCriteria(DuplicateEntry a, DuplicateEntry b)
    {
        foreach (var key in Criteria)
        {
            int cmp = key switch
            {
                SampleRate => a.SampleRate.CompareTo(b.SampleRate),
                Bits => a.Bits.CompareTo(b.Bits),
                Rating => a.Rating.CompareTo(b.Rating),
                Tags => a.TagCount.CompareTo(b.TagCount),
                ShortPath => b.Path.Length.CompareTo(a.Path.Length),
                _ => 0,
            };
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    /// <summary>整理使用者輸入：去頭尾空白與結尾分隔符號；不是有效的資料夾名稱或完整路徑時回傳 null。</summary>
    public static string? Normalize(string? input)
    {
        string s = (input ?? "").Trim().Trim('"').Replace('/', '\\');
        string t = s.TrimEnd('\\');
        if (t.Length == 0) return null;
        if (!t.Contains('\\') && !s.EndsWith('\\'))
            return t.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? null : t;
        if (!Path.IsPathFullyQualified(s)) return null;
        return t.EndsWith(':') ? t + "\\" : t;
    }
}
