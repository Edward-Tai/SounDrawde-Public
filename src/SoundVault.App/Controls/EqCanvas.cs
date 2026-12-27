using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SoundVault.App.Audio.Effects;
using SoundVault.App.Services;

namespace SoundVault.App.Controls;

/// <summary>
/// 图形均衡（仿 FabFilter Pro-Q 的用法）：
///  · 曲线 = 五段响应叠加（低切 / 低架 / 峰值1 / 峰值2 / 高架 / 高切）
///  · 4 个圆点可拖：左右拖改频率、上下拖改增益；滚轮改 Q；双击把这一段增益归零
///  · 左右两条竖线是低切/高切截止频率，横向拖动即可
/// 坐标：横轴 20 Hz–20 kHz 对数，纵轴 ±18 dB。
/// </summary>
public sealed class EqCanvas : FrameworkElement
{
    private static readonly Typeface UiFace = new("Segoe UI");
    private static readonly DashStyle Dash23 = CreateFrozenDash(2, 3);
    private static readonly Pen NodeOutlinePen = CreateFrozenPen(Brushes.White, 1.2);

    private static DashStyle CreateFrozenDash(double a, double b)
    {
        var d = new DashStyle(new double[] { a, b }, 0);
        d.Freeze();
        return d;
    }

    private static Pen CreateFrozenPen(Brush b, double t)
    {
        var p = new Pen(b, t);
        p.Freeze();
        return p;
    }

    private EqEffect? _eq;
    private int _rate = 48000;

    private const double MinHz = 20;
    private const double MaxHz = 20000;
    private const double RangeDb = 18;

    private int _drag = -1;          // 0=低切手柄 1=低架 2=峰值1 3=峰值2 4=高架 5=高切手柄

    /// <summary>参数或曲线变化后通知外面（保存 + 重渲试听）。</summary>
    public event Action? Changed;

    public EqCanvas()
    {
        Height = 176;
        MinHeight = 120;
        Cursor = Cursors.Arrow;
        ClipToBounds = true;
        Focusable = true;
    }

    public void Bind(EqEffect? eq, int sampleRate)
    {
        _eq = eq;
        _rate = sampleRate <= 0 ? 48000 : sampleRate;
        InvalidateVisual();
    }

