using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SoundVault.App.Audio.Effects;
using SoundVault.App.Services;

namespace SoundVault.App.Controls;

// ───────────────────────────────────────────────────────────
/// <summary>压缩：输入→输出传输曲线。左右拖改阈值，上下拖改补偿增益，滚轮改比率。</summary>
public sealed class CompCanvas : FrameworkElement
{
    private static readonly Typeface UiFace = new("Segoe UI");
    private static readonly DashStyle Dash33 = CreateFrozenDash(3, 3);

    private static DashStyle CreateFrozenDash(double a, double b)
    {
        var d = new DashStyle(new double[] { a, b }, 0);
        d.Freeze();
        return d;
    }

    private CompEffect? _fx;
    private bool _dragging;

    public event Action? Changed;

    public CompCanvas()
    {
        Height = 150;
        ClipToBounds = true;
        Cursor = Cursors.Hand;
    }

    public void Bind(CompEffect? fx) { _fx = fx; InvalidateVisual(); }

    /// <summary>与 CompEffect 完全一致的静态传输函数（dB 域）。</summary>
    public static double TransferDb(double inDb, double thresh, double ratio, double knee, double makeup)
    {
        double r = Math.Max(1.0, ratio);
        double w = Math.Max(0, knee);
        double half = w / 2;
        double outDb;

        if (inDb >= thresh + half)
        {
            outDb = thresh + (inDb - thresh) / r;
        }
        else if (inDb <= thresh - half)
        {
            outDb = inDb;
        }
        else
        {
            double d = inDb - thresh + half;
            double gr = -(1 - 1 / r) * d * d / (2 * Math.Max(1e-6, w));
            outDb = inDb + gr;
        }

        return outDb + makeup;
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

        // 1:1 参考线
        var refPen = new Pen(faint, 0.8) { DashStyle = Dash33 };
        refPen.Freeze();
        dc.DrawLine(refPen, new Point(0, h), new Point(w, 0));

        if (_fx is null) return;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (int px = 0; px <= (int)w; px++)
            {
                double inDb = XToDb(px, w);
                double outDb = TransferDb(inDb, _fx.ThreshDb, _fx.Ratio, _fx.KneeDb, _fx.MakeupDb);
                var pt = new Point(px, DbToY(outDb, h));

                if (px == 0) ctx.BeginFigure(pt, false, false);
                else ctx.LineTo(pt, true, false);
            }
        }
        geo.Freeze();
        var curvePen = new Pen(accent, 1.6);
        curvePen.Freeze();
        dc.DrawGeometry(null, curvePen, geo);

        // 阈值点：曲线上 (T, out(T)) 处画一个点
        double tIn = _fx.ThreshDb;
        double tOut = TransferDb(tIn, _fx.ThreshDb, _fx.Ratio, _fx.KneeDb, _fx.MakeupDb);
        var tp = new Point(DbToX(tIn, w), DbToY(tOut, h));
        var nodePen = new Pen(accent, 1.4);
        nodePen.Freeze();
        dc.DrawEllipse(Brushes.White, nodePen, tp, 5.5, 5.5);

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var ft = new FormattedText(Services.Lang.T($"阈值 {tIn:0.#} dB · 比率 {_fx.Ratio:0.#}:1"),
            System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            UiFace, 8.5, faint, dpi);
        dc.DrawText(ft, new Point(4, 3));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_fx is null) return;
        _dragging = true;
        CaptureMouse();
        Apply(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_fx is null || !_dragging) return;
        Apply(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_dragging)
        {
            _dragging = false;
            ReleaseMouseCapture();
            Changed?.Invoke();
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (!_dragging) return;
        _dragging = false;
        Changed?.Invoke();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (_fx is null) return;

        _fx.Ratio = Math.Clamp(_fx.Ratio * (e.Delta > 0 ? 1.15 : 1 / 1.15), 1, 20);
        InvalidateVisual();
        Changed?.Invoke();
        e.Handled = true;
    }

    private void Apply(Point p)
    {
        if (_fx is null) return;

        _fx.ThreshDb = Math.Clamp(Math.Round(XToDb(p.X, ActualWidth), 1), -60, 0);
        _fx.MakeupDb = Math.Clamp(Math.Round(YToOutDb(p.Y, ActualHeight) -
            TransferDb(_fx.ThreshDb, _fx.ThreshDb, _fx.Ratio, _fx.KneeDb, 0), 1), 0, 24);

        InvalidateVisual();
    }

    private static double DbToX(double db, double w) => (Math.Clamp(db, -60, 0) + 60) / 60 * w;
    private static double XToDb(double x, double w) => Math.Clamp(x / Math.Max(1, w), 0, 1) * 60 - 60;
    private static double DbToY(double db, double h) => (24 - Math.Clamp(db, -60, 24)) / 84 * h;
    private static double YToOutDb(double y, double h) => 24 - Math.Clamp(y / Math.Max(1, h), 0, 1) * 84;
}

