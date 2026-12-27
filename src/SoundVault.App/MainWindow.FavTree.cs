using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// v1.0.4：左栏「收藏」页——**和「目录」完全同一套行样式**（扁平列表 + 缩进 + 三角）。
///
/// 行结构：
///   收藏夹（0 层，有三角，点开列出里面的音效）
///     └ 音效（1 层，无三角，点了在右侧定位）
///
/// 不再用 WPF 原生 TreeView（那套自带浅底、粗箭头，和整体风格不一致）。
/// </summary>
public partial class MainWindow
{
    public enum FavRowKind { FavGroup, DiskFolder, AudioFile }

    /// <summary>收藏页的一行（供 FavRowTpl 绑定）。</summary>
    public sealed class FavRow : INotifyPropertyChanged
    {
        public FavRowKind Kind { get; init; }
        public string Name { get; init; } = "";
        public string CountText { get; init; } = "";
        public Thickness IndentMargin { get; init; }
        public string ChevronGlyph { get; init; } = "";
        public string IconGlyph { get; init; } = "";
        public Visibility IconVisibility => string.IsNullOrEmpty(IconGlyph) ? Visibility.Collapsed : Visibility.Visible;
        public Visibility DotVisibility { get; init; } = Visibility.Collapsed;
        public Visibility MenuVisibility { get; init; } = Visibility.Collapsed;
        public bool IsFolder { get; init; }
        public bool CanExpand { get; init; }
        public bool IsExpanded { get; init; }
        public bool IsPinnedFavorite { get; init; }
        public string ExpandKey { get; init; } = "";
        public string ParentExpandKey { get; init; } = "";
        public string FolderId { get; init; } = "";
        public string FilePath { get; init; } = "";
        public Brush DotBrush { get; init; } = Brushes.Transparent;
        public Brush IconBrush { get; init; } = Brushes.Gray;

