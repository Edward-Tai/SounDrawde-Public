using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace SoundVault.App.Controls;

/// <summary>
/// 详情栏里的可选段波形：点击定位、拖动选段、反序自动纠正、
/// 选中的区间用淡绿底 + 两条竖线标出，播放头单独一条线。
/// </summary>
public sealed class SelectableWaveform : FrameworkElement
{
    private const double MinDragPx = 3;
    private const double EdgeHitPx = 6.0;

    private enum DragEdge { None, In, Out }

    private float[]? _values;
    private float[]? _valuesRight;
    private double _durationMs;
    private double _inMs, _outMs;
    private double _playheadMs = -1;
    private double _zoom = 1.0;
    private double _viewStartFrac;
    private IReadOnlyList<double>? _transientsMs;
    private bool _showTransients;

    private bool _dragging;
    private DragEdge _dragEdge = DragEdge.None;
    private DragEdge _hoverEdge = DragEdge.None;
    private double _dragStartMs;
    private double _savedInMs, _savedOutMs;      // 按下前的选区，没真拖动就恢复

    public event Action<double?, double?>? InOutChanged;   // (inMs, outMs)，null = 这一侧没标
    public event Action<double>? SeekRequested;
    public event Action<double>? ZoomChanged;
    public event Action<double>? DoubleClicked;

    public IReadOnlyList<double>? TransientsMs
    {
        get => _transientsMs;
        set { _transientsMs = value; InvalidateVisual(); }
    }

    public bool ShowTransients
    {
        get => _showTransients;
        set
        {
            if (_showTransients == value) return;
            _showTransients = value;
            InvalidateVisual();
        }
    }

    public float[]? Values
    {
        get => _values;
        set
        {
            _values = value;
            _valuesRight = null;
            _viewStartFrac = Math.Clamp(_viewStartFrac, 0, Math.Max(0, 1.0 - ViewSpanFrac));
            _barsSource = null;
            _barsRightSource = null;
            InvalidateVisual();
        }
    }

    public bool IsStereo => _valuesRight is { Length: > 0 };

    public void SetMonoValues(float[]? values) => Values = values;

    public void SetStereoValues(float[] left, float[] right)
    {
        _values = left;
        _valuesRight = right;
        _viewStartFrac = Math.Clamp(_viewStartFrac, 0, Math.Max(0, 1.0 - ViewSpanFrac));
        _barsSource = null;
        _barsRightSource = null;
        InvalidateVisual();
    }

    public double DurationMs
    {
        get => _durationMs;
        set { _durationMs = Math.Max(0, value); InvalidateVisual(); }
    }

    public double InMs
    {
        get => _inMs;
        set { _inMs = Math.Max(0, value); InvalidateVisual(); }
    }

    public double OutMs
    {
        get => _outMs;
        set { _outMs = Math.Max(0, value); InvalidateVisual(); }
    }

    public double PlayheadMs
    {
        get => _playheadMs;
        set
        {
            _playheadMs = value;
            if (_zoom > 1.001 && _playheadMs >= 0 && _durationMs > 0 && !_dragging)
            {
                double headFrac = Math.Clamp(_playheadMs / _durationMs, 0, 1);
                if (headFrac < _viewStartFrac || headFrac > _viewStartFrac + ViewSpanFrac)
                {
                    _viewStartFrac = Math.Clamp(headFrac - ViewSpanFrac * 0.15, 0, Math.Max(0, 1.0 - ViewSpanFrac));
                    _barsSource = null;
                    InvalidateVisual();
                }
            }
            MoveHead();          // 播放時每幀都會走到這裡：只移動光標，不重畫波形
        }
    }

    /// <summary>水平縮放倍率（1.0–16.0）。</summary>
    public double Zoom
    {
        get => _zoom;
        set
        {
            double next = Math.Clamp(double.IsFinite(value) ? value : 1.0, 1.0, 16.0);
            if (Math.Abs(_zoom - next) < 1e-4) return;

            double oldSpan = 1.0 / _zoom;
            double anchorFrac = (_playheadMs >= 0 && _durationMs > 0)
                ? Math.Clamp(_playheadMs / _durationMs, 0, 1)
                : Math.Clamp(_viewStartFrac + oldSpan * 0.5, 0, 1);

            _zoom = next;
            double newSpan = ViewSpanFrac;
            _viewStartFrac = _zoom <= 1.001
                ? 0.0
                : Math.Clamp(anchorFrac - newSpan * 0.5, 0, Math.Max(0, 1.0 - newSpan));
            _barsSource = null;
            InvalidateVisual();
        }
    }

