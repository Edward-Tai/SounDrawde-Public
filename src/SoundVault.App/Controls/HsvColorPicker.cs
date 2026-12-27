using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SoundVault.App.Services;

namespace SoundVault.App.Controls;

/// <summary>
/// 主題色 HSV 視覺化調色盤：
/// - 上方 2D 飽和度 × 明度方塊（點擊／拖曳即時取色）
/// - 下方 360° 全彩光譜色相條（點擊／拖曳／滾輪 ±5° 微調）
/// 全部畫刷與畫筆凍結；低飽和度時保留原色相不跳回 0°；覆寫 OnLostMouseCapture 防卡死。
/// </summary>
public sealed class HsvColorPicker : FrameworkElement
{
    private const double HueBarHeight = 16.0;
    private const double Gap = 10.0;
    private const double SvRadius = 8.0;
    private const double HueRadius = 6.0;
    private const double CursorRadius = 6.5;

    private static readonly LinearGradientBrush HueBrush = CreateHueBrush();
    private static readonly LinearGradientBrush WhiteOverlay = CreateWhiteOverlay();
    private static readonly LinearGradientBrush BlackOverlay = CreateBlackOverlay();
    private static readonly Pen CursorOuterPen = CreateOuterPen();
    private static readonly Pen CursorInnerPen = CreateInnerPen();
    private static readonly Pen ThumbDarkPen = CreateThumbDarkPen();

    private enum DragMode { None, Sv, Hue }

    private double _h = 199.0;
    private double _s = 0.77;
    private double _v = 0.97;
    private DragMode _dragMode = DragMode.None;

    public event Action<Color>? ColorChanged;
    public event Action<Color>? ColorCommitted;

    public Color SelectedColor => AccentTheme.FromHsv(_h, _s, _v);

    public HsvColorPicker()
    {
        ClipToBounds = true;
        Cursor = Cursors.Cross;
    }

    public void SetColor(Color c)
    {
        var (h, s, v) = AccentTheme.ToHsv(c);
        if (s > 0.001) _h = h;
        _s = s;
        _v = v;
        InvalidateVisual();
    }

