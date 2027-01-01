using System.Windows;
using System.Windows.Threading;
using SoundVault.App.Models;
using SoundVault.App.Services;
using SoundVault.App.ViewModels;

namespace SoundVault.App;

/// <summary>
/// 整庫共用清單的背景載入：讀索引、建卡片在背景完成，「全部音檔」另在背景排序與建路徑索引，
/// 最後一次換上。「全部音檔」、全庫搜尋與快捷浮窗共用同一次載入，視窗不再凍結數秒。
/// 產物就是整庫共用清單（<see cref="_searchItems"/>），與同步載入走同一套建卡片邏輯，內容完全相同。
/// </summary>
public partial class MainWindow
{
    /// <summary>小於此筆數直接同步載入，避免「載入中」一閃而過。</summary>
    private const int BackgroundLoadThreshold = 20000;

    /// <summary>每批讀取筆數：批次之間會釋放索引鎖，UI 執行緒的查詢不必等整庫讀完。</summary>
    private const int BackgroundLoadPage = 20000;

    private sealed class SharedLoad
    {
        public required int Version { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required Task<List<AssetItem>> Items { get; init; }
        /// <summary>載入並換上畫面後才算完成；啟動掃描等它結束再開始。</summary>
        public Task Done { get; set; } = Task.CompletedTask;
    }

    /// <summary>背景先算好的清單與路徑索引；Key 記錄關鍵字與排序條件，期間使用者改過就不採用。</summary>
    private sealed record PreparedView(string Key, List<AssetItem> Source, List<AssetItem> Sorted, Dictionary<string, AssetItem> Index);

    private SharedLoad? _sharedLoad;
    private PreparedView? _preparedView;

    /// <summary>目前停在「全部音檔」且正等背景載入。</summary>
    private bool _allViewPending;
    private Action? _afterAllView;

    /// <summary>已進入搜尋但清單還在背景載入；完成後要重新整理搜尋結果。</summary>
    private bool _searchWaiting;

    /// <summary>載入途中資料一再失效時的重試次數；超過上限改走同步，避免結果永遠出不來。</summary>
    private int _loadRestarts;
    private const int MaxLoadRestarts = 3;

    /// <summary>背景載入失敗後的退路：這次強制同步載入。</summary>
    private bool _forceSyncLoad;

    /// <summary>視窗已關閉：索引庫隨即釋放，不可再重試或改走同步載入。</summary>
    private bool _loadsClosed;

    private bool SharedItemsReady =>
        _searchItems is not null && _searchItemsRoot == "*" && _searchItemsVersion == _dataVersion;

    private bool IsShowingAllView =>
        _viewKind == ViewKind.All && !_searchMode && _globalScope && _viewLibRoot == "*";

    private bool ShouldLoadAllInBackground()
    {
        if (_forceSyncLoad) return false;
        SyncStaleAssets();
        return _db is not null && !SharedItemsReady && _libs.Values.Sum(l => l.TotalFiles) >= BackgroundLoadThreshold;
    }

    private void ClearAllViewPending()
    {
        _allViewPending = false;
        _afterAllView = null;
    }

    /// <summary>檢視就緒後才能做的事（還原捲動位置與選取）；沒有在等載入就立即執行。</summary>
    private void RunWhenAllViewReady(Action action)
    {
        if (_allViewPending || _searchWaiting) _afterAllView = action;
        else action();
    }

    /// <param name="keepCurrent">重新整理時保留舊清單，直到新資料就緒，避免畫面先變空白。</param>
    private void BeginAllViewLoad(bool keepCurrent)
    {
        ClearAllViewPending();
        _searchWaiting = false;
        _allViewPending = true;

        if (!keepCurrent)
        {
            ClearListForLoading();
            ShowEmptyView("正在载入全部音档…", "载入期间可以先浏览左侧目录、收藏或类别。", "\uE895");
        }
        ContentStat.Text = Lang.T("正在载入…");
        BeginSharedLoad();
    }

    private void ClearListForLoading()
    {
        _all.Clear();
        _view.ResetWith(Array.Empty<AssetItem>());
        _itemsByPath = new Dictionary<string, AssetItem>(StringComparer.OrdinalIgnoreCase);
        _selection.Clear();
        _selected.Clear();
        _anchor = null;
        _lastFilterText = "";
        _lastFilterResult = null;
        ShowDetail(null);
        if (NavFloat is not null) NavFloat.Visibility = Visibility.Collapsed;
    }

    // ── 搜尋等待背景載入 ─────────────────────────────────────

    /// <summary>搜尋需要的清單還沒好：開始（或沿用）背景載入，完成後由 <see cref="RunPendingSearch"/> 補上結果。</summary>
    private void WaitForSearchData()
    {
        ClearAllViewPending();
        _searchWaiting = true;
        BeginSharedLoad();
    }

    /// <summary>使用者點進搜尋框或開始打字：先在背景備妥清單，縮短按下 Enter 後的等待。</summary>
    private void PreloadSearchItems()
    {
        if (_sharedLoad is null && ShouldLoadAllInBackground()) BeginSharedLoad();
    }

