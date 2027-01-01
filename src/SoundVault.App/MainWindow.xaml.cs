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

public partial class MainWindow : Window
{

    private readonly RangeObservableCollection<FolderItem> _side = new();
    private readonly ObservableCollection<FolderItem> _subFolders = new();
    private readonly RangeObservableCollection<AssetItem> _view = new();
    private readonly List<AssetItem> _all = new();
    private readonly HashSet<AssetItem> _selected = new();
    private readonly Dictionary<string, LibraryItem> _libs = new(StringComparer.OrdinalIgnoreCase);

    private readonly AudioEngine _audio = new();
    private readonly Store _store = LoadStore();
    private static Store LoadStore()
    {
        var s = Store.Load();
        Services.Lang.Set(s.LangCode);
        Controls.SmoothScroll.Enabled = s.ScrollAnim;
        Controls.SmoothScroll.DurationMs = s.ScrollAnimMs > 0 ? s.ScrollAnimMs : 140;
        return s;
    }

    private void RefreshLocalizedDynamicUi()
    {
        if (UcsList is not null && _ucsNodes.Count > 0) BuildUcsTree(forceReload: false);
        if (TagGroupList is not null) { RebuildTagSwatches(); BuildTagPanel(); UpdateTagModeButtons(); }
        if (FxPresetBox is not null) { FillPresetBox(); UpdateDragApplyText(); UpdatePreviewLenText(); UpdateAbText(); RebuildFxPanes(); }
        if (_detailItem is not null) ShowUcsEditor(_detailItem);
    }
    private readonly DispatcherTimer _hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private readonly DispatcherTimer _scanPillTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private bool _frameHooked;
    private string _lastTime = "";
    private static readonly System.Diagnostics.Stopwatch BootClock = System.Diagnostics.Stopwatch.StartNew();
    private TimeSpan _lastFrameTime = TimeSpan.MinValue;
    private readonly PlayheadClock _playhead = new();

    private IndexDb? _db;
    private Indexer? _indexer;
    private CancellationTokenSource? _scanCts;
    private bool _scanRunning;
    private bool _fillingPeaks;
    private readonly Services.PendingScanQueue _pendingScanQueue = new();
    private string _viewLibRoot = "";

    private LibraryItem? _lib;
    private AssetItem? _hoverItem;
    private AssetItem? _pinned;
    private AssetItem? _nowPlaying;
    private Collection? _currentCollection;
    private string? _collectionDir;      // 群组里当前进到的子文件夹（v1.0.4）   // 当前正在看的群组（用于「从群组中移除」）
    private AssetItem? _anchor;
    private AssetItem? _dragItem;
    private Point _pressPoint;
    private bool _canDrag;
    private AssetItem? _scrubbing;                 // 正在拖动定位的卡片
    private FrameworkElement? _scrubTarget;        // 拖动的那个波形元素（要释放鼠标捕获）
    private double _lastScrubMs = -1000;
    private readonly SoundVault.App.ViewModels.SearchViewModel _search = new();   // #51 搜索/筛选模型
    private readonly SoundVault.App.ViewModels.SelectionViewModel _selection = new(); // #51 选中集模型
    private bool _isDark = true;
    private bool _scanned;
    private bool _winBoundsReady;
    private bool _favoritesOnly;
    private bool _deep;
    private bool _volDragging;
    private bool _speedDragging;
    private bool _waveZoomDragging;
    private bool _sidebarLayoutReady;
    private float _mutedPrevVolume = 0.85f;
    private LoopMode _lastLoopOnMode = LoopMode.Whole;
    private int _relatedCount;    // 概念/相似度补出来的「可能相关」条数
    private readonly List<AssetItem> _lastRelatedItems = new();
    private bool _showRelated = true;   // 是否把「可能相关」一并列出来

    private int _fuzzyCount;      // 本次搜索里猜的条数
    private bool _imeComposing;      // 输入法正在组字
    private int _sortMode;              // 0 名称 / 1 时长 / 2 评分 / 3 导入顺序
    private bool _sortDesc;             // false = ↑ 升序，true = ↓ 降序
    private FolderItem? _currentFolder;
    private FolderItem? _allFilesNode;
    private ViewKind _viewKind = ViewKind.None;
    private enum ViewKind { None, Library, All, Recent, Favorites, Folder, Tags, TagDetail, Collection, Groups, Ucs, Similar }
    private bool _suppressQuick;            // 程序性改快捷入口选中时，别触发加载
    private bool _suppressSidebar;          // 程序性改选中时，别触发导航
    private bool _searchMode;               // 正在显示"整库搜索结果"
    /// <summary>快捷入口视图是否跨库（全部音效 / 收藏 / 最近导入 / 最近播放 / 标签 / 重复检查 / 搜索）。</summary>
    private bool _globalScope;
    private bool _suppressSearch;           // 程序性改搜索框时，别触发重载
    private ShortcutRegistry.ShortcutLookup _shortcuts = ShortcutRegistry.BuildLookup(null);
    private void RebuildShortcutLookup() => _shortcuts = ShortcutRegistry.BuildLookup(_store.CustomShortcuts);
    private readonly Dictionary<string, Dictionary<string, int>> _perDirCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, List<string>>> _childDirsCache = new(StringComparer.OrdinalIgnoreCase);

    public MainWindow()
    {
        InitializeComponent();

        // 后台/无人值守：窗口**从创建起**就不激活、不进任务栏、最小化。
        // 只靠 InitShell 里事后设置会有一瞬间的闪现（owner 在用时不能这样）。
        if (Environment.GetEnvironmentVariable("SV_BACKGROUND") == "1")
        {
            ShowActivated = false;
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
            Visibility = Visibility.Hidden;
        }

        RestoreWindowBounds();
        RebuildShortcutLookup();

        FolderList.ItemsSource = _side;
        SubFolderList.ItemsSource = _subFolders;
        AssetList.ItemsSource = _view;

        _hoverTimer.Tick += HoverTick;
        _scanPillTimer.Tick += OnScanPillTimer;

        _audio.PlaybackEnded += () => Dispatcher.BeginInvoke(() =>
        {
            _pinned = null;
            SyncPinFlags();
            SetPlaying(null);
            UpdatePlayIcon(false);
        });

        Activated += (_, _) => { FocusKeyboard(); UpdateSpotDawPillUi(); };
        Loaded += OnLoaded;
        LocationChanged += (_, _) => CaptureWindowBounds();
        SizeChanged += (_, _) => CaptureWindowBounds();
        StateChanged += (_, _) => { CaptureWindowBounds(); SyncMaxButton(); if (_winBoundsReady) _store.Save(); };
        Closing += (_, _) => { CaptureWindowBounds(); _store.Save(); };
        Closed += (_, _) => { _loadsClosed = true; CancelSharedLoad(); };
        Closed += (_, _) =>
        {
            CaptureWindowBounds();
            try { _scanCts?.Cancel(); } catch { }
            StopAcousticBatchAnalysis(waitForExit: true);
            CancelDetailTransients();
            CancelVisiblePeaksLoad();
            ShutdownSemantic();
            _audio.Dispose();
            _store.FlushSave();
            FlushAutoSync();
            _db?.Dispose();
        };

        UpdateSortLabel();
    }

    private void RestoreWindowBounds()
    {
        var wa = SystemParameters.WorkArea;
        double defW = Math.Min(1280, Math.Max(1040, wa.Width * 0.92));
        double defH = Math.Min(800, Math.Max(640, wa.Height * 0.92));

        Width = (_store.WinWidth is >= 1040 and <= 10000) ? _store.WinWidth.Value : defW;
        Height = (_store.WinHeight is >= 640 and <= 10000) ? _store.WinHeight.Value : defH;

        if (_store.WinLeft is double l && _store.WinTop is double t &&
            !double.IsNaN(l) && !double.IsNaN(t))
        {
            double vl = SystemParameters.VirtualScreenLeft;
            double vt = SystemParameters.VirtualScreenTop;
            double vw = SystemParameters.VirtualScreenWidth;
            double vh = SystemParameters.VirtualScreenHeight;
            if (l + Width >= vl + 80 && l <= vl + vw - 80 && t >= vt - 20 && t <= vt + vh - 60)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = l;
                Top = t;
            }
        }
    }

    private void CaptureWindowBounds()
    {
        if (!_winBoundsReady) return;
        if (WindowState == WindowState.Minimized) return;

        if (WindowState == WindowState.Maximized)
        {
            _store.WinMaximized = true;
            var rb = RestoreBounds;
            if (rb.Width >= MinWidth && rb.Height >= MinHeight &&
                !double.IsNaN(rb.Left) && !double.IsNaN(rb.Top))
            {
                _store.WinWidth = Math.Round(rb.Width);
                _store.WinHeight = Math.Round(rb.Height);
                _store.WinLeft = Math.Round(rb.Left);
                _store.WinTop = Math.Round(rb.Top);
            }
            return;
        }

        // 排除 Windows 最小化專用離屏座標（約 -32000, -32000），避免在過渡瞬間寫入設定
        if (WindowState == WindowState.Normal && Left > -30000 && Top > -30000 &&
            ActualWidth >= MinWidth && ActualHeight >= MinHeight)
        {
            _store.WinMaximized = false;
            _store.WinWidth = Math.Round(ActualWidth);
            _store.WinHeight = Math.Round(ActualHeight);
            _store.WinLeft = Math.Round(Left);
            _store.WinTop = Math.Round(Top);
        }
    }

    // ── 启动 ────────────────────────────────────────────────
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_scanned) return;
        _scanned = true;

        InitAutoSyncBeforeDb();

        var env = Environment.GetEnvironmentVariable("SV_THEME");
        _isDark = env is null
            ? !string.Equals(_store.Theme, "light", StringComparison.OrdinalIgnoreCase)
            : !string.Equals(env, "light", StringComparison.OrdinalIgnoreCase);
        ApplyTheme(_isDark);

        ApplyAccentFromStore();      // 启动时套上保存的主色与面板强度
        Topmost = _store.Topmost;    // 窗口置顶（#43）
        SyncPinButton();


        if (_store.SidebarWidth >= 150 && _store.SidebarWidth <= 800)
            SidebarColumn.Width = new GridLength(_store.SidebarWidth);
        if (PlayerRowDef is not null)
            PlayerRowDef.Height = new GridLength(Math.Clamp(_store.PlayerHeight, 116, 360));
        _sidebarLayoutReady = true;

        // v1.0.4：上次收起过左栏，这次照样收起（不回写配置）
        if (_store.SidebarCollapsed) ApplySidebarCollapsed(true, save: false);

        // v1.0.4：右栏停在哪一页、哪些面板开着
        ShowDetailTab(_store.DetailTab, save: false);

        // v1.0.4：左栏停在哪一页（目录 / 群组）
        ShowSidePane(_store.SidePane, save: false);

        // 初始化並套用左側欄頁籤與右下角播放列膠囊自訂順序
        InitStripReordering();
        ApplyStripOrders();

        // 按住波形上的选区块往外拖 = 拖出切片
        DetailWave.SelectionDragOut += DragSliceOut;
        DetailWave.ZoomChanged += z => UpdateWaveZoomUi(z);
        DetailWave.DoubleClicked += OnDetailWaveDoubleClick;

        if (FpsProbe) CompositionTarget.Rendering += ProbeFps;

        // 视图模式 / 常用搜索词 / 排序方向记忆
        _listMode = _store.ListView || Environment.GetEnvironmentVariable("SV_VIEW_TEST") == "1";
        NameColWidthPx = _store.NameColWidth;   // 名称列宽（可拖）
        InitListColumns();
        ApplyViewMode();
        RunResizeProbe();
        RunWaveProbe();
#if DEBUG
        RunNavProbe();       // v1.0.4：SV_NAV_TEST=1 时自检选中历史 / 定位 / 左栏折叠