    private double SvHeight(double totalH) => Math.Max(40.0, totalH - HueBarHeight - Gap);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 20 || h < HueBarHeight + Gap + 20) return;

        double svH = SvHeight(h);
        var borderBrush = GraphBrush.Get(this, "PanelBorder");
        var borderPen = new Pen(borderBrush, 1.0);
        if (borderPen.CanFreeze) borderPen.Freeze();

        // 1. 2D 飽和度 × 明度區
        var svRect = new Rect(0.5, 0.5, Math.Max(1, w - 1), Math.Max(1, svH - 1));
        var svClip = new RectangleGeometry(svRect, SvRadius, SvRadius);
        svClip.Freeze();

        var pureHue = new SolidColorBrush(AccentTheme.FromHsv(_h, 1.0, 1.0));
        pureHue.Freeze();

        dc.PushClip(svClip);
        dc.DrawRectangle(pureHue, null, svRect);
        dc.DrawRectangle(WhiteOverlay, null, svRect);
        dc.DrawRectangle(BlackOverlay, null, svRect);
        dc.Pop();
        dc.DrawRoundedRectangle(null, borderPen, svRect, SvRadius, SvRadius);

        // 取色點（黑白雙環）
        double cx = Math.Clamp(svRect.Left + _s * svRect.Width, svRect.Left, svRect.Right);
        double cy = Math.Clamp(svRect.Top + (1.0 - _v) * svRect.Height, svRect.Top, svRect.Bottom);
        dc.DrawEllipse(null, CursorOuterPen, new Point(cx, cy), CursorRadius, CursorRadius);
        dc.DrawEllipse(null, CursorInnerPen, new Point(cx, cy), CursorRadius - 1.0, CursorRadius - 1.0);

        // 2. 下方 360° 全彩光譜色相條
        double hueTop = svH + Gap;
        var hueRect = new Rect(0.5, hueTop + 0.5, Math.Max(1, w - 1), Math.Max(1, HueBarHeight - 1));
        var hueClip = new RectangleGeometry(hueRect, HueRadius, HueRadius);
        hueClip.Freeze();

        dc.PushClip(hueClip);
        dc.DrawRectangle(HueBrush, null, hueRect);
        dc.Pop();
        dc.DrawRoundedRectangle(null, borderPen, hueRect, HueRadius, HueRadius);

        // 色相滑塊圓點
        double thumbX = Math.Clamp(6.0 + (_h / 360.0) * Math.Max(1, w - 12.0), 6.0, Math.Max(6.0, w - 6.0));
        double thumbY = hueRect.Top + hueRect.Height * 0.5;
        dc.DrawEllipse(pureHue, CursorInnerPen, new Point(thumbX, thumbY), CursorRadius, CursorRadius);
        dc.DrawEllipse(null, ThumbDarkPen, new Point(thumbX, thumbY), CursorRadius + 0.5, CursorRadius + 0.5);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var p = e.GetPosition(this);
        double svH = SvHeight(ActualHeight);
        _dragMode = p.Y <= svH + Gap * 0.5 ? DragMode.Sv : DragMode.Hue;
        CaptureMouse();
        UpdateFromPoint(p);
        ColorChanged?.Invoke(SelectedColor);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragMode == DragMode.None || e.LeftButton != MouseButtonState.Pressed) return;
        UpdateFromPoint(e.GetPosition(this));
        ColorChanged?.Invoke(SelectedColor);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragMode == DragMode.None) return;
        FinishDrag();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_dragMode != DragMode.None) FinishDrag();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        var p = e.GetPosition(this);
        double svH = SvHeight(ActualHeight);
        if (p.Y < svH) return;

        double step = e.Delta > 0 ? -5.0 : 5.0;
        _h = (_h + step + 360.0) % 360.0;
        InvalidateVisual();
        var col = SelectedColor;
        ColorChanged?.Invoke(col);
        ColorCommitted?.Invoke(col);
        e.Handled = true;
    }

    private void UpdateFromPoint(Point p)
    {
        double w = Math.Max(1.0, ActualWidth);
        double svH = SvHeight(ActualHeight);

        if (_dragMode == DragMode.Sv)
        {
            _s = Math.Clamp(p.X / w, 0.0, 1.0);
            _v = Math.Clamp(1.0 - p.Y / svH, 0.0, 1.0);
        }
        else if (_dragMode == DragMode.Hue)
        {
            _h = Math.Clamp(p.X / w, 0.0, 1.0) * 360.0;
        }
        InvalidateVisual();
    }

    private void FinishDrag()
    {
        _dragMode = DragMode.None;
        if (IsMouseCaptured) ReleaseMouseCapture();
        ColorCommitted?.Invoke(SelectedColor);
    }

    private static LinearGradientBrush CreateHueBrush()
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
        for (int i = 0; i <= 6; i++)
            b.GradientStops.Add(new GradientStop(AccentTheme.FromHsv(i * 60.0, 1.0, 1.0), i / 6.0));
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush CreateWhiteOverlay()
    {
        var b = new LinearGradientBrush(Colors.White, Colors.Transparent, new Point(0, 0), new Point(1, 0));
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush CreateBlackOverlay()
    {
        var b = new LinearGradientBrush(Colors.Transparent, Colors.Black, new Point(0, 0), new Point(0, 1));
        b.Freeze();
        return b;
    }

    private static Pen CreateOuterPen()
    {
        var b = new SolidColorBrush(Colors.Black) { Opacity = 0.72 };
        b.Freeze();
        var p = new Pen(b, 2.4);
        p.Freeze();
        return p;
    }

    private static Pen CreateInnerPen()
    {
        var p = new Pen(Brushes.White, 1.8);
        p.Freeze();
        return p;
    }

    private static Pen CreateThumbDarkPen()
    {
        var b = new SolidColorBrush(Colors.Black) { Opacity = 0.72 };
        b.Freeze();
        var p = new Pen(b, 1.0);
        p.Freeze();
        return p;
    }
}
