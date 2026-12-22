using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 列表模式多欄組態、水平捲動同步、欄位排序與 Metadata 內嵌描述背景補讀快取。
/// </summary>
public partial class MainWindow
{
    private List<ListColumnState> _listCols = new();
    private string _sortColumn = "";
    private DispatcherTimer? _metaDescTimer;
    private CancellationTokenSource? _metaDescCts;

    private void InitListColumns()
    {
        _listCols = ListColumns.Normalize(_store.ListColumns);
        Services.Layout.Current.ApplyColumns(_listCols, structureChanged: true);

        if (AssetColHeader is null) return;

        AssetColHeader.SetHeaderHeight(_store.ListHeaderHeight);
        AssetColHeader.Refresh(_listCols, _sortColumn, _sortDesc);
        AssetColHeader.ColumnResizing += OnColumnResizing;
        AssetColHeader.ColumnResized += SaveListColumns;
        AssetColHeader.ColumnMoved += OnColumnMoved;
        AssetColHeader.ColumnVisibilityToggled += OnColumnVisibilityToggled;
        AssetColHeader.ColumnPinToggled += OnColumnPinToggled;
        AssetColHeader.ColumnResetRequested += OnColumnResetRequested;
        AssetColHeader.ColumnSortClicked += ToggleColumnSort;
        AssetColHeader.HeaderHeightChanging += h => _store.ListHeaderHeight = h;
        AssetColHeader.HeaderHeightChanged += () => _store.Save();
    }

    private void SaveListColumns()
    {
        _store.ListColumns = _listCols.Select(c => new ListColumnState
        {
            Id = c.Id,
            Visible = c.Visible,
            Width = c.Width,
            Pinned = c.Pinned
        }).ToList();

        var nameCol = _listCols.FirstOrDefault(c => string.Equals(c.Id, "name", StringComparison.OrdinalIgnoreCase));
        if (nameCol is not null) _store.NameColWidth = nameCol.Width;

        _store.Save();
    }

    private void OnColumnResizing(string colId, double width)
    {
        var item = _listCols.FirstOrDefault(c => string.Equals(c.Id, colId, StringComparison.OrdinalIgnoreCase));
        if (item is null) return;

        item.Width = width;
        Services.Layout.Current.ApplyColumns(_listCols, structureChanged: false);
    }

    private void OnColumnMoved(string srcId, string targetId, bool insertAfter)
    {
        if (!ListColumns.MoveColumn(_listCols, srcId, targetId, insertAfter)) return;
        ApplyColumnStructureChange();
    }

    private void OnColumnVisibilityToggled(string colId)
    {
        if (!ListColumns.ToggleVisible(_listCols, colId))
        {
            ShowToast("至少保留一列显示");
            return;
        }
        ApplyColumnStructureChange();
    }

    private void OnColumnPinToggled(string colId)
    {
        if (!ListColumns.TogglePinned(_listCols, colId)) return;
        ApplyColumnStructureChange();
    }

    private void OnColumnResetRequested()
    {
        _listCols = ListColumns.DefaultStates();
        _store.ListHeaderHeight = 28;
        AssetColHeader?.SetHeaderHeight(28);
        ApplyColumnStructureChange();
    }

    private void ApplyColumnStructureChange()
    {
        Services.Layout.Current.ApplyColumns(_listCols, structureChanged: true);
        AssetColHeader?.Refresh(_listCols, _sortColumn, _sortDesc);
        SaveListColumns();

        if (_listMode && _listCols.Any(c => string.Equals(c.Id, "description", StringComparison.OrdinalIgnoreCase) && c.Visible))
            ScheduleVisibleMetaDescLoad();
    }

    private void ToggleColumnSort(string colId)
    {
        _preserveSimilarOrder = false;
        if (string.Equals(_sortColumn, colId, StringComparison.OrdinalIgnoreCase))
            _sortDesc = !_sortDesc;
        else
        {
            _sortColumn = colId;
            _sortDesc = colId is "duration" or "rating" or "size";
        }

        AssetColHeader?.Refresh(_listCols, _sortColumn, _sortDesc);
        UpdateSortLabel();
        ApplyFilter();
    }

    private void ClearColumnSortIndicator()
    {
        if (string.IsNullOrEmpty(_sortColumn)) return;
        _sortColumn = "";
        AssetColHeader?.Refresh(_listCols, _sortColumn, _sortDesc);
    }

