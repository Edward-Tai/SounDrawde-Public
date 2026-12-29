namespace SoundVault.App.Services;

/// <summary>
/// 搜尋歷史的規則：最新在前、不分大小寫去重、限制筆數。AI 白話搜尋以 ~ 開頭記錄。
/// 一律回傳新清單而不改動原清單，避免背景存檔序列化到一半時被修改。
/// </summary>
public static class SearchHistory
{
    public const int MaxCount = 20;

    public static List<string> Add(IEnumerable<string>? history, string? query, bool ai = false)
    {
        var q = Normalize(query, ai);
        var list = Clean(history);
        if (q.Length == 0) return list;
        list.RemoveAll(x => Same(x, q));
        list.Insert(0, q);
        if (list.Count > MaxCount) list.RemoveRange(MaxCount, list.Count - MaxCount);
        return list;
    }

    public static List<string> Remove(IEnumerable<string>? history, string? query)
    {
        var list = Clean(history);
        list.RemoveAll(x => Same(x, query ?? ""));
        return list;
    }

    /// <summary>~ 後面有內容才是 AI 白話搜尋（與搜尋框的判定一致）。</summary>
    public static bool IsAi(string query) => query.Length > 1 && query[0] == '~';

    private static string Normalize(string? query, bool ai)
    {
        var q = (query ?? "").Trim();
        if (!ai && !IsAi(q)) return q;
        var text = IsAi(q) ? q[1..].Trim() : q;
        return text.Length == 0 ? "" : "~" + text;
    }

    private static List<string> Clean(IEnumerable<string>? history) =>
        (history ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
