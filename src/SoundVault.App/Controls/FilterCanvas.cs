using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SoundVault.App.Audio.Effects;
using SoundVault.App.Services;

namespace SoundVault.App.Controls;

/// <summary>
/// 滤波块的图形界面：只画高通 / 低通两条截止线，曲线是两者叠加后的响应。
/// 交互也只有一件：左右拖两条竖线改截止频率（关掉的那条是虚线，标「关」）。
/// </summary>
public sealed class FilterCanvas : FrameworkElement
{
    private static readonly Typeface UiFace = new("Segoe UI");
    private static readonly DashStyle Dash33 = CreateFrozenDash(3, 3);

    private static DashStyle CreateFrozenDash(double a, double b)
    {
        var d = new DashStyle(new double[] { a, b }, 0);
        d.Freeze();
        return d;
    }

    private LegacyEffects.FilterEffect? _fx;
    private int _rate = 48000;
    private int _drag = -1;      // 0 = 高通，1 = 低通

    private const double MinHz = 20;
    private const double MaxHz = 20000;
    private const double RangeDb = 24;

    public event Action? Changed;

    public FilterCanvas()
    {
        Height = 150;
        MinHeight = 110;
        ClipToBounds = true;
        Cursor = Cursors.SizeWE;
    }

    public void Bind(LegacyEffects.FilterEffect? fx, int sampleRate)
    {
        _fx = fx;
        _rate = sampleRate <= 0 ? 48000 : sampleRate;
        InvalidateVisual();
    }

    /// <summary>12 dB/oct（Q=0.7071）二阶段在 f 处的幅值，与 AudioProcess.Biquad 同参。</summary>
    public static double StageMag(double freq, int rate, double cutoff, bool highPass)
    {
        const double q = 0.7071;
        double w0 = 2 * Math.PI * Math.Clamp(cutoff, 10, rate * 0.49) / rate;
        double cw = Math.Cos(w0), sw = Math.Sin(w0);
        double alpha = sw / (2 * q);

        double b0 = highPass ? (1 + cw) / 2 : (1 - cw) / 2;
        double b1 = highPass ? -(1 + cw) : (1 - cw);
        double b2 = b0;
        double a0 = 1 + alpha, a1 = -2 * cw, a2 = 1 - alpha;

        double w = 2 * Math.PI * Math.Clamp(freq, 1, rate * 0.4999) / rate;
        double c1 = Math.Cos(w), s1 = Math.Sin(w), c2 = Math.Cos(2 * w), s2 = Math.Sin(2 * w);

        double numRe = b0 + b1 * c1 + b2 * c2, numIm = -(b1 * s1 + b2 * s2);
        double denRe = a0 + a1 * c1 + a2 * c2, denIm = -(a1 * s1 + a2 * s2);

        double num = Math.Sqrt(numRe * numRe + numIm * numIm);
        double den = Math.Sqrt(denRe * denRe + denIm * denIm);
        return den < 1e-12 ? 1 : num / den;
    }

    public static double MagnitudeDb(LegacyEffects.FilterEffect fx, double freq, int rate)
    {
        double m = 1.0;
        if (fx.HighPassHz > 0) m *= StageMag(freq, rate, fx.HighPassHz, true);
        if (fx.LowPassHz > 0) m *= StageMag(freq, rate, fx.LowPassHz, false);
        return 20 * Math.Log10(Math.Max(1e-9, m));
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 20 || h < 20) return;

        var bg = GraphBrush.Get(this, "SearchBg", Palette.Neutral);
        var grid = GraphBrush.Get(this, "PanelBorder", Palette.Neutral);
        var accent = GraphBrush.Get(this, "Accent", Palette.Neutral);
        var faint = GraphBrush.Get(this, "TextTertiary", Palette.Neutral);

        dc.DrawRoundedRectangle(bg, null, new Rect(0, 0, w, h), 8, 8);
        GraphBrush.DrawGrid(dc, w, h, grid, 4, 4);

        var zeroPen = new Pen(faint, 0.8) { DashStyle = Dash33 };
        zeroPen.Freeze();
        double y0 = DbToY(0, h);
        dc.DrawLine(zeroPen, new Point(0, y0), new Point(w, y0));

