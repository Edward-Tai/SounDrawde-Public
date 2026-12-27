using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 需求 4.12 尾巴：在「群组 / 收藏」视图里按 UCS 分类过滤（以前只有 UCS 页和 ucs: 搜索能做）。
/// 过滤器存在 `_collectionUcsFilter`，形如 `AIR` 或 `AIR/Design`，空 = 不过滤。
/// </summary>
public partial class MainWindow
{
    private string _collectionUcsFilter = "";

    /// <summary>给群组菜单加「只看 UCS 分类…」/「清除 UCS 过滤」。</summary>
    private void AppendCollectionUcsFilterMenu(System.Windows.Controls.ItemsControl root, Collection col)
    {
        root.Items.Add(new Separator());

        var only = new MenuItem { Header = _collectionUcsFilter.Length == 0 ? "只看 UCS 分类…" : $"只看 UCS 分类…（当前 {_collectionUcsFilter}）" };
        only.Click += (_, _) => PickCollectionUcsFilter(col);
        root.Items.Add(only);

        if (_collectionUcsFilter.Length > 0)
        {
            var clear = new MenuItem { Header = "清除 UCS 过滤" };
            clear.Click += (_, _) =>
            {
                _collectionUcsFilter = "";
                InvalidateViewSig();
                LoadCollectionView(col, _collectionDir);
            };
            root.Items.Add(clear);
        }
    }

    private void PickCollectionUcsFilter(Collection col)
    {
        var dlg = new Dialogs.UcsPickDialog { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dlg.TitleText.Text = Lang.T("只看 UCS 分类");
        dlg.BodyText.Text = Lang.T("只选一级 = 看这一级下所有二级；再选二级 = 只看那一个");
        dlg.OkText.Text = Lang.T("只看这个");

        // 注意：UcsPickDialog 关窗时只设 Ok，不设 DialogResult（ShowDialog 会返回 null），
        // 所以这里必须看 dlg.Ok，否则点了「只看这个」等于什么都没发生
        dlg.ShowDialog();
        if (!dlg.Ok) return;

        string cat = dlg.SelectedCat;
        string sub = dlg.SelectedSub;
        if (cat.Length == 0) return;

        _collectionUcsFilter = sub.Length == 0 ? cat : cat + "/" + sub;

        InvalidateViewSig();
        LoadCollectionView(col, _collectionDir);
        ShowToast($"只显示 UCS {_collectionUcsFilter} 的音效");
    }

    /// <summary>按当前过滤器留哪些条目。</summary>
    private List<AssetItem> FilterByCollectionUcs(IEnumerable<AssetItem> items)
    {
        var list = items.ToList();
        if (_collectionUcsFilter.Length == 0) return list;

        string[] parts = _collectionUcsFilter.Split('/', 2);
        string wantCat = parts[0];
        string wantSub = parts.Length > 1 ? parts[1] : "";

        return list.Where(a =>
        {
            var (cat, sub) = ResolveUcs(a.FilePath, a.DisplayName);
            if (!string.Equals(cat, wantCat, StringComparison.OrdinalIgnoreCase)) return false;
            return wantSub.Length == 0 || string.Equals(sub, wantSub, StringComparison.OrdinalIgnoreCase);
        }).ToList();
    }

    /// <summary>群组视图装完数据后调一下：有过滤器就只留匹配的，并在标题后面标出来。</summary>
    private void ApplyCollectionUcsFilterToView()
    {
        if (_viewKind != ViewKind.Collection || _collectionUcsFilter.Length == 0) return;

        var kept = FilterByCollectionUcs(_all);
        _view.ResetWith(kept);

        ContentStat.Text = $"{kept.Count} {Lang.T("个音效")} · {Lang.T("只看 UCS")} {_collectionUcsFilter}{Lang.T("（右键类别可清除）")}";

        if (kept.Count == 0)
            ShowEmptyView("这个分类下没有音效",
                $"类别里没有认出「{_collectionUcsFilter}」的素材。右键类别 →「清除 UCS 过滤」就能看全部。", "\uE721",
                "清除 UCS 过滤", () =>
                {
                    _collectionUcsFilter = "";
                    InvalidateViewSig();
                    if (_currentCollection is not null) LoadCollectionView(_currentCollection, _collectionDir);
                });
    }
}
