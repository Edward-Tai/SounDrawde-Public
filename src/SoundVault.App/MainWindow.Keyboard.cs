using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 方向鍵、WASD / Q / E 與空白鍵分區導覽：
/// - 中間音效清單區：↑/↓（W/S）選擇（「選取自動播放」開啟時才發聲）、Space 播放／停止、→（D）從頭重播、Ctrl+←（Q）切到左側欄
/// - 左邊音效庫區（目錄 / 群組 / UCS / 收藏）：↑/↓（W/S）選擇、→（D）展開、←（A）收起或選取上一層、Ctrl+→（E）切到清單區
/// </summary>
public partial class MainWindow
{
    private enum KeyZone { Content, Sidebar, Detail }

    private KeyZone _keyZone = KeyZone.Content;
    private bool _sidebarKeyNav;

    private void SetKeyZone(KeyZone zone)
    {
        _keyZone = zone;
        SyncKeyZoneVisual();
    }

    private void SyncKeyZoneVisual()
    {
        string sideTag = _keyZone == KeyZone.Sidebar ? "focused" : "";
        if (SidebarFocusBar is not null) SidebarFocusBar.Tag = sideTag;
        if (FolderList is not null) FolderList.Tag = sideTag;
        if (CollectionList is not null) CollectionList.Tag = sideTag;
        if (UcsList is not null) UcsList.Tag = sideTag;
        if (FavList is not null) FavList.Tag = sideTag;
        string contentTag = _keyZone == KeyZone.Content ? "focused" : "";
        if (ContentFocusBar is not null) ContentFocusBar.Tag = contentTag;
        if (AssetList is not null) AssetList.Tag = contentTag;
        if (DualClap2List is not null) DualClap2List.Tag = contentTag;
        if (DualGlapList is not null) DualGlapList.Tag = contentTag;
        if (DetailFocusBar is not null) DetailFocusBar.Tag = _keyZone == KeyZone.Detail ? "focused" : "";
    }
    private System.Windows.Threading.DispatcherTimer? _sidebarNavDebounce;
    private Action? _pendingSidebarNav;

    /// <summary>鍵盤快速移動左欄選中項時合併去抖（50ms），避免連按上下鍵連續重載右側大列表。</summary>
    private void ScheduleSidebarNav(Action action)
    {
        _pendingSidebarNav = action;
        if (_sidebarNavDebounce is null)
        {
            _sidebarNavDebounce = new System.Windows.Threading.DispatcherTimer(
                TimeSpan.FromMilliseconds(50),
                System.Windows.Threading.DispatcherPriority.Normal,
                (_, _) =>
                {
                    _sidebarNavDebounce?.Stop();
                    var act = _pendingSidebarNav;
                    _pendingSidebarNav = null;
                    act?.Invoke();
                },
                Dispatcher);
        }
        _sidebarNavDebounce.Stop();
        _sidebarNavDebounce.Start();
    }

    /// <summary>滑鼠直接點選或切換分頁時取消尚未執行的鍵盤去抖導覽。</summary>
    private void CancelPendingSidebarNav()
    {
        _sidebarNavDebounce?.Stop();
        _pendingSidebarNav = null;
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 滑鼠側鍵：下側鍵（XButton1）= 上一頁，上側鍵（XButton2）= 下一頁
        if (e.ChangedButton is MouseButton.XButton1 or MouseButton.XButton2)
        {
            if (IsPopupMenuOrDropDownFocused() || _colorPopup?.IsOpen == true) return;
            var curFocus = Keyboard.FocusedElement as DependencyObject ?? FocusManager.GetFocusedElement(this) as DependencyObject;
            if (curFocus is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox)
                FocusKeyboard(true);
            e.Handled = true;
            if (e.ChangedButton == MouseButton.XButton1) NavBack();
            else NavForward();
            return;
        }

        var focused = Keyboard.FocusedElement as DependencyObject ?? FocusManager.GetFocusedElement(this) as DependencyObject;
        if (focused is not (System.Windows.Controls.Primitives.TextBoxBase or PasswordBox)) return;

        var src = e.OriginalSource as DependencyObject;
        if (src is not null)
        {
            if (ReferenceEquals(src, focused) || IsDescendantOf(src, focused)) return;
            if (IsDescendantOf(src, SearchHistoryPanel)) return;     // 點搜尋歷史時焦點留在搜尋框，面板才不會先收掉
            if (FindAncestor<System.Windows.Controls.Primitives.TextBoxBase>(src) is not null) return;
            if (FindAncestor<PasswordBox>(src) is not null) return;
            if (FindAncestor<MenuItem>(src) is not null || FindAncestor<ContextMenu>(src) is not null) return;
        }

        FocusKeyboard(true);
    }