        private int _dropHint;
        /// <summary>拖曳放置提示：0=無、1=上插入線、2=移入高亮、3=下插入線。</summary>
        public int DropHint
        {
            get => _dropHint;
            set
            {
                if (_dropHint == value) return;
                _dropHint = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DropHint)));
            }
        }

        private bool _hasSearchHit;
        /// <summary>此收藏夾／資料夾／收藏音檔是否命中目前搜尋結果。</summary>
        public bool HasSearchHit
        {
            get => _hasSearchHit;
            set
            {
                if (_hasSearchHit == value) return;
                _hasSearchHit = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasSearchHit)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly Controls.RangeObservableCollection<FavRow> _favRows = new();
    private readonly HashSet<string> _favExpanded = new(StringComparer.OrdinalIgnoreCase);
    private FavFolder? _currentFavFolder;

    private string FolderDisplayName(string dirPath)
    {
        var hit = _libs.Values.FirstOrDefault(l =>
            string.Equals(l.RootPath.TrimEnd('\\', '/'), dirPath.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
        if (hit is not null) return _store.NameOf(hit.RootPath);
        return DisplayFolderLabel(dirPath);
    }

    private void UpdateFavSortButton()
    {
        if (FavSortBtnText is null) return;
        var mode = (_store.FavSortMode ?? "custom").Trim().ToLowerInvariant();
        string label = (mode, _store.FavSortDesc) switch
        {
            ("name", false) => "名称 ↑",
            ("name", true) => "名称 ↓",
            ("added", true) => "时间 ↓",
            ("added", false) => "时间 ↑",
            _ => "自定义"
        };
        Lang.SetText(FavSortBtnText, label);
    }

    private void FavSortBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var curMode = (_store.FavSortMode ?? "custom").Trim().ToLowerInvariant();
        var curDesc = _store.FavSortDesc;

        void AddOption(string label, string mode, bool desc)
        {
            var mi = new MenuItem
            {
                Header = Lang.T(label),
                IsCheckable = true,
                IsChecked = curMode == mode && (mode == "custom" || curDesc == desc)
            };
            mi.Click += (_, _) =>
            {
                _store.FavSortMode = mode;
                _store.FavSortDesc = desc;
                _store.Save();
                UpdateFavSortButton();
                BuildFavTree();
                if (_viewKind == ViewKind.Favorites)
                {
                    InvalidateViewSig();
                    if (_currentFavFolder is not null && _store.FavFolders.Contains(_currentFavFolder))
                        LoadFavoritesView(_currentFavFolder.Paths, _currentFavFolder.Name, _currentFavFolder.Folders);
                    else
                        LoadFavoritesView();
                }
            };
            menu.Items.Add(mi);
        }

        AddOption("自定义顺序（拖曳排序）", "custom", false);
        menu.Items.Add(new Separator());
        AddOption("名称 ↑（升序）", "name", false);
        AddOption("名称 ↓（降序）", "name", true);
        menu.Items.Add(new Separator());
        AddOption("加入时间 ↓（最新在前）", "added", true);
        AddOption("加入时间 ↑（最早在前）", "added", false);

        menu.PlacementTarget = FavSortBtn;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void BuildFavTree()
    {
        UpdateFavSortButton();
        if (FavList is null) return;

        var rows = new List<FavRow>();

        if (FavEmptyHint is not null)
        {
            bool empty = _store.FavFolders.Count == 0
                         && _store.FavRootFolders.Count == 0
                         && _store.FavRootPaths.Count == 0;
            FavEmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        }

        // ① 自建收藏夹（分类夹）—— 维持三区，区块内依目前排序模式显示
        var accentBrush = TryBrush("Accent") ?? Brushes.Gray;
        var tertiaryBrush = TryBrush("TextTertiary") ?? Brushes.Gray;
        var mode = _store.FavSortMode;
        var desc = _store.FavSortDesc;
        var addedMap = _store.FavAddedAt;

        var sortedFolders = SidebarReorder.OrderFavItems(
            _store.FavFolders, mode, desc, f => f.Name, f => SidebarReorder.FavFolderAddedKey(f.Id), addedMap);

        foreach (var folder in sortedFolders)
        {
            string grpKey = "grp|" + folder.Id;
            int total = folder.Folders.Count + folder.Paths.Count;
            bool open = total > 0 && _favExpanded.Contains(grpKey);

            rows.Add(new FavRow
            {
                Kind = FavRowKind.FavGroup,
                Name = folder.Name,
                CountText = total.ToString(),
                IndentMargin = new Thickness(0, 0, 6, 0),
                ChevronGlyph = total > 0 ? (open ? "\uE70D" : "\uE76C") : "",
                DotVisibility = Visibility.Visible,
                DotBrush = BrushOf(folder.Color, accentBrush),
                IconBrush = tertiaryBrush,
                MenuVisibility = Visibility.Visible,
                IsFolder = true,
                CanExpand = total > 0,
                IsExpanded = open,
                IsPinnedFavorite = true,
                ExpandKey = grpKey,
                FolderId = folder.Id,
                HasSearchHit = HasFavFolderSearchHit(folder)
            });

            if (!open) continue;

            var childDirs = SidebarReorder.OrderFavItems(folder.Folders, mode, desc, FolderDisplayName, p => p, addedMap);
            foreach (var dirPath in childDirs)
                AppendDiskFolderRows(rows, dirPath, folder.Id, depth: 1, parentExpandKey: grpKey, isPinnedFavorite: true);

            var childPaths = SidebarReorder.OrderFavItems(folder.Paths, mode, desc, p => Path.GetFileNameWithoutExtension(p), p => p, addedMap);
            foreach (var p in childPaths)
            {
                rows.Add(new FavRow
                {
                    Kind = FavRowKind.AudioFile,
                    Name = Path.GetFileNameWithoutExtension(p),
                    IndentMargin = new Thickness(16, 0, 6, 0),
                    IconGlyph = "\uE8D6",
                    IconBrush = tertiaryBrush,
                    IsPinnedFavorite = true,
                    ExpandKey = $"file|{folder.Id}|{p}",
                    ParentExpandKey = grpKey,
                    FolderId = folder.Id,
                    FilePath = p,
                    HasSearchHit = _searchHitPaths.Contains(p)
                });
            }
        }

        // ② 顶层直接收藏的资料夹（维持三区，区块内依目前排序模式显示）
        var rootDirs = SidebarReorder.OrderFavItems(_store.FavRootFolders, mode, desc, FolderDisplayName, p => p, addedMap);
        foreach (var dirPath in rootDirs)
            AppendDiskFolderRows(rows, dirPath, ownerFolderId: "", depth: 0, parentExpandKey: "", isPinnedFavorite: true);

        // ③ 顶层直接收藏的音档（维持三区，区块内依目前排序模式显示）
        var rootPaths = SidebarReorder.OrderFavItems(_store.FavRootPaths, mode, desc, p => Path.GetFileNameWithoutExtension(p), p => p, addedMap);
        foreach (var p in rootPaths)
        {
            rows.Add(new FavRow
            {
                Kind = FavRowKind.AudioFile,
                Name = Path.GetFileNameWithoutExtension(p),
                IndentMargin = new Thickness(0, 0, 6, 0),
                IconGlyph = "\uE8D6",
                IconBrush = tertiaryBrush,
                IsPinnedFavorite = true,
                ExpandKey = $"file||{p}",
                FilePath = p,
                HasSearchHit = _searchHitPaths.Contains(p)
            });
        }

        _favRows.ResetWith(rows);
        if (!ReferenceEquals(FavList.ItemsSource, _favRows)) FavList.ItemsSource = _favRows;
    }

    /// <summary>將收藏的磁碟資料夾及其已展開子資料夾遞迴加入收藏樹（沿用目錄區的過濾與計數）。</summary>
    private void AppendDiskFolderRows(List<FavRow> rows, string dirPath, string ownerFolderId, int depth, string parentExpandKey, bool isPinnedFavorite)
    {
        var node = ResolveFolderNodeForPath(dirPath, isFile: false);
        string norm = dirPath.TrimEnd('\\', '/');
        string expandKey = $"dir|{ownerFolderId}|{norm}";

        if (node is not null)
        {
            bool canExpand = node.HasChildren;
            bool open = canExpand && _favExpanded.Contains(expandKey);

            var dotBrush = FolderDotBrush(node.Path);
            bool hasDot = dotBrush is SolidColorBrush sb && sb.Color.A > 0;
            rows.Add(new FavRow
            {
                Kind = FavRowKind.DiskFolder,
                Name = isPinnedFavorite ? FolderDisplayName(dirPath) : node.Name,
                CountText = node.CountText,
                IndentMargin = new Thickness(depth * 16, 0, 6, 0),
                ChevronGlyph = canExpand ? (open ? "\uE70D" : "\uE76C") : "",
                IconGlyph = isPinnedFavorite ? "\uE8B7" : "",
                IconBrush = MarkedFolderIconBrush(node.Path),
                DotVisibility = !isPinnedFavorite && hasDot ? Visibility.Visible : Visibility.Collapsed,
                DotBrush = dotBrush,
                IsFolder = canExpand,
                CanExpand = canExpand,
                IsExpanded = open,
                IsPinnedFavorite = isPinnedFavorite,
                ExpandKey = expandKey,
                ParentExpandKey = parentExpandKey,
                FolderId = ownerFolderId,
                FilePath = node.Path,
                HasSearchHit = SearchHitFolders.HasHitDir(_searchHitDirs, node.Path)
            });

            if (!open) return;

            EnsureChildren(node);
            foreach (var child in node.Children)
                AppendDiskFolderRows(rows, child.Path, ownerFolderId, depth + 1, expandKey, isPinnedFavorite: false);
        }
        else
        {
            rows.Add(new FavRow
            {
                Kind = FavRowKind.DiskFolder,
                Name = FolderDisplayName(dirPath),
                IndentMargin = new Thickness(depth * 16, 0, 6, 0),
                IconGlyph = "\uE8B7",
                IconBrush = MarkedFolderIconBrush(dirPath),
                IsPinnedFavorite = isPinnedFavorite,
                ExpandKey = expandKey,
                ParentExpandKey = parentExpandKey,
                FolderId = ownerFolderId,
                FilePath = dirPath,
                HasSearchHit = SearchHitFolders.HasHitDir(_searchHitDirs, dirPath)
            });
        }
    }

    private void FavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSidebar) return;
        if (FavList.SelectedItem is not FavRow row) return;

        SetKeyZone(KeyZone.Sidebar);

        void Navigate(bool autoExpand)
        {
            switch (row.Kind)
            {
                case FavRowKind.FavGroup:
                    if (FindFavFolder(row.FolderId) is { } folder) ShowFavFolder(folder);
                    break;

                case FavRowKind.DiskFolder:
                    // 點擊可展開的收藏資料夾時，順手在收藏樹展開並維持目前列選中（鍵盤上下切換時不強制展開）
                    if (autoExpand && !_sidebarKeyNav && row.CanExpand && !_favExpanded.Contains(row.ExpandKey))
                    {
                        _favExpanded.Add(row.ExpandKey);
                        BuildFavTree();
                        var restored = _favRows.FirstOrDefault(r => string.Equals(r.ExpandKey, row.ExpandKey, StringComparison.OrdinalIgnoreCase));
                        if (restored is not null)
                        {
                            bool old = _suppressSidebar;
                            _suppressSidebar = true;
                            try { FavList.SelectedItem = restored; }
                            finally { _suppressSidebar = old; }
                        }
                    }
                    ShowFavDiskFolder(row.FilePath);
                    break;

                case FavRowKind.AudioFile:
                    ShowFavoriteFile(row.FilePath, _store.ClickAutoPlay);
                    break;
            }
        }

        if (_sidebarKeyNav)
        {
            ScheduleSidebarNav(() =>
            {
                if (!string.Equals(_sidePane, "fav", StringComparison.OrdinalIgnoreCase)) return;
                if (!ReferenceEquals(FavList.SelectedItem, row)) return;
                Navigate(autoExpand: false);
            });
            return;
        }

        CancelPendingSidebarNav();
        Navigate(autoExpand: true);
    }

    /// <summary>三角：只展开/收起，不切换视图。</summary>
    private void FavChevron_Click(object sender, MouseButtonEventArgs e)
    {
        // 先判斷再接管：不可展開的項目不應吞掉點擊
        if ((sender as FrameworkElement)?.DataContext is not FavRow row || !row.CanExpand) return;
        e.Handled = true;

        var selectedKey = (FavList?.SelectedItem as FavRow)?.ExpandKey;

        if (_favExpanded.Contains(row.ExpandKey)) _favExpanded.Remove(row.ExpandKey);
        else _favExpanded.Add(row.ExpandKey);

        BuildFavTree();

        if (!string.IsNullOrEmpty(selectedKey) && FavList is not null)
        {
            var restored = _favRows.FirstOrDefault(r => string.Equals(r.ExpandKey, selectedKey, StringComparison.OrdinalIgnoreCase));
            if (restored is not null)
            {
                bool old = _suppressSidebar;
                _suppressSidebar = true;
                try { FavList.SelectedItem = restored; }
                finally { _suppressSidebar = old; }
            }
        }
    }

    /// <summary>行尾 ⋯：重命名 / 删除。</summary>
    private void FavFolderMenu_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not FavRow row) return;
        if (FindFavFolder(row.FolderId) is { } folder) ShowFavFolderMenu(folder, sender as FrameworkElement);
    }

    /// <summary>中间显示某个收藏夹里的资料夹与音效。</summary>
    private void ShowFavFolder(FavFolder folder)
    {
        _currentFavFolder = folder;
        LoadFavoritesView(folder.Paths, folder.Name, folder.Folders);
        SyncActiveTabFromView();
        CaptureActiveTab();
        SaveTabs();
    }

    private FolderItem? ResolveFolderNodeForPath(string targetPath, bool isFile)
    {
        if (string.IsNullOrWhiteSpace(targetPath)) return null;
        string targetDir = (isFile ? Path.GetDirectoryName(targetPath) : targetPath)?.TrimEnd('\\', '/') ?? "";
        if (string.IsNullOrEmpty(targetDir)) return null;

        LibraryItem? hit = null;
        foreach (var lib in _libs.Values)
        {
            var root = lib.RootPath?.TrimEnd('\\', '/');
            if (string.IsNullOrEmpty(root)) continue;
            if (!string.Equals(root, targetDir, StringComparison.OrdinalIgnoreCase) && !IsUnder(targetDir, root))
                continue;
            if (hit is null || root.Length > (hit.RootPath?.Length ?? 0)) hit = lib;
        }
        if (hit?.Root is null) return null;

        string hitRoot = hit.RootPath ?? "";
        if (string.Equals(hitRoot.TrimEnd('\\', '/'), targetDir, StringComparison.OrdinalIgnoreCase))
            return hit.Root;

        var node = hit.Root;
        while (!string.Equals(node.Path.TrimEnd('\\', '/'), targetDir, StringComparison.OrdinalIgnoreCase))
        {
            EnsureChildren(node);
            var next = node.Children.FirstOrDefault(c =>
                string.Equals(c.Path.TrimEnd('\\', '/'), targetDir, StringComparison.OrdinalIgnoreCase)
                || IsUnder(targetDir, c.Path));
            if (next is null) break;
            node = next;
        }

        if (!string.Equals(node.Path.TrimEnd('\\', '/'), targetDir, StringComparison.OrdinalIgnoreCase)
            && TryFindFolder(targetDir) is { } direct)
        {
            node = direct;
        }

        return node;
    }

    /// <summary>選取收藏區裡的磁碟資料夾：在清單區顯示該資料夾內容物。</summary>
    private void ShowFavDiskFolder(string dirPath)
    {
        var node = ResolveFolderNodeForPath(dirPath, isFile: false);
        if (node is null)
        {
            ShowToast("这个文件夹已不在库中");
            return;
        }

        _currentFavFolder = null;
        InvalidateViewSig();
        if (node.IsLibrary) ShowLibrary(node.Path, syncSidebar: false);
        else OpenFolder(node, autoExpand: false, syncSidebar: false);

        SyncActiveTabFromView();
        CaptureActiveTab();
        SaveTabs();
    }

    /// <summary>選取收藏區裡的音檔：在清單區顯示該音檔所在資料夾內容並選取；autoPlay 時立即播放。</summary>
    private void ShowFavoriteFile(string filePath, bool autoPlay)
    {
        var node = ResolveFolderNodeForPath(filePath, isFile: true);
        if (node is null)
        {
            ShowToast("这条收藏已经不在库里了");
            return;
        }

        _currentFavFolder = null;
        bool alreadyShowingFolder = node.IsLibrary
            ? _viewKind == ViewKind.Library && string.Equals((_viewLibRoot ?? "").TrimEnd('\\', '/'), (node.Path ?? "").TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
            : _viewKind == ViewKind.Folder && _currentFolder is not null && string.Equals((_currentFolder.Path ?? "").TrimEnd('\\', '/'), (node.Path ?? "").TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

        if (!alreadyShowingFolder || !string.IsNullOrEmpty(SearchBox?.Text))
        {
            InvalidateViewSig();
            if (node.IsLibrary) ShowLibrary(node.Path ?? "", syncSidebar: false);
            else OpenFolder(node, autoExpand: false, syncSidebar: false);
        }

        var hit = FindInView(filePath);
        if (hit is null || !_view.Contains(hit))
        {
            if (!SwitchToPath(filePath, syncSidebar: false))
            {
                ShowToast("这条收藏已经不在库里了");
                return;
            }
            hit = FindInView(filePath);
        }

        if (hit is null)
        {
            ShowToast("这条收藏已经不在库里了");
            return;
        }

        _navSuppress = true;
        try
        {
            _selection.SelectOnly(hit);
            ApplySelection();
            AssetList.ScrollIntoView(hit);
        }
        finally { _navSuppress = false; }

        if (autoPlay) PlayAssetFromStart(hit);
    }

    // ── 右键：收藏夹 vs 资料夹 vs 音效 ────────────────────────────
    private void FavList_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject src) return;
        var item = ItemsControl.ContainerFromElement(FavList, src) as ListBoxItem;
        if (item?.DataContext is not FavRow row) return;

        e.Handled = true;
        if (row.Kind == FavRowKind.FavGroup)
        {
            if (FindFavFolder(row.FolderId) is { } folder) ShowFavFolderMenu(folder, item);
            return;
        }

        var menu = new ContextMenu();
        var owner = string.IsNullOrEmpty(row.FolderId) ? null : FindFavFolder(row.FolderId);

        if (row.Kind == FavRowKind.DiskFolder)
        {
            var open = new MenuItem { Header = "显示内容" };
            open.Click += (_, _) => ShowFavDiskFolder(row.FilePath);
            menu.Items.Add(open);

            if (ResolveFolderNodeForPath(row.FilePath, isFile: false) is { } node)
            {
                var inTab = new MenuItem { Header = "在新标签页打开" };
                inTab.Click += (_, _) =>
                {
                    if (node.IsLibrary) OpenViewInNewTab(new ViewTab { Title = node.Name, Kind = "library", LibRoot = node.Path });
                    else OpenFolderInNewTab(node);
                };
                menu.Items.Add(inTab);
            }

            var reveal = new MenuItem { Header = "在资源管理器中打开" };
            reveal.Click += (_, _) => RevealFolder(row.FilePath);
            menu.Items.Add(reveal);

            AppendFolderColorMenu(menu, row.FilePath);

            menu.Items.Add(new Separator());
            if (row.IsPinnedFavorite)
            {
                var moveTo = new MenuItem { Header = "移至收藏夹" };
                BuildMoveToFavFolderMenu(moveTo, isFolder: true, row.FilePath, owner);
                menu.Items.Add(moveTo);

                var rm = new MenuItem { Header = owner is null ? "从收藏移除" : $"从「{owner.Name}」移除" };
                rm.Click += (_, _) => RemoveFolderFromFavorites(row.FilePath, owner);
                menu.Items.Add(rm);
            }
            else
            {
                var toFav = new MenuItem { Header = "收藏到" };
                BuildFolderFavMenu(toFav, row.FilePath);
                menu.Items.Add(toFav);
            }
        }
        else
        {
            var play = new MenuItem { Header = "定位并播放" };
            play.Click += (_, _) => ShowFavoriteFile(row.FilePath, autoPlay: true);
            menu.Items.Add(play);

            menu.Items.Add(new Separator());
            var moveTo = new MenuItem { Header = "移至收藏夹" };
            BuildMoveToFavFolderMenu(moveTo, isFolder: false, row.FilePath, owner);
            menu.Items.Add(moveTo);

            var rm = new MenuItem { Header = owner is null ? "从收藏移除" : $"从「{owner.Name}」移除" };
            rm.Click += (_, _) => RemoveFileFromFavorites(row.FilePath, owner);
            menu.Items.Add(rm);
        }

        menu.PlacementTarget = item;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private void ShowFavFolderMenu(FavFolder folder, FrameworkElement? target)
    {
        var menu = new ContextMenu();

        AppendFavFolderColorMenu(menu, folder);
        menu.Items.Add(new Separator());

        var rename = new MenuItem { Header = "重命名收藏夹…" };
        rename.Click += (_, _) => RenameFavFolder(folder);
        menu.Items.Add(rename);

        var del = new MenuItem { Header = "删除收藏夹" };
        del.Click += (_, _) => DeleteFavFolder(folder);
        menu.Items.Add(del);

        menu.PlacementTarget = target ?? FavList;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    // ── 收藏夹改名 / 删除 ────────────────────────────────────
    private void RenameFavFolder(FavFolder folder)
    {
        var name = Dialogs.InputDialog.Ask(this, "重命名收藏夹", "收藏夹名称", folder.Name, "改好");
        if (string.IsNullOrWhiteSpace(name)) return;

        name = name.Trim();
        if (_store.FavFolders.Any(f => f.Id != folder.Id && string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            ShowToast("已经有一个叫「" + name + "」的收藏夹了");
            return;
        }

        folder.Name = name;
        _store.Save();
        BuildFavTree();
        ShowToast("已改名为：" + name);
    }

    private void DeleteFavFolder(FavFolder folder)
    {
        int total = folder.Folders.Count + folder.Paths.Count;
        if (!Dialogs.MessageDialog.Confirm(this, "删除收藏夹", $"删除「{folder.Name}」？里面的 {total} 项收藏会从收藏夹里移除（文件本身不会动）。")) return;

        _store.FavFolders.Remove(folder);
        _store.FavAddedAt.Remove(SidebarReorder.FavFolderAddedKey(folder.Id));
        _favExpanded.Remove("grp|" + folder.Id);
        _favExpanded.RemoveWhere(k => k.StartsWith("dir|" + folder.Id + "|", StringComparison.OrdinalIgnoreCase));

        foreach (var p in folder.Paths) SyncFavoriteFlag(p);

        _store.Save();
        BuildFavTree();
        if (ReferenceEquals(_currentFavFolder, folder))
        {
            _currentFavFolder = null;
            if (_viewKind == ViewKind.Favorites) LoadFavoritesView();
        }
        ShowToast("已删除收藏夹：" + folder.Name);
    }
}