    private void SyncListHeaderVisibility()
    {
        if (AssetColHeader is null || AssetList is null) return;
        bool show = _listMode && AssetList.Visibility == Visibility.Visible;
        AssetColHeader.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        var hVis = _listMode ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        ScrollViewer.SetHorizontalScrollBarVisibility(AssetList, hVis);
        if (AssetScrollViewer is { } sv)
            sv.HorizontalScrollBarVisibility = hVis;

        AssetList.Padding = _listMode ? new Thickness(0, 0, 0, 8) : new Thickness(8);

        if (NavFloat is not null)
            NavFloat.Margin = _listMode ? new Thickness(0, 0, 16, 16) : new Thickness(0, 0, 8, 0);

        if (!show)
        {
            Services.Layout.Current.HorizontalOffset = 0;
            AssetColHeader.SetHorizontalOffset(0);
        }
        else if (_listCols.Any(c => string.Equals(c.Id, "description", StringComparison.OrdinalIgnoreCase) && c.Visible))
        {
            ScheduleVisibleMetaDescLoad();
        }
    }

    private void AssetList_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (!_listMode) return;
        if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) == 0) return;
        if (AssetScrollViewer is not { } sv) return;

        double target = Math.Clamp(sv.HorizontalOffset - e.Delta * 0.6, 0, sv.ScrollableWidth);
        sv.ScrollToHorizontalOffset(target);
        e.Handled = true;
    }

    private void AssetList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 卡片模式与列表模式滚动时皆按需补载可见波形
        ScheduleVisiblePeaksLoad();

        if (!_listMode) return;

        if (Math.Abs(e.HorizontalChange) > 0.1 || Math.Abs(e.HorizontalOffset - Services.Layout.Current.HorizontalOffset) > 0.1)
        {
            Services.Layout.Current.HorizontalOffset = e.HorizontalOffset;
            AssetColHeader?.SetHorizontalOffset(e.HorizontalOffset);
        }

        if (_listCols.Any(c => string.Equals(c.Id, "description", StringComparison.OrdinalIgnoreCase) && c.Visible))
            ScheduleVisibleMetaDescLoad();
    }

    // ── Metadata 內嵌描述非同步補讀與快取 ──────────────────────
    private void ScheduleVisibleMetaDescLoad()
    {
        if (_view.Count == 0) return;

        if (_metaDescTimer is null)
        {
            _metaDescTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _metaDescTimer.Tick += (_, _) =>
            {
                _metaDescTimer.Stop();
                BeginLoadVisibleMetaDesc();
            };
        }

        _metaDescTimer.Stop();
        _metaDescTimer.Start();
    }

    private void BeginLoadVisibleMetaDesc()
    {
        if (_view.Count == 0 || !_listMode) return;

        var sv = AssetScrollViewer;
        double rowH = Math.Max(24, _store.ListRowHeight + 4);
        int first = 0;
        int visibleCount = 30;
        if (sv is not null && sv.ViewportHeight > 0)
        {
            first = Math.Max(0, (int)(sv.VerticalOffset / rowH) - 10);
            visibleCount = (int)Math.Ceiling(sv.ViewportHeight / rowH) + 25;
        }
        int last = Math.Min(_view.Count - 1, first + visibleCount);

        var todo = new List<AssetItem>();
        for (int i = first; i <= last; i++)
        {
            var a = _view[i];
            if (!a.MetaDescLoaded && !a.IsMissing)
                todo.Add(a);
        }
        if (todo.Count == 0) return;

        _metaDescCts?.Cancel();
        var cts = new CancellationTokenSource();
        _metaDescCts = cts;

        _ = Task.Run(() =>
        {
            var updates = new List<(AssetItem Item, string Summary)>(todo.Count);
            var dbBatch = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in todo)
            {
                if (cts.IsCancellationRequested) break;
                var summary = MetadataReader.Read(item.FilePath).Summary;
                dbBatch[item.FilePath] = summary;
                updates.Add((item, summary));
            }

            if (dbBatch.Count > 0)
            {
                try { _db?.SetMetaDescBatch(dbBatch); }
                catch { }
            }

            if (updates.Count == 0) return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                // 描述已寫入索引：即使這批畫面更新被取消，共用清單也要知道，否則搜尋描述會漏
                if (cts.IsCancellationRequested)
                {
                    foreach (var (item, _) in updates) MarkAssetStale(item.FilePath);
                    return;
                }

                foreach (var (item, summary) in updates)
                {
                    item.MetaDescLoaded = true;
                    // 若已有使用者於 file_meta 手填描述則優先保留手填內容
                    if (string.IsNullOrEmpty(DescOf(item.FilePath)))
                        item.Description = summary;
                    MarkAssetStale(item);
                }
            }), DispatcherPriority.Background);
        }, cts.Token);
    }
}
