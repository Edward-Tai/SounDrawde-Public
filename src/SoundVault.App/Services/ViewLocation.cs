using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SoundVault.App.Services;

/// <summary>檢視位置的種類。</summary>
public enum ViewPlace { All, Library, Folder, Collections, Collection, Favorites, Ucs, AiText, AiSimilar }

/// <summary>某個檢視位置現在能不能前往。</summary>
public enum PlaceState
{
    Available,
    /// <summary>音效庫還在清單裡，只是目前連不到（例如外接硬碟沒接上）。</summary>
    Offline,
    Missing
}

/// <summary>
/// 檢視位置：使用者正在看的地方，加上當下的搜尋字；不含排序、捲動位置與選取的音檔。
///
/// 只能用下面的靜態方法建立，所以不會出現「全部音檔卻還帶著類別」這種不合法的組合。
/// 本類別只管規則，不讀索引、不碰硬碟；能不能前往由呼叫端告知（見 <see cref="Resolve"/>）。
/// </summary>
public sealed class ViewLocation : IEquatable<ViewLocation>
{
    private ViewLocation(ViewPlace place) => Place = place;

    public ViewPlace Place { get; }

    /// <summary>音效庫根目錄（音效庫、資料夾）。</summary>
    public string LibRoot { get; private init; } = "";

    /// <summary>資料夾路徑；類別的子資料夾也放這裡。</summary>
    public string FolderPath { get; private init; } = "";

    public string CollectionId { get; private init; } = "";

    /// <summary>上層類別的 Id，由近到遠；類別被刪掉後才知道要退到哪裡。不影響是否為同一個位置。</summary>
    public IReadOnlyList<string> CollectionParents { get; private init; } = Array.Empty<string>();

    /// <summary>單一收藏夾的 Id；空字串 = 整個收藏。</summary>
    public string FavFolderId { get; private init; } = "";

    /// <summary>UCS 大類；空字串 = UCS 總覽。</summary>
    public string UcsCat { get; private init; } = "";

    /// <summary>UCS 子類；null = 整個大類，空字串 = 未指定子類。</summary>
    public string? UcsSub { get; private init; }

    /// <summary>AI 白話搜尋的文字。</summary>
    public string AiQuery { get; private init; } = "";

    /// <summary>AI 找相似的參考音檔與選取範圍。</summary>
    public string AiAnchor { get; private init; } = "";
    public double? AiStartSec { get; private init; }
    public double? AiEndSec { get; private init; }

    /// <summary>查詢當下的 AI 設定（配方、是否排除人聲）；設定不同就是不同的結果。</summary>
    public string AiSettings { get; private init; } = "";

    public string SearchQuery { get; private init; } = "";

    // ── 建立 ────────────────────────────────────────────────

    public static ViewLocation All(string? search = null) =>
        new(ViewPlace.All) { SearchQuery = Clean(search) };

    public static ViewLocation InLibrary(string? root, string? search = null) =>
        string.IsNullOrWhiteSpace(root)
            ? All(search)
            : new(ViewPlace.Library) { LibRoot = root, SearchQuery = Clean(search) };

    public static ViewLocation InFolder(string? libRoot, string? path, string? search = null) =>
        string.IsNullOrWhiteSpace(path)
            ? InLibrary(libRoot, search)
            : new(ViewPlace.Folder) { LibRoot = libRoot ?? "", FolderPath = path, SearchQuery = Clean(search) };

    /// <summary>類別總覽（沒有搜尋字）。</summary>
    public static ViewLocation CollectionsOverview() => new(ViewPlace.Collections);

    public static ViewLocation InCollection(string? id, string? subDir = null, IEnumerable<string>? parents = null, string? search = null) =>
        string.IsNullOrWhiteSpace(id)
            ? All(search)
            : new(ViewPlace.Collection)
            {
                CollectionId = id,
                FolderPath = subDir ?? "",
                CollectionParents = parents?.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray() ?? Array.Empty<string>(),
                SearchQuery = Clean(search)
            };

