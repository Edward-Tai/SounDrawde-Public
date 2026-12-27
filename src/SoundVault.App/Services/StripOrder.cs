using System;
using System.Collections.Generic;

namespace SoundVault.App.Services;

/// <summary>
/// 左側欄頁籤列與右下角播放列膠囊的排序純邏輯（與 UI／WPF 無關，供主視窗與跨機同步共用）。
/// </summary>
public static class StripOrder
{
    public static readonly string[] DefaultSideTabs = { "nav", "groups", "ucs", "fav" };
    public static readonly string[] DefaultPlayerPills = { "spot", "trim", "similar", "ai", "device" };

    /// <summary>
    /// 依預設清單規範化已儲存順序：去除未知／重複鍵（不區分大小寫，統一回傳正規小寫鍵），缺項依預設順序補在後方。
    /// </summary>
    public static List<string> Normalize(IEnumerable<string>? saved, IReadOnlyList<string> defaults)
    {
        var canonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in defaults) canonical[k] = k;

        var result = new List<string>(defaults.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (saved is not null)
        {
            foreach (var raw in saved)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string trimmed = raw.Trim();
                if (canonical.TryGetValue(trimmed, out var key) && seen.Add(key))
                    result.Add(key);
            }
        }

        foreach (var key in defaults)
        {
            if (seen.Add(key))
                result.Add(key);
        }

        return result;
    }

    /// <summary>
    /// 將 sourceKey 移動到 targetKey 之前或之後；即使清單中有暫時隱藏的項目（如未啟用的 AI 膠囊），其相對順序仍完整保留。
    /// </summary>
    public static List<string> Move(
        IEnumerable<string>? current,
        IReadOnlyList<string> defaults,
        string sourceKey,
        string targetKey,
        bool insertAfter)
    {
        var list = Normalize(current, defaults);
        if (string.IsNullOrWhiteSpace(sourceKey) || string.IsNullOrWhiteSpace(targetKey))
            return list;

        int from = list.FindIndex(k => string.Equals(k, sourceKey, StringComparison.OrdinalIgnoreCase));
        int targetBefore = list.FindIndex(k => string.Equals(k, targetKey, StringComparison.OrdinalIgnoreCase));
        if (from < 0 || targetBefore < 0 || from == targetBefore)
            return list;

        string item = list[from];
        list.RemoveAt(from);

        int targetIdx = list.FindIndex(k => string.Equals(k, targetKey, StringComparison.OrdinalIgnoreCase));
        if (targetIdx < 0)
        {
            list.Add(item);
            return list;
        }

        int insertAt = insertAfter ? targetIdx + 1 : targetIdx;
        if (insertAt < 0) insertAt = 0;
        if (insertAt > list.Count) insertAt = list.Count;
        list.Insert(insertAt, item);
        return list;
    }

    public static bool SequenceEquals(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }
}
