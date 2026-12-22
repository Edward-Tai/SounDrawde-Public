using System;
using System.Windows;
using System.Windows.Media;

namespace SoundVault.App.Controls;

/// <summary>
/// 页签条：底部分界线 + 选中页签的三条边，一次画出来（v1.0.4）。
///
/// 为什么不拿若干 Border 拼：拼出来的会在页签间距处留缝、接缝处还会出现重线，
/// 字距一变就散。这里用一段连续的几何一次画完 —— 底线在选中项的位置断开，
/// 边框和底线在同一个端点上收口，永远不可能错位。
///
/// 用法：铺在页签按钮上方/下方（IsHitTestVisible=False），由宿主把选中项的位置喂进来；
/// 位置用 <see cref="ActiveLeft"/> / <see cref="ActiveWidth"/>（相对本元素的坐标）。
/// </summary>
public sealed class TabStripLine : FrameworkElement
{
    public static readonly DependencyProperty LineBrushProperty = DependencyProperty.Register(
        nameof(LineBrush), typeof(Brush), typeof(TabStripLine),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ActiveLeftProperty = DependencyProperty.Register(
        nameof(ActiveLeft), typeof(double), typeof(TabStripLine),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ActiveWidthProperty = DependencyProperty.Register(
        nameof(ActiveWidth), typeof(double), typeof(TabStripLine),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowActiveBoxProperty = DependencyProperty.Register(
        nameof(ShowActiveBox), typeof(bool), typeof(TabStripLine),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius), typeof(double), typeof(TabStripLine),
        new FrameworkPropertyMetadata(6.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>线的颜色（和边框同一个颜色就用同一个刷子）。</summary>
    public Brush LineBrush
    {
        get => (Brush)GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    public static readonly DependencyProperty GapOnlyProperty = DependencyProperty.Register(
        nameof(GapOnly), typeof(bool), typeof(TabStripLine),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>只把底线断开、不画三边框（页签自己已经有边框时用这个，避免重线）。</summary>
    public bool GapOnly
    {
        get => (bool)GetValue(GapOnlyProperty);
        set => SetValue(GapOnlyProperty, value);
    }

    /// <summary>选中页签的左边（相对本元素）。</summary>
    public double ActiveLeft
    {
        get => (double)GetValue(ActiveLeftProperty);
        set => SetValue(ActiveLeftProperty, value);
    }

    /// <summary>选中页签的宽度。</summary>
    public double ActiveWidth
    {
        get => (double)GetValue(ActiveWidthProperty);
        set => SetValue(ActiveWidthProperty, value);
    }

    /// <summary>是否给选中项画三边框（没有选中项/被隐藏时关掉，就只剩一条通线）。</summary>
    public bool ShowActiveBox
    {
        get => (bool)GetValue(ShowActiveBoxProperty);
        set => SetValue(ShowActiveBoxProperty, value);
    }

    /// <summary>选中项框的圆角（只圆上面两个角）。</summary>
    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0 || LineBrush is null) return;

        var pen = new Pen(LineBrush, 1);
        pen.Freeze();

        double y = h - 0.5;                                  // 1px 线压在像素中心，不会糊成 2px
        double x0 = Math.Max(0.5, ActiveLeft);
        double x1 = Math.Min(w - 0.5, ActiveLeft + ActiveWidth);

        bool box = ShowActiveBox && ActiveWidth > 1 && x1 > x0;
        bool gap = (ShowActiveBox || GapOnly) && ActiveWidth > 1 && x1 > x0;

        if (!gap)
        {
            dc.DrawLine(pen, new Point(0, y), new Point(w, y));
            return;
        }

        // ① 底线：选中项左边一段 + 右边一段，中间留空
        if (x0 > 0.5) dc.DrawLine(pen, new Point(0, y), new Point(x0, y));
        if (x1 < w - 0.5) dc.DrawLine(pen, new Point(x1, y), new Point(w, y));

        if (!box) return;     // 只断开、不画框

        // ② 选中项的三条边：从左下角上来、绕过两个上圆角、再下去，底部不封口
        double r = Math.Max(0, Math.Min(CornerRadius, (x1 - x0) / 2));

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(x0, y), false, false);
            ctx.LineTo(new Point(x0, 0.5 + r), true, false);
            if (r > 0.01)
                ctx.ArcTo(new Point(x0 + r, 0.5), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
            ctx.LineTo(new Point(x1 - r, 0.5), true, false);
            if (r > 0.01)
                ctx.ArcTo(new Point(x1, 0.5 + r), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
            ctx.LineTo(new Point(x1, y), true, false);
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }
}