// ───────────────────────────────────────────────────────────
/// <summary>失真：波形塑形曲线。上下拖改驱动，滚轮改干湿。</summary>
public sealed class DriveCanvas : FrameworkElement
{
    private static readonly Typeface UiFace = new("Segoe UI");
    private static readonly DashStyle Dash33 = CreateFrozenDash(3, 3);

    private static DashStyle CreateFrozenDash(double a, double b)
    {
        var d = new DashStyle(new double[] { a, b }, 0);
        d.Freeze();
        return d;
    }

    private DriveEffect? _fx;
    private bool _dragging;

    public event Action? Changed;

    public DriveCanvas()
    {
        Height = 120;
        ClipToBounds = true;
        Cursor = Cursors.SizeNS;
    }

    public void Bind(DriveEffect? fx) { _fx = fx; InvalidateVisual(); }

    /// <summary>与 DriveEffect 同款公式（x 为 -1..1）。</summary>
    public static double Shape(double x, int mode, double driveDb, double bits)
    {
        double g = Math.Pow(10, driveDb / 20.0);
        double y = x * g;

        switch (mode)
        {
            case 1: y = Math.Clamp(y, -1, 1); break;                       // 硬削
            case 2: y = Math.Tanh(y + 0.1) - Math.Tanh(0.1); break;        // 管味
            case 3:                                                        // 比特压缩
                double q = Math.Pow(2, Math.Max(1, bits) - 1);
                y = Math.Round(y * q) / q;
                break;
            default: y = Math.Tanh(y); break;                              // 软削
        }

        return Math.Clamp(y, -1, 1);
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

        var refPen = new Pen(faint, 0.8) { DashStyle = Dash33 };
        refPen.Freeze();
        dc.DrawLine(refPen, new Point(0, h), new Point(w, 0));

        if (_fx is null) return;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (int px = 0; px <= (int)w; px++)
            {
                double x = px / Math.Max(1, w) * 2 - 1;
                double y = Shape(x, _fx.Mode, _fx.DriveDb, _fx.Bits);
                var pt = new Point(px, (1 - y) / 2 * h);

                if (px == 0) ctx.BeginFigure(pt, false, false);
                else ctx.LineTo(pt, true, false);
            }
        }
        geo.Freeze();
        var curvePen = new Pen(accent, 1.6);
        curvePen.Freeze();
        dc.DrawGeometry(null, curvePen, geo);

        string[] names = { "软削", "硬削", "管味", "比特" };
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var ft = new FormattedText(Services.Lang.T($"{names[Math.Clamp(_fx.Mode, 0, 3)]} · 驱动 {_fx.DriveDb:0.#} dB · 干湿 {_fx.MixPct:0}%"),
            System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            UiFace, 8.5, faint, dpi);
        dc.DrawText(ft, new Point(4, 3));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_fx is null) return;
        _dragging = true;
        CaptureMouse();
        Apply(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_fx is null || !_dragging) return;
        Apply(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_dragging)
        {
            _dragging = false;
            ReleaseMouseCapture();
            Changed?.Invoke();
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (!_dragging) return;
        _dragging = false;
        Changed?.Invoke();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (_fx is null) return;

        _fx.MixPct = Math.Clamp(_fx.MixPct + (e.Delta > 0 ? 5 : -5), 0, 100);
        InvalidateVisual();
        Changed?.Invoke();
        e.Handled = true;
    }

    private void Apply(Point p)
    {
        if (_fx is null) return;

        // 越往下拖驱动越大（曲线越弯）
        double t = Math.Clamp(p.Y / Math.Max(1, ActualHeight), 0, 1);
        _fx.DriveDb = Math.Round(t * 40, 1);
        InvalidateVisual();
    }
}

// ───────────────────────────────────────────────────────────
/// <summary>空间/距离：0–50 m 扫描，画干声占比与低通截止，横向拖动改距离。</summary>
public sealed class SpaceCanvas : FrameworkElement
{
    private static readonly Typeface UiFace = new("Segoe UI");
    private static readonly DashStyle Dash43 = CreateFrozenDash(4, 3);

