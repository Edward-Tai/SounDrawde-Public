using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 左側欄「群組區」與「收藏區」拖曳調整位置／排序：
/// - 上 25% = 插在上方（Before），中 50% = 放入容器（Into），下 25% = 插在下方（After）；
/// - 拖到清單底部空白處 = 移回頂層末尾；
/// - 邊緣 24px 自動捲動。
/// </summary>
public partial class MainWindow
{
    private const string GroupDragFormat = "SV_GroupDrag";
    private const string FavDragFormat = "SV_FavDrag";

    private sealed record FavDragPayload(FavRowKind Kind, string FolderId, string FilePath);

    private Point _groupDragStart;
    private string _groupDragSourceId = "";
    private bool _sideGroupDragging;
    private CollectionItem? _groupPendingClickRow;
    private CollectionItem? _activeDropCollectionRow;

    private Point _favDragStart;
    private FavDragPayload? _favDragSource;
    private bool _favDragging;
    private FavRow? _favPendingClickRow;
    private FavRow? _activeDropFavRow;

    private long _lastDragAutoScrollTick;

    private static bool IsSidebarRowDraggable(object? dataContext) => dataContext switch
    {
        CollectionItem c => !c.IsSubFolder,
        FavRow f => f.Kind == FavRowKind.FavGroup
                    || (f.Kind == FavRowKind.DiskFolder && f.IsPinnedFavorite)
                    || f.Kind == FavRowKind.AudioFile,
        _ => false
    };

    private static bool IsNoDragSource(DependencyObject? src)
    {
        var cur = src;
        for (int i = 0; i < 8 && cur is not null; i++)
        {
            if (cur is FrameworkElement fe && Equals(fe.Tag, "NoDrag"))
                return true;
            cur = (cur is System.Windows.Media.Visual || cur is System.Windows.Media.Media3D.Visual3D)
                ? VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void ClearSidebarDropHints()
    {
        if (_activeDropCollectionRow is not null)
        {
            _activeDropCollectionRow.DropHint = 0;
            _activeDropCollectionRow = null;
        }
        if (_activeDropFavRow is not null)
        {
            _activeDropFavRow.DropHint = 0;
            _activeDropFavRow = null;
        }
    }

    private void SetCollectionDropHint(CollectionItem? row, DropPosition pos)
    {
        if (!ReferenceEquals(_activeDropCollectionRow, row))
        {
            if (_activeDropCollectionRow is not null)
                _activeDropCollectionRow.DropHint = 0;
            _activeDropCollectionRow = row;
        }
        if (row is not null)
            row.DropHint = (int)pos;
    }

    private void SetFavDropHint(FavRow? row, DropPosition pos)
    {
        if (!ReferenceEquals(_activeDropFavRow, row))
        {
            if (_activeDropFavRow is not null)
                _activeDropFavRow.DropHint = 0;
            _activeDropFavRow = row;
        }
        if (row is not null)
            row.DropHint = (int)pos;
    }

    private void AutoScrollListBoxOnDrag(ListBox list, DragEventArgs e)
    {
        long now = Environment.TickCount64;
        if (now - _lastDragAutoScrollTick < 45) return;

        var sv = FindVisualChild<ScrollViewer>(list);
        if (sv is null) return;

        var pos = e.GetPosition(list);
        const double edge = 24;
        const double step = 24;

        if (pos.Y < edge)
        {
            sv.ScrollToVerticalOffset(Math.Max(0, sv.VerticalOffset - step));
            _lastDragAutoScrollTick = now;
        }
        else if (pos.Y > list.ActualHeight - edge)
        {
            sv.ScrollToVerticalOffset(Math.Min(sv.ScrollableHeight, sv.VerticalOffset + step));
            _lastDragAutoScrollTick = now;
        }
    }

    private static DropPosition ComputeDropZone(ListBoxItem container, DragEventArgs e, bool allowInto)
    {
        double h = Math.Max(1, container.ActualHeight);
        double ratio = e.GetPosition(container).Y / h;
        if (allowInto)
        {
            if (ratio < 0.25) return DropPosition.Before;
            if (ratio > 0.75) return DropPosition.After;
            return DropPosition.Into;
        }
        return ratio < 0.5 ? DropPosition.Before : DropPosition.After;
    }

    private static T? FindVisualChild<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    // ── 群組區拖曳 ──────────────────────────────────────────
    private void CollectionList_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _groupPendingClickRow = null;
        _groupDragSourceId = "";
        _sideGroupDragging = false;
        if (IsNoDragSource(e.OriginalSource as DependencyObject)) return;

        var container = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (container?.DataContext is CollectionItem row && IsSidebarRowDraggable(row))
        {
            _groupDragStart = e.GetPosition(null);
            _groupDragSourceId = row.Id;
            _groupPendingClickRow = row;
            // 攔截原生按下選取，避免首次按住未選中列時立即觸發 SelectionChanged／重建樹而打斷拖曳
            e.Handled = true;
        }
    }

    private void CollectionList_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        var pending = _groupPendingClickRow;
        _groupPendingClickRow = null;
        _groupDragSourceId = "";
        if (pending is null || _sideGroupDragging || !_collections.Contains(pending)) return;

        e.Handled = true;
        if (!ReferenceEquals(CollectionList.SelectedItem, pending))
        {
            CollectionList.SelectedItem = pending;
            return;
        }

        if (FindCollection(pending.Id) is not { } col) return;
        FocusKeyboard(true);
        if (pending.IsFolder && !string.IsNullOrEmpty(pending.FolderPath))
        {
            if (pending.CanExpand && !pending.IsExpanded)
                SetGroupRowExpanded(pending, true);
            LoadCollectionView(col, pending.FolderPath);
        }
        else
        {
            LoadCollectionView(col, null);
        }
    }

