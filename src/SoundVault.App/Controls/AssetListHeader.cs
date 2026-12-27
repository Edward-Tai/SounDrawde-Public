using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App.Controls;

/// <summary>
/// 清單模式頂部的多欄標題列：
/// 支援左側凍結釘選區 + 右側水平同步捲動區、拖曳調寬（雙擊還原）、
/// 左右拖曳換序、右鍵／設定鈕勾選顯示與釘選、點擊標題排序。
/// </summary>
public sealed class AssetListHeader : UserControl
{
    private readonly Grid _rootGrid;
    private readonly Border _pinnedHost;
    private readonly StackPanel _pinnedPanel;
    private readonly ScrollViewer _scrollViewer;
    private readonly StackPanel _scrollPanel;
    private readonly Border _settingsBtn;
    private readonly Border _dropIndicator;
    private readonly Border _heightGrip;
    private readonly Border _heightLine;

    private IReadOnlyList<ListColumnState> _columns = Array.Empty<ListColumnState>();
    private string _sortColumn = "";
    private bool _sortDesc;

    private readonly List<(string Id, bool Pinned, Border Cell)> _cellBounds = new();

    // 調寬狀態
    private string? _resizeColId;
    private double _resizeStartX;
    private double _resizeStartW;
    private UIElement? _resizeCaptureEl;

    // 標題列調高狀態
    private bool _resizingHeight;
    private double _heightStartY;
    private double _heightStartH;

    // 換序拖曳狀態
    private string? _dragColId;
    private bool _dragColPinned;
    private Point _dragStartPt;
    private bool _isDraggingCol;
    private string? _dropTargetId;
    private bool _dropInsertAfter;
    private UIElement? _dragCaptureEl;

    public event Action<string, double>? ColumnResizing;
    public event Action? ColumnResized;
    public event Action<string, string, bool>? ColumnMoved;
    public event Action<string>? ColumnVisibilityToggled;
    public event Action<string>? ColumnPinToggled;
    public event Action? ColumnResetRequested;
    public event Action<string>? ColumnSortClicked;
    public event Action<double>? HeaderHeightChanging;
    public event Action? HeaderHeightChanged;

