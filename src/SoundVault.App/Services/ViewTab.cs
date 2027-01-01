using System;
using System.Collections.Generic;

namespace SoundVault.App.Services;

/// <summary>
/// 一个「浏览器式页签」记住的视图现场（v1.0.4）。
///
/// 每个页签保存的是**地址**，不是数据：视图类型 + 库/文件夹/群组/查询词 + 排序。
/// 切回这个页签时按地址重新加载，再把滚动位置和选中项还原（那两项只在本次运行内保留）。
/// </summary>
public sealed class ViewTab
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    /// <summary>页签上显示的文字。</summary>
    public string Title { get; set; } = "目录";

    /// <summary>視圖類型：all / search / library / folder / groups / collection / favorites / ucs / similar。
    /// 位置欄位一律由 <see cref="ViewLocation"/> 讀寫，不要自行拼湊。</summary>
    public string Kind { get; set; } = "all";

    public string LibRoot { get; set; } = "";
    public string FolderPath { get; set; } = "";
    public string CollectionId { get; set; } = "";

    /// <summary>類別裡目前進到的子資料夾；空 = 類別本身。</summary>
    public string CollectionDir { get; set; } = "";

    /// <summary>上層類別的 Id（用 | 分隔，由近到遠），類別被刪掉時用來退到上層。</summary>
    public string CollectionParents { get; set; } = "";

    /// <summary>單一收藏夾的 Id；空 = 整個收藏。</summary>
    public string FavFolderId { get; set; } = "";

    public string Query { get; set; } = "";

    /// <summary>搜尋關鍵字（獨立於 Query，支援在資料夾／庫／群組／收藏／UCS 內保留搜尋條件）。</summary>
    public string SearchQuery { get; set; } = "";

    /// <summary>相似页签：以哪个文件为准（完整路径）。</summary>
    public string SimilarTo { get; set; } = "";

    /// <summary>相似页签的结果顺序（用 | 分隔的路径，最多 300 条）。</summary>
    public string SimilarPaths { get; set; } = "";

    /// <summary>AI 白話搜尋的文字；空 = 這是找相似的結果。</summary>
    public string AiQuery { get; set; } = "";

    /// <summary>找相似的參考範圍（秒）；null = 整個檔案。</summary>
    public double? AiStartSec { get; set; }
    public double? AiEndSec { get; set; }

    /// <summary>查詢當下的 AI 設定（配方、是否排除人聲）。</summary>
    public string AiSettings { get; set; } = "";

    public int SortMode { get; set; }
    public bool SortDesc { get; set; }

    public ViewTab Clone() => new()
    {
        Id = Id,
        Title = Title,
        Kind = Kind,
        LibRoot = LibRoot,
        FolderPath = FolderPath,
        CollectionId = CollectionId,
        CollectionDir = CollectionDir,
        CollectionParents = CollectionParents,
        FavFolderId = FavFolderId,
        Query = Query,
        SearchQuery = SearchQuery,
        SimilarTo = SimilarTo,
        SimilarPaths = SimilarPaths,
        AiQuery = AiQuery,
        AiStartSec = AiStartSec,
        AiEndSec = AiEndSec,
        AiSettings = AiSettings,
        SortMode = SortMode,
        SortDesc = SortDesc
    };
}