    private void SearchBox_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_aiTextMode) PreloadSearchItems();
        if (e.ChangedButton == System.Windows.Input.MouseButton.Left) ShowSearchHistory();
    }

    private void ShowSearchLoading()
    {
        ContentStat.Text = Lang.T("正在载入…");
        if (RelatedChip is not null) RelatedChip.Visibility = Visibility.Collapsed;
        ShowEmptyView("正在准备搜索…", "首次搜索需要先载入全部音档，完成后会自动列出结果。", "\uE895");
    }

    /// <summary>限縮範圍（資料夾／群組／UCS）內的搜尋沒有結果；清單還在載入時不可誤報「沒有匹配」。</summary>
    private void ShowScopedSearchEmpty(string scope, string query)
    {
        if (_searchWaiting) ShowSearchLoading();
        else ShowEmptyView($"「{scope}」中没有匹配“{query}”的音效", "可点左栏带色块的文件夹，或点面包屑返回全部搜索结果。", "\uE721");
    }

    /// <summary>清單就緒：依「目前」的關鍵字與範圍重新整理，等待期間改過的條件自然以最後一次為準。</summary>
    private void RunPendingSearch()
    {
        _searchWaiting = false;
        var after = _afterAllView;
        _afterAllView = null;

        double offset = AssetScrollViewer?.VerticalOffset ?? 0;
        var selected = _selected.Select(a => a.FilePath).ToList();
        bool hadContent = _view.Count > 0;

        bool prevSuppress = _navSuppress;
        _navSuppress = true;                  // 進入搜尋時已記過瀏覽歷史
        try
        {
            if (_viewKind is ViewKind.All or ViewKind.Folder or ViewKind.Library or ViewKind.Collection or ViewKind.Ucs)
                RefreshInPlace();
            else
                EnsureGlobalSearchHits(_activeSearchQuery);      // 其他檢視不靠共用清單，只補左欄命中標記
        }
        finally { _navSuppress = prevSuppress; }

        if (after is not null) after();
        else if (hadContent) RestoreScene(offset, selected);     // 等待期間沿用舊結果者，保住捲動與選取
    }

    private void BeginSharedLoad()
    {
        if (_db is null || _sharedLoad is not null) return;    // 已有同版本的載入在跑（失效時會先清掉）

        var db = _db;
        var cts = new CancellationTokenSource();
        var ct = cts.Token;
        int stamp = _dataVersion + 1;

        // 背景執行緒不可碰 UI 執行緒會改的字典，先拍快照；之後的修改由 MarkAssetStale 補回
        var ctx = new AssetContext(
            new Dictionary<string, UserAsset>(_store.Assets, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, (string Cat, string Sub, string Desc)>(_meta, StringComparer.OrdinalIgnoreCase),
            _store.ShowUcsBadge,
            _store.CleanupRules.ToList());

        var items = Task.Run(() => BuildSharedItems(db, ctx, stamp, ct), ct);
        var load = new SharedLoad { Version = _dataVersion, Cts = cts, Items = items };
        _sharedLoad = load;
        load.Done = CompleteSharedLoadAsync(load);
    }

    /// <summary>
    /// 在背景先算好篩選與排序結果，並建路徑索引。搜尋走同一個 <see cref="SearchViewModel"/>，
    /// 結果與現場計算相同；順帶把首次比對才建立的拼音快取也留在背景做。
    /// </summary>
    private Task<PreparedView> PrepareViewAsync(List<AssetItem> list, CancellationToken ct)
    {
        string text = PendingFilterText;
        string key = PreparedKey(text);
        var sorter = new SearchViewModel
        {
            SortMode = _sortMode, SortColumn = _sortColumn, SortDescending = _sortDesc,
            RelevanceSort = _store.SearchRelevanceSort
        };
        sorter.SetText(text);
        return Task.Run(() =>
        {
            var sorted = sorter.Apply(list);
            ct.ThrowIfCancellationRequested();
            var index = new Dictionary<string, AssetItem>(list.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var it in list) index[it.FilePath] = it;
            return new PreparedView(key, list, sorted, index);
        }, ct);
    }

    private static List<AssetItem> BuildSharedItems(IndexDb db, AssetContext ctx, int stamp, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var items = new List<AssetItem>();
        string last = "";
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var rows = db.FilesAllLightPage(last, BackgroundLoadPage);
            foreach (var r in rows)
            {
                var item = CreateAsset(r, ctx);
                item.CacheStamp = stamp;
                items.Add(item);
            }
            if (rows.Count < BackgroundLoadPage) break;
            last = rows[^1].Path;
        }

        ct.ThrowIfCancellationRequested();
        var tags = db.TagsByPath(items.Select(i => i.FilePath));
        if (tags.Count > 0)
            foreach (var item in items)
                if (tags.TryGetValue(item.FilePath, out var list)) item.SetTags(list);

        Log.Info("搜索", $"整库轻量缓存已建（背景） {items.Count} 条 用时={sw.ElapsedMilliseconds}ms");
        return items;
    }

    /// <summary>載入完成（UI 執行緒）：接手共用清單，仍停在「全部音檔」或搜尋才換上畫面。</summary>
    private async Task CompleteSharedLoadAsync(SharedLoad load)
    {
        PreparedView? view = null;
        bool failed = false;
        try
        {
            var items = await load.Items;
            // 計算期間又改了關鍵字或排序就再算一次；次數設限，最後由現場計算兜底
            for (int i = 0; i < 3 && NeedsPreparedView && ReferenceEquals(_sharedLoad, load)
                            && view?.Key != PreparedKey(PendingFilterText); i++)
                view = await PrepareViewAsync(items, load.Cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            failed = true;
            CrashLog("背景載入全部音檔失敗：" + ex);
        }

        if (ReferenceEquals(_sharedLoad, load))
        {
            _sharedLoad = null;
            if (load.Items.IsCompletedSuccessfully)
            {
                bool edited = _staleAssetPaths.Count > 0;
                AdoptSharedItems(load);
                if (edited) view = null;              // 載入期間有評分／標籤等修改，預排順序可能過時，改為現場排序
            }
        }
        else
        {
            view = null;                              // 已被搜尋提前接手或已失效，預排結果不再可信
            if (_sharedLoad is not null) return;      // 由較新的載入收尾
        }
        load.Cts.Dispose();
        if (_loadsClosed) return;

        if (_allViewPending && !IsShowingAllView) ClearAllViewPending();
        if (_searchWaiting && !IsSearchActive) _searchWaiting = false;
        if (!_allViewPending && !_searchWaiting) { _loadRestarts = 0; return; }

        // 載入期間資料變了：重來一次。失敗或一再失效則改走同步路徑，沿用既有的錯誤處理
        if (!SharedItemsReady && !failed && _db is not null && ++_loadRestarts <= MaxLoadRestarts) { BeginSharedLoad(); return; }
        _loadRestarts = 0;
        _forceSyncLoad = !SharedItemsReady;

        try
        {
            _preparedView = view;
            if (_searchWaiting) RunPendingSearch();
            else if (_allViewPending)
            {
                var after = _afterAllView;
                double offset = AssetScrollViewer?.VerticalOffset ?? 0;
                var selected = _selected.Select(a => a.FilePath).ToList();
                bool hadContent = _view.Count > 0;
                HideEmptyViews();
                SetSharedAssets();
                ContentStat.Text = $"{_all.Count} {Lang.T("个音效")} · {_libs.Count} {Lang.T("个库")}";
                if (after is not null) after();
                else if (hadContent) RestoreScene(offset, selected);     // 重新整理期間沿用舊清單者，保住捲動與選取
            }
        }
        catch (Exception ex) { CrashLog("顯示背景載入結果失敗：" + ex); }
        finally { _preparedView = null; _forceSyncLoad = false; }
    }

    /// <summary>把背景建好的清單設為共用清單，並補回載入期間發生的單筆修改。</summary>
    private void AdoptSharedItems(SharedLoad load)
    {
        if (load.Version != _dataVersion) return;
        _searchItems = load.Items.Result;
        _searchItemsRoot = "*";
        _searchItemsVersion = _dataVersion;
        SyncStaleAssets();
    }

    /// <summary>同步路徑（診斷、退路）在載入途中就需要清單：等它做完接手，不要再從頭建一份。</summary>
    private void AdoptRunningLoad()
    {
        if (_sharedLoad is not { } load) return;
        try
        {
            using (Dispatcher.DisableProcessing()) load.Items.Wait();
            _sharedLoad = null;
            AdoptSharedItems(load);
        }
        catch (Exception ex)
        {
            _sharedLoad = null;
            Log.Warn("搜索", "背景載入無法接手，改為同步載入", ex);
        }
    }

    private void CancelSharedLoad()
    {
        var load = _sharedLoad;
        _sharedLoad = null;
        try { load?.Cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private bool NeedsPreparedView => (_allViewPending && IsShowingAllView) || (_searchWaiting && IsSearchActive);

    private string PendingFilterText => IsSearchActive ? _activeSearchQuery : "";

    private string PreparedKey(string text) =>
        $"{(int)_sortMode}|{_sortColumn}|{_sortDesc}|{_store.SearchRelevanceSort}|{text}";

    /// <summary>僅供背景載入完成後的第一次 ApplyFilter 使用；條件不符就回傳 null 改為現場計算。</summary>
    private List<AssetItem>? TakePreparedSort(string filterText)
    {
        var p = _preparedView;
        return p is not null && !_favoritesOnly && _viewKind == ViewKind.All && _viewLibRoot == "*"
               && ReferenceEquals(p.Source, _searchItems) && _all.Count == p.Source.Count
               && p.Key == PreparedKey(filterText)
            ? p.Sorted
            : null;
    }
}
