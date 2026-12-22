using System;
using System.Collections.Generic;
using System.Linq;
using SoundVault.App.Models;

namespace SoundVault.App.Services;

/// <summary>側欄拖曳放置位置（對應 UI DropHint：0=無、1=上線、2=移入、3=下線）。</summary>
public enum DropPosition
{
    None = 0,
    Before = 1,
    Into = 2,
    After = 3
}

/// <summary>
/// 群組區與收藏區拖曳重排、跨層移動與同層兄弟上下移的純邏輯服務。
/// </summary>
public static class SidebarReorder
{
    /// <summary>判斷 candidateId 是否等於 ancestorId 或為其子孫（含防成環 visited）。</summary>
    public static bool IsDescendantOrSelf(IReadOnlyList<Collection> cols, string candidateId, string ancestorId)
    {
        if (string.IsNullOrEmpty(candidateId) || string.IsNullOrEmpty(ancestorId)) return false;
        if (string.Equals(candidateId, ancestorId, StringComparison.OrdinalIgnoreCase)) return true;

        var byId = new Dictionary<string, Collection>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in cols)
        {
            if (!string.IsNullOrEmpty(c.Id))
                byId[c.Id] = c;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var curId = candidateId;
        while (!string.IsNullOrEmpty(curId) && seen.Add(curId))
        {
            if (!byId.TryGetValue(curId, out var cur)) break;
            if (string.Equals(cur.ParentId, ancestorId, StringComparison.OrdinalIgnoreCase)) return true;
            curId = cur.ParentId ?? "";
        }
        return false;
    }

    public static bool CanDropCollection(
        IReadOnlyList<Collection> cols,
        string sourceId,
        string? targetId,
        DropPosition position,
        bool targetIsMountedFolder)
    {
        if (string.IsNullOrEmpty(sourceId)) return false;
        var source = cols.FirstOrDefault(c => string.Equals(c.Id, sourceId, StringComparison.OrdinalIgnoreCase));
        if (source is null) return false;

        // 拖到清單底部空白處：移至頂層最末尾
        if (string.IsNullOrEmpty(targetId))
            return true;

        if (position == DropPosition.None) return false;

        var target = cols.FirstOrDefault(c => string.Equals(c.Id, targetId, StringComparison.OrdinalIgnoreCase));
        if (target is null) return false;

        if (string.Equals(source.Id, target.Id, StringComparison.OrdinalIgnoreCase)) return false;
        if (IsDescendantOrSelf(cols, target.Id, source.Id)) return false;

        // 單一掛載資料夾節點不接受放入其他群組／資料夾
        if (position == DropPosition.Into && targetIsMountedFolder) return false;

        return true;
    }

    public static bool MoveCollectionDrop(
        List<Collection> cols,
        string sourceId,
        string? targetId,
        DropPosition position,
        bool targetIsMountedFolder)
    {
        if (!CanDropCollection(cols, sourceId, targetId, position, targetIsMountedFolder))
            return false;

        var source = cols.FirstOrDefault(c => string.Equals(c.Id, sourceId, StringComparison.OrdinalIgnoreCase));
        if (source is null) return false;

        // 拖到清單空白處 → 頂層最末尾
        if (string.IsNullOrEmpty(targetId))
        {
            source.ParentId = "";
            cols.Remove(source);
            cols.Add(source);
            return true;
        }

        var target = cols.FirstOrDefault(c => string.Equals(c.Id, targetId, StringComparison.OrdinalIgnoreCase));
        if (target is null) return false;

        if (position == DropPosition.Into)
        {
            source.ParentId = target.Id;
            cols.Remove(source);

            int insertIdx = cols.IndexOf(target) + 1;
            for (int i = 0; i < cols.Count; i++)
            {
                if (string.Equals(cols[i].ParentId, target.Id, StringComparison.OrdinalIgnoreCase))
                    insertIdx = i + 1;
            }
            if (insertIdx < 0) insertIdx = cols.Count;
            if (insertIdx > cols.Count) insertIdx = cols.Count;
            cols.Insert(insertIdx, source);
            return true;
        }

        // Before / After：與目標同層
        source.ParentId = target.ParentId ?? "";
        cols.Remove(source);
        int targetIdx = cols.IndexOf(target);
        if (targetIdx < 0)
        {
            cols.Add(source);
            return true;
        }
        int at = position == DropPosition.After ? targetIdx + 1 : targetIdx;
        cols.Insert(at, source);
        return true;
    }

