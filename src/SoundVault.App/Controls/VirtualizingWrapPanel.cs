using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace SoundVault.App.Controls;

/// <summary>
/// 固定尺寸卡片的虚拟化换行面板：只创建"可见行 ± 缓冲行"的卡片。
/// 卡片尺寸一致（234×146），所以行列位置可以直接算出来，不需要测量所有子元素。
///
/// 必须放在 ListBox 里用（不是 ItemsControl）——只有 ListBox 的模板里带 ScrollViewer，
/// 本面板才会被挂成 IScrollInfo，滚动范围才正确。详见 MainWindow.xaml 的注释。
/// </summary>
public sealed class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    // 视口上下各多建一屏缓冲行，滚动时才不会露出空白
    private const int BufferRows = 1;

    private Size _extent;
    private Size _viewport;
    private Point _offset;
    private int _columns = 1;

    // 本次测量新生成的容器：只测量它们，不动已经量好的卡片（滚动时省一大半时间）
    private readonly List<UIElement> _newlyAdded = new();

    /// <summary>自愈开关：同一轮里只救一次，避免和布局互相触发死循环。</summary>
    private bool _selfHealed;
    private double _lastCellW = -1, _lastCellH = -1;

    /// <summary>当前视口最近一次布局实现的起始/结束索引（供按需加载可见波形使用）。</summary>
    public int FirstRealizedIndex { get; private set; }
    public int LastRealizedIndex { get; private set; } = -1;

    /// <summary>ItemsControl 的容器生成器（比 IItemContainerGenerator 多 IndexFromContainer）。</summary>
    private ItemContainerGenerator? Generator => ItemsControl.GetItemsOwner(this)?.ItemContainerGenerator;

    public static readonly DependencyProperty CellWidthProperty = DependencyProperty.Register(
        nameof(CellWidth), typeof(double), typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(234.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>整行模式（列表视图）：列数固定 1，格子宽度 = 视口宽度。</summary>
    public static readonly DependencyProperty FullRowModeProperty = DependencyProperty.Register(
        nameof(FullRowMode), typeof(bool), typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty CellHeightProperty = DependencyProperty.Register(
        nameof(CellHeight), typeof(double), typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(146.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double CellWidth
    {
        get => (double)GetValue(CellWidthProperty);
        set => SetValue(CellWidthProperty, value);
    }

    public bool FullRowMode
    {
        get => (bool)GetValue(FullRowModeProperty);
        set => SetValue(FullRowModeProperty, value);
    }

    private double _cellW = 234, _cellH = 162;

    public double CellHeight
    {
        get => (double)GetValue(CellHeightProperty);
        set => SetValue(CellHeightProperty, value);
    }

    // ── 布局 ────────────────────────────────────────────────
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);

        // 面板宽度变了（拖侧栏/详情栏）：立刻重算列数与格宽，别等下一次布局
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        int itemCount = owner?.Items.Count ?? 0;

        // 宽度/高度优先用「本次布局真正给的可用尺寸」。
        // 以前优先取 ScrollOwner.ViewportWidth —— 那是本面板自己回填进去的值（循环引用），
        // 窗口一变大（尤其最大化），它还是旧数字，于是列数被锁死、卡片只占左边一条，右边空一大片。
        double vw = availableSize.Width;
        if (double.IsInfinity(vw) || vw <= 0) vw = ActualWidth;
        if (double.IsInfinity(vw) || vw <= 0) vw = ScrollOwner?.ViewportWidth ?? 0;
        if (double.IsInfinity(vw) || vw <= 0) vw = CellWidth * 4;

        double vh = availableSize.Height;
        if (double.IsInfinity(vh) || vh <= 0) vh = ActualHeight;
        if (double.IsInfinity(vh) || vh <= 0) vh = ScrollOwner?.ViewportHeight ?? 0;
        if (double.IsInfinity(vh) || vh <= 0) vh = CellHeight * 4;

        double ch = Math.Max(1, CellHeight);

        // 列数按"最小卡宽"算，然后把剩余宽度平分给每列 —— 这样最后一行不会在右边留一条空档，
        // 窗口或左栏一变宽/变窄，卡片会重新撑满（v0.18.5）
        _columns = FullRowMode ? 1 : Math.Max(1, (int)Math.Floor(vw / Math.Max(1, CellWidth)));
        double cw = FullRowMode ? Math.Max(1, vw) : Math.Max(1, vw / _columns);
        _cellW = cw;
        _cellH = ch;

        int rows = itemCount == 0 ? 0 : (int)Math.Ceiling(itemCount / (double)_columns);
        UpdateScrollInfo(new Size(_columns * cw, rows * ch), new Size(vw, vh));

        if (Environment.GetEnvironmentVariable("SV_SCROLL_TRACE") == "1")
            Services.Log.Info("滚动", $"测量 items={itemCount} cols={_columns} rows={rows} extent={rows * ch:0} viewport={vh:0} offset={_offset.Y:0}");

        if (itemCount == 0 || !IsItemsHost)
        {
            FirstRealizedIndex = 0;
            LastRealizedIndex = -1;
            CleanupChildren(-1, -1);
            return new Size(vw, vh);
        }

        int firstRow = Math.Max(0, (int)Math.Floor(_offset.Y / ch) - BufferRows);
        int lastRow = (int)Math.Ceiling((_offset.Y + vh) / ch) + BufferRows;
        int firstIndex = firstRow * _columns;
        int lastIndex = Math.Min(itemCount - 1, (lastRow + 1) * _columns - 1);
        if (firstIndex > itemCount - 1) firstIndex = Math.Max(0, (itemCount - 1) / _columns * _columns);

        _newlyAdded.Clear();
        GenerateRange(firstIndex, lastIndex);

        // v1.0.4 自愈：有条目却一个容器都没生成 = 界面会一片空白（用户反馈过「22 个音效但列表空的」）。
        // 这种情况把位移归零、再排一次，同时把现场数字记进日志方便追。
        if (InternalChildren.Count == 0 && itemCount > 0 && !_selfHealed)
        {
            _selfHealed = true;
            Services.Log.Warn("列表",
                $"有条目却没生成卡片，已自愈：items={itemCount} cols={_columns} rows={rows} " +
                $"vw={vw:0} vh={vh:0} ch={ch:0} offset={_offset.Y:0} first={firstIndex} last={lastIndex} " +
                $"extent={_extent.Height:0} viewport={_viewport.Height:0} actual={ActualWidth:0}x{ActualHeight:0}");

            _offset.Y = 0;
            firstIndex = 0;
            lastIndex = Math.Min(itemCount - 1, _columns * Math.Max(1, (int)Math.Ceiling(vh / ch)) + _columns * BufferRows - 1);
            GenerateRange(firstIndex, lastIndex);
            ScrollOwner?.InvalidateScrollInfo();
        }
        else if (InternalChildren.Count > 0)
        {
            _selfHealed = false;      // 正常了就把开关复位，下次出问题还能再救一次
        }

        bool sizeChanged = Math.Abs(_lastCellW - cw) > 0.01 || Math.Abs(_lastCellH - ch) > 0.01;
        if (sizeChanged)
        {
            _lastCellW = cw;
            _lastCellH = ch;
            foreach (UIElement child in InternalChildren)
                child.Measure(new Size(cw, ch));
        }
        else
        {
            foreach (var child in _newlyAdded)
                child.Measure(new Size(cw, ch));
        }

        return new Size(vw, vh);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (!IsItemsHost) return finalSize;

        double cw = _cellW;
        double ch = _cellH;

        foreach (UIElement child in InternalChildren)
        {
            int index = Generator!.IndexFromContainer(child);
            if (index < 0) continue;
            child.Arrange(new Rect(index % _columns * cw - _offset.X, index / _columns * ch - _offset.Y, cw, ch));
        }
        return finalSize;
    }

    /// <summary>按需生成容器：只保留 [first, last] 区间内的卡片。</summary>
    private void GenerateRange(int firstIndex, int lastIndex)
    {
        FirstRealizedIndex = firstIndex;
        LastRealizedIndex = lastIndex;
        CleanupChildren(firstIndex, lastIndex);
        if (lastIndex < firstIndex) return;

        var generator = ItemContainerGenerator;
        var startPos = generator.GeneratorPositionFromIndex(firstIndex);
        int childIndex = startPos.Offset == 0 ? startPos.Index : startPos.Index + 1;
        if (childIndex < 0) childIndex = 0;

        using (generator.StartAt(startPos, GeneratorDirection.Forward, true))
        {
            for (int i = firstIndex; i <= lastIndex; i++, childIndex++)
            {
                bool isNew;
                var child = (UIElement)generator.GenerateNext(out isNew);
                if (!isNew) continue;

                if (childIndex >= InternalChildren.Count) AddInternalChild(child);
                else InsertInternalChild(childIndex, child);

                generator.PrepareItemContainer(child);
                _newlyAdded.Add(child);
            }
        }
    }

    private void CleanupChildren(int firstIndex, int lastIndex)
    {
        for (int i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var child = InternalChildren[i];
            int index = Generator!.IndexFromContainer(child);
            if (index < 0 || index < firstIndex || index > lastIndex)
            {
                var pos = ItemContainerGenerator.GeneratorPositionFromIndex(index);
                ItemContainerGenerator.Remove(pos, 1);
                RemoveInternalChildRange(i, 1);
            }
        }
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
            case NotifyCollectionChangedAction.Move:
                if (args.ItemUICount > 0)
                {
                    int start = args.Position.Index;
                    if (start >= 0 && start + args.ItemUICount <= InternalChildren.Count)
                        RemoveInternalChildRange(start, args.ItemUICount);
                }
                break;

            case NotifyCollectionChangedAction.Reset:
                // 列表整体替换（换文件夹 / 过滤）：容器全部作废，从头排
                RemoveInternalChildRange(0, InternalChildren.Count);
                _lastCellW = -1;
                _lastCellH = -1;

                // 偏移也要回零：否则会沿用上一个视图的滚动位置，
                // 内容变少时就出现"顶上半行 + 下面一大片空白"（v1.0.2 的坑）
                if (_offset.Y != 0)
                {
                    _offset.Y = 0;
                    _smooth?.SyncFromOutside(0);
                }
                break;
        }

        InvalidateMeasure();
    }

    // ── IScrollInfo ─────────────────────────────────────────
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; } = true;

    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => _offset.X;
    public double VerticalOffset => _offset.Y;

    public ScrollViewer? ScrollOwner { get; set; }

    private void UpdateScrollInfo(Size extent, Size viewport)
    {
        bool changed = Math.Abs(extent.Width - _extent.Width) > 0.5
                    || Math.Abs(extent.Height - _extent.Height) > 0.5
                    || Math.Abs(viewport.Width - _viewport.Width) > 0.5
                    || Math.Abs(viewport.Height - _viewport.Height) > 0.5;

        _extent = extent;
        _viewport = viewport;

        double maxY = Math.Max(0, _extent.Height - _viewport.Height);
        if (_offset.Y > maxY) { _offset.Y = maxY; changed = true; }
        if (_offset.Y < 0) { _offset.Y = 0; changed = true; }

        if (changed) ScrollOwner?.InvalidateScrollInfo();
    }

    public void LineUp() => SetVerticalOffset(_offset.Y - CellHeight / 3);
    public void LineDown() => SetVerticalOffset(_offset.Y + CellHeight / 3);
    public void LineLeft() => SetHorizontalOffset(_offset.X - CellWidth / 3);
    public void LineRight() => SetHorizontalOffset(_offset.X + CellWidth / 3);

    public void PageUp() => SetVerticalOffset(_offset.Y - _viewport.Height + CellHeight);
    public void PageDown() => SetVerticalOffset(_offset.Y + _viewport.Height - CellHeight);
    public void PageLeft() => SetHorizontalOffset(_offset.X - _viewport.Width);
    public void PageRight() => SetHorizontalOffset(_offset.X + _viewport.Width);

    public void MouseWheelUp() => Wheel(-CellHeight);
    public void MouseWheelDown() => Wheel(CellHeight);
    public void MouseWheelLeft() => SetHorizontalOffset(_offset.X - CellWidth);
    public void MouseWheelRight() => SetHorizontalOffset(_offset.X + CellWidth);

    public void SetHorizontalOffset(double offset) => SetVerticalOffset(_offset.Y);

    public void SetVerticalOffset(double offset)
    {
        double maxY = Math.Max(0, _extent.Height - _viewport.Height);
        double y = Math.Clamp(offset, 0, maxY);

        // 不是动画帧写的 → 说明是拖滚动条 / 程序滚动，动画让路
        if (!_selfScroll) _smooth?.SyncFromOutside(y);

        if (Math.Abs(y - _offset.Y) < 0.1) return;

        _offset.Y = y;
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    // ── 平滑滚动（P7）──────────────────────────────────────────────
    private Scroller? _smooth;
    private bool _selfScroll;

    private Scroller Smooth => _smooth ??=
        new Scroller(AnimatedApply, () => Math.Max(0, _extent.Height - _viewport.Height));

    private void Wheel(double delta)
    {
        if (Environment.GetEnvironmentVariable("SV_SCROLL_TRACE") == "1")
            Services.Log.Info("滚动", $"滚轮 delta={delta:0} cell={CellHeight:0} extent={_extent.Height:0} viewport={_viewport.Height:0} offset={_offset.Y:0}");
        // 兜底：面板刚切换到新内容时 extent 可能还是 0，先逼一次测量再滚
        if (_extent.Height <= 0)
        {
            InvalidateMeasure();
            UpdateLayout();
        }

        if (!SmoothScroll.Active)
        {
            SetVerticalOffset(_offset.Y + delta);
            return;
        }
        Smooth.Value = _offset.Y;
        Smooth.ScrollBy(delta);
    }

    /// <summary>动画帧里真正改偏移：不算"外部改动"，不去打断动画。</summary>
    private void AnimatedApply(double y)
    {
        double maxY = Math.Max(0, _extent.Height - _viewport.Height);
        double v = Math.Clamp(y, 0, maxY);
        if (Math.Abs(v - _offset.Y) < 0.05) return;

        _selfScroll = true;
        try
        {
            _offset.Y = v;
            // 必须 InvalidateMeasure：extent 是在 Measure 里算出来的，
            // 只 Arrange 的话 ScrollViewer 拿到的 extent 会一直是旧值（搜索页曾经是 0，滚不动）
            InvalidateMeasure();
            ScrollOwner?.InvalidateScrollInfo();
        }
        finally { _selfScroll = false; }
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        int index = IndexOfVisual(visual as DependencyObject);
        if (index < 0) return rectangle;

        double top = index / _columns * _cellH;
        double bottom = top + _cellH;

        if (top < _offset.Y) SetVerticalOffset(top);
        else if (bottom > _offset.Y + _viewport.Height) SetVerticalOffset(bottom - _viewport.Height);

        return new Rect(index % _columns * _cellW, top, _cellW, _cellH);
    }

    /// <summary>
    /// v1.0.4：把第 index 条滚进视野（ListBox.ScrollIntoView 最终走到这里）。
    ///
    /// 关键：虚拟化下面板只生成"看得见"的卡片，所以 IScrollInfo.MakeVisible 那条路对
    /// **还没生成**的卡片是无效的（拿不到视觉元素，IndexOfVisual 返回 -1，静默什么都不做）。
    /// 之前「Alt+← 回到上一个音效」只有右栏跟着变、中间列表不动，就是这个原因。
    /// 这里直接按索引和列数算出行位置再滚，不依赖卡片是否已经生成。
    /// </summary>
    protected override void BringIndexIntoView(int index)
    {
        if (index < 0) return;

        int cols = Math.Max(1, _columns);
        double ch = Math.Max(1, _cellH > 0 ? _cellH : CellHeight);

        // 还没测量过（列数/行高都是 0）：先逼一次布局再算
        if (_viewport.Height <= 0 || _extent.Height <= 0)
        {
            InvalidateMeasure();
            UpdateLayout();
            cols = Math.Max(1, _columns);
            ch = Math.Max(1, _cellH > 0 ? _cellH : CellHeight);
        }

        double top = index / cols * ch;
        double bottom = top + ch;

        if (top < _offset.Y) SetVerticalOffset(top);
        else if (bottom > _offset.Y + _viewport.Height) SetVerticalOffset(bottom - _viewport.Height);
    }

    private int IndexOfVisual(DependencyObject? d)
    {
        while (d is not null)
        {
            int i = Generator?.IndexFromContainer(d) ?? -1;
            if (i >= 0) return i;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : null;
        }
        return -1;
    }
}
