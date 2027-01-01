using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>檢視位置與畫面之間的橋接：目前在哪裡、能不能前往、離線時怎麼顯示。規則本身在 <see cref="ViewLocation"/>。</summary>
public partial class MainWindow
{
    /// <summary>分頁指向離線音效庫時記住的原位置；只在 _viewKind 為 None 時有意義。</summary>
    private ViewLocation? _offlineLocation;

    /// <summary>目前顯示的 AI 結果是哪一次查詢；只在 _viewKind 為 Similar 時有意義。</summary>
    private ViewLocation? _currentAiLocation;

    /// <summary>現在畫面上的檢視位置。</summary>
    private ViewLocation CurrentLocation()
    {
        string search = IsSearchActive ? _activeSearchQuery : "";
        string root = _viewLibRoot == "*" ? "" : _viewLibRoot;
        return _viewKind switch
        {
            ViewKind.None when _offlineLocation is not null => _offlineLocation,
            ViewKind.Library => ViewLocation.InLibrary(root, search),
            // 從收藏等跨庫檢視打開的資料夾沒有記音效庫，要從路徑反推
            ViewKind.Folder when _currentFolder is not null => ViewLocation.InFolder(
                root.Length > 0 ? root : LibraryRootOfPath(_currentFolder.Path), _currentFolder.Path, search),
            ViewKind.Groups => ViewLocation.CollectionsOverview(),
            ViewKind.Collection when _currentCollection is not null => ViewLocation.InCollection(
                _currentCollection.Id, _collectionDir, ParentCollectionIds(_currentCollection), search),
            ViewKind.Favorites => ViewLocation.InFavorites(_currentFavFolder?.Id, search),
            ViewKind.Ucs => ViewLocation.InUcs(_ucsCat, _ucsSubSet ? _ucsSub : null, search),
            ViewKind.Similar => _currentAiLocation ?? ViewLocation.AiSimilarResult(_similarAnchor),
            _ => ViewLocation.All(search)
        };
    }

    /// <summary>把目前的檢視位置寫進分頁；AI 結果另外附上清單，重開後才能顯示同一份結果。</summary>
    private void WriteCurrentLocation(ViewTab tab)
    {
        CurrentLocation().WriteTo(tab);
        if (_viewKind == ViewKind.Similar)
            tab.SimilarPaths = string.Join("|", _similarOrder.Take(300));
    }

    private List<string> ParentCollectionIds(Collection col)
    {
        var ids = new List<string>();
        // 以已收集的 Id 防止資料損壞造成的循環
        for (var id = col.ParentId; !string.IsNullOrEmpty(id) && !ids.Contains(id); id = FindCollection(id)?.ParentId ?? "")
            ids.Add(id);
        return ids;
    }

    /// <summary>某個檢視位置現在能不能前往。</summary>
    private PlaceState StateOf(ViewLocation loc)
    {
        static PlaceState When(bool ok) => ok ? PlaceState.Available : PlaceState.Missing;

        switch (loc.Place)
        {
            case ViewPlace.Library:
                if (_libs.ContainsKey(loc.LibRoot)) return PlaceState.Available;
                return IsOfflineLibraryPath(loc.LibRoot) ? PlaceState.Offline : PlaceState.Missing;

            case ViewPlace.Folder:
                if (LibraryRootOfPath(loc.FolderPath).Length > 0) return When(ExactFolderNode(loc.FolderPath) is not null);
                return IsOfflineLibraryPath(loc.FolderPath) ? PlaceState.Offline : PlaceState.Missing;

            case ViewPlace.Collection:
                if (FindCollection(loc.CollectionId) is not { } col) return PlaceState.Missing;
                return When(loc.FolderPath.Length == 0 || CollectionHasDir(col, loc.FolderPath));

            case ViewPlace.Favorites:
                return When(loc.FavFolderId.Length == 0 || FindFavFolder(loc.FavFolderId) is not null);

            default:
                return PlaceState.Available;
        }
    }

    /// <summary>路徑屬於已登記、但這次沒有載入的音效庫（啟動時找不到目錄就不會載入）。</summary>
    private bool IsOfflineLibraryPath(string path)
    {
        string owner = ExportNames.OwnerRoot(path, _store.Libraries);
        return owner.Length > 0 && !_libs.ContainsKey(owner);
    }

    /// <summary>找出路徑完全相符的資料夾節點；ResolveFolderNodeForPath 找不到時會停在上層，這裡不接受。</summary>
    private FolderItem? ExactFolderNode(string path)
    {
        var node = ResolveFolderNodeForPath(path, isFile: false);
        if (node is not null && string.Equals(node.Path.TrimEnd('\\', '/'), path.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            return node;
        return TryFindFolder(path);
    }

    /// <summary>類別裡是否還有這個子資料夾：在掛載的資料夾底下，或直接收了裡面的音檔。</summary>
    private bool CollectionHasDir(Collection col, string dir)
    {
        bool mounted = CollectGroupTree(col).Folders.Any(f => GroupFolderResolver.IsUnderOrSame(dir, f));
        if (mounted && Directory.Exists(dir)) return true;
        return (mounted || GroupDirIndexOf(col).DirectFiles(dir).Count > 0) && CountGroupDir(col, dir) > 0;
    }

    /// <summary>音效庫離線：保留分頁原本的位置，只顯示說明，不改去別的地方。</summary>
    private void ShowOfflineLocation(ViewLocation loc, string title)
    {
        ShowBlankView(title, "音效库目前无法使用",
            "请确认硬盘已连接，再重新启动程序。这个分页会保留原来的位置。");
        _offlineLocation = loc;
        SyncActiveTabTitle();       // 從側欄切回來時，分頁標題還是上一個檢視的
    }
}
