using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>SuperTag 面板里的一个色块（顶部调色板）。</summary>
public sealed class TagSwatch : INotifyPropertyChanged
{
    public string Hex { get; init; } = "";
    public Brush Brush => BrushOf(Hex);
    public string Cn { get; init; } = "";
    public string DisplayCn => Services.Lang.T(Cn);

    private bool _picked;
    public bool Picked
    {
        get => _picked;
        set { if (_picked == value) return; _picked = value; OnPropertyChanged(); }
    }

    public static Brush BrushOf(string hex)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); }
        catch { return Brushes.Gray; }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new(n));
}

/// <summary>面板里的一个标签胶囊。</summary>
public sealed class TagPill : INotifyPropertyChanged
{
    public string Name { get; init; } = "";
    public string Group { get; init; } = "";
    public string ColorHex { get; init; } = "";

    /// <summary>这个颜色是用户自己设的（false = 按名字哈希自动取的）。</summary>
    public bool ColorExplicit { get; init; }

    public Brush Brush => TagSwatch.BrushOf(ColorHex);

    private bool _applied;
    /// <summary>当前选中的音效身上有没有这个标签。</summary>
    public bool Applied
    {
        get => _applied;
        set
        {
            if (_applied == value) return;
            _applied = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Opacity));
            OnPropertyChanged(nameof(Outline));
        }
    }

    public double Opacity => _applied ? 1.0 : 0.82;
    public Brush Outline => _applied ? TagSwatch.BrushOf(ColorHex) : Brushes.Transparent;
    public string Tip => _applied
        ? string.Format(Services.Lang.T("已打上「{0}」，再点一次去掉"), Name)
        : string.Format(Services.Lang.T("给选中的音效打上「{0}」"), Name);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new(n));
}

/// <summary>一个标签分组（音乐 / 效果 / 环境 …）。</summary>
public sealed class TagGroupVm : INotifyPropertyChanged
{
    public string Name { get; init; } = "";
    public string DisplayName => Services.Lang.T(Name);
    public ObservableCollection<TagPill> Tags { get; } = new();

    private bool _expanded = true;
    public bool Expanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value) return;
            _expanded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Chevron));
            OnPropertyChanged(nameof(ContentVisibility));
        }
    }

    public string Chevron => _expanded ? "▾" : "▸";
    public Visibility ContentVisibility => _expanded ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new(n));
}

public partial class MainWindow
{
    private readonly ObservableCollection<TagSwatch> _tagSwatches = new();
    private readonly ObservableCollection<TagGroupVm> _tagGroups = new();

    private string _newTagColor = "#5AAAFE";
    private bool _tagFilterMode;
    private bool _suppressTagUi;

    private void InitTagPanel()
    {
        if (TagPalette is null) return;

        TagPalette.ItemsSource = _tagSwatches;
        TagGroupList.ItemsSource = _tagGroups;

        // 顶部调色板：存进设置里（可加可删，重启后还在）
        if (_store.TagPalette.Count == 0)
        {
            foreach (var (hex, _) in PaletteColors) _store.TagPalette.Add(hex);
            _store.Save();
        }
        RebuildTagSwatches();

        // 第一次用：给几个常见分组打底（空的组也能显示，方便直接往里加标签）
        if (_store.TagGroups.Count == 0)
        {
            foreach (var g in new[] { "音乐", "效果", "环境", "拟音", "人声" }) _store.TagGroups.Add(g);
            _store.Save();
        }

        BuildTagPanel();
        UpdateTagModeButtons();

        Services.Log.Info("标签", $"面板已铺：分组 {_tagGroups.Count} 个、标签 {_tagGroups.Sum(g => g.Tags.Count)} 个");
    }