    public AssetListHeader()
    {
        Height = 28;
        SnapsToDevicePixels = true;

        var outerBorder = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        outerBorder.SetResourceReference(Border.BackgroundProperty, "ToolbarBg");
        outerBorder.SetResourceReference(Border.BorderBrushProperty, "Divider");

        _rootGrid = new Grid();
        _rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _scrollPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 28, 0)
        };

        _scrollViewer = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false,
            Focusable = false,
            Content = _scrollPanel
        };
        Grid.SetColumn(_scrollViewer, 1);

        _pinnedPanel = new StackPanel { Orientation = Orientation.Horizontal };
        _pinnedHost = new Border
        {
            BorderThickness = new Thickness(0),
            Child = _pinnedPanel
        };
        _pinnedHost.SetResourceReference(Border.BackgroundProperty, "PanelBg");
        Grid.SetColumn(_pinnedHost, 0);

        _rootGrid.Children.Add(_scrollViewer);
        _rootGrid.Children.Add(_pinnedHost);

        // 右上角「欄位設定」小齒輪按鈕（點開與右鍵選單相同的顯示/隱藏選單）
        var gearIcon = new TextBlock
        {
            Text = "\uE713",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        gearIcon.SetResourceReference(TextBlock.FontSizeProperty, "FontCardMeta");
        gearIcon.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");

        _settingsBtn = new Border
        {
            Width = 26,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(0, 1, 0, 3),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            ToolTip = Lang.T("显示/隐藏与自定义列表字段"),
            Child = gearIcon
        };
        _settingsBtn.SetResourceReference(Border.CornerRadiusProperty, "R6");
        System.Windows.Automation.AutomationProperties.SetName(_settingsBtn, Lang.T("列表字段设置"));
        _settingsBtn.MouseEnter += (_, _) => _settingsBtn.SetResourceReference(Border.BackgroundProperty, "HoverBg");
        _settingsBtn.MouseLeave += (_, _) => _settingsBtn.Background = Brushes.Transparent;
        _settingsBtn.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            OpenColumnMenu(null, _settingsBtn, PlacementMode.Bottom);
        };
        Grid.SetColumn(_settingsBtn, 1);
        _rootGrid.Children.Add(_settingsBtn);

        // 拖曳換序插入位置指示線（靠 Canvas/Overlay Grid 呈現）
        _dropIndicator = new Border
        {
            Width = 2,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _dropIndicator.SetResourceReference(Border.BackgroundProperty, "Accent");
        Grid.SetColumnSpan(_dropIndicator, 2);
        _rootGrid.Children.Add(_dropIndicator);

        // 底邊高度調整手柄（上下拖曳調整標題列高度，雙擊還原 28px）
        _heightLine = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _heightLine.SetResourceReference(Border.BackgroundProperty, "Accent");

        _heightGrip = new Border
        {
            Height = 4,
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = Brushes.Transparent,
            Cursor = Cursors.SizeNS,
            ToolTip = Lang.T("拖动调整标题栏高度，双击恢复默认"),
            Child = _heightLine
        };
        _heightGrip.MouseEnter += (_, _) => _heightLine.Visibility = Visibility.Visible;
        _heightGrip.MouseLeave += (_, _) => { if (!_resizingHeight) _heightLine.Visibility = Visibility.Collapsed; };
        _heightGrip.MouseLeftButtonDown += OnHeightGripDown;
        _heightGrip.MouseMove += OnHeightGripMove;
        _heightGrip.MouseLeftButtonUp += OnHeightGripUp;
        _heightGrip.LostMouseCapture += OnHeightGripLostCapture;
        Grid.SetColumnSpan(_heightGrip, 2);
        _rootGrid.Children.Add(_heightGrip);

        outerBorder.Child = _rootGrid;
        Content = outerBorder;
    }

    public void SetHeaderHeight(double height)
    {
        double clamped = double.IsFinite(height) ? Math.Clamp(Math.Round(height), 20, 56) : 28;
        Height = clamped;
    }

    public void SetHorizontalOffset(double offset)
    {
        if (Math.Abs(_scrollViewer.HorizontalOffset - offset) > 0.1)
            _scrollViewer.ScrollToHorizontalOffset(offset);
    }

    public void Refresh(IReadOnlyList<ListColumnState> cols, string sortColumn, bool sortDesc)
    {
        _columns = cols;
        _sortColumn = sortColumn ?? "";
        _sortDesc = sortDesc;

        _pinnedPanel.Children.Clear();
        _scrollPanel.Children.Clear();
        _cellBounds.Clear();

        bool hasPinned = cols.Any(c => c.Visible && c.Pinned);
        _pinnedHost.Visibility = hasPinned ? Visibility.Visible : Visibility.Collapsed;

        foreach (var col in cols)
        {
            if (!col.Visible) continue;
            var meta = ListColumns.MetaOf(col.Id);
            if (meta is null) continue;

            var cell = BuildHeaderCell(col, meta);
            _cellBounds.Add((col.Id, col.Pinned, cell));

            if (col.Pinned) _pinnedPanel.Children.Add(cell);
            else _scrollPanel.Children.Add(cell);
        }
    }

    private Border BuildHeaderCell(ListColumnState col, ListColumnMeta meta)
    {
        var cell = new Border
        {
            Width = col.Width,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Cursor = Cursors.Hand,
            Tag = col.Id
        };
        cell.SetResourceReference(Border.BorderBrushProperty, "Divider");
        System.Windows.Automation.AutomationProperties.SetName(cell, Lang.T(meta.Title));

        cell.MouseEnter += (_, _) => cell.SetResourceReference(Border.BackgroundProperty, "HoverBg");
        cell.MouseLeave += (_, _) => cell.Background = Brushes.Transparent;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });

        var contentStack = new Grid { Margin = new Thickness(8, 0, 4, 0) };
        contentStack.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        contentStack.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        contentStack.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 已釘選圖釘（點擊直接取消釘選）
        if (col.Pinned)
        {
            var pinIcon = new TextBlock
            {
                Text = "\uE718",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
                Cursor = Cursors.Hand,
                ToolTip = Lang.T("点击取消钉选此栏")
            };
            pinIcon.SetResourceReference(TextBlock.FontSizeProperty, "FontCardMeta");
            pinIcon.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            pinIcon.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                ColumnPinToggled?.Invoke(col.Id);
            };
            Grid.SetColumn(pinIcon, 0);
            contentStack.Children.Add(pinIcon);
        }

        bool isSorted = string.Equals(_sortColumn, col.Id, StringComparison.OrdinalIgnoreCase);

        var titleTb = new TextBlock
        {
            Text = Lang.T(meta.Title),
            ToolTip = Lang.T(meta.Title),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = meta.AlignRight ? HorizontalAlignment.Right : HorizontalAlignment.Left
        };
        titleTb.SetResourceReference(TextBlock.FontSizeProperty, "FontCardMeta");
        titleTb.SetResourceReference(TextBlock.ForegroundProperty, isSorted ? "Accent" : "TextSecondary");
        if (isSorted) titleTb.FontWeight = FontWeights.SemiBold;
        Grid.SetColumn(titleTb, 1);
        contentStack.Children.Add(titleTb);

        if (isSorted)
        {
            var arrow = new TextBlock
            {
                Text = _sortDesc ? " ▼" : " ▲",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 0, 0)
            };
            arrow.SetResourceReference(TextBlock.FontSizeProperty, "FontCardMeta");
            arrow.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            Grid.SetColumn(arrow, 2);
            contentStack.Children.Add(arrow);
        }

        Grid.SetColumn(contentStack, 0);
        grid.Children.Add(contentStack);

        // 右側 6px 寬度調整手柄
        var grip = new Border
        {
            Background = Brushes.Transparent,
            Cursor = Cursors.SizeWE,
            ToolTip = Lang.T("拖动调整列宽，双击恢复默认")
        };
        grip.MouseLeftButtonDown += (s, e) => OnGripDown(col.Id, meta, s as UIElement, e);
        grip.MouseMove += OnGripMove;
        grip.MouseLeftButtonUp += OnGripUp;
        grip.LostMouseCapture += OnGripLostCapture;
        Grid.SetColumn(grip, 1);
        grid.Children.Add(grip);

        cell.Child = grid;

        // 標題本體事件：換序拖曳／點擊排序／右鍵選單
        cell.MouseLeftButtonDown += (s, e) => OnCellDown(col.Id, col.Pinned, s as UIElement, e);
        cell.MouseMove += OnCellMove;
        cell.MouseLeftButtonUp += (s, e) => OnCellUp(meta, e);
        cell.LostMouseCapture += OnCellLostCapture;
        cell.MouseRightButtonDown += (_, e) =>
        {
            e.Handled = true;
            OpenColumnMenu(col.Id, cell, PlacementMode.MousePoint);
        };

        return cell;
    }

    // ── 調整欄寬 ─────────────────────────────────────────────
    private void OnGripDown(string colId, ListColumnMeta meta, UIElement? grip, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            ColumnResizing?.Invoke(colId, meta.DefaultWidth);
            ColumnResized?.Invoke();
            return;
        }

        var current = _columns.FirstOrDefault(c => string.Equals(c.Id, colId, StringComparison.OrdinalIgnoreCase));
        if (current is null) return;

        _resizeColId = colId;
        _resizeStartX = e.GetPosition(this).X;
        _resizeStartW = current.Width;
        _resizeCaptureEl = grip;
        grip?.CaptureMouse();
    }

    private void OnGripMove(object sender, MouseEventArgs e)
    {
        if (_resizeColId is null) return;
        var meta = ListColumns.MetaOf(_resizeColId);
        if (meta is null) return;

        double dx = e.GetPosition(this).X - _resizeStartX;
        double w = Math.Max(ListColumns.MinAnyColumnWidth, Math.Round(_resizeStartW + dx));

        // 即時調整標題格寬度（不整條重建，避免失去滑鼠捕獲）
        var entry = _cellBounds.FirstOrDefault(b => string.Equals(b.Id, _resizeColId, StringComparison.OrdinalIgnoreCase));
        if (entry.Cell is not null && Math.Abs(entry.Cell.Width - w) >= 0.5)
            entry.Cell.Width = w;

        ColumnResizing?.Invoke(_resizeColId, w);
    }

    // ── 調整標題列高度 ────────────────────────────────────────
    private void OnHeightGripDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            SetHeaderHeight(28);
            HeaderHeightChanging?.Invoke(28);
            HeaderHeightChanged?.Invoke();
            return;
        }

        IInputElement rel = Window.GetWindow(this) ?? (IInputElement)this;
        _resizingHeight = true;
        _heightStartY = e.GetPosition(rel).Y;
        _heightStartH = double.IsNaN(Height) ? ActualHeight : Height;
        _heightLine.Visibility = Visibility.Visible;
        _heightGrip.CaptureMouse();
    }

    private void OnHeightGripMove(object sender, MouseEventArgs e)
    {
        if (!_resizingHeight) return;
        IInputElement rel = Window.GetWindow(this) ?? (IInputElement)this;
        double dy = e.GetPosition(rel).Y - _heightStartY;
        double h = Math.Clamp(Math.Round(_heightStartH + dy), 20, 56);
        SetHeaderHeight(h);
        HeaderHeightChanging?.Invoke(h);
    }

    private void OnHeightGripUp(object sender, MouseButtonEventArgs e)
    {
        if (!_resizingHeight) return;
        e.Handled = true;
        _resizingHeight = false;
        _heightLine.Visibility = Visibility.Collapsed;
        try { _heightGrip.ReleaseMouseCapture(); } catch { }
        HeaderHeightChanged?.Invoke();
    }

    private void OnHeightGripLostCapture(object sender, MouseEventArgs e)
    {
        if (!_resizingHeight) return;
        _resizingHeight = false;
        _heightLine.Visibility = Visibility.Collapsed;
        HeaderHeightChanged?.Invoke();
    }

    private void OnGripUp(object sender, MouseButtonEventArgs e)
    {
        if (_resizeColId is null) return;
        e.Handled = true;
        _resizeColId = null;
        try { _resizeCaptureEl?.ReleaseMouseCapture(); } catch { }
        _resizeCaptureEl = null;
        ColumnResized?.Invoke();
    }

    private void OnGripLostCapture(object sender, MouseEventArgs e)
    {
        if (_resizeColId is null) return;
        _resizeColId = null;
        _resizeCaptureEl = null;
        ColumnResized?.Invoke();
    }

    // ── 左右拖曳換序 & 點擊排序 ─────────────────────────────
    private void OnCellDown(string colId, bool pinned, UIElement? cell, MouseButtonEventArgs e)
    {
        if (_resizeColId is not null) return;
        e.Handled = true;
        _dragColId = colId;
        _dragColPinned = pinned;
        _dragStartPt = e.GetPosition(this);
        _isDraggingCol = false;
        _dropTargetId = null;
        _dragCaptureEl = cell;
        cell?.CaptureMouse();
    }

    private void OnCellMove(object sender, MouseEventArgs e)
    {
        if (_dragColId is null) return;
        var pos = e.GetPosition(this);

        if (!_isDraggingCol)
        {
            if (Math.Abs(pos.X - _dragStartPt.X) < 6) return;
            _isDraggingCol = true;
        }

        // 在同一分區（同為釘選或同為非釘選）裡找最靠近滑鼠 X 的插入邊界
        double bestDist = double.MaxValue;
        string? bestId = null;
        bool bestAfter = false;
        double bestIndicatorX = 0;

        foreach (var (id, pinned, cell) in _cellBounds)
        {
            if (pinned != _dragColPinned) continue;
            Point origin;
            try { origin = cell.TransformToAncestor(this).Transform(new Point(0, 0)); }
            catch { continue; }

            double leftX = origin.X;
            double rightX = origin.X + cell.ActualWidth;

            double dl = Math.Abs(pos.X - leftX);
            if (dl < bestDist)
            {
                bestDist = dl;
                bestId = id;
                bestAfter = false;
                bestIndicatorX = leftX;
            }

            double dr = Math.Abs(pos.X - rightX);
            if (dr < bestDist)
            {
                bestDist = dr;
                bestId = id;
                bestAfter = true;
                bestIndicatorX = rightX;
            }
        }

        _dropTargetId = bestId;
        _dropInsertAfter = bestAfter;

        if (bestId is not null && !string.Equals(bestId, _dragColId, StringComparison.OrdinalIgnoreCase))
        {
            double clampedX = Math.Clamp(bestIndicatorX - 1, 0, Math.Max(0, ActualWidth - 2));
            _dropIndicator.Margin = new Thickness(clampedX, 0, 0, 0);
            _dropIndicator.Visibility = Visibility.Visible;
        }
        else
        {
            _dropIndicator.Visibility = Visibility.Collapsed;
        }
    }

    private void OnCellUp(ListColumnMeta meta, MouseButtonEventArgs e)
    {
        if (_dragColId is null) return;
        e.Handled = true;

        string srcId = _dragColId;
        bool wasDrag = _isDraggingCol;
        string? targetId = _dropTargetId;
        bool after = _dropInsertAfter;

        ResetDragState();

        if (wasDrag)
        {
            if (!string.IsNullOrEmpty(targetId) && !string.Equals(srcId, targetId, StringComparison.OrdinalIgnoreCase))
                ColumnMoved?.Invoke(srcId, targetId, after);
        }
        else if (meta.Sortable)
        {
            ColumnSortClicked?.Invoke(srcId);
        }
    }

    private void OnCellLostCapture(object sender, MouseEventArgs e) => ResetDragState();

    private void ResetDragState()
    {
        _dragColId = null;
        _isDraggingCol = false;
        _dropTargetId = null;
        _dropIndicator.Visibility = Visibility.Collapsed;
        try { _dragCaptureEl?.ReleaseMouseCapture(); } catch { }
        _dragCaptureEl = null;
    }

    // ── 右鍵／設定選單：釘選與顯示/隱藏欄位 ──────────────────
    private void OpenColumnMenu(string? targetColId, UIElement placementTarget, PlacementMode placement)
    {
        var menu = new ContextMenu();

        if (!string.IsNullOrEmpty(targetColId))
        {
            var col = _columns.FirstOrDefault(c => string.Equals(c.Id, targetColId, StringComparison.OrdinalIgnoreCase));
            var meta = ListColumns.MetaOf(targetColId);
            if (col is not null && meta is not null)
            {
                var pinItem = new MenuItem
                {
                    Header = col.Pinned
                        ? string.Format(Lang.T("取消钉选「{0}」"), Lang.T(meta.Title))
                        : string.Format(Lang.T("钉选「{0}」保持在最前"), Lang.T(meta.Title)),
                    IsChecked = col.Pinned
                };
                string idCopy = col.Id;
                pinItem.Click += (_, _) => ColumnPinToggled?.Invoke(idCopy);
                menu.Items.Add(pinItem);
                menu.Items.Add(new Separator());
            }
        }

        int visibleCount = _columns.Count(c => c.Visible);
        foreach (var col in _columns)
        {
            var meta = ListColumns.MetaOf(col.Id);
            if (meta is null) continue;

            string idCopy = col.Id;
            var item = new MenuItem
            {
                Header = Lang.T(meta.Title) + (col.Pinned ? "  " + Lang.T("（已钉选）") : ""),
                IsCheckable = true,
                IsChecked = col.Visible,
                IsEnabled = !col.Visible || visibleCount > 1
            };
            item.Click += (_, _) => ColumnVisibilityToggled?.Invoke(idCopy);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var resetItem = new MenuItem { Header = Lang.T("重设为默认字段") };
        resetItem.Click += (_, _) => ColumnResetRequested?.Invoke();
        menu.Items.Add(resetItem);

        menu.PlacementTarget = placementTarget;
        menu.Placement = placement;
        menu.IsOpen = true;
    }
}