#endif

        // 資料夾改名後，REAPER 橋接腳本還指向舊位置的話一併更新（背景跑）
        if (!AppPaths.Portable)
        {
            string reaperDir = _store.ReaperResourceDir ?? "";
            string oldData = Path.Combine(DataLocation.Root, DataLocation.OldFolderName);
            if (!string.Equals(oldData, AppPaths.DataDir, StringComparison.OrdinalIgnoreCase))
                _ = System.Threading.Tasks.Task.Run(() =>
                    DawSpotter.RetargetReaperBridge(DawSpotter.DetectReaperResourceDir(reaperDir), oldData, AppPaths.DataDir));
        }

        // v1.0.4：切片與快取目錄清理（背景跑，不阻塞啟動）
        try
        {
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                Audio.SliceRenderer.CleanupOldSlices();
                string cacheRoot = Path.Combine(Services.AppPaths.DataDir, "cache");
                Audio.SliceRenderer.CleanupCacheDir(Path.Combine(cacheRoot, "fx"), "*.wav", 7, 200, "效果缓存");
                Audio.SliceRenderer.CleanupCacheDir(Path.Combine(cacheRoot, "drag"), "*.wav", 7, 200, "拖拽缓存");
                Audio.SliceRenderer.CleanupCacheDir(Path.Combine(cacheRoot, "ixml-backup"), "*", 30, 200, "iXML备份");
            });
        }
        catch { }
        LogGripAnchor();
        RunGripSim();

        SyncListHeaderVisibility();
        RefreshQuickTerms();
        _deep = _store.DeepMode;
        Services.Lang.SetText(DepthText, _deep ? "深度：开" : "深度：关");
        _sortMode = Math.Clamp(_store.SortMode, 0, SortNames.Length - 1);
        _sortDesc = RecallSortDir(_sortMode);
        UpdateSortLabel();

        // 诊断：软件渲染（Tier 0）会让每帧 CPU 合成整窗，播放头就卡
        try { Log.Info("渲染", $"层级={RenderCapability.Tier >> 16} 模式={RenderOptions.ProcessRenderMode}"); } catch { }

        var roots = _store.Libraries.Select(TryFullPath).Where(Directory.Exists).ToList();

        // 恢复循环模式 / 音量 / 输出设备（播放速度每次启动固定归回 100%；归一化按钮已移除，固定关闭避免旧配置残留）
        if (Enum.TryParse<LoopMode>(_store.LoopMode, ignoreCase: true, out var savedLoop))
        {
            _audio.Mode = savedLoop;
            if (savedLoop != LoopMode.Once) _lastLoopOnMode = savedLoop;
        }

        _audio.Volume = (float)Math.Clamp(_store.Volume, 0, 1);
        _audio.PlaybackSpeed = 1f;
        _audio.Normalize = false;
        if (!string.IsNullOrEmpty(_store.DeviceId))
        {
            var devices = AudioEngine.EnumerateDevices();
            var hit = devices.FirstOrDefault(d => string.Equals(d.Id, _store.DeviceId, StringComparison.OrdinalIgnoreCase));
            if (hit.Id is not null)
            {
                _audio.SetDevice(hit.Id);
                DeviceText.Text = ShortDevice(hit.Name);
            }
        }
        SyncTogglePills();
        UpdateVolumeUi();
        UpdateSpeedUi();
        UpdateWaveZoomUi(DetailWave.Zoom);

        // 打开索引库；万一打不开就退回旧的"每次现场枚举"，不能拦住启动
        try
        {
            _db = IndexDb.Open(Environment.GetEnvironmentVariable("SV_DB"));
            _indexer = new Indexer(_db);

            // 自愈：清掉"已经删掉的库"在索引里的残留
            // （以前删库时若 _db 为 null，`_db?.DropLibrary()` 会被静默跳过，
            //   于是这些文件一直留在「全部音效」里 —— owner 反馈的那个 bug）
            try
            {
                int pruned = _db.PruneOrphanLibraries(_store.Libraries);
                if (pruned > 0) Services.Log.Info("索引", $"启动清理：{pruned} 个已删除库的残留索引已移除");
            }
            catch (Exception ex) { Services.Log.Warn("索引", "启动清理失败", ex); }
        }
        catch (IndexDbLockedException ex)
        {
            // 另一个声渊实例正占着索引库：绝不自愈、不删 WAL、不重建，只提示
            CrashLog("索引库被另一个实例占用：" + ex.Message);
            Services.Log.Warn("索引", "索引库被另一个声渊占用，本次以【仅现场扫描】模式运行（不写库）");
            _db = null;
            _indexer = null;

            _ = Dispatcher.BeginInvoke(new Action(() =>
                ShowToast("索引库正被另一个声渊占用：把卡住的声渊彻底关掉，再重开这一个")),
                System.Windows.Threading.DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            CrashLog("索引库打开失败，退回现场扫描：\n" + ex);
            _db = null;
            _indexer = null;
        }

        // 先用索引里的结果把界面画出来（不碰文件系统，万级库也是毫秒级）

        // 修一次历史数据：把"lib 被记成子文件夹"的行归回库根（否则那些文件会从全部音效里消失）
        try
        {
            int repaired = _db?.RepairNestedLibraries() ?? 0;
            if (repaired > 0) CrashLog($"修好 {repaired} 条库归属错误的索引记录");
        }
        catch (Exception ex) { CrashLog("修复库归属失败：" + ex.Message); }

        InitAutoSyncAfterDb();
        roots = _store.Libraries.Select(TryFullPath).Where(Directory.Exists).ToList();

        RefreshSmartFolders();
        RefreshCollections();

        EnsureFavMigration();
        ReloadMeta();             // v1.0.4.3：手填的 UCS / 描述（file_meta 表）
        ApplyUiMetrics();         // v1.0.4.3：界面缩放 / 行高 / 卡片高度（需求 4.16）
        InitTagPanel();           // v1.0.4.3：SuperTag 风格的标签面板
        InitFxRack();             // v1.0.4.3：右栏「效果」页（可排序效果链）
        Controls.Knob.GlobalSensitivity = _store.KnobSensitivity;
        EnsureGroupMigration();   // v1.0.4：旧群组的"文件夹条目" → 子群组   // v1.0.4：旧爱心收藏 → 「我的收藏」（只迁一次）
        foreach (var root in roots) AddLibraryNode(root);

        // v1.0.4.3：启动不再自动选中第一个库（那样永远停在"叮咚社"）；没有页签记录时默认「全部音效」
        if (_side.Count == 0) ShowEmpty();

        // v1.0.4：恢复浏览器式页签（没有记录就建一个「目录」页签）
        InitTabs();

        if (_store.WinMaximized && Environment.GetEnvironmentVariable("SV_BACKGROUND") != "1" && WindowState != WindowState.Minimized)
            WindowState = WindowState.Maximized;
        _winBoundsReady = true;

        FocusKeyboard(true);        // 启动时还没有人在搜索，强制把焦点收回到窗口
        SyncKeyZoneVisual();
        SyncMaxButton();
        LogStartup("首屏可交互");
        if (_store.LoadFailed)
            _ = Dispatcher.BeginInvoke(new Action(NotifyStoreLoadFailed), System.Windows.Threading.DispatcherPriority.Background);


        // 云母要在 HWND 建好之后开；SV_MICA 可临时压过设置
        bool micaOn = _store.Mica;
        var micaEnv = Environment.GetEnvironmentVariable("SV_MICA");
        if (micaEnv is not null) micaOn = micaEnv == "1";
        if (micaOn) ApplyMica(true);

        // 啟動分頁若正在背景載入全庫，先讓它做完再掃描：兩者搶索引鎖與磁碟會讓內容晚好幾秒才出現
        if (_sharedLoad is { } startupLoad)
        {
            try { await startupLoad.Done; } catch { /* 取消或失敗由載入流程自行處理 */ }
        }

        // 然后后台增量扫描：没变化的文件直接跳过，只补新增/改动的
        if (roots.Count > 0) await ScanLibrariesAsync(roots);

        await RunExportTestIfRequestedAsync();
        await RunRenameTestIfRequestedAsync();
#if DEBUG
        RunTabNavProbe();
        RunLocationProbe();
        RunGroupProbe();
        RunExcludeProbe();
#endif
        RunUcsProbe();
        RunProcessProbe();
        RunTabProbe();
        RunMetricsProbe();
        RunCollectProbe();
        RunConceptProbe();
        RunUpdateProbe();
        RunTranslateProbe();
        RunIxmlProbe();
#if DEBUG
        RunCollectionFilterProbe();
        RunReverseProbe();
        RunFilterProbe();
        RunTagHeightProbe();
        RunFxProbe();
        RunFxPreviewProbe();
        RunSpectrumRenderProbe();
        RunUpdateDownloadProbe();
#endif
        RunUcsTimingProbe();
#if DEBUG
        RunFxShotProbe();
#endif
        RunMetaTestIfRequested();
        RunPackTestIfRequested();
        RunLufsTestIfRequested();

        // 右键「添加到声渊」带来的文件（#49）
        if (!string.IsNullOrEmpty(PendingAdd))
        {
            var pending = PendingAdd;
            PendingAdd = null;
            _ = AddExternalFileAsync(pending);
        }

        await RunListTestIfRequestedAsync();
        await RunOrgTestIfRequestedAsync();
        await RunImportDirTestIfRequestedAsync();
        await RunSearchBenchIfRequestedAsync();
        RunPurgeTestIfRequested();
        DumpDbIfRequested();
        await ThemeDialogTestIfRequestedAsync();

        if (_store.DetailVisible) ShowDetailEmpty();      // 右栏常驻：没选中就显示提示
        // 已改为首次搜索按需建立轻量索引缓存，避免启动时常驻 43 万条波形 BLOB
        LogStartup("启动流程结束");

#if DEBUG
        // 视觉验收用：SV_DIALOG_TEST=1 时弹出提示框样例
        if (Environment.GetEnvironmentVariable("SV_DIALOG_TEST") == "1")
        {
            await Task.Delay(700);
            MessageDialog.Show(this, "导出完成",
                "已导出 13 个文件到：\nC:\\Users\\user\\Desktop\\武侠短片\\音频\\SFX\n\n清单：声渊导出清单_20261031_0334.csv",
                "打开目录", () => { });
        }
#endif
    }

    private static string TryFullPath(string p)
    {
        try { return Indexer.Normalize(p); }
        catch { return p; }
    }

    /// <summary>启动耗时探针：SV_STARTUP=1 时把关键节点写进 %TEMP%\sv-start.txt。</summary>
    private static readonly bool StartupProbe = Environment.GetEnvironmentVariable("SV_STARTUP") == "1";

    private static void LogStartup(string stage)
    {
        if (!StartupProbe) return;
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "sv-start.txt"),
                $"{stage}: {BootClock.Elapsed.TotalMilliseconds:0} ms\n", System.Text.Encoding.UTF8);
        }
        catch { }
    }

    internal static void CrashLog(string text)
    {
        try { File.AppendAllText(Services.AppPaths.CrashPath, text + "\n", System.Text.Encoding.UTF8); }
        catch { }
    }

    // 供自动化验收：SV_LUFS_TEST=<文件夹> 时把里面 wav 的 LUFS / 增益写日志
    // 供自动化验收：SV_PACK_TEST=<文件夹> 时识别素材包并写日志
    // 供自动化验收：SV_META_TEST=<wav> 时解析元数据并写日志
    // 供自动化验收：SV_RENAME_TEST=1 时把当前文件夹前 3 个改名，写日志（配合临时库使用）
    // 供自动化验收：SV_EXPORT_TEST=<目录> 时直接导出当前文件夹并写日志

    // ── 素材包 ──────────────────────────────────────────────
    /// <summary>
    /// 把一个库挂到侧栏：文件夹列表现场枚举（只有一层，很快），数字全部来自索引库。
    /// 所以启动时不需要遍历素材，万级库也是毫秒级。
    /// </summary>

    /// <summary>枚舉某個節點的直接子資料夾（優先使用純記憶體索引避免同步磁碟 I/O）。</summary>
    private void BuildChildren(FolderItem node, Dictionary<string, int> perDir)
    {
        if (node.ChildrenLoaded) return;
        node.ChildrenLoaded = true;

        var lib = LibraryOf(node);
        var childMap = lib is not null ? ChildDirsOf(lib.RootPath) : null;

        List<string> dirs;
        if (childMap is not null)
        {
            dirs = childMap.TryGetValue(node.Path.TrimEnd('\\', '/'), out var cached)
                ? cached
                : new List<string>();
        }
        else
        {
            try
            {
                dirs = Directory.EnumerateDirectories(node.Path)
                    .OrderBy(x => System.IO.Path.GetFileName(x), Services.NaturalComparer.Instance)
                    .Where(d => CountForFolder(perDir, d) > 0)
                    .ToList();
            }
            catch { dirs = new List<string>(); }
        }

        int i = 0;
        foreach (var d in dirs)
        {
            int count = CountForFolder(perDir, d);
            // 內部（含所有子目錄）完全沒有音檔的資料夾不顯示（例如 Ableton Folder Info、空資料夾）
            if (count <= 0) continue;

            bool hasKids = childMap is not null
                ? (childMap.TryGetValue(d.TrimEnd('\\', '/'), out var sub) && sub.Count > 0)
                : HasAudioChildDirectory(d, perDir);

            var child = new FolderItem
            {
                Name = Path.GetFileName(d),
                Path = d,
                Parent = node,
                Depth = node.Depth + 1,
                FileCount = count,
                ThumbBrush = FolderBrushAuto(d, i),    // v1.0.4.2：每層各自取色，不再繼承父級
                SidebarDotBrush = FolderDotBrush(d),
                HasChildren = hasKids,
                HasSearchHit = SearchHitFolders.HasHitDir(_searchHitDirs, d)
            };

            node.Children.Add(child);
            i++;
        }

        node.HasChildren = node.Children.Count > 0;
    }


    /// <summary>用索引刷新計數與可見資料夾結構（掃描完成後呼叫；保留既有展開狀態）。</summary>
    private void RefreshLibraryCounts(string root)
    {
        root = Indexer.Normalize(root);
        if (!_libs.TryGetValue(root, out var lib) || lib.Root is null) return;

        _perDirCache.Remove(root);           // 掃描後計數變了，快取作廢
        _childDirsCache.Remove(root);
        InvalidateGroupDirCache();
        var perDir = FolderCountsOf(root);
        bool structureChanged = SyncChildrenRecursive(lib.Root, perDir);
        lib.TotalFiles = lib.Root.FileCount;

        if (structureChanged)
        {
            // 若目前所在資料夾在重新掃描後變空而被隱藏，退回至最近仍在樹上的祖先（或庫根）
            if (_currentFolder is not null && ReferenceEquals(LibraryOf(_currentFolder), lib) && !IsFolderInTree(_currentFolder, lib.Root))
            {
                var fallback = _currentFolder.Parent;
                while (fallback is not null && !ReferenceEquals(fallback, lib.Root) && !IsFolderInTree(fallback, lib.Root))
                    fallback = fallback.Parent;

                RebuildSidebar();
                if (_viewKind == ViewKind.Folder)
                {
                    InvalidateViewSig();
                    bool prevSuppress = _navSuppress;
                    _navSuppress = true;            // 是掃描造成的，不是使用者前往
                    try
                    {
                        if (fallback is not null && !fallback.IsLibrary && IsFolderInTree(fallback, lib.Root))
                            OpenFolder(fallback);
                        else
                            ShowLibrary(root);
                    }
                    finally { _navSuppress = prevSuppress; }
                }
                return;
            }

            RebuildSidebar();
            if (string.Equals(_sidePane, "fav", StringComparison.OrdinalIgnoreCase)) BuildFavTree();
            if (_viewKind == ViewKind.Library && ReferenceEquals(_lib, lib))
            {
                InvalidateViewSig();
                ShowLibrary(root);
                return;
            }
            if (_viewKind == ViewKind.Folder && _currentFolder is not null && ReferenceEquals(LibraryOf(_currentFolder), lib))
            {
                InvalidateViewSig();
                OpenFolder(_currentFolder);
                return;
            }
        }

        // 子資料夾列表裡的卡片與樹上是同一批物件，計數會自動跟著變；這裡只補標題統計
        if (ReferenceEquals(_lib, lib) && _currentFolder is null)
        {
            int folders = lib.Root.Children.Count;
            // P13：沒有子資料夾的庫，視圖裡鋪的是根目錄檔案，統計就別再寫"0 個資料夾"
            ContentStat.Text = folders > 0
                ? $"{folders} 个文件夹 · {lib.TotalFiles} 个音效"
                : $"{lib.TotalFiles} 个音效（根目录）";
        }
    }

    private bool SyncChildrenRecursive(FolderItem node, Dictionary<string, int> perDir)
    {
        node.FileCount = CountForFolder(perDir, node.Path);
        bool changed = false;

        if (!node.ChildrenLoaded)
        {
            bool has = HasAudioChildDirectory(node.Path, perDir);
            if (node.HasChildren != has)
            {
                node.HasChildren = has;
                changed = true;
            }
            return changed;
        }

        List<string> dirs;
        try
        {
            dirs = Directory.EnumerateDirectories(node.Path)
                .OrderBy(x => System.IO.Path.GetFileName(x), Services.NaturalComparer.Instance)
                .Where(d => CountForFolder(perDir, d) > 0)
                .ToList();
        }
        catch
        {
            dirs = new List<string>();
        }

        var existingByPath = new Dictionary<string, FolderItem>(StringComparer.OrdinalIgnoreCase);
        bool wasEmpty = node.Children.Count == 0;
        foreach (var c in node.Children)
            existingByPath[c.Path.TrimEnd('\\', '/')] = c;

        var nextChildren = new List<FolderItem>(dirs.Count);
        int i = 0;
        foreach (var d in dirs)
        {
            var norm = d.TrimEnd('\\', '/');
            if (existingByPath.TryGetValue(norm, out var existing))
            {
                if (SyncChildrenRecursive(existing, perDir)) changed = true;
                nextChildren.Add(existing);
            }
            else
            {
                nextChildren.Add(new FolderItem
                {
                    Name = Path.GetFileName(d),
                    Path = d,
                    Parent = node,
                    Depth = node.Depth + 1,
                    FileCount = CountForFolder(perDir, d),
                    ThumbBrush = FolderBrushAuto(d, i),
                    SidebarDotBrush = FolderDotBrush(d),
                    HasChildren = HasAudioChildDirectory(d, perDir)
                });
            }
            i++;
        }

        bool listDiffers = nextChildren.Count != node.Children.Count;
        if (!listDiffers)
        {
            for (int k = 0; k < nextChildren.Count; k++)
            {
                if (!ReferenceEquals(nextChildren[k], node.Children[k]))
                {
                    listDiffers = true;
                    break;
                }
            }
        }

        if (listDiffers)
        {
            node.Children.Clear();
            node.Children.AddRange(nextChildren);
            changed = true;
        }

        bool hasNow = node.Children.Count > 0;
        if (node.HasChildren != hasNow)
        {
            node.HasChildren = hasNow;
            changed = true;
        }
        if (!hasNow && node.IsExpanded)
        {
            node.IsExpanded = false;
            changed = true;
        }
        else if (node.IsLibrary && wasEmpty && hasNow && !node.IsExpanded)
        {
            node.IsExpanded = true;
            changed = true;
        }

        return changed;
    }

    private static bool IsFolderInTree(FolderItem target, FolderItem root)
    {
        for (var cur = target; cur is not null; cur = cur.Parent)
        {
            if (ReferenceEquals(cur, root)) return true;
            if (cur.Parent is null || !cur.Parent.Children.Contains(cur)) return false;
        }
        return false;
    }

    /// <summary>
    /// 「目錄 → 該目錄及其所有子目錄裡的檔案數」（按庫快取，展開樹時不反覆查庫）。
    /// 一次性把每個目錄的計數沿父鏈向上累加，查的時候就是 O(1)。
    /// </summary>
    private Dictionary<string, int> FolderCountsOf(string root)
    {
        if (_perDirCache.TryGetValue(root, out var cached)) return cached;

        var raw = new List<(string Dir, int Count)>();
        if (_db is not null)
        {
            try { raw = _db.FolderCounts(root); }
            catch (Exception ex) { CrashLog("读取索引计数失败：" + ex.Message); }
        }

        var map = IndexDb.BuildFolderCountMap(raw);
        _perDirCache[root] = map;
        _childDirsCache.Remove(root);
        return map;
    }

    /// <summary>依記憶體目錄計數快取建立「父目錄 → 含音檔直接子目錄」對照表，展開資料夾時免觸碰磁碟。</summary>
    private Dictionary<string, List<string>> ChildDirsOf(string root)
    {
        if (_childDirsCache.TryGetValue(root, out var cached)) return cached;

        var perDir = FolderCountsOf(root);
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var seenByParent = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        var rootNorm = root.TrimEnd('\\', '/');
        var rootPrefix = rootNorm + "\\";

        foreach (var (dir, count) in perDir)
        {
            if (count <= 0 || string.IsNullOrEmpty(dir)) continue;
            if (!dir.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;

            int cut = dir.LastIndexOf('\\');
            if (cut <= 0) continue;
            var parent = dir[..cut];

            if (!seenByParent.TryGetValue(parent, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                seenByParent[parent] = set;
                map[parent] = new List<string>();
            }
            if (set.Add(dir))
                map[parent].Add(dir);
        }

        foreach (var list in map.Values)
        {
            if (list.Count > 1)
                list.Sort((a, b) => Services.NaturalComparer.Instance.Compare(Path.GetFileName(a), Path.GetFileName(b)));
        }

        _childDirsCache[root] = map;
        return map;
    }

    /// <summary>某個資料夾下的檔案數（已經按父鏈累加過，含所有子目錄）。</summary>
    private static int CountForFolder(Dictionary<string, int> perDir, string folder) =>
        IndexDb.CountForFolder(perDir, folder);

    /// <summary>判斷某個資料夾底下是否至少有一個包含音檔的直接子資料夾（用於決定是否畫展開箭頭）。</summary>
    private static bool HasAudioChildDirectory(string dir, Dictionary<string, int> perDir)
    {
        try { return IndexDb.HasAudioChildDirectory(Directory.EnumerateDirectories(dir), perDir); }
        catch { return false; }
    }
    /// <summary>把"可见节点"平铺进侧栏：库节点 + 所有已展开节点的子级。</summary>
    private ScrollViewer? AssetScrollViewer => FindDescendant<ScrollViewer>(AssetList);

    private void RebuildSidebar()
    {
        RebuildSidebarCore();
        if (_viewKind == ViewKind.None) return;
        if (string.Equals(_sidePane, "fav", StringComparison.OrdinalIgnoreCase)) return;
        if (_viewKind == ViewKind.All && _allFilesNode is not null)
        {
            bool old = _suppressSidebar;
            _suppressSidebar = true;
            try { FolderList.SelectedItem = _allFilesNode; }
            finally { _suppressSidebar = old; }
            return;
        }
        SyncSidebarSelection(_currentFolder ?? _lib?.Root);
    }

    private void RebuildSidebarCore()
    {
        var visible = new List<FolderItem>(_side.Count > 0 ? _side.Count : 64);
        if (_libs.Count > 0)
        {
            int totalAll = _libs.Values.Sum(l => l.TotalFiles);
            _allFilesNode ??= new FolderItem
            {
                Name = Lang.T("全部音档"),
                Path = "*",
                IsAllFiles = true,
                IsLibrary = false,
                Depth = 0,
                HasChildren = false
            };
            _allFilesNode.Name = Lang.T("全部音档");
            _allFilesNode.FileCount = totalAll;
            visible.Add(_allFilesNode);
        }
        else
        {
            _allFilesNode = null;
        }
        foreach (var lib in _libs.Values)
            if (lib.Root is not null) CollectVisibleNodes(lib.Root, visible);

        bool old = _suppressSidebar;
        _suppressSidebar = true;
        try { _side.ResetWith(visible); }
        finally { _suppressSidebar = old; }
    }

    private static void CollectVisibleNodes(FolderItem node, List<FolderItem> list)
    {
        list.Add(node);
        if (!node.IsExpanded) return;
        foreach (var child in node.Children) CollectVisibleNodes(child, list);
    }

    /// <summary>原地展開或收起單一資料夾節點，只發出單次集合更新且不重建整棵樹。</summary>
    private bool SetFolderExpanded(FolderItem folder, bool expand)
    {
        if (expand) EnsureChildren(folder);
        if (!folder.HasChildren || folder.IsExpanded == expand) return false;

        int idx = _side.IndexOf(folder);
        if (idx < 0)
        {
            folder.IsExpanded = expand;
            RebuildSidebarCore();
            return true;
        }

        var prevSelected = FolderList?.SelectedItem as FolderItem;
        bool old = _suppressSidebar;
        _suppressSidebar = true;
        try
        {
            if (expand)
            {
                folder.IsExpanded = true;
                var descendants = new List<FolderItem>();
                foreach (var child in folder.Children) CollectVisibleNodes(child, descendants);
                _side.InsertRange(idx + 1, descendants);
            }
            else
            {
                folder.IsExpanded = false;
                int removeCount = 0;
                for (int i = idx + 1; i < _side.Count && _side[i].Depth > folder.Depth; i++)
                    removeCount++;
                _side.RemoveRange(idx + 1, removeCount);
            }

            if (FolderList is not null && prevSelected is not null)
            {
                var target = prevSelected;
                while (target is not null && _side.IndexOf(target) < 0) target = target.Parent;
                target ??= folder;
                if (!ReferenceEquals(FolderList.SelectedItem, target))
                    FolderList.SelectedItem = target;
            }
        }
        finally { _suppressSidebar = old; }

        return true;
    }

    /// <summary>清掉左栏树的选中（快捷入口视图用：同一时间只允许一处"亮"）。</summary>

    /// <summary>清掉快捷入口的选中（进到某个文件夹/库根时用）。</summary>
    private void ClearQuickSelection()
    {
        bool old = _suppressQuick;
        _suppressQuick = true;
        try { QuickList.SelectedIndex = -1; }
        finally { _suppressQuick = old; }
    }

    /// <summary>让侧栏选中某个节点；祖先没展开就先展开（这正是"右边点进去，左边跟着亮起来"）。</summary>

    /// <summary>点侧栏的三角：只折叠/展开，不切换右边视图。</summary>
    private void Chevron_Click(object sender, MouseButtonEventArgs e)
    {
        // 先判断、再接管：叶子节点点这 14px 不该吞掉事件（否则看着像"点了没反应"）
        if ((sender as FrameworkElement)?.DataContext is not FolderItem f) return;
        if (!f.HasChildren) return;

        e.Handled = true;       // 别让 ListBoxItem 把这下当成"选中 → 打开文件夹"
        FocusKeyboard(true);

        SetFolderExpanded(f, !f.IsExpanded);
    }

    private void EnsureChildren(FolderItem node)
    {
        if (node.ChildrenLoaded) return;
        var lib = LibraryOf(node);
        BuildChildren(node, lib is null ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) : FolderCountsOf(lib.RootPath));
    }

    private LibraryItem? LibraryOf(FolderItem node)
    {
        for (var n = node; n is not null; n = n.Parent)
            if (n.IsLibrary && _libs.TryGetValue(n.Path, out var lib)) return lib;
        return null;
    }

    // ── 面包屑 ──────────────────────────────────────────────
    /// <summary>
    /// 根目录只显示库名（不追"全部"）；进了子文件夹才逐级追加，每段点一下回到那一层。
    /// </summary>



    // ── 视图 ────────────────────────────────────────────────

    /// <summary>
    /// 打开一个文件夹：左边选中它（必要时层层展开），上面显示它的子文件夹，下面显示它的音效。
    /// 这样从右边一层层点下去，左边会一路跟着展开并高亮。
    /// </summary>

    // ── 快捷入口的三种视图（都不选中左栏，避免两处同时亮）──────────


    /// <summary>最近播放（#23）：按 store.json 里记的播放时间倒序。</summary>


    /// <summary>快捷入口视图的公共部分：标题、面包屑、布局，并清掉左栏选中。</summary>

    private List<FileRow> ReadAllRows(bool includePeaks = false)
    {
        try
        {
            if (includePeaks)
                return _globalScope
                    ? (_db?.FilesAll() ?? new List<FileRow>())
                    : (_db?.FilesUnder(_lib?.RootPath ?? "") ?? new List<FileRow>());

            return _globalScope
                ? (_db?.FilesAllLight() ?? new List<FileRow>())
                : (_db?.FilesUnderLight(_lib?.RootPath ?? "") ?? new List<FileRow>());
        }
        catch (Exception ex)
        {
            CrashLog("从索引读全库失败：" + ex);
            return new List<FileRow>();
        }
    }

    /// <summary>把索引里的行变成界面卡片。波形来自缓存的峰值，不再读文件。</summary>



    /// <summary>第一次用：一个库都还没有。</summary>
    private void ShowFirstRunEmpty()
    {
        EmptyState.Visibility = Visibility.Visible;
        EmptyView.Visibility = Visibility.Collapsed;
    }

    /// <summary>当前视图没东西（收藏为空 / 文件夹没音频 / 库是空的）。</summary>

    private void HideEmptyViews()
    {
        EmptyState.Visibility = Visibility.Collapsed;
        EmptyView.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 验收钩子：SV_LIST_TEST=1 时自动加载"全部音效"并逐屏滚动，
    /// 记录每一步的布局耗时和实际创建的卡片数 —— 用来证明虚拟化真的生效（不依赖前台/鼠标）。
    /// </summary>

    /// <summary>往上找某类祖先（判断点的到底是按钮还是行）。兼容非 Visual（如 Run）。</summary>
    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T hit) return hit;
            node = (node is System.Windows.Media.Visual || node is System.Windows.Media.Media3D.Visual3D)
                ? System.Windows.Media.VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }
    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T hit) return hit;
            var deeper = FindDescendant<T>(c);
            if (deeper is not null) return deeper;
        }
        return null;
    }

    private bool ConfirmLargeDeletePrompt(string scopeDir, int deleteCount, int prevLive)
    {
        return Dispatcher.Invoke(() => MessageDialog.Confirm(
            this,
            "确认清理已删除音档",
            $"「{Path.GetFileName(scopeDir)}」原有 {prevLive:N0} 个已索引音档，本次有 {deleteCount:N0} 个在磁盘上找不到。\n\n" +
            "若确认这些音效包已被删除，点「确认清理」将从索引中移除；若只是外接硬盘未连接或云盘未同步完成，请点「取消保留」。",
            "确认清理",
            "取消保留"));
    }

    private void ApplyScanOutcome(string libRoot, string scopeDir, ScanResult result, bool showSummaryToast)
    {
        if (result.AbortedMissingRoot)
        {
            LogStartup($"扫描略过：目录不存在 {scopeDir}");
            if (showSummaryToast) ShowToast($"找不到目录「{Path.GetFileName(scopeDir)}」，已保留既有索引");
            return;
        }

        if (result.Cancelled)
        {
            LogStartup($"扫描取消：{scopeDir}（已完成的不写库）");
            ShowToast("已取消扫描");
            return;
        }

        if (result.RenamePairs.Count > 0)
        {
            var fileMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in result.RenamePairs) fileMap[p.OldPath] = p.NewPath;
            var dirMap = RenameMatcher.InferDirRenames(result.RenamePairs, scopeDir);
            int migrated = _store.MigratePaths(fileMap, dirMap);
            if (migrated > 0)
            {
                InvalidateGroupDirCache();
                RefreshCollections();
                BuildFavTree();
            }
        }

        int change = result.Added + result.Changed + result.Renamed + result.Removed;
        LogStartup($"扫描 {Path.GetFileName(scopeDir)}：库总计 {result.Total} / 新增 {result.Added} / 改名 {result.Renamed} / 变更 {result.Changed} / 移除 {result.Removed} / {result.Elapsed.TotalMilliseconds:0} ms");

        RefreshLibraryCounts(libRoot);
        // 索引完全沒變就保留整庫共用清單：啟動掃描多半是零變更，重建一次要卡 2.5–3.5 秒
        if (change + result.Restored > 0)
        {
            BumpDataVersion();
            RefreshGroupsAndFavorites(reloadView: change == 0);      // 有變更時由下面的 ReloadCurrentView 重載
        }

        if (change > 0)
        {
            InvalidateViewSig();
            ReloadCurrentView(libRoot);
        }

        if (showSummaryToast)
        {
            if (change == 0)
            {
                ShowToast("已是最新（无变更）");
            }
            else
            {
                var parts = new List<string>(4);
                if (result.Added > 0) parts.Add($"新增 {result.Added:N0}");
                if (result.Renamed > 0) parts.Add($"改名/搬移 {result.Renamed:N0}");
                if (result.Changed > 0) parts.Add($"变更 {result.Changed:N0}");
                if (result.Removed > 0) parts.Add($"移除 {result.Removed:N0}");
                ShowToast("刷新完成：" + string.Join(" · ", parts));
            }
        }
    }

    private async Task ScanScopeWithUiAsync(string libRoot, string scopeDir, bool showSummaryToast)
    {
        if (_indexer is null || _db is null) return;
        if (_scanRunning)
        {
            ShowToast("正在扫描中，请稍候");
            return;
        }

        _scanRunning = true;
        _scanCts = new CancellationTokenSource();
        _scanPillTimer.Start();
        try
        {
            ScanResult result;
            try
            {
                var progress = new Progress<ScanProgress>(UpdateScanUi);
                result = await _indexer.ScanScopeAsync(
                    libRoot, scopeDir, progress, _scanCts.Token,
                    (del, prev) => ConfirmLargeDeletePrompt(scopeDir, del, prev));
            }
            catch (Exception ex)
            {
                CrashLog("扫描失败：" + scopeDir + "\n" + ex);
                ShowToast("扫描失败，请查看日志");
                return;
            }

            ApplyScanOutcome(libRoot, scopeDir, result, showSummaryToast);
            if (result.Cancelled || result.AbortedMissingRoot) return;

            StartUcsBackfill();
            if (string.Equals(_sidePane, "ucs", StringComparison.OrdinalIgnoreCase)) BuildUcsTree();
            await FillPeaksAsync(libRoot);
            InvalidateViewSig();
        }
        finally
        {
            _scanRunning = false;
            EndScanPill();
            if (_pendingScanQueue.Count > 0)
                _ = Dispatcher.BeginInvoke(new Action(DrainPendingScans), DispatcherPriority.Background);
        }
    }

    private void EnqueueLibraryScan(IEnumerable<string> roots)
    {
        var valid = roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)).ToList();
        if (valid.Count == 0) return;

        _pendingScanQueue.EnqueueRange(valid, Indexer.Normalize);
        if (_pendingScanQueue.Count == 0) return;

        if (!_scanRunning)
        {
            DrainPendingScans();
            return;
        }

        // 若目前只是在背景補波形，先讓補波形收尾以優先掃描新同步進來的庫（掃完後會再統一補波形）
        if (_fillingPeaks)
        {
            Services.Log.Info("扫描", "跨機同步新增待掃素材庫，暫停補波形以優先掃描");
            try { _scanCts?.Cancel(); } catch { }
        }
    }

    private void DrainPendingScans()
    {
        if (_scanRunning || _indexer is null || _db is null) return;
        var next = _pendingScanQueue.DrainAll().Where(Directory.Exists).ToList();
        if (next.Count > 0)
            _ = ScanLibrariesAsync(next);
    }

    // ── 增量扫描 + 进度 ─────────────────────────────────────
    private async Task ScanLibrariesAsync(IEnumerable<string> roots)
    {
        if (_indexer is null) return;
        if (_scanRunning)
        {
            ShowToast("正在扫描中，请稍候");
            return;
        }

        _scanRunning = true;
        _scanCts = new CancellationTokenSource();
        _scanPillTimer.Start();          // 0.35 秒后才显示，快速扫描不会闪一下
        try
        {
            var rootList = roots.ToList();
            foreach (var root in rootList)
            {
                if (_db is null) break;

                ScanResult result;
                try
                {
                    var progress = new Progress<ScanProgress>(UpdateScanUi);
                    result = await _indexer.ScanScopeAsync(
                        root, root, progress, _scanCts.Token,
                        (del, prev) => ConfirmLargeDeletePrompt(root, del, prev));
                }
                catch (Exception ex)
                {
                    CrashLog("扫描失败：" + root + "\n" + ex);
                    continue;
                }

                ApplyScanOutcome(root, root, result, showSummaryToast: false);
            }

            // 動態資料夾群組已直接透過索引即時解析，不再將資料夾音檔展開寫死進 store.json
            if (!_store.FolderMembersExpanded)
            {
                _store.FolderMembersExpanded = true;
                _store.Save();
            }
            if (_store.Collections.Count > 0)
            {
                InvalidateGroupDirCache();
                RefreshCollections();
                if (_viewKind == ViewKind.Collection) ReloadCurrentView(_viewLibRoot);
            }

            // v1.0.4.3：UCS 頁開著的時候，掃完要重算分類；掃完立即啟動背景 UCS 回填（不等耗時的波形補齊）
            StartUcsBackfill();
            if (string.Equals(_sidePane, "ucs", StringComparison.OrdinalIgnoreCase)) BuildUcsTree();

            // P2：所有库都扫完（都只读了文件头）再统一补波形，免得第二个库等第一个补完
            foreach (var r in rootList)
            {
                if (_scanCts?.IsCancellationRequested == true || _pendingScanQueue.Count > 0) break;
                await FillPeaksAsync(r);
            }

            // 扫完后视图要允许重载一次
            InvalidateViewSig();
        }
        finally
        {
            try { _scanCts?.Dispose(); } catch { }
            _scanCts = null;
            _scanRunning = false;
            EndScanPill();
            if (_pendingScanQueue.Count > 0)
                _ = Dispatcher.BeginInvoke(new Action(DrainPendingScans), DispatcherPriority.Background);
        }
    }

    /// <summary>
    /// P2：后台把缺的波形补上。和扫描共用进度条与取消按钮，
    /// 但只在"扫描已经结束、没有别的扫描在跑"时才启动。
    /// </summary>
    private async Task FillPeaksAsync(string root)
    {
        if (_indexer is null || _db is null) return;

        int pending = 0;
        try { pending = _db.PeaksMissingCount(root); } catch { }
        if (pending <= 0) return;

        _scanRunning = true;
        _fillingPeaks = true;
        bool ownCts = _scanCts is null;
        if (ownCts) _scanCts = new CancellationTokenSource();
        _scanPillTimer.Start();

        try
        {
            var progress = new Progress<ScanProgress>(UpdateScanUi);
            // 每补完一批，立刻把这些文件的峰值贴回卡片（不用等整库补完）
            Action<IReadOnlyDictionary<string, byte[]?>> onBatch = map =>
            {
                Dispatcher.BeginInvoke(new Action(() => ApplyPeaksToView(map)));
            };

            int n = await _indexer.FillPeaksAsync(root, progress, onBatch, _scanCts!.Token);
            if (n > 0)
            {
                Log.Info("波形", $"补波形 {Path.GetFileName(root)}：{n} 个");
                // 共用清單裡「查過但當時還沒有波形」的卡片要允許再查一次
                if (_searchItems is not null)
                    foreach (var a in _searchItems)
                        if (a.PeaksChecked && a.PeaksBytes is null) a.PeaksChecked = false;
                // 只把新峰值贴回当前显示的卡片（10 万条时 ReloadCurrentView 会重建整库，卡 1–2 秒）
                int patched = RefreshVisiblePeaks(root);
                Log.Info("波形", $"补波形后刷新可见卡片：{patched} 张");
            }
        }
        catch (Exception ex)
        {
            CrashLog("补波形失败：" + root + "\n" + ex);
        }
        finally
        {
            _fillingPeaks = false;
            _scanRunning = false;
            EndScanPill();
            if (ownCts) { _scanCts?.Dispose(); _scanCts = null; }
            if (_pendingScanQueue.Count > 0)
                _ = Dispatcher.BeginInvoke(new Action(DrainPendingScans), DispatcherPriority.Background);
        }
    }


    private void OnScanPillTimer(object? sender, EventArgs e)
    {
        _scanPillTimer.Stop();
        if (_scanRunning) ShowScanPill("正在建立索引…");
    }

    private void ShowScanPill(string text)
    {
        Lang.SetText(ScanHead, text);
        Lang.SetSkip(ScanText, true);      // 內容含檔名與數字，不可整串轉換；固定字樣在 UpdateScanUi 各自翻譯
        Lang.SetSkip(ScanMiniText, true);
        ScanMiniText.Text = Lang.T(text);
        ScanText.Text = "";
        _phase = new();
        SetScanFraction(0);                // 每次重新算，否則補第二個庫時會沿用上一個庫的進度
        _scanPillShown = true;
        ApplyScanPillMode();
        if (ScanCancel is not null) ScanCancel.Visibility = Visibility.Visible;
    }

    /// <summary>進度正在顯示（完整面板或縮小版其中之一）。</summary>
    private bool _scanPillShown;

    private void ApplyScanPillMode()
    {
        ScanPill.Visibility = _scanPillShown && !_store.ScanPillCompact ? Visibility.Visible : Visibility.Collapsed;
        ScanMini.Visibility = _scanPillShown && _store.ScanPillCompact ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetScanFraction(double value)
    {
        _scanFraction = value;
        ScanScale.ScaleX = value;
        ScanMiniScale.ScaleX = value;
    }

    private void ScanCompact_Click(object sender, RoutedEventArgs e) => SetScanPillCompact(true);

    private void ScanMini_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SetScanPillCompact(false);
    }

    private void SetScanPillCompact(bool compact)
    {
        _store.ScanPillCompact = compact;
        _store.Save();
        ApplyScanPillMode();
    }

    // P1：进度文案。枚举阶段没有总数（Total=0）→ 走"跑马灯"，有总数时显示 已完成/总数 + 剩余时间
    private PhaseTimer _phase = new();

    private sealed class PhaseTimer
    {
        private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
        private string _phase = "";

        /// <summary>阶段变了就重置计时，避免把枚举的时间算进解析的 ETA。</summary>
        public bool Touch(string phase)
        {
            if (phase == _phase) return false;
            _phase = phase;
            _sw.Restart();
            return true;
        }

        public TimeSpan Elapsed => _sw.Elapsed;
    }

    // 整条进度：0 → 0.08（枚举完）→ 0.96（解析完）→ 1（写库完）
    // 用户看到的是"这个库总共导到哪了"，不是单个文件的进度。
    private double _scanFraction;

    private void UpdateScanUi(ScanProgress p)
    {
        if (!_scanPillShown) return;

        bool peaks = p.Phase is "正在补齐波形" or "正在继续补齐波形";
        if (_phase.Touch(p.Phase) && (peaks || p.Phase == "正在枚举文件")) _scanFraction = 0;   // 開始補波形，或開始掃下一個庫

        double frac;
        if (peaks)
        {
            frac = p.Fraction;      // 補波形是獨立一段，百分比直接對應 已完成／總數
        }
        else if (p.Total > 0)
        {
            frac = 0.08 + 0.88 * p.Fraction;
        }
        else
        {
            // 枚举 / 写库：不知道总量，按时间慢慢往前爬，让人看到在动
            double t = _phase.Elapsed.TotalSeconds;
            frac = 0.02 + 0.06 * (1 - Math.Exp(-t / 3));
        }

        if (frac < _scanFraction) frac = _scanFraction;   // 永不回退
        SetScanFraction(frac);
        ScanMiniText.Text = $"{Lang.T(peaks ? "补齐波形图" : "正在建立索引…")} {frac * 100:0}%";

        // 第一行：在做什么 + 能不能继续操作（补波形是后台活，要明确告诉用户）
        Lang.SetText(ScanHead, p.Phase switch
        {
            "正在补齐波形" => "正在补齐波形图，您可以继续操作",
            "正在继续补齐波形" => "继续补齐波形图（接着上次的进度），您可以继续操作",
            "正在枚举文件" => "正在枚举文件，请稍候",
            "已找到文件" => "正在比对索引…",
            "正在比对索引" => "正在比对索引…",
            "正在读取音频头" => "正在读取音频头（只读文件头，很快）",
            "正在写入索引" => "正在写入索引…",
            "完成" => "完成",
            _ => p.Phase
        });

        // 第二行：数字 / 百分比 / 剩余时间 / 文件名
        var sb = new System.Text.StringBuilder();

        if (p.Total > 0)
        {
            sb.Append($"{p.Done:N0} / {p.Total:N0}");
            sb.Append($"　{frac * 100:0}%");
            if (p.OverallTotal > 0) sb.Append(string.Format(Lang.T("（库里 {0}% 已完成）"), p.OverallDone * 100 / p.OverallTotal));
            if (p.Done > 0 && p.Done < p.Total)
            {
                double perItem = _phase.Elapsed.TotalMilliseconds / p.Done;
                double leftMs = perItem * (p.Total - p.Done);
                if (leftMs >= 1000) sb.Append($"　·　{Lang.T("剩余")} {FormatLeft(leftMs)}");
            }
            if (!string.IsNullOrEmpty(p.Current)) sb.Append("　·　" + Shorten(p.Current, 22));
        }
        else if (p.Done > 0)
        {
            sb.Append(string.Format(Lang.T("{0} 个文件"), p.Done.ToString("N0")));
        }

        ScanText.Text = sb.ToString();
    }

    private static string FormatLeft(double ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        if (t.TotalSeconds < 60) return $"{t.TotalSeconds:0} {Lang.T("秒")}";
        if (t.TotalMinutes < 60) return $"{(int)t.TotalMinutes} {Lang.T("分")} {t.Seconds} {Lang.T("秒")}";
        return $"{(int)t.TotalHours} {Lang.T("小时")} {t.Minutes} {Lang.T("分")}";
    }

    private static string Shorten(string s, int max)
        => s.Length <= max ? s : s.Substring(0, max - 1) + "…";

    /// <summary>取消扫描（P1）：解析阶段不写库，直接回到原状。</summary>
    private void ScanCancel_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        try
        {
            _scanCts?.Cancel();
            SoundVault.App.Services.Log.Info("扫描", "用户点了取消");
            if (ScanCancel is not null) ScanCancel.Visibility = Visibility.Collapsed;
            ScanText.Text = Lang.T("正在取消…");
        }
        catch (Exception ex)
        {
            SoundVault.App.Services.Log.Warn("扫描", "取消失败", ex);
        }
    }

    private void EndScanPill()
    {
        _scanPillTimer.Stop();
        if (ScanCancel is not null) ScanCancel.Visibility = Visibility.Collapsed;
        _scanPillShown = false;
        ApplyScanPillMode();
    }

    // ── 键盘焦点 ────────────────────────────────────────────
    /// <summary>
    /// 把键盘焦点收回到窗口本身。
    /// WPF 激活窗口时会把焦点给第一个可输入/可聚焦的元素（这里是搜索框），
    /// 那样空格、F、1-5 就变成往搜索框里打字，用户会觉得"快捷键没反应"。
    /// </summary>
    private void FocusKeyboard(bool force = false)
    {
        if (!force && Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;   // 启动时用户可能正想搜索
        FocusManager.SetFocusedElement(this, this);
        Focus();
        Keyboard.Focus(this);
        InputMethod.SetIsInputMethodEnabled(this, false);
    }

    private void SetFavoriteState(AssetItem a, bool fav)
    {
        if (fav)
        {
            if (!IsPathInAnyFavorite(a.FilePath))
                _store.FavRootPaths.Add(a.FilePath);
        }
        else
        {
            _store.FavRootPaths.RemoveAll(p => string.Equals(p, a.FilePath, StringComparison.OrdinalIgnoreCase));
            foreach (var f in _store.FavFolders)
                f.Paths.RemoveAll(p => string.Equals(p, a.FilePath, StringComparison.OrdinalIgnoreCase));
        }

        SyncFavoriteFlag(a.FilePath);
    }

    private void ToggleFavorite(AssetItem a)
    {
        bool next = !a.IsFavorite;
        Log.Action("fav", next ? "on" : "off", a.FilePath);
        SetFavoriteState(a, next);
        _store.Save();
        BuildFavTree();

        Services.Log.Info("收藏", $"{a.DisplayName} 收藏={a.IsFavorite}");
        ShowToast(a.IsFavorite ? "已收藏：" + a.DisplayName : "已取消收藏", "撤销", () =>
        {
            SetFavoriteState(a, !a.IsFavorite);
            _store.Save();
            BuildFavTree();
            if (_viewKind == ViewKind.Favorites)
            {
                InvalidateViewSig();
                if (_currentFavFolder is not null && _store.FavFolders.Contains(_currentFavFolder))
                    LoadFavoritesView(_currentFavFolder.Paths, _currentFavFolder.Name, _currentFavFolder.Folders);
                else
                    LoadFavoritesView();
            }
            else if (_searchMode) ApplyFilter();
        });

        if (_viewKind == ViewKind.Favorites)
        {
            InvalidateViewSig();
            if (_currentFavFolder is not null && _store.FavFolders.Contains(_currentFavFolder))
                LoadFavoritesView(_currentFavFolder.Paths, _currentFavFolder.Name, _currentFavFolder.Folders);
            else
                LoadFavoritesView();
        }
        else if (_searchMode) ApplyFilter();
    }

    private void SetRating(AssetItem a, int stars)
    {
        Log.Action("rate", $"stars={stars}", a.FilePath);
        a.Rating = Math.Clamp(stars, 0, 5);
        Services.Log.Info("评分", $"{a.DisplayName} 评分={a.Rating}");
        _store.For(a.FilePath).Rating = a.Rating;
        MarkAssetStale(a);
        _store.Save();
    }

    /// <summary>给卡片加/去一个标签，然后刷新左栏与当前视图。</summary>

    /// <summary>点搜索框右侧的 ✕：清空并退出搜索，回到当前文件夹或搜索前的视图。</summary>
    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (SearchBox.Text.Length == 0 && !IsSearchActive) return;

        ExitSearchFromUserClear();
        FocusKeyboard(true);
    }
    /// <summary>点搜索框里的「?」：把能用什么语法讲清楚（不用记，也不用键盘）。</summary>
    private void SearchHelp_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        MessageDialog.Show(this, "搜索能写什么",
            "直接打字：搜文件名、编号、路径、描述（Description），也认拼音首字母（bd → 拔刀相向）。\n" +
            "中文支持档名「全字包含」（例：搜「打破玻璃」也能找到「打破的玻璃」「玻璃瓶打破声」）；\n" +
            "英文空格 / 下划线 / 连字符 / 驼峰自动拆成多词 AND，点击工具栏「按符合度排序」可切换精确度优先排序。\n\n" +
            "组合与精确语法（可混用）：\n" +
            "  \"打破玻璃\"         加双引号：只找连续精确短语（也可用 \"-10dB\" 搜负号）\n" +
            "  -门 / -\"door open\" 减号排除：排除含该词（或其同义词）的音效\n" +
            "  A OR B             大写 OR 联集（例：玻璃 打破 OR 碎裂）\n\n" +
            "字段过滤语法（空格隔开皆为「并且」）：\n" +
            "  #武侠              带这个标签的\n" +
            "  star:>=4           评分 4 星以上\n" +
            "  dur:<2s            短于 2 秒\n" +
            "  sr:>48k            采样率高于 48kHz\n" +
            "  ch:2               2 声道\n" +
            "  type:wav           只要 wav\n" +
            "  ucs:AIR            只要 UCS 一级是 AIR 的（v1.0.4.3）\n" +
            "  ucs:DOORS/GATE     一级 + 二级\n" +
            "  lufs:<-14          响度低于 -14 LUFS（也可用 >=-18）\n" +
            "  peak:>-1           峰值高于 -1 dBFS\n" +
            "  key:Am             调性（支持 ebm 等价 D#m，key:none 找无音高）\n" +
            "  width:wide         声场宽度（mono / stereo / wide / phase / >0.5）\n\n" +
            "例：打破玻璃 -门 star:>=4 dur:<3s  =「4 星以上、短于 3 秒且不含门的打破玻璃音效」。");
    }
    // ── 右键菜单（鼠标优先：标签、评分、复制路径、在资源管理器里显示）──

    // ── 群组（#8）──────────────────────────────────────────
    private readonly RangeObservableCollection<CollectionItem> _collections = new();

    private readonly HashSet<string> _groupExpanded = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CollectionDirIndex> _groupDirIndexCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (List<string> Paths, List<string> Folders, List<string> ExcludedPaths)> _groupTreeCache = new(StringComparer.OrdinalIgnoreCase);

    private void InvalidateGroupDirCache()
    {
        _groupDirIndexCache.Clear();
        _groupTreeCache.Clear();
    }

    /// <summary>取得群組（含所有子群組）成員路徑的純記憶體目錄索引，展開與瀏覽不觸碰磁碟。</summary>
    private CollectionDirIndex GroupDirIndexOf(Collection col)
    {
        if (_groupDirIndexCache.TryGetValue(col.Id, out var cached)) return cached;

        var tree = CollectGroupTree(col);
        var idx = new CollectionDirIndex(tree.Paths, Services.NaturalComparer.Instance);
        _groupDirIndexCache[col.Id] = idx;
        return idx;
    }

    private Dictionary<string, List<Collection>> BuildGroupChildrenLookup()
    {
        var map = new Dictionary<string, List<Collection>>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in _store.Collections)
        {
            var pid = c.ParentId ?? "";
            if (!map.TryGetValue(pid, out var list))
                map[pid] = list = new List<Collection>();
            list.Add(c);
        }
        return map;
    }

    private static List<string> GetDirectMountedFolders(Collection c, List<Collection>? subCols)
    {
        if (c.Folders is not { Count: > 0 }) return new List<string>();
        return c.Folders
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Where(f => subCols is null || !subCols.Any(sc => sc.Folders.Any(sf => string.Equals(sf, f, StringComparison.OrdinalIgnoreCase))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private CollectionItem CreateCollectionRow(Collection c, int level, string parentExpandKey,
        Dictionary<string, List<Collection>> childrenByParent, Dictionary<string, int>? countCache = null)
    {
        bool hasSubGroups = childrenByParent.TryGetValue(c.Id, out var subCols) && subCols.Count > 0;
        bool isMountedFolder = !hasSubGroups && c.Folders.Count == 1;
        var brush = CollectionBrush(c);

        if (isMountedFolder)
        {
            var folderPath = c.Folders[0];
            bool canExpand = HasGroupSubDirs(c, folderPath);
            bool open = canExpand && _groupExpanded.Contains(c.Id);
            int dirTotal = CountGroupDir(c, folderPath);
            int count = dirTotal > 0 ? dirTotal : CollectionTotalCount(c);

            return new CollectionItem
            {
                Id = c.Id,
                Name = c.Name,
                Count = count,
                DotBrush = brush,
                FolderIconBrush = CollectionFolderIconBrush(c, folderPath),
                IsFolder = true,
                IsSubFolder = false,
                FolderPath = folderPath,
                ExpandKey = c.Id,
                ParentExpandKey = parentExpandKey,
                CanExpand = canExpand,
                IsExpanded = open,
                HasSearchHit = SearchHitFolders.HasHitDir(_searchHitDirs, folderPath),
                Level = level,
                IndentMargin = new System.Windows.Thickness(level * 14, 0, 0, 0)
            };
        }

        var directFolders = GetDirectMountedFolders(c, subCols);
        bool groupCanExpand = hasSubGroups || directFolders.Count > 0;
        bool groupOpen = groupCanExpand && _groupExpanded.Contains(c.Id);
        int totalCount;
        if (countCache is not null && countCache.TryGetValue(c.Id, out int cachedCount))
            totalCount = cachedCount;
        else
        {
            totalCount = CollectionTotalCount(c);
            if (countCache is not null) countCache[c.Id] = totalCount;
        }

        return new CollectionItem
        {
            Id = c.Id,
            Name = c.Name,
            Count = totalCount,
            DotBrush = brush,
            IsFolder = false,
            IsSubFolder = false,
            FolderPath = "",
            ExpandKey = c.Id,
            ParentExpandKey = parentExpandKey,
            CanExpand = groupCanExpand,
            IsExpanded = groupOpen,
            HasSearchHit = HasCollectionSearchHit(c.Id),
            Level = level,
            IndentMargin = new System.Windows.Thickness(level * 14, 0, 0, 0)
        };
    }

    private void AppendCollectionSubFolders(List<CollectionItem> target, Collection owner,
        string parentDir, int level, string parentExpandKey, System.Windows.Media.Brush dotBrush)
    {
        if (level > 32) return;

        foreach (var subDir in GetGroupSubDirs(owner, parentDir))
        {
            var key = $"dir|{owner.Id}|{CollectionDirIndex.NormalizeDir(subDir)}";
            bool canExpand = HasGroupSubDirs(owner, subDir);
            bool open = canExpand && _groupExpanded.Contains(key);

            target.Add(new CollectionItem
            {
                Id = owner.Id,
                Name = System.IO.Path.GetFileName(subDir),
                Count = CountGroupDir(owner, subDir),
                DotBrush = dotBrush,
                FolderIconBrush = MarkedFolderIconBrush(subDir),
                IsFolder = true,
                IsSubFolder = true,
                FolderPath = subDir,
                ExpandKey = key,
                ParentExpandKey = parentExpandKey,
                CanExpand = canExpand,
                IsExpanded = open,
                HasSearchHit = SearchHitFolders.HasHitDir(_searchHitDirs, subDir),
                Level = level,
                IndentMargin = new System.Windows.Thickness(level * 14, 0, 0, 0)
            });

            if (open)
                AppendCollectionSubFolders(target, owner, subDir, level + 1, key, dotBrush);
        }
    }

    private void AppendGroupChildrenRows(CollectionItem parentRow, Collection owner,
        Dictionary<string, List<Collection>> childrenByParent, List<CollectionItem> target,
        HashSet<string>? seenCols = null, Dictionary<string, int>? countCache = null)
    {
        if (parentRow.Level >= 32) return;

        if (parentRow.IsFolder)
        {
            if (string.IsNullOrEmpty(parentRow.FolderPath)) return;
            AppendCollectionSubFolders(target, owner,
                parentRow.FolderPath, parentRow.Level + 1, parentRow.ExpandKey, parentRow.DotBrush);
            return;
        }

        if (childrenByParent.TryGetValue(owner.Id, out var subCols))
        {
            foreach (var childCol in subCols)
            {
                if (string.Equals(childCol.Id, owner.Id, StringComparison.OrdinalIgnoreCase)) continue;
                if (seenCols is not null && !seenCols.Add(childCol.Id)) continue;

                var childRow = CreateCollectionRow(childCol, parentRow.Level + 1, parentRow.ExpandKey, childrenByParent, countCache);
                target.Add(childRow);
                if (childRow.CanExpand && childRow.IsExpanded)
                    AppendGroupChildrenRows(childRow, childCol, childrenByParent, target, seenCols, countCache);
            }
        }

        var directFolders = GetDirectMountedFolders(owner, subCols);
        if (directFolders.Count > 0)
        {
            var brush = CollectionBrush(owner);
            foreach (var dir in directFolders)
            {
                var key = $"dir|{owner.Id}|{CollectionDirIndex.NormalizeDir(dir)}";
                bool canExpand = HasGroupSubDirs(owner, dir);
                bool open = canExpand && _groupExpanded.Contains(key);
                int cnt = CountGroupDir(owner, dir);

                target.Add(new CollectionItem
                {
                    Id = owner.Id,
                    Name = System.IO.Path.GetFileName(CollectionDirIndex.NormalizeDir(dir)),
                    Count = cnt,
                    DotBrush = brush,
                    FolderIconBrush = CollectionFolderIconBrush(owner, dir),
                    IsFolder = true,
                    IsSubFolder = true,
                    FolderPath = dir,
                    ExpandKey = key,
                    ParentExpandKey = parentRow.ExpandKey,
                    CanExpand = canExpand,
                    IsExpanded = open,
                    HasSearchHit = SearchHitFolders.HasHitDir(_searchHitDirs, dir),
                    Level = parentRow.Level + 1,
                    IndentMargin = new System.Windows.Thickness((parentRow.Level + 1) * 14, 0, 0, 0)
                });

                if (open)
                    AppendCollectionSubFolders(target, owner, dir, parentRow.Level + 2, key, brush);
            }
        }
    }

    /// <summary>原地展開或收起群組／資料夾列，只發單次集合更新且不重建整棵左欄樹。</summary>
    private bool SetGroupRowExpanded(CollectionItem row, bool expand)
    {
        if (!row.CanExpand || row.IsExpanded == expand) return false;

        if (expand) _groupExpanded.Add(row.ExpandKey);
        else _groupExpanded.Remove(row.ExpandKey);

        int idx = _collections.IndexOf(row);
        if (idx < 0)
        {
            RefreshCollections();
            return true;
        }

        var prevSelected = CollectionList?.SelectedItem as CollectionItem;
        bool old = _suppressSidebar;
        _suppressSidebar = true;
        try
        {
            if (expand)
            {
                row.IsExpanded = true;
                var descendants = new List<CollectionItem>();
                if (FindCollection(row.Id) is { } owner)
                {
                    var childrenByParent = row.IsFolder ? new Dictionary<string, List<Collection>>() : BuildGroupChildrenLookup();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { owner.Id };
                    AppendGroupChildrenRows(row, owner, childrenByParent, descendants, seen);
                }
                _collections.InsertRange(idx + 1, descendants);
            }
            else
            {
                row.IsExpanded = false;
                int removeCount = 0;
                for (int i = idx + 1; i < _collections.Count && _collections[i].Level > row.Level; i++)
                    removeCount++;
                _collections.RemoveRange(idx + 1, removeCount);
            }

            if (CollectionList is not null && prevSelected is not null)
            {
                var target = _collections.Contains(prevSelected) ? prevSelected : null;
                if (target is null)
                {
                    var key = row.ExpandKey;
                    target = _collections.FirstOrDefault(x => string.Equals(x.ExpandKey, key, StringComparison.OrdinalIgnoreCase)) ?? row;
                }
                if (!ReferenceEquals(CollectionList.SelectedItem, target))
                    CollectionList.SelectedItem = target;
            }
        }
        finally { _suppressSidebar = old; }

        return true;
    }

    private void RefreshCollections()
    {
        InvalidateGroupDirCache();
        var items = new List<CollectionItem>();
        var childrenByParent = BuildGroupChildrenLookup();
        var countCache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (childrenByParent.TryGetValue("", out var roots))
        {
            foreach (var c in roots)
            {
                if (!seen.Add(c.Id)) continue;
                var row = CreateCollectionRow(c, 0, "", childrenByParent, countCache);
                items.Add(row);
                if (row.CanExpand && row.IsExpanded)
                    AppendGroupChildrenRows(row, c, childrenByParent, items, seen, countCache);
            }
        }

        _collections.ResetWith(items);
        if (!ReferenceEquals(CollectionList.ItemsSource, _collections))
            CollectionList.ItemsSource = _collections;
        CollectionEmptyHint.Visibility = _store.Collections.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>把 #RRGGBB 变成画刷；空或写坏了就用兜底色（v1.0.4 群组配色）。</summary>
    private static System.Windows.Media.Brush BrushOf(string hex, System.Windows.Media.Brush fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try
        {
            var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex)!;
            var b = new System.Windows.Media.SolidColorBrush(c);
            b.Freeze();
            return b;
        }
        catch { return fallback; }
    }

    /// <summary>建一个空群组：菜单、空状态按钮共用。</summary>
    private void CreateNewCollection()
    {
        var name = InputDialog.Ask(this, "新建类别", "类别名称", "我的类别");
        if (string.IsNullOrWhiteSpace(name)) return;

        var col = new Collection { Name = name.Trim() };
        _store.Collections.Add(col);
        _store.Save();
        RefreshCollections();
        ShowToast("已新建类别：" + col.Name);
    }

    /// <summary>群组同层上移 / 下移，刷新后立刻反映到侧栏与总览卡片。</summary>
    private void MoveCollection(Collection col, int delta)
    {
        if (!SidebarReorder.MoveCollectionAmongSiblings(_store.Collections, col.Id, delta)) return;

        _store.Save();
        InvalidateGroupDirCache();
        RefreshCollections();
        if (_viewKind == ViewKind.Collection) SelectCollectionRow(col);
        else if (_viewKind == ViewKind.Groups) ShowGroupsLanding();
    }

    /// <summary>刷新群组列表后，把侧栏高亮落回正在看的那个群组。</summary>
    private void SelectCollectionRow(Collection col)
    {
        var row = _collections.FirstOrDefault(c => c.Id == col.Id && !c.IsSubFolder);
        if (row is null) return;

        bool old = _suppressSidebar;
        _suppressSidebar = true;
        try { CollectionList.SelectedItem = row; }
        finally { _suppressSidebar = old; }
    }

    private Collection? FindCollection(string id) => _store.Collections.FirstOrDefault(c => c.Id == id);

    private void CollectionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSidebar) return;
        ClearOtherSidebarLists(CollectionList);
        if (CollectionList.SelectedItem is not CollectionItem item) return;
        if (FindCollection(item.Id) is not { } col) return;

        FocusKeyboard(true);

        void Navigate(bool autoExpand)
        {
            if (item.IsFolder && !string.IsNullOrEmpty(item.FolderPath))
            {
                if (autoExpand && item.CanExpand && !item.IsExpanded)
                    SetGroupRowExpanded(item, true);
                LoadCollectionView(col, item.FolderPath);
            }
            else
            {
                LoadCollectionView(col, null);
            }
        }

        if (_sidebarKeyNav)
        {
            ScheduleSidebarNav(() =>
            {
                if (!string.Equals(_sidePane, "groups", StringComparison.OrdinalIgnoreCase)) return;
                if (!ReferenceEquals(CollectionList.SelectedItem, item)) return;
                Navigate(autoExpand: false);
            });
            return;
        }

        CancelPendingSidebarNav();
        Navigate(autoExpand: true);
    }


    private void CollectionList_RightClick(object sender, MouseButtonEventArgs e)
    {
        // 右键也要把鼠标下面那一行选中，否则菜单根本弹不出来（v0.56 修）
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) is { DataContext: CollectionItem hit })
        {
            bool old = _suppressSidebar;
            _suppressSidebar = true;          // 只选中，不跳转视图
            try { CollectionList.SelectedItem = hit; }
            finally { _suppressSidebar = old; }
        }

        if (CollectionList.SelectedItem is not CollectionItem item) return;
        if (FindCollection(item.Id) is not { } col) return;
        e.Handled = true;

        if (item.IsSubFolder && !string.IsNullOrEmpty(item.FolderPath))
        {
            ShowCollectionSubFolderMenu(col, item.FolderPath);
            return;
        }
        ShowCollectionMenu(col, CollectionList);
    }

    private void ShowCollectionSubFolderMenu(Collection col, string folderPath)
    {
        var menu = new ContextMenu();

        var reveal = new MenuItem { Header = "在资源管理器中打开" };
        reveal.Click += (_, _) => RevealFolder(folderPath);
        menu.Items.Add(reveal);

        AppendFolderColorMenu(menu, folderPath);

        menu.Items.Add(new Separator());

        var removeDir = new MenuItem { Header = "从类别移除此文件夹内所有音效" };
        removeDir.Click += (_, _) => RemoveFolderPathsFromGroup(col, folderPath);
        menu.Items.Add(removeDir);

        menu.PlacementTarget = CollectionList;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private void RemoveFolderPathsFromGroup(Collection rootCol, string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        var normTarget = GroupFolderResolver.NormalizeDir(folderPath);
        int removed = 0;
        var emptySubCols = new List<Collection>();

        foreach (var node in GroupTreeNodes(rootCol))
        {
            int removedMount = node.Folders.RemoveAll(f => GroupFolderResolver.IsUnderOrSame(f, normTarget));
            removed += node.Paths.RemoveAll(p => GroupFolderResolver.IsUnderOrSame(p, normTarget));
            node.ExcludedPaths.RemoveAll(p => GroupFolderResolver.IsUnderOrSame(p, normTarget));

            // 若要移除的是某個已掛載資料夾的「子資料夾」，將底下索引音檔記入 ExcludedPaths（不拆毀父掛載）
            if (removedMount == 0 && node.Folders.Any(f => GroupFolderResolver.IsUnderOrSame(normTarget, f)))
            {
                var exSet = new HashSet<string>(node.ExcludedPaths, StringComparer.OrdinalIgnoreCase);
                foreach (var row in _db?.FilesUnderDir(normTarget) ?? new List<FileRow>())
                {
                    if (exSet.Add(row.Path))
                    {
                        node.ExcludedPaths.Add(row.Path);
                        removed++;
                    }
                }
            }

            if (removedMount > 0
                && !string.IsNullOrEmpty(node.ParentId)
                && !ReferenceEquals(node, rootCol)
                && node.Folders.Count == 0
                && node.Paths.Count == 0
                && !_store.Collections.Any(x => string.Equals(x.ParentId, node.Id, StringComparison.OrdinalIgnoreCase)))
            {
                emptySubCols.Add(node);
            }
        }

        foreach (var empty in emptySubCols)
        {
            _store.Collections.Remove(empty);
            _groupExpanded.Remove(empty.Id);
        }

        _store.Save();
        RefreshCollections();
        InvalidateViewSig();
        if (_currentCollection is not null && _viewKind == ViewKind.Collection)
            LoadCollectionView(_currentCollection, null);

        ShowToast(removed > 0 ? $"已从类别移除 {removed} 个音效" : "已从类别移除文件夹");
    }

    /// <summary>群组行的 ⋯ 按钮：重命名 / 删除。</summary>
    private void CollectionMore_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not CollectionItem item) return;
        if (FindCollection(item.Id) is not { } col) return;
        ShowCollectionMenu(col, sender as FrameworkElement);
    }

    private void ShowCollectionMenu(Collection col, System.Windows.FrameworkElement? target)
    {
        var menu = new ContextMenu();

        var sub = new MenuItem { Header = "新建子类别…" };
        sub.Click += (_, _) => CreateSubGroup(col);
        menu.Items.Add(sub);

        // 颜色（v1.0.4：群组自己的标记色）—— 左边色块、右边颜色名
        var colorMenu = new MenuItem { Header = "颜色" };
        foreach (var (hex, name) in new[]
                 {
                     ("#5AAAFE", "蓝"), ("#B47CFF", "紫"), ("#FFB74D", "橙"), ("#4DD0A0", "绿"),
                     ("#FF6B9D", "粉"), ("#7C8CFF", "靛蓝"), ("#FF8A65", "珊瑚"), ("#8BC34A", "黄绿")
                 })
        {
            string capture = hex;
            var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };

            row.Children.Add(new System.Windows.Controls.Border
            {
                Width = 16,
                Height = 16,
                CornerRadius = new System.Windows.CornerRadius(4),
                Background = BrushOf(capture, System.Windows.Media.Brushes.Transparent),
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                Margin = new System.Windows.Thickness(0, 0, 8, 0)
            });

            row.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = name,
                FontSize = Typo.Side,
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            });

            var item = new MenuItem
            {
                Header = row,
                ToolTip = capture,
                IsCheckable = true,
                IsChecked = string.Equals(col.Color, capture, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += (_, _) =>
            {
                col.Color = capture;
                foreach (var fp in col.Folders) _store.FolderColors[fp] = capture;   // 同一份颜色，两边都读
                _store.Save();
                ApplyFolderBrushes();                                   // 左栏圆点
                if (_viewKind == ViewKind.Collection && _currentCollection is { } c3)
                {
                    InvalidateViewSig();
                    LoadCollectionView(c3, _collectionDir);             // 中间卡片一起变色
                }
                else if (_viewKind == ViewKind.Groups)
                {
                    ShowGroupsLanding();
                }
            };
            colorMenu.Items.Add(item);
        }
        colorMenu.Items.Add(new Separator());

        // v1.0.4.2：自定义颜色
        var customColor = new MenuItem { Header = "自定义颜色…" };
        customColor.Click += (_, _) =>
        {
            var start = ParseHexColor(col.Color) ?? Services.AccentTheme.Base;
            colorMenu.IsSubmenuOpen = false;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                ShowColorPopupForGroup(col, start);
            }), System.Windows.Threading.DispatcherPriority.Background);
        };
        colorMenu.Items.Add(customColor);
        var defaultColor = new MenuItem { Header = "不标记颜色", IsCheckable = true, IsChecked = string.IsNullOrEmpty(col.Color) };
        defaultColor.Click += (_, _) =>
        {
            col.Color = "";
            foreach (var fp in col.Folders) _store.FolderColors.Remove(fp);
            _store.Save();
            ApplyFolderBrushes();
            if (_viewKind == ViewKind.Collection && _currentCollection is { } c4)
                LoadCollectionView(c4, _collectionDir);
            else if (_viewKind == ViewKind.Groups)
                ShowGroupsLanding();
        };
        colorMenu.Items.Add(defaultColor);
        var up = new MenuItem { Header = "上移" };
        up.Click += (_, _) => MoveCollection(col, -1);

        var down = new MenuItem { Header = "下移" };
        down.Click += (_, _) => MoveCollection(col, +1);

        var rename = new MenuItem { Header = "重命名类别…" };
        rename.Click += (_, _) =>
        {
            var name = InputDialog.Ask(this, "重命名类别", "类别名称", col.Name);
            if (string.IsNullOrWhiteSpace(name)) return;
            col.Name = name.Trim();
            _store.Save();
            RefreshCollections();
            ShowToast("已改名为：" + col.Name);
        };

        var del = new MenuItem { Header = "删除类别" };
        del.Click += (_, _) =>
        {
            var hasKids = _store.Collections.Any(x => string.Equals(x.ParentId, col.Id, StringComparison.OrdinalIgnoreCase));
            var msg = hasKids
                ? $"删除「{col.Name}」？它下面的子类别会一起删除（音效文件本身不会动）。"
                : $"删除「{col.Name}」？（音效文件本身不会动）";
            if (!Dialogs.MessageDialog.Confirm(this, "删除类别", msg)) return;
            DeleteGroupTree(col);
        };

        menu.Items.Add(colorMenu);   // 顶层与子群组皆可设置标记色

        menu.Items.Add(up);
        menu.Items.Add(down);

        // v1.0.4.3：只看某个 UCS 分类（过滤当前群组视图）
        AppendCollectionUcsFilterMenu(menu, col);

        menu.Items.Add(new Separator());
        menu.Items.Add(rename);
        menu.Items.Add(del);
        menu.PlacementTarget = target ?? CollectionList;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    /// <summary>把当前选中的音效加进某个群组（没有群组就先建一个）。</summary>
    private void AddToCollection(Collection? target)
    {
        if (_selected.Count == 0)
        {
            ShowToast("先选中要加入类别的音效");
            return;
        }

        var col = target;
        if (col is null)
        {
            var name = InputDialog.Ask(this, "新建类别", "类别名称", "我的类别");
            if (string.IsNullOrWhiteSpace(name)) return;
            col = new Collection { Name = name.Trim() };
            _store.Collections.Add(col);
        }

        int added = 0;
        foreach (var a in _selected)
        {
            if (col.Paths.Any(p => string.Equals(p, a.FilePath, StringComparison.OrdinalIgnoreCase))) continue;
            col.Paths.Add(a.FilePath);
            added++;
        }

        Services.Log.Info("群组", $"加入群组「{col.Name}」{added} 个，现共 {col.Paths.Count} 个");
        _store.Save();
        RefreshCollections();
        ShowToast(added == 0 ? $"已经在「{col.Name}」里了" : $"已加入「{col.Name}」：{added} 个");
    }

    // ── 左栏：标签 / 智能文件夹 ─────────────────────────────
    private bool _suppressPickers;



    /// <summary>右键智能文件夹：删除。</summary>

    /// <summary>把当前搜索存成智能文件夹。</summary>
    private void SaveSearch_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var query = SearchBox.Text.Trim();
        if (query.Length == 0) return;

        var name = InputDialog.Ask(this, "保存为智能文件夹",
            "以后在左栏点一下就能回到这组筛选结果。\n当前条件：" + SearchQuery.Parse(query).Describe(),
            SearchQuery.Parse(query).Describe(), "保存");
        if (name is null) return;

        try { _db?.SaveQuery(name, query); }
        catch (Exception ex) { CrashLog("保存智能文件夹失败：" + ex.Message); }
        RefreshSmartFolders();
        RefreshCollections();
    }
    /// <summary>标签相关的菜单项（右键菜单与卡片上的「＋ 标签」共用）。</summary>
    private List<object> BuildTagItems(AssetItem a)
    {
        var items = new List<object>();

        List<(string Tag, int Count)> all = new();
        try { all = _db?.TagCounts() ?? all; } catch { }

        foreach (var (tag, _) in all)
        {
            var mi = new MenuItem
            {
                Header = "#" + tag,
                IsCheckable = true,
                IsChecked = a.Tags.Any(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase))
            };
            mi.Click += (_, _) => ToggleTag(a, tag);
            items.Add(mi);
        }
        if (all.Count > 0) items.Add(new Separator());

        var newTag = new MenuItem { Header = "新建标签…" };
        newTag.Click += (_, _) =>
        {
            var name = InputDialog.Ask(this, "新建标签", "标签存在本地索引库里，可以用来搜索、做智能文件夹。", "", "加上");
            if (name is not null) ToggleTag(a, name);
        };
        items.Add(newTag);

        return items;
    }

    /// <summary>点卡片上那行标签：直接弹出标签菜单（不用记右键）。</summary>
    /// <summary>
    /// 侧栏滚轮：里面的 ListBox 各自带一个 ScrollViewer，会把滚轮事件吃掉（哪怕自己没东西可滚），
    /// 所以外层 ScrollViewer 收不到。这里用 Preview 抢在它们前面，自己滚。
    /// </summary>
    private readonly Dictionary<ScrollViewer, Scroller> _paneScrollers = new();

    private void Sidebar_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var sv = sender as ScrollViewer ?? (sender is DependencyObject d ? FindDescendant<ScrollViewer>(d) : null);
        if (sv is null) return;

        // 120 = 一格；一格滚 48px，跟系统习惯接近
        double delta = -e.Delta * 0.4;

        if (!SmoothScroll.Active)
        {
            sv.ScrollToVerticalOffset(sv.VerticalOffset + delta);
            e.Handled = true;
            return;
        }

        if (!_paneScrollers.TryGetValue(sv, out var scroller))
        {
            var target = sv;
            _paneScrollers[target] = scroller = new Scroller(
                v => target.ScrollToVerticalOffset(v),
                () => Math.Max(0, target.ExtentHeight - target.ViewportHeight));
        }

        scroller.Value = sv.VerticalOffset;     // 拖过滚动条就以实际位置为准
        scroller.ScrollBy(delta);
        e.Handled = true;
    }

    /// <summary>侧栏被拖滚动条 / 程序滚动时，让动画让路。</summary>
    private void Sidebar_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        var sv = e.OriginalSource as ScrollViewer ?? sender as ScrollViewer;
        if (sv is null) return;
        if (Math.Abs(e.VerticalChange) < 0.01) return;
        if (!_paneScrollers.TryGetValue(sv, out var scroller)) return;

        // 动画自己滚出来的变化不算"外部改动"，否则每次滚轮都会把自己打断
        if (scroller.IsRunning && Math.Abs(sv.VerticalOffset - scroller.LastApplied) < 1.5) return;

        scroller.SyncFromOutside(sv.VerticalOffset);
    }
    // ── 库管理（v0.9）：重命名 / 移除 / 重新扫描 ─────────────
    /// <summary>点库行右侧的「⋯」：重命名 / 重新扫描 / 移除。</summary>




    private static void RevealFolder(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { }
    }
    /// <summary>在资源管理器里选中这个文件。</summary>
    private static void RevealFile(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            {
                UseShellExecute = true
            });
        }
        catch { }
    }

    /// <summary>点卡片上的星星：点第 N 颗 = N 星；再点同一颗 = 清零。纯鼠标操作。</summary>
    internal void Star_Click(object sender, RoutedPropertyChangedEventArgs<int> e)
    {
        _canDrag = false;
        if ((sender as FrameworkElement)?.DataContext is not AssetItem a) return;

        int stars = Math.Clamp(e.NewValue, 1, 5);
        int next = a.Rating == stars ? 0 : stars;   // 再点同一颗 = 取消评分
        a.Rating = next;
        _store.For(a.FilePath).Rating = next;
        MarkAssetStale(a);
        _store.Save();

        FocusKeyboard(true);
    }

    // ── 文件命名 ────────────────────────────────────────────
    private static readonly Regex IndexRx = new(@"^(?<idx>\d{1,4})[_\-\s]+(?<rest>.+)$", RegexOptions.Compiled);

    private static string ParseIndex(string path)
    {
        var m = IndexRx.Match(Path.GetFileNameWithoutExtension(path));
        return m.Success ? m.Groups["idx"].Value : "";
    }

    private string ParseDisplayName(string path) => ParseDisplayName(path, _store.CleanupRules);

    private static string ParseDisplayName(string path, IEnumerable<string>? rules)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var m = IndexRx.Match(name);
        if (m.Success) name = m.Groups["rest"].Value;
        return NameCleaner.Clean(name, rules);
    }

    private static string ShortLabel(string name, int max) => name.Length <= max ? name : name[..max] + "…";

    // ── 搜索 ────────────────────────────────────────────────
    private void UpdateSearchAffordances()
    {
        bool has = SearchBox.Text.Length > 0;
        SearchHint.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        ClearSearchBtn.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSearchAffordances();
        if (!_suppressSearch) HideSearchHistory();      // 開始打字就收起
        if (!_suppressSearch && !_aiTextMode && SearchBox.Text.Length > 0 && !SearchBox.Text.StartsWith('~'))
            PreloadSearchItems();       // 開始打字就先備妥清單（AI 白話搜尋用不到）
        if (_imeComposing) return;      // 输入法组字中
        if (_suppressSearch) return;

        // 使用者手動刪光搜尋框文字 → 立即退出搜尋並清除左側欄標記
        if (SearchBox.Text.Length == 0 && (_searchMode || !string.IsNullOrEmpty(_activeSearchQuery)))
        {
            ExitSearchFromUserClear();
            return;
        }

        // 打字中不即時覆寫目前搜尋結果與歷史，按 Enter 提交才更新
    }

    /// <summary>
    /// 搜索视图：整个库都放进 _all，ApplyFilter 再按关键词筛。
    /// 这样在库根（只显示文件夹卡片、_all 是空的）也能搜到东西。
    /// </summary>


    /// <summary>清除搜尋狀態與左側欄命中標記。</summary>
    private void ClearSearch()
    {
        _searchWaiting = false;
        if (!_searchMode && string.IsNullOrEmpty(_activeSearchQuery) && string.IsNullOrEmpty(SearchBox.Text) && _searchHitDirs.Count == 0)
        {
            UpdateRelevanceSortPillVisibility();
            return;
        }

        _suppressSearch = true;
        try
        {
            SearchBox.Text = "";
        }
        finally { _suppressSearch = false; }
        UpdateSearchAffordances();

        _searchMode = false;
        _activeSearchQuery = "";
        SaveSearchPill.Visibility = Visibility.Collapsed;
        if (RelatedChip is not null) RelatedChip.Visibility = Visibility.Collapsed;
        EnsureGlobalSearchHits("");
        UpdateRelevanceSortPillVisibility();

        // 智能文件夹的高亮也跟着退掉（同一时间只允许一处"亮"）
        _suppressPickers = true;
        try { SmartList.SelectedIndex = -1; }
        finally { _suppressPickers = false; }
    }


    // ── 选择 ────────────────────────────────────────────────
    private void AssetCard_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AssetItem a) return;
        FocusKeyboard(true);

        // 双击 = 固定播放 / 取消固定。这是唯一允许"鼠标移开还在响"的入口。
        if (e.ClickCount == 2)
        {
            _canDrag = false;
            TogglePin(a);
            e.Handled = true;
            return;
        }

        // #51：Ctrl 加选 / Shift 连选 / 单击单选，统一交给 SelectionViewModel 判定
        var mod = Keyboard.Modifiers;
        bool singleSelect = (mod & (ModifierKeys.Control | ModifierKeys.Shift)) == 0;
        if ((mod & ModifierKeys.Control) != 0)
        {
            _selection.Toggle(a);
        }
        else if ((mod & ModifierKeys.Shift) != 0 && _selection.Anchor is not null)
        {
            _selection.SelectRange(_view.ToList(), a);
        }
        else
        {
            _selection.SelectOnly(a);
        }

        ApplySelection();
        if (singleSelect && _store.ClickAutoPlay) PlayAssetFromStart(a);
        _pressPoint = e.GetPosition(this);
        _dragItem = a;
        _canDrag = true;
    }

    /// <summary>把 SelectionViewModel 的结果同步到镜像集合与卡片选中态。</summary>
    private void ApplySelection()
    {
        _selected.Clear();
        foreach (var x in _selection.Items) _selected.Add(x);
        _anchor = _selection.Anchor;
        SyncSelection();
        TrackSelection();     // v1.0.4：把这一步记进选中历史（Alt+← 用）

        // 右栏：只选中一个才展开
        // 右栏：单选显示这一条；多选显示"锚点那条"，这样批量改分类时右栏有东西可点
        ShowDetail(MultiAnchor());
    }

    /// <summary>多选时右栏显示哪一条：优先锚点（最后点的那条），否则第一条。</summary>
    private AssetItem? MultiAnchor()
    {
        if (_selected.Count == 0) return null;
        if (_anchor is not null && _selected.Contains(_anchor)) return _anchor;
        return _selected.First();
    }

    private void SyncSelection()
    {
        foreach (var a in _all) a.IsSelected = _selected.Contains(a);
    }


    private void TogglePin(AssetItem a)
    {
        if (ReferenceEquals(_pinned, a))
        {
            _pinned = null;
            _audio.Stop(60);
            SetPlaying(null);
            UpdatePlayIcon(false);
        }
        else
        {
            _pinned = a;
            _audio.Play(a.FilePath, loop: true);
            SetPlaying(a);
            UpdatePlayIcon(true);
        }
        SyncPinFlags();
    }


    // ── 拖拽幽灵（#29）：拖到 DAW 之前能看到"拖的是什么、几个" ─────
    private Window? _dragGhost;
    private DispatcherTimer? _ghostTimer;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);




    /// <summary>物理像素 → DIP 的缩放（幽灵窗 Left/Top 用的是 DIP）。</summary>
    private double VisualDpi
    {
        get
        {
            var src = PresentationSource.FromVisual(this);
            return src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        }
    }

    // ── 悬停试听 ────────────────────────────────────────────



    // ── 播放控制 ────────────────────────────────────────────

    private void StopBtn_Click(object sender, RoutedEventArgs e)
    {
        _pinned = null;
        _audio.Stop(60);
        SetPlaying(null);
        UpdatePlayIcon(false);
        SyncPinFlags();
        e.Handled = true;
    }


    // ── 播放头刷新：跟着 WPF 的渲染帧走（螢幕刷新率），而不是 50ms 定时器 ──
    private void StartFrames()
    {
        if (_frameHooked) return;
        CompositionTarget.Rendering += OnFrame;
        _frameHooked = true;
    }

    private void StopFrames()
    {
        if (!_frameHooked) return;
        CompositionTarget.Rendering -= OnFrame;
        _frameHooked = false;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var a = _nowPlaying;
        if (a is null) { StopFrames(); return; }
        if (_audio.Playhead is not { } sample) return;

        // WPF 同一幀可能回呼多次：以畫面時間去重，不另設上限，螢幕多快就多快
        var frame = ((RenderingEventArgs)e).RenderingTime;
        if (frame == _lastFrameTime) return;
        _lastFrameTime = frame;

        double dur = a.DurationMs > 0 ? a.DurationMs : _audio.LengthMs;
        if (dur <= 0) return;

        double pos = _playhead.Advance(frame.TotalMilliseconds, sample);
        double frac = Math.Clamp(pos / dur, 0, 1);

        a.Playhead = frac;

        // 底部大波形上的播放头
        if (_detailItem is not null && ReferenceEquals(_detailItem, a))
        {
            DetailWave.PlayheadMs = pos;
            _detailPosMs = pos;
        }

        string t = Fmt(pos);
        if (t != _lastTime)                 // 文本只在"秒百分位"变化时更新
        {
            _lastTime = t;
            PlayerTime.Text = t + " / " + Fmt(dur);
        }
    }

    /// <summary>鼠标在波形上移动：画一条游标线，指示"点下去会从哪里开始"。</summary>


    /// <summary>鼠标捕获意外丢失（比如切窗口）：把拖动状态收干净，免得播放停不下来。</summary>
    /// <summary>点击波形任意位置：立刻从该位置起播（区间外则重建循环区间）。</summary>
    /// <summary>在波形上按下：从该处开始播（并在按住期间连续拖动定位）。</summary>

    /// <summary>松手：结束拖动定位。</summary>

    /// <summary>把播放位置跳到波形上的某个 x（也负责"没在播就先播"）。</summary>


    private static string Fmt(double ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return $"{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds / 10:00}";
    }

    // ── 帧率探针（SV_FPS=1 时每秒把实测帧数写入临时文件）──────────
    private int _fpsCount;
    private DateTime _fpsLast;
    private double _fpsGapSum;
    private double _fpsGapMax;
    private int _fpsSlow;
    private DateTime _fpsStart = DateTime.Now;
    private static readonly bool FpsProbe = Environment.GetEnvironmentVariable("SV_FPS") == "1";
    private static readonly string FpsPath = Path.Combine(Path.GetTempPath(), "sv-fps.txt");



    // ── 键盘 ────────────────────────────────────────────────
    // ── 右键「添加到声渊」（#49）──────────────────────────
    /// <summary>启动参数 --add 带来的路径（App 在创建主窗口前塞进来）。</summary>
    public static string? PendingAdd { get; set; }

    /// <summary>把外部文件收进来：确保它所在的文件夹是个库，然后跳到那个文件夹并选中它。</summary>

    private string? _pendingSelect;

    private FolderItem? FindFolderNode(string path)
    {
        FolderItem? Search(FolderItem node)
        {
            if (string.Equals(node.Path, path, StringComparison.OrdinalIgnoreCase)) return node;
            foreach (var c in node.Children)
            {
                var hit = Search(c);
                if (hit is not null) return hit;
            }
            return null;
        }

        foreach (var n in _side) { var hit = Search(n); if (hit is not null) return hit; }
        return null;
    }
    private void SelectByPath(string file)
    {
        var item = _all.FirstOrDefault(a => string.Equals(a.FilePath, file, StringComparison.OrdinalIgnoreCase));
        if (item is null) return;

        _selected.Clear();
        _selected.Add(item);
        SyncSelection();
        AssetList.ScrollIntoView(item);
        ShowToast("已定位：" + item.DisplayName);
    }
    // ── 元数据（#15）─────────────────────────────────────
    private readonly Dictionary<string, AudioMeta> _metaCache = new(StringComparer.OrdinalIgnoreCase);

    private AudioMeta MetaOf(string path)
    {
        if (_metaCache.TryGetValue(path, out var m)) return m;
        m = MetadataReader.Read(path);
        _metaCache[path] = m;
        return m;
    }

    /// <summary>#28：把选中的东西放进剪贴板——文件（DAW 能直接粘）或路径文本。</summary>
    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        // 正在文字輸入框內打字時，除了 Esc 一律不攔截（空格/F/WASD/數字都是正常輸入）
        // 輸入法正在組字（拼音／注音選字）或操作展開中選單時不要把按鍵當快捷鍵
        bool typing = Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox;
        if (typing)
        {
            if (e.Key == Key.ImeProcessed) { _imeComposing = true; return; }
            _imeComposing = false;
            if (e.Key != Key.Escape) return;
            if (IsSearchHistoryOpen)            // Esc 先收搜尋歷史，不動目前的搜尋結果
            {
                HideSearchHistory();
                e.Handled = true;
                return;
            }
            if (!ReferenceEquals(Keyboard.FocusedElement, SearchBox))
            {
                FocusKeyboard(true);
                e.Handled = true;
                return;
            }
        }
        else
        {
            _imeComposing = false;
            if (IsPopupMenuOrDropDownFocused()) return;
        }

        var key = ShortcutRegistry.NormalizeEffectiveKey(e.Key, e.SystemKey, e.ImeProcessedKey);
        var mods = ShortcutRegistry.NormalizeModifiers(Keyboard.Modifiers);
        if (key == Key.None || ShortcutRegistry.IsPureModifierKey(key)) return;

        // alt+← / alt+→ 等瀏覽歷史快捷鍵（要在下面的裸方向鍵之前判，避免被搶走）
        if (HandleNavKeys(e)) return;

        // 視窗切換與分頁快捷鍵
        if (_shortcuts.Matches(ShortcutActionId.ToggleSidebar, key, mods))
        {
            ToggleSidebar();
            e.Handled = true;
            return;
        }
        if (_shortcuts.Matches(ShortcutActionId.NewTab, key, mods))
        {
            OpenViewInNewTab(new ViewTab { Title = "全部音效", Kind = "all" });
            e.Handled = true;
            return;
        }
        if (_shortcuts.Matches(ShortcutActionId.CloseTab, key, mods))
        {
            CloseTab(_activeTab);
            e.Handled = true;
            return;
        }
        if (_shortcuts.Matches(ShortcutActionId.ToggleDetail, key, mods))
        {
            ToggleDetailPanel();
            e.Handled = true;
            return;
        }

        // #28：複製檔案本身（拖拽不靈的 DAW 可直接貼上）或複製路徑
        if (_shortcuts.Matches(ShortcutActionId.CopyFiles, key, mods))
        {
            CopySelection(toFiles: true);
            e.Handled = true;
            return;
        }
        if (_shortcuts.Matches(ShortcutActionId.CopyPath, key, mods))
        {
            CopySelection(toFiles: false);
            e.Handled = true;
            return;
        }

        // 分區導覽（左欄：展開/收起/選父層；中間清單：上下切換自動播、右鍵重播）
        if (HandleZoneNavKeys(e, key, mods)) return;

        // 詳情波形選區與瞬態切點
        if (_detailItem is not null)
        {
            if (_shortcuts.Matches(ShortcutActionId.MarkIn, key, mods))
            {
                DetailMarkIn_Click(this, null!);
                e.Handled = true;
                return;
            }
            if (_shortcuts.Matches(ShortcutActionId.MarkOut, key, mods))
            {
                DetailMarkOut_Click(this, null!);
                e.Handled = true;
                return;
            }
            if (_shortcuts.Matches(ShortcutActionId.ClearSelection, key, mods))
            {
                DetailClearSel_Click(this, null!);
                e.Handled = true;
                return;
            }
            if (_keyZone == KeyZone.Detail && _shortcuts.Matches(ShortcutActionId.NavLeft, key, mods))
            {
                SeekDetail(-1);
                e.Handled = true;
                return;
            }
            if (_keyZone == KeyZone.Detail && _shortcuts.Matches(ShortcutActionId.NavRight, key, mods))
            {
                SeekDetail(+1);
                e.Handled = true;
                return;
            }
            if (_shortcuts.Matches(ShortcutActionId.PrevTransient, key, mods))
            {
                StepTransient(-1, selectSegment: false);
                e.Handled = true;
                return;
            }
            if (_shortcuts.Matches(ShortcutActionId.NextTransient, key, mods))
            {
                StepTransient(+1, selectSegment: false);
                e.Handled = true;
                return;
            }
            if (_shortcuts.Matches(ShortcutActionId.SelectPrevTransient, key, mods))
            {
                StepTransient(-1, selectSegment: true);
                e.Handled = true;
                return;
            }
            if (_shortcuts.Matches(ShortcutActionId.SelectNextTransient, key, mods))
            {
                StepTransient(+1, selectSegment: true);
                e.Handled = true;
                return;
            }
        }

        if (_shortcuts.Matches(ShortcutActionId.PlayPause, key, mods))
        {
            PlayPause_Click(this, null!);
            e.Handled = true;
            return;
        }
        if (_shortcuts.Matches(ShortcutActionId.SpotToDaw, key, mods))
        {
            e.Handled = true;
            _ = SpotSelectionToDawAsync();
            return;
        }
        if (_shortcuts.Matches(ShortcutActionId.SelectAll, key, mods))
        {
            _selection.SelectAll(_view);
            ApplySelection();
            e.Handled = true;
            return;
        }
        if (_shortcuts.Matches(ShortcutActionId.ExportSelected, key, mods))
        {
            e.Handled = true;
            _ = ExportAsync();
            return;
        }
        if (_shortcuts.Matches(ShortcutActionId.ClearOrClose, key, mods))
        {
            // 先關右欄，再清搜尋／選中
            if (_detailOpen && !IsSearchActive && string.IsNullOrEmpty(SearchBox.Text))
            {
                CloseDetail();
                e.Handled = true;
                return;
            }
            if (IsSearchActive || !string.IsNullOrEmpty(SearchBox.Text))
            {
                ExitSearchFromUserClear();
            }
            else
            {
                _selection.Clear();
                ApplySelection();
            }
            e.Handled = true;
            return;
        }
        if (_shortcuts.Matches(ShortcutActionId.Rate1, key, mods)) { RateSelected(1); e.Handled = true; return; }
        if (_shortcuts.Matches(ShortcutActionId.Rate2, key, mods)) { RateSelected(2); e.Handled = true; return; }
        if (_shortcuts.Matches(ShortcutActionId.Rate3, key, mods)) { RateSelected(3); e.Handled = true; return; }
        if (_shortcuts.Matches(ShortcutActionId.Rate4, key, mods)) { RateSelected(4); e.Handled = true; return; }
        if (_shortcuts.Matches(ShortcutActionId.Rate5, key, mods)) { RateSelected(5); e.Handled = true; return; }
        if (_shortcuts.Matches(ShortcutActionId.RateClear, key, mods)) { RateSelected(0); e.Handled = true; return; }
    }

    private void RateSelected(int stars)
    {
        if (_selected.Count == 0) return;
        foreach (var a in _selected.ToList())
        {
            a.Rating = stars;
            _store.For(a.FilePath).Rating = stars;
            MarkAssetStale(a);
        }
        _store.Save();
    }

    // ── 拖入导入 ────────────────────────────────────────────
    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;

        int skipped = 0;
        foreach (var p in paths)
        {
            // v1.0.4：拖出切片失手丢回自己窗口时，别把声渊自己的缓存/数据目录当成新库
            if (IsOwnDataPath(p)) { skipped++; continue; }

            if (Directory.Exists(p)) await AddLibraryAsync(p);
            else if (File.Exists(p) && AudioFormats.IsAudio(p))
            {
                var dir = Path.GetDirectoryName(p);
                if (dir is not null && !IsOwnDataPath(dir)) await AddLibraryAsync(dir);
                else skipped++;
            }
        }

        if (skipped > 0)
            ShowToast(skipped == paths.Length ? "这是声渊自己的缓存目录，不能加成库" : "已跳过声渊自己的缓存目录");

        e.Handled = true;
    }

    /// <summary>路径是不是落在声渊自己的数据目录（配置 / 索引 / 切片缓存）里。</summary>
    private static bool IsOwnDataPath(string path)
    {
        try
        {
            var data = Path.GetFullPath( Services.AppPaths.DataDir ).TrimEnd('\\');
            var p = Path.GetFullPath(path).TrimEnd('\\');
            return string.Equals(p, data, StringComparison.OrdinalIgnoreCase)
                || p.StartsWith(data + "\\", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>#17：加库前先认一下这个素材包（封面/授权/没下完/版本）。</summary>

    // ── 播放设置：循环模式 / 归一化 / 音量 / 输出设备 ───────────
    private static string LoopLabel(LoopMode m) => m switch
    {
        LoopMode.Smart => "循环：智能",
        LoopMode.Once => "单次播放",
        _ => "循环：整段"
    };

    private void LoopBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_audio.Mode == LoopMode.Once)
        {
            _audio.Mode = _lastLoopOnMode == LoopMode.Once ? LoopMode.Whole : _lastLoopOnMode;
        }
        else
        {
            _lastLoopOnMode = _audio.Mode;
            _audio.Mode = LoopMode.Once;
        }

        _store.LoopMode = _audio.Mode.ToString();
        _store.Save();
        SyncTogglePills();
        RestartCurrent();
        e.Handled = true;
    }

    private void LoopBtn_RightClick(object sender, MouseButtonEventArgs e)
    {
        var menu = new ContextMenu();
        foreach (var (mode, label) in new[]
        {
            (LoopMode.Whole, "整段循环（从头到尾）"),
            (LoopMode.Smart, "智能循环（跳过首尾静音）"),
            (LoopMode.Once, "单次播放（放完即停）")
        })
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = _audio.Mode == mode };
            item.Click += (_, _) =>
            {
                _audio.Mode = mode;
                if (mode != LoopMode.Once) _lastLoopOnMode = mode;
                _store.LoopMode = mode.ToString();
                _store.Save();
                SyncTogglePills();
                RestartCurrent();
            };
            menu.Items.Add(item);
        }
        OpenMenu(menu, LoopPill, System.Windows.Controls.Primitives.PlacementMode.Top);
        e.Handled = true;
    }

    private void AutoPlayBtn_Click(object sender, RoutedEventArgs e)
    {
        _store.ClickAutoPlay = !_store.ClickAutoPlay;
        _store.Save();
        SyncTogglePills();
        e.Handled = true;
    }

    private void Device_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        foreach (var (id, name) in AudioEngine.EnumerateDevices())
        {
            var item = new MenuItem
            {
                Header = name,
                IsCheckable = true,
                IsChecked = string.Equals(_audio.DeviceId, id, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += (_, _) =>
            {
                _audio.SetDevice(id);
                DeviceText.Text = ShortDevice(name);
                _store.DeviceId = id;
                _store.Save();
                RestartCurrent();
            };
            menu.Items.Add(item);
        }
        OpenMenu(menu, DevicePill, System.Windows.Controls.Primitives.PlacementMode.Top);
        e.Handled = true;
    }

    private void RestartCurrent()
    {
        var a = _nowPlaying;
        if (a is null) return;
        if (ReferenceEquals(_detailItem, a) && HasActiveDetailSelection(out _, out _))
        {
            PlayDetailSelection();
            return;
        }
        if (_audio.Play(a.FilePath, loop: true))
        {
            SetPlaying(a);
            UpdatePlayIcon(true);
        }
    }

    private static void OpenMenu(ContextMenu menu, UIElement target,
                                 System.Windows.Controls.Primitives.PlacementMode mode)
    {
        menu.PlacementTarget = target;
        menu.Placement = mode;
        menu.IsOpen = true;
    }

    // ── 音量滑杆 ────────────────────────────────────────────
    private void Vol_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _volDragging = true;
        VolTrack.CaptureMouse();
        SetVolumeFrom(e.GetPosition(VolTrack).X);
        e.Handled = true;
    }

    private void Vol_MouseMove(object sender, MouseEventArgs e)
    {
        if (_volDragging) SetVolumeFrom(e.GetPosition(VolTrack).X);
    }

    private void Vol_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_volDragging) return;
        _volDragging = false;
        VolTrack.ReleaseMouseCapture();
        _store.Volume = _audio.Volume;
        _store.Save();
        e.Handled = true;
    }

    private void Vol_LostCapture(object sender, MouseEventArgs e)
    {
        if (!_volDragging) return;
        _volDragging = false;
        _store.Volume = _audio.Volume;
        _store.Save();
    }

    private void Vol_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        float step = e.Delta > 0 ? 0.05f : -0.05f;
        _audio.Volume = (float)Math.Clamp(_audio.Volume + step, 0f, 1f);
        UpdateVolumeUi();
        _store.Volume = _audio.Volume;
        _store.SaveDebounced();     // 滾輪每格都會進來，合併成一次寫檔
        e.Handled = true;
    }

    private void SetVolumeFrom(double x)
    {
        double w = VolTrack.ActualWidth;
        if (w <= 0) return;
        _audio.Volume = (float)Math.Clamp(x / w, 0, 1);
        UpdateVolumeUi();
    }

    private void VolIcon_Click(object sender, MouseButtonEventArgs e)
    {
        if (_audio.Volume > 0.001f)
        {
            _mutedPrevVolume = _audio.Volume;
            _audio.Volume = 0f;
        }
        else
        {
            _audio.Volume = _mutedPrevVolume > 0.05f ? _mutedPrevVolume : 0.85f;
        }
        UpdateVolumeUi();
        _store.Volume = _audio.Volume;
        _store.Save();
        e.Handled = true;
    }

    private void UpdateVolumeUi()
    {
        double w = VolTrack.ActualWidth > 0 ? VolTrack.ActualWidth : 74;
        double v = Math.Clamp(_audio.Volume, 0, 1);
        VolFill.Width = Math.Max(0, w * v);
        VolThumb.Margin = new Thickness(Math.Max(0, w * v - 5), 0, 0, 0);
        if (VolIcon is not null)
            VolIcon.Text = v <= 0.001 ? "\uE74F" : "\uE767";
        if (VolText is not null)
            VolText.Text = $"{(int)Math.Round(v * 100)}%";
    }

    // ── 播放速度（變速變調：慢 5x – 快 5x，對數對稱刻度） ───────
    private void Speed_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount >= 2)
        {
            _audio.PlaybackSpeed = 1f;
            UpdateSpeedUi();
            e.Handled = true;
            return;
        }
        _speedDragging = true;
        SpeedTrack.CaptureMouse();
        SetSpeedFrom(e.GetPosition(SpeedTrack).X);
        e.Handled = true;
    }

    private void Speed_MouseMove(object sender, MouseEventArgs e)
    {
        if (_speedDragging) SetSpeedFrom(e.GetPosition(SpeedTrack).X);
    }

    private void Speed_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_speedDragging) return;
        _speedDragging = false;
        SpeedTrack.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void Speed_LostCapture(object sender, MouseEventArgs e) => _speedDragging = false;

    private void Speed_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        double frac = Math.Clamp((Math.Log(_audio.PlaybackSpeed, 5.0) + 1.0) * 0.5, 0, 1);
        double next = Math.Clamp(frac + (e.Delta > 0 ? 0.05 : -0.05), 0, 1);
        if (Math.Abs(next - 0.5) < 0.025)
            _audio.PlaybackSpeed = 1f;
        else
            _audio.PlaybackSpeed = (float)Math.Pow(5.0, next * 2.0 - 1.0);
        UpdateSpeedUi();
        e.Handled = true;
    }

    private void SpeedReset_Click(object sender, MouseButtonEventArgs e)
    {
        _audio.PlaybackSpeed = 1f;
        UpdateSpeedUi();
        e.Handled = true;
    }

    private void SetSpeedFrom(double x)
    {
        double w = SpeedTrack.ActualWidth;
        if (w <= 0) return;

        double frac = Math.Clamp(x / w, 0, 1);
        if (Math.Abs(frac - 0.5) < 0.025)
        {
            _audio.PlaybackSpeed = 1f;
        }
        else
        {
            double pos = frac * 2.0 - 1.0; // -1 → 0.2x, 0 → 1.0x, +1 → 5.0x
            _audio.PlaybackSpeed = (float)Math.Pow(5.0, pos);
        }
        UpdateSpeedUi();
    }

    private void UpdateSpeedUi()
    {
        if (SpeedTrack is null || SpeedFill is null || SpeedThumb is null || SpeedText is null) return;
        double w = SpeedTrack.ActualWidth > 0 ? SpeedTrack.ActualWidth : 84;
        double frac = Math.Clamp((Math.Log(_audio.PlaybackSpeed, 5.0) + 1.0) * 0.5, 0, 1);
        SpeedFill.Width = Math.Max(0, w * frac);
        SpeedThumb.Margin = new Thickness(Math.Max(0, w * frac - 5), 0, 0, 0);

        int pct = (int)Math.Round(_audio.PlaybackSpeed * 100);
        SpeedText.Text = $"{pct}%";
        SpeedText.Tag = Math.Abs(pct - 100) <= 1 ? "" : "changed";
    }

    // ── 底部波形水平縮放（1x – 16x） ─────────────────────────
    private void WaveZoom_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount >= 2)
        {
            DetailWave.Zoom = 1.0;
            UpdateWaveZoomUi(1.0);
            e.Handled = true;
            return;
        }
        _waveZoomDragging = true;
        WaveZoomTrack.CaptureMouse();
        SetWaveZoomFrom(e.GetPosition(WaveZoomTrack).X);
        e.Handled = true;
    }

    private void WaveZoom_MouseMove(object sender, MouseEventArgs e)
    {
        if (_waveZoomDragging) SetWaveZoomFrom(e.GetPosition(WaveZoomTrack).X);
    }

    private void WaveZoom_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_waveZoomDragging) return;
        _waveZoomDragging = false;
        WaveZoomTrack.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void WaveZoom_LostCapture(object sender, MouseEventArgs e) => _waveZoomDragging = false;

    private void WaveZoom_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        double cur = Math.Clamp(DetailWave.Zoom, 1.0, 16.0);
        double next = e.Delta > 0 ? cur * 1.25 : cur / 1.25;
        DetailWave.Zoom = Math.Clamp(next, 1.0, 16.0);
        UpdateWaveZoomUi(DetailWave.Zoom);
        e.Handled = true;
    }

    private void SetWaveZoomFrom(double x)
    {
        double w = WaveZoomTrack.ActualWidth;
        if (w <= 0) return;
        double frac = Math.Clamp(x / w, 0, 1);
        double zoom = Math.Pow(16.0, frac);
        DetailWave.Zoom = zoom;
        UpdateWaveZoomUi(DetailWave.Zoom);
    }

    private void UpdateWaveZoomUi(double zoom)
    {
        if (WaveZoomTrack is null || WaveZoomFill is null || WaveZoomThumb is null) return;
        double w = WaveZoomTrack.ActualWidth > 0 ? WaveZoomTrack.ActualWidth : 80;
        double frac = Math.Clamp(Math.Log(Math.Clamp(zoom, 1.0, 16.0), 16.0), 0, 1);
        WaveZoomFill.Width = Math.Max(0, w * frac);
        WaveZoomThumb.Margin = new Thickness(Math.Max(0, w * frac - 5), 0, 0, 0);
        WaveZoomTrack.ToolTip = Services.Lang.T($"波形缩放：{zoom:0.0}x（滚轮微调，双击恢复 1x）");
    }

    // ── 排序 / 深度 ─────────────────────────────────────────
    private static readonly string[] SortNames = { "名称", "时长", "评分", "导入顺序" };

    private void UpdateSortLabel()
    {
        if (_viewKind == ViewKind.Similar && _preserveSimilarOrder)
        {
            Services.Lang.SetText(SortText, "相似度 ↓");
            return;
        }
        if (!string.IsNullOrEmpty(_sortColumn) && Models.ListColumns.MetaOf(_sortColumn) is { } meta)
        {
            Services.Lang.SetText(SortText, meta.Title + (_sortDesc ? " ↓" : " ↑"));
            return;
        }
        Services.Lang.SetText(SortText, SortNames[_sortMode] + (_sortDesc ? " ↓" : " ↑"));
    }

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();

        for (int i = 0; i < SortNames.Length; i++)
        {
            int idx = i;
            var item = new MenuItem { Header = SortNames[i], IsCheckable = true, IsChecked = string.IsNullOrEmpty(_sortColumn) && _sortMode == idx };
            item.Click += (_, _) =>
            {
                _preserveSimilarOrder = false;
                ClearColumnSortIndicator();
                _sortMode = idx;
                _sortDesc = RecallSortDir(idx);       // 每个排序键记自己的升降
                _store.SortMode = _sortMode;
                _store.Save();
                UpdateSortLabel();
                ApplyFilter();
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());

        var asc = new MenuItem { Header = "↑ 升序", IsCheckable = true, IsChecked = !_sortDesc };
        asc.Click += (_, _) =>
        {
            _preserveSimilarOrder = false;
            _sortDesc = false;
            AssetColHeader?.Refresh(_listCols, _sortColumn, _sortDesc);
            UpdateSortLabel();
            ApplyFilter();
        };
        menu.Items.Add(asc);

        var desc = new MenuItem { Header = "↓ 降序", IsCheckable = true, IsChecked = _sortDesc };
        desc.Click += (_, _) =>
        {
            _preserveSimilarOrder = false;
            _sortDesc = true;
            AssetColHeader?.Refresh(_listCols, _sortColumn, _sortDesc);
            UpdateSortLabel();
            ApplyFilter();
        };
        menu.Items.Add(desc);

        OpenMenu(menu, SortPill, System.Windows.Controls.Primitives.PlacementMode.Bottom);
        e.Handled = true;
    }

    private void RelevanceSortPill_Click(object sender, RoutedEventArgs e)
    {
        _store.SearchRelevanceSort = !_store.SearchRelevanceSort;
        _store.Save();
        SyncTogglePills();
        e.Handled = true;

        if (_searchMode || !string.IsNullOrWhiteSpace(SearchBox?.Text))
            ApplyFilter();
    }

    private void Depth_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ToggleDeepMode();
    }

    private void ToggleDeepMode()
    {
        _deep = !_deep;
        Services.Lang.SetText(DepthText, _deep ? "深度：开" : "深度：关");
        _store.DeepMode = _deep;
        _store.Save();
        SyncTogglePills();

        InvalidateViewSig();
        if (_currentFolder is not null) OpenFolder(_currentFolder);
        else if (_viewKind == ViewKind.Collection && _currentCollection is not null)
            LoadCollectionView(_currentCollection, _collectionDir);
        else if (_viewKind == ViewKind.Library && _lib is not null) ShowLibrary(_lib.RootPath);
        else if (_viewKind == ViewKind.All)
        {
            if (!(IsSearchActive && _currentCollection is null))
                LoadAllView();
        }
        else if (_viewKind == ViewKind.Recent) LoadRecentView();
    }

    // ── 批量导出 + CSV（右上角按钮已移除，保留右键菜单与 Ctrl+E）──



    /// <summary>复制文件 + 写 CSV 清单。返回数量与清单文件名。</summary>
    /// <summary>复制文件 + 写 CSV 清单；带进度回调与取消。</summary>



    // ── 左栏 ────────────────────────────────────────────────
    private void FolderCard_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is FolderItem f && !f.IsLibrary)
        {
            // 群组总览里的卡片：Path 是 "coll:<群组Id>"，点开进入那个群组
            if (_viewKind == ViewKind.Groups && f.Path.StartsWith("coll:", StringComparison.Ordinal))
            {
                var id = f.Path.Substring("coll:".Length);
                var target = _store.Collections.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));

                if (target is not null)
                {
                    LoadCollectionView(target);
                }

                e.Handled = true;
                return;
            }

            // 群组视图里点文件夹卡片必须**留在群组里**（v1.0.4.3）。
            // 以前直接 OpenFolder 会切到"目录"视图，那是全量索引、不认群组排除名单，
            // 于是"从群组中移除"掉的那条又冒出来 —— owner 看到的就是"删了还在、数量还是 13"。
            if (_viewKind == ViewKind.Collection && _currentCollection is { } col && !string.IsNullOrEmpty(f.Path))
                LoadCollectionView(col, f.Path);
            else if (_viewKind == ViewKind.Favorites && !string.IsNullOrEmpty(f.Path))
                ShowFavDiskFolder(f.Path);
            else
                OpenFolder(f);
        }
        e.Handled = true;
    }


    private void QuickList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressQuick) return;                        // 程序性清空选中时不要再触发加载
        ClearOtherSidebarLists(QuickList);
        if (QuickList.SelectedIndex < 0) return;
        FocusKeyboard(true);

        switch (QuickList.SelectedIndex)
        {
            case 0: LoadAllView(); break;
            case 1: LoadFavoritesView(); break;
            case 2: LoadRecentView(); break;
            case 3: LoadTagsView(); break;
            case 4: LoadPlayedView(); break;
        }
    }

    // ── 标签页（v0.8）：集中改名 / 删除 ─────────────────────

    private void RefreshTagPage()
    {
        List<(string Tag, int Count)> counts;
        try { counts = _db?.TagCounts() ?? new List<(string, int)>(); }
        catch (Exception ex) { CrashLog("读标签失败：" + ex.Message); counts = new List<(string, int)>(); }

        TagPageList.ItemTemplate = (DataTemplate)FindResource("TagRowTpl");
        TagPageList.ItemsSource = counts.Select(c => new TagRow(c.Tag, c.Count)).ToList();

        int files = counts.Sum(c => c.Count);
        ContentStat.Text = $"{counts.Count} {Lang.T("个标签")} · {files} {Lang.T("处标记")}";

        if (counts.Count == 0)
            ShowEmptyView("还没有标签", "点任意卡片底部的「＋ 标签」就能加；一个音效可以有多个标签。", "\uE8B7");
        else
            HideEmptyViews();
    }

    /// <summary>点标签页的一行：筛出这个标签下的音效。</summary>

    /// <summary>打开某个标签下的音效（面包屑：库名 › 标签 › #标签）。</summary>
    private void OpenTag(string tag)
    {
        if (_lib?.Root is null) return;

        ClearSearch();
        _viewKind = ViewKind.TagDetail;
        _currentTag = tag;
        _favoritesOnly = false;
        _currentFolder = null;
        _viewLibRoot = _lib.RootPath;

        ContentTitle.Text = "#" + tag;
        ApplyContentLayout(false, true);

        var trail = TrailFor(null);
        trail.Add((Lang.T("标签"), null, LoadTagsView));       // 这一段可以点回标签页
        trail.Add(("#" + tag, null, null));
        ShowCrumbs(trail);

        ClearSidebarSelection();

        HashSet<string> paths;
        try { paths = _db?.PathsWithTag(tag) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
        catch (Exception ex) { CrashLog("读标签下的音效失败：" + ex.Message); paths = new(StringComparer.OrdinalIgnoreCase); }

        var rows = paths.Count > 0 && _db is not null
            ? _db.FilesByPaths(paths)
            : new List<FileRow>();
        SetAssets(rows);
        ContentStat.Text = $"{rows.Count} {Lang.T("个音效")}";

        if (rows.Count == 0)
            ShowEmptyView("这个标签下还没有音效", "回「标签」页点「删除」可以清掉这个标签。", "\uE8B7");
        else HideEmptyViews();
    }



    private string? _pendingTagDelete;
    private string? _currentTag;

    // ── 窗口 ────────────────────────────────────────────────
    private Point _titleDragStart;
    private bool _titleDragArmed;

    private bool IsTitleBarInteractiveSource(object? source)
    {
        var cur = source as DependencyObject;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, TitleSearchCluster)
                || cur is System.Windows.Controls.Primitives.ButtonBase
                || cur is System.Windows.Controls.Primitives.TextBoxBase)
                return true;
            cur = cur is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (IsTitleBarInteractiveSource(e.OriginalSource)) return;
        if (e.ClickCount == 2) { ToggleMax(); return; }
        if (e.LeftButton != MouseButtonState.Pressed) return;

        if (WindowState == WindowState.Maximized)
        {
            // 最大化时**先不还原**：单击什么都不该发生，只有真的拖动起来才还原。
            _titleDragStart = e.GetPosition(this);
            _titleDragArmed = true;
            Mouse.Capture(sender as IInputElement);
            return;
        }

        try { DragMove(); } catch { }
    }

    private void TitleBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_titleDragArmed) return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _titleDragArmed = false;
            Mouse.Capture(null);
            return;
        }

        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _titleDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(p.Y - _titleDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;                                        // 还没到拖动阈值：当作单击

        _titleDragArmed = false;
        Mouse.Capture(null);

        // 到了阈值才开始还原：让光标仍落在窗口的同一相对位置
        var screenPoint = PointToScreen(p);
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        double ratioX = p.X / Math.Max(1, ActualWidth);
        double offsetY = p.Y;

        var restore = RestoreBounds;
        WindowState = WindowState.Normal;

        Left = screenPoint.X / dpi.DpiScaleX - restore.Width * ratioX;
        Top = screenPoint.Y / dpi.DpiScaleY - Math.Max(8, offsetY);

        try { DragMove(); } catch { }
    }

    private void TitleBar_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_titleDragArmed) return;
        _titleDragArmed = false;
        Mouse.Capture(null);
    }

    private void TitleBar_LostCapture(object sender, MouseEventArgs e) => _titleDragArmed = false;

    private void SyncMaxButton()
    {
        if (MaxBtn is null) return;
        bool max = WindowState == WindowState.Maximized;
        MaxBtn.Content = max ? "\uE923" : "\uE922";
        MaxBtn.ToolTip = Services.Lang.T(max ? "还原" : "最大化");
        System.Windows.Automation.AutomationProperties.SetName(MaxBtn, Services.Lang.T(max ? "还原窗口" : "最大化窗口"));
    }

    // ── 无边框窗口最大化：要限制在"工作区"内，否则会被任务栏挡住（v0.9.1 修复）──
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
    }

    private const int WM_GETMINMAXINFO = 0x0024;
    private const int MONITOR_DEFAULTTOPRIMARY = 0x00000001;
    private const int MONITOR_DEFAULTTONEAREST = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref RECT lprc, int flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, int flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Services.FileAssociation.WM_COPYDATA)
        {
            try
            {
                var cds = System.Runtime.InteropServices.Marshal.PtrToStructure<Services.FileAssociation.COPYDATASTRUCT>(lParam);
                var bytes = new byte[cds.cbData];
                System.Runtime.InteropServices.Marshal.Copy(cds.lpData, bytes, 0, cds.cbData);
                var path = System.Text.Encoding.UTF8.GetString(bytes);
                Dispatcher.BeginInvoke(new Action(() => _ = AddExternalFileAsync(path)));
            }
            catch { }
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WM_GETMINMAXINFO)
        {
            ClampToWorkArea(hwnd, lParam);
            handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>解析視窗應對應的目標監視器（避免最小化於離屏座標 -32000 還原時誤判到其他螢幕）。</summary>
    private static IntPtr ResolveMonitorForMinMax(IntPtr hwnd)
    {
        bool useNormalRect = IsIconic(hwnd);
        if (!useNormalRect && GetWindowRect(hwnd, out var rect))
        {
            // 還原瞬間 WS_MINIMIZE 可能已先清除，但視窗矩形仍停在 (-32000, -32000)
            if (rect.left <= -30000 || rect.top <= -30000)
                useNormalRect = true;
        }

        if (useNormalRect)
        {
            var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (GetWindowPlacement(hwnd, ref wp))
            {
                var normalRect = wp.rcNormalPosition;
                // rcNormalPosition 為工作區座標，需加上主螢幕工作區偏移以還原為螢幕座標
                var primary = MonitorFromPoint(new POINT { x = 0, y = 0 }, MONITOR_DEFAULTTOPRIMARY);
                if (primary != IntPtr.Zero)
                {
                    var primaryInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                    if (GetMonitorInfo(primary, ref primaryInfo))
                    {
                        int offsetX = primaryInfo.rcWork.left - primaryInfo.rcMonitor.left;
                        int offsetY = primaryInfo.rcWork.top - primaryInfo.rcMonitor.top;
                        normalRect.left += offsetX;
                        normalRect.right += offsetX;
                        normalRect.top += offsetY;
                        normalRect.bottom += offsetY;
                    }
                }

                var target = MonitorFromRect(ref normalRect, MONITOR_DEFAULTTONEAREST);
                if (target != IntPtr.Zero) return target;
            }
        }

        return MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
    }

    /// <summary>把最大化的位置和尺寸压到监视器工作区（n 屏幕不含任务栏）。</summary>
    private static void ClampToWorkArea(IntPtr hwnd, IntPtr lParam)
    {
        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);

        var monitor = ResolveMonitorForMinMax(hwnd);
        if (monitor != IntPtr.Zero)
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var work = info.rcWork;
                var full = info.rcMonitor;

                mmi.ptMaxPosition.x = work.left - full.left;
                mmi.ptMaxPosition.y = work.top - full.top;
                mmi.ptMaxSize.x = work.right - work.left;
                mmi.ptMaxSize.y = work.bottom - work.top;
            }
        }

        Marshal.StructureToPtr(mmi, lParam, true);
    }
    private void ToggleMax() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void MinBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaxBtn_Click(object sender, RoutedEventArgs e) => ToggleMax();
    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    // ── 主题过渡（v0.11）───────────────────
    // 保留給 MainWindow.Audio.cs 的 Wave_MouseMove 拖曳定位節流計時
    private readonly System.Diagnostics.Stopwatch _glowClock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>切换深浅色时让内容淡入一下，别硬切。</summary>
    private void PlayThemeTransition()
    {
        ContentRoot.BeginAnimation(OpacityProperty,
            new System.Windows.Media.Animation.DoubleAnimation(0.55, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase
                {
                    EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
                }
            });
    }
    // ── Toast：轻提示（v0.10）─────────────────────────────
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.6) };
    private bool _toastHooked;

    /// <summary>底部中间弹一句轻提示，1.8 秒后淡出，不挡鼠标。</summary>
    /// <summary>SV_THEME_TEST=1：自动打开外观对话框，把结果（或异常）写日志。</summary>
    private async Task ThemeDialogTestIfRequestedAsync()
    {
        if (Environment.GetEnvironmentVariable("SV_THEME_TEST") != "1") return;

        var log = Path.Combine(Path.GetTempPath(), "sv-theme.txt");
        try
        {
            await Task.Delay(600);
            File.AppendAllText(log, "opening dialog\n");
            var picked = ThemeDialog.Pick(this, AccentTheme.Base, _store.Glass, _store.Radius, _store.Mica);
            File.AppendAllText(log, "dialog returned: " + (picked is null ? "<null>" : AccentTheme.ToHex(picked.Result)) + "\n");
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(log, "EX: " + ex + "\n"); } catch { }
        }
    }
    /// <summary>开关 Win11 云母底板；失败就退回自己画的背景并提示一句。</summary>
    private void ApplyMica(bool on, bool notify = false)
    {
        if (!on)
        {
            WindowBackdrop.Disable(this);
            return;
        }

        if (!WindowBackdrop.TryEnable(this, _isDark))
        {
            WindowBackdrop.Disable(this);
            if (notify) ShowToast("这个系统不支持云母底板，已保持原样");
            return;
        }
    }

    // ── 左栏宽度（拖动分隔条）─────────────────────────────
    private void SidebarSplitter_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SidebarColumn.Width = new GridLength(244);      // 双击回到默认宽度
        _store.SidebarWidth = 244;
        _store.Save();
    }

    private void SidebarSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (!_sidebarLayoutReady || _sidebarCollapsed) return;
        double w = Math.Round(SidebarColumn.ActualWidth);
        if (w < 150 || w > 800) return;
        if (Math.Abs(_store.SidebarWidth - w) < 2) return;

        _store.SidebarWidth = w;
        _store.Save();
    }

    /// <summary>拖动结束后把宽度记下来（启动布局未就绪或动画中不回写，避免覆盖已存宽度）。</summary>
    private void SidebarPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        if (!_sidebarLayoutReady || _sidebarAnimating || _sidebarCollapsed) return;

        double w = Math.Round(e.NewSize.Width);
        if (w < 150 || w > 800) return;
        if (Math.Abs(_store.SidebarWidth - w) < 2) return;

        _store.SidebarWidth = w;
        _store.Save();
    }
    // ── 批量重命名（#12）─────────────────────────────────
    /// <summary>按清单真的改文件名，并同步索引与用户数据。返回成功数与错误。</summary>

    /// <summary>卡片名稱在建卡片時就算好，清洗規則改了要重建共用清單與目前畫面。</summary>
    private void ReloadAfterCleanupRulesChanged()
    {
        BumpDataVersion();
        _perDirCache.Clear();
        InvalidateViewSig();
        if (!IsSearchActive && _viewKind is ViewKind.Collection or ViewKind.Favorites or ViewKind.Groups)
            RefreshGroupsAndFavorites();
        else if (_viewKind != ViewKind.Similar)
            ReloadCurrentView(_viewLibRoot);
    }

    /// <summary>設定檔讀取失敗時告知使用者原檔的下落，避免以為資料憑空消失。</summary>
    private void NotifyStoreLoadFailed()
    {
        if (!_store.LoadFailed) return;
        string body = _store.FailedCopyPath is { } copy
            ? Lang.T("这次先用默认设置启动。原来的设置文件已备份到：") + "\n" + copy + "\n\n"
              + Lang.T("收藏、类别与评分都在里面，请先保留这个文件。")
            : Lang.T("这次先用默认设置启动。原来的设置文件暂时无法备份，备份成功前不会保存任何设置。");
        MessageDialog.Show(this, Lang.T("设置文件读取失败"), body);
    }

    /// <summary>设置面板（#48）：外观入口、置顶、省电、导出模板、数据目录、重建索引。</summary>