    /// <summary>标签面板顶部的搜索框：输入即过滤（不用回车）。</summary>
    private void TagFilter_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (TagFilterHint is not null)
            TagFilterHint.Visibility = string.IsNullOrEmpty(TagFilterBox?.Text) ? Visibility.Visible : Visibility.Collapsed;
        BuildTagPanel();
    }

    /// <summary>从库 + 设置里把「分组 → 标签」铺出来。</summary>
    private void BuildTagPanel()
    {
        if (TagGroupList is null) return;

        _suppressTagUi = true;
        try
        {
            var meta = new List<(string Name, string Color, string Group, int Ord)>();
            try { meta = _db?.TagMetaAll() ?? new(); } catch (Exception ex) { CrashLog("读标签失败：" + ex); }

            // 分组顺序：设置里记的 → 标签里出现的 → 「未分组」
            var groups = new List<string>();
            foreach (var g in _store.TagGroups)
                if (!string.IsNullOrWhiteSpace(g) && !groups.Contains(g)) groups.Add(g.Trim());

            foreach (var t in meta)
            {
                string g = string.IsNullOrWhiteSpace(t.Group) ? "未分组" : t.Group.Trim();
                if (!groups.Contains(g)) groups.Add(g);
            }

            var applied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in UcsTargets()) foreach (var tg in it.Tags) applied.Add(tg);

            _tagGroups.Clear();

            // 标签搜索框：只显示名字匹配的标签；某分组一个都不剩就不显示该分组
            string filter = (TagFilterBox?.Text ?? "").Trim();

            foreach (var g in groups)
            {
                var vm = new TagGroupVm { Name = g };

                foreach (var t in meta.Where(x => (string.IsNullOrWhiteSpace(x.Group) ? "未分组" : x.Group.Trim()) == g)
                                        .Where(x => filter.Length == 0 ||
                                                    x.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)))
                {
                    string color = string.IsNullOrWhiteSpace(t.Color) ? ColorForTag(t.Name) : t.Color;
                    vm.Tags.Add(new TagPill
                    {
                        Name = t.Name,
                        Group = g,
                        ColorHex = color,
                        Applied = applied.Contains(t.Name)
                    });
                }

                if (vm.Tags.Count > 0 || filter.Length == 0) _tagGroups.Add(vm);
            }
        }
        finally { _suppressTagUi = false; }
    }

    /// <summary>没设过颜色的标签：按名字哈希挑一个固定的颜色（和文件夹配色同一个思路）。</summary>
    private static string ColorForTag(string name)
    {
        int h = 0;
        foreach (var ch in name) h = (h * 31 + ch) & 0x7fffffff;
        return PaletteColors[h % PaletteColors.Length].Hex;
    }

    // ── 交互 ────────────────────────────────────────────────
    private void TagPalette_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TagSwatch sw) return;

        _newTagColor = sw.Hex;
        foreach (var s in _tagSwatches) s.Picked = ReferenceEquals(s, sw);
    }

    /// <summary>
    /// 标签页的高度固定成"右栏可视高度"，这样底部那排（＋分组 / 提示 / 编辑筛选）永远贴在底部，
    /// 不用为了点它去滚轮（owner 反馈）。
    /// </summary>
    private void UpdateTagsPaneHeight()
    {
        // 标签页现在是 Grid.Row=2 的直接子元素（不在 ScrollViewer 里），
        // 高度交给布局算，清掉之前手动设过的值就行
        if (DetailPaneTags is not null) DetailPaneTags.ClearValue(FrameworkElement.HeightProperty);
    }

    private void DetailContent_SizeChanged(object sender, System.Windows.SizeChangedEventArgs e) => UpdateTagsPaneHeight();
    /// <summary>按设置里的颜色表重建调色板。</summary>
    private void RebuildTagSwatches()
    {
        _tagSwatches.Clear();

        foreach (var hex in _store.TagPalette)
            _tagSwatches.Add(new TagSwatch { Hex = hex, Cn = hex });

        var pick = _tagSwatches.FirstOrDefault(s => string.Equals(s.Hex, _newTagColor, StringComparison.OrdinalIgnoreCase))
                   ?? _tagSwatches.FirstOrDefault();

        if (pick is not null)
        {
            pick.Picked = true;
            _newTagColor = pick.Hex;
        }
    }

    /// <summary>右键色块：删掉这个颜色。</summary>
    private void TagSwatch_RightClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TagSwatch sw) return;
        e.Handled = true;

        if (_store.TagPalette.Count <= 1) { ShowToast("至少留一个颜色"); return; }

        var menu = new ContextMenu();
        var del = new MenuItem { Header = $"删掉这个颜色（{sw.Hex}）" };
        del.Click += (_, _) =>
        {
            _store.TagPalette.RemoveAll(x => string.Equals(x, sw.Hex, StringComparison.OrdinalIgnoreCase));
            _store.Save();
            RebuildTagSwatches();
        };
        menu.Items.Add(del);

        menu.PlacementTarget = (UIElement)sender;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    /// <summary>顶部那个 ＋：加一个自定义颜色（#RRGGBB 或 R,G,B）。</summary>
    private void TagAddColor_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        string? input = Dialogs.InputDialog.Ask(this, "自定义颜色",
            "填 #RRGGBB 或 R,G,B —— 例如 #FF7A45 或 255,122,69", _newTagColor);

        if (string.IsNullOrWhiteSpace(input)) return;
        if (!TryParseHexColor(input, out string hex)) { ShowToast("颜色格式不对：用 #FF7A45 或 255,122,69"); return; }

        if (!_store.TagPalette.Contains(hex, StringComparer.OrdinalIgnoreCase))
        {
            _store.TagPalette.Add(hex);
            _store.Save();
        }

        _newTagColor = hex;
        RebuildTagSwatches();
    }

    /// <summary>#RRGGBB / RRGGBB / R,G,B 三种写法都认。</summary>
    /// <summary>弹输入框要一个颜色（#RRGGBB 或 R,G,B），成功返回 true 并带出 hex；顺便记进调色板。</summary>
    private bool AskCustomColor(string? initial, out string hex)
    {
        hex = "";

        string? input = Dialogs.InputDialog.Ask(this, "自定义颜色",
            "填 #RRGGBB 或 R,G,B —— 例如 #FF7A45 或 255,122,69",
            string.IsNullOrWhiteSpace(initial) ? _newTagColor : initial);

        if (string.IsNullOrWhiteSpace(input)) return false;
        if (!TryParseHexColor(input, out hex)) { ShowToast("颜色格式不对：用 #FF7A45 或 255,122,69"); return false; }

        if (!_store.TagPalette.Contains(hex, StringComparer.OrdinalIgnoreCase))
        {
            _store.TagPalette.Add(hex);
            _store.Save();
            RebuildTagSwatches();
        }

        return true;
    }

    private static bool TryParseHexColor(string input, out string hex)
    {
        hex = "";
        var s = (input ?? "").Trim().TrimStart('#');
        if (s.Length == 0) return false;

        if (s.Contains(',') || s.Contains('，'))
        {
            var parts = s.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3) return false;

            if (!int.TryParse(parts[0].Trim(), out int r) || r < 0 || r > 255) return false;
            if (!int.TryParse(parts[1].Trim(), out int g) || g < 0 || g > 255) return false;
            if (!int.TryParse(parts[2].Trim(), out int b) || b < 0 || b > 255) return false;

            hex = $"#{r:X2}{g:X2}{b:X2}";
            return true;
        }

        if (s.Length == 6 && s.All(Uri.IsHexDigit))
        {
            hex = "#" + s.ToUpperInvariant();
            return true;
        }

        return false;
    }
    private void TagGroupChevron_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TagGroupVm g)
        {
            g.Expanded = !g.Expanded;
            e.Handled = true;
        }
    }

    /// <summary>右键分组：重命名 / 删除。</summary>
    private void TagGroup_RightClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TagGroupVm g) return;
        e.Handled = true;

        var menu = new ContextMenu();

        var rename = new MenuItem { Header = "重命名分组…" };
        rename.Click += (_, _) =>
        {
            string? nn = Dialogs.InputDialog.Ask(this, "重命名分组", "新名字", g.Name);
            if (string.IsNullOrWhiteSpace(nn)) return;

            nn = nn.Trim();
            int idx = _store.TagGroups.FindIndex(x => string.Equals(x, g.Name, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) _store.TagGroups[idx] = nn;
            else _store.TagGroups.Add(nn);

            // 组里的标签跟着改
            try
            {
                foreach (var (name, _, grp, _) in _db?.TagMetaAll() ?? new())
                    if (string.Equals(grp, g.Name, StringComparison.OrdinalIgnoreCase))
                        _db?.SetTagMeta(name, null, nn);
            }
            catch (Exception ex) { CrashLog("改组名失败：" + ex); }

            _store.Save();
            BuildTagPanel();
        };
        menu.Items.Add(rename);

        var del = new MenuItem { Header = "删除分组（组里的标签移到「未分组」）" };
        del.Click += (_, _) =>
        {
            if (!Dialogs.MessageDialog.Confirm(this, "删除分组",
                    $"确定删除分组「{g.Name}」？组里的 {g.Tags.Count} 个标签会移到「未分组」，标签本身不会删。",
                    "删除分组", "取消")) return;

            _store.TagGroups.RemoveAll(x => string.Equals(x, g.Name, StringComparison.OrdinalIgnoreCase));

            try
            {
                foreach (var (name, _, grp, _) in _db?.TagMetaAll() ?? new())
                    if (string.Equals(grp, g.Name, StringComparison.OrdinalIgnoreCase))
                        _db?.SetTagMeta(name, null, "未分组");
            }
            catch (Exception ex) { CrashLog("删分组失败：" + ex); }

            _store.Save();
            BuildTagPanel();
        };
        menu.Items.Add(del);

        menu.PlacementTarget = (UIElement)sender;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }
    private void TagAddGroup_Click(object sender, RoutedEventArgs e)
    {
        string? name = Dialogs.InputDialog.Ask(this, "新建标签分组", "比如：情绪 / 材质 / 场景", "");
        if (string.IsNullOrWhiteSpace(name)) return;

        name = name.Trim();
        if (_store.TagGroups.Contains(name, StringComparer.OrdinalIgnoreCase)) { ShowToast("这个分组已经有了"); return; }

        _store.TagGroups.Add(name);
        _store.Save();
        BuildTagPanel();
    }

    private void TagAdd_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TagGroupVm g) return;

        string? name = Dialogs.InputDialog.Ask(this, "新建标签", $"加到分组「{g.Name}」", "");
        if (string.IsNullOrWhiteSpace(name)) return;

        name = name.Trim();
        try
        {
            _db?.EnsureTag(name);   // 只建標籤，不誤貼到清單第一筆音效或空路徑
            _db?.SetTagMeta(name, _newTagColor, g.Name);
        }
        catch (Exception ex) { CrashLog("建标签失败：" + ex); }

        BuildTagPanel();
    }

    // ── 拖拽：标签 → 卡片/行上打标；分组标题 → 调顺序 ─────────
    private Point _pillDownAt;
    private TagPill? _pillDragSource;
    private bool _pillDragging;

    private void TagPill_PreviewDown(object sender, MouseButtonEventArgs e)
    {
        _pillDownAt = e.GetPosition(null);
        _pillDragSource = (sender as FrameworkElement)?.DataContext as TagPill;
        _pillDragging = false;
    }

    private void TagPill_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _pillDragSource is null || _pillDragging) return;

        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _pillDownAt.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _pillDownAt.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _pillDragging = true;
        try
        {
            DragDrop.DoDragDrop((DependencyObject)sender, new DataObject("SV_Tag", _pillDragSource.Name),
                                DragDropEffects.Copy);
        }
        finally { _pillDragging = false; }
    }

    private void TagPill_MouseUp(object sender, MouseButtonEventArgs e)
    {
        // 拖过就别再当点击处理了
        if (_pillDragging) { e.Handled = true; return; }
        TagPill_Click(sender, e);
    }

    private void AssetList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent("SV_Tag") ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void AssetList_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent("SV_Tag")) return;

        string tag = (string)e.Data.GetData("SV_Tag")!;
        var item = ItemUnder(e.OriginalSource as DependencyObject);
        if (item is null) return;

        var list = item.Tags.ToList();
        if (list.Contains(tag, StringComparer.OrdinalIgnoreCase))
        {
            ShowToast($"「{tag}」已经有了");
            e.Handled = true;
            return;
        }

        list.Add(tag);

        try { _db?.SetTags(item.FilePath, list); }
        catch (Exception ex) { CrashLog("拖拽打标失败：" + ex); }

        item.SetTags(list);
        MarkAssetStale(item);
        RefreshTagAppliedStates();
        if (_searchMode) ApplyFilter();

        ShowToast($"{item.DisplayName} ← {tag}");
        Services.Log.Info("标签", $"拖拽打标 {System.IO.Path.GetFileName(item.FilePath)} ← {tag}");
        e.Handled = true;
    }

    /// <summary>从被拖到的元素往上找它属于哪一条音效。</summary>
    private static AssetItem? ItemUnder(DependencyObject? d)
    {
        while (d is not null)
        {
            if (d is FrameworkElement fe && fe.DataContext is AssetItem ai) return ai;
            d = (d is System.Windows.Media.Visual || d is System.Windows.Media.Media3D.Visual3D)
                ? System.Windows.Media.VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d)
                : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    // 分组拖拽调序
    private Point _groupDownAt;
    private string? _groupDragName;
    private bool _groupDragging;

    private void TagGroup_PreviewDown(object sender, MouseButtonEventArgs e)
    {
        _groupDownAt = e.GetPosition(null);
        _groupDragName = ((sender as FrameworkElement)?.DataContext as TagGroupVm)?.Name;
        _groupDragging = false;
    }

    private void TagGroup_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || string.IsNullOrEmpty(_groupDragName) || _groupDragging) return;

        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _groupDownAt.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _groupDownAt.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _groupDragging = true;
        try
        {
            DragDrop.DoDragDrop((DependencyObject)sender, new DataObject("SV_TagGroup", _groupDragName),
                                DragDropEffects.Move);
        }
        finally { _groupDragging = false; }
    }

    private void TagGroup_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent("SV_TagGroup") ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void TagGroup_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent("SV_TagGroup")) return;
        if ((sender as FrameworkElement)?.DataContext is not TagGroupVm target) return;

        string from = (string)e.Data.GetData("SV_TagGroup")!;
        if (string.Equals(from, target.Name, StringComparison.OrdinalIgnoreCase)) { e.Handled = true; return; }

        int srcIdx = _store.TagGroups.FindIndex(x => string.Equals(x, from, StringComparison.OrdinalIgnoreCase));
        if (srcIdx < 0) { e.Handled = true; return; }

        string moved = _store.TagGroups[srcIdx];
        _store.TagGroups.RemoveAt(srcIdx);

        int dstIdx = _store.TagGroups.FindIndex(x => string.Equals(x, target.Name, StringComparison.OrdinalIgnoreCase));
        if (dstIdx < 0) dstIdx = _store.TagGroups.Count;

        _store.TagGroups.Insert(dstIdx, moved);
        _store.Save();
        BuildTagPanel();

        e.Handled = true;
    }
    private void TagPill_Click(object sender, MouseButtonEventArgs e)
    {
        if (_suppressTagUi) return;
        if ((sender as FrameworkElement)?.DataContext is not TagPill pill) return;

        e.Handled = true;

        if (_tagFilterMode)
        {
            if (SearchBox is not null)
            {
                _suppressSearch = true;
                try { SearchBox.Text = "#" + pill.Name; }
                finally { _suppressSearch = false; }
            }
            RunSearchNow();
            return;
        }

        ToggleTagOnTargets(pill.Name);
    }

    /// <summary>给当前目标（多选就是全部）加上/去掉一个标签。</summary>
    private void ToggleTagOnTargets(string tag)
    {
        var targets = UcsTargets();
        if (targets.Count == 0) { ShowToast("先选一个音效"); return; }

        bool allHave = targets.All(t => t.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase));

        foreach (var item in targets)
        {
            var list = item.Tags.ToList();
            if (allHave) list.RemoveAll(x => string.Equals(x, tag, StringComparison.OrdinalIgnoreCase));
            else if (!list.Contains(tag, StringComparer.OrdinalIgnoreCase)) list.Add(tag);

            try { _db?.SetTags(item.FilePath, list); }
            catch (Exception ex) { CrashLog("写标签失败：" + ex); }

            item.SetTags(list);
            MarkAssetStale(item);
        }

        RefreshTagAppliedStates();
        if (_searchMode) ApplyFilter();

        ShowToast(targets.Count > 1
            ? (allHave ? $"已给 {targets.Count} 条去掉「{tag}」" : $"已给 {targets.Count} 条打上「{tag}」")
            : (allHave ? $"已去掉「{tag}」" : $"已打上「{tag}」"));
    }

    private void RefreshTagAppliedStates()
    {
        var applied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in UcsTargets()) foreach (var t in it.Tags) applied.Add(t);

        foreach (var g in _tagGroups)
            foreach (var p in g.Tags)
                p.Applied = applied.Contains(p.Name);
    }

    private void TagPill_RightClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TagPill pill) return;

        e.Handled = true;
        var menu = new ContextMenu();

        // 颜色子菜单：和文件夹取色同一套（色块 + 名称 + 打勾 + 默认/自定义）
        var tint = new MenuItem { Header = "颜色" };
        FillColorMenu(tint,
            pill.ColorExplicit ? pill.ColorHex : null,
            hex =>
            {
                try { _db?.SetTagMeta(pill.Name, hex); } catch (Exception ex) { CrashLog("改标签颜色失败：" + ex); }
                BuildTagPanel();
            },
            ColorChoices(),
            onDefault: () =>
            {
                try { _db?.SetTagMeta(pill.Name, ""); } catch (Exception ex) { CrashLog("改标签颜色失败：" + ex); }
                BuildTagPanel();
            },
            onCustom: () =>
            {
                if (!AskCustomColor(pill.ColorHex, out string hex)) return;
                try { _db?.SetTagMeta(pill.Name, hex); } catch (Exception ex) { CrashLog("改标签颜色失败：" + ex); }
                BuildTagPanel();
            });
        menu.Items.Add(tint);

        var move = new MenuItem { Header = "移到分组" };
        foreach (var g in _tagGroups.Where(x => !string.Equals(x.Name, pill.Group, StringComparison.OrdinalIgnoreCase)))
        {
            string target = g.Name;
            var mi = new MenuItem { Header = target };
            mi.Click += (_, _) =>
            {
                try { _db?.SetTagMeta(pill.Name, null, target); } catch (Exception ex) { CrashLog("移组失败：" + ex); }
                BuildTagPanel();
            };
            move.Items.Add(mi);
        }
        menu.Items.Add(move);

        var rename = new MenuItem { Header = "改名…" };
        rename.Click += (_, _) =>
        {
            string? nn = Dialogs.InputDialog.Ask(this, "标签改名", "改成", pill.Name);
            if (string.IsNullOrWhiteSpace(nn)) return;
            try { _db?.RenameTag(pill.Name, nn.Trim()); } catch (Exception ex) { CrashLog("改名失败：" + ex); }
            BumpDataVersion();
            BuildTagPanel();
            if (_detailItem is not null) RefreshDetailTags(_detailItem);
        };
        menu.Items.Add(rename);

        menu.Items.Add(new Separator());
        var del = new MenuItem { Header = "删除这个标签（从所有音效上去掉）" };
        del.Click += (_, _) =>
        {
            if (!Dialogs.MessageDialog.Confirm(this, "删除标签", $"确定删除「{pill.Name}」？会从所有音效上去掉。", "删除", "取消")) return;
            try { _db?.DeleteTag(pill.Name); } catch (Exception ex) { CrashLog("删标签失败：" + ex); }
            BumpDataVersion();
            BuildTagPanel();
            if (_detailItem is not null) RefreshDetailTags(_detailItem);
        };
        menu.Items.Add(del);

        menu.PlacementTarget = (UIElement)sender;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private void TagFilter_Click(object sender, RoutedEventArgs e)
    {
        _tagFilterMode = !_tagFilterMode;
        UpdateTagModeButtons();
    }

    private void UpdateTagModeButtons()
    {
        if (TagFilterBtn is not null)
        {
            TagFilterBtn.Tag = _tagFilterMode ? "on" : "off";
            TagFilterBtn.Style = (Style)FindResource(_tagFilterMode ? "BtnPillOn" : "BtnPill");
        }

        if (TagModeHint is not null)
        {
            TagModeHint.Text = Services.Lang.T(_tagFilterMode
                ? "筛选模式：点一下标签就在中间筛出它（再点一次退出）"
                : "点标签给选中的音效打标（多选就一起打）；右键标签 / 分组可以改色、改名、删掉");
        }
    }
}










