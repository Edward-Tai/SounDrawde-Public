using System;
using System.Collections.Generic;
using System.Linq;

namespace SoundVault.App.Models;

/// <summary>單一列表欄位的持久化狀態（順序由清單順序決定）。</summary>
public sealed class ListColumnState
{
    public string Id { get; set; } = "";
    public bool Visible { get; set; } = true;
    public double Width { get; set; } = 120;
    public bool Pinned { get; set; }
}

/// <summary>列表欄位的靜態規格定義。</summary>
public sealed record ListColumnMeta(
    string Id,
    string Title,
    double DefaultWidth,
    double MinWidth,
    bool DefaultVisible,
    bool DefaultPinned,
    bool Sortable,
    bool AlignRight);

/// <summary>清單模式所有可用欄位目錄與版面組態輔助（純邏輯、不依賴 WPF）。</summary>
public static class ListColumns
{
    public const double MinAnyColumnWidth = 24;

    public static readonly IReadOnlyList<ListColumnMeta> Catalog = new List<ListColumnMeta>
    {
        new("name",        "文件名", 240, 100, true,  true,  true,  false),
        new("wave",        "波形",   220, 100, true,  false, false, false),
        new("duration",    "时长",    68,  52, true,  false, true,  true),
        new("channels",    "声道",    54,  44, true,  false, true,  true),
        new("bits",        "位深",    72,  52, true,  false, true,  true),
        new("samplerate",  "采样率",  82,  64, true,  false, true,  true),
        new("format",      "格式",    58,  48, true,  false, true,  false),
        new("ucs",         "UCS",    130,  72, true,  false, true,  false),
        new("description", "描述",   220, 100, true,  false, true,  false),
        new("rating",      "评分",    90,  84, true,  false, true,  false),
        new("folder",      "文件夹", 180,  90, false, false, true,  false),
        new("tags",        "标签",   140,  80, false, false, false, false),
        new("size",        "大小",    78,  58, false, false, true,  true),
    };

    private static readonly Dictionary<string, ListColumnMeta> ById =
        Catalog.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);

    public static ListColumnMeta? MetaOf(string? id) =>
        !string.IsNullOrEmpty(id) && ById.TryGetValue(id, out var m) ? m : null;

    /// <summary>回傳預設的欄位組態清單。</summary>
    public static List<ListColumnState> DefaultStates() =>
        Catalog.Select(m => new ListColumnState
        {
            Id = m.Id,
            Visible = m.DefaultVisible,
            Width = m.DefaultWidth,
            Pinned = m.DefaultPinned
        }).ToList();

    /// <summary>正規化已存組態：過濾無效 ID、去重、補齊新增欄位、夾緊寬度、確保釘選欄居前且至少保留 1 欄可見。</summary>
    public static List<ListColumnState> Normalize(IEnumerable<ListColumnState>? saved)
    {
        var list = new List<ListColumnState>(Catalog.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (saved is not null)
        {
            foreach (var raw in saved)
            {
                if (raw is null) continue;
                var meta = MetaOf(raw.Id);
                if (meta is null || !seen.Add(meta.Id)) continue;

                double w = double.IsFinite(raw.Width) && raw.Width > 0 ? raw.Width : meta.DefaultWidth;
                w = Math.Max(MinAnyColumnWidth, Math.Round(w));

                bool visible = raw.Visible;
                list.Add(new ListColumnState
                {
                    Id = meta.Id,
                    Visible = visible,
                    Width = w,
                    Pinned = visible && raw.Pinned
                });
            }
        }

        // 補齊新增欄位（依目錄預設）
        foreach (var meta in Catalog)
        {
            if (!seen.Add(meta.Id)) continue;
            list.Add(new ListColumnState
            {
                Id = meta.Id,
                Visible = meta.DefaultVisible,
                Width = meta.DefaultWidth,
                Pinned = meta.DefaultVisible && meta.DefaultPinned
            });
        }

        // 保底至少顯示 1 欄
        if (!list.Any(c => c.Visible))
        {
            var fallback = list.FirstOrDefault(c => string.Equals(c.Id, "name", StringComparison.OrdinalIgnoreCase)) ?? list[0];
            fallback.Visible = true;
        }

        ReorderPinnedFirst(list);
        return list;
    }

    /// <summary>切換欄位釘選狀態，並將所有已釘選欄位保持在最前方（各自分區保留原相對順序）。</summary>
    public static bool TogglePinned(List<ListColumnState> cols, string id)
    {
        var item = cols.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        if (item is null || !item.Visible) return false;

        item.Pinned = !item.Pinned;
        ReorderPinnedFirst(cols);
        return true;
    }

    /// <summary>切換欄位顯示／隱藏；最後 1 欄可見欄不允許隱藏。</summary>
    public static bool ToggleVisible(List<ListColumnState> cols, string id)
    {
        var item = cols.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        if (item is null) return false;

        if (item.Visible)
        {
            if (cols.Count(c => c.Visible) <= 1) return false;
            item.Visible = false;
            item.Pinned = false;
        }
        else
        {
            item.Visible = true;
        }

        ReorderPinnedFirst(cols);
        return true;
    }

    /// <summary>於同分區內（同為釘選或同為未釘選）移動欄位至目標欄前或後。</summary>
    public static bool MoveColumn(List<ListColumnState> cols, string sourceId, string targetId, bool insertAfter)
    {
        if (string.Equals(sourceId, targetId, StringComparison.OrdinalIgnoreCase)) return false;

        int srcIdx = cols.FindIndex(c => string.Equals(c.Id, sourceId, StringComparison.OrdinalIgnoreCase));
        int dstIdx = cols.FindIndex(c => string.Equals(c.Id, targetId, StringComparison.OrdinalIgnoreCase));
        if (srcIdx < 0 || dstIdx < 0) return false;

        var src = cols[srcIdx];
        var dst = cols[dstIdx];
        if (!src.Visible || !dst.Visible || src.Pinned != dst.Pinned) return false;

        cols.RemoveAt(srcIdx);
        int newDstIdx = cols.FindIndex(c => string.Equals(c.Id, targetId, StringComparison.OrdinalIgnoreCase));
        int insertIdx = insertAfter ? newDstIdx + 1 : newDstIdx;
        cols.Insert(insertIdx, src);
        return true;
    }

    private static void ReorderPinnedFirst(List<ListColumnState> cols)
    {
        var ordered = cols.Where(c => c.Visible && c.Pinned)
            .Concat(cols.Where(c => !c.Visible || !c.Pinned))
            .ToList();
        cols.Clear();
        cols.AddRange(ordered);
    }
}