    private void CollectionList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _groupDragSourceId = "";
            _groupPendingClickRow = null;
            return;
        }
        if (string.IsNullOrEmpty(_groupDragSourceId) || _sideGroupDragging)
            return;

        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _groupDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _groupDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _sideGroupDragging = true;
        string sourceId = _groupDragSourceId;
        _groupDragSourceId = "";
        _groupPendingClickRow = null;
        try
        {
            DragDrop.DoDragDrop(CollectionList, new DataObject(GroupDragFormat, sourceId), DragDropEffects.Move);
        }
        finally
        {
            _sideGroupDragging = false;
            ClearSidebarDropHints();
        }
    }

    private void CollectionList_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(GroupDragFormat)) return;
        e.Handled = true;
        AutoScrollListBoxOnDrag(CollectionList, e);

        string srcId = e.Data.GetData(GroupDragFormat) as string ?? "";
        var container = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);

        if (container?.DataContext is not CollectionItem targetRow)
        {
            bool okRoot = SidebarReorder.CanDropCollection(_store.Collections, srcId, null, DropPosition.After, false);
            var lastRow = _collections.Count > 0 ? _collections[^1] : null;
            SetCollectionDropHint(okRoot ? lastRow : null, okRoot ? DropPosition.After : DropPosition.None);
            e.Effects = okRoot ? DragDropEffects.Move : DragDropEffects.None;
            return;
        }

        if (targetRow.IsSubFolder)
        {
            SetCollectionDropHint(null, DropPosition.None);
            e.Effects = DragDropEffects.None;
            return;
        }

        bool allowInto = !targetRow.IsFolder;
        var zone = ComputeDropZone(container, e, allowInto);
        bool ok = SidebarReorder.CanDropCollection(_store.Collections, srcId, targetRow.Id, zone, targetRow.IsFolder);
        SetCollectionDropHint(ok ? targetRow : null, ok ? zone : DropPosition.None);
        e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
    }

    private void CollectionList_DragLeave(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(GroupDragFormat)) return;
        var pos = e.GetPosition(CollectionList);
        if (pos.X < 0 || pos.Y < 0 || pos.X > CollectionList.ActualWidth || pos.Y > CollectionList.ActualHeight)
            ClearSidebarDropHints();
    }

    private void CollectionList_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(GroupDragFormat)) return;
        e.Handled = true;
        ClearSidebarDropHints();

        string srcId = e.Data.GetData(GroupDragFormat) as string ?? "";
        var container = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);

        bool moved;
        string? targetId = null;
        DropPosition zone = DropPosition.After;
        bool targetIsMountedFolder = false;

        if (container?.DataContext is CollectionItem targetRow)
        {
            if (targetRow.IsSubFolder) return;
            targetId = targetRow.Id;
            targetIsMountedFolder = targetRow.IsFolder;
            zone = ComputeDropZone(container, e, allowInto: !targetRow.IsFolder);
        }

        moved = SidebarReorder.MoveCollectionDrop(_store.Collections, srcId, targetId, zone, targetIsMountedFolder);
        if (!moved) return;

        if (zone == DropPosition.Into && !string.IsNullOrEmpty(targetId))
            _groupExpanded.Add(targetId);

        _store.Save();
        InvalidateGroupDirCache();
        RefreshCollections();

        if (FindCollection(srcId) is { } movedCol)
            SelectCollectionRow(movedCol);
        if (_viewKind == ViewKind.Groups)
            ShowGroupsLanding();

        ShowToast(zone == DropPosition.Into ? "已移入类别" : "已调整类别位置");
    }

    // ── 收藏區拖曳 ──────────────────────────────────────────
    private void FavList_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _favPendingClickRow = null;
        _favDragSource = null;
        _favDragging = false;
        if (IsNoDragSource(e.OriginalSource as DependencyObject)) return;

        var container = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (container?.DataContext is not FavRow row || !IsSidebarRowDraggable(row)) return;

        _favDragStart = e.GetPosition(null);
        _favDragSource = new FavDragPayload(row.Kind, row.FolderId, row.FilePath);
        _favPendingClickRow = row;
        // 攔截原生按下選取，避免首次按住未選中列時立即觸發 SelectionChanged／重建樹而打斷拖曳
        e.Handled = true;
    }

    private void FavList_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        var pending = _favPendingClickRow;
        _favPendingClickRow = null;
        _favDragSource = null;
        if (pending is null || _favDragging || !_favRows.Contains(pending)) return;

        e.Handled = true;
        if (!ReferenceEquals(FavList.SelectedItem, pending))
        {
            FavList.SelectedItem = pending;
            return;
        }

        SetKeyZone(KeyZone.Sidebar);
        switch (pending.Kind)
        {
            case FavRowKind.FavGroup:
                if (FindFavFolder(pending.FolderId) is { } folder) ShowFavFolder(folder);
                break;
            case FavRowKind.DiskFolder:
                ShowFavDiskFolder(pending.FilePath);
                break;
            case FavRowKind.AudioFile:
                ShowFavoriteFile(pending.FilePath, _store.ClickAutoPlay);
                break;
        }
    }

    private void FavList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _favDragSource = null;
            _favPendingClickRow = null;
            return;
        }
        if (_favDragSource is null || _favDragging)
            return;

        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _favDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _favDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _favDragging = true;
        var payload = _favDragSource;
        _favDragSource = null;
        _favPendingClickRow = null;
        try
        {
            DragDrop.DoDragDrop(FavList, new DataObject(FavDragFormat, payload), DragDropEffects.Move);
        }
        finally
        {
            _favDragging = false;
            ClearSidebarDropHints();
        }
    }

    private (bool Allowed, DropPosition Zone, FavRow? HintRow, bool ToRoot) EvaluateFavDrop(
        FavDragPayload src, ListBoxItem? container, DragEventArgs e)
    {
        if (container?.DataContext is not FavRow target)
        {
            // 底部空白處：已收藏資料夾或音檔可移回頂層；收藏夾不處理空白處
            if (src.Kind is FavRowKind.DiskFolder or FavRowKind.AudioFile)
            {
                var lastRow = _favRows.Count > 0 ? _favRows[^1] : null;
                return (true, DropPosition.After, lastRow, true);
            }
            return (false, DropPosition.None, null, false);
        }

        if (src.Kind == FavRowKind.FavGroup)
        {
            if (target.Kind != FavRowKind.FavGroup
                || string.Equals(src.FolderId, target.FolderId, StringComparison.OrdinalIgnoreCase))
                return (false, DropPosition.None, null, false);

            var z = ComputeDropZone(container, e, allowInto: false);
            return (true, z, target, false);
        }

        if (src.Kind == FavRowKind.DiskFolder)
        {
            if (target.Kind == FavRowKind.FavGroup)
                return (true, DropPosition.Into, target, false);

            if (target.Kind == FavRowKind.DiskFolder && target.IsPinnedFavorite)
            {
                if (string.Equals(src.FolderId, target.FolderId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(src.FilePath, target.FilePath, StringComparison.OrdinalIgnoreCase))
                    return (false, DropPosition.None, null, false);

                var z = ComputeDropZone(container, e, allowInto: false);
                return (true, z, target, false);
            }

            if (target.Kind == FavRowKind.AudioFile && string.IsNullOrEmpty(target.FolderId))
                return (true, DropPosition.After, target, true);

            return (false, DropPosition.None, null, false);
        }

        // AudioFile
        if (target.Kind == FavRowKind.FavGroup)
            return (true, DropPosition.Into, target, false);

        if (target.Kind == FavRowKind.AudioFile)
        {
            if (string.Equals(src.FolderId, target.FolderId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(src.FilePath, target.FilePath, StringComparison.OrdinalIgnoreCase))
                return (false, DropPosition.None, null, false);

            var z = ComputeDropZone(container, e, allowInto: false);
            return (true, z, target, false);
        }

        return (false, DropPosition.None, null, false);
    }

    private void FavList_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(FavDragFormat)) return;
        e.Handled = true;
        AutoScrollListBoxOnDrag(FavList, e);

        if (e.Data.GetData(FavDragFormat) is not FavDragPayload src)
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        var container = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        var (allowed, zone, hintRow, _) = EvaluateFavDrop(src, container, e);
        SetFavDropHint(allowed ? hintRow : null, allowed ? zone : DropPosition.None);
        e.Effects = allowed ? DragDropEffects.Move : DragDropEffects.None;
    }

    private void FavList_DragLeave(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(FavDragFormat)) return;
        var pos = e.GetPosition(FavList);
        if (pos.X < 0 || pos.Y < 0 || pos.X > FavList.ActualWidth || pos.Y > FavList.ActualHeight)
            ClearSidebarDropHints();
    }

    private void FavList_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(FavDragFormat)) return;
        e.Handled = true;
        ClearSidebarDropHints();

        if (e.Data.GetData(FavDragFormat) is not FavDragPayload src) return;

        var container = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        var (allowed, zone, _, toRoot) = EvaluateFavDrop(src, container, e);
        if (!allowed) return;

        var target = container?.DataContext as FavRow;
        bool switchedToCustom = false;
        string prevMode = (_store.FavSortMode ?? "custom").Trim().ToLowerInvariant();
        if (prevMode != "custom")
        {
            SidebarReorder.MaterializeFavSortOrder(_store, FolderDisplayName);
            switchedToCustom = true;
        }

        bool moved = false;

        if (src.Kind == FavRowKind.FavGroup && target is not null)
        {
            moved = SidebarReorder.MoveFavFolder(_store.FavFolders, src.FolderId, target.FolderId, zone == DropPosition.After);
        }
        else if (src.Kind is FavRowKind.DiskFolder or FavRowKind.AudioFile)
        {
            bool isFolder = src.Kind == FavRowKind.DiskFolder;
            if (toRoot)
            {
                moved = SidebarReorder.MoveFavItem(_store, isFolder, src.FilePath, src.FolderId, "", null, true);
            }
            else if (target is not null && target.Kind == FavRowKind.FavGroup)
            {
                moved = SidebarReorder.MoveFavItem(_store, isFolder, src.FilePath, src.FolderId, target.FolderId, null, true);
                if (moved) _favExpanded.Add("grp|" + target.FolderId);
            }
            else if (target is not null)
            {
                moved = SidebarReorder.MoveFavItem(_store, isFolder, src.FilePath, src.FolderId, target.FolderId, target.FilePath, zone == DropPosition.After);
            }
        }

        if (!moved)
        {
            if (switchedToCustom)
            {
                _store.Save();
                UpdateFavSortButton();
            }
            return;
        }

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

        ShowToast(switchedToCustom
            ? "已切换为自定义排序并调整位置"
            : (zone == DropPosition.Into ? "已移入收藏夹" : "已调整收藏位置"));
    }
}