        if (_fx is null) return;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (int px = 0; px <= (int)w; px++)
            {
                double hz = XToHz(px, w);
                double y = DbToY(MagnitudeDb(_fx, hz, _rate), h);

                if (px == 0) ctx.BeginFigure(new Point(px, y), false, false);
                else ctx.LineTo(new Point(px, y), true, false);
            }
        }
        geo.Freeze();
        var curvePen = new Pen(accent, 1.6);
        curvePen.Freeze();
        dc.DrawGeometry(null, curvePen, geo);

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // 两条竖线：高通 / 低通
        DrawCutoff(dc, _fx.HighPassHz, true, w, h, accent, faint, dpi);
        DrawCutoff(dc, _fx.LowPassHz, false, w, h, accent, faint, dpi);
    }

    private void DrawCutoff(DrawingContext dc, double hz, bool highPass, double w, double h, Brush accent, Brush faint, double dpi)
    {
        bool on = hz > 0;
        double x = HzToX(on ? hz : (highPass ? 80 : 8000), w);

        var pen = new Pen(on ? accent : faint, on ? 1.3 : 0.9)
        {
            DashStyle = on ? DashStyles.Solid : Dash33
        };
        pen.Freeze();

        dc.DrawLine(pen, new Point(x, 0), new Point(x, h));

        // 小三角手柄
        var tri = new StreamGeometry();
        using (var ctx = tri.Open())
        {
            double ty = highPass ? 8 : h - 8;
            double dir = highPass ? 1 : -1;
            ctx.BeginFigure(new Point(x, ty), true, true);
            ctx.LineTo(new Point(x - 5, ty - 6 * dir), true, false);
            ctx.LineTo(new Point(x + 5, ty - 6 * dir), true, false);
        }
        tri.Freeze();
        dc.DrawGeometry(accent, null, tri);

        var label = highPass ? (on ? $"HP {hz:0} Hz" : Services.Lang.T("HP 关")) : (on ? $"LP {hz:0} Hz" : Services.Lang.T("LP 关"));
        var ft = new FormattedText(label, System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, UiFace, 8.5, faint, dpi);

        double tx = highPass ? Math.Min(x + 7, w - ft.Width - 2) : Math.Max(x - ft.Width - 7, 2);
        dc.DrawText(ft, new Point(tx, highPass ? 14 : h - 24));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_fx is null) return;

        var p = e.GetPosition(this);
        double xHp = HzToX(_fx.HighPassHz <= 0 ? 80 : _fx.HighPassHz, ActualWidth);
        double xLp = HzToX(_fx.LowPassHz <= 0 ? 8000 : _fx.LowPassHz, ActualWidth);

        _drag = Math.Abs(p.X - xHp) <= Math.Abs(p.X - xLp) ? 0 : 1;
        CaptureMouse();
        Apply(p);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_drag < 0 || _fx is null) return;
        Apply(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag >= 0)
        {
            _drag = -1;
            ReleaseMouseCapture();
            Changed?.Invoke();
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag < 0) return;
        _drag = -1;
        Changed?.Invoke();
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        if (_fx is null) return;

        // 右键把最近的那条关掉
        var p = e.GetPosition(this);
        double xHp = HzToX(_fx.HighPassHz <= 0 ? 80 : _fx.HighPassHz, ActualWidth);
        double xLp = HzToX(_fx.LowPassHz <= 0 ? 8000 : _fx.LowPassHz, ActualWidth);

        if (Math.Abs(p.X - xHp) <= Math.Abs(p.X - xLp)) _fx.HighPassHz = 0;
        else _fx.LowPassHz = 0;

        InvalidateVisual();
        Changed?.Invoke();
        e.Handled = true;
    }

    private void Apply(Point p)
    {
        if (_fx is null) return;

        double hz = XToHz(p.X, ActualWidth);

        if (_drag == 0) _fx.HighPassHz = Math.Clamp(Math.Round(hz), 0, 8000);
        else _fx.LowPassHz = Math.Clamp(Math.Round(hz), 0, 20000);

        InvalidateVisual();
    }

    private static double HzToX(double hz, double w)
    {
        double t = (Math.Log10(Math.Clamp(hz, MinHz, MaxHz)) - Math.Log10(MinHz)) /
                   (Math.Log10(MaxHz) - Math.Log10(MinHz));
        return t * w;
    }

    private static double XToHz(double x, double w)
    {
        double t = Math.Clamp(x / Math.Max(1, w), 0, 1);
        return Math.Pow(10, Math.Log10(MinHz) + t * (Math.Log10(MaxHz) - Math.Log10(MinHz)));
    }

    private static double DbToY(double db, double h)
    {
        double t = (RangeDb - Math.Clamp(db, -RangeDb, RangeDb)) / (2 * RangeDb);
        return t * h;
    }
}