    private static DashStyle CreateFrozenDash(double a, double b)
    {
        var d = new DashStyle(new double[] { a, b }, 0);
        d.Freeze();
        return d;
    }

    private SpaceEffect? _fx;
    private bool _dragging;

    public event Action? Changed;

    public SpaceCanvas()
    {
        Height = 130;
        ClipToBounds = true;
        Cursor = Cursors.SizeWE;
    }

    public void Bind(SpaceEffect? fx) { _fx = fx; InvalidateVisual(); }

    public static double DryGain(double dist) => 1.0 / (1.0 + Math.Clamp(dist, 0, 50) / 10.0);
    public static double WetGain(double dist) => 1.0 + 0.35 * (1.0 - DryGain(dist));
    public static double DampEff(double dampHz, double dist) =>
        Math.Max(800, Math.Clamp(dampHz, 500, 20000) / (1.0 + Math.Clamp(dist, 0, 50) / 12.0));

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 20 || h < 20) return;

        var bg = GraphBrush.Get(this, "SearchBg", Palette.Neutral);
        var grid = GraphBrush.Get(this, "PanelBorder", Palette.Neutral);
        var accent = GraphBrush.Get(this, "Accent", Palette.Neutral);
        var faint = GraphBrush.Get(this, "TextTertiary", Palette.Neutral);

        dc.DrawRoundedRectangle(bg, null, new Rect(0, 0, w, h), 8, 8);
        GraphBrush.DrawGrid(dc, w, h, grid, 3, 5);

        if (_fx is null) return;

        // 干声占比（越远越低）
        var dry = new StreamGeometry();
        using (var ctx = dry.Open())
        {
            for (int px = 0; px <= (int)w; px++)
            {
                double d = px / Math.Max(1, w) * 50;
                var pt = new Point(px, h - DryGain(d) * (h - 14) - 2);
                if (px == 0) ctx.BeginFigure(pt, false, false);
                else ctx.LineTo(pt, true, false);
            }
        }
        dry.Freeze();
        var dryPen = new Pen(accent, 1.6);
        dryPen.Freeze();
        dc.DrawGeometry(null, dryPen, dry);

        // 低通截止（0–20 kHz，归一化）
        var damp = new StreamGeometry();
        using (var ctx = damp.Open())
        {
            for (int px = 0; px <= (int)w; px++)
            {
                double d = px / Math.Max(1, w) * 50;
                double norm = DampEff(_fx.DampHz, d) / 20000.0;
                var pt = new Point(px, h - norm * (h - 14) - 2);
                if (px == 0) ctx.BeginFigure(pt, false, false);
                else ctx.LineTo(pt, true, false);
            }
        }
        damp.Freeze();
        var dampPen = new Pen(faint, 1.2) { DashStyle = Dash43 };
        dampPen.Freeze();
        dc.DrawGeometry(null, dampPen, damp);

        // 当前位置竖线 + 手柄
        double x = Math.Clamp(_fx.Dist, 0, 50) / 50 * w;
        var posPen = new Pen(accent, 1.2) { DashStyle = DashStyles.Dash };
        posPen.Freeze();
        dc.DrawLine(posPen, new Point(x, 0), new Point(x, h));
        var nodePen = new Pen(accent, 1.4);
        nodePen.Freeze();
        dc.DrawEllipse(Brushes.White, nodePen, new Point(x, h - DryGain(_fx.Dist) * (h - 14) - 2), 5, 5);

        string[] env = { "关", "小房间", "中厅", "大厅", "教堂", "室外", "隧道", "水下", "板式" };
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var ft = new FormattedText(
            Services.Lang.T($"{(env[Math.Clamp(_fx.Env, 0, 8)])} · {_fx.Dist:0.#} m · 干声 {DryGain(_fx.Dist) * 100:0}% · 低通 {DampEff(_fx.DampHz, _fx.Dist):0} Hz"),
            System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            UiFace, 8.5, faint, dpi);
        dc.DrawText(ft, new Point(4, 3));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_fx is null) return;
        _dragging = true;
        CaptureMouse();
        Apply(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_fx is null || !_dragging) return;
        Apply(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_dragging)
        {
            _dragging = false;
            ReleaseMouseCapture();
            Changed?.Invoke();
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (!_dragging) return;
        _dragging = false;
        Changed?.Invoke();
    }

    private void Apply(Point p)
    {
        if (_fx is null) return;

        double t = Math.Clamp(p.X / Math.Max(1, ActualWidth), 0, 1);
        _fx.Dist = Math.Round(t * 50, 1);
        InvalidateVisual();
    }
}