    // ── 绘制 ───────────────────────────────────────────────
    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 20 || h < 20) return;

        var bg = Brush("SearchBg", Palette.Neutral);
        var grid = Brush("PanelBorder", Palette.Neutral);
        var curve = Brush("Accent", Palette.Neutral);
        var text = Brush("TextTertiary", Palette.Neutral);

        dc.DrawRoundedRectangle(bg, null, new Rect(0, 0, w, h), 8, 8);

        // 网格：3 条水平（-12 / 0 / +12 dB）+ 竖线（100 / 1k / 10k）
        var pen = new Pen(grid, 1) { DashStyle = Dash23 };
        pen.Freeze();

        foreach (var db in new[] { -12.0, 0.0, 12.0 })
        {
            double y = DbToY(db, h);
            dc.DrawLine(pen, new Point(0, y), new Point(w, y));
        }

        foreach (var hz in new[] { 100.0, 1000.0, 10000.0 })
        {
            double x = HzToX(hz, w);
            dc.DrawLine(pen, new Point(x, 0), new Point(x, h));
        }

        if (_eq is null) return;

        // 曲线：逐像素列求一次响应
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            bool started = false;

            for (int px = 0; px <= (int)w; px++)
            {
                double hz = XToHz(px, w);
                double db = EqResponse.MagnitudeDb(_eq, hz, _rate);
                double y = DbToY(db, h);

                if (!started) { ctx.BeginFigure(new Point(px, y), false, false); started = true; }
                else ctx.LineTo(new Point(px, y), true, false);
            }
        }
        geo.Freeze();

        var fill = new StreamGeometry();
        using (var ctx = fill.Open())
        {
            double y0 = DbToY(0, h);
            ctx.BeginFigure(new Point(0, y0), true, true);

            for (int px = 0; px <= (int)w; px++)
            {
                double hz = XToHz(px, w);
                double db = EqResponse.MagnitudeDb(_eq, hz, _rate);
                ctx.LineTo(new Point(px, DbToY(db, h)), true, false);
            }

            ctx.LineTo(new Point(w, y0), true, false);
        }
        fill.Freeze();

        var fillBrush = new SolidColorBrush(((SolidColorBrush)curve).Color) { Opacity = 0.14 };
        fillBrush.Freeze();
        dc.DrawGeometry(fillBrush, null, fill);
        var curvePen = new Pen(curve, 1.6);
        curvePen.Freeze();
        dc.DrawGeometry(null, curvePen, geo);

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // 低切 / 高切：画一条竖线 + 小三角
        DrawEdgeHandle(dc, _eq.HpHz > 0, _eq.HpHz <= 0 ? 40 : _eq.HpHz, w, h, curve, text, true, dpi);
        DrawEdgeHandle(dc, _eq.LpHz > 0, _eq.LpHz <= 0 ? 16000 : _eq.LpHz, w, h, curve, text, false, dpi);

        // 三个可拖节点：低架 / 峰值1 / 峰值2 / 高架
        DrawNode(dc, HzToX(_eq.LowFreq, w), DbToY(_eq.LowGainDb, h), _eq.LowGainDb, curve, "LS", dpi);
        DrawNode(dc, HzToX(_eq.P1Freq, w), DbToY(_eq.P1GainDb, h), _eq.P1GainDb, curve, "1", dpi);
        DrawNode(dc, HzToX(_eq.P2Freq, w), DbToY(_eq.P2GainDb, h), _eq.P2GainDb, curve, "2", dpi);
        DrawNode(dc, HzToX(_eq.HighFreq, w), DbToY(_eq.HighGainDb, h), _eq.HighGainDb, curve, "HS", dpi);
    }

    private void DrawNode(DrawingContext dc, double x, double y, double gain, Brush accent, string label, double dpi)
    {
        var fill = new SolidColorBrush(((SolidColorBrush)accent).Color)
        {
            Opacity = Math.Abs(gain) < 0.05 ? 0.35 : 1.0
        };
        fill.Freeze();

        dc.DrawEllipse(fill, NodeOutlinePen, new Point(x, y), 5.5, 5.5);

        var ft = new FormattedText(label, System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, UiFace, 8, Brushes.White, dpi);
        dc.DrawText(ft, new Point(x - ft.Width / 2, y - 15));
    }

    private void DrawEdgeHandle(DrawingContext dc, bool on, double hz, double w, double h,
        Brush accent, Brush text, bool left, double dpi)
    {
        double x = HzToX(hz, w);
        var pen = new Pen(accent, on ? 1.2 : 0.8)
        {
            DashStyle = on ? DashStyles.Solid : DashStyles.Dash
        };
        pen.Freeze();

        dc.DrawLine(pen, new Point(x, 0), new Point(x, h));

        var label = left ? (on ? "HP" : Services.Lang.T("HP 关")) : (on ? "LP" : Services.Lang.T("LP 关"));
        var ft = new FormattedText(label, System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, UiFace, 8.5, text, dpi);

        double tx = left ? Math.Min(x + 3, w - ft.Width - 2) : Math.Max(x - ft.Width - 3, 2);
        dc.DrawText(ft, new Point(tx, h - 13));
    }

    // ── 鼠标交互 ───────────────────────────────────────────
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_eq is null) return;

        var p = e.GetPosition(this);
        _drag = HitTest(p);
        if (_drag >= 0) CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag < 0 || _eq is null) return;

        var p = e.GetPosition(this);
        double hz = Math.Clamp(XToHz(p.X, ActualWidth), MinHz, MaxHz);
        double db = Math.Clamp(YToDb(p.Y, ActualHeight), -RangeDb, RangeDb);

        switch (_drag)
        {
            case 0: _eq.HpHz = Math.Clamp(hz, 0, 800); break;
            case 1: _eq.LowFreq = Math.Clamp(hz, 40, 500); _eq.LowGainDb = Math.Round(db, 1); break;
            case 2: _eq.P1Freq = Math.Clamp(hz, 100, 8000); _eq.P1GainDb = Math.Round(db, 1); break;
            case 3: _eq.P2Freq = Math.Clamp(hz, 800, 16000); _eq.P2GainDb = Math.Round(db, 1); break;
            case 4: _eq.HighFreq = Math.Clamp(hz, 2000, 16000); _eq.HighGainDb = Math.Round(db, 1); break;
            case 5: _eq.LpHz = Math.Clamp(hz, 0, 20000); break;
        }

        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        if (_drag >= 0)
        {
            ReleaseMouseCapture();
            _drag = -1;
            Changed?.Invoke();          // 松手才通知外面重渲 + 保存
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag < 0) return;
        _drag = -1;
        Changed?.Invoke();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_eq is null) return;

        var p = e.GetPosition(this);
        int band = HitTest(p);
        double step = e.Delta > 0 ? 1.12 : 1 / 1.12;

        switch (band)
        {
            case 2: _eq.P1Q = Math.Clamp(_eq.P1Q * step, 0.3, 8); break;
            case 3: _eq.P2Q = Math.Clamp(_eq.P2Q * step, 0.3, 8); break;
            default: return;
        }

        InvalidateVisual();
        Changed?.Invoke();
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        if (_eq is null) return;

        // 右键：把这一段增益归零（频率/Q 保留）
        switch (HitTest(e.GetPosition(this)))
        {
            case 1: _eq.LowGainDb = 0; break;
            case 2: _eq.P1GainDb = 0; break;
            case 3: _eq.P2GainDb = 0; break;
            case 4: _eq.HighGainDb = 0; break;
            default: return;
        }

        InvalidateVisual();
        Changed?.Invoke();
        e.Handled = true;
    }

    private int HitTest(Point p)
    {
        if (_eq is null) return -1;

        double w = ActualWidth, h = ActualHeight;
        double tol = 11;

        bool Near(double x, double y) => Math.Abs(p.X - x) <= tol && Math.Abs(p.Y - y) <= tol;

        if (Near(HzToX(_eq.LowFreq, w), DbToY(_eq.LowGainDb, h))) return 1;
        if (Near(HzToX(_eq.P1Freq, w), DbToY(_eq.P1GainDb, h))) return 2;
        if (Near(HzToX(_eq.P2Freq, w), DbToY(_eq.P2GainDb, h))) return 3;
        if (Near(HzToX(_eq.HighFreq, w), DbToY(_eq.HighGainDb, h))) return 4;

        if (Math.Abs(p.X - HzToX(_eq.HpHz <= 0 ? 40 : _eq.HpHz, w)) <= 6) return 0;
        if (Math.Abs(p.X - HzToX(_eq.LpHz <= 0 ? 16000 : _eq.LpHz, w)) <= 6) return 5;

        return -1;
    }

    // ── 坐标换算 ───────────────────────────────────────────
    private static double HzToX(double hz, double w)
    {
        double t = (Math.Log10(Math.Clamp(hz, MinHz, MaxHz)) - Math.Log10(MinHz)) /
                   (Math.Log10(MaxHz) - Math.Log10(MinHz));
        return t * w;
    }

    private static double XToHz(double x, double w)
    {
        double t = Math.Clamp(x / Math.Max(1, w), 0, 1);
        double log = Math.Log10(MinHz) + t * (Math.Log10(MaxHz) - Math.Log10(MinHz));
        return Math.Pow(10, log);
    }

    private static double DbToY(double db, double h)
    {
        double t = (RangeDb - Math.Clamp(db, -RangeDb, RangeDb)) / (2 * RangeDb);
        return t * h;
    }

    private static double YToDb(double y, double h)
    {
        double t = Math.Clamp(y / Math.Max(1, h), 0, 1);
        return RangeDb - t * 2 * RangeDb;
    }

    private Brush Brush(string key, Color fallback)
    {
        if (TryFindResource(key) is Brush b) return b;
        var solid = new SolidColorBrush(fallback);
        solid.Freeze();
        return solid;
    }
}
