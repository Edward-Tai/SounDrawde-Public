using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 用户手填的元数据（v1.0.4.3）：UCS 分类覆盖 + 描述。
/// 只写索引库（file_meta 表），**不碰音频文件本身**，也不改文件名。
/// </summary>
public partial class MainWindow
{
    private Dictionary<string, (string Cat, string Sub, string Desc)> _meta =
        new(StringComparer.OrdinalIgnoreCase);

    private bool _suppressMeta;      // 程序性填控件时别触发保存

    private void ReloadMeta()
    {
        try { _meta = _db?.MetaAll() ?? new(StringComparer.OrdinalIgnoreCase); }
        catch (Exception ex) { CrashLog("读元数据失败：" + ex); _meta = new(StringComparer.OrdinalIgnoreCase); }
    }

    /// <summary>这条音效的 UCS：手填的优先，没有就按文件名认。</summary>
    private (string Cat, string Sub) ResolveUcs(string path, string name)
    {
        if (!string.IsNullOrEmpty(path) && _meta.TryGetValue(path, out var m) && m.Cat.Length > 0)
            return (m.Cat, m.Sub);

        return Ucs.Classify(name);
    }

    private string DescOf(string path)
        => !string.IsNullOrEmpty(path) && _meta.TryGetValue(path, out var m) ? m.Desc : "";
    /// <summary>一级下拉的一行。id 为空 = 「按文件名」。</summary>
    private sealed record CatOption(string Id, string Display)
    {
        public override string ToString() => Display;
    }

    private List<CatOption> CatOptions =>
        new[] { new CatOption("", Lang.T("（按文件名）")) }
            .Concat(Ucs.Categories.Select(c => new CatOption(c.Id, $"{c.Id}  {Lang.T(c.Cn)}")))
            .ToList();

    /// <summary>卡片上那一行 UCS 标签；开关关掉或没分类就是空串。</summary>
    private string UcsBadgeOf(string path, string name)
    {
        if (!_store.ShowUcsBadge) return "";

        var (cat, sub) = ResolveUcs(path, name);
        if (string.IsNullOrEmpty(cat) || string.Equals(cat, Ucs.Uncategorized, StringComparison.OrdinalIgnoreCase))
            return "";

        return string.IsNullOrEmpty(sub) ? cat : $"{cat}/{sub}";
    }

    /// <summary>改完分类/切开关之后，把当前视图里的标签都刷一遍（不重建列表）。</summary>
    private void RefreshUcsBadges()
    {
        foreach (var a in _all)
        {
            var (cat, sub) = ResolveUcs(a.FilePath, a.DisplayName);
            a.UcsCat = cat;
            a.UcsSub = sub;
            a.Meta = a.MetaBase;
            a.UcsBadgeText = UcsBadgeOf(a.FilePath, a.DisplayName);
            a.NotifyUcsChanged();
        }
    }

    // ── 右栏「详细信息」里的编辑块 ─────────────────────────────
    /// <summary>这次改分类要作用到哪些条目：多选 → 全部选中；单选 → 当前这条。</summary>
    private List<AssetItem> UcsTargets()
    {
        if (_selected.Count > 1) return _selected.ToList();
        return _detailItem is null ? new List<AssetItem>() : new List<AssetItem> { _detailItem };
    }

