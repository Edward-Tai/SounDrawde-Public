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

/// <summary>左栏树与库管理（拆分出来的，逻辑未改）</summary>
public partial class MainWindow
{
    private LibraryItem? AddLibraryNode(string root)
    {
        // 防御：已经是某个已登记库的子目录 → 不要当新库登记（否则那些文件会从"全部音效"里消失）
        var owner = _libs.Keys
            .Where(k => root.StartsWith(k.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(k => k.Length)
            .FirstOrDefault();
        if (owner is not null && _libs.TryGetValue(owner, out var ownerLib)) return ownerLib;

        root = Indexer.Normalize(root);
        if (_libs.TryGetValue(root, out var existing)) return existing;

        var lib = new LibraryItem { Name = _store.NameOf(root), RootPath = root };
        var perDir = FolderCountsOf(root);

        var rootNode = new FolderItem
        {
            Name = lib.Name,
            Path = root,
            IsLibrary = true,
            Depth = 0,
            IsExpanded = true
        };
        lib.Root = rootNode;
        BuildChildren(rootNode, perDir);
        rootNode.IsExpanded = true;
        rootNode.HasChildren = rootNode.Children.Count > 0;
        rootNode.FileCount = CountForFolder(perDir, root);

        lib.TotalFiles = rootNode.FileCount;
        _libs[root] = lib;

        // 侧栏 = 可见节点平铺（库 → 已展开的子文件夹…）
        RebuildSidebar();

        if (!_store.Libraries.Contains(root, StringComparer.OrdinalIgnoreCase))
        {
            _store.Libraries.Add(root);
            _store.Save();
        }
        return lib;
    }
    /// <summary>
    /// 导入一个库。顺序改成「先扫描、扫完再出现」：
    /// 以前是先插进左栏、立刻切视图，然后才扫描 —— 用户看到的是"空库 + 忽然跳出进度条"。
    /// </summary>
    private enum ScanOutcome { Completed, Cancelled, Failed }

    private async Task AddLibraryAsync(string root, bool select = true)
    {
        Services.Log.Info("导入", $"开始添加库 root={root}");

        string norm = Indexer.Normalize(root);
        if (_libs.TryGetValue(norm, out var existingLib))
        {
            ShowToast($"素材库「{existingLib.Name}」已在目录中");
            if (select) ShowLibrary(existingLib.RootPath);
            return;
        }
        var owner = _libs.Keys
            .Where(k => norm.StartsWith(k.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(k => k.Length)
            .FirstOrDefault();
        if (owner is not null && _libs.TryGetValue(owner, out var ownerLib))
        {
            ShowToast($"此文件夹已包含在素材库「{ownerLib.Name}」中");
            if (select) ShowLibrary(ownerLib.RootPath);
            return;
        }

        var pack = PackScanner.Scan(root);
        if (pack.Version.Length > 0 || pack.Name.Length > 0)
            _store.LibraryNames[Indexer.Normalize(root)] = pack.DisplayName;
        Services.Log.Info("导入",
            $"素材包识别 name={pack.Name} version={pack.Version} audio={pack.AudioCount} " +
            $"封面={(pack.CoverPath.Length > 0 ? System.IO.Path.GetFileName(pack.CoverPath) : "无")} " +
            $"授权={(pack.LicenseFiles.Count > 0 ? string.Join(",", pack.LicenseFiles.Select(System.IO.Path.GetFileName)) : "无")}");

        // ① 先扫描：这段时间左栏里**不会**出现这个库，只有顶部进度条
        // 索引库不可用时绝对不能假装导入成功（否则用户看到"成功"但全是空文件夹）
        if (_indexer is null)
        {
            Services.Log.Error("导入", "索引库不可用（_indexer 为 null），已中止导入");
            Dialogs.MessageDialog.Show(this, "索引库打不开，导入已中止",
                "声渊的索引库（index.db）这次没能打开，导入会得到空文件夹，所以先停下。\n\n" +
                "常见原因：上次被强制结束，留下了损坏的缓存文件；或磁盘空间 / 权限异常。\n" +
                "重启软件会自动尝试修复（坏库改名留档为 index.db.broken-时间），再导入一次即可。",
                "知道了", () => { });
            return;
        }

        var outcome = await ScanRootAsync(root);
        if (outcome != ScanOutcome.Completed)
        {
            Services.Log.Info("导入", $"扫描未完成（{outcome}），不添加这个库");
            return;
        }

        // ② 扫描完成后再把库放出来，此时文件数、子文件夹、波形都已经是准的
        var lib = AddLibraryNode(root);
        if (lib is null) { Services.Log.Warn("导入", "新建库节点失败，已返回"); return; }

        _perDirCache.Clear();
        RefreshLibraryCounts(lib.RootPath);
        BumpDataVersion();          // 新导入的库要让搜索缓存失效
        Services.Log.Info("导入", $"扫描完成并已加入左栏 文件数={lib.TotalFiles} 子文件夹={lib.Root?.Children.Count}");

        if (select) ShowLibrary(lib.RootPath);
        else if (_side.Count > 0 && FolderList.SelectedIndex < 0) SyncSidebarSelection(lib.Root);

        // P2：库已经出现在界面上了，UCS 分類與波形放后台补（不 await，用户立刻能用）
        StartUcsBackfill();
        _ = FillPeaksAsync(lib.RootPath);

        Services.Log.Info("导入", $"完成 统计={ContentStat.Text}");

        // 素材包识别放在最后：它以前挡在扫描前面，用户看到的是扫描前的空视图（v0.36 修）
        ShowPackInfo(root);
    }

    /// <summary>扫描单个库；返回完成、取消或失败。</summary>
    private async Task<ScanOutcome> ScanRootAsync(string root)
    {
        if (_indexer is null) return ScanOutcome.Failed;

        _scanRunning = true;
        _scanCts = new CancellationTokenSource();
        _scanPillTimer.Start();          // 0.35 秒后才出现，小库不会闪一下
        try
        {
            ScanResult result;
            try
            {
                var progress = new Progress<ScanProgress>(UpdateScanUi);
                result = await _indexer.ScanAsync(root, progress, _scanCts.Token);
            }
            catch (Exception ex)
            {
                CrashLog("扫描失败：" + root + "\n" + ex);
                Dialogs.MessageDialog.Show(this, "扫描文件夹失败",
                    $"无法扫描「{Path.GetFileName(root.TrimEnd('\\', '/'))}」：\n{ex.Message}\n\n" +
                    "请确认文件夹存在且有读取权限，或导出诊断包查看详细日志。",
                    "知道了", () => { });
                return ScanOutcome.Failed;
            }

            LogStartup($"扫描 {Path.GetFileName(root)}：共 {result.Total} 个 / 新增 {result.Added} / 变更 {result.Changed} / 移除 {result.Removed} / {result.Elapsed.TotalMilliseconds:0} ms");

            if (result.Cancelled)
            {
                ShowToast("已取消扫描");
                return ScanOutcome.Cancelled;
            }

            return ScanOutcome.Completed;
        }
        finally
        {
            _scanRunning = false;
            EndScanPill();
        }
    }
    /// <summary>左栏四个列表互斥：选中一个就把其它三个的选中清掉，否则会出现两处高亮（v0.57）。</summary>
    private void ClearOtherSidebarLists(object? keep)
    {
        if (!ReferenceEquals(keep, QuickList))
        {
            bool o = _suppressQuick; _suppressQuick = true;
            try { QuickList.SelectedIndex = -1; } finally { _suppressQuick = o; }
        }
        if (!ReferenceEquals(keep, SmartList))
        {
            bool o = _suppressPickers; _suppressPickers = true;
            try { SmartList.SelectedIndex = -1; } finally { _suppressPickers = o; }
        }
        if (!ReferenceEquals(keep, CollectionList))
        {
            bool o = _suppressSidebar; _suppressSidebar = true;
            try { CollectionList.SelectedIndex = -1; } finally { _suppressSidebar = o; }
        }
        if (!ReferenceEquals(keep, FolderList))
        {
            bool o = _suppressSidebar; _suppressSidebar = true;
            try { FolderList.SelectedIndex = -1; } finally { _suppressSidebar = o; }
        }
    }

    private void ClearSidebarSelection()
    {
        bool old = _suppressSidebar;
        _suppressSidebar = true;
        try { FolderList.SelectedIndex = -1; }
        finally { _suppressSidebar = old; }
    }
    private void SyncSidebarSelection(FolderItem? node, bool scrollIntoView = true)
    {
        if (node is null) return;

        bool needRebuild = false;
        for (var p = node.Parent; p is not null; p = p.Parent)
        {
            if (!p.IsExpanded) { p.IsExpanded = true; needRebuild = true; }
        }
        if (needRebuild) RebuildSidebarCore();

        int idx = _side.IndexOf(node);
        if (idx < 0) return;

        bool old = _suppressSidebar;
        _suppressSidebar = true;
        try
        {
            FolderList.SelectedIndex = idx;
            if (scrollIntoView) FolderList.ScrollIntoView(node);
        }
        finally { _suppressSidebar = old; }
    }
    private void RefreshSmartFolders()
    {
        if (_db is null) return;

        List<SmartFolder> list;
        try { list = _db.SavedQueries().Select(q => new SmartFolder(q.Id, q.Name, q.Query)).ToList(); }
        catch (Exception ex) { CrashLog("读智能文件夹失败：" + ex.Message); return; }

        SmartSection.Visibility = Visibility.Collapsed;   // v1.0.4：这个模块已下线
        SmartList.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SmartEmptyHint.Visibility = list.Count > 0 ? Visibility.Collapsed : Visibility.Visible;

        _suppressPickers = true;
        try
        {
            SmartList.ItemsSource = list;
            SmartList.SelectedIndex = -1;
        }
        finally { _suppressPickers = false; }
    }
    private void SmartList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPickers) return;
        ClearOtherSidebarLists(SmartList);
        if (SmartList.SelectedItem is not SmartFolder f) return;

        EnterGlobalSearch(f.Query, recordNav: true);
        FocusKeyboard(true);
    }
    private void SmartList_RightClick(object sender, MouseButtonEventArgs e)
    {
        // 右键先把鼠标下面那一行选中，否则点没选中的行什么都不弹（和群组一样的坑）
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) is { DataContext: SmartFolder hit })
        {
            bool old = _suppressPickers;
            _suppressPickers = true;
            try { SmartList.SelectedItem = hit; }
            finally { _suppressPickers = old; }
        }

        if (SmartList.SelectedItem is not SmartFolder f) return;
        e.Handled = true;

        var menu = new ContextMenu();
        var del = new MenuItem { Header = $"删除「{f.Name}」" };
        del.Click += (_, _) =>
        {
            try { _db?.DeleteQuery(f.Name); } catch { }
            RefreshSmartFolders();
        RefreshCollections();
        };
        menu.Items.Add(del);

        menu.PlacementTarget = SmartList;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }
    private void LibraryMenu_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not FolderItem node || !node.IsLibrary) return;

        var menu = new ContextMenu();

        var rename = new MenuItem { Header = "重命名库…" };
        rename.Click += (_, _) => RenameLibrary(node);
        menu.Items.Add(rename);

        var rescan = new MenuItem { Header = "重新扫描这个库（检测变更）" };
        rescan.Click += (_, _) => RescanLibrary(node);
        menu.Items.Add(rescan);

        var open = new MenuItem { Header = "在资源管理器中打开" };
        open.Click += (_, _) => RevealFolder(node.Path);
        menu.Items.Add(open);

        menu.Items.Add(new Separator());

        var remove = new MenuItem { Header = "移除库…" };
        remove.Click += (_, _) => RemoveLibrary(node);
        menu.Items.Add(remove);

        menu.PlacementTarget = (UIElement)sender;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }
    private void FolderList_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (Environment.GetEnvironmentVariable("SV_CRUMB_LOG") == "1")
        {
            try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "sv-libmenu.txt"), "right-click src=" + e.OriginalSource?.GetType().Name + "\n"); }
            catch { }
        }
        if (e.OriginalSource is not DependencyObject src) return;
        var row = FindAncestor<ListBoxItem>(src);
        if (row?.DataContext is not FolderItem node) return;

        // v1.0.4：只弹菜单，不改选中 —— 右键不能像左键那样切视图
        e.Handled = true;
        var menu = new ContextMenu();

        if (node.IsAllFiles)
        {
            var openTab = new MenuItem { Header = "在新标签页打开" };
            openTab.Click += (_, _) => OpenViewInNewTab(new ViewTab { Title = Lang.T("全部音档"), Kind = "all" });
            menu.Items.Add(openTab);
            menu.PlacementTarget = row;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            menu.IsOpen = true;
            return;
        }

        if (node.IsLibrary)
        {
            var rename = new MenuItem { Header = "重命名库…" };
            rename.Click += (_, _) => RenameLibrary(node);
            menu.Items.Add(rename);

            var rescan = new MenuItem { Header = "重新扫描这个库（检测变更）" };
            rescan.Click += (_, _) => RescanLibrary(node);
            menu.Items.Add(rescan);

            menu.Items.Add(new Separator());
        }
        else
        {
            var rescanDir = new MenuItem { Header = "重新扫描此文件夹（检测变更）" };
            rescanDir.Click += (_, _) => RescanFolder(node);
            menu.Items.Add(rescanDir);
        }

        // v1.0.4：整个文件夹（含子文件夹）加进群组 —— 不用一条条挑
        var toGroup = new MenuItem { Header = "整个文件夹加入类别…" };
        toGroup.Click += (_, _) => ShowAddFolderToGroupMenu(node);
        menu.Items.Add(toGroup);

        var toFav = new MenuItem { Header = "收藏到" };
        BuildFolderFavMenu(toFav, node.Path);
        menu.Items.Add(toFav);

        // v1.0.4.3：整个文件夹设 UCS 分类（按文件夹推断，批量填分类）
        var toUcs = new MenuItem { Header = "整个文件夹设 UCS 分类…" };
        toUcs.Click += (_, _) => ShowSetFolderUcsMenu(node);
        menu.Items.Add(toUcs);

        // 聲學屬性背景分析（響度 / 峰值 / 調性 / 寬度，支援隨時停止與斷點續算）
        var acousticItem = _acousticBatchRunning
            ? new MenuItem { Header = $"停止声学属性分析（{_acousticBatchDone}/{_acousticBatchTotal}）" }
            : new MenuItem { Header = "分析声学属性（响度 / 调性 / 宽度）" };
        if (_acousticBatchRunning)
            acousticItem.Click += (_, _) => StopAcousticBatchAnalysis();
        else
            acousticItem.Click += (_, _) => StartAcousticBatchAnalysis(node.Path, node.Name);
        menu.Items.Add(acousticItem);

        var dupItem = new MenuItem { Header = "排查重复音档…" };
        dupItem.Click += (_, _) => OpenDuplicateDialog(node.Path, node.Name);
        menu.Items.Add(dupItem);

        // v1.0.4：在新标签页打开这个文件夹
        var inTab = new MenuItem { Header = "在新标签页打开" };
        inTab.Click += (_, _) => OpenFolderInNewTab(node);
        menu.Items.Add(inTab);

        // v1.0.4.2：子文件夹可以配色；库根（顶层）固定主题色，不出现这一项
        if (!node.IsLibrary) AppendFolderColorMenu(menu, node.Path);

        var open = new MenuItem { Header = "在资源管理器中打开" };
        open.Click += (_, _) => RevealFolder(node.Path);
        menu.Items.Add(open);

        var copy = new MenuItem { Header = "复制文件夹路径" };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(node.Path); }
            catch (Exception ex) { CrashLog("复制文件夹路径失败：" + ex.Message); ShowToast("复制失败"); }
        };
        menu.Items.Add(copy);

        if (node.IsLibrary)
        {
            menu.Items.Add(new Separator());
            var remove = new MenuItem { Header = "移除库…" };
            remove.Click += (_, _) => RemoveLibrary(node);
            menu.Items.Add(remove);
        }

        menu.PlacementTarget = row;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }
    private void RenameLibrary(FolderItem node)
    {
        var current = _store.NameOf(node.Path);
        var name = InputDialog.Ask(this, "重命名库", "只改声渊里显示的名字，磁盘上的文件夹不受影响。", current, "改好");
        if (name is null || name == current) return;

        _store.LibraryNames[node.Path] = name;
        _store.Save();

        if (_libs.TryGetValue(node.Path, out var lib) && lib.Root is not null)
        {
            lib.Name = name;
            lib.Root.Name = name;
        }

        RebuildSidebar();

        if (_lib?.RootPath.Equals(node.Path, StringComparison.OrdinalIgnoreCase) == true)
            ShowLibrary(node.Path);      // 标题、面包屑跟着换
    }
    private void RescanLibrary(FolderItem node)
    {
        _ = ScanScopeWithUiAsync(node.Path, node.Path, showSummaryToast: true);
    }

    private void RescanFolder(FolderItem node)
    {
        var libRoot = LibraryOf(node)?.RootPath;
        if (string.IsNullOrEmpty(libRoot)) return;
        _ = ScanScopeWithUiAsync(libRoot, node.Path, showSummaryToast: true);
    }
    /// <summary>
    /// 删库时把这个库的用户数据一起清掉：播放记录、评分收藏、标签关联、群组引用。
    /// 不清的话，重新导入同一个文件夹会记着上次的状态。
    /// </summary>
    private (int Assets, int Played, int ColItems, int Tags) PurgeLibraryData(string root)
    {
        var purged = _store.PurgeLibrary(root);

        int tags = 0;
        try { tags = _db?.DropTagsUnder(Indexer.Normalize(root)) ?? 0; }
        catch (Exception ex) { Services.Log.Warn("删库", "清标签失败", ex); }

        Services.Log.Info("删库",
            $"清理数据 评分收藏={purged.Assets} 播放记录={purged.Played} " +
            $"群组引用={purged.CollectionItems} 标签关联={tags}");

        return (purged.Assets, purged.Played, purged.CollectionItems, tags);
    }
    private void RemoveLibrary(FolderItem node)
    {
        var name = _store.NameOf(node.Path);
        var tooltip = $"声渊里不再显示「{name}」以及它的索引（评分、标签也会一起清掉）。\n磁盘上的文件不会被删除。";

        if (!MessageDialog.Confirm(this, "移除这个库", tooltip, "移除", "取消")) return;
        Services.Log.Info("删库", $"移除库 name={name} path={node.Path}（磁盘文件不动）");
        PurgeLibraryData(node.Path);
        BumpDataVersion();
        _store.Libraries.RemoveAll(p => p.Equals(node.Path, StringComparison.OrdinalIgnoreCase));
        _store.LibraryNames.Remove(node.Path);
        _store.Save();

        try { _db?.DropLibrary(Indexer.Normalize(node.Path)); }
        catch (Exception ex) { CrashLog("移除库时清索引失败：" + ex.Message); }

        _libs.Remove(node.Path);
        if (_lib?.RootPath.Equals(node.Path, StringComparison.OrdinalIgnoreCase) == true) _lib = null;
        _perDirCache.Clear();

        RebuildSidebar();

        if (_libs.Count == 0) { ClearSearch(); ShowEmpty(); }
        else
        {
            var first = _libs.Values.First();
            if (first.Root is not null) ShowLibrary(first.RootPath);
        }
    }
