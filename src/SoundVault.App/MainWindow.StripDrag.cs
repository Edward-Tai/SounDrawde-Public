using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 左側欄頂部頁籤列與右下角播放列膠囊（不含最右固定「側欄」按鈕）的自由拖曳排序。
/// 順序保存於 Store.SideTabOrder / Store.PlayerPillOrder，並隨 SyncPrefsPayload 跨機同步。
/// </summary>
public partial class MainWindow
{
    private const string SideTabDragFormat = "SV_SideTab";
    private const string PlayerPillDragFormat = "SV_PlayerPill";

    private bool _stripReorderInit;
    private bool _suppressSideTabClick;
    private string? _sideTabDragKey;
    private Point _sideTabDragOrigin;
    private bool _sideTabDragging;

    private string? _pillDragKey;
    private Point _pillDragOrigin;
    private bool _pillDidDrag;
    private bool _playerPillDragging;

    private Border? _stripDropLine;
    private Dictionary<string, Button>? _sideTabMap;
    private Dictionary<string, (FrameworkElement Element, Action<object, MouseButtonEventArgs> Click)>? _playerPillMap;

    private void InitStripReordering()
    {
        if (_stripReorderInit) return;
        _stripReorderInit = true;

        _sideTabMap = new Dictionary<string, Button>(StringComparer.OrdinalIgnoreCase)
        {
            ["nav"] = SideNavTab,
            ["groups"] = SideGroupTab,
            ["ucs"] = SideUcsTab,
            ["fav"] = SideFavTab,
        };

        _playerPillMap = new Dictionary<string, (FrameworkElement, Action<object, MouseButtonEventArgs>)>(StringComparer.OrdinalIgnoreCase)
        {
            ["spot"] = (SpotDawPill, (s, ev) => SpotDawPill_Click(s, ev)),
            ["trim"] = (TrimSilencePill, (s, ev) => TrimSilencePill_Click(s, ev)),
            ["similar"] = (PlayerFindSimilarBtn, (s, ev) => PlayerFindSimilar_Click(s, ev)),
            ["ai"] = (SemanticPill, (s, ev) => SemanticPill_Click(s, ev)),
            ["device"] = (DevicePill, (s, ev) => Device_Click(s, ev)),
        };

        if (SideTabsPanel is not null)
        {
            SideTabsPanel.AllowDrop = true;
            SideTabsPanel.DragOver += SideTabsPanel_DragOver;
            SideTabsPanel.DragLeave += StripPanel_DragLeave;
            SideTabsPanel.Drop += SideTabsPanel_Drop;
        }

        foreach (var (key, btn) in _sideTabMap)
        {
            if (btn is null) continue;
            string k = key;
            btn.AllowDrop = true;
            btn.PreviewMouseLeftButtonDown += (_, e) =>
            {
                _sideTabDragKey = k;
                _sideTabDragOrigin = e.GetPosition(null);
                _sideTabDragging = false;
                _suppressSideTabClick = false;
            };
            btn.PreviewMouseMove += (_, e) => OnSideTabPreviewMove(k, btn, e);
            btn.PreviewMouseLeftButtonUp += (_, _) =>
            {
                if (!_sideTabDragging) _sideTabDragKey = null;
            };
            btn.DragOver += (_, e) => OnStripItemDragOver(SideTabDragFormat, btn, e);
            btn.DragLeave += StripPanel_DragLeave;
            btn.Drop += (_, e) => OnSideTabDrop(k, btn, e);
        }

        if (PlayerPillsPanel is not null)
        {
            PlayerPillsPanel.AllowDrop = true;
            PlayerPillsPanel.DragOver += PlayerPillsPanel_DragOver;
            PlayerPillsPanel.DragLeave += StripPanel_DragLeave;
            PlayerPillsPanel.Drop += PlayerPillsPanel_Drop;
        }

        foreach (var (key, entry) in _playerPillMap)
        {
            var el = entry.Element;
            if (el is null) continue;
            string k = key;
            var click = entry.Click;
            el.AllowDrop = true;
            el.MouseLeftButtonDown += (_, e) =>
            {
                _pillDragKey = k;
                _pillDragOrigin = e.GetPosition(null);
                _pillDidDrag = false;
                _playerPillDragging = false;
                el.CaptureMouse();
                e.Handled = true;
            };
            el.MouseMove += (_, e) => OnPlayerPillMouseMove(k, el, e);
            el.MouseLeftButtonUp += (s, e) => OnPlayerPillMouseUp(k, el, click, s, e);
            el.LostMouseCapture += (_, _) =>
            {
                if (!_playerPillDragging && string.Equals(_pillDragKey, k, StringComparison.OrdinalIgnoreCase))
                    _pillDragKey = null;
            };
            el.DragOver += (_, e) => OnStripItemDragOver(PlayerPillDragFormat, el, e);
            el.DragLeave += StripPanel_DragLeave;
            el.Drop += (_, e) => OnPlayerPillDrop(k, el, e);
        }
    }

