using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// v1.0.4 第一批小件：选中历史（Alt+← / Alt+→）、定位到当前选中（⌖）、左栏折叠（Ctrl+B）。
/// 需求：<c>v1.0.4/需求-1.0.4.md</c> 4.13 / 4.14。
/// 设计要点：
/// 1. 历史按「一次选中」记一步，多选算一步，同一个音效连点不重复记；
/// 2. 打开文件夹 / 切库 / 自动连播都**不**记（否则历史会被塞满）；
/// 3. 目标不在当前视图时（切走了库、换了文件夹、被搜索过滤掉），自动把视图叫回来再定位；
/// 4. 定位只用「选中 + 滚到可见 + 提示」，不改排序、不改筛选、不动原文件。
/// </summary>
public partial class MainWindow
{
    // ── 資料夾／搜尋瀏覽歷史（Alt+← / Alt+→ / 主頁頂部按鈕 / 滑鼠側鍵）────
    /// <summary>上一頁／下一頁的紀錄；規則在 <see cref="ViewHistory"/>。</summary>
    private readonly ViewHistory _history = new();

    /// <summary>程序自己在還原歷史時置位，避免把「跳轉」又記成新的一步。</summary>
    private bool _navSuppress;

    /// <summary>保留最近一次點選的音檔路徑（供右下角準星定位鈕使用，不再寫入資料夾歷史）。</summary>
    private string _lastSelectedPath = "";

    private void TrackSelection()
    {
        if (_selected.Count == 0) return;
        _lastSelectedPath = _selected.First().FilePath;
    }

    /// <summary>AI 結果頁要能原樣還原，不重新查詢；重開程式後的分頁只剩清單，沒有查詢內容。</summary>
    private sealed record AiNavData(AiTextTabPayload? Text, AiSimilarNavPayload? Similar, List<string> Order);

    /// <summary>檢視載入完成後呼叫：使用者前往時記一步，程式自己還原或重新整理時只更新目前位置。</summary>
    private void TrackLocation()
    {
        if (_navSuppress) _history.Arrive(CurrentNavEntry());
        else _history.Go(CurrentNavEntry());
        RefreshNavButtons();
    }

    private ViewHistory.Entry CurrentNavEntry()
    {
        var loc = CurrentLocation();
        string title = loc.Place == ViewPlace.All && loc.SearchQuery.Length > 0
            ? $"搜索 “{loc.SearchQuery}”"
            : (ContentTitle?.Text ?? "").Trim();

        object? extra = null;
        if (_viewKind == ViewKind.Similar && _activeTab >= 0 && _activeTab < _tabs.Count)
        {
            string id = _tabs[_activeTab].Id;
            extra = new AiNavData(_aiTextTabPayloads.GetValueOrDefault(id), _aiSimilarTabPayloads.GetValueOrDefault(id), _similarOrder.ToList());
        }
        return new ViewHistory.Entry(loc, title, extra);
    }

    private void RefreshNavButtons()
    {
        bool canBack = _history.CanBack;
        bool canFwd = _history.CanForward;
        if (NavBackBtn is not null)
        {
            NavBackBtn.IsEnabled = canBack;
            NavBackBtn.Opacity = canBack ? 1.0 : 0.4;
        }
        if (NavForwardBtn is not null)
        {
            NavForwardBtn.IsEnabled = canFwd;
            NavForwardBtn.Opacity = canFwd ? 1.0 : 0.4;
        }
    }

    private void NavBack_Click(object sender, RoutedEventArgs e) => NavBack();

    private void NavForward_Click(object sender, RoutedEventArgs e) => NavForward();

    private void NavBack() => NavStep(_history.Back, "上一页", "没有更早的浏览记录");

    private void NavForward() => NavStep(_history.Forward, "下一页", "没有可前进的浏览记录");