/// <summary>底部动作按钮：按当前页签分发（目录建库 / 类别新建类别 / 收藏新建收藏夹）。</summary>
    private void SideBottom_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_sidePane == "groups") CreateNewCollection();
        else if (_sidePane == "fav") CreateFavFolder(preset: null);
        else _ = OpenAddLibraryDialogAsync();
        FocusKeyboard(true);
    }

    private async Task OpenAddLibraryDialogAsync()
    {
        var dlg = new OpenFolderDialog { Title = Lang.T("选择一个素材包文件夹") };
        if (dlg.ShowDialog() == true) await AddLibraryAsync(dlg.FolderName);
    }

    private async void AddLibrary_Click(object sender, MouseButtonEventArgs e)
    {
        await OpenAddLibraryDialogAsync();
    }

    private async void AddLibraryBtn_Click(object sender, RoutedEventArgs e)
    {
        await OpenAddLibraryDialogAsync();
    }
    /// <summary>诊断用：左栏任何鼠标按下都会经过这里，先看点击到底落到哪一层。</summary>
    private bool _sidebarUserClick;

    private void Sidebar_PreviewDown(object sender, MouseButtonEventArgs e)
    {
        SetKeyZone(KeyZone.Sidebar);
        var src = e.OriginalSource as DependencyObject;
        var name = (src as FrameworkElement)?.Name ?? "";
        var type = src?.GetType().Name ?? "?";

        var lbi = src is null ? null : FindAncestor<ListBoxItem>(src);
        var tvi = src is null ? null : FindAncestor<TreeViewItem>(src);

        Log.Info("左栏", $"按下 source={type}#{name} ListBoxItem={(lbi is null ? "无" : "有")} TreeViewItem={(tvi is null ? "无" : "有")}");

        // 模板层没把点击变成选中（见开发记录 §49）→ 这里补上，后续 SelectionChanged 照常导航。
        if (lbi is not null)
        {
            _sidebarUserClick = true;

            // 群組區與收藏區的可拖曳列放行給各自的 PreviewMouseDown 接管（否則會吞掉首次按下導致無法直接拖曳）
            var ownerList = ItemsControl.ItemsControlFromItemContainer(lbi);
            if ((ReferenceEquals(ownerList, CollectionList) || ReferenceEquals(ownerList, FavList))
                && !IsNoDragSource(src)
                && IsSidebarRowDraggable(lbi.DataContext))
                return;

            if (!lbi.IsSelected)
            {
                lbi.IsSelected = true;
                e.Handled = true;
            }
        }
    }


    private void FolderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var fromUser = _sidebarUserClick;
        _sidebarUserClick = false;

        Log.Info("左栏", $"目录行选中 → suppress={_suppressSidebar} fromUser={fromUser} item={FolderList?.SelectedItem}");

        if (_suppressSidebar && !fromUser) return;           // 程序性同步高亮时不要再触发导航
        ClearOtherSidebarLists(FolderList);
        if (FolderList?.SelectedItem is not FolderItem f) return;
        FocusKeyboard(true);

        if (_sidebarKeyNav)
        {
            ScheduleSidebarNav(() =>
            {
                if (!string.Equals(_sidePane, "nav", StringComparison.OrdinalIgnoreCase)) return;
                if (!ReferenceEquals(FolderList.SelectedItem, f)) return;
                if (f.IsAllFiles)
                {
                    LoadAllView();
                    SyncActiveTabFromView();
                    CaptureActiveTab();
                    SaveTabs();
                }
                else if (f.IsLibrary) ShowLibrary(f.Path);
                else OpenFolder(f, autoExpand: false);
            });
            return;
        }

        CancelPendingSidebarNav();
        if (f.IsAllFiles)
        {
            LoadAllView();
            SyncActiveTabFromView();
            CaptureActiveTab();
            SaveTabs();
        }
        else if (f.IsLibrary) ShowLibrary(f.Path);
        else OpenFolder(f);
    }

    /// <summary>將目錄區中所有已展開的資料夾（含最外層庫根）全部收起，不切換右側目前視圖。</summary>
    private void CollapseAllFolders_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboard(true);
        var prevSelected = FolderList?.SelectedItem as FolderItem;

        int collapsed = 0;
        foreach (var lib in _libs.Values)
            collapsed += FolderItem.CollapseSubtree(lib.Root);

        if (collapsed <= 0) return;

        RebuildSidebarCore();

        if (FolderList is not null)
        {
            bool old = _suppressSidebar;
            _suppressSidebar = true;
            try
            {
                if (prevSelected is not null && _side.IndexOf(prevSelected) < 0)
                {
                    var libRoot = LibraryOf(prevSelected)?.Root;
                    FolderList.SelectedItem = (libRoot is not null && _side.IndexOf(libRoot) >= 0) ? libRoot : null;
                }
                if (_side.Count > 0)
                    FolderList.ScrollIntoView(_side[0]);
            }
            finally { _suppressSidebar = old; }
        }
    }
}