    /// <summary>僅在同一父群組（兄弟節點）之間上移 / 下移。</summary>
    public static bool MoveCollectionAmongSiblings(List<Collection> cols, string colId, int delta)
    {
        if (delta == 0) return false;
        int curIdx = cols.FindIndex(c => string.Equals(c.Id, colId, StringComparison.OrdinalIgnoreCase));
        if (curIdx < 0) return false;

        string parentId = cols[curIdx].ParentId ?? "";
        var siblingIndices = new List<int>();
        for (int i = 0; i < cols.Count; i++)
        {
            if (string.Equals(cols[i].ParentId ?? "", parentId, StringComparison.OrdinalIgnoreCase))
                siblingIndices.Add(i);
        }

        int pos = siblingIndices.IndexOf(curIdx);
        int swapPos = pos + (delta > 0 ? 1 : -1);
        if (pos < 0 || swapPos < 0 || swapPos >= siblingIndices.Count) return false;

        int otherIdx = siblingIndices[swapPos];
        (cols[curIdx], cols[otherIdx]) = (cols[otherIdx], cols[curIdx]);
        return true;
    }

    /// <summary>在自建收藏夾清單中調整順序。</summary>
    public static bool MoveFavFolder(List<FavFolder> favFolders, string sourceId, string targetId, bool insertAfter)
    {
        if (string.IsNullOrEmpty(sourceId) || string.IsNullOrEmpty(targetId)) return false;
        if (string.Equals(sourceId, targetId, StringComparison.OrdinalIgnoreCase)) return false;

        var source = favFolders.FirstOrDefault(f => string.Equals(f.Id, sourceId, StringComparison.OrdinalIgnoreCase));
        var target = favFolders.FirstOrDefault(f => string.Equals(f.Id, targetId, StringComparison.OrdinalIgnoreCase));
        if (source is null || target is null) return false;

        favFolders.Remove(source);
        int targetIdx = favFolders.IndexOf(target);
        if (targetIdx < 0)
        {
            favFolders.Add(source);
            return true;
        }
        int at = insertAfter ? targetIdx + 1 : targetIdx;
        favFolders.Insert(at, source);
        return true;
    }

    /// <summary>
    /// 移動已收藏的磁碟資料夾或音檔：支援同層重排、跨收藏夾搬移、拖回頂層（targetOwnerId=""）。
    /// </summary>
    public static bool MoveFavItem(
        Store store,
        bool isFolder,
        string path,
        string sourceOwnerId,
        string targetOwnerId,
        string? targetItemPath,
        bool insertAfter)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        List<string>? GetList(string ownerId)
        {
            if (string.IsNullOrEmpty(ownerId))
                return isFolder ? store.FavRootFolders : store.FavRootPaths;
            var owner = store.FavFolders.FirstOrDefault(f => string.Equals(f.Id, ownerId, StringComparison.OrdinalIgnoreCase));
            if (owner is null) return null;
            return isFolder ? owner.Folders : owner.Paths;
        }

        var srcList = GetList(sourceOwnerId);
        var dstList = GetList(targetOwnerId);
        if (srcList is null || dstList is null) return false;

        int srcIdx = srcList.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        if (srcIdx < 0) return false;

        string actualItem = srcList[srcIdx];
        bool sameList = ReferenceEquals(srcList, dstList);

        if (sameList && !string.IsNullOrEmpty(targetItemPath)
            && string.Equals(actualItem, targetItemPath, StringComparison.OrdinalIgnoreCase))
            return false;

        srcList.RemoveAt(srcIdx);
        // 若目標清單已存在相同路徑（忽略大小寫），先移除避免重複
        dstList.RemoveAll(p => string.Equals(p, actualItem, StringComparison.OrdinalIgnoreCase));