    private void ApplyStripOrders()
    {
        ApplySideTabOrder();
        ApplyPlayerPillOrder();
    }

    private void ApplySideTabOrder()
    {
        if (SideTabsPanel is null || _sideTabMap is null) return;
        var order = StripOrder.Normalize(_store.SideTabOrder, StripOrder.DefaultSideTabs);
        SideTabsPanel.Children.Clear();
        for (int i = 0; i < order.Count; i++)
        {
            if (!_sideTabMap.TryGetValue(order[i], out var btn) || btn is null) continue;
            btn.Margin = i == 0 ? new Thickness(0) : new Thickness(4, 0, 0, 0);
            SideTabsPanel.Children.Add(btn);
        }

        Dispatcher.BeginInvoke(new Action(UpdateSideTabLine), DispatcherPriority.Loaded);
    }

    private void ApplyPlayerPillOrder()
    {
        if (PlayerPillsPanel is null || _playerPillMap is null) return;
        var order = StripOrder.Normalize(_store.PlayerPillOrder, StripOrder.DefaultPlayerPills);
        PlayerPillsPanel.Children.Clear();
        foreach (var key in order)
        {
            if (!_playerPillMap.TryGetValue(key, out var entry) || entry.Element is null) continue;
            entry.Element.Margin = new Thickness(0, 0, 8, 0);
            PlayerPillsPanel.Children.Add(entry.Element);
        }
    }

    private bool ExceededDragThreshold(Point start, Point current) =>
        Math.Abs(current.X - start.X) >= SystemParameters.MinimumHorizontalDragDistance
        || Math.Abs(current.Y - start.Y) >= SystemParameters.MinimumVerticalDragDistance;

    // ── 左側欄頁籤拖曳 ──────────────────────────────────────────
    private void OnSideTabPreviewMove(string key, Button btn, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _sideTabDragging) return;
        if (!string.Equals(_sideTabDragKey, key, StringComparison.OrdinalIgnoreCase)) return;
        if (!ExceededDragThreshold(_sideTabDragOrigin, e.GetPosition(null))) return;