private void SettingsBtn_Click(object sender, RoutedEventArgs e) => SettingsBtn_Click(sender, e, page: 0);

private void SettingsBtn_Click(object sender, RoutedEventArgs e, int page = 0)
    {
        var dlg = SettingsDialog.Open(this, _store, _isDark, dark =>
        {
            _isDark = dark;
            ApplyTheme(dark);       // 对话框里点就立刻换，等于实时预览
        }, page, ApplyUiMetrics, _db);
        if (dlg is null) return;

        // 本機同步設定（純本機欄位，不寫入雲端同步檔）
        string prevSyncDir = _store.SyncDir;
        bool prevSyncAuto = _store.SyncAuto;
        _store.SyncDir = dlg.SyncDir2;
        _store.SyncAuto = dlg.SyncAuto2;
        _store.SyncOrganize = dlg.SyncOrganize2;
        _store.SyncTags = dlg.SyncTags2;
        _store.SyncPrefs = dlg.SyncPrefs2;

        // 若使用者剛在設定頁從同步夾拉取了 prefs.json，避免用拉取前舊控件值反向覆蓋
        var pulled = dlg.SyncPulledResult;
        bool prefsPulled = pulled is { PulledPrefs: true };
        bool cleanupRulesChanged = false;

        if (!prefsPulled)
        {
            // 深浅色（对话框里已经实时应用过，这里落盘）
            _store.Theme = dlg.UseDark ? "dark" : "light";
            // 导出模板
            _store.ExportTemplate = dlg.Template;
            cleanupRulesChanged = _store.SetCleanupRules(dlg.CleanupRules);
            _store.AutoTrimSilence = dlg.AutoTrimSilenceEnabled;
            _store.AutoTrimThresholdDb = dlg.AutoTrimThresholdDb2;
            _store.CustomShortcuts = dlg.CustomShortcuts2;
            RebuildShortcutLookup();

            // 外观（设置面板里内嵌改了，这里落到 store 并重画）
            var accent = AccentTheme.Parse(dlg.AccentHex);
            if (accent is not null)
            {
                _store.Accent = AccentTheme.ToHex(accent.Value);
                _store.AccentHistory = dlg.RecentAccents.ToList();
                _store.AccentFavorites = dlg.FavoriteAccents.ToList();
                AccentTheme.Apply(accent.Value);
            }
            _store.Glass = dlg.GlassValue;
            _store.Radius = dlg.RadiusValue;
            _store.PillStyle = dlg.PillStyleValue;
            _store.Mica = dlg.MicaEnabled;

            // 滚动动画（P7）：保存即生效，不用重启
            _store.HoverPreview = dlg.HoverPreviewEnabled;
            // 卡片上的 UCS 標籤與翻譯文字是建卡片時算好的，改了就讓共用清單重建
            if (_store.ShowUcsBadge != dlg.UcsBadgeEnabled || _store.LangCode != dlg.LangCode2) BumpDataVersion();
            _store.ShowUcsBadge = dlg.UcsBadgeEnabled;
            ApplyUcsCardMetrics();
            _store.LangCode = dlg.LangCode2;
            Services.Lang.Set(_store.LangCode);
            RefreshLocalizedDynamicUi();
            _store.ScrollAnim = dlg.SmoothScrollEnabled;
            _store.ScrollAnimMs = dlg.SmoothScrollMs;
            SoundVault.App.Controls.SmoothScroll.Enabled = _store.ScrollAnim;
            SoundVault.App.Controls.SmoothScroll.DurationMs = _store.ScrollAnimMs;
            SurfaceTheme.Apply(_store.Glass, _store.Radius, _store.PillStyle);
            ApplyMica(_store.Mica);
            RefreshUcsBadges();      // v1.0.4.3：UCS 标签开关立刻生效
        }

        // 單機欄位：置頂 / 托盤 / 開機自啟 / DAW 直投設定
        _store.Topmost = dlg.Topmost2;
        Topmost = _store.Topmost;
        SyncPinButton();
        _store.SpotTarget = dlg.SpotTarget2;
        _store.ReaperSpotMode = dlg.ReaperSpotMode2;
        _store.SpotBringReaperToFront = dlg.SpotBringReaperToFront2;
        _store.CubaseImportHotkey = dlg.CubaseImportHotkey2;
        _store.CubaseAutoConfirmImportDialog = dlg.CubaseAutoConfirmImportDialog2;
        _store.CubaseSpotMode = dlg.CubaseSpotMode2;
        _store.CubaseAddTrackHotkey = dlg.CubaseAddTrackHotkey2;
        _store.TrayEnabled = dlg.TrayEnabled2;
        _store.CheckUpdateOnStart = dlg.CheckUpdateOnStart2;
        _store.AutostartEnabled = dlg.AutostartEnabled2;
        Services.Autostart.Set(_store.AutostartEnabled);
        ApplyShellSettings();
        SyncTogglePills();

        if (pulled is { HasAnyPull: true })
        {
            _store.SaveQuietly();
            ApplySyncedStateToUi(pulled);
            ShowToast(Lang.T("已应用同步数据：") + pulled.FormatPulledFiles());
        }
        else
        {
            _store.Save();
            bool syncChanged = !string.Equals(prevSyncDir, _store.SyncDir, StringComparison.OrdinalIgnoreCase)
                               || (!prevSyncAuto && _store.SyncAuto);
            if (_store.SyncAuto && !string.IsNullOrWhiteSpace(_store.SyncDir) && syncChanged)
            {
                _syncConflictNotified = false;
                ScheduleAutoSync(SyncScope.All);
            }
        }

        if (cleanupRulesChanged) ReloadAfterCleanupRulesChanged();

        if (dlg.RebuildRequested) RebuildIndex();
        else if (dlg.DuplicateCheckRequested) OpenDuplicateDialog(null, "全部音效库");
    }

    private void OpenDuplicateDialog(string? scopeDir, string scopeLabel)
    {
        if (_db is null)
        {
            ShowToast("索引库未就绪");
            return;
        }

        var dlg = new DuplicateDialog(
            _db,
            _store,
            scopeDir,
            scopeLabel,
            async () => await EnsureAiReadyAsync() ? _aiClient : null,
            path => _audio.Play(path, loop: false),
            () => _audio.Stop(30),
            (removed, keepOf) =>
            {
                _db.RemovePaths(removed, keepOf);
                var merged = _store.MergePaths(keepOf);
                if (merged.Count > 0) _store.Save();
                var set = new HashSet<string>(removed, StringComparer.OrdinalIgnoreCase);
                _all.RemoveAll(a => set.Contains(a.FilePath));
                var remainView = _view.Where(a => !set.Contains(a.FilePath)).ToList();
                _view.ResetWith(remainView);
                _selection.Prune(_all);
                ApplySelection();
                if (_detailItem is not null && set.Contains(_detailItem.FilePath))
                    ShowDetail(null);
                RebuildItemIndex();
                _perDirCache.Clear();
                BumpDataVersion();
                if (IsSearchActive)
                {
                    EnsureGlobalSearchHits(_activeSearchQuery);
                    UpdateSearchStat();
                }
                else
                {
                    SyncSidebarSearchHits();
                }
                RebuildSidebar();
                RefreshMergedKeepers(keepOf);
                ShowToast($"已清理 {removed.Count} 条重复记录");
            })
        { Owner = this };

        dlg.ShowDialog();
    }

    /// <summary>副本的收藏、評分、標籤併到保留檔後，更新已載入的項目與收藏／群組畫面。</summary>
    private void RefreshMergedKeepers(IReadOnlyDictionary<string, string> keepOf)
    {
        if (_db is null || keepOf.Count == 0) return;

        var keepers = new HashSet<string>(keepOf.Values, StringComparer.OrdinalIgnoreCase);
        var tags = _db.TagsByPath(keepers);
        void Sync(AssetItem a)
        {
            if (!keepers.Contains(a.FilePath)) return;
            if (_store.Assets.TryGetValue(a.FilePath, out var ua)) { a.Rating = ua.Rating; a.IsFavorite = ua.Favorite; }
            if (tags.TryGetValue(a.FilePath, out var list)) a.SetTags(list);
        }
        foreach (var a in _all) Sync(a);
        if (_detailItem is { } d)
        {
            Sync(d);
            if (keepers.Contains(d.FilePath)) ShowDetail(d);
        }
        // 目錄區的資料夾數量與結構也要跟著扣掉已清理的副本
        foreach (var root in _libs.Keys.ToList()) RefreshLibraryCounts(root);
        RefreshGroupsAndFavorites();
    }

    /// <summary>
    /// 索引內容變動後（掃描、清理副本）立即更新群組與收藏的左欄列表，以及正在看的群組／收藏畫面；左欄保留原本的選取。
    /// 搜尋中的內容由搜尋流程自行重載，這裡只更新左欄。
    /// </summary>
    private void RefreshGroupsAndFavorites(bool reloadView = true)
    {
        string? groupKey = (CollectionList.SelectedItem as CollectionItem)?.ExpandKey;
        string? favKey = (FavList.SelectedItem as FavRow)?.ExpandKey;
        bool old = _suppressSidebar;
        _suppressSidebar = true;
        try
        {
            RefreshCollections();
            BuildFavTree();
            if (groupKey is not null) CollectionList.SelectedItem = _collections.FirstOrDefault(c => c.ExpandKey == groupKey);
            if (favKey is not null) FavList.SelectedItem = _favRows.FirstOrDefault(r => r.ExpandKey == favKey);
        }
        finally { _suppressSidebar = old; }

        if (IsSearchActive || !reloadView) return;
        if (_viewKind == ViewKind.Favorites)
        {
            InvalidateViewSig();
            if (_currentFavFolder is not null && _store.FavFolders.Contains(_currentFavFolder))
                LoadFavoritesView(_currentFavFolder.Paths, _currentFavFolder.Name, _currentFavFolder.Folders);
            else
                LoadFavoritesView();
        }
        else if (_viewKind == ViewKind.Collection && _currentCollection is { } col)
        {
            InvalidateViewSig();
            LoadCollectionView(col, _collectionDir);
        }
        else if (_viewKind == ViewKind.Groups)
        {
            InvalidateViewSig();
            ShowGroupsLanding();
        }
    }

    /// <summary>置顶时把设置按钮点亮，免得"为什么它老在最上面"。</summary>
    /// <summary>标题栏图钉：一键切换窗口置顶（和设置面板里的勾选是同一个状态）。</summary>
    private void PinBtn_Click(object sender, RoutedEventArgs e)
    {
        _store.Topmost = !Topmost;
        _store.Save();
        Topmost = _store.Topmost;
        SyncPinButton();
        ShowToast(_store.Topmost ? "窗口置顶：开" : "窗口置顶：关");
    }

    private void SyncPinButton()
    {
        Services.UiRes.Set(PinBtn, System.Windows.Controls.Control.ForegroundProperty, Topmost ? "Accent" : "TextSecondary");
        PinBtn.ToolTip = Services.Lang.T(Topmost
            ? "窗口置顶：开（点一下取消）"
            : "窗口置顶：关（点一下让声渊盖在别的软件上面）");
    }
    // 设置图标不跟置顶状态走（以前错用了 Topmost，导致置顶时亮的是齿轮而不是图钉）
    private void SyncSettingsButton() =>
        Services.UiRes.Set(SettingsBtn, System.Windows.Controls.Control.ForegroundProperty, "TextSecondary");

    /// <summary>重建索引：清掉这个库的索引行，再完整扫一遍。</summary>
    private void RebuildIndex()
    {
        var roots = _store.Libraries.Select(TryFullPath).Where(Directory.Exists).ToList();
        if (roots.Count == 0) return;

        MessageDialog.Show(this, "重建索引",
            $"会清掉 {roots.Count} 个库的索引并重新扫描（评分、标签、收藏都在 store.json，不会丢）。\n\n文件多的时候要等一会儿。",
            "开始重建", () =>
            {
                try
                {
                    foreach (var r in roots) _db?.DropLibrary(Indexer.Normalize(r));
                    _perDirCache.Clear();
                }
                catch (Exception ex) { CrashLog("清索引失败：" + ex.Message); }

                ShowToast("正在重建索引…");
                _ = ScanLibrariesAsync(roots);
            });
    }
    /// <summary>把 store.json 里的主色套上（没设置就用主题默认色）。</summary>
    private void ApplyAccentFromStore()
    {
        var color = AccentTheme.Parse(_store.Accent) ?? AccentTheme.Presets[0].Color;
        AccentTheme.Apply(color);

        // 面板强度（SV_GLASS 可临时压过设置，验收用）
        double glass = _store.Glass > 0 ? _store.Glass : SurfaceTheme.Default;
        if (double.TryParse(Environment.GetEnvironmentVariable("SV_GLASS"), out double forced)) glass = forced;
        double radius = _store.Radius > 0 ? _store.Radius : SurfaceTheme.DefaultRadius;
        if (double.TryParse(Environment.GetEnvironmentVariable("SV_RADIUS"), out double forcedR)) radius = forcedR;
        SurfaceTheme.Apply(glass, radius, _store.PillStyle);
    }

    private void SyncTogglePills()
    {
        DepthPill.Style = (Style)FindResource(_deep ? "BtnPillOn" : "BtnPill");
        DepthText.SetResourceReference(TextBlock.ForegroundProperty, _deep ? "TextPrimary" : "TextSecondary");

        if (LoopPill is not null && LoopIcon is not null)
        {
            bool loopOn = _audio.Mode != LoopMode.Once;
            LoopPill.Style = (Style)FindResource(loopOn ? "BtnPillOn" : "BtnPill");
            LoopIcon.SetResourceReference(TextBlock.ForegroundProperty, loopOn ? "Accent" : "TextSecondary");
            LoopPill.ToolTip = Services.Lang.T($"{LoopLabel(_audio.Mode)}（左键开关循环，右键切换模式）");
        }

        if (AutoPlayBtn is not null && AutoPlayIcon is not null)
        {
            bool autoOn = _store.ClickAutoPlay;
            AutoPlayBtn.Style = (Style)FindResource(autoOn ? "BtnPillOn" : "BtnPill");
            AutoPlayIcon.SetResourceReference(TextBlock.ForegroundProperty, autoOn ? "Accent" : "TextSecondary");
            AutoPlayBtn.ToolTip = Services.Lang.T(autoOn
                ? "选取自动播放：开（点击或键盘浏览时立即试听）"
                : "选取自动播放：关（点击或键盘浏览时仅加载波形，按空格键播放）");
        }

        if (RelevanceSortPill is not null && RelevanceSortText is not null)
        {
            bool relOn = _store.SearchRelevanceSort;
            RelevanceSortPill.Style = (Style)FindResource(relOn ? "BtnPillOn" : "BtnPill");
            RelevanceSortText.SetResourceReference(TextBlock.ForegroundProperty, relOn ? "Accent" : "TextSecondary");
            RelevanceSortPill.ToolTip = Services.Lang.T(relOn
                ? "按符合度排序：开（搜索结果优先按精确命中程度排序，再按所选字段排序）"
                : "按符合度排序：关（搜索结果直接按所选字段排序）");
            UpdateRelevanceSortPillVisibility();
        }

        if (TrimSilencePill is not null && TrimSilenceText is not null)
        {
            bool trimOn = _store.AutoTrimSilence;
            double threshDb = Audio.SilenceTrimmer.NormalizeThresholdDb(_store.AutoTrimThresholdDb);
            TrimSilencePill.Style = (Style)FindResource(trimOn ? "BtnPillOn" : "BtnPill");
            TrimSilenceText.SetResourceReference(TextBlock.ForegroundProperty, trimOn ? "Accent" : "TextSecondary");
            TrimSilencePill.ToolTip = Services.Lang.T(trimOn
                ? $"拖出 / 复制时自动去头尾静音：开（门槛 {threshDb:0} dB；左键开关，右键调整或框选当前音档）"
                : $"拖出 / 复制时自动去头尾静音：关（门槛 {threshDb:0} dB；左键开关，右键调整或框选当前音档）");
        }

        UpdateTransientPillUi();
        UpdateSpotDawPillUi();
    }

    private void UpdateRelevanceSortPillVisibility()
    {
        if (RelevanceSortPill is null) return;
        bool show = IsSearchActive && _search.Query.HasTextTerms && _viewKind != ViewKind.Similar;
        RelevanceSortPill.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TransientPill_Click(object sender, RoutedEventArgs e)
    {
        _store.ShowTransients = !_store.ShowTransients;
        _store.SaveDebounced();
        DetailWave.ShowTransients = _store.ShowTransients;
        if (_detailItem is not null)
            RefreshDetailTransients(_detailItem, DetailWave.Values);
        else
            UpdateTransientPillUi();
        ShowToast(_store.ShowTransients ? "波形瞬态切点：开" : "波形瞬态切点：关");
        e.Handled = true;
    }

    private void TransientPill_RightClick(object sender, MouseButtonEventArgs e)
    {
        var menu = new ContextMenu();
        var selSeg = new MenuItem { Header = "框选当前瞬态段", IsEnabled = _detailItem is not null };
        selSeg.Click += (_, _) =>
        {
            double pos = _detailPosMs >= 0 ? _detailPosMs : (ReferenceEquals(_nowPlaying, _detailItem) && _audio.IsPlaying ? _audio.PositionMs : 0);
            OnDetailWaveDoubleClick(pos);
        };
        var prevItem = new MenuItem { Header = "上一个瞬态（[）", IsEnabled = _detailItem is not null };
        prevItem.Click += (_, _) => StepTransient(-1, selectSegment: false);
        var nextItem = new MenuItem { Header = "下一个瞬态（]）", IsEnabled = _detailItem is not null };
        nextItem.Click += (_, _) => StepTransient(+1, selectSegment: false);

        menu.Items.Add(selSeg);
        menu.Items.Add(prevItem);
        menu.Items.Add(nextItem);
        menu.Items.Add(new Separator());

        var curSens = CurrentTransientSensitivity();
        foreach (var (sens, label) in new[]
        {
            (Audio.TransientSensitivity.Low, "灵敏度：低（仅主要重击）"),
            (Audio.TransientSensitivity.Medium, "灵敏度：中（默认）"),
            (Audio.TransientSensitivity.High, "灵敏度：高（含轻击细音）")
        })
        {
            var mi = new MenuItem
            {
                Header = label,
                IsCheckable = true,
                IsChecked = curSens == sens
            };
            var targetSens = sens;
            mi.Click += (_, _) =>
            {
                _store.TransientSensitivity = (int)targetSens;
                _store.SaveDebounced();
                if (_detailItem is not null)
                    RefreshDetailTransients(_detailItem, DetailWave.Values);
                else
                    UpdateTransientPillUi();
                ShowToast($"瞬态灵敏度已设为：{(targetSens == Audio.TransientSensitivity.Low ? "低" : targetSens == Audio.TransientSensitivity.High ? "高" : "中")}");
            };
            menu.Items.Add(mi);
        }

        OpenMenu(menu, TransientPill, System.Windows.Controls.Primitives.PlacementMode.Top);
        e.Handled = true;
    }

    private void TrimSilencePill_Click(object sender, RoutedEventArgs e)
    {
        _store.AutoTrimSilence = !_store.AutoTrimSilence;
        _store.SaveDebounced();
        SyncTogglePills();
        double threshDb = Audio.SilenceTrimmer.NormalizeThresholdDb(_store.AutoTrimThresholdDb);
        ShowToast(_store.AutoTrimSilence
            ? $"拖出 / 复制自动去头尾静音：开（{threshDb:0} dB）"
            : "拖出 / 复制自动去头尾静音：关");
        e.Handled = true;
    }

    private void TrimSilencePill_RightClick(object sender, MouseButtonEventArgs e)
    {
        var menu = new ContextMenu();
        var applyItem = new MenuItem
        {
            Header = "依去静音自动框选 I/O",
            IsEnabled = _detailItem is not null
        };
        applyItem.Click += (_, _) => ApplyTrimBoundsToSelection();
        menu.Items.Add(applyItem);
        menu.Items.Add(new Separator());

        double curDb = Audio.SilenceTrimmer.NormalizeThresholdDb(_store.AutoTrimThresholdDb);
        foreach (var (db, label) in new[]
        {
            (-60.0, "-60 dBFS（保留微弱尾音）"),
            (-50.0, "-50 dBFS（默认推荐）"),
            (-40.0, "-40 dBFS（利落裁切）")
        })
        {
            var mi = new MenuItem
            {
                Header = label,
                IsCheckable = true,
                IsChecked = Math.Abs(curDb - db) < 0.5
            };
            double targetDb = db;
            mi.Click += (_, _) =>
            {
                _store.AutoTrimThresholdDb = targetDb;
                _store.SaveDebounced();
                SyncTogglePills();
                ShowToast($"去静音门槛已设为 {targetDb:0} dBFS");
            };
            menu.Items.Add(mi);
        }

        OpenMenu(menu, TrimSilencePill, System.Windows.Controls.Primitives.PlacementMode.Top);
        e.Handled = true;
    }

    private static string ShortDevice(string name) => name.Length > 16 ? name[..16] + "…" : name;

    private void ApplyTheme(bool dark)
    {
        var dict = new ResourceDictionary
        {
            Source = new Uri(dark ? "Themes/Dark.xaml" : "Themes/Light.xaml", UriKind.Relative)
        };
        var md = Application.Current.Resources.MergedDictionaries;

        // 合并顺序是 Metrics → 皮肤 → Components → Presets，皮肤是**第 2 个**（下标 1）。
        // 以前写 md[0]，等于把 Metrics 换成皮肤字典，真正的 Dark.xaml 还留在后面 →
        // 浅色模式只换了尺寸层，颜色仍是深色（白卡片上白字就是这么来的）。
        int skin = -1;
        for (int i = 0; i < md.Count; i++)
        {
            var src = md[i].Source?.OriginalString ?? "";

            if (src.EndsWith("Dark.xaml", StringComparison.OrdinalIgnoreCase) ||
                src.EndsWith("Light.xaml", StringComparison.OrdinalIgnoreCase))
            {
                skin = i;
                break;
            }
        }

        if (skin >= 0) md[skin] = dict;
        else md.Insert(Math.Min(1, md.Count), dict);
        SurfaceTheme.SetBaseline(dict);      // 先记住这套主题的面板色，玻璃强度按它缩放

        // 系统画的 NC 边框/标题区也要跟着深浅走，否则浅色主题顶部会留一条深色
        WindowBackdrop.SetImmersiveDark(this, dark);

        // 云母底板由 DWM 画，深/浅是**一次性下发**的标志：换主题必须重新下发，
        // 否则浅色主题下标题栏那块透明区域还会透出"深色云母"（一块深蓝）。
        if (_store.Mica) ApplyMica(true);

        Services.AccentTheme.IsDarkSkin = dark;   // 必须在重套主色之前：浅色下主色要压深一档
        ApplyAccentFromStore();      // 换字典会丢掉覆盖，重套一次
        // 自绘控件（旋钮/频谱/电平/曲线）要重画一次，否则会留着上一套皮肤的像素
        ThemeRepaint.All();

        // 代码里搭出来的界面（效果卡 / 左栏树）大量用了 FindResource 赋本地值，换肤不会跟着变 ——
        // 直接整块重建一遍，等于"切主题就等价于重新打开这个面板"。
        try { RebuildFxPanes(); } catch { }
        try { RebuildSidebar(); } catch { }
        try { RebuildTagSwatches(); } catch { }      // 标签色块（代码建的）
        try { RefreshNavButtons(); } catch { }       // 左栏页签
        try { RefreshTabRows(); } catch { }          // 中间页签条

        PlayThemeTransition();               // 180ms 淡入，别硬切
        Dispatcher.BeginInvoke(new Action(() => { SyncTogglePills(); SyncSettingsButton(); }));
    }
}




























