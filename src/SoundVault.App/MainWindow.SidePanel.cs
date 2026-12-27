using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoundVault.App.Dialogs;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// v1.0.4：左栏页签（目录 / 群组 / 收藏）。
///
/// 规则（owner 定）：
/// - 每个左栏页签**记住自己上次在中间显示的那个视图**；切回来就恢复，不再"点目录没反应"。
/// - 切页签不改变浏览器页签的数量，只是把当前页签的地址换掉。
/// - 群组默认打开第一个群组；收藏默认显示收藏视图；目录默认回到当前库根。
/// </summary>
public partial class MainWindow
{
    /// <summary>当前停在左栏哪一页：nav = 目录，groups = 群组，ucs = UCS，fav = 收藏。</summary>
    private string _sidePane = "nav";

    /// <summary>每个左栏页签上次的中间视图（切回来时恢复）。</summary>
    private readonly Dictionary<string, ViewTab?> _paneView = new(StringComparer.OrdinalIgnoreCase);

    private void SideTab_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressSideTabClick)
        {
            _suppressSideTabClick = false;
            return;
        }
        SetKeyZone(KeyZone.Sidebar);
        string pane =
            ReferenceEquals(sender, SideGroupTab) ? "groups" :
            ReferenceEquals(sender, SideUcsTab) ? "ucs" :
            ReferenceEquals(sender, SideFavTab) ? "fav" : "nav";
        ShowSidePane(pane, save: true);
    }

    /// <param name="save">启动恢复时传 false，避免立刻回写配置、也避免把中间视图改掉。</param>
    private void ShowSidePane(string pane, bool save = true)
    {
        if (pane != "groups" && pane != "fav" && pane != "ucs") pane = "nav";

        bool nav = pane == "nav";
        bool groups = pane == "groups";
        bool ucs = pane == "ucs";
        bool fav = pane == "fav";

        // ① 离开当前页签之前，把它此刻的中间视图存下来
        CancelPendingSidebarNav();
        if (save && !string.Equals(_sidePane, pane, StringComparison.OrdinalIgnoreCase))
            _paneView[_sidePane] = SnapshotView();

        _sidePane = pane;

        // ② 切可见性 + 页签高亮
        if (SidebarScroll is not null) SidebarScroll.Visibility = nav ? Visibility.Visible : Visibility.Collapsed;
        if (SideGroupScroll is not null) SideGroupScroll.Visibility = groups ? Visibility.Visible : Visibility.Collapsed;
        if (SideUcsScroll is not null) SideUcsScroll.Visibility = ucs ? Visibility.Visible : Visibility.Collapsed;
        if (SideFavScroll is not null) SideFavScroll.Visibility = fav ? Visibility.Visible : Visibility.Collapsed;
        if (CollapseAllFoldersBtn is not null) CollapseAllFoldersBtn.Visibility = nav ? Visibility.Visible : Visibility.Collapsed;
        if (FavSortBtn is not null) FavSortBtn.Visibility = fav ? Visibility.Visible : Visibility.Collapsed;
        if (fav) UpdateFavSortButton();

        // 底部动作按钮：文案和可见性跟着页签走（UCS 没有新建动作，整条隐藏）
        if (SideBottomAction is not null)
        {
            SideBottomAction.Visibility = ucs ? Visibility.Collapsed : Visibility.Visible;
            string bottomText = nav ? "＋ 拖入文件夹新建库" : groups ? "＋ 新建类别" : "＋ 新建收藏夹";
            string bottomName = nav ? "拖入文件夹新建库" : groups ? "新建类别" : "新建收藏夹";
            Lang.SetText(SideBottomActionText, bottomText);
            System.Windows.Automation.AutomationProperties.SetName(SideBottomAction, Lang.T(bottomName));
        }

        if (SideNavTab is not null) SideNavTab.Tag = nav ? "on" : "off";
        if (SideGroupTab is not null) SideGroupTab.Tag = groups ? "on" : "off";
        if (SideUcsTab is not null) SideUcsTab.Tag = ucs ? "on" : "off";
        if (SideFavTab is not null) SideFavTab.Tag = fav ? "on" : "off";

        // 收藏页要按最新的收藏重新铺树
        if (fav) BuildFavTree();

        // UCS 页要按最新的索引重新算分类
        if (ucs) BuildUcsTree();

        // ③ 恢复这个页签上次的视图；没有存档就走默认
        //    但若目前正處於搜尋狀態，或目前為 0 分頁空態，切換左側欄分頁只切左側列表，避免沖掉搜尋結果或擅自開啟分頁
        if (save && !IsSearchActive && _tabs.Count > 0)
        {
            // 群组页 / UCS 页：每次都回到本页默认视图，不恢复上次的存档
            // （否则会出现"点了 UCS，内容却还是收藏"这种串页）
            if (pane == "groups" || pane == "ucs")
            {
                RestorePaneDefault(groups, fav, ucs);
            }
            else if (_paneView.TryGetValue(pane, out var saved) && saved is not null)
            {
                ApplyTab(saved, remember: false);
            }
            else
            {
                RestorePaneDefault(groups, fav, ucs);
            }
        }
        else if (IsSearchActive)
        {
            SyncSidebarSearchHits();
        }

        if (save)
        {
            _store.SidePane = pane;
            _store.Save();
        }

        // 兜底：切完页签后，中间显示的东西必须属于这个页签（0 分頁空態除外）。
        // 否则会出现"点收藏/目录却还停在 UCS"（旧快照被恢复、或库没了导致默认视图什么都没做）。
        if (_tabs.Count > 0 && !IsSearchActive && !PaneShows(pane)) RestorePaneDefault(groups, fav, ucs);

        // 底线要在布局跑完之后再量一次（启动那次页签宽度还是 0）
        Dispatcher.BeginInvoke(new Action(UpdateSideTabLine),
                               System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 群组总览（点"群组"页签的落地页）：把每个顶层群组铺成一张卡片，
    /// 和"目录"里铺文件夹卡片是同一套外观；点卡片才进那个群组。
    /// </summary>
    private void ShowGroupsLanding()
    {
        if (!BeginView("groups-landing")) return;
        EnsureActiveTabForContent("类别");

        ClearSearch();

        _viewKind = ViewKind.Groups;
        _favoritesOnly = false;
        _currentFolder = null;
        _currentCollection = null;
        _globalScope = true;
        _viewLibRoot = "*";

        ContentTitle.Text = Lang.T("类别");
        ShowCrumbs(new List<(string Label, FolderItem? Target, Action? Act)> { (Lang.T("类别"), null, () => ShowGroupsLanding()) });
        ApplyContentLayout(false, true);

        _all.Clear();
        _selection.Clear();
        _selected.Clear();
        _anchor = null;
        _view.ResetWith(Array.Empty<AssetItem>());

        _subFolders.Clear();

        foreach (var col in _store.Collections.Where(c => string.IsNullOrEmpty(c.ParentId)).ToList())
        {
            _subFolders.Add(new FolderItem
            {
                Name = col.Name,
                Path = "coll:" + col.Id,
                FileCount = CollectionTotalCount(col),
                ThumbBrush = BrushOf(col.Color, (System.Windows.Media.Brush)FindResource("Accent"))
            });
        }

        ContentStat.Text = _subFolders.Count == 0 ? Lang.T("还没有类别") : $"{_subFolders.Count} {Lang.T("个类别")}";

        if (_subFolders.Count == 0)
            ShowEmptyView("还没有类别", "右键音效 →「新建类别并加入」，或者在这里右键新建一个类别。", "\uE8B7",
                              "新建类别", () => CreateNewCollection());
        else
            HideEmptyViews();
    }
    /// <summary>当前中间视图是否属于这个侧栏页签（防止点收藏/目录却停在 UCS）。</summary>
    private bool PaneShows(string pane) => pane switch
    {
        "ucs" => _viewKind == ViewKind.Ucs,
        "groups" => _viewKind == ViewKind.Groups,
        "fav" => _viewKind is ViewKind.Favorites or ViewKind.Folder or ViewKind.Library,
        _ => _viewKind is ViewKind.Library or ViewKind.All or ViewKind.Recent
             or ViewKind.Folder or ViewKind.Tags or ViewKind.TagDetail or ViewKind.Collection
    };

    /// <summary>没有存档时，每个页签的默认视图。</summary>
    private void RestorePaneDefault(bool groups, bool fav, bool ucs = false)
    {
        if (ucs)
        {
            ShowUcsLanding();
            return;
        }

        if (groups)
        {
            // 群组页先给"群组总览"（卡片列表），不要自动进第一个群组
            ShowGroupsLanding();
            RefreshCollections();
            return;
        }

        if (fav)
        {
            LoadFavoritesView();
            SyncActiveTabFromView();
            return;
        }

        // 目录：回到当前库根（没有库就回到第一个库）
        var root = _viewLibRoot != "*" && !string.IsNullOrEmpty(_viewLibRoot) && System.IO.Directory.Exists(_viewLibRoot)
            ? _viewLibRoot
            : _store.Libraries.FirstOrDefault();

        // 没有库 / 库目录不存在时：也要落到「全部音效」的空态，否则会停在别的视图（比如收藏）
        if (!string.IsNullOrEmpty(root) && System.IO.Directory.Exists(root)) ShowLibrary(root);
        else LoadAllView();
    }

    /// <summary>把"此刻中间显示的东西"拍成一份可恢复的地址。</summary>
    private ViewTab SnapshotView()
    {
        var kind = _viewKind switch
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

        bool searching = IsSearchActive;
        bool isGlobalSearch = searching && _viewKind == ViewKind.All && _currentFolder is null && _currentCollection is null;

        // 标题从**状态**推，不看 ContentTitle —— 它切库时慢一拍，会写出上一个库的名字
        string title;
        if (isGlobalSearch)
        {
            title = ShortLabel(_activeSearchQuery, 24);
        }
        else
        {
            string scopeTitle = _viewKind switch
            {
                ViewKind.Folder when _currentFolder is not null => _currentFolder.Name,
                ViewKind.Collection when _currentCollection is not null => _currentCollection.Name,
                ViewKind.All => Lang.T("全部音档"),
                ViewKind.Favorites => _currentFavFolder?.Name ?? "收藏",
                ViewKind.Tags => "标签",
                ViewKind.Recent => "最近导入",
                ViewKind.Ucs => string.IsNullOrEmpty(_ucsCat) ? "UCS" : (_ucsSub.Length > 0 ? _ucsSub : _ucsCat),
                _ => LibraryDisplayName(_viewLibRoot)
            };

            if (string.IsNullOrWhiteSpace(scopeTitle)) scopeTitle = ContentTitle?.Text?.Trim() ?? "目录";
            title = searching ? $"{ShortLabel(scopeTitle, 14)} · {ShortLabel(_activeSearchQuery, 12)}" : scopeTitle;
        }

        return new ViewTab
        {
            Title = title,
            Kind = isGlobalSearch ? "search" : kind,
            LibRoot = _viewLibRoot == "*" ? "" : _viewLibRoot,
            FolderPath = _currentFolder?.Path ?? "",
            CollectionId = _currentCollection?.Id ?? "",
            Query = isGlobalSearch ? _activeSearchQuery
                    : (_viewKind == ViewKind.Ucs ? (_ucsCat.Length == 0 ? "" : (_ucsSubSet ? _ucsCat + "|" + _ucsSub : _ucsCat)) : ""),
            SearchQuery = searching ? _activeSearchQuery : "",
            SortMode = (int)_sortMode,
            SortDesc = _sortDesc
        };
    }

    /// <summary>库在侧栏显示的名字（改过名就用改过的）。</summary>
    private string LibraryDisplayName(string root)
    {
        if (string.IsNullOrEmpty(root) || root == "*") return "";
        var name = _store.NameOf(root);
        return string.IsNullOrWhiteSpace(name)
            ? System.IO.Path.GetFileName(root.TrimEnd('\\', '/'))
            : name;
    }

    private void SideTabStrip_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateSideTabLine();

    /// <summary>把当前页签的位置喂给左栏的底线（线在它下面断开，接住左右边框）。</summary>
    private void UpdateSideTabLine()
    {
        if (SideTabLine is null) return;

        var btn = _sidePane switch
        {
            "groups" => SideGroupTab,
            "ucs" => SideUcsTab,
            "fav" => SideFavTab,
            _ => SideNavTab
        };

        if (btn is null || btn.ActualWidth <= 0)
        {
            SideTabLine.GapOnly = false;
            SideTabLine.InvalidateVisual();
            return;
        }

        try
        {
            // Button → StackPanel → Grid（页签条那一格）：位置要相对 Grid 量
            var sp = System.Windows.Media.VisualTreeHelper.GetParent(btn) as StackPanel;
            var grid = sp?.Parent as Grid;
            UIElement target = grid is not null ? grid : btn;

            var p = btn.TranslatePoint(new Point(0, 0), target);
            SideTabLine.ActiveLeft = Math.Round(p.X);
            SideTabLine.ActiveWidth = Math.Round(btn.ActualWidth);
            SideTabLine.GapOnly = true;
            SideTabLine.ShowActiveBox = false;
            SideTabLine.InvalidateVisual();
        }
        catch { SideTabLine.GapOnly = false; }
    }

    // ── 整个文件夹加进群组（v1.0.4）────────────────────────────
    /// <summary>右键文件夹 → 选一个已有群组，或者新建一个。</summary>
    private void ShowAddFolderToGroupMenu(FolderItem node)
    {
        var menu = new ContextMenu();

        foreach (var col in _store.Collections)
        {
            var pick = new MenuItem { Header = GroupChainLabel(col) };
            var target = col;
            pick.Click += (_, _) => AddFolderToCollection(target, node);
            menu.Items.Add(pick);
        }

        if (menu.Items.Count > 0) menu.Items.Add(new Separator());

        var newCol = new MenuItem { Header = "新建类别并加入…" };
        newCol.Click += (_, _) =>
        {
            var name = InputDialog.Ask(this, "新建类别", "类别名称", node.Name);
            if (string.IsNullOrWhiteSpace(name)) return;

            var col = new Collection { Name = name.Trim() };
            _store.Collections.Add(col);
            AddFolderToCollection(col, node);
        };
        menu.Items.Add(newCol);

        menu.PlacementTarget = FolderList;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    /// <summary>把文件夹路径记进群组（含子文件夹，按目录解析，不复制文件）。</summary>
    private void AddFolderToCollection(Collection col, FolderItem node)
    {
        string folderName = System.IO.Path.GetFileName(node.Path.TrimEnd('\\', '/'));

        // 已经有同名子群组（指向同一路径）就当成"已存在"
        var existing = _store.Collections.FirstOrDefault(c =>
            string.Equals(c.ParentId, col.Id, StringComparison.OrdinalIgnoreCase) &&
            c.Folders.Any(f => string.Equals(f, node.Path, StringComparison.OrdinalIgnoreCase)));

        if (existing is not null)
        {
            _groupExpanded.Add(col.Id);
            RefreshCollections();
            ShowToast("「" + col.Name + "」里已经有这个文件夹了");
            return;
        }

        // 動態資料夾掛載：僅記錄資料夾路徑，執行期由記憶體索引即時解析，避免灌爆 store.json / 同步檔
        var child = new Collection { Name = folderName, ParentId = col.Id };
        child.Folders.Add(GroupFolderResolver.NormalizeDir(node.Path));

        _store.Collections.Add(child);

        _groupExpanded.Add(col.Id);
        col.Paths.RemoveAll(p => IsUnder(p, node.Path));      // 之前逐条加过的清掉，免得重复

        _store.Save();
        RefreshCollections();

        Services.Log.Info("群组", "整文件夹 join → 子群组（动态挂载）「" + folderName + "」 父=「" + col.Name + "」 dir=" + node.Path);
        ShowToast("已作为子类别加入「" + col.Name + "」：" + folderName);
    }

    // ── 文件夹 / 群组颜色（v1.0.4.2：左栏圆点与中间卡片必须同源）────────────
    /// <summary>统一的可选颜色（左栏文件夹、群组、收藏夹共用一套）。</summary>
    private static readonly (string Hex, string Name)[] PaletteColors =
    {
        ("#5AAAFE", "蓝"), ("#B47CFF", "紫"), ("#FFB74D", "橙"), ("#4DD0A0", "绿"),
        ("#FF6B9D", "粉"), ("#7C8CFF", "靛蓝"), ("#FF8A65", "珊瑚"), ("#8BC34A", "黄绿")
    };

    /// <summary>某个文件夹显示用的画刷：用户设过就用设的，否则主题强调色。</summary>
    private System.Windows.Media.Brush FolderBrush(string path)
    {
        var fallback = TryBrush("Accent") ?? System.Windows.Media.Brushes.Gray;
        if (string.IsNullOrWhiteSpace(path)) return fallback;

        // v1.0.4.2：库根（目录里最顶层那一行）颜色锁死为主题色，不接受自定义
        if (_store.Libraries.Any(l => string.Equals(l.TrimEnd('\\', '/'), path.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)))
            return fallback;

        if (_store.FolderColors is { Count: > 0 } &&
            _store.FolderColors.TryGetValue(path, out var hex) &&
            !string.IsNullOrWhiteSpace(hex))
            return BrushOf(hex, fallback);

        return fallback;
    }

    /// <summary>给文件夹右键菜单加「颜色 ▸」。</summary>
    private void AppendFolderColorMenu(ContextMenu menu, string path)
    {
        // 库根固定主题色，不给改
        if (_store.Libraries.Any(l => string.Equals(l.TrimEnd('\\', '/'), path.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)))
            return;

        var root = new MenuItem { Header = "颜色" };

        foreach (var (hex, name) in PaletteColors)
        {
            string capture = hex;

            var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            row.Children.Add(new System.Windows.Controls.Border
            {
                Width = 16, Height = 16,
                CornerRadius = new System.Windows.CornerRadius(4),
                Background = BrushOf(capture, System.Windows.Media.Brushes.Transparent),
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                Margin = new System.Windows.Thickness(0, 0, 8, 0)
            });
            row.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = name, FontSize = Typo.Side, VerticalAlignment = System.Windows.VerticalAlignment.Center
            });

            bool isCurrent = _store.FolderColors is { Count: > 0 } &&
                             _store.FolderColors.TryGetValue(path, out var cur) &&
                             string.Equals(cur, capture, StringComparison.OrdinalIgnoreCase);

            var item = new MenuItem { Header = row, IsCheckable = true, IsChecked = isCurrent };
            item.Click += (_, _) => SetFolderColor(path, capture);
            root.Items.Add(item);
        }

        root.Items.Add(new Separator());
        var def = new MenuItem
        {
            Header = "不标记颜色",
            IsCheckable = true,
            IsChecked = _store.FolderColors is not { Count: > 0 } ||
                        !_store.FolderColors.TryGetValue(path, out var defCur) ||
                        string.IsNullOrWhiteSpace(defCur)
        };
        def.Click += (_, _) => SetFolderColor(path, "");
        root.Items.Add(def);

        // v1.0.4.2：自定义颜色（#RRGGBB 或 R/G/B）
        var custom = new MenuItem { Header = "自定义颜色…" };
        custom.Click += (_, _) =>
        {
            var current = _store.FolderColors is { Count: > 0 } && _store.FolderColors.TryGetValue(path, out var cur)
                ? (ParseHexColor(cur) ?? AccentTheme.Base)
                : AccentTheme.Base;

            root.IsSubmenuOpen = false;
            Dispatcher.BeginInvoke(new Action(() => ShowColorPopup(path, current)),
                                   System.Windows.Threading.DispatcherPriority.Background);
        };
        root.Items.Add(custom);
        menu.Items.Add(root);
    }

    /// <summary>设文件夹颜色并让左栏、中间同时刷新（同一个来源，不会不一致）。</summary>
    private void SetFolderColor(string path, string hex)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        if (string.IsNullOrWhiteSpace(hex))
            _store.FolderColors.Remove(path);
        else
            _store.FolderColors[path] = hex;

        _store.Save();

        // ① 左栏圆点：把已建好的节点画刷重刷一遍
        ApplyFolderBrushes();

        // ② 中间卡片：当前视图重载（卡片画刷来自节点，一并更新）
        if (_viewKind == ViewKind.Collection && _currentCollection is { } col)
        {
            InvalidateViewSig();
            LoadCollectionView(col, _collectionDir);
        }
        else if (_viewKind == ViewKind.Folder && _currentFolder is { } folder)
            OpenFolder(folder);
        else if (_viewKind == ViewKind.Favorites)
        {
            InvalidateViewSig();
            if (_currentFavFolder is not null && _store.FavFolders.Contains(_currentFavFolder))
                LoadFavoritesView(_currentFavFolder.Paths, _currentFavFolder.Name, _currentFavFolder.Folders);
            else
                LoadFavoritesView();
        }
    }

    /// <summary>把颜色表刷到已加载的文件夹节点上（左栏与中间卡片共用 ThumbBrush）。</summary>
    private void ApplyFolderBrushes()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var lib in _libs.Values)
        {
            if (lib.Root is null) continue;
            Walk(lib.Root);
        }

        void Walk(FolderItem node)
        {
            string np = node.Path ?? "";
            if (!seen.Add(np)) return;              // 防环
            try
            {
                node.ThumbBrush = node.IsLibrary ? FolderBrush(np) : FolderBrushAuto(np);
                node.SidebarDotBrush = node.IsLibrary ? System.Windows.Media.Brushes.Transparent : FolderDotBrush(np);
            }
            catch { }
            foreach (var c in node.Children) Walk(c);
        }

        RebuildSidebar();
        RefreshCollections();
        BuildFavTree();
    }

    /// <summary>
    /// 群组显示用的画刷：顶层与子群组皆可自定义颜色；
    /// 单一挂载文件夹若自身设了 FolderColors，优先沿用同一份颜色以保持三区一致。
    /// </summary>
    private System.Windows.Media.Brush CollectionBrush(Collection c)
    {
        var fallback = TryBrush("Accent") ?? System.Windows.Media.Brushes.Gray;

        if (c.Folders is { Count: 1 } && !string.IsNullOrWhiteSpace(c.Folders[0])
            && _store.FolderColors is { Count: > 0 }
            && _store.FolderColors.TryGetValue(c.Folders[0], out var fhex)
            && !string.IsNullOrWhiteSpace(fhex))
            return BrushOf(fhex, fallback);

        return BrushOf(c.Color, fallback);
    }

    /// <summary>群组内挂载资料夹图示颜色：优先 FolderColors，其次群组 Color，否则维持 TextTertiary。</summary>
    private System.Windows.Media.Brush CollectionFolderIconBrush(Collection c, string folderPath)
    {
        var fallback = TryBrush("TextTertiary") ?? System.Windows.Media.Brushes.Gray;
        if (!string.IsNullOrWhiteSpace(folderPath)
            && _store.FolderColors is { Count: > 0 }
            && _store.FolderColors.TryGetValue(folderPath, out var hex)
            && !string.IsNullOrWhiteSpace(hex))
            return BrushOf(hex, fallback);
        if (!string.IsNullOrWhiteSpace(c.Color))
            return BrushOf(c.Color, fallback);
        return fallback;
    }

    /// <summary>资料夹图示颜色：仅在 FolderColors 有设色时著色，否则维持 TextTertiary。</summary>
    private System.Windows.Media.Brush MarkedFolderIconBrush(string folderPath)
    {
        var fallback = TryBrush("TextTertiary") ?? System.Windows.Media.Brushes.Gray;
        if (!string.IsNullOrWhiteSpace(folderPath)
            && _store.FolderColors is { Count: > 0 }
            && _store.FolderColors.TryGetValue(folderPath, out var hex)
            && !string.IsNullOrWhiteSpace(hex))
            return BrushOf(hex, fallback);
        return fallback;
    }

    /// <summary>给自建收藏夹右键菜单加「颜色 ▸」（与目录区同一套调色板与自定义取色浮层）。</summary>
    private void AppendFavFolderColorMenu(ContextMenu menu, FavFolder folder)
    {
        var root = new MenuItem { Header = "颜色" };

        foreach (var (hex, name) in PaletteColors)
        {
            string capture = hex;
            var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            row.Children.Add(new System.Windows.Controls.Border
            {
                Width = 16, Height = 16,
                CornerRadius = new System.Windows.CornerRadius(4),
                Background = BrushOf(capture, System.Windows.Media.Brushes.Transparent),
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                Margin = new System.Windows.Thickness(0, 0, 8, 0)
            });
            row.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = name, FontSize = Typo.Side, VerticalAlignment = System.Windows.VerticalAlignment.Center
            });

            var item = new MenuItem
            {
                Header = row,
                ToolTip = capture,
                IsCheckable = true,
                IsChecked = string.Equals(folder.Color, capture, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += (_, _) =>
            {
                folder.Color = capture;
                _store.Save();
                BuildFavTree();
            };
            root.Items.Add(item);
        }

        root.Items.Add(new Separator());
        var def = new MenuItem
        {
            Header = "不标记颜色",
            IsCheckable = true,
            IsChecked = string.IsNullOrWhiteSpace(folder.Color)
        };
        def.Click += (_, _) =>
        {
            folder.Color = "";
            _store.Save();
            BuildFavTree();
        };
        root.Items.Add(def);

        var custom = new MenuItem { Header = "自定义颜色…" };
        custom.Click += (_, _) =>
        {
            var start = ParseHexColor(folder.Color) ?? AccentTheme.Base;
            root.IsSubmenuOpen = false;
            Dispatcher.BeginInvoke(new Action(() =>
                ShowColorPopupCore(start, hex =>
                {
                    folder.Color = hex;
                    _store.Save();
                    BuildFavTree();
                })), System.Windows.Threading.DispatcherPriority.Background);
        };
        root.Items.Add(custom);
        menu.Items.Add(root);
    }

    /// <summary>左欄資料夾圓點畫刷：僅使用者手動設過顏色時才顯示，預設透明（不標記顏色）。</summary>
    private System.Windows.Media.Brush FolderDotBrush(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return System.Windows.Media.Brushes.Transparent;
        if (_store.FolderColors is { Count: > 0 } &&
            _store.FolderColors.TryGetValue(path, out var hex) &&
            !string.IsNullOrWhiteSpace(hex))
            return BrushOf(hex, System.Windows.Media.Brushes.Transparent);
        return System.Windows.Media.Brushes.Transparent;
    }

    /// <summary>
    /// 子文件夹/子群组的自动配色：用户设过就用设的，否则按**路径哈希**从调色板取一个稳定色。
    /// 这样同一层、不同层的文件夹颜色都不一样，且重启后不变（v1.0.4.2）。
    /// </summary>
    private System.Windows.Media.Brush FolderBrushAuto(string path, int index = -1)
    {
        var accent = TryBrush("Accent") ?? System.Windows.Media.Brushes.Gray;
        if (string.IsNullOrWhiteSpace(path)) return accent;

        if (_store.FolderColors is { Count: > 0 } &&
            _store.FolderColors.TryGetValue(path, out var hex) &&
            !string.IsNullOrWhiteSpace(hex))
            return BrushOf(hex, accent);

        int idx = index >= 0
            ? index % PaletteColors.Length
            : Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(path)) % PaletteColors.Length;

        return BrushOf(PaletteColors[idx].Hex, accent);
    }
    /// <summary>把 #RRGGBB 解析成 Color；格式不对返回 null。</summary>
    private static System.Windows.Media.Color? ParseHexColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        try
        {
            var conv = System.Windows.Media.ColorConverter.ConvertFromString(hex.Trim());
            if (conv is System.Windows.Media.Color c) return c;
        }
        catch { }
        return null;
    }

    // ── 自定义颜色浮层（v1.0.4.2）────────────────────────────
    // 不用独立 Window / ShowDialog：从菜单里开模态窗会卡死（实测两次，UI 线程被挂住）。
    // 这里用 Popup：非模态、点外部自动关闭，点「用这个颜色」立刻生效。
    private System.Windows.Controls.Primitives.Popup? _colorPopup;

    /// <summary>给文件夹开取色浮层。</summary>
    private void ShowColorPopup(string path, System.Windows.Media.Color initial)
    {
        var current = _store.FolderColors is { Count: > 0 } && _store.FolderColors.TryGetValue(path, out var cur) &&
                      TryParseHexPublic(cur, out var c0)
            ? c0
            : initial;

        ShowColorPopupCore(current, hex => SetFolderColor(path, hex));
    }

    /// <summary>群组版本：写进群组自己的 Color + 同步到它挂的文件夹。</summary>
    private void ShowColorPopupForGroup(Collection col, System.Windows.Media.Color initial)
    {
        var current = TryParseHexPublic(col.Color, out var c1) ? c1 : initial;

        ShowColorPopupCore(current, hex =>
        {
            col.Color = hex;
            foreach (var fp in col.Folders) _store.FolderColors[fp] = hex;
            _store.Save();
            ApplyFolderBrushes();
            if (_viewKind == ViewKind.Collection && _currentCollection is { } c5)
            {
                InvalidateViewSig();
                LoadCollectionView(c5, _collectionDir);
            }
            else if (_viewKind == ViewKind.Groups)
            {
                ShowGroupsLanding();
            }
        });
    }

    /// <summary>浮层核心：预览 + HEX + R/G/B + 两个按钮。输入框之间**不互相回写**。</summary>
    private void ShowColorPopupCore(System.Windows.Media.Color initial, Action<string> onPicked)
    {
        try { if (_colorPopup is not null) _colorPopup.IsOpen = false; } catch { }

        var hexPreview = new System.Windows.Media.SolidColorBrush(initial);

        var preview = new Border
        {
            Width = 46, Height = 46,
            CornerRadius = new CornerRadius(9),
            Background = hexPreview,
            BorderThickness = new Thickness(1),
            BorderBrush = TryBrush("PanelBorder") ?? System.Windows.Media.Brushes.Gray,
            HorizontalAlignment = HorizontalAlignment.Left
        };

        var hexBox = MakeInput($"#{initial.R:X2}{initial.G:X2}{initial.B:X2}");
        var rBox = MakeInput(initial.R.ToString(), 52);
        var gBox = MakeInput(initial.G.ToString(), 52);
        var bBox = MakeInput(initial.B.ToString(), 52);

        bool syncing = false;

        void Show(System.Windows.Media.Color c)
            => preview.Background = new System.Windows.Media.SolidColorBrush(c);

        // HEX 改动 → 预览 + 回填 RGB
        hexBox.TextChanged += (_, _) =>
        {
            if (syncing) return;
            if (!TryParseHexPublic(hexBox.Text, out var c)) return;

            syncing = true;
            try
            {
                if (rBox.Text != c.R.ToString()) rBox.Text = c.R.ToString();
                if (gBox.Text != c.G.ToString()) gBox.Text = c.G.ToString();
                if (bBox.Text != c.B.ToString()) bBox.Text = c.B.ToString();
            }
            finally { syncing = false; }

            Show(c);
        };

        // RGB 改动 → 预览 + 回填 HEX（谁在改听谁的，不再被 HEX 覆盖）
        void RgbChanged(object? s, TextChangedEventArgs e)
        {
            if (syncing) return;

            var c = System.Windows.Media.Color.FromRgb(
                ParseByteSafe(rBox.Text), ParseByteSafe(gBox.Text), ParseByteSafe(bBox.Text));

            syncing = true;
            try
            {
                string hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
                if (!string.Equals(hexBox.Text, hex, StringComparison.OrdinalIgnoreCase)) hexBox.Text = hex;
            }
            finally { syncing = false; }

            Show(c);
        }

        rBox.TextChanged += RgbChanged;
        gBox.TextChanged += RgbChanged;
        bBox.TextChanged += RgbChanged;

        var ok = MakeButton("用这个颜色", true);
        ok.Click += (_, _) =>
        {
            System.Windows.Media.Color c;
            if (!TryParseHexPublic(hexBox.Text, out c))
                c = System.Windows.Media.Color.FromRgb(ParseByteSafe(rBox.Text), ParseByteSafe(gBox.Text), ParseByteSafe(bBox.Text));

            string hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            if (_colorPopup is not null) _colorPopup.IsOpen = false;
            Dispatcher.BeginInvoke(new Action(() => onPicked(hex)), System.Windows.Threading.DispatcherPriority.Background);
        };

        var cancel = MakeButton("取消", false);
        cancel.Click += (_, _) => { if (_colorPopup is not null) _colorPopup.IsOpen = false; };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);

        var rgbRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        rgbRow.Children.Add(rBox); rgbRow.Children.Add(new Border { Width = 8 });
        rgbRow.Children.Add(gBox); rgbRow.Children.Add(new Border { Width = 8 });
        rgbRow.Children.Add(bBox);

        var content = new StackPanel { Width = 226 };
        content.Children.Add(new TextBlock
        {
            Text = "自定义颜色", FontSize = Typo.Card,
            Foreground = TryBrush("TextPrimary") ?? System.Windows.Media.Brushes.White,
            Margin = new Thickness(0, 0, 0, 10)
        });
        content.Children.Add(preview);
        content.Children.Add(new TextBlock
        {
            Text = "#RRGGBB 或 R / G / B", FontSize = Typo.CardMeta,
            Foreground = TryBrush("TextTertiary") ?? System.Windows.Media.Brushes.Gray,
            Margin = new Thickness(0, 10, 0, 4)
        });
        content.Children.Add(hexBox);
        content.Children.Add(rgbRow);
        content.Children.Add(buttons);

        var card = new Border
        {
            Background = TryBrush("MenuBg") ?? System.Windows.Media.Brushes.Black,
            BorderBrush = TryBrush("PanelBorder") ?? System.Windows.Media.Brushes.Gray,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12, 14, 12),
            Child = content
        };

        _colorPopup = new System.Windows.Controls.Primitives.Popup
        {
            // v1.0.4.2：浮层放窗口正中间（原来跟着鼠标，位置飘）
            Placement = System.Windows.Controls.Primitives.PlacementMode.Center,
            PlacementTarget = this,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = card
        };

        _colorPopup.IsOpen = true;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { hexBox.Focus(); hexBox.SelectAll(); } catch { }
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    private TextBox MakeInput(string text, double width = double.NaN) => new()
    {
        Text = text,
        FontSize = Typo.Card,
        Height = 28,
        Width = width,
        MinWidth = 60,
        VerticalContentAlignment = VerticalAlignment.Center,
        Padding = new Thickness(8, 0, 8, 0),
        Background = TryBrush("PanelBg"),
        Foreground = TryBrush("TextPrimary"),
        BorderBrush = TryBrush("PanelBorder"),
        BorderThickness = new Thickness(1),
        CaretBrush = TryBrush("Accent")
    };

    private Button MakeButton(string text, bool primary)
    {
        var bd = new Border
        {
            Height = 30,
            MinWidth = 72,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 0, 14, 0)
        };

        TextBlock label = new()
        {
            Text = text, FontSize = Typo.Side,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (primary)
        {
            bd.Background = TryBrush("Accent");
            label.Foreground = TryBrush("OnAccent") ?? System.Windows.Media.Brushes.White;
            label.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            bd.Background = TryBrush("PanelBg");
            bd.BorderBrush = TryBrush("PanelBorder");
            bd.BorderThickness = new Thickness(1);
            label.Foreground = TryBrush("TextSecondary") ?? System.Windows.Media.Brushes.Gray;
        }

        bd.Child = label;

        var btn = new Button
        {
            Content = bd,
            Cursor = System.Windows.Input.Cursors.Hand,
            Focusable = false,
            Margin = primary ? new Thickness(8, 0, 0, 0) : new Thickness(0)
        };

        var tpl = new ControlTemplate(typeof(Button));
        tpl.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));
        btn.Template = tpl;

        return btn;
    }
    private static byte ParseByteSafe(string? s)
        => byte.TryParse((s ?? "").Trim(), out var v) ? v : (byte)0;
    private static bool TryParseHexPublic(string? text, out System.Windows.Media.Color color)
    {
        color = System.Windows.Media.Colors.Transparent;
        var s = (text ?? "").Trim().TrimStart('#');
        if (s.Length == 3) s = $"{s[0]}{s[0]}{s[1]}{s[1]}{s[2]}{s[2]}";
        if (s.Length != 6) return false;
        if (!byte.TryParse(s.Substring(0, 2), System.Globalization.NumberStyles.HexNumber, null, out var r)) return false;
        if (!byte.TryParse(s.Substring(2, 2), System.Globalization.NumberStyles.HexNumber, null, out var g)) return false;
        if (!byte.TryParse(s.Substring(4, 2), System.Globalization.NumberStyles.HexNumber, null, out var b)) return false;
        color = System.Windows.Media.Color.FromRgb(r, g, b);
        return true;
    }

    /// <summary>群组版本：取到颜色后写进群组自己的 Color，并同步到它挂的文件夹颜色表。</summary>


    /// <summary>
    /// 一个群组"下面一共有多少音效"：自己的散条目 + 挂的文件夹（含子目录）里的 + 所有子群组的。
    /// 带访问集合，数据成环也不会无限递归（v1.0.4.2）。
    /// </summary>
    private int CollectionTotalCount(Collection col)
    {
        var tree = CollectGroupTree(col);
        return GroupFolderResolver.CountCollectionTotal(tree.Paths, tree.Folders, tree.ExcludedPaths, CountIndexedFolder);
    }

    /// <summary>
    /// 群组的完整层级标签：`武器 › 刀剑动作`。
    /// 菜单里只显示名字的话，根群组和子群组看起来一样，分不清（v1.0.4.2）。
    /// </summary>
    private string GroupChainLabel(Collection col)
    {
        var parts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cur = col;
        int guard = 0;

        while (cur is not null && guard++ < 32 && seen.Add(cur.Id))
        {
            parts.Insert(0, cur.Name);
            cur = string.IsNullOrEmpty(cur.ParentId)
                ? null
                : _store.Collections.FirstOrDefault(x =>
                    string.Equals(x.Id, cur.ParentId, StringComparison.OrdinalIgnoreCase));
        }

        return string.Join(" › ", parts);
    }

    /// <summary>
    /// 这条音效到底属于哪些群组（v1.0.4.2）：
    /// - 直接加进来的 → ByFolder=false
    /// - 通过"整个文件夹"进来的 → ByFolder=true，Folder=那个文件夹
    /// 跨子群组也能找到（图 1 里散件其实挂在子群组上，删父群组自然删不掉）。
    /// </summary>
    private List<(Collection Col, bool ByFolder, string? Folder, bool Direct)> GroupsContaining(IEnumerable<string> files)
    {
        var result = new List<(Collection, bool, string?, bool)>();
        var fileList = files.ToList();

        foreach (var c in _store.Collections)
        {
            bool direct = fileList.Any(f => c.Paths.Any(p => string.Equals(p, f, StringComparison.OrdinalIgnoreCase)));

            string? folder = c.Folders.FirstOrDefault(d =>
                fileList.Any(f => IsUnder(f, d) && !c.ExcludedPaths.Any(x => string.Equals(x, f, StringComparison.OrdinalIgnoreCase))));

            if (direct || folder is not null)
                result.Add((c, folder is not null, folder, direct));
        }

        return result;
    }

    /// <summary>
    /// 把若干音效从指定群组里移除：直接条目删路径；文件夹型的先问一句，再解除整个文件夹。
    /// 找不到任何可删的东西时**如实提示**，不再假报成功（v1.0.4.2）。
    /// </summary>
    private void RemoveFromGroups(IEnumerable<string> files, List<(Collection Col, bool ByFolder, string? Folder, bool Direct)> owners)
    {
        var fileList = files.ToList();
        int handled = 0;
        var folderAsks = new List<(Collection Col, string Folder)>();

        foreach (var o in owners)
        {
            foreach (var file in fileList)
            {
                int n = o.Col.Paths.RemoveAll(p => string.Equals(p, file, StringComparison.OrdinalIgnoreCase));
                handled += n;
            }

            // 走「从群组中移除（含整个文件夹）」时，文件夹本身和里面的成员一起离开
            if (o.ByFolder && o.Folder is not null)
                folderAsks.Add((o.Col, o.Folder));
        }

        bool folderConfirmed = false;

        if (folderAsks.Count > 0)
        {
            var first = folderAsks[0];
            string folderName = System.IO.Path.GetFileName(first.Folder.TrimEnd('\\', '/'));

            bool ok = Dialogs.MessageDialog.Confirm(this, "从类别中移除",
                $"选中的音效来自类别挂的文件夹「{folderName}」。\n\n" +
                $"要把整个文件夹从「{GroupChainLabel(first.Col)}」里移除吗？（只解除关联，不删除磁盘上的文件）",
                "移除文件夹", "取消");

            if (ok)
            {
                foreach (var (col, folder) in folderAsks)
                {
                    col.Folders.RemoveAll(x => string.Equals(x, folder, StringComparison.OrdinalIgnoreCase));

                    // 成员是逐条的，所以要把落在这个文件夹下的成员一起删掉（含子群组）
                    foreach (var node in GroupTreeNodes(col))
                        node.Paths.RemoveAll(p => IsUnder(p, folder) || string.Equals(p, folder, StringComparison.OrdinalIgnoreCase));
                }

                folderConfirmed = true;
                handled += fileList.Count;
            }
        }

        if (handled == 0)
        {
            Services.Log.Info("群组", $"移除未生效：{fileList.Count} 条没有匹配到任何群组条目");
            ShowToast("没有可移除的类别条目");
            return;
        }

        _store.Save();
        Services.Log.Info("群组", $"移除完成：{handled} 条（含解除文件夹 {folderConfirmed}）");
        RefreshCollections();

        if (_currentCollection is not null)
        {
            InvalidateViewSig();
            LoadCollectionView(_currentCollection, _collectionDir);
        }

        ShowToast(handled > 1 ? $"已移除 {handled} 个" : "已移除");
    }

    /// <summary>
    /// 把单条音效从群组里删掉（v1.0.4.3）。
    /// 群组成员是**逐条文件**：加文件夹只是当时批量加进来，加完之后每条都是散件，
    /// 所以这里就是把这几个路径从群组的成员列表里删掉，别的什么都不用动。
    /// （文件夹卡片还在，它显示的是"这个文件夹下还剩几条"；磁盘文件一个不动。）
    /// </summary>
    private void RemoveOneFromGroup(Collection col, IEnumerable<string> files)
    {
        // 记到"你正在看的这个群组"上：父群组会把子群组的内容一起显示，
        // 记到子群组虽然数据上对，但用户在当前页面看不到变化（踩过）。
        if (_currentCollection is not null && _viewKind == ViewKind.Collection)
            col = _currentCollection;

        var fileList = files.Where(f => !string.IsNullOrWhiteSpace(f))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
        if (fileList.Count == 0) return;

        // 子群组里也可能有同一批文件（父群组显示的是整棵子树），一起处理
        int removed = 0;
        foreach (var node in GroupTreeNodes(col))
        {
            var exSet = new HashSet<string>(node.ExcludedPaths, StringComparer.OrdinalIgnoreCase);
            foreach (var file in fileList)
            {
                int n = node.Paths.RemoveAll(p => string.Equals(p, file, StringComparison.OrdinalIgnoreCase));
                removed += n;

                if (node.Folders.Any(f => GroupFolderResolver.IsUnderOrSame(file, f)) && exSet.Add(file))
                {
                    node.ExcludedPaths.Add(file);
                    if (n == 0) removed++;
                }
            }
        }

        if (removed == 0)
        {
            Services.Log.Info("群组", $"移除未生效：{fileList.Count} 条本来就不在群组「{col.Name}」里");
            ShowToast("这一条不在这个类别里");
            return;
        }

        _store.Save();
        Services.Log.Info("群组", $"移除 {removed} 条：群组「{col.Name}」");
        RefreshCollections();

        InvalidateViewSig();
        if (_currentCollection is not null && _viewKind == ViewKind.Collection)
            LoadCollectionView(_currentCollection, _collectionDir);
        else
            LoadCollectionView(col);

        ShowToast(removed > 1 ? $"已移除 {removed} 个" : "已移除");
    }

    /// <summary>这个群组自己 + 所有子孙群组（带访问集合，数据成环也不会挂死）。</summary>
    private List<Collection> GroupTreeNodes(Collection root)
    {
        var list = new List<Collection>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Walk(Collection c)
        {
            if (c is null || !seen.Add(c.Id)) return;
            list.Add(c);

            foreach (var child in _store.Collections.Where(x =>
                         string.Equals(x.ParentId, c.Id, StringComparison.OrdinalIgnoreCase)))
                Walk(child);
        }

        Walk(root);
        return list;
    }
}


