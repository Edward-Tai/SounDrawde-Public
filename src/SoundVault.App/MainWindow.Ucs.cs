using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SoundVault.App.Services;
using SoundVault.App.Models;

namespace SoundVault.App;

/// <summary>左栏 UCS 树的一行：一级分类，或展开后的二级。</summary>
public sealed class UcsNode
{
    public string Cat { get; init; } = "";
    public string Sub { get; init; } = "";
    public bool IsCat { get; init; }
    public string Title { get; init; } = "";
    public int Count { get; init; }
    public bool HasChildren { get; init; }
    public bool IsExpanded { get; init; }

    public string CountText => Count.ToString("N0");
    public string ChevronGlyph => !IsCat ? "" : (HasChildren ? (IsExpanded ? "\uE70D" : "\uE76C") : "");
    /// <summary>和目录 / 收藏 / 群组同一套缩进：一级 0,0,6,0；二级 26,0,6,0。</summary>
    public Thickness IndentMargin => IsCat ? new Thickness(0, 0, 6, 0) : new Thickness(26, 0, 6, 0);
}

/// <summary>
/// 左栏「UCS」页：按 Universal Category System 分类浏览（v1.0.4.3）。
/// 只读识别文件名，不改任何文件；认不出的进 UNCATEGORIZED。
/// </summary>
public partial class MainWindow
{
    private readonly Controls.RangeObservableCollection<UcsNode> _ucsNodes = new();
    private readonly HashSet<string> _ucsExpanded = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Cat, string Sub)> _ucsMap = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, int> _ucsCatCountCache = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, Dictionary<string, int>> _ucsSubCountCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _ucsCountCacheReady;

    private string _ucsCat = "";
    private bool _ucsNavSuppress;      // 程序性重建树时，别把 ListBox 的选择变化当成"用户点了别的分类"
    private string _ucsSub = "";
    private bool _ucsSubSet;          // false = 只看一级（不筛二级）；true = 筛具体二级（空串 = 未指定）

    private void BuildUcsTree(bool forceReload = true)
    {
        if (UcsList is null) return;

        // 重建树会清空列表，ListBox 会短暂变成"没有选中"；那不是用户点了别的分类，别跟着跳视图
        _ucsNavSuppress = true;
        try { BuildUcsTreeCore(forceReload); }
        finally { _ucsNavSuppress = false; }
    }

    // ── UCS 后台补齐（B 批性能优化）：把"文件名 → 一级/二级"提前算好写进索引库 ──
    private volatile bool _ucsBackfillRunning;

    private void StartUcsBackfill()
    {
        if (_ucsBackfillRunning || _db is null) return;

        _ucsBackfillRunning = true;

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int done = 0;

            try
            {
                while (true)
                {
                    List<(string Path, string Name)> batch;

                    try { batch = _db.UcsMissing(2000); }
                    catch { break; }

                    if (batch.Count == 0) break;

                    var map = new Dictionary<string, (string Cat, string Sub)>(StringComparer.OrdinalIgnoreCase);

                    foreach (var (path, name) in batch)
                    {
                        var (cat, sub) = _meta.TryGetValue(path, out var m) && m.Cat.Length > 0
                            ? (m.Cat, m.Sub)
                            : Ucs.Classify(name);

                        map[path] = (cat, sub ?? "");
                    }

                    _db.SetUcsBatch(map);
                    done += map.Count;

                    await System.Threading.Tasks.Task.Delay(10);
                }

                if (done > 0)
                {
                    Services.Log.Info("性能", $"UCS 后台补齐 {done} 条，用 {sw.ElapsedMilliseconds} ms");

                    // 补齐后条数变了：UCS 页开着就重建一次树（在 UI 线程）；正在看某個分類時，清單也要補上新檔案
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_viewKind == ViewKind.Ucs) ReloadCurrentView(_viewLibRoot);
                        else if (string.Equals(_sidePane, "ucs", StringComparison.OrdinalIgnoreCase)) BuildUcsTree();
                    }), System.Windows.Threading.DispatcherPriority.Background);
                }
            }
            catch (Exception ex) { Services.Log.Warn("UCS", "后台补齐失败", ex); }
            finally { _ucsBackfillRunning = false; }
        });
    }
    /// <summary>自测（SV_UCS_TIMING=1）：量 UCS 计数查询与树构建的真实耗时。</summary>
    internal void RunUcsTimingProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_UCS_TIMING") != "1") return;

        // 等索引库就绪（启动 3 秒后再量）
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            RunUcsTimingProbeCore();
        };
        timer.Start();
    }

    private void RunUcsTimingProbeCore()
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var counts = _db?.UcsCounts() ?? new List<(string, string, int)>();
            long q = sw.ElapsedMilliseconds;

            sw.Restart();
            BuildUcsTree();
            long tree = sw.ElapsedMilliseconds;

            var line = $"UcsCounts={q} ms（{counts.Count} 组） · BuildUcsTree={tree} ms · 节点={_ucsNodes.Count} · 未写UCS={_db?.UcsNullCount() ?? -1} 行";
            Services.Log.Info("性能", "UCS 计时：" + line);
            try { System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sv-ucs-timing.txt"), line); } catch { }
        }
        catch (Exception ex) { Services.Log.Warn("性能", "UCS 计时失败", ex); }
    }
    private void BuildUcsTreeCore(bool forceReload = true)
    {
        if (UcsList is null) return;

        var sw = System.Diagnostics.Stopwatch.StartNew();

        Dictionary<string, int> catCount;
        Dictionary<string, Dictionary<string, int>> subCount;

        if (!forceReload && _ucsCountCacheReady)
        {
            catCount = _ucsCatCountCache;
            subCount = _ucsSubCountCache;
        }
        else
        {
            _ucsMap.Clear();

            catCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            subCount = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);

            // B 批性能优化：条数直接从索引库 GROUP BY 拿，不再"读全表 + 逐行分类"
            List<(string Cat, string Sub, int Count)> counts = new();

            try { counts = _db?.UcsCounts() ?? new List<(string, string, int)>(); }
            catch (Exception ex) { CrashLog("读 UCS 计数失败：" + ex); }

            if (counts.Count > 0)
            {
                int unfilled = 0;
                foreach (var (cat0, sub0, n) in counts)
                {
                    if (string.IsNullOrEmpty(cat0))
                    {
                        unfilled += n;
                        continue;
                    }

                    catCount[cat0] = catCount.TryGetValue(cat0, out var c) ? c + n : n;

                    if (!subCount.TryGetValue(cat0, out var subs))
                        subCount[cat0] = subs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                    subs[sub0] = subs.TryGetValue(sub0, out var sc) ? sc + n : n;
                }

                // 尚有未補寫 ucs_cat 的檔案時：立刻背景補寫並先用檔名規則即時補計，避免畫面暫時顯示全 0
                if (unfilled > 0)
                {
                    StartUcsBackfill();
                    var missing = _db?.UcsMissing(int.MaxValue) ?? new List<(string Path, string Name)>();
                    foreach (var (path, name) in missing)
                    {
                        var (cat, sub) = ResolveUcs(path, name);
                        _ucsMap[path] = (cat, sub);

                        catCount[cat] = catCount.TryGetValue(cat, out var c) ? c + 1 : 1;
                        if (!subCount.TryGetValue(cat, out var subs))
                            subCount[cat] = subs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        subs[sub] = subs.TryGetValue(sub, out var sc) ? sc + 1 : 1;
                    }
                }
            }
            else
            {
                // 老库还没补 UCS 列 / 首次启动 → 退回逐行计算（后台会补齐并写库）
                var rows = new List<FileRow>();
                try { rows = _db?.FilesAllLight() ?? new List<FileRow>(); } catch (Exception ex) { CrashLog("读 UCS 索引失败：" + ex); }

                foreach (var r in rows)
                {
                    var (cat, sub) = ResolveUcs(r.Path, r.Name);
                    _ucsMap[r.Path] = (cat, sub);

                    catCount[cat] = catCount.TryGetValue(cat, out var c) ? c + 1 : 1;
                    if (!subCount.TryGetValue(cat, out var subs))
                        subCount[cat] = subs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    subs[sub] = subs.TryGetValue(sub, out var sc) ? sc + 1 : 1;
                }
            }

            _ucsCatCountCache = catCount;
            _ucsSubCountCache = subCount;
            _ucsCountCacheReady = true;
            Services.Log.Info("性能", $"ucs-tree：{counts.Count} 组计数，用 {sw.ElapsedMilliseconds} ms");
        }

        var nodes = new List<UcsNode>(Ucs.Categories.Count + 64);

        foreach (var catDef in Ucs.Categories)
        {
            string id = catDef.Id;
            string cn = Lang.T(catDef.Cn);
            int total = catCount.TryGetValue(id, out var n) ? n : 0;

            var observed = subCount.TryGetValue(id, out var s)
                ? s
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            var official = Ucs.SubsOf(id);
            bool expanded = _ucsExpanded.Contains(id);
            bool hasKids = official.Count > 0 || observed.Count > 0;

            nodes.Add(new UcsNode
            {
                Cat = id,
                IsCat = true,
                Title = id == Ucs.Uncategorized ? $"{id} {cn}" : $"{id}  {cn}",
                Count = total,
                HasChildren = hasKids,
                IsExpanded = expanded
            });

            if (!expanded) continue;

            // 僅對已展開的大類組裝並排序二級清單，避免 82 個摺疊項目重複排序
            var names = official.Select(x => x.Name)
                           .Concat(observed.Keys.Where(k => k.Length > 0))
                           .Distinct(StringComparer.OrdinalIgnoreCase)
                           .OrderBy(x => string.Equals(x, "MISC", StringComparison.OrdinalIgnoreCase) ? "~MISC" : x,
                                    StringComparer.OrdinalIgnoreCase)
                           .ToList();
            bool hasEmpty = observed.ContainsKey("");

            foreach (var name in names)
                nodes.Add(new UcsNode
                {
                    Cat = id,
                    Sub = name,
                    IsCat = false,
                    Title = official.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) is { } hit
                        ? $"{hit.Name}  {Lang.T(hit.Cn)}"
                        : name,
                    Count = observed.TryGetValue(name, out var c) ? c : 0
                });

            if (hasEmpty)
                nodes.Add(new UcsNode
                {
                    Cat = id,
                    Sub = "",
                    IsCat = false,
                    Title = Lang.T("（未指定）"),
                    Count = observed[""]
                });
        }

        _ucsNodes.ResetWith(nodes);
        SyncUcsSelection();
    }

    /// <summary>把列表选中项对到当前 _ucsCat / _ucsSub（重建树之后调用）。</summary>
    private void SyncUcsSelection()
    {
        if (UcsList is null) return;

        try
        {
            if (UcsList.ItemsSource != _ucsNodes) UcsList.ItemsSource = _ucsNodes;

            var hit = _ucsNodes.FirstOrDefault(n =>
                n.IsCat && !_ucsSubSet &&
                string.Equals(n.Cat, _ucsCat, StringComparison.OrdinalIgnoreCase))
                ?? _ucsNodes.FirstOrDefault(n =>
                !n.IsCat &&
                string.Equals(n.Cat, _ucsCat, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(n.Sub, _ucsSub, StringComparison.OrdinalIgnoreCase));

            if (hit is null) return;

            if (!ReferenceEquals(UcsList.SelectedItem, hit))
            {
                _suppressSidebar = true;
                try { UcsList.SelectedItem = hit; }
                finally { _suppressSidebar = false; }
            }
        }
        catch { }
    }

    // ── 点击 ────────────────────────────────────────────────
    private void UcsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        Log.Info("UCS", $"行选中事件 → suppressSidebar={_suppressSidebar} navSuppress={_ucsNavSuppress} selected={UcsList?.SelectedItem}");

        if (_suppressSidebar || _ucsNavSuppress) return;

        if (UcsList?.SelectedItem is not UcsNode node)
        {
            LoadUcsView("", null);
            return;
        }

        if (_sidebarKeyNav)
        {
            FocusKeyboard(true);
            ScheduleSidebarNav(() =>
            {
                if (!string.Equals(_sidePane, "ucs", StringComparison.OrdinalIgnoreCase)) return;
                if (!ReferenceEquals(UcsList?.SelectedItem, node)) return;
                LoadUcsView(node.Cat, node.IsCat ? null : node.Sub);
            });
            return;
        }

        CancelPendingSidebarNav();

        // 点一级分类顺手展开，省一次点击（鍵盤上下移動不強制展開）
        if (node.IsCat && node.HasChildren && !_ucsExpanded.Contains(node.Cat))
        {
            _ucsCat = node.Cat;
            _ucsSub = "";
            _ucsSubSet = false;
            _ucsExpanded.Add(node.Cat);
            BuildUcsTree(forceReload: false);
        }

        Log.Info("UCS", $"点击节点 cat=[{node.Cat}] isCat={node.IsCat} sub=[{node.Sub}]");
        LoadUcsView(node.Cat, node.IsCat ? null : node.Sub);
        FocusKeyboard(true);
    }

    private void UcsChevron_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // 先判断，再声明"已处理"：二级行（IsCat=false）点左侧三角区不该吞掉事件，
        // 否则 ListBox 收不到点击，看起来就像"点了没反应"。
        if ((sender as FrameworkElement)?.DataContext is not UcsNode node || !node.IsCat || !node.HasChildren) return;

        e.Handled = true;

        if (!_ucsExpanded.Add(node.Cat)) _ucsExpanded.Remove(node.Cat);
        BuildUcsTree(forceReload: false);
    }

    // ── 中间内容 ────────────────────────────────────────────
    /// <summary>
    /// UCS 页的落地页：**不铺全部素材**（6650 条 ≈ 600ms），只给引导。
    /// 用户点左边任一分类后才真正载入那一类。
    /// </summary>
    private void ShowUcsLanding()
    {
        ClearSearch();

        _viewKind = ViewKind.Ucs;
        _favoritesOnly = false;
        _currentFolder = null;
        _currentCollection = null;
        _globalScope = true;
        _viewLibRoot = "*";
        _ucsCat = "";
        _ucsSub = "";
        _ucsSubSet = false;

        ShowCrumbs(new List<(string Label, FolderItem? Target, Action? Act)> { ("UCS", null, null) });
        ContentTitle.Text = Lang.T("UCS 分类");
        ApplyContentLayout(false, true);

        _all.Clear();
        _selection.Clear();
        _selected.Clear();
        _anchor = null;
        _view.ResetWith(Array.Empty<AssetItem>());

        _viewSig = "ucs-landing";

        ShowEmptyView("选左边的分类",
            "UCS 按行业标准分 82 大类 / 753 小类。展开一个门类，点其中一条即可看到该类素材。",
            "\uE8B7");

        ContentStat.Text = Lang.T("UCS 分类");
        TrackLocation();
    }

    private void LoadUcsView(string cat, string? sub = null)
    {
        // 没有指定分类 = 落地页（不铺 6650 条）
        if (string.IsNullOrEmpty(cat) && string.IsNullOrEmpty(sub))
        {
            ShowUcsLanding();
            return;
        }

        bool searching = IsSearchActive;
        string activeQ = searching ? _activeSearchQuery : "";
        if (!BeginView("ucs|" + (cat ?? "") + "|" + (sub is null ? "*" : sub) + "|q:" + activeQ)) return;
        EnsureActiveTabForContent(string.IsNullOrEmpty(sub) ? cat : sub);

        _viewKind = ViewKind.Ucs;
        _favoritesOnly = false;
        _currentFolder = null;
        _currentCollection = null;
        _collectionDir = null;
        _globalScope = true;
        _viewLibRoot = "*";

        _ucsCat = cat ?? "";
        _ucsSub = sub ?? "";
        _ucsSubSet = sub is not null;

        var trail = new List<(string Label, FolderItem? Target, Action? Act)>();
        if (searching)
            trail.Add((Lang.T("搜索") + $" “{activeQ}”", null, () => EnterGlobalSearch(activeQ, recordNav: true)));
        trail.Add(("UCS", null, () => LoadUcsView("", null)));
        if (_ucsCat.Length > 0)
        {
            string cn = Lang.T(Ucs.ChineseName(_ucsCat));
            trail.Add((Ucs.Uncategorized.Equals(_ucsCat, StringComparison.OrdinalIgnoreCase) ? _ucsCat : $"{_ucsCat} {cn}", null,
                       () => LoadUcsView(_ucsCat, null)));
        }
        if (_ucsSubSet) trail.Add((_ucsSub.Length > 0 ? _ucsSub : Lang.T("（未指定）"), null, null));
        ShowCrumbs(trail);

        string baseTitle = _ucsSubSet
            ? (_ucsSub.Length > 0 ? _ucsSub : Lang.T("（未指定）"))
            : _ucsCat.Length > 0
                ? (Ucs.Uncategorized.Equals(_ucsCat, StringComparison.OrdinalIgnoreCase)
                    ? _ucsCat
                    : $"{_ucsCat} · {Lang.T(Ucs.ChineseName(_ucsCat))}")
                : Lang.T("UCS 分类");
        ContentTitle.Text = searching ? $"{baseTitle} · {activeQ}" : baseTitle;

        ApplyContentLayout(false, true);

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
                bool matchCat = _ucsCat.Length == 0 || string.Equals(a.UcsCat, _ucsCat, StringComparison.OrdinalIgnoreCase);
                bool matchSub = !_ucsSubSet || string.Equals(a.UcsSub, _ucsSub, StringComparison.OrdinalIgnoreCase);
                if (matchCat && matchSub) _all.Add(a);
            }
            _lastFilterText = "";
            _lastFilterResult = null;
            ApplyFilter();
            RebuildItemIndex();
            if (_selected.Count == 0) ShowDetail(null);
            AssetScrollViewer?.ScrollToTop();

            ContentStat.Text = $"{Lang.T("在")}「{baseTitle}」{Lang.T("中找到")} {_view.Count} {Lang.T("个结果")} · “{activeQ}”";
            if (_view.Count == 0)
                ShowScopedSearchEmpty(baseTitle, activeQ);
            else
                HideEmptyViews();
            TrackLocation();
            SyncActiveTabFromView();
            return;
        }

        List<FileRow> rows;

        try
        {
            // 和树上的计数同源（索引库的 ucs_cat / ucs_sub），不再逐行重新分类
            // 和树上的计数同源（索引库的 ucs_cat / ucs_sub），不再逐行重新分类
            rows = _ucsCat.Length > 0
                ? (_db?.FilesByUcs(_ucsCat, _ucsSubSet ? _ucsSub : null) ?? new List<FileRow>())
                : (_db?.FilesAllLight() ?? new List<FileRow>());

            // 兜底：僅當索引裡尚有未補齊 ucs_cat 的列（老庫或剛掃描）時，才退回按檔名現場掃描；
            // 若全庫皆已寫妥 UCS，0 筆即代表該分類真的無音效，不再全表掃描 43 萬筆資料。
            if (_ucsCat.Length > 0 && rows.Count == 0 && (_db?.UcsNullCount() ?? 0) > 0)
            {
                var all = _db?.FilesAllLight() ?? new List<FileRow>();
                var wantCat = _ucsCat;
                var wantSub = _ucsSub;

                rows = all.Where(r =>
                {
                    var (c, s) = ClassifyCached(r);
                    if (!string.Equals(c, wantCat, StringComparison.OrdinalIgnoreCase)) return false;
                    return !_ucsSubSet || string.Equals(s, wantSub, StringComparison.OrdinalIgnoreCase);
                }).ToList();

                Log.Info("UCS", $"库里 0 条，改用文件名识别 → {rows.Count} 行（cat=[{_ucsCat}] sub=[{_ucsSub}]）");
            }
        }
        catch (Exception ex)
        {
            CrashLog("读 UCS 视图失败：" + ex);
            rows = new List<FileRow>();
        }

        SetAssets(rows);

        ContentStat.Text = _ucsCat.Length == 0
            ? $"{rows.Count} {Lang.T("个音效")} · {Lang.T("只按文件名识别，不改文件")}"
            : $"{rows.Count} {Lang.T("个音效")}" + (_ucsSubSet ? "" : $" · {Lang.T("含所有二级")}");

        if (rows.Count == 0)
            ShowEmptyView("这一类里还没有音效",
                          _ucsCat.Length == 0
                              ? "左栏选一个 UCS 分类看看。"
                              : "这个分类下没有命中；文件名里带 CatID 才会被认出来（比如 WHOOSH_xxx.wav）。",
                          "\uE8EC");
        else
            HideEmptyViews();
        TrackLocation();
    }

    private (string Cat, string Sub) ClassifyCached(FileRow r)
    {
        if (_ucsMap.TryGetValue(r.Path, out var hit)) return hit;

        var res = ResolveUcs(r.Path, r.Name);
        _ucsMap[r.Path] = res;
        return res;
    }

    /// <summary>自测（SV_UCS_TEST=1）：把树的条数和几个视图的条数写到 %TEMP%\sv-ucs.txt。</summary>
    internal async void RunUcsProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_UCS_TEST") != "1") return;

        var sb = new System.Text.StringBuilder();

        try
        {
            await System.Threading.Tasks.Task.Delay(1500);

            BuildUcsTree();
            foreach (var n in _ucsNodes.Where(x => x.IsCat && x.Count > 0))
                sb.AppendLine($"{n.Cat}\t{n.Count}");

            foreach (var id in new[] { "SWOOSHES", "FOLEY", "AIR", Ucs.Uncategorized })
            {
                LoadUcsView(id, null);
                await System.Threading.Tasks.Task.Delay(400);
                sb.AppendLine($"[视图 {id}] {_view.Count} 条 · 标题={ContentTitle.Text}");
            }

            LoadUcsView("FOLEY", "DOOR");
            await System.Threading.Tasks.Task.Delay(400);
            sb.AppendLine($"[视图 FOLEY/DOOR] {_view.Count} 条 · 标题={ContentTitle.Text}");

            // 手填覆盖：把认不出的那条指定成 DOORS/GATE，看它是否从 UNCATEGORIZED 挪过去
            var rows2 = _db?.FilesAll() ?? new List<FileRow>();
            var victim = rows2.FirstOrDefault(r => Ucs.Classify(r.Name).Cat == Ucs.Uncategorized);
            if (victim is not null)
            {
                _db?.SetMeta(victim.Path, "DOORS", "GATE", "手填测试");
                ReloadMeta();
                BuildUcsTree();

                int doors = _ucsNodes.Where(n => n.IsCat && n.Cat == "DOORS").Sum(n => n.Count);
                int unc = _ucsNodes.Where(n => n.IsCat && n.Cat == Ucs.Uncategorized).Sum(n => n.Count);
                sb.AppendLine($"[手填后] DOORS={doors}，UNCATEGORIZED={unc}，这条现在是 {ResolveUcs(victim.Path, victim.Name).Cat}/{ResolveUcs(victim.Path, victim.Name).Sub}");

                LoadUcsView("DOORS", "GATE");
                await System.Threading.Tasks.Task.Delay(400);
                sb.AppendLine($"[视图 DOORS/GATE] {_view.Count} 条 · 标题={ContentTitle.Text}");

                // 二级留空 = 「（未指定）」，不是 MISC
                _db?.SetMeta(victim.Path, "DOORS", "", "");
                ReloadMeta();
                _ucsExpanded.Add("DOORS");
                BuildUcsTree();
                var doorsRows = _ucsNodes.Where(n => n.Cat == "DOORS").ToList();
                sb.AppendLine($"[DOORS 展开] 共 {doorsRows.Count} 行；二级清单：" +
                              string.Join("，", doorsRows.Where(n => !n.IsCat).Select(n => $"{n.Title}={n.Count}")));

                LoadUcsView("DOORS", "");
                await System.Threading.Tasks.Task.Delay(400);
                sb.AppendLine($"[视图 DOORS/（未指定）] {_view.Count} 条 · 标题={ContentTitle.Text}");

                _db?.SetMeta(victim.Path, "", "", "");     // 复原，别污染沙盒数据
                ReloadMeta();
            }

            // BWF 写回自测（SV_BWF_TEST=1）：找库里有 bext 的 wav，写一次再看
            if (Environment.GetEnvironmentVariable("SV_BWF_TEST") == "1")
            {
                var wavs = (_db?.FilesAll() ?? new List<FileRow>()).Where(r => r.Path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)).ToList();
                int withBext = 0;
                foreach (var r in wavs)
                {
                    string? before = BwfMeta.ReadDescription(r.Path);
                    if (before is null) continue;
                    withBext++;
                    bool okw = BwfMeta.TryWriteDescription(r.Path, "AIR/BLOW - 自测写入", out var oldv);
                    string? after = BwfMeta.ReadDescription(r.Path);
                    sb.AppendLine($"[BWF] {System.IO.Path.GetFileName(r.Path)} 写入={okw} 原={oldv} 现={after}");
                    BwfMeta.TryWriteDescription(r.Path, before ?? "", out _);   // 复原
                    break;
                }
                if (withBext == 0) sb.AppendLine("[BWF] 库里没有带 bext 的 wav");
            }

            // 单条改分类后的现场自测：应当跳到新分类、并保住选中与详情
            {
                LoadUcsView(Ucs.Uncategorized, null);
                await System.Threading.Tasks.Task.Delay(300);
                var one = _all.FirstOrDefault();
                if (one is not null)
                {
                    FocusAssetByPath(one.FilePath);
                    SaveMetaMany(new[] { one }, "WEAPONS", "", null);
                    await System.Threading.Tasks.Task.Delay(400);
                    sb.AppendLine($"[单条改分类] 视图={_ucsCat} 条数={_view.Count} 选中={_detailItem?.DisplayName ?? "(空)"} 详情={DetailContent.Visibility}");
                    _db?.SetMeta(one.FilePath, "", "", "");
                    ReloadMeta();
                }
            }

            // 二级下拉联动自测：模拟"选中二级"，看是否真的写进库并显示
            {
                LoadUcsView(Ucs.Uncategorized, null);
                await System.Threading.Tasks.Task.Delay(300);
                var one = _all.FirstOrDefault();
                if (one is not null)
                {
                    FocusAssetByPath(one.FilePath);
                    if (DetailUcsCat?.ItemsSource is IEnumerable<CatOption> cops)
                    {
                        var w = cops.FirstOrDefault(o => o.Id == "WEAPONS");
                        if (w is not null) DetailUcsCat.SelectedItem = w;
                    }
                    await System.Threading.Tasks.Task.Delay(400);

                    var items = (DetailUcsSub.ItemsSource as IEnumerable<string>)?.ToList() ?? new List<string>();
                    int idx = items.FindIndex(s => s.StartsWith("SWORD", StringComparison.OrdinalIgnoreCase));
                    sb.AppendLine($"[二级下拉] 选项={items.Count} SWORD下标={idx} 当前框={DetailUcsSub.Text}");

                    if (idx >= 0)
                    {
                        DetailUcsSub.SelectedIndex = idx;
                        await System.Threading.Tasks.Task.Delay(400);
                        _meta.TryGetValue(one.FilePath, out var mm);
                        sb.AppendLine($"[选中二级后] 库里={mm.Sub} 框里={DetailUcsSub.Text} 下拉开={DetailUcsSub.IsDropDownOpen}");
                        _db?.SetMeta(one.FilePath, "", "", "");
                        ReloadMeta();
                    }
                }
            }
            // 多选改分类：应当跳到 WEAPONS、两条都选中、右栏详情还在
            {
                LoadUcsView("", null);
                await System.Threading.Tasks.Task.Delay(300);
                var two = _all.Take(2).ToList();
                if (two.Count == 2)
                {
                    _selection.SelectOnly(two[0]);
                    _selection.Add(two[1]);
                    ApplySelection();
                    SaveMetaMany(two, "WEAPONS", "", null);
                    await System.Threading.Tasks.Task.Delay(500);
                    sb.AppendLine($"[多选改分类] 视图={_ucsCat} 条数={_view.Count} 选中={_selected.Count} 详情={_detailItem?.DisplayName ?? "(空)"} 提示={DetailUcsScope?.Text ?? ""}");
                    foreach (var t2 in two) _db?.SetMeta(t2.FilePath, "", "", "");
                    ReloadMeta();
                }
            }
            // P1-3：按文件夹推断 —— 把整个库设成 AIR，看条数
            var lib = _store.Libraries.FirstOrDefault();
            if (!string.IsNullOrEmpty(lib))
            {
                ApplyUcsToFolder(lib, "AIR");
                BuildUcsTree();
                sb.AppendLine($"[按文件夹推断] AIR = {_ucsNodes.Where(n => n.IsCat && n.Cat == "AIR").Sum(n => n.Count)} 条");
                ApplyUcsToFolder(lib, "");
                BuildUcsTree();
                sb.AppendLine($"[清空手填后] UNCATEGORIZED = {_ucsNodes.Where(n => n.IsCat && n.Cat == Ucs.Uncategorized).Sum(n => n.Count)} 条");
            }
        }
        catch (Exception ex) { sb.AppendLine("异常: " + ex); }

        try { System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sv-ucs.txt"), sb.ToString()); }
        catch { }
    }
}