    /// <summary>重置縮放與可視起點（切新音檔時回到整段視圖）。</summary>
    public void ResetView()
    {
        _zoom = 1.0;
        _viewStartFrac = 0.0;
        _barsSource = null;
        InvalidateVisual();
    }

    private double ViewSpanFrac => 1.0 / Math.Max(1.0, _zoom);
    private double ViewSpanMs => _durationMs * ViewSpanFrac;
    private double ViewStartMs => _viewStartFrac * _durationMs;

    public bool HasSelection => _outMs - _inMs > 20;

    public SelectableWaveform()
    {
        MinHeight = 48;
        Cursor = Cursors.Cross;
        SnapsToDevicePixels = true;
        AddVisualChild(_layers);
    }

    private readonly WaveLayers _layers = new();
    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _layers;

    private void MoveHead()
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        double headX = (_playheadMs >= 0 && _durationMs > 0) ? MsToX(_playheadMs, w) : -1;
        bool visible = headX >= -2 && headX <= w + 2;
        _layers.MoveHead(Math.Min(w, headX), visible ? Math.Clamp(headX - 1, 0, Math.Max(0, w - 2.5)) : null, h);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        _barsSource = null;          // 换宽度就重算柱子
        InvalidateVisual();
    }

    private int _brushGen = -1;
    private Brush _bgBrush = Brushes.Transparent;
    private Brush? _tintBrush;
    private Brush _idleBrush = Brushes.Gray;
    private Brush _playedBrush = Brushes.Orange;
    private Brush _dividerBrush = Brushes.Gray;
    private Brush _channelLabelBrush = Brushes.Gray;

    private void EnsureThemeBrushes()
    {
        int gen = Services.ThemeRepaint.Generation;
        if (_brushGen == gen) return;
        _brushGen = gen;
        _bgBrush = TryFindResource("CardBg") as Brush ?? Brushes.Transparent;
        _tintBrush = TryFindResource("AccentSoft") as Brush;
        _idleBrush = TryFindResource("Wave") as Brush ?? Brushes.Gray;
        _playedBrush = TryFindResource("Accent") as Brush ?? _idleBrush;
        _dividerBrush = TryFindResource("Divider") as Brush ?? _idleBrush;
        _channelLabelBrush = TryFindResource("TextTertiary") as Brush ?? _idleBrush;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        EnsureThemeBrushes();

        // 底色
        dc.DrawRoundedRectangle(_bgBrush, null, new Rect(0, 0, w, h), 8, 8);

        // 选区底色
        if (HasSelection)
        {
            double x0 = Math.Clamp(MsToX(_inMs, w), 0, w), x1 = Math.Clamp(MsToX(_outMs, w), 0, w);
            if (_tintBrush is not null && x1 > x0)
                dc.DrawRectangle(_tintBrush, null, new Rect(x0, 0, Math.Max(1, x1 - x0), h));
        }

        // 波形柱：播放头之前的用主题色（听过的部分），之后保持灰色
        var idle = _idleBrush;
        var played = _playedBrush;
        // 兩種顏色各快取一層，已播放的那層由 MoveHead 裁切到光標位置
        _layers.SetBars(this, EnsureBars(w, h), idle, ReferenceEquals(played, idle) ? null : played);
        _layers.SetHead(played, 0, 2.5, h);
        MoveHead();

        using var marks = _layers.OpenMarks();
        DrawMarks(marks, w, h, played);
    }

    private static readonly Typeface ChannelFace = new("Segoe UI");

    /// <summary>波形上方的靜態標記：聲道分隔、切點、入出點。</summary>
    private void DrawMarks(DrawingContext dc, double w, double h, Brush played)
    {
        // 雙聲道：畫中央分隔線與輕量 L / R 角落標記
        if (IsStereo && h >= 28)
        {
            double midY = Math.Round(h * 0.5) - 0.5;
            dc.PushOpacity(0.5);
            dc.DrawRectangle(_dividerBrush, null, new Rect(0, midY, w, 1));
            dc.Pop();

            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            dc.PushOpacity(0.85);
            var lblL = new FormattedText("L", System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, ChannelFace, 9.5, _channelLabelBrush, dpi);
            var lblR = new FormattedText("R", System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, ChannelFace, 9.5, _channelLabelBrush, dpi);
            dc.DrawText(lblL, new Point(6, 3));
            dc.DrawText(lblR, new Point(6, h * 0.5 + 3));
            dc.Pop();
        }

        // 瞬态自动切点标记（仅在开启且侦测到 ≥2 个切点时绘制）
        if (_showTransients && _transientsMs is { Count: >= 2 } && _durationMs > 0)
        {
            var markBrush = played;
            double viewStart = ViewStartMs;
            double viewEnd = viewStart + ViewSpanMs;
            dc.PushOpacity(0.42);
            foreach (double tMs in _transientsMs)
            {
                if (tMs < viewStart - 1 || tMs > viewEnd + 1) continue;
                double tx = MsToX(tMs, w);
                if (tx < -2 || tx > w + 2) continue;
                dc.DrawRectangle(markBrush, null, new Rect(Math.Clamp(tx, 0, Math.Max(0, w - 1)), 4, 1.0, Math.Max(0, h - 8)));
                dc.DrawRectangle(markBrush, null, new Rect(Math.Clamp(tx - 1.5, 0, Math.Max(0, w - 4)), 2, 4.0, 3.0));
            }
            dc.Pop();
        }

        // 入点 / 出点竖线（悬停或拖曳时加粗提示）
        if (HasSelection)
        {
            var line = played;
            double x0 = MsToX(_inMs, w), x1 = MsToX(_outMs, w);
            double inW = (_dragEdge == DragEdge.In || _hoverEdge == DragEdge.In) ? 2.5 : 1.5;
            double outW = (_dragEdge == DragEdge.Out || _hoverEdge == DragEdge.Out) ? 2.5 : 1.5;
            if (x0 >= -2 && x0 <= w + 2)
                dc.DrawRectangle(line, null, new Rect(Math.Clamp(x0, 0, w - inW), 0, inW, h));
            if (x1 >= -2 && x1 <= w + 2)
                dc.DrawRectangle(line, null, new Rect(Math.Clamp(x1 - outW, 0, w - outW), 0, outW, h));
        }
    }

    // 柱子几何只建一次：换文件 / 改尺寸才重建，播放时每帧只是复用
    private Geometry? EnsureBars(double w, double h)
    {
        var peaks = _values;
        var peaksR = _valuesRight;
        if (peaks is null || peaks.Length == 0) return null;

        if (_bars is not null
            && ReferenceEquals(_barsSource, peaks)
            && ReferenceEquals(_barsRightSource, peaksR)
            && Math.Abs(_barsWidth - w) < 0.01
            && Math.Abs(_barsHeight - h) < 0.01
            && Math.Abs(_barsZoom - _zoom) < 0.001
            && Math.Abs(_barsViewStart - _viewStartFrac) < 1e-5)
            return _bars;

        var geo = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var ctx = geo.Open())
        {
            if (peaksR is { Length: > 0 })
            {
                double halfArea = Math.Max(4, h * 0.5 - 3);
                AppendChannelBars(ctx, peaks, w, mid: h * 0.25, half: Math.Max(2, halfArea * 0.5));
                AppendChannelBars(ctx, peaksR, w, mid: h * 0.75, half: Math.Max(2, halfArea * 0.5));
            }
            else
            {
                double mid = h / 2, half = Math.Max(2, mid - 3);
                AppendChannelBars(ctx, peaks, w, mid, half);
            }
        }
        geo.Freeze();

        _bars = geo;
        _barsSource = peaks;
        _barsRightSource = peaksR;
        _barsWidth = w;
        _barsHeight = h;
        _barsZoom = _zoom;
        _barsViewStart = _viewStartFrac;
        return geo;
    }

    private void AppendChannelBars(StreamGeometryContext ctx, float[] peaks, double w, double mid, double half)
    {
        int visStart = Math.Clamp((int)Math.Floor(_viewStartFrac * peaks.Length), 0, Math.Max(0, peaks.Length - 1));
        int visEnd = Math.Clamp((int)Math.Ceiling(Math.Min(1.0, _viewStartFrac + ViewSpanFrac) * peaks.Length), visStart + 1, peaks.Length);
        int visLen = Math.Max(1, visEnd - visStart);

        int target = Math.Clamp((int)Math.Round(w / 3.0), 20, Math.Max(20, visLen));
        double step = w / target;
        double barW = Math.Max(1.0, Math.Min(step * 0.66, 3.2));

        for (int i = 0; i < target; i++)
        {
            float m = 0f;
            int s0 = Math.Clamp(visStart + (int)((long)i * visLen / target), 0, peaks.Length - 1);
            int s1 = Math.Clamp(visStart + (int)((long)(i + 1) * visLen / target), s0 + 1, peaks.Length);
            for (int k = s0; k < s1; k++) if (peaks[k] > m) m = peaks[k];
            double amp = Math.Max(0.02, m) * half;
            double x = i * step + 1;
            ctx.BeginFigure(new Point(x, mid - amp), true, true);
            ctx.LineTo(new Point(x, mid + amp), true, false);
            ctx.LineTo(new Point(x + barW, mid + amp), true, false);
            ctx.LineTo(new Point(x + barW, mid - amp), true, false);
        }
    }

    private Geometry? _bars;
    private float[]? _barsSource;
    private float[]? _barsRightSource;
    private double _barsWidth = -1;
    private double _barsHeight = -1;
    private double _barsZoom = -1;
    private double _barsViewStart = -1;

    private double MsToX(double ms, double w) =>
        _durationMs <= 0 ? 0 : (ms - ViewStartMs) / Math.Max(1e-6, ViewSpanMs) * w;

    private double XToMs(double x, double w) =>
        _durationMs <= 0 || w <= 0 ? 0 : Math.Clamp(ViewStartMs + Math.Clamp(x / w, 0, 1) * ViewSpanMs, 0, _durationMs);

    private DragEdge HitTestEdge(double x, double w)
    {
        if (!HasSelection || _durationMs <= 0 || w <= 0) return DragEdge.None;
        double dIn = Math.Abs(x - MsToX(_inMs, w));
        double dOut = Math.Abs(x - MsToX(_outMs, w));
        if (dIn <= EdgeHitPx && dOut <= EdgeHitPx)
            return dIn <= dOut ? DragEdge.In : DragEdge.Out;
        if (dIn <= EdgeHitPx) return DragEdge.In;
        if (dOut <= EdgeHitPx) return DragEdge.Out;
        return DragEdge.None;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_durationMs <= 0) return;

        Focus();
        var pos = e.GetPosition(this);
        var edge = HitTestEdge(pos.X, ActualWidth);
        if (edge != DragEdge.None)
        {
            _dragEdge = edge;
            _insideSelDown = false;
            _dragging = false;
            _savedInMs = _inMs;
            _savedOutMs = _outMs;
            CaptureMouse();
            Cursor = Cursors.SizeWE;
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        double ms = XToMs(pos.X, ActualWidth);

        if (e.ClickCount == 2)
        {
            DoubleClicked?.Invoke(ms);
            e.Handled = true;
            return;
        }

        // v1.0.4：按在已有选区「里面」→ 不是重新划段，而是准备把这一段拖出去
        if (HasSelection && ms >= _inMs && ms <= _outMs)
        {
            _insideSelDown = true;
            _dragOutRaised = false;
            _downPoint = pos;
            _dragStartMs = ms;
            CaptureMouse();
            e.Handled = true;
            return;
        }

        _insideSelDown = false;
        CaptureMouse();
        _dragging = true;
        _savedInMs = _inMs;
        _savedOutMs = _outMs;
        _dragStartMs = ms;
        e.Handled = true;
    }

    /// <summary>v1.0.4：按住选区块往外拖时，由外面负责把这一段做成切片并拖出去。</summary>
    public event Action<double, double>? SelectionDragOut;

    private bool _insideSelDown;
    private bool _dragOutRaised;
    private Point _downPoint;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_dragEdge != DragEdge.None)
        {
            double now = XToMs(e.GetPosition(this).X, ActualWidth);
            if (_dragEdge == DragEdge.In)
            {
                if (now > _outMs)
                {
                    (_inMs, _outMs) = (_outMs, now);
                    _dragEdge = DragEdge.Out;
                }
                else
                {
                    _inMs = now;
                }
            }
            else
            {
                if (now < _inMs)
                {
                    (_inMs, _outMs) = (now, _inMs);
                    _dragEdge = DragEdge.In;
                }
                else
                {
                    _outMs = now;
                }
            }
            InvalidateVisual();
            return;
        }

        // 按在选区里：移动超过阈值 = 拖出去，别改选区
        if (_insideSelDown)
        {
            if (!_dragOutRaised && e.LeftButton == MouseButtonState.Pressed)
            {
                var p = e.GetPosition(this);
                if (Math.Abs(p.X - _downPoint.X) > 6 || Math.Abs(p.Y - _downPoint.Y) > 6)
                {
                    _dragOutRaised = true;
                    ReleaseMouseCapture();

                    double a = _inMs, b = _outMs;
                    try { SelectionDragOut?.Invoke(a, b); }
                    finally { _insideSelDown = false; }
                    InvalidateVisual();
                }
            }
            return;
        }

        if (_dragging)
        {
            double now = XToMs(e.GetPosition(this).X, ActualWidth);
            double lo = Math.Min(_dragStartMs, now), hi = Math.Max(_dragStartMs, now);

            // 还没拖出阈值：只预览播放头，别把已定的入点/出点抹掉
            if (Math.Abs(hi - lo) * ActualWidth / Math.Max(1, ViewSpanMs) < MinDragPx)
            {
                PlayheadMs = now;
                return;
            }

            _inMs = lo;
            _outMs = hi;
            InvalidateVisual();
            return;
        }

        var nextHover = HitTestEdge(e.GetPosition(this).X, ActualWidth);
        if (nextHover != _hoverEdge)
        {
            _hoverEdge = nextHover;
            Cursor = _hoverEdge != DragEdge.None ? Cursors.SizeWE : Cursors.Cross;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_dragEdge == DragEdge.None && _hoverEdge != DragEdge.None)
        {
            _hoverEdge = DragEdge.None;
            Cursor = Cursors.Cross;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        if (_dragEdge != DragEdge.None)
        {
            _dragEdge = DragEdge.None;
            ReleaseMouseCapture();
            if (_outMs - _inMs <= 20)
            {
                _inMs = _savedInMs;
                _outMs = _savedOutMs;
            }
            _hoverEdge = HitTestEdge(e.GetPosition(this).X, ActualWidth);
            Cursor = _hoverEdge != DragEdge.None ? Cursors.SizeWE : Cursors.Cross;
            InvalidateVisual();
            InOutChanged?.Invoke(_inMs, _outMs);
            e.Handled = true;
            return;
        }

        // 按在选区里但没怎么动 = 只是点了一下：播放头移过去，选区不动
        if (_insideSelDown)
        {
            _insideSelDown = false;
            ReleaseMouseCapture();
            if (!_dragOutRaised)
            {
                double pos = XToMs(e.GetPosition(this).X, ActualWidth);
                PlayheadMs = pos;
                SeekRequested?.Invoke(pos);
                InvalidateVisual();
            }
            e.Handled = true;
            return;
        }

        if (!_dragging) return;

        _dragging = false;
        ReleaseMouseCapture();

        double end = XToMs(e.GetPosition(this).X, ActualWidth);
        double lo = Math.Min(_dragStartMs, end), hi = Math.Max(_dragStartMs, end);
        _inMs = lo;
        _outMs = hi;

        // 拖得太短 = 单击定位：只移播放头，**不改已有选区**
        bool isClick = Math.Abs(hi - lo) * ActualWidth / Math.Max(1, ViewSpanMs) < MinDragPx;
        if (isClick)
        {
            _inMs = _savedInMs;          // 已定的入点/出点保持不动
            _outMs = _savedOutMs;
            PlayheadMs = lo;
            SeekRequested?.Invoke(lo);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        InvalidateVisual();
        InOutChanged?.Invoke(_inMs, _outMs);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_dragEdge == DragEdge.None && !_dragging && !_insideSelDown) return;
        _dragEdge = DragEdge.None;
        _dragging = false;
        _insideSelDown = false;
        _dragOutRaised = false;
        _hoverEdge = DragEdge.None;
        Cursor = Cursors.Cross;
        InvalidateVisual();
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        _inMs = _outMs = 0;
        InvalidateVisual();
        InOutChanged?.Invoke(0, 0);
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_durationMs <= 0) return;

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            double next = e.Delta > 0 ? _zoom * 1.25 : _zoom / 1.25;
            Zoom = next;
            ZoomChanged?.Invoke(_zoom);
            e.Handled = true;
            return;
        }

        if (_zoom > 1.001)
        {
            _viewStartFrac = Math.Clamp(
                _viewStartFrac - Math.Sign(e.Delta) * ViewSpanFrac * 0.2,
                0,
                Math.Max(0, 1.0 - ViewSpanFrac));
            _barsSource = null;
            InvalidateVisual();
            e.Handled = true;
        }
    }
}