    private void NavStep(Func<Func<ViewLocation, ViewLocation>, ViewHistory.Entry?> step, string word, string noneText)
    {
        bool moved = false;      // 目的地已不存在，改到上層
        var entry = step(loc =>
        {
            var target = loc.Resolve(StateOf).Target;
            moved = !target.Equals(loc);
            return target;
        });
        if (entry is null) ShowToast(noneText);
        else
        {
            ShowNavEntry(entry);
            ShowToast(moved ? "原本的位置已不存在，已回到上一层" : $"已前往{word}：{entry.Title}");
        }
        RefreshNavButtons();
    }

    private void ApplyNavSearchState(string searchQuery, bool skipHitsCompute = false)
    {
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            _searchMode = true;
            _activeSearchQuery = searchQuery;
            if (SearchBox is not null)
            {
                _suppressSearch = true;
                try { SearchBox.Text = searchQuery; }
                finally { _suppressSearch = false; }
                UpdateSearchAffordances();
            }
            if (SaveSearchPill is not null) SaveSearchPill.Visibility = Visibility.Visible;
            if (!skipHitsCompute) EnsureGlobalSearchHits(searchQuery);
        }
        else
        {
            ClearSearch();
        }
    }

    /// <summary>在目前的分頁顯示紀錄裡的某一頁，不再記一步。</summary>
    private void ShowNavEntry(ViewHistory.Entry e)
    {
        bool prevSuppress = _navSuppress;
        _navSuppress = true;
        try
        {
            EnsureActiveTabForContent(e.Title);
            InvalidateViewSig();
            var tab = _tabs[_activeTab];
            if (e.Extra is AiNavData ai)
            {
                _aiTextTabPayloads.Remove(tab.Id);
                _aiSimilarTabPayloads.Remove(tab.Id);
                if (ai.Text is not null) _aiTextTabPayloads[tab.Id] = ai.Text;
                if (ai.Similar is not null) _aiSimilarTabPayloads[tab.Id] = ai.Similar;
                tab.Title = e.Title;
                tab.SimilarPaths = string.Join("|", ai.Order);
            }

            var (loc, offline) = e.Location.Resolve(StateOf);
            ApplyNavSearchState(offline ? "" : loc.SearchQuery, skipHitsCompute: loc.Place == ViewPlace.All);
            if (offline) ShowOfflineLocation(loc, e.Title);
            else LoadLocation(loc, tab);
            SyncActiveTabFromView();
            CaptureActiveTab();
            _history.Settle(CurrentNavEntry());
        }
        finally { _navSuppress = prevSuppress; }
    }

    // ── 定位到当前选中（⌖）────────────────────────────────
    private void NavLocate_Click(object sender, RoutedEventArgs e) => LocateCurrent();

    /// <summary>
    /// 准星按钮：把「现在选中的那条」滚回视野。没选中就找正在播的或最近点过的那一条。
    /// </summary>
    private void LocateCurrent()
    {
        var target = _selected.FirstOrDefault();

        if (target is null)
        {
            if (!string.IsNullOrEmpty(_lastSelectedPath))
            {
                if (FindInView(_lastSelectedPath) is { } inView)
                {
                    target = inView;
                }
                else if (SwitchToPath(_lastSelectedPath) && FindInView(_lastSelectedPath) is { } switched)
                {
                    _navSuppress = true;
                    try
                    {
                        _selection.SelectOnly(switched);
                        ApplySelection();
                    }
                    finally { _navSuppress = false; }
                    AssetList.ScrollIntoView(switched);
                    ShowToast("已定位：" + switched.DisplayName);
                    return;
                }
            }

            target ??= _nowPlaying ?? _detailItem;
            if (target is null) { ShowToast("先选中一个音效，或者让一段放起来"); return; }
        }

        if (FindInView(target) is not null)
        {
            AssetList.ScrollIntoView(target);
            ShowToast("已定位：" + target.DisplayName);
            return;
        }

        if (!SwitchToPath(target.FilePath)) { ShowToast("这个音效已不在库中"); return; }

        var hit = FindInView(target.FilePath);
        if (hit is null) { ShowToast("这个音效已不在库中"); return; }

        _navSuppress = true;
        try
        {
            _selection.SelectOnly(hit);
            ApplySelection();
        }
        finally { _navSuppress = false; }

        AssetList.ScrollIntoView(hit);
        ShowToast("已定位：" + hit.DisplayName);
    }

    // ── 在当前视图里找，找不到就切视图 ─────────────────────
    private AssetItem? FindInView(string path) => _all.FirstOrDefault(
        a => string.Equals(a.FilePath, path, StringComparison.OrdinalIgnoreCase));

    private AssetItem? FindInView(AssetItem likeThis) => FindInView(likeThis.FilePath);

    /// <summary>
    /// 把视图切到「包含这个文件的那一层文件夹」并返回是否成功。
    /// 会清空搜索（否则目标被过滤掉永远找不到），这一点和设计一致。
    /// </summary>
    private bool SwitchToPath(string path, bool syncSidebar = true)
    {
        if (string.IsNullOrEmpty(path)) return false;

        // 找包含它的库；嵌套库时取路径最长的那个根，别选错
        LibraryItem? hit = null;
        foreach (var lib in _libs.Values)
        {
            var root = lib.RootPath;
            if (string.IsNullOrEmpty(root)) continue;
            if (!IsUnder(path, root)) continue;
            if (hit is null || root.Length > hit.RootPath.Length) hit = lib;
        }
        if (hit?.RootPath is null) return false;

        // 定位目標檔案時必須先清掉搜尋，避免目標被關鍵字過濾掉而找不到
        if (IsSearchActive) ClearSearch();

        if (!string.Equals(_viewLibRoot, hit.RootPath, StringComparison.OrdinalIgnoreCase))
            ShowLibrary(hit.RootPath, syncSidebar: syncSidebar);

        var node = _lib?.Root;
        if (node is null) return false;

        // 逐层往下钻到最深的那个父文件夹
        while (true)
        {
            EnsureChildren(node);
            var next = node.Children.FirstOrDefault(c => IsUnder(path, c.Path));
            if (next is null) break;
            node = next;
        }

        // 左栏树是懒加载的：子节点还没建出来时，上面的循环只能停在库根。
        // 这时按路径再找一次节点，找到就直接打开 —— 否则"库根"会被当成目标文件夹，页签标题也变成库名。
        if (!string.Equals(node.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            if (TryFindFolder(path) is { } direct) node = direct;
        }

        if (!ReferenceEquals(node, _currentFolder))
        {
            if (node.IsLibrary) ShowLibrary(node.Path, syncSidebar: syncSidebar);
            else OpenFolder(node, autoExpand: syncSidebar, syncSidebar: syncSidebar);
        }

        return FindInView(path) is not null;
    }

    private static bool IsUnder(string path, string dir)
    {
        if (string.IsNullOrEmpty(dir)) return false;
        var d = dir.TrimEnd('\\');
        return path.StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase);
    }

    // ── 左栏折叠（Ctrl+B）─────────────────────────────────
    private bool _sidebarCollapsed;

    private void SidebarToggle_Click(object sender, RoutedEventArgs e) => ToggleSidebar();

    private void ToggleSidebar() => ApplySidebarCollapsed(!_sidebarCollapsed, save: true);

    /// <param name="save">启动时恢复状态传 false，不要立刻回写配置。</param>
    /// <summary>左栏宽度补间进行中：此时 SizeChanged 的宽度是中间值，不能写进配置。</summary>
    private bool _sidebarAnimating;

    private void ApplySidebarCollapsed(bool collapsed, bool save)
    {
        _sidebarCollapsed = collapsed;

        if (collapsed)
        {
            // 收起前把当前宽度记下来：优先用面板的设定宽度（动画中的 ActualWidth 是中间值，不能存）
            double w = !double.IsNaN(SidebarPanel.Width) && SidebarPanel.Width >= 150
                ? SidebarPanel.Width
                : SidebarPanel.ActualWidth;

            if (w >= 150 && w <= 800) _store.SidebarWidth = Math.Round(w);

            SidebarColumn.MinWidth = 0;
            SidebarColumn.MaxWidth = 800;
            // 先钉住当前宽度，再切 Auto —— 否则切过去的瞬间按内容重新量一次，看起来就是"跳一下"
            SidebarPanel.Width = SidebarPanel.ActualWidth;
            SidebarColumn.Width = GridLength.Auto;     // 宽度交给面板自己，面板 Width 才能补间

            // 补间：面板宽度收到 0；动画期间栅格化缓存（否则每帧重排几百行会卡），收完再藏
            _sidebarAnimating = true;
            Services.Animation.PanelTween.PinContent(SidebarPanel, SidebarPanel.ActualWidth);
            Services.Animation.PanelTween.AnimateElementWidth(SidebarPanel, 0, Motion.Slow, () =>
            {
                _sidebarAnimating = false;
                Services.Animation.PanelTween.UnpinContent(SidebarPanel);

                if (!_sidebarCollapsed)
                {
                    return;                         // 动画期间又被展开了，别藏
                }

                SidebarPanel.Visibility = Visibility.Collapsed;
                SidebarColumn.Width = new GridLength(0);       // 交还列：收起后列宽就是 0
            });

            if (SidebarSplitter is not null) SidebarSplitter.Visibility = Visibility.Collapsed;

            if (SidebarToggleBtn is not null)
            {
                SidebarToggleBtn.Content = "\uE76C";          // ›
                SidebarToggleBtn.ToolTip = Services.Lang.T("展开左栏（Ctrl+B）");
                System.Windows.Automation.AutomationProperties.SetName(SidebarToggleBtn, Services.Lang.T("展开左侧栏"));
            }
        }
        else
        {
            if (_store.SidebarWidth < 150) _store.SidebarWidth = 244;
            double w = Math.Clamp(_store.SidebarWidth, 150, 800);
            SidebarColumn.MinWidth = 0;
            SidebarColumn.MaxWidth = 800;
            SidebarColumn.Width = GridLength.Auto;

            SidebarPanel.Visibility = Visibility.Visible;
            _sidebarAnimating = true;
            Services.Animation.PanelTween.PinContent(SidebarPanel, w);
            Services.Animation.PanelTween.AnimateElementWidth(SidebarPanel, w, Motion.Slow, () =>
            {
                _sidebarAnimating = false;
                Services.Animation.PanelTween.UnpinContent(SidebarPanel);

                // 交还宽度控制权：面板取消固定宽，列改回像素宽 —— 之后拖分隔条才是原生行为
                SidebarPanel.Width = double.NaN;
                SidebarColumn.Width = new GridLength(w);
                SidebarColumn.MinWidth = 150;
            });

            if (SidebarSplitter is not null) SidebarSplitter.Visibility = Visibility.Visible;

            if (SidebarToggleBtn is not null)
            {
                SidebarToggleBtn.Content = "\uE700";          // ☰
                SidebarToggleBtn.ToolTip = Services.Lang.T("收起左栏（Ctrl+B）");
                System.Windows.Automation.AutomationProperties.SetName(SidebarToggleBtn, Services.Lang.T("收起左侧栏"));
            }
        }

        if (save)
        {
            _store.SidebarCollapsed = collapsed;
            _store.Save();
        }
    }

    /// <summary>瀏覽歷史後退 / 前進（預設 Alt+← / Alt+→，支援自訂）。保持唯一簽章以相容 NavProbe 反射檢查。</summary>
    private bool HandleNavKeys(KeyEventArgs e)
    {
        var key = Services.ShortcutRegistry.NormalizeEffectiveKey(e.Key, e.SystemKey, e.ImeProcessedKey);
        var mods = Services.ShortcutRegistry.NormalizeModifiers(Keyboard.Modifiers);
        if (key == Key.None || Services.ShortcutRegistry.IsPureModifierKey(key)) return false;

        if (_shortcuts.Matches(Services.ShortcutActionId.HistoryBack, key, mods))
        {
            NavBack();
            e.Handled = true;
            return true;
        }
        if (_shortcuts.Matches(Services.ShortcutActionId.HistoryForward, key, mods))
        {
            NavForward();
            e.Handled = true;
            return true;
        }
        return false;
    }
}
