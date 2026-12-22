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
/// 页签拖动排序 + 右键「关闭其他 / 关闭右侧」（需求 11）。
/// 页签数据是 `_tabs`（List&lt;ViewTab&gt;）+ `_tabRows`（界面行），两者必须同步挪动。
/// </summary>
public partial class MainWindow
{
    private Point _tabDownAt;
    private int _tabDragFrom = -1;
    private bool _tabDragging;

    private int IndexOfRow(object? dataContext)
    {
        if (dataContext is not TabRow row) return -1;

        for (int i = 0; i < _tabRows.Count; i++)
            if (ReferenceEquals(_tabRows[i], row) || _tabRows[i].Id == row.Id) return i;

        return -1;
    }

    private void TabItem_PreviewDown(object sender, MouseButtonEventArgs e)
    {
        _tabDownAt = e.GetPosition(null);
        _tabDragFrom = IndexOfRow((sender as FrameworkElement)?.DataContext);
        _tabDragging = false;
    }

    private void TabItem_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _tabDragFrom < 0 || _tabDragging) return;

        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _tabDownAt.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _tabDownAt.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _tabDragging = true;
        try
        {
            DragDrop.DoDragDrop((DependencyObject)sender, new DataObject("SV_Tab", _tabDragFrom),
                                DragDropEffects.Move);
        }
        finally { _tabDragging = false; }
    }

    private void TabItem_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent("SV_Tab") ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void TabItem_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent("SV_Tab")) return;

        int from = (int)e.Data.GetData("SV_Tab")!;
        int to = IndexOfRow((sender as FrameworkElement)?.DataContext);

        if (to >= 0) MoveTab(from, to);
        e.Handled = true;
    }

    /// <summary>把第 from 个页签挪到 to 的位置（0 基）。</summary>
    private void MoveTab(int from, int to)
    {
        if (from < 0 || from >= _tabs.Count) return;
        if (to < 0) to = 0;
        if (to >= _tabs.Count) to = _tabs.Count - 1;
        if (from == to) return;

        var tab = _tabs[from];
        _tabs.RemoveAt(from);
        _tabs.Insert(to, tab);

        // 当前页签跟着它自己的 id 走，不要因为位置变了就跳到别的页
        if (_activeTab == from) _activeTab = to;
        else if (from < _activeTab && to >= _activeTab) _activeTab--;
        else if (from > _activeTab && to <= _activeTab) _activeTab++;

        RefreshTabRows();
        SaveTabs();
    }

    private void TabItem_RightClick(object sender, MouseButtonEventArgs e)
    {
        int index = IndexOfRow((sender as FrameworkElement)?.DataContext);
        if (index < 0) return;

        e.Handled = true;
        var menu = new ContextMenu();

        var close = new MenuItem { Header = "关闭这个页签" };
        close.Click += (_, _) => CloseTab(index);
        menu.Items.Add(close);

        var closeOthers = new MenuItem
        {
            Header = "关闭其他页签",
            IsEnabled = _tabs.Count > 1
        };
        closeOthers.Click += (_, _) => CloseOthers(index);
        menu.Items.Add(closeOthers);

        var closeRight = new MenuItem
        {
            Header = "关闭右侧页签",
            IsEnabled = index < _tabs.Count - 1
        };
        closeRight.Click += (_, _) => CloseRight(index);
        menu.Items.Add(closeRight);

        menu.Items.Add(new Separator());

        var add = new MenuItem { Header = "新建页签" };
        add.Click += (_, _) => OpenViewInNewTab(new ViewTab { Title = "全部音效", Kind = "all" });
        menu.Items.Add(add);

        menu.PlacementTarget = (UIElement)sender;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    /// <summary>自测（SV_TAB_TEST=1）：排序 / 关其他 / 关右侧 的实际结果写日志。</summary>
    internal void RunTabProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_TAB_TEST") != "1") return;

        try
        {
            OpenViewInNewTab(new ViewTab { Title = "TMP1", Kind = "all" });
            OpenViewInNewTab(new ViewTab { Title = "TMP2", Kind = "all" });
            OpenViewInNewTab(new ViewTab { Title = "TMP3", Kind = "all" });

            // 页签标题会被 ApplyTab 按视图重写，所以最后统一改名再测
            int n = _tabs.Count;
            if (n >= 3) { _tabs[n - 3].Title = "A"; _tabs[n - 2].Title = "B"; _tabs[n - 1].Title = "C"; }
            RefreshTabRows();

            string Names() => string.Join(",", _tabs.Select(t => t.Title));
            Services.Log.Info("页签自测", "初始: " + Names());

            MoveTab(0, 2);
            Services.Log.Info("页签自测", "把第1个挪到最后: " + Names() + $"，当前={_activeTab}");

            MoveTab(2, 0);
            Services.Log.Info("页签自测", "再挪回开头: " + Names() + $"，当前={_activeTab}");

            CloseRight(1);
            Services.Log.Info("页签自测", "关右侧(留前2个): " + Names() + $"，当前={_activeTab}");

            CloseOthers(0);
            Services.Log.Info("页签自测", "关其他(只留第1个): " + Names() + $"，当前={_activeTab}");
        }
        catch (Exception ex) { Services.Log.Warn("页签自测", "失败", ex); }
    }

    private void CloseOthers(int keep)
    {
        if (keep < 0 || keep >= _tabs.Count) return;

        var kept = _tabs[keep];

        foreach (var t in _tabs.Where(x => !ReferenceEquals(x, kept)))
            _tabMemory.Remove(t.Id);

        _tabs.Clear();
        _tabs.Add(kept);
        _activeTab = 0;

        ApplyTab(kept, remember: false);
        RefreshTabRows();
        SaveTabs();
    }

    private void CloseRight(int from)
    {
        if (from < 0 || from >= _tabs.Count - 1) return;

        for (int i = _tabs.Count - 1; i > from; i--)
        {
            _tabMemory.Remove(_tabs[i].Id);
            _tabs.RemoveAt(i);
        }

        if (_activeTab > from) _activeTab = from;
        _activeTab = Math.Clamp(_activeTab, 0, _tabs.Count - 1);

        ApplyTab(_tabs[_activeTab], remember: false);
        RefreshTabRows();
        SaveTabs();
    }
}




