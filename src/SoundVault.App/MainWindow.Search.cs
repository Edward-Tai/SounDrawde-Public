using System.IO;
using System.Windows;
using System.Windows.Threading;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// P3：让搜索接近"秒搜"。
/// 三件事：整库卡片缓存一次、拼音预热、逐字增量过滤 + 输入防抖。
/// </summary>
public partial class MainWindow
{
    /// <summary>整库卡片缓存：换库 / 扫描完成 / 标签或收藏变了才失效。</summary>
    private List<AssetItem>? _searchItems;
    private string _searchItemsRoot = "";
    private int _searchItemsVersion = -1;

    /// <summary>数据版本号：任何会改变"搜得到什么"的操作都 +1。</summary>
    private int _dataVersion;
    private void BumpDataVersion()
    {
        _dataVersion++;
        CancelSharedLoad();
        _searchItems = null;
        _searchHitCacheVer = -1;
        _staleAssetPaths.Clear();
    }

    // ── 整庫共用清單的單筆同步 ───────────────────────────────
    // 「全部音檔」、全庫搜尋、快捷浮窗共用同一份卡片；資料夾等檢視則各自建卡片。
    // 在後者改了標籤／評分／分類／描述時只記下路徑，下次取用共用清單前再從索引補回那幾筆，
    // 不必為了一筆變更重建 42 萬筆。
    private readonly HashSet<string> _staleAssetPaths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>待同步筆數超過此值時，直接整份重建比逐筆補更划算。</summary>
    private const int StaleAssetRebuildLimit = 5000;

    /// <summary>某張卡片的可變資料已改；若它本身就在共用清單裡則已是最新，不必記。</summary>
    private void MarkAssetStale(AssetItem item)
    {
        if (_searchItems is not null && item.CacheStamp == _searchItemsVersion + 1) return;
        MarkAssetStale(item.FilePath);
    }

    private void MarkAssetStale(string path)
    {
        // 沒有快取也沒有背景載入：重建時自然讀到最新
        if ((_searchItems is null && _sharedLoad is null) || string.IsNullOrEmpty(path)) return;
        _staleAssetPaths.Add(path);
    }