        if (string.IsNullOrEmpty(targetItemPath))
        {
            dstList.Add(actualItem);
            return true;
        }

        int targetIdx = dstList.FindIndex(p => string.Equals(p, targetItemPath, StringComparison.OrdinalIgnoreCase));
        if (targetIdx < 0)
        {
            dstList.Add(actualItem);
            return true;
        }

        int at = insertAfter ? targetIdx + 1 : targetIdx;
        dstList.Insert(at, actualItem);
        return true;
    }

    public static string FavFolderAddedKey(string folderId) => "folder:" + folderId;

    /// <summary>
    /// 依收藏區排序模式穩定排序單一區塊清單：
    /// custom = 保留原序；name = 自然排序；added = 加入時間（無時間戳的舊資料依原陣列先後回退）。
    /// </summary>
    public static List<T> OrderFavItems<T>(
        IReadOnlyList<T> items,
        string? sortMode,
        bool desc,
        Func<T, string> nameOf,
        Func<T, string> addedKeyOf,
        IReadOnlyDictionary<string, long>? addedAtMap)
    {
        if (items.Count <= 1) return items.ToList();

        var mode = (sortMode ?? "custom").Trim().ToLowerInvariant();
        if (mode != "name" && mode != "added")
            return items.ToList();

        var indexed = new List<(T Item, int Index)>(items.Count);
        for (int i = 0; i < items.Count; i++)
            indexed.Add((items[i], i));

        if (mode == "name")
        {
            var cmp = NaturalComparer.Instance;
            indexed.Sort((a, b) =>
            {
                int r = cmp.Compare(nameOf(a.Item) ?? "", nameOf(b.Item) ?? "");
                if (r != 0) return desc ? -r : r;
                return a.Index.CompareTo(b.Index);
            });
            return indexed.Select(x => x.Item).ToList();
        }

        // added：無時間戳（舊資料）視為較早（hasTs=0），組內依原陣列順序（越前面越早加入）
        indexed.Sort((a, b) =>
        {
            long ta = LookupTicks(addedAtMap, addedKeyOf(a.Item));
            long tb = LookupTicks(addedAtMap, addedKeyOf(b.Item));
            int ha = ta > 0 ? 1 : 0;
            int hb = tb > 0 ? 1 : 0;
            int r = ha != hb ? ha.CompareTo(hb) : ta.CompareTo(tb);
            if (r == 0) r = a.Index.CompareTo(b.Index);
            return desc ? -r : r;
        });
        return indexed.Select(x => x.Item).ToList();
    }

    private static long LookupTicks(IReadOnlyDictionary<string, long>? map, string? key)
    {
        if (map is null || string.IsNullOrWhiteSpace(key)) return 0;
        return map.TryGetValue(key, out var ticks) && ticks > 0 ? ticks : 0;
    }

    /// <summary>將目前名稱／加入時間排序結果固化寫回各收藏陣列並切回 custom 模式，方便無縫手動拖曳。</summary>
    public static void MaterializeFavSortOrder(Store store, Func<string, string> folderDisplayName)
    {
        string mode = store.FavSortMode;
        bool desc = store.FavSortDesc;
        var map = store.FavAddedAt;

        store.FavFolders = OrderFavItems(store.FavFolders, mode, desc, f => f.Name, f => FavFolderAddedKey(f.Id), map);
        foreach (var f in store.FavFolders)
        {
            f.Folders = OrderFavItems(f.Folders, mode, desc, folderDisplayName, p => p, map);
            f.Paths = OrderFavItems(f.Paths, mode, desc, p => System.IO.Path.GetFileNameWithoutExtension(p), p => p, map);
        }
        store.FavRootFolders = OrderFavItems(store.FavRootFolders, mode, desc, folderDisplayName, p => p, map);
        store.FavRootPaths = OrderFavItems(store.FavRootPaths, mode, desc, p => System.IO.Path.GetFileNameWithoutExtension(p), p => p, map);

        store.FavSortMode = "custom";
        store.FavSortDesc = false;
    }
}
