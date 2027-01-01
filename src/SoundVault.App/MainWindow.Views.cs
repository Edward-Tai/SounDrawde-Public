using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SoundVault.App.Audio;
using SoundVault.App.Controls;
using SoundVault.App.Dialogs;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>视图与列表装配（拆分出来的，逻辑未改）</summary>
public partial class MainWindow
{
    private List<(string Label, FolderItem? Target, Action? Act)> TrailFor(FolderItem? node)
    {
        var trail = new List<(string, FolderItem?, Action?)>();
        // 依資料夾本身判斷屬於哪個庫：_lib 只在點過庫根時才會更新，直接點子資料夾時可能是空的或另一個庫
        var root = ((node is null ? null : LibraryOf(node)) ?? _lib)?.Root;
        if (root is null) return trail;

        trail.Add((ShortLabel(root.Name, 20), root, null));

        if (node is null) return trail;      // 库根：就一段，且不可点

        var chain = new List<FolderItem>();
        for (var n = node; n is not null && !n.IsLibrary; n = n.Parent) chain.Insert(0, n);

        for (int i = 0; i < chain.Count; i++)
        {
            bool last = i == chain.Count - 1;
            trail.Add((chain[i].Name, last ? null : chain[i], null));
        }

        trail[0] = (ShortLabel(root.Name, 20), root, null);
        return trail;
    }
    private void ShowCrumbs(List<(string Label, FolderItem? Target, Action? Act)> parts)
    {
        CrumbBar.Children.Clear();

        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                var sep = new TextBlock
                {
                    Text = "›",
                    Margin = new Thickness(1, 0, 1, 0),
                    FontSize = Typo.Card,
                    VerticalAlignment = VerticalAlignment.Center
                };
                sep.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
                CrumbBar.Children.Add(sep);
            }

            bool last = i == parts.Count - 1;
            var (label, target, act) = parts[i];

            var text = new TextBlock
            {
                Text = label,
                FontSize = Typo.Side,
                FontWeight = last ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 240
            };

            // 用 SetResourceReference 而不是 FindResource：这样换主题时会自动跟着变，
            // 不会留下一块"白字写在白底上"的残影（v0.18.1 修）
            text.SetResourceReference(TextBlock.ForegroundProperty, last ? "TextPrimary" : "TextSecondary");

            if (last || (target is null && act is null))
            {
                text.Margin = new Thickness(5, 2, 5, 2);
                text.ToolTip = target?.Path ?? label;
                CrumbBar.Children.Add(text);
                continue;
            }