    private void ShowUcsEditor(AssetItem? item)
    {
        if (DetailUcsCat is null) return;

        _suppressMeta = true;
        try
        {
            var targets = UcsTargets();
            var (cat, sub) = item is null ? ("", "") : ResolveUcs(item.FilePath, item.DisplayName);

            var options = CatOptions;
            DetailUcsCat.ItemsSource = options;
            DetailUcsCat.SelectedItem = options.FirstOrDefault(o =>
                string.Equals(o.Id, cat, StringComparison.OrdinalIgnoreCase)) ?? options[0];

            DetailUcsSub.ItemsSource = SubChoices(cat);

            // 显示成「BLOW  吹」，但存进库里的只有 BLOW（保存时会剥掉中文）
            var def = string.IsNullOrEmpty(cat) || string.IsNullOrEmpty(sub) ? null : Ucs.FindSub(cat, sub);
            DetailUcsSub.Text = def is not null ? SubDisplay(def.Name, def.Cn) : (sub ?? "");

            DetailDesc.Text = item is null ? "" : DescOf(item.FilePath);

            DetailUcsCat.IsEnabled = item is not null;
            DetailUcsSub.IsEnabled = item is not null;
            DetailDesc.IsEnabled = item is not null;

            // v1.0.4.3：多选时这里改的会一次性写到所有选中项
            if (DetailUcsScope is not null)
            {
                DetailUcsScope.Text = targets.Count > 1 ? Lang.T($"改这里会应用到选中的 {targets.Count} 条") : "";
                DetailUcsScope.Visibility = targets.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        finally { _suppressMeta = false; }
    }

    private const string CustomSubChoice = "（自定义…）";
    private bool _customSubAsking;

    /// <summary>二级下拉的选项：官方清单 + 一个「自定义…」。</summary>
    private string[] SubChoices(string cat)
    {
        if (string.IsNullOrEmpty(cat)) return Array.Empty<string>();

        var list = Ucs.SubsOf(cat).Select(s => SubDisplay(s.Name, s.Cn)).ToList();
        list.Add(Lang.T(CustomSubChoice));
        return list.ToArray();
    }

    /// <summary>下拉里显示的样子：`BLOW  吹`（中间两个空格，保存时按它切）</summary>
    private static string SubDisplay(string name, string cn)
    {
        string tcn = Lang.T(cn);
        return string.IsNullOrWhiteSpace(tcn) || string.Equals(tcn, name, StringComparison.OrdinalIgnoreCase) ? name : $"{name}  {tcn}";
    }

    /// <summary>把一条分类/描述写到所有目标（多选批量）。</summary>
    private void SaveMetaMany(IEnumerable<AssetItem> targets, string? cat, string? sub, string? desc)
    {
        if (_db is null) return;

        var list = targets.ToList();
        if (list.Count == 0) return;

        var dbItems = new List<(string Path, string Cat, string Sub, string Desc)>(list.Count);
        foreach (var t in list)
        {
            var old = _meta.TryGetValue(t.FilePath, out var m) ? m : (Cat: "", Sub: "", Desc: "");
            string newCat = cat ?? old.Cat;
            string newSub = sub ?? old.Sub;
            string newDesc = desc ?? old.Desc;
            dbItems.Add((t.FilePath, newCat, newSub, newDesc));
        }

        try
        {
            _db.SetMetaBatch(dbItems);
        }
        catch (Exception ex)
        {
            CrashLog("写元数据失败：" + ex);
            ShowToast("保存失败");
            return;
        }

        int ok = dbItems.Count;
        for (int i = 0; i < list.Count; i++)
        {
            var t = list[i];
            var (_, newCat, newSub, newDesc) = dbItems[i];
            if (newCat.Length == 0 && newSub.Length == 0 && string.IsNullOrEmpty(newDesc))
                _meta.Remove(t.FilePath);
            else
                _meta[t.FilePath] = (newCat, newSub, newDesc);

            if (desc is not null)
            {
                t.Description = !string.IsNullOrEmpty(newDesc)
                    ? newDesc
                    : MetadataReader.Read(t.FilePath).Summary;
                t.MetaDescLoaded = true;
            }
            MarkAssetStale(t.FilePath);
        }

        RefreshUcsBadges();

        if (string.Equals(_sidePane, "ucs", StringComparison.OrdinalIgnoreCase))
        {
            BuildUcsTree();

            if (_viewKind == ViewKind.Ucs)
            {
                // 改完分类：跟着跳到新分类，并把改过的这些重新选中 + 保住右栏详情
                // （单条和多选走同一套；owner 反馈过"改完画面全空"）
                var newCats = list.Select(a => ResolveUcs(a.FilePath, a.DisplayName).Cat)
                                  .Distinct(StringComparer.OrdinalIgnoreCase)
                                  .ToList();

                if (newCats.Count == 1)
                {
                    string targetCat = string.IsNullOrEmpty(newCats[0]) ? Ucs.Uncategorized : newCats[0];
                    LoadUcsView(targetCat, null);
                    SyncUcsSelection();          // 左栏树跟着跳到这一类

                    if (!_detailOpen) OpenDetail();
                    SelectPathsInView(list.Select(a => a.FilePath));
                }
                else
                {
                    // 分到了不同类：原地刷新，不乱跳
                    LoadUcsView(_ucsCat, _ucsSubSet ? _ucsSub : null);
                }
            }
        }

        if (list.Count > 1) ShowToast($"已更新 {ok} 条的分类");
    }

    /// <summary>卡片尺寸跟着"显示 UCS 标签"走：开了高一点，没开用原来的高度。</summary>
    private void ApplyUcsCardMetrics()
    {
        bool on = _store.ShowUcsBadge;

        if (Application.Current?.Resources is { } res)
        {
            double h = _store.CardHeightBase;
            if (h < 100 || h > 240) h = CardHeightMinimum;

            // 卡片内容的最小高度（header 16 + 波形 52+6 + 名称 17+8 + meta 13+3 + 标签行 17+4 + 内边距 24 ≈ 160）
            // 低于这个值，无论开不开 UCS 标签，底部「＋ 标签」都会被裁掉。
            if (h < CardHeightMinimum) h = CardHeightMinimum;

            // 只有 UCS 那一行是增量：10 号字约 13.3 + 上边距 1 ≈ 14
            double card = on ? h + 14 : h;

            res["CardHeight"] = card;

            // 卡片自身 Margin="8"，所以格子高度 = 卡片高度 + 16，否则行与行之间会叠 2px
            res["CardCellHeight"] = card + 16;
        }
    }

    /// <summary>卡片能放下全部内容的最小高度（实测 160，取 162 留 2px 余量）。</summary>
    private const double CardHeightMinimum = 162;

    /// <summary>在当前视图里把这几条都选中（保住多选与右栏详情），并滚到第一条。</summary>
    private void SelectPathsInView(IEnumerable<string> paths)
    {
        var want = new HashSet<string>(paths.Where(p => !string.IsNullOrEmpty(p)), StringComparer.OrdinalIgnoreCase);
        var hits = _all.Where(a => want.Contains(a.FilePath)).ToList();

        if (hits.Count == 0) return;

        _selection.SelectOnly(hits[0]);
        foreach (var h in hits.Skip(1)) _selection.Add(h);

        ApplySelection();
        AssetList.ScrollIntoView(_detailItem ?? hits[0]);
    }

    /// <summary>在当前视图里按路径找回一条并选中（保住右栏详情）。</summary>
    private void FocusAssetByPath(string path)
    {
        var hit = _all.FirstOrDefault(a => string.Equals(a.FilePath, path, StringComparison.OrdinalIgnoreCase));
        if (hit is null) return;

        _selection.SelectOnly(hit);
        ApplySelection();
        AssetList.ScrollIntoView(hit);
    }


    // ── 按文件夹推断（P1-3）：右键文件夹 → 整个文件夹设 UCS 分类 ──────────
    /// <summary>整个文件夹设 UCS 分类：弹一个可搜索的选择窗（菜单里塞 800 项太难用）。</summary>
    private void ShowSetFolderUcsMenu(FolderItem node)
    {
        // 菜单回调里直接 ShowDialog 会抢不到输入（踩过），推到下一次消息循环再弹
        string path = node.Path;
        string name = node.Name;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            var dlg = Dialogs.UcsPickDialog.Ask(this, "整个文件夹设 UCS 分类", $"文件夹：{name}（含所有子文件夹）");
            if (!dlg.Ok) return;

            ApplyUcsToFolder(path, dlg.SelectedCat, dlg.SelectedSub);
        }), System.Windows.Threading.DispatcherPriority.Background);
    }


    /// <summary>把一个分类写到这个文件夹（含子文件夹）下的所有音效；cat 为空 = 清掉手填。</summary>
    private void ApplyUcsToFolder(string dir, string cat, string? sub = null)
    {
        if (_db is null) return;

        List<FileRow> rows;
        try { rows = _db.FilesUnderDir(dir); }
        catch (Exception ex) { CrashLog("读文件夹失败：" + ex); return; }

        if (rows.Count == 0) { ShowToast("这个文件夹里没有音效"); return; }

        var dbItems = new List<(string Path, string Cat, string Sub, string Desc)>(rows.Count);
        foreach (var r in rows)
        {
            var old = _meta.TryGetValue(r.Path, out var m) ? m : (Cat: "", Sub: "", Desc: "");
            string newCat = cat;
            string newSub = cat.Length == 0 ? "" : (sub ?? old.Sub);
            dbItems.Add((r.Path, newCat, newSub, old.Desc));
        }

        try
        {
            _db.SetMetaBatch(dbItems);
        }
        catch (Exception ex)
        {
            CrashLog("写元数据失败：" + ex);
            ShowToast("保存失败");
            return;
        }

        int n = dbItems.Count;
        foreach (var (path, newCat, newSub, oldDesc) in dbItems)
        {
            if (newCat.Length == 0 && newSub.Length == 0 && string.IsNullOrEmpty(oldDesc))
                _meta.Remove(path);
            else
                _meta[path] = (newCat, newSub, oldDesc);
            MarkAssetStale(path);
        }

        RefreshUcsBadges();

        if (string.Equals(_sidePane, "ucs", StringComparison.OrdinalIgnoreCase))
        {
            BuildUcsTree();
            if (_viewKind == ViewKind.Ucs) LoadUcsView(_ucsCat, _ucsSubSet ? _ucsSub : null);
        }

        ShowToast(cat.Length == 0
            ? $"已把 {n} 条恢复成按文件名识别"
            : string.IsNullOrEmpty(sub)
                ? $"已把这个文件夹的 {n} 条设成 {cat}（二级留空，可再细分）"
                : $"已把这个文件夹的 {n} 条设成 {cat}/{sub}");
    }
    /// <summary>弹输入框写一个自定义二级，确认后写库并把这一项加进下拉。</summary>
    private void DetailUcsCat_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressMeta || _detailItem is null || DetailUcsCat.SelectedItem is not CatOption picked) return;

        string cat = picked.Id ?? "";

        // 换了一级 → 二级清单跟着换；二级**先留空**（不替用户瞎填 MISC，MISC 是"认不出"的意思）
        _suppressMeta = true;
        try
        {
            DetailUcsSub.ItemsSource = SubChoices(cat);
            DetailUcsSub.Text = "";
        }
        finally { _suppressMeta = false; }

        SaveMetaMany(UcsTargets(), cat, "", null);
    }

    private void AskCustomSub(string cat)
    {
        if (_detailItem is null) return;

        string? typed = Dialogs.InputDialog.Ask(this, "自定义二级分类",
            "写一个二级名（只存进声渊的索引库，不改文件、不写进官方表）", "");

        if (string.IsNullOrWhiteSpace(typed)) return;

        string clean = typed.Trim().ToUpperInvariant();

        _suppressMeta = true;
        try { SaveMetaMany(UcsTargets(), cat, clean, null); }
        finally { _suppressMeta = false; }

        var items = SubChoices(cat).ToList();
        string display = SubDisplay(clean, Ucs.FindSub(cat, clean)?.Cn ?? "");
        if (!items.Contains(display)) items.Insert(items.Count - 1, display);

        _suppressMeta = true;
        try
        {
            DetailUcsSub.ItemsSource = items;
            DetailUcsSub.Text = display;
        }
        finally { _suppressMeta = false; }

    }

    private void DetailUcsSub_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressMeta || _detailItem is null) return;
        if (DetailUcsCat?.SelectedItem is not CatOption picked) return;
        if (picked.Id.Length == 0) return;

        // 不可编辑下拉里 Text 不一定跟着更新，优先读选中项
        string text = ((DetailUcsSub?.SelectedItem as string) ?? DetailUcsSub?.Text ?? "").Trim();
        // 选了「自定义…」→ 先收起下拉（模态框在 Popup 还开着时会抢不到输入），再在下一次消息循环里弹输入框
        if (text == CustomSubChoice || text == Lang.T(CustomSubChoice))
        {
            if (_customSubAsking) return;

            string cat = picked.Id;
            string previousSub = _detailItem is null ? "" : ResolveUcs(_detailItem.FilePath, _detailItem.DisplayName).Sub;
            var prevDef = string.IsNullOrEmpty(previousSub) ? null : Ucs.FindSub(cat, previousSub);

            _suppressMeta = true;
            try
            {
                string restore = prevDef is not null ? SubDisplay(prevDef.Name, prevDef.Cn) : previousSub;
                if (DetailUcsSub is not null)
                    DetailUcsSub.SelectedItem = (DetailUcsSub.ItemsSource as IEnumerable<string>)?
                        .FirstOrDefault(s => string.Equals(s, restore, StringComparison.OrdinalIgnoreCase));
            }
            finally { _suppressMeta = false; }

            if (DetailUcsSub is not null) DetailUcsSub.IsDropDownOpen = false;

            _customSubAsking = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { AskCustomSub(cat); }
                finally { _customSubAsking = false; }
            }), System.Windows.Threading.DispatcherPriority.Background);

            return;
        }

        if (text.Contains("  ")) text = text.Split("  ")[0].Trim();   // 下拉里带中文时只取英文名

        SaveMetaMany(UcsTargets(), picked.Id, text, null);
    }

    private void DetailDesc_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppressMeta || _detailItem is null) return;

        string text = DetailDesc.Text ?? "";
        if (string.Equals(text, DescOf(_detailItem.FilePath), StringComparison.Ordinal)) return;

        SaveMetaMany(UcsTargets(), null, null, text);
    }
}

