    public static ViewLocation InFavorites(string? favFolderId = null, string? search = null) =>
        new(ViewPlace.Favorites) { FavFolderId = favFolderId ?? "", SearchQuery = Clean(search) };

    public static ViewLocation InUcs(string? cat, string? sub = null, string? search = null) =>
        string.IsNullOrEmpty(cat)
            ? new(ViewPlace.Ucs) { SearchQuery = Clean(search) }
            : new(ViewPlace.Ucs) { UcsCat = cat, UcsSub = sub, SearchQuery = Clean(search) };

    public static ViewLocation AiTextResult(string? query, string? settings = null) =>
        new(ViewPlace.AiText) { AiQuery = Clean(query), AiSettings = settings ?? "" };

    public static ViewLocation AiSimilarResult(string? anchorPath, double? startSec = null, double? endSec = null, string? settings = null) =>
        new(ViewPlace.AiSimilar) { AiAnchor = anchorPath ?? "", AiStartSec = startSec, AiEndSec = endSec, AiSettings = settings ?? "" };

    private static string Clean(string? s) => (s ?? "").Trim();

    // ── 分頁存取 ────────────────────────────────────────────

    /// <summary>
    /// 讀出分頁記住的位置。舊版分頁也讀得懂；已經沒有入口的檢視（最近導入、最近播放、標籤）一律回到全部音檔。
    /// </summary>
    public static ViewLocation FromTab(ViewTab t)
    {
        string search = t.SearchQuery ?? "";
        switch (t.Kind)
        {
            case "all": return All(search);
            case "search": return All(string.IsNullOrWhiteSpace(search) ? t.Query : search);
            case "library": return InLibrary(t.LibRoot, search);
            case "folder": return InFolder(t.LibRoot, t.FolderPath, search);
            case "groups": return CollectionsOverview();
            case "collection":
                return InCollection(t.CollectionId, t.CollectionDir,
                    (t.CollectionParents ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries), search);
            case "favorites": return InFavorites(t.FavFolderId, search);
            case "ucs":
                {
                    string q = t.Query ?? "";
                    int bar = q.IndexOf('|');
                    return bar < 0 ? InUcs(q, null, search) : InUcs(q[..bar], q[(bar + 1)..], search);
                }
            case "similar":
                return string.IsNullOrWhiteSpace(t.AiQuery)
                    ? AiSimilarResult(t.SimilarTo, t.AiStartSec, t.AiEndSec, t.AiSettings)
                    : AiTextResult(t.AiQuery, t.AiSettings);
            default: return All();
        }
    }

    /// <summary>
    /// 把位置寫進分頁，並清掉與這個位置無關的欄位。標題、排序與 AI 結果清單不屬於位置，由呼叫端處理。
    /// 沿用舊版的欄位與代號，退回舊版時仍能開啟（只是會回到較上層）。
    /// </summary>
    public void WriteTo(ViewTab t)
    {
        t.Kind = Place switch
        {
            ViewPlace.Library => "library",
            ViewPlace.Folder => "folder",
            ViewPlace.Collections => "groups",
            ViewPlace.Collection => "collection",
            ViewPlace.Favorites => "favorites",
            ViewPlace.Ucs => "ucs",
            ViewPlace.AiText or ViewPlace.AiSimilar => "similar",
            _ => SearchQuery.Length > 0 ? "search" : "all"
        };
        t.LibRoot = LibRoot;
        t.FolderPath = Place == ViewPlace.Folder ? FolderPath : "";
        t.CollectionId = CollectionId;
        t.CollectionDir = Place == ViewPlace.Collection ? FolderPath : "";
        t.CollectionParents = string.Join("|", CollectionParents);
        t.FavFolderId = FavFolderId;
        t.Query = Place switch
        {
            ViewPlace.All => SearchQuery,
            ViewPlace.Ucs => UcsSub is null ? UcsCat : UcsCat + "|" + UcsSub,
            _ => ""
        };
        t.SearchQuery = SearchQuery;
        t.SimilarTo = AiAnchor;
        t.AiQuery = AiQuery;
        t.AiStartSec = AiStartSec;
        t.AiEndSec = AiEndSec;
        t.AiSettings = AiSettings;
        if (Place is not (ViewPlace.AiText or ViewPlace.AiSimilar)) t.SimilarPaths = "";
    }