            var box = new Border
            {
                Style = (Style)FindResource("CrumbBtn"),
                Child = text,
                ToolTip = target?.Path ?? label
            };
            System.Windows.Automation.AutomationProperties.SetName(box, label);
            var nav = target;
            var run = act;
            box.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                if (Environment.GetEnvironmentVariable("SV_CRUMB_LOG") == "1")
                {
                    try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "sv-crumb.txt"), "click: " + label + Environment.NewLine); }
                    catch { }
                }
                if (run is not null) run();
                else if (nav is not null) NavigateTo(nav);
            };
            CrumbBar.Children.Add(box);
        }

        // 面包屑画完就同步页签标题 —— 但必须延后一拍：
        // 有的视图（ShowUcsLanding）是先 ShowCrumbs 再写 ContentTitle，同步早了会抄到上一个视图的标题。
        Dispatcher.BeginInvoke(new Action(SyncActiveTabTitle), System.Windows.Threading.DispatcherPriority.Background);
    }
    private void NavigateTo(FolderItem? node)
    {
        if (node is null) return;

        if (node.IsLibrary) { ShowLibrary(node.Path); return; }
        OpenFolder(node);
    }
    private void ShowLibrary(string root, bool syncSidebar = true)
    {
        bool shouldSyncSidebar = syncSidebar && !string.Equals(_sidePane, "fav", StringComparison.OrdinalIgnoreCase);
        bool searching = IsSearchActive;
        string activeQ = searching ? _activeSearchQuery : "";
        if (!BeginView("lib|" + root + "|q:" + activeQ)) return;
        if (!_libs.TryGetValue(root, out var lib) || lib.Root is null) return;
        EnsureActiveTabForContent(lib.Name);

        _favoritesOnly = false;
        _lib = lib;
        _viewLibRoot = root;
        _globalScope = false;
        _currentFolder = null;
        _currentCollection = null;
        _collectionDir = null;
        _viewKind = ViewKind.Library;
        ClearQuickSelection();          // 树里的"根"亮着，快捷入口就不该亮

        if (searching)
        {
            EnsureGlobalSearchHits(activeQ);
            _subFolders.Clear();
            _all.Clear();
            _selection.Clear();
            _selected.Clear();
            _anchor = null;
            foreach (var a in _globalSearchHits)
            {
                if (SearchHitFolders.IsUnderOrSame(a.FilePath, root))
                    _all.Add(a);
            }

            _lastFilterText = "";
            _lastFilterResult = null;
            ApplyFilter();
            RebuildItemIndex();
            if (_selected.Count == 0) ShowDetail(null);
            AssetScrollViewer?.ScrollToTop();

            ApplyContentLayout(showFolders: false, showAssets: true);
            ContentTitle.Text = $"{lib.Name} · {activeQ}";
            ContentStat.Text = $"{Lang.T("在")}「{lib.Name}」{Lang.T("中找到")} {_view.Count} {Lang.T("个结果")} · “{activeQ}”";
            if (_view.Count == 0)
                ShowScopedSearchEmpty(lib.Name, activeQ);
            else
                HideEmptyViews();

            var sTrail = new List<(string Label, FolderItem? Target, Action? Act)>
            {
                ($"搜索 “{activeQ}”", null, () => EnterGlobalSearch(activeQ, recordNav: true))
            };
            sTrail.AddRange(TrailFor(null));
            ShowCrumbs(sTrail);
            if (shouldSyncSidebar) SyncSidebarSelection(lib.Root);
            RecordFolderNav(isLibrary: true, libRoot: root, folderPath: root, title: $"{lib.Name} · {activeQ}", searchQuery: activeQ);
            SyncActiveTabFromView();
            return;
        }

        var children = lib.Root.Children;
        _subFolders.Clear();
        foreach (var f in children) _subFolders.Add(f);

        _all.Clear();
        _view.ResetWith(Array.Empty<AssetItem>());
        _selection.Clear();   // #51：模型也清，否则下次 Ctrl 点会带上旧视图的项
        _selected.Clear();
        _anchor = null;

        // 库根本身直放的音频（P2 之后库根和子文件夹可以同时有内容；深度开启时显示全库音频）
        List<FileRow> rootRows;
        try { rootRows = _db is null ? new List<FileRow>() : (_deep ? _db.FilesUnderDir(root) : _db.FilesInDir(root)); }
        catch (Exception ex) { CrashLog("读取库根目录文件失败：" + ex); rootRows = new List<FileRow>(); }

        // 两段都显示：上面文件夹卡片，下面根目录（或深度模式全库）音频卡片
        SetAssets(rootRows);
        ApplyContentLayout(showFolders: children.Count > 0, showAssets: rootRows.Count > 0);

        string scopeSuffix = _deep ? "" : Lang.T("（根目录）");
        ContentTitle.Text = lib.Name;
        ContentStat.Text = children.Count > 0
            ? (rootRows.Count > 0
                ? $"{children.Count} {Lang.T("个文件夹")} · {rootRows.Count} {Lang.T("个音效")}{scopeSuffix}"
                : $"{children.Count} {Lang.T("个文件夹")} · {lib.TotalFiles} {Lang.T("个音效")}")
            : (rootRows.Count > 0 ? $"{rootRows.Count} {Lang.T("个音效")}{scopeSuffix}" : $"0 {Lang.T("个音效")}");

        if (children.Count == 0 && rootRows.Count == 0) ShowFirstRunEmpty();
        else HideEmptyViews();

        ShowCrumbs(TrailFor(null));
        if (shouldSyncSidebar) SyncSidebarSelection(lib.Root);
        RecordFolderNav(isLibrary: true, libRoot: root, folderPath: root, title: lib.Name);
    }
    private void ApplyContentLayout(bool showFolders, bool showAssets, bool showTags = false)
    {
        if (_viewKind != ViewKind.Similar) HideAiResultBar();
        // 诊断开关：SV_LAYOUT_TRACE=1 时每次切视图记一行布局数字（平时不写，免得刷日志）
        try
        {
            if (Environment.GetEnvironmentVariable("SV_LAYOUT_TRACE") == "1")
                Services.Log.Info("布局",
                    $"folders={showFolders} assets={showAssets} tags={showTags} " +
                    $"all={_all.Count} view={_view.Count} kind={_viewKind} " +
                    $"folderRow={FolderRowDef.Height} assetRow={AssetRowDef.Height} " +
                    $"list={AssetList.Visibility}/{AssetList.ActualWidth:0}x{AssetList.ActualHeight:0} " +
                    $"folderScroll={FolderScroll.Visibility} tagScroll={TagPageScroll.Visibility} " +
                    $"win={ActualWidth:0}x{ActualHeight:0}");
        }
        catch { }

        // 标签页跨两行显示：两行高度必须有一行是 *，否则 RowSpan 的 ScrollViewer 高度是 0（v0.8 的坑）
        if (showTags)
        {
            FolderRowDef.Height = new GridLength(1, GridUnitType.Star);
            AssetRowDef.Height = new GridLength(0);
            FolderScroll.Visibility = Visibility.Collapsed;
            AssetList.Visibility = Visibility.Collapsed;
            TagPageScroll.Visibility = Visibility.Visible;
            return;
        }

        bool foldersFill = showFolders && !showAssets;

        FolderRowDef.Height = !showFolders ? new GridLength(0)
                            : foldersFill ? new GridLength(1, GridUnitType.Star)
                            : GridLength.Auto;
        // 兩者都不顯示時仍須留一列 *：空態提示跨這兩列（RowSpan=2），兩列都是 0 會被壓成看不見
        AssetRowDef.Height = foldersFill ? new GridLength(0) : new GridLength(1, GridUnitType.Star);

        TagPageScroll.Visibility = Visibility.Collapsed;
        FolderScroll.Visibility = showFolders ? Visibility.Visible : Visibility.Collapsed;
        FolderScroll.MaxHeight = foldersFill ? double.PositiveInfinity : FolderStripMaxHeight();   // 两行卡片
        if (AiDualPane is not null) AiDualPane.Visibility = Visibility.Collapsed;
        if (AssetAreaGrid is not null) AssetAreaGrid.Visibility = Visibility.Visible;
        AssetList.Visibility = showAssets ? Visibility.Visible : Visibility.Collapsed;
        SyncListHeaderVisibility();
    }
    private void OpenFolder(FolderItem folder, bool autoExpand = true, bool syncSidebar = true)
    {
        bool inFavPane = string.Equals(_sidePane, "fav", StringComparison.OrdinalIgnoreCase);
        bool shouldExpand = autoExpand && !inFavPane;
        bool shouldSyncSidebar = syncSidebar && !inFavPane;
        bool searching = IsSearchActive;
        string activeQ = searching ? _activeSearchQuery : "";
        if (!BeginView("folder|" + folder.Path + "|q:" + activeQ)) return;
        EnsureActiveTabForContent(folder.Name);

        _favoritesOnly = false;
        _currentFolder = folder;
        _currentCollection = null;
        _collectionDir = null;
        _viewKind = ViewKind.Folder;
        _globalScope = false;
        _viewLibRoot = LibraryOf(folder)?.RootPath ?? _lib?.RootPath ?? "";
        ClearQuickSelection();          // 进了文件夹，快捷入口的高亮要退掉

        EnsureChildren(folder);
        // 僅在尚未展開且為滑鼠點擊進入時就地展開；鍵盤導覽或已展開者不無故重建整棵左欄
        if (shouldExpand && !_sidebarKeyNav && folder.HasChildren && !folder.IsExpanded)
            SetFolderExpanded(folder, true);

        if (searching)
        {
            EnsureGlobalSearchHits(activeQ);
            _subFolders.Clear();
            _all.Clear();
            _selection.Clear();
            _selected.Clear();
            _anchor = null;
            foreach (var a in _globalSearchHits)
            {
                if (SearchHitFolders.IsUnderOrSame(a.FilePath, folder.Path))
                    _all.Add(a);
            }

            _lastFilterText = "";
            _lastFilterResult = null;
            ApplyFilter();
            RebuildItemIndex();
            if (_selected.Count == 0) ShowDetail(null);
            AssetScrollViewer?.ScrollToTop();

            ApplyContentLayout(showFolders: false, showAssets: true);
            ContentTitle.Text = $"{folder.Name} · {activeQ}";
            ContentStat.Text = $"{Lang.T("在")}「{folder.Name}」{Lang.T("中找到")} {_view.Count} {Lang.T("个结果")} · “{activeQ}”";
            if (_view.Count == 0)
                ShowScopedSearchEmpty(folder.Name, activeQ);
            else
                HideEmptyViews();

            var sTrail = new List<(string Label, FolderItem? Target, Action? Act)>
            {
                ($"搜索 “{activeQ}”", null, () => EnterGlobalSearch(activeQ, recordNav: true))
            };
            sTrail.AddRange(TrailFor(folder));
            ShowCrumbs(sTrail);

            if (shouldSyncSidebar && !ReferenceEquals(FolderList.SelectedItem, folder))
                SyncSidebarSelection(folder);

            RecordFolderNav(isLibrary: false, libRoot: _viewLibRoot, folderPath: folder.Path, title: $"{folder.Name} · {activeQ}", searchQuery: activeQ);
            SyncActiveTabFromView();
            return;
        }

        _subFolders.Clear();
        foreach (var c in folder.Children) _subFolders.Add(c);

        ContentTitle.Text = folder.Name;
        ShowCrumbs(TrailFor(folder));

        if (shouldSyncSidebar && !ReferenceEquals(FolderList.SelectedItem, folder))
            SyncSidebarSelection(folder);

        List<FileRow> rows;
        try
        {
            rows = _db is null
                ? new List<FileRow>()
                : _deep ? _db.FilesUnderDir(folder.Path) : _db.FilesInDir(folder.Path);
        }
        catch (Exception ex)
        {
            CrashLog("从索引读文件夹失败：" + ex);
            rows = new List<FileRow>();
        }

        SetAssets(rows);

        bool hasFolders = folder.Children.Count > 0;
        ApplyContentLayout(hasFolders, _all.Count > 0);

        // 文件夹里"既有子文件夹又有音频"时，统计要说清楚是两段
        ContentStat.Text = hasFolders
            ? (_all.Count > 0 ? $"{folder.Children.Count} {Lang.T("个文件夹")} · {_all.Count} {Lang.T("个音效")}" : $"{folder.Children.Count} {Lang.T("个文件夹")}")
            : $"{_all.Count} {Lang.T("个音效")}";
        if (!hasFolders && _all.Count == 0)
            ShowEmptyView("这个文件夹里没有音频", "把工具栏的「深度」打开，可以把子文件夹里的音效也列出来。", "\uE8B7",
                _deep ? null : "开启深度", _deep ? null : () => { if (!_deep) ToggleDeepMode(); });
        else HideEmptyViews();
        RecordFolderNav(isLibrary: false, libRoot: _viewLibRoot, folderPath: folder.Path, title: folder.Name);
    }
    private void LoadAllView()
    {
        if (!BeginView("all")) return;
        bool refreshing = IsShowingAllView && _all.Count > 0;      // 已在此檢視：重新整理時先留著舊清單
        bool createdTab = EnsureActiveTabForContent(Lang.T("全部音档"));
        if (_libs.Count == 0)
        {
            // 空库也要把视图状态切过去，否则会留着上一个视图的标题/内容
            _viewKind = ViewKind.All;
            _favoritesOnly = false;
            _currentFolder = null;
            _currentCollection = null;
            ContentTitle.Text = Lang.T("全部音档");
            ContentStat.Text = $"0 {Lang.T("个音效")}";
            CrumbBar.Children.Clear();
            ShowFirstRunEmpty();
            SyncActiveTabTitle();
            if (createdTab) { SyncActiveTabFromView(); CaptureActiveTab(); SaveTabs(); }
            return;
        }

        ClearSearch();
        _viewKind = ViewKind.All;
        _favoritesOnly = false;
        _globalScope = true;                  // 快捷入口 = 全部库，不只当前这个
        _viewLibRoot = "*";
        _currentFolder = null;

        PrepareQuickView(Lang.T("全部音档"));
        if (ShouldLoadAllInBackground()) BeginAllViewLoad(refreshing);
        else
        {
            SetSharedAssets();
            ContentStat.Text = $"{_all.Count} {Lang.T("个音效")} · {_libs.Count} {Lang.T("个库")}";
        }
        if (!string.Equals(_sidePane, "fav", StringComparison.OrdinalIgnoreCase) && _allFilesNode is not null)
        {
            bool old = _suppressSidebar;
            _suppressSidebar = true;
            try { FolderList.SelectedItem = _allFilesNode; }
            finally { _suppressSidebar = old; }
        }
        RecordAllNav();
        if (createdTab) { SyncActiveTabFromView(); CaptureActiveTab(); SaveTabs(); }
    }
    private bool _preserveSimilarOrder;

    /// <summary>
    /// 顯示分頁存下來的 AI 結果清單（重開程式後分數等細節已不在，只剩順序），不重新查詢。
    /// 找相似的第一列固定為參考音源；白話搜尋沒有參考音源。
    /// </summary>
    private void LoadSavedAiView(ViewLocation loc, List<string> ordered, string title)
    {
        string queryPath = loc.AiAnchor;
        bool isText = loc.Place == ViewPlace.AiText;
        ClearSearch();
        _viewKind = ViewKind.Similar;          // 别标成 All：否则切回页签会变成"全部音效"
        _favoritesOnly = false;
        _globalScope = true;
        _viewLibRoot = "*";
        _currentFolder = null;
        _preserveSimilarOrder = true;
        ClearColumnSortIndicator();
        UpdateSortLabel();

        // 結果列的按鈕（配方、排除人聲）要能重新查詢這個分頁，而不是別的分頁上次的查詢
        _currentAiLocation = loc;
        _currentAiTextPayload = null;
        if (isText) RememberAiContext(AiQueryContext.FromText(loc.AiQuery));
        else if (queryPath.Length > 0) RememberAiContext(AiQueryContext.FromFile(queryPath, loc.AiStartSec, loc.AiEndSec));

        // 记住"以谁为基准 + 结果顺序"，页签切走再切回来要靠它重建
        _similarAnchor = queryPath;
        _similarOrder = ordered.ToList();

        PrepareQuickView(title);

        var dbMap = new Dictionary<string, FileRow>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var neededPaths = new List<string>(ordered.Count + 1);
            if (!string.IsNullOrWhiteSpace(queryPath)) neededPaths.Add(queryPath);
            neededPaths.AddRange(ordered);
            foreach (var f in _db?.FilesByPaths(neededPaths) ?? new List<FileRow>())
                dbMap.TryAdd(f.Path, f);
        }
        catch (Exception ex) { CrashLog("读取相似列表失败：" + ex); }

        var rows = new List<FileRow>(ordered.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(queryPath) && seen.Add(queryPath))
        {
            if (dbMap.TryGetValue(queryPath, out var anchorDb))
                rows.Add(anchorDb);
            else if (File.Exists(queryPath))
                rows.Add(BuildExternalAnchorRow(queryPath));
        }

        foreach (var p in ordered)
        {
            if (string.IsNullOrWhiteSpace(p) || !seen.Add(p)) continue;
            if (dbMap.TryGetValue(p, out var existing))
                rows.Add(existing);
            else if (File.Exists(p))
                rows.Add(BuildExternalAnchorRow(p));
        }

        SetAssets(rows, after: () =>
        {
            if (!string.IsNullOrWhiteSpace(queryPath) && _all.Count > 0 &&
                string.Equals(_all[0].FilePath, queryPath, StringComparison.OrdinalIgnoreCase))
            {
                _all[0].AiTagText = Services.Lang.T("参考音源");
            }
        });

        string qname = System.IO.Path.GetFileNameWithoutExtension(queryPath);
        int resultCount = Math.Max(0, _all.Count - (!string.IsNullOrWhiteSpace(queryPath) ? 1 : 0));
        ContentStat.Text = isText
            ? $"{resultCount} {Lang.T("个")} · {Lang.T("白话")}「{loc.AiQuery}」 · {Lang.T("上次的结果")}"
            : $"{resultCount} {Lang.T("个")} · {Lang.T("与")}「{qname}」{Lang.T("听起来相近")} · {Lang.T("按相似度排序")}";
        ShowAiResultBar(showSimMode: !isText);
    }
    private void LoadRecentView()
    {
        if (_libs.Count == 0)
        {
            // 空库也要把视图状态切过去，否则会留着上一个视图的标题/内容
            _viewKind = ViewKind.Recent;
            _favoritesOnly = false;
            _currentFolder = null;
            _currentCollection = null;
            ContentTitle.Text = Lang.T("最近导入");
            ContentStat.Text = $"0 {Lang.T("个音效")}";
            CrumbBar.Children.Clear();
            ShowFirstRunEmpty();
            SyncActiveTabTitle();
            return;
        }

        ClearSearch();
        _viewKind = ViewKind.Recent;
        _favoritesOnly = false;
        _globalScope = true;
        _viewLibRoot = "*";
        _currentFolder = null;

        PrepareQuickView("最近导入");

        List<FileRow> rows;
        try { rows = _db?.FilesRecentAll(300) ?? new List<FileRow>(); }
        catch (Exception ex) { CrashLog("读取最近导入失败：" + ex); rows = new List<FileRow>(); }

        SetAssets(rows);
        ContentStat.Text = $"{_all.Count} {Lang.T("个音效")} · {Lang.T("按导入时间倒序")} · {_libs.Count} {Lang.T("个库")}";
    }
    private void LoadPlayedView()
    {
        if (_libs.Count == 0)
        {
            // 空库也要把视图状态切过去，否则会留着上一个视图的标题/内容
            _viewKind = ViewKind.Recent;
            _favoritesOnly = false;
            _currentFolder = null;
            _currentCollection = null;
            ContentTitle.Text = Lang.T("最近播放");
            ContentStat.Text = $"0 {Lang.T("个音效")}";
            CrumbBar.Children.Clear();
            ShowFirstRunEmpty();
            SyncActiveTabTitle();
            return;
        }

        ClearSearch();
        _viewKind = ViewKind.Recent;
        _favoritesOnly = false;
        _globalScope = true;
        _viewLibRoot = "*";
        _currentFolder = null;

        PrepareQuickView("最近播放");

        List<FileRow> rows;
        try { rows = _store.PlayedAt.Count == 0 ? new List<FileRow>() : (_db?.FilesByPaths(_store.PlayedAt.Keys) ?? new List<FileRow>()); }
        catch (Exception ex) { CrashLog("读取最近播放失败：" + ex); rows = new List<FileRow>(); }

        var ordered = rows
            .Where(r => _store.PlayedAt.ContainsKey(r.Path))
            .OrderByDescending(r => _store.PlayedAt[r.Path])
            .Take(200)
            .ToList();

        SetAssets(ordered);
        ContentStat.Text = _all.Count == 0
            ? Lang.T("还没有播放记录，悬停卡片试听一个就会记下")
            : $"{_all.Count} 个音效 · 按最近播放排序";
    }
    private void LoadFavoritesView(IEnumerable<string>? onlyPaths = null, string? titleOverride = null, IEnumerable<string>? onlyFolders = null)
    {
        bool searching = IsSearchActive;
        string activeQ = searching ? _activeSearchQuery : "";
        if (onlyPaths is null && titleOverride is null && onlyFolders is null && !BeginView("fav|q:" + activeQ)) return;
        EnsureActiveTabForContent(string.IsNullOrWhiteSpace(titleOverride) ? "收藏" : titleOverride);
        if (onlyPaths is null && onlyFolders is null) _currentFavFolder = null;

        if (_libs.Count == 0)
        {
            // 空库也要把视图状态切过去，否则会留着上一个视图的标题/内容
            _viewKind = ViewKind.Favorites;
            _favoritesOnly = false;
            _currentFolder = null;
            _currentCollection = null;
            ContentTitle.Text = Lang.T("收藏");
            ContentStat.Text = $"0 {Lang.T("个收藏")}";
            CrumbBar.Children.Clear();
            ShowFirstRunEmpty();
            SyncActiveTabTitle();
            return;
        }

        _viewKind = ViewKind.Favorites;
        _globalScope = true;
        _viewLibRoot = "*";
        _currentFolder = null;
        _currentCollection = null;
        _collectionDir = null;

        string scopeTitle = string.IsNullOrWhiteSpace(titleOverride) ? "收藏" : titleOverride;
        PrepareQuickView(searching ? $"{scopeTitle} · {activeQ}" : scopeTitle);

        _favoritesOnly = false;

        _subFolders.Clear();
        var favDirsRaw = (onlyFolders is not null
                ? onlyFolders
                : onlyPaths is null
                    ? _store.FavRootFolders.Concat(_store.FavFolders.SelectMany(f => f.Folders))
                    : Enumerable.Empty<string>())
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var favDirs = SidebarReorder.OrderFavItems(
            favDirsRaw, _store.FavSortMode, _store.FavSortDesc, FolderDisplayName, p => p, _store.FavAddedAt);

        foreach (var d in favDirs)
        {
            _subFolders.Add(new FolderItem
            {
                Name = FolderDisplayName(d),
                Path = d,
                ThumbBrush = FolderBrushAuto(d, _subFolders.Count)      // 與目錄區相同的輪替配色；手動設色優先
            });
        }

        HashSet<string> favPaths;
        if (onlyPaths is not null)
        {
            favPaths = new HashSet<string>(onlyPaths, StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            favPaths = new HashSet<string>(
                _store.Assets.Where(kv => kv.Value.Favorite).Select(kv => kv.Key),
                StringComparer.OrdinalIgnoreCase);
            foreach (var p in _store.FavRootPaths) favPaths.Add(p);
            foreach (var f in _store.FavFolders)
                foreach (var p in f.Paths) favPaths.Add(p);
        }

        var favRows = favPaths.Count == 0
            ? new List<FileRow>()
            : (_db?.FilesByPaths(favPaths) ?? new List<FileRow>());

        string stat;
        if (onlyPaths is not null)
        {
            stat = (_subFolders.Count, favRows.Count) switch
            {
                ( > 0, > 0) => $"{_subFolders.Count} 个文件夹 · {favRows.Count} 个收藏",
                ( > 0, 0) => $"{_subFolders.Count} 个文件夹",
                (0, > 0) => $"{favRows.Count} 个收藏",
                _ => "这个收藏夹还是空的 · 右键音效或文件夹 →「收藏到」"
            };
        }
        else
        {
            stat = _subFolders.Count > 0
                ? $"{_subFolders.Count} 个文件夹 · {favRows.Count} 个收藏 · {_libs.Count} 个库"
                : $"{favRows.Count} 个收藏 · {_libs.Count} 个库";
        }

        SetAssets(favRows, stat, () =>
        {
            if (searching)
            {
                var fTrail = new List<(string Label, FolderItem? Target, Action? Act)>
                {
                    ($"搜索 “{activeQ}”", null, () => EnterGlobalSearch(activeQ, recordNav: true)),
                    (scopeTitle, null, null)
                };
                ShowCrumbs(fTrail);
                ApplyContentLayout(showFolders: false, showAssets: true);
                ContentStat.Text = $"{Lang.T("在")}「{scopeTitle}」{Lang.T("中找到")} {_view.Count} {Lang.T("个结果")} · “{activeQ}”";
                if (_view.Count == 0)
                    ShowEmptyView($"「{scopeTitle}」中没有匹配“{activeQ}”的音效", "可点左栏带色块的文件夹，或点面包屑返回全部搜索结果。", "\uE721");
                else
                    HideEmptyViews();
                return;
            }
            bool empty = _subFolders.Count == 0 && favRows.Count == 0;
            ApplyContentLayout(showFolders: _subFolders.Count > 0, showAssets: favRows.Count > 0 || empty);
            if (empty)
                ShowEmptyView("还没有收藏", "右键音效或文件夹 →「收藏到」即可直接收藏，或新建收藏夹分类管理。", "\uE734",
                         "去浏览全部音效", () => LoadAllView());
            else HideEmptyViews();
        });
    }
    private void PrepareQuickView(string title)
    {
        ContentTitle.Text = title;
        ApplyContentLayout(false, true);

        // 跨库视图的路径里不该出现某一个库的名字
        var trail = _globalScope ? new List<(string Label, FolderItem? Target, Action? Act)>() : TrailFor(null);
        trail.Add((title, null, null));
        ShowCrumbs(trail);

        ClearSidebarSelection();               // 快捷入口自己亮就够了，树里不再选任何节点
    }
    // ── 视图指纹（性能）：同一份视图被重复载入时直接跳过 ────────
    // 背景：切左栏页签会恢复"上次的中间视图"，如果它正好是「全部音效」，
    // 就会把 6650 条重新铺一遍（≈600–980ms）。这里按"视图种类 + 目标"去重。
    private string _viewSig = "";

    /// <summary>数据变了（扫描/导入/删除）后必须清掉指纹，否则界面不刷新。</summary>
    private void InvalidateViewSig() => _viewSig = "";

    /// <summary>尝试进入某个视图；若当前已经是它，返回 false 表示不用重载。</summary>
    private bool BeginView(string sig)
    {
        if (string.Equals(_viewSig, sig, StringComparison.Ordinal)) return false;
        _viewSig = sig;
        return true;
    }

    /// <summary>
    /// 把一批索引行铺成卡片。
    /// B 批优化：**分批铺**（先出首屏，剩下的分片继续），大目录不再一次卡住 UI；
    /// 标签按片批量查，不逐张查。
    /// </summary>
    /// <summary>
    /// 把一批索引行铺成卡片。
    /// 实测（6650 条）：建对象 ~31ms、筛选排序 ~13ms、塞列表 ~4ms —— 一口气铺完就够快，
    /// 所以不再分片/不再显示"载入"进度；真正重的是索引库里的 UCS 计算，已经挪到扫描期。
    /// </summary>
    private void SetAssets(List<FileRow> rows, string? statOverride = null, Action? after = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        ClearAllViewPending();

        _all.Clear();
        _selection.Clear();   // #51：模型也清，否则下次 Ctrl 点会带上旧视图的项
        _selected.Clear();
        _anchor = null;

        Dictionary<string, List<string>> tags = new(StringComparer.OrdinalIgnoreCase);
        if (_db is not null)
        {
            try { tags = _db.TagsByPath(rows.Select(r => r.Path)); }
            catch (Exception ex) { CrashLog("读取标签失败：" + ex.Message); }
        }

        long tagsMs = sw.ElapsedMilliseconds;

        foreach (var r in rows)
        {
            var item = CreateAsset(r);
            if (tags.TryGetValue(r.Path, out var list)) item.SetTags(list);
            _all.Add(item);
        }

        long createMs = sw.ElapsedMilliseconds - tagsMs;
        FinishSetAssets(statOverride);

        Services.Log.Info("性能", $"set-assets 行数={rows.Count} 总 {sw.ElapsedMilliseconds} ms（标签 {tagsMs} / 建对象 {createMs}）");

        after?.Invoke();
    }

    /// <summary>「全部音檔」專用：直接沿用整庫共用清單，不再另建一份 42 萬筆卡片。</summary>
    private void SetSharedAssets()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _selection.Clear();
        _selected.Clear();
        _anchor = null;

        var items = GlobalSearchItems();
        long itemsMs = sw.ElapsedMilliseconds;
        FillAllFromShared(items);
        FinishSetAssets(null);

        Services.Log.Info("性能", $"set-shared-assets 行数={items.Count} 总 {sw.ElapsedMilliseconds} ms（取清單 {itemsMs}）");
    }

    /// <summary>卡片已放進 _all 之後的共同收尾：篩選排序、索引、右欄與統計。</summary>
    private void FinishSetAssets(string? statOverride)
    {
        _lastFilterText = "";
        _lastFilterResult = null;
        ApplyFilter();
        RebuildItemIndex();       // path → 卡片索引，补波形时用它直接定位
        if (_selected.Count == 0) ShowDetail(null);   // 换视图后右栏不该留着旧内容
        int missing = _all.Count(x => x.IsMissing);
        ContentStat.Text = statOverride ?? (missing > 0 ? $"{_all.Count} {Lang.T("个音效")} · {missing} {Lang.T("个丢失")}" : $"{_all.Count} {Lang.T("个音效")}");

        AssetScrollViewer?.ScrollToTop();

        if (_listMode && _listCols.Any(c => string.Equals(c.Id, "description", StringComparison.OrdinalIgnoreCase) && c.Visible))
            ScheduleVisibleMetaDescLoad();
    }
    /// <summary>建卡片所需的使用者資料；背景載入時傳快照，避免與 UI 執行緒同時存取字典。</summary>
    private readonly record struct AssetContext(
        IReadOnlyDictionary<string, UserAsset> Assets,
        IReadOnlyDictionary<string, (string Cat, string Sub, string Desc)> Meta,
        bool ShowUcsBadge,
        List<string> CleanupRules);

    private AssetItem CreateAsset(FileRow r)
        => CreateAsset(r, new AssetContext(_store.Assets, _meta, _store.ShowUcsBadge, _store.CleanupRules));

    private static AssetItem CreateAsset(FileRow r, in AssetContext ctx)
    {
        ctx.Assets.TryGetValue(r.Path, out var ua);

        string meta;
        if (!r.Ok) meta = Services.Lang.T("无法解析");
        else
        {
            string sr = r.SampleRate % 1000 == 0 ? $"{r.SampleRate / 1000}k" : $"{r.SampleRate / 1000.0:0.#}k";
            meta = $"{r.DurationMs / 1000.0:0.00}s · {sr} · {r.Bits}bit · {r.Channels}ch";
        }

        // B 批优化：UCS 優先使用手填 _meta → 資料庫快取 r.UcsCat → 最後才執行 Ucs.Classify（避免 43 萬筆重複辨識）
        var fileName = Path.GetFileName(r.Path);
        (string Cat, string Sub) ucs;
        bool hasMeta = ctx.Meta.TryGetValue(r.Path, out var m);
        if (hasMeta && m.Cat.Length > 0)
            ucs = (m.Cat, m.Sub);
        else if (!string.IsNullOrEmpty(r.UcsCat))
            ucs = (r.UcsCat, r.UcsSub ?? "");
        else
            ucs = Ucs.Classify(fileName);

        string ucsBadge = ctx.ShowUcsBadge
            && !string.IsNullOrEmpty(ucs.Cat)
            && !string.Equals(ucs.Cat, Ucs.Uncategorized, StringComparison.OrdinalIgnoreCase)
            ? (string.IsNullOrEmpty(ucs.Sub) ? ucs.Cat : $"{ucs.Cat}/{ucs.Sub}")
            : "";

        var userDesc = hasMeta ? m.Desc : "";
        bool hasMetaDesc = r.MetaDesc is not null || !string.IsNullOrEmpty(userDesc);

        return new AssetItem
        {
            Index = ParseIndex(r.Path),
            DisplayName = ParseDisplayName(r.Path, ctx.CleanupRules),
            FileName = fileName,
            FilePath = r.Path,
            DurationMs = r.DurationMs,
            SampleRate = r.SampleRate,
            Channels = r.Channels,
            Bits = r.Bits,
            SizeBytes = r.Size,
            Extension = AssetItem.InternShort(Path.GetExtension(r.Path).ToLowerInvariant()),
            IsMissing = r.Missing,
            MetaBase = meta,
            UcsBadgeText = ucsBadge,
            UcsCat = ucs.Cat,
            UcsSub = ucs.Sub,
            Description = !string.IsNullOrEmpty(userDesc) ? userDesc : (r.MetaDesc ?? ""),
            MetaDescLoaded = hasMetaDesc,
            Lufs = r.Lufs,
            PeakDb = r.PeakDb,
            EstKey = r.EstKey ?? "",
            StereoWidth = r.StereoWidth,
            AcousticVer = r.AcousticVer,
            Rating = ua?.Rating ?? 0,
            IsFavorite = ua?.Favorite ?? false,
            PeaksBytes = r.Peaks
        };
    }
    private void ShowEmpty()
    {
        // 删库后必须把旧内容清干净：否则文件夹卡片会残留在右边，和空状态叠在一起（v0.36 修）
        ClearAllViewPending();
        _subFolders.Clear();
        _view.ResetWith(Array.Empty<AssetItem>());
        _all.Clear();
        _selection.Clear();   // #51：模型也清，否则下次 Ctrl 点会带上旧视图的项
        _selected.Clear();
        _anchor = null;
        _currentFolder = null;

        ApplyContentLayout(true, false);
        ShowFirstRunEmpty();
        ContentTitle.Text = Lang.T("全部音效");      // 删光库后仍回到「全部音效」，不要停在旧标题
        ContentStat.Text = $"0 {Lang.T("个音效")}";
        CrumbBar.Children.Clear();
        UpdatePlayerHeader(null);

        SyncActiveTabTitle();
    }
    private Action? _emptyAction;

    private void ShowEmptyView(string title, string body, string glyph = "\uE8B7",
                              string? actionLabel = null, Action? action = null)
    {
        _emptyAction = action;

        if (EmptyViewActionBtn is not null)
        {
            EmptyViewActionBtn.Content = string.IsNullOrEmpty(actionLabel) ? "" : Lang.T(actionLabel);
            EmptyViewActionBtn.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        }

        // 必須走 SetText 更新原文快取：直接寫 .Text 會在下次 Lang.ApplyTo 時被還原成第一次記下的舊內容
        Lang.SetText(EmptyViewIcon, glyph);
        Lang.SetText(EmptyViewTitle, title);
        Lang.SetText(EmptyViewBody, body);
        EmptyView.Visibility = Visibility.Visible;
        EmptyState.Visibility = Visibility.Collapsed;
    }
    private void ReloadCurrentView(string root)
    {
        // 0 分頁空態：同步／重掃觸發的重載不得擅自開分頁，否則空白提示會被沖掉
        if (_viewKind == ViewKind.None) return;

        bool sameLib = string.Equals(_viewLibRoot, root, StringComparison.OrdinalIgnoreCase);
        if (!sameLib && !(_globalScope && IsSearchActive))
        {
            // 在其他庫進行重掃時，若正在搜尋中，仍須同步刷新側欄的命中色塊
            if (IsSearchActive) EnsureGlobalSearchHits(_activeSearchQuery);
            return;
        }
        if (IsSearchActive)
        {
            // 清單失效時留著目前結果，背景重建好再換上，不讓畫面先變空白
            if (ShouldLoadAllInBackground()) WaitForSearchData();
            else RefreshSearchView();
            return;
        }
        if (_searchMode) { LoadSearchView(); UpdateSearchStat(); return; }

        switch (_viewKind)
        {
            case ViewKind.Folder when _currentFolder is not null: OpenFolder(_currentFolder); break;
            case ViewKind.All: LoadAllView(); break;
            case ViewKind.Recent: LoadRecentView(); break;
            case ViewKind.Favorites: LoadFavoritesView(); break;
            case ViewKind.TagDetail when _currentTag is not null: OpenTag(_currentTag); break;
            case ViewKind.Tags: LoadTagsView(); break;
            case ViewKind.Groups: _viewSig = ""; ShowGroupsLanding(); break;
            case ViewKind.Ucs: LoadUcsView(_ucsCat, _ucsSub); break;
            default: if (_lib is not null) ShowLibrary(_lib.RootPath); break;
        }
    }

    /// <summary>以目前的關鍵字與範圍重新整理搜尋結果與左欄命中標記。</summary>
    private void RefreshSearchView()
    {
        InvalidateViewSig();
        if (_viewKind is not (ViewKind.Folder or ViewKind.Library or ViewKind.Collection or ViewKind.Favorites or ViewKind.Ucs))
        {
            // 全庫範圍：命中標記直接取用篩選結果，不必整庫比對兩次
            LoadSearchView();
            EnsureGlobalSearchHits(_activeSearchQuery, _lastFilterResult);
            UpdateSearchStat();
            return;
        }

        EnsureGlobalSearchHits(_activeSearchQuery);
        if (_viewKind == ViewKind.Folder && _currentFolder is not null) OpenFolder(_currentFolder, autoExpand: false);
        else if (_viewKind == ViewKind.Library && _lib is not null) ShowLibrary(_lib.RootPath);
        else if (_viewKind == ViewKind.Collection && _currentCollection is not null) LoadCollectionView(_currentCollection, _collectionDir);
        else if (_viewKind == ViewKind.Favorites) LoadFavoritesView();
        else if (_viewKind == ViewKind.Ucs) LoadUcsView(_ucsCat, _ucsSub);
        else { LoadSearchView(); UpdateSearchStat(); }
    }

    private void LoadCollectionView(Collection col, string? dir = null)
    {
        bool searching = IsSearchActive;
        string activeQ = searching ? _activeSearchQuery : "";
        if (!BeginView("coll|" + col.Id + "|" + (dir ?? "") + "|q:" + activeQ)) return;
        EnsureActiveTabForContent(col.Name);
        _viewKind = ViewKind.Collection;
        _currentCollection = col;
        _collectionDir = dir;
        _favoritesOnly = false;
        _currentFolder = null;
        _globalScope = true;                       // 群组跨库：面包屑里不该出现某一个库的名字
        _viewLibRoot = "*";

        var tree = CollectGroupTree(col);

        // 子群组 = 只挂一个文件夹、自己没有子群组 → 直接显示那个文件夹里的音效（v1.0.4.2 修正）
        // 之前还要求 Paths.Count == 0，导致"夹了一个散音效"的子群组又退回卡片视图，
        // 而那张卡片画的正是它自己（刀剑动作 › 刀剑动作），看起来就是"点了没变化"。
        if (string.IsNullOrEmpty(dir)
            && col.Folders.Count == 1
            && System.IO.Directory.Exists(col.Folders[0])
            && !_store.Collections.Any(x => string.Equals(x.ParentId, col.Id, StringComparison.OrdinalIgnoreCase)))
        {
            // 自己的散条目在子视图里也要带上（否则那一条会"消失"）
            LoadCollectionView(col, col.Folders[0]);
            return;
        }

        // ── 面包屑：群组 › 群组名 › 子文件夹（和目录一样，每段可点回上层）
        var trail = new List<(string Label, FolderItem? Target, Action? Act)>();
        if (searching)
            trail.Add((Lang.T("搜索") + $" “{activeQ}”", null, () => EnterGlobalSearch(activeQ, recordNav: true)));
        trail.Add((Lang.T("类别"), null, null));
        trail.Add((col.Name, null, () => LoadCollectionView(col)));
        if (!string.IsNullOrEmpty(dir))
            trail.Add((System.IO.Path.GetFileName(dir.TrimEnd('\\', '/')), null, null));
        ShowCrumbs(trail);

        if (searching)
        {
            EnsureGlobalSearchHits(activeQ);
            var memberSet = new HashSet<string>(tree.Paths, StringComparer.OrdinalIgnoreCase);
            var excludedSet = new HashSet<string>(tree.ExcludedPaths, StringComparer.OrdinalIgnoreCase);
            var folderList = tree.Folders;

            _subFolders.Clear();
            _all.Clear();
            _selection.Clear();
            _selected.Clear();
            _anchor = null;

            foreach (var a in _globalSearchHits)
            {
                if (excludedSet.Contains(a.FilePath)) continue;
                bool inScope = !string.IsNullOrEmpty(dir)
                    ? SearchHitFolders.IsUnderOrSame(a.FilePath, dir)
                    : (memberSet.Contains(a.FilePath) || folderList.Any(d => SearchHitFolders.IsUnderOrSame(a.FilePath, d)));
                if (inScope) _all.Add(a);
            }

            _lastFilterText = "";
            _lastFilterResult = null;
            ApplyFilter();
            RebuildItemIndex();
            if (_selected.Count == 0) ShowDetail(null);
            AssetScrollViewer?.ScrollToTop();

            string scopeName = string.IsNullOrEmpty(dir) ? col.Name : System.IO.Path.GetFileName(dir.TrimEnd('\\', '/'));
            ApplyContentLayout(showFolders: false, showAssets: true);
            ContentTitle.Text = $"{scopeName} · {activeQ}";
            ContentStat.Text = $"{Lang.T("在")}「{scopeName}」{Lang.T("中找到")} {_view.Count} {Lang.T("个结果")} · “{activeQ}”";
            if (_view.Count == 0)
                ShowScopedSearchEmpty(scopeName, activeQ);
            else
                HideEmptyViews();

            RecordFolderNav(isLibrary: false, libRoot: "", folderPath: dir ?? "", title: $"{scopeName} · {activeQ}", collectionId: col.Id, searchQuery: activeQ);
            SyncActiveTabFromView();
            return;
        }
        if (string.IsNullOrEmpty(dir))
        {
            // ① 群组根：把"整文件夹"条目当文件夹卡片显示（被包含的子目录不重复列）
            ContentTitle.Text = col.Name;

            var all = tree.Folders.Select(d => d.TrimEnd('\\', '/'))
                                  .Where(System.IO.Directory.Exists)
                                  .Distinct(StringComparer.OrdinalIgnoreCase)
                                  .ToList();

            var top = all.Where(d => !all.Any(o => !string.Equals(o, d, StringComparison.OrdinalIgnoreCase)
                                                     && IsUnder(d, o)))
                         .OrderBy(d => System.IO.Path.GetFileName(d), Services.NaturalComparer.Instance)
                         .ToList();

            FillGroupFolders(top);

            // 群组成员可能是动态挂载文件夹或单独加入路径；已在文件夹卡片下或被排除的不重复列出来
            var excludedRoot = new HashSet<string>(tree.ExcludedPaths, StringComparer.OrdinalIgnoreCase);
            var loosePaths = tree.Paths
                                 .Where(p => !excludedRoot.Contains(p)
                                             && !all.Any(d => IsUnder(p, d) || string.Equals(p, d, StringComparison.OrdinalIgnoreCase)))
                                 .ToList();
            var loose = _deep ? GroupFilesDeep(col, null) : _db?.FilesByPaths(loosePaths) ?? new List<FileRow>();

            ApplyContentLayout(showFolders: top.Count > 0, showAssets: loose.Count > 0);
            SetAssets(loose);

            ContentStat.Text = top.Count > 0
                ? (_deep ? $"{top.Count} {Lang.T("个文件夹")} · {loose.Count} {Lang.T("个音效")}" : $"{top.Count} {Lang.T("个文件夹")} · {loose.Count} {Lang.T("个单独加入的音效")}")
                : $"{loose.Count} {Lang.T("个音效")}";
        }
        else
        {
            // ② 进入了群组里的某个文件夹：动态挂载走索引 FilesInDir，散音档走纯内存索引
            ContentTitle.Text = System.IO.Path.GetFileName(dir.TrimEnd('\\', '/'));

            var dirIdx = GroupDirIndexOf(col);
            var subs = GetGroupSubDirs(col, dir);

            FillGroupFolders(subs);

            var excludedSet = new HashSet<string>(tree.ExcludedPaths, StringComparer.OrdinalIgnoreCase);
            var files = _deep ? GroupFilesDeep(col, dir) : new List<FileRow>();
            var seenFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool fullyMounted = tree.Folders.Any(f => GroupFolderResolver.IsUnderOrSame(dir, f));

            try
            {
                if (!_deep && fullyMounted && _db is not null)
                {
                    foreach (var row in _db.FilesInDir(dir))
                    {
                        if (!excludedSet.Contains(row.Path) && seenFilePaths.Add(row.Path))
                            files.Add(row);
                    }
                }

                var looseDirect = _deep ? new List<string>() : dirIdx.DirectFiles(dir)
                    .Where(p => !excludedSet.Contains(p) && !seenFilePaths.Contains(p))
                    .ToList();
                if (looseDirect.Count > 0 && _db is not null)
                {
                    foreach (var row in _db.FilesByPaths(looseDirect))
                    {
                        if (!excludedSet.Contains(row.Path) && seenFilePaths.Add(row.Path))
                            files.Add(row);
                    }
                }
            }
            catch (Exception ex) { CrashLog("读取群组文件夹失败：" + ex); }

            if (Environment.GetEnvironmentVariable("SV_GROUP_LOG") == "1")
                Services.Log.Info("群组", $"视图 群组={col.Name} dir={System.IO.Path.GetFileName(dir)} 显示={files.Count}");

            ApplyContentLayout(showFolders: subs.Count > 0, showAssets: true);
            SetAssets(files);
            ContentStat.Text = subs.Count > 0 ? $"{subs.Count} {Lang.T("个文件夹")} · {files.Count} {Lang.T("个音效")}" : $"{files.Count} {Lang.T("个音效")}";
        }

        ApplyCollectionUcsFilterToView();   // 4.12 尾巴：群组内只看某个 UCS 分类
        if (_all.Count == 0 && _subFolders.Count == 0)
            ShowEmptyView("这个类别还是空的", "选中音效或整个文件夹，右键「加入到类别」或「整个文件夹加入类别…」。", "\uE8B7");
        else
            HideEmptyViews();
        if (!string.IsNullOrWhiteSpace(dir))
            RecordFolderNav(isLibrary: false, libRoot: "", folderPath: dir, title: System.IO.Path.GetFileName(dir.TrimEnd('\\', '/')), collectionId: col.Id);
        else
            RefreshNavButtons();
    }

    /// <summary>把一组目录变成文件夹卡片（缩略色按名字分配，和目录那边观感一致）。</summary>
    private void FillGroupFolders(List<string> dirs)
    {
        _subFolders.Clear();
        int i = 0;

        // 卡片上的数字 = 群组里动态挂载 + 散条目的有效音档数（与左栏完全一致）
        foreach (var d in dirs)
        {
            int count = _currentCollection is null ? 0 : CountGroupDir(_currentCollection, d);

            // v1.0.4.2：卡片颜色必须和左栏那个圆点一致 —— 先找"指向这个文件夹的子群组"的颜色，
            // 再退回文件夹自己的颜色表，都没设就和目录区一样轮替配色。
            var owner = _currentCollection is null ? null :
                _store.Collections.FirstOrDefault(c =>
                    string.Equals(c.ParentId, _currentCollection.Id, StringComparison.OrdinalIgnoreCase) &&
                    c.Folders.Any(x => string.Equals(x, d, StringComparison.OrdinalIgnoreCase)));

            var brush = !string.IsNullOrWhiteSpace(owner?.Color)
                ? BrushOf(owner!.Color, TryBrush("Accent") ?? System.Windows.Media.Brushes.Gray)
                : FolderBrushAuto(d, i);

            _subFolders.Add(new FolderItem
            {
                Name = System.IO.Path.GetFileName(d.TrimEnd('\\', '/')),
                Path = d,
                ThumbBrush = brush,
                FileCount = count
            });
            i++;
        }
    }
    private void LoadSearchView()
    {
        InvalidateViewSig();
        if (_libs.Count == 0)
        {
            // 空库也要把视图状态切过去，否则会留着上一个视图的标题/内容
            _viewKind = ViewKind.All;
            _favoritesOnly = false;
            _currentFolder = null;
            _currentCollection = null;
            ContentTitle.Text = Lang.T("全部音效");
            ContentStat.Text = $"0 {Lang.T("个音效")}";
            CrumbBar.Children.Clear();
            ShowFirstRunEmpty();
            SyncActiveTabTitle();
            return;
        }

        ContentTitle.Text = Lang.T("搜索");
        _viewKind = ViewKind.All;
        _currentFolder = null;
        _currentCollection = null;
        _collectionDir = null;
        _globalScope = true;                  // 搜索跨库：多库时不至于只搜到一个库
        _viewLibRoot = "*";
        ApplyContentLayout(false, true);

        string qLabel = !string.IsNullOrWhiteSpace(_activeSearchQuery) ? $"搜索 “{_activeSearchQuery}”" : "搜索";
        var trail = _globalScope ? new List<(string Label, FolderItem? Target, Action? Act)>() : TrailFor(null);
        trail.Add((qLabel, null, null));
        ShowCrumbs(trail);

        if (IsSearchActive && ShouldLoadAllInBackground())
        {
            WaitForSearchData();
            ClearListForLoading();
            ShowSearchLoading();
            return;
        }
        _searchWaiting = false;

        // P3：整库卡片只建一次（换库或数据变了才重建），再次搜索是 0 成本
        var items = SearchItems();

        _selection.Clear();
        _selected.Clear();
        _anchor = null;
        FillAllFromShared(items);

        _lastFilterText = "";
        _lastFilterResult = null;
        var swPost = System.Diagnostics.Stopwatch.StartNew();
        ApplyFilter();
    }

    private void UpdateSearchStat()
    {
        if (!_searchMode) return;
        if (_searchWaiting && _view.Count == 0) { ShowSearchLoading(); return; }

        string q = !string.IsNullOrWhiteSpace(_activeSearchQuery) ? _activeSearchQuery : SearchBox.Text.Trim();
        int hits = _view.Count - (_showRelated ? _relatedCount : 0);
        if (hits < 0) hits = 0;

        ContentStat.Text = _relatedCount > 0
            ? $"{_view.Count} {Lang.T("个结果")} · “{q}”（{Lang.T("命中")} {hits} · {Lang.T("可能相关")} {_relatedCount}）"
            : $"{_view.Count} {Lang.T("个结果")} · “{q}”";

        if (RelatedChip is not null && RelatedChipText is not null)
        {
            RelatedChip.Visibility = _relatedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            RelatedChipText.Text = _showRelated ? Lang.T("隐藏可能相关") : $"{Lang.T("显示可能相关")} {_relatedCount} {Lang.T("条")}";
        }

        if (_view.Count == 0)
            ShowEmptyView("没有找到匹配的音效", "换个关键词，或者用 #标签 / star:>=4 / dur:<2s 这类过滤语法。", "\uE721",
                "清空搜索", () => ExitSearchFromUserClear());
        else
            HideEmptyViews();
    }

    /// <summary>4.1：显示 / 隐藏「可能相关」那一段。</summary>
    private void RelatedChip_Click(object sender, RoutedEventArgs e)
    {
        _showRelated = !_showRelated;
        var swPost = System.Diagnostics.Stopwatch.StartNew();
        ApplyFilter();
        UpdateSearchStat();
        e.Handled = true;
    }
    private void ApplyFilter()
    {
        if (_view is null) return;

        // #51：过滤/排序逻辑搬进 SearchViewModel（可单测），这里只负责取数据和塞列表
        string curText = _searchMode
            ? (!string.IsNullOrWhiteSpace(_activeSearchQuery) ? _activeSearchQuery : SearchBox.Text.Trim())
            : "";

        _search.FavoritesOnly = _favoritesOnly;
        _search.SortMode = _sortMode;
        _search.SortColumn = _sortColumn;
        _search.SortDescending = _sortDesc;
        _search.PreserveOrder = _viewKind == ViewKind.Similar && _preserveSimilarOrder;
        _search.RelevanceSort = _store.SearchRelevanceSort;
        _search.SetText(curText);
        UpdateRelevanceSortPillVisibility();

        static bool HasQueryOperator(string s) =>
            s.Contains('"') || s.Contains(" OR ", StringComparison.Ordinal) || s.StartsWith('-') || s.Contains(" -", StringComparison.Ordinal);

        // P3 增量：只是多打了几个字、排序和收藏没变且无引号/OR/排除运算子 → 在上一批结果里再筛，不用扫全库
        bool sameShape = _lastFilterResult is not null
                         && _lastFilterSort == (int)_sortMode
                         && string.Equals(_lastFilterSortCol, _sortColumn, StringComparison.OrdinalIgnoreCase)
                         && _lastFilterDesc == _sortDesc && _lastFilterFav == _favoritesOnly && _lastFilterRel == _store.SearchRelevanceSort;
        bool extends = sameShape && _lastFilterText.Length > 0
                       && !HasQueryOperator(_lastFilterText) && !HasQueryOperator(curText)
                       && curText.StartsWith(_lastFilterText, StringComparison.OrdinalIgnoreCase);

        var source = extends ? (IEnumerable<AssetItem>)_lastFilterResult! : _all;
        var swApply = System.Diagnostics.Stopwatch.StartNew();
        List<AssetItem> filtered;
        using (Dispatcher.DisableProcessing())      // 等待平行比對期間不處理視窗訊息，避免重入
            filtered = TakePreparedSort(curText) ?? _search.Apply(source);

        _lastFilterText = curText;
        _lastFilterResult = filtered;
        _lastFilterSort = (int)_sortMode;
        _lastFilterSortCol = _sortColumn;
        _lastFilterDesc = _sortDesc;
        _lastFilterFav = _favoritesOnly;
        _lastFilterRel = _store.SearchRelevanceSort;

        // 4.1：字面命中之外再补一截「可能相关」——僅限「全庫搜尋」模式，限縮在資料夾/群組內時不混入外部項目
        int relatedCount = 0;
        var query = curText;
        bool allowRelated = _searchMode && _viewKind == ViewKind.All && _currentFolder is null && _currentCollection is null && query.Length >= 1;

        if (_lastRelatedItems.Count > 0)
        {
            foreach (var prev in _lastRelatedItems) prev.IsRelatedHint = false;
            _lastRelatedItems.Clear();
        }

        if (allowRelated)
        {
            var have = new HashSet<string>(filtered.Select(x => x.FilePath), StringComparer.OrdinalIgnoreCase);
            var extras = new List<AssetItem>();

            // ① 概念扩展：中文概念 → 英文关键词组（無配置比對，避免對 43 萬筆逐筆分配字串）
            char[] seps = { ' ', '\t' };
            var words = query.Split(seps, StringSplitOptions.RemoveEmptyEntries)
                             .Where(w => !w.Contains(':') && !w.StartsWith("#"))
                             .ToList();

            var conceptKeywords = Services.Concepts.KeywordsFor(words);

            if (conceptKeywords.Count > 0)
            {
                foreach (var a in _all)
                {
                    if (have.Contains(a.FilePath)) continue;

                    bool matched = false;
                    for (int ki = 0; ki < conceptKeywords.Count && !matched; ki++)
                    {
                        var kw = conceptKeywords[ki];
                        if (a.DisplayName.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            matched = true;
                            break;
                        }
                        var tags = a.Tags;
                        for (int ti = 0; ti < tags.Count; ti++)
                        {
                            if (tags[ti].IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                matched = true;
                                break;
                            }
                        }
                    }

                    if (matched)
                    {
                        extras.Add(a);
                        have.Add(a.FilePath);
                        if (extras.Count >= 80) break;
                    }
                }
            }

            // 本地模糊补充（只在字面命中很少时才补；FuzzyMatch 已改为零配置上界剪枝，全量扫描不截断确保品质零折损）
            if (filtered.Count <= 2 && query.Length >= 2)
            {
                foreach (var a in Services.FuzzyMatch.Pick(query, _all, have))
                {
                    if (have.Contains(a.FilePath)) continue;
                    extras.Add(a);
                    have.Add(a.FilePath);
                }
            }

            foreach (var x in extras) x.IsRelatedHint = true;
            _lastRelatedItems.AddRange(extras);
            relatedCount = extras.Count;

            if (_showRelated && extras.Count > 0)
                filtered = filtered.Concat(extras).ToList();
        }

        _fuzzyCount = relatedCount;
        _relatedCount = relatedCount;
        if (!allowRelated && RelatedChip is not null)
            RelatedChip.Visibility = Visibility.Collapsed;

        long applyMs = swApply.ElapsedMilliseconds;
        swApply.Restart();
        _view.ResetWith(filtered);
        ScheduleVisiblePeaksLoad(immediate: true);
        long viewMs = swApply.ElapsedMilliseconds;
        if (_all.Count > 2000) Services.Log.Info("性能", $"apply-filter 输入={_all.Count} 筛选排序={applyMs} ms 塞列表={viewMs} ms");

        // v1.0.4：没有内容时把右下角那颗浮动导航收起来，别压在空态上
        if (NavFloat is not null)
            NavFloat.Visibility = _view.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // 诊断：SV_GRIP_LOG=1 时，视图换完把每行的名称列宽/手柄横向位置记一笔
        if (Environment.GetEnvironmentVariable("SV_GRIP_LOG") == "1")
            Dispatcher.BeginInvoke(new Action(LogGripRows), System.Windows.Threading.DispatcherPriority.Loaded);

        // v1.0.4：视图变了，页签标题跟着变
        SyncActiveTabFromView();

        // 有内容却一条都没筛出来 → 告诉用户是"搜索没命中"，而不是让他盯着空屏
        if (_view.Count == 0 && _all.Count > 0)
            ShowEmptyView("没有匹配的音效", "换个关键词试试；把搜索框里的字删掉就能看到全部。\n也支持过滤语法：#标签、star:>=4、dur:<2s、sr:>48k、ch:2、type:wav、ucs:AIR（点搜索框里的「?」看说明）。", "\uE721",
                "清空搜索", () => ExitSearchFromUserClear());
        else if (_view.Count > 0)
            HideEmptyViews();
    }
    private void LoadTagsView()
    {
        EnsureActiveTabForContent("标签");
        ClearSearch();
        _globalScope = true;
        _viewKind = ViewKind.Tags;
        _favoritesOnly = false;
        _currentFolder = null;

        ContentTitle.Text = Lang.T("标签");
        _viewLibRoot = "*";
        ApplyContentLayout(false, false, showTags: true);

        var trail = _globalScope ? new List<(string Label, FolderItem? Target, Action? Act)>() : TrailFor(null);
        trail.Add((Lang.T("标签"), null, null));
        ShowCrumbs(trail);

        ClearSidebarSelection();
        RefreshTagPage();
    }
    
}





public partial class MainWindow
{
    private void EmptyViewAction_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var act = _emptyAction;
        HideEmptyViews();
        act?.Invoke();
    }

    private void ToastUndo_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;

        var act = _toastUndo;
        _toastUndo = null;

        if (ToastUndo is not null) ToastUndo.Visibility = System.Windows.Visibility.Collapsed;

        act?.Invoke();
    }
}
