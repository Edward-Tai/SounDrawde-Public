using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SoundVault.App.Controls;

/// <summary>
/// 拖动效果卡片时跟着鼠标走的"影子卡片"。
///
/// 做法：在窗口自己的覆盖层（`DragLayer`，一个 Canvas）里放一块 <see cref="Rectangle"/>，
/// 用 `VisualBrush` 实时镜像源卡片，再用 `Canvas.Left/Top` 定位。
///
/// 为什么不用位图快照：`RenderTargetBitmap.Render()` 在元素被 ScrollViewer 部分裁剪、
/// 或还没完整布局时可能拍出空白图（表现就是"第一张能看见、后面的看不见"）。
/// `VisualBrush` 是实时绘制的，不存在这种时机问题。
/// 为什么不用 Popup：Popup 是独立窗口，透明 + 阴影 + 某些显卡/DPI 下会整块不渲染。
/// </summary>
public sealed class CardGhost : IDisposable
{
    private readonly Canvas? _layer;
    private readonly Border _box;
    private readonly double _width;
    private readonly double _height;

    public CardGhost(FrameworkElement source, Canvas? layer)
    {
        _width = Math.Max(40, source.ActualWidth);
        _height = Math.Max(30, source.ActualHeight);

        var mirror = new Rectangle
        {
            Width = _width,
            Height = _height,
            Fill = new VisualBrush(source)
            {
                Stretch = Stretch.Fill,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top
            },
            IsHitTestVisible = false
        };

        // 给影子一个细描边：即使镜像是空的，也能看出"这里有一张卡片在跟手"
        _box = new Border
        {
            Width = _width,
            Height = _height,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            Child = mirror
        };

        try { _box.SetResourceReference(Border.BorderBrushProperty, "AccentBorder"); } catch { }
        try { _box.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.45 }; } catch { }

        _layer = layer;

        if (_layer is not null)
        {
            _layer.Children.Add(_box);
            _layer.Visibility = Visibility.Visible;
        }

        Services.Log.Info("拖拽影子",
            $"_layer={(_layer is null ? "缺失" : "ok")} 源={source.GetType().Name} 尺寸={_width:0}x{_height:0}");
    }

    public void Show(Point windowPoint) => Move(windowPoint);

    /// <summary>windowPoint = 相对窗口客户区的点。</summary>
    public void Move(Point windowPoint)
    {
        try
        {
            if (_layer is null) return;

            Canvas.SetLeft(_box, windowPoint.X - _width / 2);
            Canvas.SetTop(_box, windowPoint.Y - 12);
        }
        catch { }
    }

    public void Dispose()
    {
        try
        {
            if (_layer is null) return;

            Services.Log.Info("拖拽影子", $"dispose 移除 剩余={_layer.Children.Count}");
            _layer.Children.Remove(_box);
            if (_layer.Children.Count == 0) _layer.Visibility = Visibility.Collapsed;
        }
        catch { }
    }
}