    /// <summary>把記下的那幾筆從索引與 store 補回共用清單。失敗時整份失效，寧可重建也不顯示舊資料。</summary>
    private void SyncStaleAssets()
    {
        if (_searchItems is null || _staleAssetPaths.Count == 0) return;
        if (_staleAssetPaths.Count > StaleAssetRebuildLimit || _db is null) { BumpDataVersion(); return; }

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var rows = _db.FilesByPaths(_staleAssetPaths).ToDictionary(r => r.Path, StringComparer.OrdinalIgnoreCase);
            var tags = _db.TagsByPath(_staleAssetPaths);

            foreach (var item in _searchItems)
            {
                if (!_staleAssetPaths.Contains(item.FilePath) || !rows.TryGetValue(item.FilePath, out var row)) continue;

                var fresh = CreateAsset(row);
                item.UcsCat = fresh.UcsCat;
                item.UcsSub = fresh.UcsSub;
                item.UcsBadgeText = fresh.UcsBadgeText;
                item.NotifyUcsChanged();
                item.Description = fresh.Description;
                item.MetaDescLoaded = fresh.MetaDescLoaded;
                item.Lufs = fresh.Lufs;
                item.PeakDb = fresh.PeakDb;
                item.EstKey = fresh.EstKey;
                item.StereoWidth = fresh.StereoWidth;
                item.AcousticVer = fresh.AcousticVer;
                item.Rating = fresh.Rating;
                item.IsFavorite = fresh.IsFavorite;
                item.SetTags(tags.TryGetValue(item.FilePath, out var list) ? list : new List<string>());
            }

            Log.Info("搜索", $"共用清單同步 {_staleAssetPaths.Count} 筆 用時={sw.ElapsedMilliseconds}ms");
            _staleAssetPaths.Clear();
            _searchHitCacheVer = -1;
        }
        catch (Exception ex)
        {
            Log.Warn("搜索", "共用清單同步失敗，改為整份重建", ex);
            BumpDataVersion();
        }
    }

    /// <summary>
    /// 把共用清單放進目前檢視。卡片會跨檢視重複使用，
    /// 上一個檢視留下的選取外框要先清掉，否則回來時會看到沒選中卻亮著的卡片。
    /// </summary>
    private void FillAllFromShared(List<AssetItem> items)
    {
        ClearAllViewPending();
        _all.Clear();
        _all.EnsureCapacity(items.Count);
        foreach (var it in items)
        {
            if (it.IsSelected) it.IsSelected = false;
            _all.Add(it);
        }
    }

    /// <summary>不論目前範圍，一律取得跨庫的共用清單。</summary>
    private List<AssetItem> GlobalSearchItems()
    {
        bool prevGlobal = _globalScope;
        _globalScope = true;
        try { return SearchItems(); }
        finally { _globalScope = prevGlobal; }
    }

    // ── 全庫搜尋狀態與左側欄命中資料夾快取 ──────────────────────
    private string _activeSearchQuery = "";
    private ViewTab? _preSearchOrigin;
    private List<AssetItem> _globalSearchHits = new();
    private HashSet<string> _searchHitDirs = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _searchHitPaths = new(StringComparer.OrdinalIgnoreCase);
    private string _searchHitCacheQuery = "";
    private int _searchHitCacheVer = -1;
    private bool IsSearchActive => _searchMode && !string.IsNullOrWhiteSpace(_activeSearchQuery);

    /// <summary>確保指定關鍵字的全庫字面命中集合與左側欄目錄標記表為最新。</summary>
    private void EnsureGlobalSearchHits(string query, IReadOnlyList<AssetItem>? precomputed = null)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0)
        {
            _globalSearchHits = new List<AssetItem>();
            _searchHitDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _searchHitPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _searchHitCacheQuery = "";
            _searchHitCacheVer = -1;
            SyncSidebarSearchHits();
            return;
        }

        if (precomputed is not null)
        {
            _globalSearchHits = precomputed as List<AssetItem> ?? precomputed.ToList();
            _searchHitPaths = new HashSet<string>(_globalSearchHits.Select(a => a.FilePath), StringComparer.OrdinalIgnoreCase);
            _searchHitDirs = SearchHitFolders.CollectHitDirectories(_searchHitPaths);
            _searchHitCacheQuery = q;
            _searchHitCacheVer = _dataVersion;
            SyncSidebarSearchHits();
            return;
        }

        SyncStaleAssets();
        if (string.Equals(_searchHitCacheQuery, q, StringComparison.OrdinalIgnoreCase) && _searchHitCacheVer == _dataVersion)
        {
            SyncSidebarSearchHits();
            return;
        }

        if (ShouldLoadAllInBackground())
        {
            // 同一關鍵字的重新整理先沿用舊命中；換了關鍵字則先清空，避免標到上一次的結果
            if (!string.Equals(_searchHitCacheQuery, q, StringComparison.OrdinalIgnoreCase))
                EnsureGlobalSearchHits("");
            WaitForSearchData();
            return;
        }

        var allItems = GlobalSearchItems();
        var parsed = SearchQuery.Parse(q);
        using (Dispatcher.DisableProcessing())      // 等待平行比對期間不處理視窗訊息，避免重入
            _globalSearchHits = parsed.Filter(allItems);
        _searchHitPaths = new HashSet<string>(_globalSearchHits.Select(a => a.FilePath), StringComparer.OrdinalIgnoreCase);
        _searchHitDirs = SearchHitFolders.CollectHitDirectories(_searchHitPaths);
        _searchHitCacheQuery = q;
        _searchHitCacheVer = _dataVersion;
        SyncSidebarSearchHits();
    }

    /// <summary>同步左側欄已載入項目（目錄／群組／收藏）的搜尋命中標記。</summary>
    private void SyncSidebarSearchHits()
    {
        bool hasAny = _searchHitDirs.Count > 0 || _searchHitPaths.Count > 0;

        static void WalkFolder(FolderItem node, IReadOnlySet<string> hitDirs, bool active)
        {
            node.HasSearchHit = active && SearchHitFolders.HasHitDir(hitDirs, node.Path);
            if (!node.ChildrenLoaded || node.Children.Count == 0) return;
            foreach (var child in node.Children)
                WalkFolder(child, hitDirs, active);
        }

        foreach (var lib in _libs.Values)
        {
            if (lib.Root is not null)
                WalkFolder(lib.Root, _searchHitDirs, hasAny);
        }

        if (_collections.Count > 0)
        {
            foreach (var row in _collections)
            {
                row.HasSearchHit = hasAny && (row.IsFolder
                    ? SearchHitFolders.HasHitDir(_searchHitDirs, row.FolderPath)
                    : HasCollectionSearchHit(row.Id));
            }
        }

        if (_favRows.Count > 0)
        {
            foreach (var row in _favRows)
            {
                row.HasSearchHit = hasAny && row.Kind switch
                {
                    FavRowKind.FavGroup => FindFavFolder(row.FolderId) is { } ff && HasFavFolderSearchHit(ff),
                    FavRowKind.DiskFolder => SearchHitFolders.HasHitDir(_searchHitDirs, row.FilePath),
                    FavRowKind.AudioFile => _searchHitPaths.Contains(row.FilePath),
                    _ => false
                };
            }
        }
    }

    private bool HasCollectionSearchHit(string colId)
    {
        if (_searchHitPaths.Count == 0 && _searchHitDirs.Count == 0) return false;
        var col = FindCollection(colId);
        if (col is null) return false;
        var tree = CollectGroupTree(col);
        if (tree.ExcludedPaths.Count == 0)
        {
            if (tree.Paths.Any(p => _searchHitPaths.Contains(p))) return true;
            if (tree.Folders.Any(d => SearchHitFolders.HasHitDir(_searchHitDirs, d))) return true;
            return false;
        }

        var excludedSet = new HashSet<string>(tree.ExcludedPaths, StringComparer.OrdinalIgnoreCase);
        if (tree.Paths.Any(p => !excludedSet.Contains(p) && _searchHitPaths.Contains(p))) return true;
        if (tree.Folders.Count > 0)
        {
            foreach (var hit in _searchHitPaths)
            {
                if (excludedSet.Contains(hit)) continue;
                if (tree.Folders.Any(d => GroupFolderResolver.IsUnderOrSame(hit, d)))
                    return true;
            }
        }
        return false;
    }

    private bool HasFavFolderSearchHit(FavFolder folder)
    {
        if (_searchHitPaths.Count == 0 && _searchHitDirs.Count == 0) return false;
        if (folder.Folders.Any(d => SearchHitFolders.HasHitDir(_searchHitDirs, d))) return true;
        if (folder.Paths.Any(p => _searchHitPaths.Contains(p))) return true;
        return false;
    }

    /// <summary>在當前活動分頁進入全庫文字搜尋，並標記左側欄所有命中資料夾。</summary>
    private void EnterGlobalSearch(string query, bool recordNav)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0) return;

        EnsureActiveTabForContent(ShortLabel(q, 24));
        if (!IsSearchActive)
            _preSearchOrigin = SnapshotView();

        _searchMode = true;
        _activeSearchQuery = q;

        _suppressSearch = true;
        try { if (SearchBox is not null && SearchBox.Text != q) SearchBox.Text = q; }
        finally { _suppressSearch = false; }
        UpdateSearchAffordances();

        _viewKind = ViewKind.All;
        _favoritesOnly = false;
        _currentFolder = null;
        _currentCollection = null;
        _collectionDir = null;

        LoadSearchView();
        EnsureGlobalSearchHits(q, _lastFilterResult);
        UpdateSearchStat();

        if (SaveSearchPill is not null) SaveSearchPill.Visibility = Visibility.Visible;
        ClearSidebarSelection();

        if (recordNav) RecordSearchNav(q);
        SyncActiveTabFromView();
        CaptureActiveTab();
        SaveTabs();
    }

    /// <summary>使用者自行清空搜尋框（刪光／按 Esc／點 ✕）時退出搜尋並還原目前範圍完整內容。</summary>
    private void ExitSearchFromUserClear()
    {
        bool hadSearch = _searchMode || !string.IsNullOrEmpty(_activeSearchQuery) || _searchHitDirs.Count > 0;
        var prevKind = _viewKind;
        var prevFolder = _currentFolder;
        var prevLib = _lib?.RootPath;
        var prevCol = _currentCollection;
        var prevColDir = _collectionDir;
        var prevUcsCat = _ucsCat;
        var prevUcsSub = _ucsSub;
        var prevUcsSubSet = _ucsSubSet;
        var prevFavFolder = _currentFavFolder;
        var origin = _preSearchOrigin;
        _preSearchOrigin = null;

        ClearSearch();
        if (!hadSearch) return;

        InvalidateViewSig();
        if (prevKind == ViewKind.Folder && prevFolder is not null)
            OpenFolder(prevFolder, autoExpand: false);
        else if (prevKind == ViewKind.Library && !string.IsNullOrEmpty(prevLib))
            ShowLibrary(prevLib);
        else if (prevKind == ViewKind.Collection && prevCol is not null)
            LoadCollectionView(prevCol, prevColDir);
        else if (prevKind == ViewKind.Ucs && !string.IsNullOrEmpty(prevUcsCat))
            LoadUcsView(prevUcsCat, prevUcsSubSet ? prevUcsSub : null);
        else if (prevKind == ViewKind.Favorites)
        {
            if (prevFavFolder is not null) ShowFavFolder(prevFavFolder);
            else LoadFavoritesView();
        }
        else if (origin is not null && origin.Kind != "search" && string.IsNullOrEmpty(origin.SearchQuery))
        {
            bool prevSup = _navSuppress;
            _navSuppress = true;
            try { ApplyTab(origin, remember: false); }
            finally { _navSuppress = prevSup; }

            if (origin.Kind == "folder" && _currentFolder is not null)
                RecordFolderNav(false, _viewLibRoot, _currentFolder.Path, _currentFolder.Name);
            else if (origin.Kind == "library" && _lib is not null)
                RecordFolderNav(true, _lib.RootPath, _lib.RootPath, _lib.Name);
            else if (origin.Kind == "collection" && _currentCollection is not null)
                RecordFolderNav(false, "", _collectionDir ?? "", _currentCollection.Name, _currentCollection.Id);
            else
                RecordAllNav();
        }
        else
        {
            LoadAllView();
        }

        SyncActiveTabFromView();
        CaptureActiveTab();
        SaveTabs();
    }

    /// <summary>上一次的过滤结果，用于"多打一个字只在结果里再筛"。</summary>
    private string _lastFilterText = "";
    private List<AssetItem>? _lastFilterResult;
    private int _lastFilterSort = -1;
    private string _lastFilterSortCol = "";
    private bool _lastFilterDesc;
    private bool _lastFilterFav;
    private bool _lastFilterRel;

    private DispatcherTimer? _visiblePeaksTimer;
    private CancellationTokenSource? _visiblePeaksCts;

    private List<AssetItem> SearchItems()
    {
        SyncStaleAssets();
        var root = _globalScope ? "*" : (_lib?.RootPath ?? "");
        if (_searchItems is not null && _searchItemsRoot == root && _searchItemsVersion == _dataVersion)
            return _searchItems;

        if (root == "*")
        {
            AdoptRunningLoad();
            if (SharedItemsReady) return _searchItems!;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var rows = ReadAllRows(includePeaks: false);

        Dictionary<string, List<string>> tags = new(StringComparer.OrdinalIgnoreCase);
        if (_db is not null)
        {
            try { tags = _db.TagsByPath(rows.Select(r => r.Path)); }
            catch (Exception ex) { CrashLog("读取标签失败：" + ex.Message); }
        }

        var items = new List<AssetItem>(rows.Count);
        foreach (var r in rows)
        {
            var item = CreateAsset(r);
            item.CacheStamp = _dataVersion + 1;
            if (tags.TryGetValue(r.Path, out var list)) item.SetTags(list);
            items.Add(item);
        }

        // 不再对 43 万条强制预计算拼音（节省数百 MB 内存）；改由搜索时按需懒缓存

        _searchItems = items;
        _searchItemsRoot = root;
        _searchItemsVersion = _dataVersion;
        _staleAssetPaths.Clear();

        Log.Info("搜索", $"整库轻量缓存已建 {items.Count} 条 用时={sw.ElapsedMilliseconds}ms");
        return items;
    }

    /// <summary>取得当前视口附近的索引范围，避免在大视图里一次拉取数十万条波形。</summary>
    private (int First, int Last) GetVisibleAssetRange(int padBefore = 30, int padAfter = 60)
    {
        if (_view.Count == 0) return (0, -1);

        var panel = FindDescendant<Controls.VirtualizingWrapPanel>(AssetList);
        if (panel is not null && panel.LastRealizedIndex >= panel.FirstRealizedIndex)
        {
            int first = Math.Max(0, panel.FirstRealizedIndex - padBefore);
            int last = Math.Min(_view.Count - 1, panel.LastRealizedIndex + padAfter);
            return (first, last);
        }

        return (0, Math.Min(_view.Count - 1, 119));
    }

    private void ScheduleVisiblePeaksLoad(bool immediate = false)
    {
        if (_db is null || _view.Count == 0) return;

        if (immediate)
        {
            _visiblePeaksTimer?.Stop();
            BeginLoadVisiblePeaks();
            return;
        }

        if (_visiblePeaksTimer is null)
        {
            _visiblePeaksTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            _visiblePeaksTimer.Tick += (_, _) =>
            {
                _visiblePeaksTimer.Stop();
                BeginLoadVisiblePeaks();
            };
        }

        _visiblePeaksTimer.Stop();
        _visiblePeaksTimer.Start();
    }

    private void CancelVisiblePeaksLoad()
    {
        var old = _visiblePeaksCts;
        _visiblePeaksCts = null;
        try { old?.Cancel(); old?.Dispose(); } catch { }
    }

    private void BeginLoadVisiblePeaks()
    {
        if (_db is null || _view.Count == 0) return;

        var (first, last) = GetVisibleAssetRange();
        if (last < first) return;

        var todo = new List<AssetItem>(Math.Min(240, last - first + 1));
        for (int i = first; i <= last && todo.Count < 240; i++)
        {
            var a = _view[i];
            if (!a.PeaksChecked && a.PeaksBytes is null && !a.IsMissing)
                todo.Add(a);
        }
        if (todo.Count == 0) return;

        CancelVisiblePeaksLoad();
        var cts = new CancellationTokenSource();
        _visiblePeaksCts = cts;
        var paths = todo.Select(a => a.FilePath).ToList();

        _ = Task.Run(() =>
        {
            Dictionary<string, byte[]> peaks;
            try { peaks = _db.PeaksFor(paths); }
            catch (Exception ex)
            {
                Log.Warn("波形", "按需补波形失败", ex);
                return;
            }
            if (cts.IsCancellationRequested) return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (cts.IsCancellationRequested) return;
                foreach (var item in todo)
                {
                    item.PeaksChecked = true;
                    if (item.PeaksBytes is null && peaks.TryGetValue(item.FilePath, out var bytes) && bytes is { Length: > 0 })
                        item.PeaksBytes = bytes;
                }

                if (_detailItem is not null && DetailWave?.Values is { Length: 0 } && _detailItem.PeaksBytes is { Length: > 0 } dpb)
                    DetailWave.Values = Audio.WavReader.QuantizedToFloats(dpb);
            }), DispatcherPriority.Background);
        }, cts.Token);
    }

    private void EnsurePeaksLoaded(AssetItem? item)
    {
        if (item is null || item.PeaksBytes is not null || item.PeaksChecked || item.IsMissing || _db is null) return;
        try
        {
            var map = _db.PeaksFor(new[] { item.FilePath });
            item.PeaksChecked = true;
            if (map.TryGetValue(item.FilePath, out var bytes) && bytes is { Length: > 0 })
                item.PeaksBytes = bytes;
        }
        catch (Exception ex)
        {
            Log.Warn("波形", "单笔补波形失败", ex);
        }
    }

    /// <summary>
    /// 波形补好后，只把新峰值贴回"当前显示"的卡片，避免整库重建。
    /// 返回实际更新了多少张卡。
    /// </summary>
    private int RefreshVisiblePeaks(string root)
    {
        if (_db is null || _view.Count == 0) return 0;

        try
        {
            var (first, last) = GetVisibleAssetRange();
            if (last < first) return 0;

            // 只查当前视口范围里、峰值还空着的那些，避免在大视图里一次拉取数十万条 BLOB
            var visibleSlice = new List<AssetItem>(last - first + 1);
            var need = new List<string>();
            for (int i = first; i <= last; i++)
            {
                var a = _view[i];
                if (a.PeaksBytes is null && a.FilePath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    visibleSlice.Add(a);
                    need.Add(a.FilePath);
                }
            }
            if (need.Count == 0) return 0;

            var peaks = _db.PeaksFor(need);
            int n = 0;
            foreach (var item in visibleSlice)
            {
                if (item.PeaksBytes is not null) continue;
                if (!peaks.TryGetValue(item.FilePath, out var bytes)) continue;
                item.PeaksBytes = bytes;
                n++;
            }
            return n;
        }
        catch (Exception ex)
        {
            Log.Warn("波形", "刷新可见卡片失败", ex);
            return 0;
        }
    }
    /// <summary>
    /// 每补完一批波形就调用：把这批文件的峰值立刻贴回当前显示的卡片。
    /// 用户看到的是"卡片逐个亮起来"，而不是等整库补完才一起亮。
    /// </summary>
    /// <summary>path → 卡片，避免每批回调都遍历整库（10 万条时是 2000 万次比较）。</summary>
    private bool _peaksPatchWarned;
    private Dictionary<string, Models.AssetItem> _itemsByPath = new(StringComparer.OrdinalIgnoreCase);

    private void RebuildItemIndex()
    {
        if (_preparedView is { } p && p.Index.Count == _all.Count)
        {
            _itemsByPath = p.Index;
            return;
        }
        _itemsByPath.Clear();
        foreach (var item in _all) _itemsByPath[item.FilePath] = item;
    }

    private void ApplyPeaksToView(IReadOnlyDictionary<string, byte[]?> map)
    {
        if (map.Count == 0) return;
        if (_itemsByPath.Count == 0)
        {
            // 当前视图里没有音频卡片（比如停在"文件夹列表"），没什么可贴的；只记一次，别刷日志
            if (!_peaksPatchWarned)
            {
                _peaksPatchWarned = true;
                Log.Info("波形", "当前视图没有音频卡片，波形补好后不贴卡片");
            }
            return;
        }

        int n = 0;
        foreach (var kv in map)
        {
            if (kv.Value is null) continue;
            if (!_itemsByPath.TryGetValue(kv.Key, out var item)) continue;
            if (item.PeaksBytes is not null) continue;
            item.PeaksBytes = kv.Value;
            n++;
        }
        if (n > 0) Log.Info("波形", $"界面即时更新 {n} 张卡片的波形");
    }
}
