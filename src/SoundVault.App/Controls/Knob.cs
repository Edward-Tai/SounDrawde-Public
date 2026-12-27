using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SoundVault.App.Services;

namespace SoundVault.App.Controls;

/// <summary>
/// 通用旋钮（DAW 风格）：
///  · 上下拖 = 改值（按住 Shift 精调 = ×0.2 灵敏度）
///  · 滚轮 = 步进；双击 / 右键 = 回默认值
///  · 支持对数刻度（频率类），显示串由外部给（带单位）
/// 交互约定：拖动过程中只回调 <see cref="LiveChanged"/>（不重渲），松手才回调 <see cref="Committed"/>。
/// </summary>
public sealed class Knob : FrameworkElement
{
    private static readonly Typeface LabelFace = new("Microsoft YaHei UI");
    private static readonly Typeface ValueFace = new("Segoe UI");

    private double _value;
    private bool _dragging;
    private Point _start;
    private double _startValue;
    private double _startNorm;         // 按下那一刻的归一化位置（关键：否则会累加，越拖越远）

    /// <summary>全局灵敏度（每像素占满量程的比例）。设置里可调；Shift 精调 = ×0.25。</summary>
    public static double GlobalSensitivity = 0.0012;

    public double Minimum { get; set; }
    public double Maximum { get; set; } = 1;
    public double Step { get; set; }
    public double Default { get; set; }
    public bool LogScale { get; set; }
    public string Label { get; set; } = "";
    public string Text { get; set; } = "";

    /// <summary>只允许整数（音高"整半音"锁）。拖动中途就吸附，不是松手才取整。</summary>
    public bool IntegerOnly { get; set; }

    public double Value
    {
        get => _value;
        set { _value = Math.Clamp(value, Minimum, Maximum); InvalidateVisual(); }
    }

    /// <summary>拖动中（不触发重渲）。</summary>
    public Action<double>? LiveChanged { get; set; }

    /// <summary>松手 / 滚轮 / 复位（触发重渲 + 存盘）。</summary>
    public Action<double>? Committed { get; set; }

    public Knob()
    {
        Width = 62;
        Height = 78;          // 名称 11 + 圆 + 数值 13，留出上下间距
        Cursor = Cursors.SizeNS;
        Focusable = false;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;

        // 三行布局：名称（顶）/ 圆（中）/ 数值（底），三者不重叠
        const double labelH = 12;
        const double valueH = 14;

        double dialSpace = h - labelH - valueH;
        double size = Math.Min(w - 8, dialSpace);
        if (size < 12) return;

        double cx = w / 2;
        double r = size / 2;
        double cy = labelH + r;

        var track = GraphBrush.Get(this, "PanelBorder", Palette.Neutral);
        var accent = GraphBrush.Get(this, "Accent", Palette.Neutral);
        var fill = GraphBrush.Get(this, "CardBg", Palette.Neutral);
        var text = GraphBrush.Get(this, "TextSecondary", Palette.Neutral);

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // 底盘
        var trackPen = new Pen(track, 1);
        trackPen.Freeze();
        dc.DrawEllipse(fill, trackPen, new Point(cx, cy), r - 1, r - 1);

        // 弧：从 -135° 到 +135°
        double t = Normalized();
        double startA = -135, endA = 135;
        double valueA = startA + (endA - startA) * t;

        var arcPen = new Pen(track, 2.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        arcPen.Freeze();
        dc.DrawGeometry(null, arcPen, Arc(cx, cy, r - 1, startA, endA));

        var valPen = new Pen(accent, 2.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        valPen.Freeze();
        dc.DrawGeometry(null, valPen, Arc(cx, cy, r - 1, startA, valueA));

        // 指针
        double rad = valueA * Math.PI / 180;
        var p1 = new Point(cx + Math.Sin(rad) * (r * 0.25), cy - Math.Cos(rad) * (r * 0.25));
        var p2 = new Point(cx + Math.Sin(rad) * (r * 0.78), cy - Math.Cos(rad) * (r * 0.78));
        var needlePen = new Pen(accent, 2);
        needlePen.Freeze();
        dc.DrawLine(needlePen, p1, p2);

        // 名称（顶行，普通亮度的浅灰）
        var label = new FormattedText(Label, System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, LabelFace, 9, text, dpi);
        dc.DrawText(label, new Point((w - label.Width) / 2, 0));

        // 数值（底行，强调色，居中）
        var val = new FormattedText(Text, System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, ValueFace, 9.5, accent, dpi);
        dc.DrawText(val, new Point((w - val.Width) / 2, h - val.Height));
    }

    private StreamGeometry Arc(double cx, double cy, double r, double fromDeg, double toDeg)
    {
        var geo = new StreamGeometry();
        using var ctx = geo.Open();

        bool large = Math.Abs(toDeg - fromDeg) > 180;

        var a = fromDeg * Math.PI / 180;
        var b = toDeg * Math.PI / 180;

        ctx.BeginFigure(new Point(cx + Math.Sin(a) * r, cy - Math.Cos(a) * r), false, false);
        ctx.ArcTo(new Point(cx + Math.Sin(b) * r, cy - Math.Cos(b) * r),
            new Size(r, r), 0, large, SweepDirection.Clockwise, true, false);

        geo.Freeze();
        return geo;
    }

    private double Normalized()
    {
        double span = Maximum - Minimum;

        if (LogScale && Minimum > 0)
        {
            double lo = Math.Log10(Minimum), hi = Math.Log10(Maximum);
            double v = Math.Log10(Math.Max(Minimum, Value));
            return Math.Clamp((v - lo) / Math.Max(1e-9, hi - lo), 0, 1);
        }

        return span <= 0 ? 0 : Math.Clamp((Value - Minimum) / span, 0, 1);
    }

    private double FromNormalized(double t)
    {
        t = Math.Clamp(t, 0, 1);

        if (LogScale && Minimum > 0)
        {
            double lo = Math.Log10(Minimum), hi = Math.Log10(Maximum);
            return Math.Pow(10, lo + t * (hi - lo));
        }

        return Minimum + t * (Maximum - Minimum);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);

        if (e.ClickCount >= 2)
        {
            Value = Default;
            Committed?.Invoke(Value);
            e.Handled = true;
            return;
        }

        _dragging = true;
        _start = e.GetPosition(this);
        _startValue = Value;
        _startNorm = Normalized();
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (!_dragging) return;

        var p = e.GetPosition(this);
        double dy = _start.Y - p.Y;

        bool fine = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        // 每像素占满量程的比例。owner 反馈原来太快（0.006 → 一像素 0.6% 量程），
        // 现在普通 0.22%、Shift 精调 0.06%
        double sensitivity = GlobalSensitivity * (fine ? 0.25 : 1.0);

        double next = FromNormalized(_startNorm + dy * sensitivity);

        if (IntegerOnly) next = Math.Round(next);
        else if (Step > 0) next = Math.Round(next / Step) * Step;

        Value = next;
        LiveChanged?.Invoke(Value);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        if (_dragging)
        {
            _dragging = false;
            ReleaseMouseCapture();
            Committed?.Invoke(Value);
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (!_dragging) return;
        _dragging = false;
        Committed?.Invoke(Value);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);

        double step = Step > 0 ? Step : (Maximum - Minimum) / 50.0;
        Value = Value + (e.Delta > 0 ? step : -step);

        if (Step > 0) Value = Math.Round(Value / Step) * Step;

        Committed?.Invoke(Value);
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);

        Value = Default;
        Committed?.Invoke(Value);
        e.Handled = true;
    }
}