    // ── 目的地不存在時 ──────────────────────────────────────

    /// <summary>決定實際要前往哪裡：能去就去；離線則保留原位置；已不存在就退到最近一個還在的上層。</summary>
    public (ViewLocation Target, bool Offline) Resolve(Func<ViewLocation, PlaceState> stateOf)
    {
        switch (stateOf(this))
        {
            case PlaceState.Available: return (this, false);
            case PlaceState.Offline: return (this, true);
        }
        foreach (var up in Ancestors())
            if (stateOf(up) == PlaceState.Available) return (up, false);
        return (All(SearchQuery), false);
    }

    /// <summary>由近到遠的上層位置；不含「全部音檔」，那是最後的退路。</summary>
    private IEnumerable<ViewLocation> Ancestors()
    {
        switch (Place)
        {
            case ViewPlace.Folder:
                foreach (var dir in ParentDirs(FolderPath, LibRoot))
                    yield return InFolder(LibRoot, dir, SearchQuery);
                if (LibRoot.Length > 0) yield return InLibrary(LibRoot, SearchQuery);
                break;

            case ViewPlace.Collection:
                if (FolderPath.Length > 0)
                {
                    foreach (var dir in ParentDirs(FolderPath, ""))
                        yield return InCollection(CollectionId, dir, CollectionParents, SearchQuery);
                    yield return InCollection(CollectionId, null, CollectionParents, SearchQuery);
                }
                for (int i = 0; i < CollectionParents.Count; i++)
                    yield return InCollection(CollectionParents[i], null, CollectionParents.Skip(i + 1), SearchQuery);
                yield return CollectionsOverview();
                break;

            case ViewPlace.Favorites:
                yield return InFavorites(null, SearchQuery);
                break;
        }
    }

    /// <summary>逐層往上的資料夾，到 <paramref name="stopAt"/>（不含）或磁碟根目錄為止。</summary>
    private static IEnumerable<string> ParentDirs(string path, string stopAt)
    {
        for (var dir = Path.GetDirectoryName(TrimSlash(path));
             !string.IsNullOrEmpty(dir) && !SamePath(dir, stopAt);
             dir = Path.GetDirectoryName(dir))
            yield return dir;
    }

    // ── 是否同一個位置 ──────────────────────────────────────

    private static string TrimSlash(string p) => p.TrimEnd('\\', '/');

    private static bool SamePath(string a, string b) => Same(TrimSlash(a), TrimSlash(b));

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public bool Equals(ViewLocation? o) =>
        o is not null
        && Place == o.Place
        && (Place != ViewPlace.Library || SamePath(LibRoot, o.LibRoot))   // 資料夾路徑已足以識別，不看所屬音效庫
        && SamePath(FolderPath, o.FolderPath)
        && Same(CollectionId, o.CollectionId)
        && Same(FavFolderId, o.FavFolderId)
        && Same(UcsCat, o.UcsCat)
        && Same(UcsSub, o.UcsSub)
        && Same(AiQuery, o.AiQuery)
        && SamePath(AiAnchor, o.AiAnchor)
        && AiStartSec == o.AiStartSec
        && AiEndSec == o.AiEndSec
        && Same(AiSettings, o.AiSettings)
        && Same(SearchQuery, o.SearchQuery);

    public override bool Equals(object? obj) => Equals(obj as ViewLocation);

    public override int GetHashCode() => HashCode.Combine(
        Place,
        StringComparer.OrdinalIgnoreCase.GetHashCode(TrimSlash(FolderPath)),
        StringComparer.OrdinalIgnoreCase.GetHashCode(CollectionId + FavFolderId + UcsCat + AiQuery),
        StringComparer.OrdinalIgnoreCase.GetHashCode(SearchQuery));
}