        _sideTabDragging = true;
        _suppressSideTabClick = true;
        double oldOpacity = btn.Opacity;
        btn.Opacity = 0.45;
        try
        {
            DragDrop.DoDragDrop(btn, new DataObject(SideTabDragFormat, key), DragDropEffects.Move);
        }
        finally
        {
            btn.Opacity = oldOpacity;
            _sideTabDragging = false;
            _sideTabDragKey = null;
            HideStripDropLine();
        }
    }

    private void SideTabsPanel_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(SideTabDragFormat) || SideTabsPanel is null)
        {
            e.Effects = DragDropEffects.None;
            return;
        }
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
        ShowDropLineAtPanelEnd(SideTabsPanel);
    }

    private void SideTabsPanel_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(SideTabDragFormat) || SideTabsPanel is null) return;
        if (e.Data.GetData(SideTabDragFormat) is not string sourceKey) return;

        var lastKey = LastVisibleKey(SideTabsPanel, _sideTabMap);
        if (lastKey is not null) CommitSideTabMove(sourceKey, lastKey, insertAfter: true);
        HideStripDropLine();
        e.Handled = true;
    }

    private void OnSideTabDrop(string targetKey, FrameworkElement target, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(SideTabDragFormat)) return;
        if (e.Data.GetData(SideTabDragFormat) is not string sourceKey) return;

        bool insertAfter = e.GetPosition(target).X >= target.ActualWidth * 0.5;
        CommitSideTabMove(sourceKey, targetKey, insertAfter);
        HideStripDropLine();
        e.Handled = true;
    }

    private void CommitSideTabMove(string sourceKey, string targetKey, bool insertAfter)
    {
        var prev = StripOrder.Normalize(_store.SideTabOrder, StripOrder.DefaultSideTabs);
        var next = StripOrder.Move(prev, StripOrder.DefaultSideTabs, sourceKey, targetKey, insertAfter);
        if (StripOrder.SequenceEquals(prev, next)) return;

        _store.SideTabOrder = next;
        ApplySideTabOrder();
        _store.Save();
    }

    // ── 右下角膠囊拖曳 ──────────────────────────────────────────
    private void OnPlayerPillMouseMove(string key, FrameworkElement el, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _playerPillDragging) return;
        if (!string.Equals(_pillDragKey, key, StringComparison.OrdinalIgnoreCase)) return;
        if (!ExceededDragThreshold(_pillDragOrigin, e.GetPosition(null))) return;

        _pillDidDrag = true;
        _playerPillDragging = true;
        if (el.IsMouseCaptured) el.ReleaseMouseCapture();

        double oldOpacity = el.Opacity;
        el.Opacity = 0.45;
        try
        {
            DragDrop.DoDragDrop(el, new DataObject(PlayerPillDragFormat, key), DragDropEffects.Move);
        }
        finally
        {
            el.Opacity = oldOpacity;
            _playerPillDragging = false;
            _pillDragKey = null;
            _pillDidDrag = false;
            HideStripDropLine();
        }
    }

    private void OnPlayerPillMouseUp(string key, FrameworkElement el, Action<object, MouseButtonEventArgs> click, object sender, MouseButtonEventArgs e)
    {
        bool isActive = string.Equals(_pillDragKey, key, StringComparison.OrdinalIgnoreCase);
        bool didDrag = _pillDidDrag;
        if (el.IsMouseCaptured) el.ReleaseMouseCapture();

        if (!isActive) return;
        _pillDragKey = null;
        _pillDidDrag = false;

        if (didDrag)
        {
            e.Handled = true;
            return;
        }

        Point pos = e.GetPosition(el);
        if (pos.X >= 0 && pos.X <= el.ActualWidth && pos.Y >= 0 && pos.Y <= el.ActualHeight)
            click(sender, e);
    }

    private void PlayerPillsPanel_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(PlayerPillDragFormat) || PlayerPillsPanel is null)
        {
            e.Effects = DragDropEffects.None;
            return;
        }
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
        ShowDropLineAtPanelEnd(PlayerPillsPanel);
    }

    private void PlayerPillsPanel_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(PlayerPillDragFormat) || PlayerPillsPanel is null) return;
        if (e.Data.GetData(PlayerPillDragFormat) is not string sourceKey) return;

        var lastKey = LastVisiblePillKey();
        if (lastKey is not null) CommitPlayerPillMove(sourceKey, lastKey, insertAfter: true);
        HideStripDropLine();
        e.Handled = true;
    }

    private void OnPlayerPillDrop(string targetKey, FrameworkElement target, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(PlayerPillDragFormat)) return;
        if (e.Data.GetData(PlayerPillDragFormat) is not string sourceKey) return;

        bool insertAfter = e.GetPosition(target).X >= target.ActualWidth * 0.5;
        CommitPlayerPillMove(sourceKey, targetKey, insertAfter);
        HideStripDropLine();
        e.Handled = true;
    }

    private void CommitPlayerPillMove(string sourceKey, string targetKey, bool insertAfter)
    {
        var prev = StripOrder.Normalize(_store.PlayerPillOrder, StripOrder.DefaultPlayerPills);
        var next = StripOrder.Move(prev, StripOrder.DefaultPlayerPills, sourceKey, targetKey, insertAfter);
        if (StripOrder.SequenceEquals(prev, next)) return;

        _store.PlayerPillOrder = next;
        ApplyPlayerPillOrder();
        _store.Save();
    }

    private static string? LastVisibleKey(Panel panel, Dictionary<string, Button>? map)
    {
        if (map is null) return null;
        for (int i = panel.Children.Count - 1; i >= 0; i--)
        {
            if (panel.Children[i] is not UIElement child || child.Visibility != Visibility.Visible) continue;
            foreach (var kv in map)
                if (ReferenceEquals(kv.Value, child))
                    return kv.Key;
        }
        return null;
    }

    private string? LastVisiblePillKey()
    {
        if (PlayerPillsPanel is null || _playerPillMap is null) return null;
        for (int i = PlayerPillsPanel.Children.Count - 1; i >= 0; i--)
        {
            if (PlayerPillsPanel.Children[i] is not UIElement child || child.Visibility != Visibility.Visible) continue;
            foreach (var kv in _playerPillMap)
                if (ReferenceEquals(kv.Value.Element, child))
                    return kv.Key;
        }
        return null;
    }

    // ── 拖曳插入線（沿用 DragLayer 與主題資源 Accent）──────────
    private void OnStripItemDragOver(string format, FrameworkElement target, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(format))
        {
            e.Effects = DragDropEffects.None;
            return;
        }
        e.Effects = DragDropEffects.Move;
        e.Handled = true;

        bool insertAfter = e.GetPosition(target).X >= target.ActualWidth * 0.5;
        double x = insertAfter ? target.ActualWidth + 2 : -2;
        ShowStripDropLine(target, x, 0, Math.Max(16, target.ActualHeight));
    }

    private void StripPanel_DragLeave(object sender, DragEventArgs e) => HideStripDropLine();

    private void ShowDropLineAtPanelEnd(Panel panel)
    {
        FrameworkElement? last = null;
        for (int i = panel.Children.Count - 1; i >= 0; i--)
        {
            if (panel.Children[i] is FrameworkElement fe && fe.Visibility == Visibility.Visible)
            {
                last = fe;
                break;
            }
        }
        if (last is null) return;
        ShowStripDropLine(last, last.ActualWidth + 2, 0, Math.Max(16, last.ActualHeight));
    }

    private void ShowStripDropLine(FrameworkElement target, double localX, double localY, double height)
    {
        if (DragLayer is null) return;
        try
        {
            Point pt = target.TranslatePoint(new Point(localX, localY), DragLayer);
            if (_stripDropLine is null)
            {
                _stripDropLine = new Border { Width = 2, IsHitTestVisible = false };
                _stripDropLine.SetResourceReference(Border.BackgroundProperty, "Accent");
                _stripDropLine.SetResourceReference(Border.CornerRadiusProperty, "R2");
            }
            _stripDropLine.Height = height;
            if (!DragLayer.Children.Contains(_stripDropLine))
                DragLayer.Children.Add(_stripDropLine);

            Canvas.SetLeft(_stripDropLine, Math.Round(pt.X));
            Canvas.SetTop(_stripDropLine, Math.Round(pt.Y));
            DragLayer.Visibility = Visibility.Visible;
        }
        catch { }
    }

    private void HideStripDropLine()
    {
        if (DragLayer is null || _stripDropLine is null) return;
        DragLayer.Children.Remove(_stripDropLine);
        if (DragLayer.Children.Count == 0)
            DragLayer.Visibility = Visibility.Collapsed;
    }
}
