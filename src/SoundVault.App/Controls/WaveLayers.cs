using System.Windows;
using System.Windows.Media;

namespace SoundVault.App.Controls;

/// <summary>
/// 波形＋播放光標的圖層。柱子只畫一次並快取成點陣圖，播放時每幀只移動光標與裁切範圍，
/// 不必每幀重算整張波形幾何（寬視窗會因此掉到 30 幀）。
/// </summary>
internal sealed class WaveLayers : ContainerVisual
{
    /// <summary>不參與滑鼠命中，事件一律由所屬控制項接收。</summary>
    private sealed class Layer : DrawingVisual
    {
        protected override HitTestResult? HitTestCore(PointHitTestParameters p) => null;
        protected override GeometryHitTestResult? HitTestCore(GeometryHitTestParameters p) => null;
    }

    private readonly Layer _idle = new(), _played = new(), _marks = new(), _head = new();
    private readonly ContainerVisual _playedClip = new();
    private readonly RectangleGeometry _clip = new();
    private readonly BitmapCache _cache = new() { SnapsToDevicePixels = true };

    private Geometry? _bars;
    private Brush? _idleBrush, _playedBrush, _headBrush;
    private double _headLeft, _headWidth, _headHeight;

    public WaveLayers()
    {
        _idle.CacheMode = _cache;
        _played.CacheMode = _cache;
        _marks.CacheMode = _cache;
        _playedClip.Clip = _clip;
        _playedClip.Children.Add(_played);
        Children.Add(_idle);
        Children.Add(_playedClip);
        Children.Add(_marks);
        Children.Add(_head);
    }

    /// <summary>更新波形柱；內容沒變就不重畫。</summary>
    public void SetBars(Visual owner, Geometry? bars, Brush idle, Brush? played)
    {
        double scale = DeviceScale(owner);
        if (Math.Abs(_cache.RenderAtScale - scale) > 0.001) _cache.RenderAtScale = scale;

        if (ReferenceEquals(_bars, bars) && ReferenceEquals(_idleBrush, idle) && ReferenceEquals(_playedBrush, played)) return;
        _bars = bars;
        _idleBrush = idle;
        _playedBrush = played;
        using (var dc = _idle.RenderOpen()) if (bars is not null) dc.DrawGeometry(idle, null, bars);
        using (var dc = _played.RenderOpen()) if (bars is not null && played is not null) dc.DrawGeometry(played, null, bars);
    }

    /// <summary>重畫波形上方的靜態標記（分隔線、切點、入出點）。</summary>
    public DrawingContext OpenMarks() => _marks.RenderOpen();

    /// <summary>光標外形；left 為相對光標位置的左緣。</summary>
    public void SetHead(Brush brush, double left, double width, double height, Geometry? cap = null)
    {
        if (ReferenceEquals(_headBrush, brush) && _headLeft == left && _headWidth == width && _headHeight == height) return;
        _headBrush = brush;
        _headLeft = left;
        _headWidth = width;
        _headHeight = height;
        using var dc = _head.RenderOpen();
        dc.DrawRectangle(brush, null, new Rect(left, 0, width, height));
        if (cap is not null) dc.DrawGeometry(brush, null, cap);
    }

    /// <summary>每幀呼叫：playedWidth 為已播放範圍寬度，headX 為光標位置（null = 不顯示）。</summary>
    public void MoveHead(double playedWidth, double? headX, double height)
    {
        _clip.Rect = new Rect(0, 0, Math.Max(0, playedWidth), Math.Max(0, height));
        _head.Opacity = headX is null ? 0 : 1;
        if (headX is double x) _head.Offset = new Vector(x, 0);
    }

    /// <summary>實際像素倍率（螢幕 DPI × 介面縮放），快取依此解析度繪製才不會糊。</summary>
    private static double DeviceScale(Visual v)
    {
        double scale = VisualTreeHelper.GetDpi(v).DpiScaleX;
        if (PresentationSource.FromVisual(v)?.RootVisual is { } root && !ReferenceEquals(root, v) && root.IsAncestorOf(v))
            scale *= v.TransformToAncestor(root).TransformBounds(new Rect(0, 0, 100, 100)).Width / 100;
        return double.IsFinite(scale) && scale > 0 ? scale : 1;
    }
}