    private static bool IsDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        var cur = node;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, ancestor)) return true;
            cur = (cur is System.Windows.Media.Visual || cur is System.Windows.Media.Media3D.Visual3D)
                ? System.Windows.Media.VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void ContentArea_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindAncestor<TextBox>(d) is not null) return;
        SetKeyZone(KeyZone.Content);
    }

    private void DetailPanel_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindAncestor<TextBox>(d) is not null) return;
        SetKeyZone(KeyZone.Detail);
    }

    /// <summary>處理分區導覽鍵位（依 ShortcutLookup 自訂綁定）；已處理回傳 true。</summary>
    private bool HandleZoneNavKeys(KeyEventArgs e, Key key, ModifierKeys mods)
    {
        var action = _shortcuts.ResolveZoneAction(key, mods);
        if (action == ZoneNavAction.None) return false;

        if (action == ZoneNavAction.FocusRightZone)
        {
            if (_keyZone == KeyZone.Sidebar)
            {
                SetKeyZone(KeyZone.Content);
                FocusKeyboard(true);
                e.Handled = true;
                return true;
            }
            // 單按字母鍵時一律攔截，避免 WPF ListBox 觸發字母搜尋誤跳
            if (mods == ModifierKeys.None)
            {
                e.Handled = true;
                return true;
            }
            return false;
        }

        if (action == ZoneNavAction.FocusLeftZone)
        {
            if (_keyZone == KeyZone.Detail)
            {
                SetKeyZone(KeyZone.Content);
                FocusKeyboard(true);
                e.Handled = true;
                return true;
            }
            if (_keyZone == KeyZone.Content)
            {
                SetKeyZone(KeyZone.Sidebar);
                FocusKeyboard(true);
                e.Handled = true;
                return true;
            }
            // 單按字母鍵時一律攔截，避免 WPF ListBox 觸發字母搜尋誤跳
            if (mods == ModifierKeys.None)
            {
                e.Handled = true;
                return true;
            }
            return false;
        }

        if (_keyZone == KeyZone.Sidebar)
        {
            switch (action)
            {
                case ZoneNavAction.MoveUp:
                    MoveSidebarSelection(-1);
                    e.Handled = true;
                    return true;
                case ZoneNavAction.MoveDown:
                    MoveSidebarSelection(+1);
                    e.Handled = true;
                    return true;
                case ZoneNavAction.MoveRight:
                    ExpandSidebarCurrent();
                    e.Handled = true;
                    return true;
                case ZoneNavAction.MoveLeft:
                    CollapseOrParentSidebarCurrent();
                    e.Handled = true;
                    return true;
            }
            return false;
        }

        if (_keyZone == KeyZone.Content)
        {
            switch (action)
            {
                case ZoneNavAction.MoveUp:
                    if (IsDualAiPaneActive) MoveDualAssetSelection(-1);
                    else MoveAssetSelection(-1);
                    e.Handled = true;
                    return true;
                case ZoneNavAction.MoveDown:
                    if (IsDualAiPaneActive) MoveDualAssetSelection(+1);
                    else MoveAssetSelection(+1);
                    e.Handled = true;
                    return true;
                case ZoneNavAction.MoveLeft:
                    if (IsDualAiPaneActive)
                    {
                        SwitchDualColumn(-1);
                        e.Handled = true;
                        return true;
                    }
                    // 單按字母左鍵在單欄清單無左移動作，仍攔截以避免 ListBox Type-to-Search 誤跳
                    if (mods == ModifierKeys.None && key != Key.Left)
                    {
                        e.Handled = true;
                        return true;
                    }
                    break;
                case ZoneNavAction.MoveRight:
                    if (IsDualAiPaneActive)
                    {
                        if (!SwitchDualColumn(+1)) ReplaySelected();
                        e.Handled = true;
                        return true;
                    }
                    ReplaySelected();
                    e.Handled = true;
                    return true;
            }
        }

        return false;
    }

    /// <summary>檢查目前焦點是否落在展開中的下拉選單或右鍵選單內，避免搶走選單鍵盤操作。</summary>
    private static bool IsPopupMenuOrDropDownFocused()
    {
        if (Keyboard.FocusedElement is not DependencyObject d) return false;
        return FindAncestor<ComboBox>(d) is { IsDropDownOpen: true }
            || FindAncestor<ContextMenu>(d) is not null
            || FindAncestor<MenuItem>(d) is not null;
    }

    // ── 中間音效清單區 ───────────────────────────────────────────
    private void MoveAssetSelection(int delta)
    {
        HoldHoverPreview();
        if (_view.Count == 0) return;

        var cur = _anchor ?? _selected.LastOrDefault();
        int idx;
        if (cur is null)
        {
            idx = delta > 0 ? 0 : _view.Count - 1;
        }
        else
        {
            int curIdx = _view.IndexOf(cur);
            idx = curIdx < 0
                ? (delta > 0 ? 0 : _view.Count - 1)
                : Math.Clamp(curIdx + delta, 0, _view.Count - 1);
        }

        var next = _view[idx];
        if (cur is not null && ReferenceEquals(cur, next)) return;

        FocusKeyboard(true);
        _selection.SelectOnly(next);
        ApplySelection();
        AssetList.ScrollIntoView(next);
        if (_store.ClickAutoPlay) PlayAssetFromStart(next);
    }

    // ── 雙欄對照模式（CLAP2 左 / GLAP 右）方向鍵導覽 ────────
    private bool IsDualAiPaneActive => AiDualPane is not null && AiDualPane.Visibility == Visibility.Visible;

    private static int FindRefIndex(IList<AssetItem>? list, AssetItem? target)
    {
        if (list is null || target is null) return -1;
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], target)) return i;
        }
        return -1;
    }

    private void SelectDualItem(ListBox? listBox, AssetItem next)
    {
        HoldHoverPreview();
        FocusKeyboard(true);
        _selection.SelectOnly(next);
        ApplySelection();
        listBox?.ScrollIntoView(next);
        if (_store.ClickAutoPlay) PlayAssetFromStart(next);
    }

    private void MoveDualAssetSelection(int delta)
    {
        var left = DualClap2List?.ItemsSource as IList<AssetItem>;
        var right = DualGlapList?.ItemsSource as IList<AssetItem>;
        int lCount = left?.Count ?? 0;
        int rCount = right?.Count ?? 0;
        if (lCount == 0 && rCount == 0) return;

        var cur = _anchor ?? _selected.LastOrDefault();
        int lIdx = FindRefIndex(left, cur);
        if (lIdx >= 0 && left is not null)
        {
            int nextIdx = Math.Clamp(lIdx + delta, 0, left.Count - 1);
            if (nextIdx == lIdx) return;
            SelectDualItem(DualClap2List, left[nextIdx]);
            return;
        }

        int rIdx = FindRefIndex(right, cur);
        if (rIdx >= 0 && right is not null)
        {
            int nextIdx = Math.Clamp(rIdx + delta, 0, right.Count - 1);
            if (nextIdx == rIdx) return;
            SelectDualItem(DualGlapList, right[nextIdx]);
            return;
        }

        if (lCount > 0 && left is not null)
        {
            SelectDualItem(DualClap2List, left[delta > 0 ? 0 : lCount - 1]);
        }
        else if (rCount > 0 && right is not null)
        {
            SelectDualItem(DualGlapList, right[delta > 0 ? 0 : rCount - 1]);
        }
    }

    private bool SwitchDualColumn(int dir)
    {
        var left = DualClap2List?.ItemsSource as IList<AssetItem>;
        var right = DualGlapList?.ItemsSource as IList<AssetItem>;
        int lCount = left?.Count ?? 0;
        int rCount = right?.Count ?? 0;

        var cur = _anchor ?? _selected.LastOrDefault();
        int lIdx = FindRefIndex(left, cur);
        int rIdx = FindRefIndex(right, cur);

        if (dir < 0)
        {
            if (lCount == 0 || left is null || lIdx >= 0) return false;
            int targetIdx = rIdx >= 0 ? Math.Clamp(rIdx, 0, lCount - 1) : 0;
            SelectDualItem(DualClap2List, left[targetIdx]);
            return true;
        }

        if (rCount == 0 || right is null || rIdx >= 0) return false;
        {
            int targetIdx = lIdx >= 0 ? Math.Clamp(lIdx, 0, rCount - 1) : 0;
            SelectDualItem(DualGlapList, right[targetIdx]);
            return true;
        }
    }

    // ── 左邊音效庫區（目錄 / 群組 / UCS / 收藏）─────────────────
    private ListBox? ActiveSidebarList() => _sidePane switch
    {
        "groups" => CollectionList,
        "ucs" => UcsList,
        "fav" => FavList,
        _ => FolderList,
    };

    private static void ScrollSidebarItemIntoView(ListBox list, object? item)
    {
        if (item is null) return;
        // 直接交給虛擬化捲動容器計算目標偏移，避免強制 UpdateLayout() 卡住 UI 排版
        list.ScrollIntoView(item);
    }

    private void MoveSidebarSelection(int delta)
    {
        HoldHoverPreview();
        var list = ActiveSidebarList();
        if (list is null || list.Items.Count == 0) return;

        int cur = list.SelectedIndex;
        int next = cur < 0
            ? (delta > 0 ? 0 : list.Items.Count - 1)
            : Math.Clamp(cur + delta, 0, list.Items.Count - 1);

        if (cur >= 0 && next == cur) return;

        _sidebarKeyNav = true;
        _sidebarUserClick = true;
        try
        {
            list.SelectedIndex = next;
            ScrollSidebarItemIntoView(list, list.SelectedItem);
        }
        finally
        {
            _sidebarKeyNav = false;
            _sidebarUserClick = false;
        }
    }

    private void ExpandSidebarCurrent()
    {
        switch (_sidePane)
        {
            case "groups":
                if (CollectionList.SelectedItem is not CollectionItem row) return;
                SetGroupRowExpanded(row, true);
                ScrollSidebarItemIntoView(CollectionList, row);
                break;

            case "ucs":
                if (UcsList.SelectedItem is not UcsNode ucs) return;
                if (!ucs.IsCat || !ucs.HasChildren || _ucsExpanded.Contains(ucs.Cat)) return;
                _ucsExpanded.Add(ucs.Cat);
                BuildUcsTree(forceReload: false);
                SelectUcsNode(ucs.Cat, null, triggerNav: false);
                break;

            case "fav":
                if (FavList.SelectedItem is not FavRow fav || !fav.CanExpand) return;
                if (_favExpanded.Contains(fav.ExpandKey)) return;
                _favExpanded.Add(fav.ExpandKey);
                BuildFavTree();
                SelectFavRowByKey(fav.ExpandKey, triggerNav: false);
                break;

            default:
                if (FolderList.SelectedItem is not FolderItem folder) return;
                SetFolderExpanded(folder, true);
                ScrollSidebarItemIntoView(FolderList, folder);
                break;
        }
    }

    private void CollapseOrParentSidebarCurrent()
    {
        switch (_sidePane)
        {
            case "groups":
                if (CollectionList.SelectedItem is not CollectionItem row) return;
                if (row.CanExpand && row.IsExpanded)
                {
                    SetGroupRowExpanded(row, false);
                    ScrollSidebarItemIntoView(CollectionList, row);
                    return;
                }
                if (!string.IsNullOrEmpty(row.ParentExpandKey))
                    SelectCollectionByExpandKey(row.ParentExpandKey, triggerNav: true);
                else if (FindCollection(row.Id)?.ParentId is { Length: > 0 } parentId)
                    SelectCollectionById(parentId, triggerNav: true);
                break;

            case "ucs":
                if (UcsList.SelectedItem is not UcsNode ucs) return;
                if (ucs.IsCat && ucs.HasChildren && _ucsExpanded.Contains(ucs.Cat))
                {
                    _ucsExpanded.Remove(ucs.Cat);
                    BuildUcsTree(forceReload: false);
                    SelectUcsNode(ucs.Cat, null, triggerNav: false);
                    return;
                }
                if (!ucs.IsCat)
                    SelectUcsNode(ucs.Cat, null, triggerNav: true);
                break;

            case "fav":
                if (FavList.SelectedItem is not FavRow fav) return;
                if (fav.CanExpand && _favExpanded.Contains(fav.ExpandKey))
                {
                    _favExpanded.Remove(fav.ExpandKey);
                    BuildFavTree();
                    SelectFavRowByKey(fav.ExpandKey, triggerNav: false);
                    return;
                }
                if (!string.IsNullOrEmpty(fav.ParentExpandKey))
                    SelectFavRowByKey(fav.ParentExpandKey, triggerNav: true);
                break;

            default:
                if (FolderList.SelectedItem is not FolderItem folder) return;
                if (folder.HasChildren && folder.IsExpanded)
                {
                    SetFolderExpanded(folder, false);
                    ScrollSidebarItemIntoView(FolderList, folder);
                    return;
                }
                if (folder.Parent is { } parent)
                {
                    _sidebarKeyNav = true;
                    _sidebarUserClick = true;
                    try
                    {
                        FolderList.SelectedItem = parent;
                        ScrollSidebarItemIntoView(FolderList, parent);
                    }
                    finally
                    {
                        _sidebarKeyNav = false;
                        _sidebarUserClick = false;
                    }
                }
                break;
        }
    }

    private void SelectCollectionById(string id, bool triggerNav)
    {
        var hit = _collections.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase) && !c.IsSubFolder);
        if (hit is not null) SelectCollectionRowTarget(hit, triggerNav);
    }

    private void SelectCollectionByExpandKey(string expandKey, bool triggerNav)
    {
        var hit = _collections.FirstOrDefault(c => string.Equals(c.ExpandKey, expandKey, StringComparison.OrdinalIgnoreCase));
        if (hit is not null) SelectCollectionRowTarget(hit, triggerNav);
    }

    private void SelectCollectionRowTarget(CollectionItem hit, bool triggerNav)
    {

        if (!triggerNav)
        {
            bool old = _suppressSidebar;
            _suppressSidebar = true;
            try
            {
                CollectionList.SelectedItem = hit;
                ScrollSidebarItemIntoView(CollectionList, hit);
            }
            finally { _suppressSidebar = old; }
            return;
        }

        _sidebarKeyNav = true;
        try
        {
            CollectionList.SelectedItem = hit;
            ScrollSidebarItemIntoView(CollectionList, hit);
        }
        finally { _sidebarKeyNav = false; }
    }

    private void SelectUcsNode(string cat, string? sub, bool triggerNav)
    {
        var hit = _ucsNodes.FirstOrDefault(n =>
            string.Equals(n.Cat, cat, StringComparison.OrdinalIgnoreCase) &&
            (sub is null ? n.IsCat : !n.IsCat && string.Equals(n.Sub, sub, StringComparison.OrdinalIgnoreCase)));
        if (hit is null) return;

        if (!triggerNav)
        {
            bool old = _suppressSidebar;
            _suppressSidebar = true;
            try
            {
                UcsList.SelectedItem = hit;
                ScrollSidebarItemIntoView(UcsList, hit);
            }
            finally { _suppressSidebar = old; }
            return;
        }

        _sidebarKeyNav = true;
        try
        {
            UcsList.SelectedItem = hit;
            ScrollSidebarItemIntoView(UcsList, hit);
        }
        finally { _sidebarKeyNav = false; }
    }

    private void SelectFavRowByKey(string expandKey, bool triggerNav)
    {
        var hit = _favRows.FirstOrDefault(r => string.Equals(r.ExpandKey, expandKey, StringComparison.OrdinalIgnoreCase));
        if (hit is null) return;

        if (!triggerNav)
        {
            bool old = _suppressSidebar;
            _suppressSidebar = true;
            try
            {
                FavList.SelectedItem = hit;
                ScrollSidebarItemIntoView(FavList, hit);
            }
            finally { _suppressSidebar = old; }
            return;
        }

        _sidebarKeyNav = true;
        try
        {
            FavList.SelectedItem = hit;
            ScrollSidebarItemIntoView(FavList, hit);
        }
        finally { _sidebarKeyNav = false; }
    }
}
