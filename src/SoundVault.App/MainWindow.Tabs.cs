using System;
using System.IO;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// v1.0.4：中间顶部的浏览器式页签。
///
/// 规则（owner 定）：
/// - 默认一个页签；点 ＋ 或右键「在新标签页打开」才多开；
/// - 關掉最後一個 → 進入 0 分頁空態（ShowNoTabEmptyView），視窗不關；
/// - 最多 20 个；
/// - 重启后恢复全部页签和当前页签；
/// - 每个页签记住：视图地址、搜索词、排序，以及**本次运行内**的滚动位置和选中项。
/// </summary>
public partial class MainWindow
{
    private const int MaxTabs = 20;

    private readonly List<ViewTab> _tabs = new();
    private readonly ObservableCollection<TabRow> _tabRows = new();
    private int _activeTab = -1;

    /// <summary>页签的滚动/选中现场（只在这次运行内有效，不写盘）。</summary>
    private readonly Dictionary<string, (double Offset, List<string> Selected)> _tabMemory = new();

    /// <summary>页签列表绑定的行（标题 + 是否选中）。</summary>
    public sealed class TabRow : INotifyPropertyChanged
    {
        private string _title = "";
        private bool _isActive;

        public string Id { get; init; } = "";

        public string Title
        {
            get => _title;
            set { _title = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title))); }
        }

        public bool IsActive
        {
            get => _isActive;
            set { _isActive = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive))); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    // ── 初始化 / 持久化 ────────────────────────────────────────
    private void InitTabs()
    {
        _tabs.Clear();
        _tabMemory.Clear();

        foreach (var t in _store.Tabs.Take(MaxTabs))
            _tabs.Add(t.Clone());

        TabStrip.ItemsSource = _tabRows;
        if (_tabs.Count == 0)
        {
            _activeTab = -1;
            RefreshTabRows();
            ShowNoTabEmptyView();
            return;
        }

        _activeTab = Math.Clamp(_store.ActiveTab, 0, _tabs.Count - 1);
        RefreshTabRows();
        ApplyTab(_tabs[_activeTab], remember: false);
    }

    /// <summary>若目前處於 0 分頁狀態，自動建立一個新分頁作為目前活動分頁。</summary>
    private bool EnsureActiveTabForContent(string? initialTitle = null)
    {
        if (_tabs.Count > 0 && _activeTab >= 0 && _activeTab < _tabs.Count)
            return false;

        var tab = new ViewTab
        {
            Title = string.IsNullOrWhiteSpace(initialTitle) ? Lang.T("目录") : initialTitle,
            Kind = "all"
        };
        _tabs.Add(tab);
        _activeTab = _tabs.Count - 1;
        RefreshTabRows();
        return true;
    }

    /// <summary>無任何分頁時的中央空白提示畫面。</summary>
    private void ShowNoTabEmptyView()
    {
        InvalidateViewSig();
        ClearSearch();
        HideAiResultBar();

        _viewKind = ViewKind.None;
        _currentFolder = null;
        _currentCollection = null;
        _collectionDir = null;
        _currentFavFolder = null;
        _favoritesOnly = false;
        _globalScope = false;
        _viewLibRoot = "";

        _all.Clear();
        _view.ResetWith(Array.Empty<AssetItem>());
        _subFolders.Clear();
        _selection.Clear();
        _selected.Clear();
        _anchor = null;

        if (CrumbBar is not null) CrumbBar.Children.Clear();
        if (ContentTitle is not null) ContentTitle.Text = "";
        if (ContentStat is not null) ContentStat.Text = "";
        ClearSidebarSelection();
        ApplyContentLayout(showFolders: false, showAssets: false);
        ShowEmptyView(
            "目前无选取任何库",
            "点选左侧目录、收藏、类别或 UCS 中的任意项目，即可开启新分页浏览。",
            "\uE8B7");
        Dispatcher.BeginInvoke(new Action(UpdateContentTabLine), DispatcherPriority.Loaded);
    }

    /// <summary>把当前视图写进正在使用的那个页签（切走 / 关闭 / 退出前都调一次）。</summary>
    private void CaptureActiveTab()
    {
        if (_activeTab < 0 || _activeTab >= _tabs.Count) return;

        var t = _tabs[_activeTab];
        t.Kind = _viewKind switch
        {
            ViewKind.All => "all",
            ViewKind.Recent => "recent",
            ViewKind.Favorites => "favorites",
            ViewKind.Tags or ViewKind.TagDetail => "tags",
            ViewKind.Collection => "collection",
            ViewKind.Folder => "folder",
            ViewKind.Ucs => "ucs",
            ViewKind.Similar => "similar",
            _ => "library"
        };

        t.LibRoot = _viewLibRoot == "*" ? "" : _viewLibRoot;
        t.FolderPath = _currentFolder?.Path ?? "";

        // 文件夹视图若是"全局作用域"打开的（_viewLibRoot="*"），按路径反推库根，
        // 否则恢复时 ShowLibrary("") 失败会直接掉到"全部音效"
        if (t.Kind == "folder" && t.LibRoot.Length == 0 && t.FolderPath.Length > 0)
            t.LibRoot = LibraryRootOfPath(t.FolderPath);

        if (t.Kind == "similar")
        {
            t.SimilarTo = _similarAnchor;
            t.SimilarPaths = string.Join("|", _similarOrder.Take(300));
        }
        else
        {
            t.SimilarTo = "";
            t.SimilarPaths = "";
        }
        t.CollectionId = _currentCollection?.Id ?? "";
        bool searching = IsSearchActive;
        bool isGlobalSearch = searching && _viewKind == ViewKind.All && _currentFolder is null && _currentCollection is null;
        if (isGlobalSearch)
        {
            t.Kind = "search";
            t.Query = _activeSearchQuery;
            t.SearchQuery = _activeSearchQuery;
            t.Title = ShortLabel(_activeSearchQuery, 24);
        }
        else
        {
            t.SearchQuery = searching ? _activeSearchQuery : "";
            if (t.Kind == "ucs")
                t.Query = _ucsCat.Length == 0 ? "" : (_ucsSubSet ? _ucsCat + "|" + _ucsSub : _ucsCat);
            else
                t.Query = "";
            if (!string.IsNullOrWhiteSpace(ContentTitle?.Text))
                t.Title = ContentTitle.Text.Trim();
        }
        t.SortMode = (int)_sortMode;
        t.SortDesc = _sortDesc;

        // 本次运行内的现场
        double off = AssetScrollViewer?.VerticalOffset ?? 0;
        var sel = _selected.Select(a => a.FilePath).ToList();
        if (_view.Count > 0 || !(_allViewPending || _searchWaiting)) _tabMemory[t.Id] = (off, sel);     // 還在載入：別用空畫面蓋掉上次的現場
    }

    /// <summary>把当前视图标题同步到活动页签（侧栏切 群组/UCS/收藏 时用，避免页签标题停在旧库名）。</summary>
    private void SyncActiveTabTitle()
    {
        if (_activeTab < 0 || _activeTab >= _tabs.Count || _activeTab >= _tabRows.Count) return;

        var title = (ContentTitle?.Text ?? "").Trim();
        if (title.Length == 0) return;

        _tabs[_activeTab].Title = title;

        if (_tabRows[_activeTab].Title != title) _tabRows[_activeTab].Title = title;
    }
    private void SaveTabs()
    {
        _store.Tabs = _tabs.Select(t => t.Clone()).ToList();
        _store.ActiveTab = _activeTab;
        _store.Save();
    }

    private void RefreshTabRows()
    {
        _tabRows.Clear();
        for (int i = 0; i < _tabs.Count; i++)
        {
            _tabRows.Add(new TabRow
            {
                Id = _tabs[i].Id,
                Title = string.IsNullOrWhiteSpace(_tabs[i].Title) ? "目录" : _tabs[i].Title,
                IsActive = i == _activeTab
            });
        }

        // 布局跑完再量当前页签的位置，给底线的"断口"定位
        Dispatcher.BeginInvoke(new Action(UpdateContentTabLine), DispatcherPriority.Loaded);
    }

    // ── 切换 / 新建 / 关闭 ────────────────────────────────────
    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        // 点哪个页签，键盘焦点就落在它身上 —— 焦点环（照抄 Btn.Base 的 ring）靠这个亮
        (sender as UIElement)?.Focus();

        if ((sender as FrameworkElement)?.DataContext is not TabRow row) return;
        int i = _tabs.FindIndex(t => t.Id == row.Id);
        if (i < 0) return;

        if (i == _activeTab)
        {
            e.Handled = true;
            return;
        }

        e.Handled = true;
        CaptureActiveTab();
        _activeTab = i;
        ApplyTab(_tabs[i]);

        // 只更新既有行的选中标记，**不要重建** _tabRows：
        // 一重建，刚点的那个 Button 就被销毁，键盘焦点随之丢失，焦点环立刻消失（只在按住时出现）。
        for (int k = 0; k < _tabRows.Count && k < _tabs.Count; k++)
            _tabRows[k].IsActive = k == _activeTab;

        Dispatcher.BeginInvoke(new Action(UpdateContentTabLine), DispatcherPriority.Loaded);
        SaveTabs();

        // 兜底：把焦点重新落到当前页签的按钮上
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var hit = _tabRows.Count > _activeTab ? _tabRows[_activeTab] : null;
            if (hit is null || TabStrip is null) return;

            foreach (var b in FindVisualChildren<Button>(TabStrip))
            {
                if (ReferenceEquals(b.DataContext, hit)) { b.Focus(); break; }
            }
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>在可视树里找某一类元素（页签条按 DataContext 定位按钮用）。</summary>
    private static System.Collections.Generic.IEnumerable<T> FindVisualChildren<T>(DependencyObject? root)
        where T : DependencyObject
    {
        if (root is null) yield break;

        int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);

        for (int i = 0; i < n; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);

            if (child is T hit) yield return hit;

            foreach (var deep in FindVisualChildren<T>(child)) yield return deep;
        }
    }

    private void TabClose_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not TabRow row) return;
        CloseTab(_tabs.FindIndex(t => t.Id == row.Id));
    }

    private void CloseTab(int index)
    {
        if (index < 0 || index >= _tabs.Count) return;

        var closing = _tabs[index];
        _tabMemory.Remove(closing.Id);
        _aiTextTabPayloads.Remove(closing.Id);
        _aiSimilarTabPayloads.Remove(closing.Id);
        _tabs.RemoveAt(index);

        if (_tabs.Count == 0)
        {
            _activeTab = -1;
            ShowNoTabEmptyView();
        }
        else
        {
            if (_activeTab > index) _activeTab--;
            else if (_activeTab == index) _activeTab = Math.Clamp(index, 0, _tabs.Count - 1);

            ApplyTab(_tabs[_activeTab], remember: false);
        }

        RefreshTabRows();
        SaveTabs();
    }

    private void TabNew_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        OpenViewInNewTab(new ViewTab { Title = Lang.T("全部音档"), Kind = "all" });
    }

    /// <summary>按给定地址开一个新页签并切过去（超过上限就复用最后一个）。</summary>
    /// <summary>按文件夹路径反推它属于哪个库（取最长前缀匹配）。</summary>
    private string LibraryRootOfPath(string folderPath)
    {
        return ExportNames.OwnerRoot(folderPath, _libs.Keys);
    }

    /// <summary>音檔所屬音效庫的名稱；不在任何庫裡時為空字串。</summary>
    private string LibraryNameOf(AssetItem a) =>
        _libs.TryGetValue(LibraryRootOfPath(a.FilePath), out var lib) ? lib.Name : "";

    private void OpenViewInNewTab(ViewTab state)
    {
        CaptureActiveTab();

        if (_tabs.Count >= MaxTabs)
        {
            _activeTab = _tabs.Count - 1;
            _tabs[_activeTab] = state.Clone();
        }
        else
        {
            _tabs.Add(state.Clone());
        // 诊断（SV_TABS_LOG=1）：页签数量/标题
        if (Environment.GetEnvironmentVariable("SV_TABS_LOG") == "1")
            Services.Log.Info("页签追踪", "新增后 数=" + _tabs.Count + " 标题=" + string.Join(" / ", _tabs.Select(x => x.Title)));
            _activeTab = _tabs.Count - 1;
        }

        ApplyTab(_tabs[_activeTab], remember: false);
        RefreshTabRows();
        SaveTabs();
    }

    /// <summary>為「找相似」建立並切入新分頁（不立即載入內容，由呼叫端填入相似結果）。</summary>
    private void PrepareNewSimilarTab(string title)
    {
        CaptureActiveTab();
        var next = new ViewTab { Title = title, Kind = "similar" };
        if (_tabs.Count >= MaxTabs)
        {
            _activeTab = _tabs.Count - 1;
            _tabs[_activeTab] = next;
        }
        else
        {
            _tabs.Add(next);
            _activeTab = _tabs.Count - 1;
        }
        InvalidateViewSig();
        RefreshTabRows();
    }

    /// <summary>右键文件夹 → 在新标签页打开。</summary>
    private void OpenFolderInNewTab(FolderItem folder)
    {
        OpenViewInNewTab(new ViewTab
        {
            Title = folder.Name,
            Kind = "folder",
            FolderPath = folder.Path,
            LibRoot = LibraryOf(folder)?.RootPath ?? ""
        });
    }

    // ── 应用一个页签的地址 ───────────────────────────────────
    private void ApplyTab(ViewTab t, bool remember = true)
    {
        if (t is null) return;

        // **强制重载**：切页签就是"按地址重新加载一次"。
        // 少了这一步会踩 BeginView 的去重：相似页签不写 _viewSig，于是从相似切回同一个库/文件夹时，
        // BeginView 认为"已经在显示它"直接返回 false → 界面停在相似内容上（owner 报的那个 bug）。
        InvalidateViewSig();

        // 切分頁還原時抑制寫入瀏覽歷史，避免只是點頁簽列就污染上一頁／下一頁
        bool prevNavSuppress = _navSuppress;
        _navSuppress = true;

        // 還原此頁簽的搜尋關鍵字（舊版 Kind == "search" 亦相容讀 Query）
        string tabQuery = !string.IsNullOrWhiteSpace(t.SearchQuery)
            ? t.SearchQuery.Trim()
            : (t.Kind == "search" ? (t.Query ?? "").Trim() : "");

        if (tabQuery.Length > 0)
        {
            _searchMode = true;
            _activeSearchQuery = tabQuery;
            if (SearchBox is not null)
            {
                _suppressSearch = true;
                try { SearchBox.Text = tabQuery; }
                finally { _suppressSearch = false; }
                UpdateSearchAffordances();
            }
            if (SaveSearchPill is not null) SaveSearchPill.Visibility = Visibility.Visible;
            // 全庫搜尋分頁會在下方 LoadSearchView 後直接以 _lastFilterResult 建命中表，避免重掃兩次
            if (t.Kind != "search") EnsureGlobalSearchHits(tabQuery);
        }
        else
        {
            ClearSearch();
        }

        // 先套用排序狀態，避免 switch 載入完成後再重跑一次 ApplyFilter()
        if (t.Kind != "similar" && t.SortMode is >= 0 and <= 3)
        {
            _sortMode = t.SortMode;
            _sortDesc = t.SortDesc;
            UpdateSortLabel();
        }

        try
        {
            switch (t.Kind)
            {
                case "all": LoadAllView(); break;
                case "recent": LoadRecentView(); break;
                case "played": LoadPlayedView(); break;
                case "favorites": LoadFavoritesView(); break;
                case "tags": LoadTagsView(); break;
                case "ucs":
                    {
                        var q = t.Query ?? "";
                        int bar = q.IndexOf('|');
                        string cat = bar < 0 ? q : q[..bar];
                        string? sub = bar < 0 ? null : q[(bar + 1)..];
                        LoadUcsView(cat, sub);
                        BuildUcsTree();
                        break;
                    }
                case "collection":
                    if (FindCollection(t.CollectionId) is { } col) LoadCollectionView(col);
                    else LoadAllView();
                    break;

                case "similar":
                    if (_aiTextTabPayloads.TryGetValue(t.Id, out var aiPayload))
                    {
                        RememberAiContext(AiQueryContext.FromText(aiPayload.Query));
                        ApplyAiTextPayload(aiPayload, recordNav: false);
                    }
                    else if (_aiSimilarTabPayloads.TryGetValue(t.Id, out var simPayload))
                    {
                        ApplyAiSimilarPayload(simPayload, openInNewTab: false, anchorFallbackRow: null, recordNav: false);
                    }
                    else
                    {
                        LoadSimilarView(t.SimilarTo,
                            (t.SimilarPaths ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries).ToList(),
                            string.IsNullOrWhiteSpace(t.Title) ? "相似音效" : t.Title);
                    }
                    break;

                case "search":
                    // 全庫搜尋頁簽：關鍵字已還原並同步左側欄色塊，直接載入全庫搜尋結果
                    _viewKind = ViewKind.All;
                    _currentFolder = null;
                    _currentCollection = null;
                    _collectionDir = null;
                    LoadSearchView();
                    EnsureGlobalSearchHits(tabQuery, _lastFilterResult);
                    UpdateSearchStat();
                    ClearSidebarSelection();
                    if (SaveSearchPill is not null) SaveSearchPill.Visibility = Visibility.Visible;
                    break;

                case "folder":
                    {
                        bool trace = Environment.GetEnvironmentVariable("SV_TABS_LOG") == "1";
                        bool done = false;

                        if (trace)
                            Services.Log.Info("页签追踪",
                                $"恢复文件夹 kind={t.Kind} lib={t.LibRoot} path={t.FolderPath} 存在={Directory.Exists(t.FolderPath)}");

                        // ① 直接解析目標資料夾節點（不清空搜尋條件，支援搜尋限縮分頁還原）
                        if (!string.IsNullOrEmpty(t.FolderPath))
                        {
                            try
                            {
                                var resolved = ResolveFolderNodeForPath(t.FolderPath, isFile: false);
                                if (resolved is not null)
                                {
                                    if (resolved.IsLibrary) ShowLibrary(resolved.Path);
                                    else OpenFolder(resolved, autoExpand: false);
                                    done = true;
                                }
                            }
                            catch (Exception ex) { Services.Log.Warn("页签追踪", "按路径下钻失败", ex); }
                        }

                        // ② 退一步用树节点
                        if (!done && TryFindFolder(t.FolderPath) is { } found)
                        {
                            try
                            {
                                if (found.IsLibrary) ShowLibrary(found.Path);
                                else OpenFolder(found, autoExpand: false);
                                done = true;
                            }
                            catch (Exception ex) { Services.Log.Warn("页签追踪", "按节点打开失败", ex); }
                        }

                        // ③ 再退一步：只回到库根
                        if (!done && !string.IsNullOrEmpty(t.LibRoot)) { ShowLibrary(t.LibRoot); done = true; }
                        if (!done) LoadAllView();

                        if (trace)
                            Services.Log.Info("页签追踪", $"恢复文件夹结果 done={done} 现在 kind={_viewKind} 标题={ContentTitle?.Text}");

                        break;
                    }

                default:
                    if (!string.IsNullOrEmpty(t.LibRoot)) ShowLibrary(t.LibRoot);
                    else LoadAllView();
                    break;
            }

            // 自检：说好要显示文件夹，结果不是文件夹 → 说明恢复失败，别让界面停在旧视图上
            if (t.Kind == "folder" && _viewKind != ViewKind.Folder)
            {
                Services.Log.Warn("页签追踪", $"文件夹页签没恢复成功（现在 kind={_viewKind} path={t.FolderPath}），退回全部音效");
                LoadAllView();
            }

            if (!remember) return;

            // 本次运行内的现场：滚动位置 + 选中项
            if (_tabMemory.TryGetValue(t.Id, out var mem))
            {
                Dispatcher.BeginInvoke(new Action(() => RunWhenAllViewReady(() => RestoreScene(mem.Offset, mem.Selected))),
                    DispatcherPriority.Background);
            }
        }
        catch (Exception ex)
        {
            CrashLog("切换页签失败：" + ex);
            ShowToast("这个页签打不开了，已回到全部音效");
            LoadAllView();
        }
        finally
        {
            _navSuppress = prevNavSuppress;
            RefreshNavButtons();
        }
    }

    /// <summary>還原捲動位置與選取（切回分頁，或背景重建清單換上之後）。</summary>
    private void RestoreScene(double offset, List<string> selected)
    {
        try
        {
            AssetScrollViewer?.UpdateLayout();
            AssetScrollViewer?.ScrollToVerticalOffset(offset);
            if (selected.Count == 0) return;

            var hit = _all.Where(a => selected.Contains(a.FilePath, StringComparer.OrdinalIgnoreCase)).ToList();
            if (hit.Count == 0) return;

            bool prevSuppress = _navSuppress;
            _navSuppress = true;
            try
            {
                _selection.SelectOnly(hit[0]);
                foreach (var extra in hit.Skip(1)) _selection.Add(extra);
                ApplySelection();
            }
            finally { _navSuppress = prevSuppress; }
        }
        catch { }
    }

    /// <summary>视图换了之后，把页签标题同步成当前视图的名字（像浏览器标签页那样）。</summary>
    private void SyncActiveTabFromView()
    {
        try
        {
            if (_viewKind == ViewKind.None) return;
            bool created = EnsureActiveTabForContent();
            if (_activeTab < 0 || _activeTab >= _tabs.Count || _activeTab >= _tabRows.Count) return;

            // v1.0.4：标题和地址必须同时写，否则会出现"标题是 A、内容是 B"（导入库时最明显）
            var snap = SnapshotView();

            _tabs[_activeTab].Kind = snap.Kind;
            _tabs[_activeTab].LibRoot = snap.LibRoot;
            _tabs[_activeTab].FolderPath = snap.FolderPath;
            _tabs[_activeTab].CollectionId = snap.CollectionId;
            _tabs[_activeTab].Query = snap.Query;
            _tabs[_activeTab].SearchQuery = snap.SearchQuery;
            _tabs[_activeTab].Title = snap.Title;

            if (!string.IsNullOrWhiteSpace(snap.Title) && _tabRows[_activeTab].Title != snap.Title)
                _tabRows[_activeTab].Title = snap.Title;

            if (created) SaveTabs();
        }
        catch { }
    }

    // ── 搜索框：回车立刻搜、Esc 清空、输入法状态别卡住 ─────────────
    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _imeComposing = false;          // 中文输入法选完字后这个标志会一直挂着，这里顺手复位
            RunSearchNow();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _imeComposing = false;
            ExitSearchFromUserClear();
            FocusKeyboard(true);
            e.Handled = true;
        }
    }

    private void SearchBox_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        // 非组字按键就说明组字已经结束，别让 _imeComposing 一直为真（那会导致后面输入全被吞）
        if (e.Key != Key.ImeProcessed) _imeComposing = false;
    }

    /// <summary>立刻按当前搜索框内容搜一次（不等防抖）。</summary>
    private void RunSearchNow()
    {
        var q = SearchBox?.Text?.Trim() ?? "";

        if (q.Length == 0)
        {
            // 空框按回车：若處於搜尋狀態則退出搜尋，否則不動
            if (IsSearchActive) ExitSearchFromUserClear();
            return;
        }

        // `~` 开头或点亮「AI 白话」胶囊 → 走 CLAP2-Large + GLAP 白话搜音
        SubmitSearch(q, _aiTextMode || SearchHistory.IsAi(q));
    }

    /// <summary>送出一次搜尋並記入搜尋歷史（按 Enter 或點選歷史紀錄）。</summary>
    private void SubmitSearch(string q, bool ai)
    {
        HideSearchHistory();
        RecordSearchHistory(q, ai);

        if (ai)
        {
            _ = RunSemanticTextSearchAsync(SearchHistory.IsAi(q) ? q[1..].Trim() : q);
            return;
        }

        // 文字搜尋：直接在當前活動分頁以全庫範圍顯示結果並標記左側欄命中資料夾，不開新分頁
        EnterGlobalSearch(q, recordNav: true);
        FocusKeyboard(true);
    }

    /// <summary>页签太多时用滚轮横向滚。</summary>
    private void TabStrip_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta);
        e.Handled = true;
    }

    private void TabScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateContentTabLine();

    private void ContentTabStrip_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateContentTabLine();

    /// <summary>
    /// 量**标签本体**（不是列表项容器，容器含 4px 右边距，会让断口比标签宽、看起来线没接上），
    /// 把它的横向范围喂给底线控件：底线在 [left, left+width] 断开，正好顶住标签的左右边框。
    /// </summary>
    private void UpdateContentTabLine()
    {
        if (ContentTabLine is null || TabStrip is null || TabScroll is null) return;

        try
        {
            if (_activeTab < 0 || _activeTab >= TabStrip.Items.Count)
            {
                ContentTabLine.GapOnly = false;
                ContentTabLine.InvalidateVisual();
                return;
            }

            if (TabStrip.ItemContainerGenerator.ContainerFromIndex(_activeTab) is not DependencyObject container)
            {
                ContentTabLine.GapOnly = false;
                ContentTabLine.InvalidateVisual();
                return;
            }

            // 容器里第一个可视子元素 = 标签那个 Border（容器本身带 Margin，不能用它）
            FrameworkElement? tab = null;
            int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(container);
            for (int i = 0; i < n; i++)
            {
                if (System.Windows.Media.VisualTreeHelper.GetChild(container, i) is FrameworkElement fe)
                {
                    tab = fe;
                    break;
                }
            }
            if (tab is null) { ContentTabLine.GapOnly = false; ContentTabLine.InvalidateVisual(); return; }

            var p = tab.TransformToAncestor(TabScroll).Transform(new Point(0, 0));
            ContentTabLine.ActiveLeft = Math.Round(p.X);
            ContentTabLine.ActiveWidth = Math.Round(tab.ActualWidth);   // ActualWidth 不含 Margin
            ContentTabLine.ShowActiveBox = false;
            ContentTabLine.GapOnly = true;
            ContentTabLine.InvalidateVisual();
        }
        catch
        {
            ContentTabLine.GapOnly = false;
        }
    }

    /// <summary>按路径在已加载的库树里找文件夹节点（懒加载到的层级才算）。</summary>
    private FolderItem? TryFindFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        // 统一去掉尾部斜杠再比（库根、文件夹路径都可能带/不带）
        string norm = path.TrimEnd('\\', '/');

        foreach (var lib in _libs.Values)
        {
            if (lib.Root is null || string.IsNullOrEmpty(lib.RootPath)) continue;

            string rootNorm = lib.RootPath.TrimEnd('\\', '/');
            if (!SearchHitFolders.IsUnderOrSame(norm, rootNorm)) continue;
            if (string.Equals(norm, rootNorm, StringComparison.OrdinalIgnoreCase)) return lib.Root;

            var node = lib.Root;
            while (node is not null)
            {
                if (string.Equals(node.Path.TrimEnd('\\', '/'), norm, StringComparison.OrdinalIgnoreCase)) return node;

                EnsureChildren(node);
                var next = node.Children.FirstOrDefault(c =>
                    SearchHitFolders.IsUnderOrSame(norm, c.Path));
                if (next is null) break;
                node = next;
            }
        }

        return null;
    }
}





