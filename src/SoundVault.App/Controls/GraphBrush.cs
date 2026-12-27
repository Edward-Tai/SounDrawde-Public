using System;
using System.Windows;
using System.Windows.Media;
using SoundVault.App.Services;

namespace SoundVault.App.Controls;

/// <summary>
/// 自绘控件取色的唯一入口（规范 §3.7 / B1）。
///
/// 旧写法是每个调用点写 `Color.FromRgb(...)` 当兜底 —— 那等于把调色板复制到十几处。
/// 现在统一：优先读皮肤资源，读不到就退到 <see cref="Palette"/> 里的中性值；
/// 业务代码里不再出现颜色字面量。
/// </summary>
internal static class GraphBrush
{
    public static Brush Get(FrameworkElement el, string key, Color? fallback = null)
    {
        if (el.TryFindResource(key) is Brush b) return b;

        var s = new SolidColorBrush(fallback ?? Palette.Neutral);
        s.Freeze();
        return s;
    }

    public static Brush Get(FrameworkElement el, string key) => Get(el, key, null);

    private static readonly DashStyle GridDash = CreateGridDash();

    private static DashStyle CreateGridDash()
    {
        var d = new DashStyle(new double[] { 2, 3 }, 0);
        d.Freeze();
        return d;
    }

    /// <summary>自绘网格（曲线控件共用）。</summary>
    public static void DrawGrid(DrawingContext dc, double w, double h, Brush grid, int rows, int cols)
    {
        var pen = new Pen(grid, 1) { DashStyle = GridDash };
        if (pen.CanFreeze) pen.Freeze();

        for (int i = 1; i < rows; i++)
        {
            double y = h * i / rows;
            dc.DrawLine(pen, new Point(0, y), new Point(w, y));
        }

        for (int i = 1; i < cols; i++)
        {
            double x = w * i / cols;
            dc.DrawLine(pen, new Point(x, 0), new Point(x, h));
        }
    }
}
