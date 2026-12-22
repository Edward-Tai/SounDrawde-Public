using System;
using System.Windows;
using System.Windows.Media.Animation;

namespace SoundVault.App.Services.Animation;

/// <summary>
/// 三次贝塞尔缓动，等价于 CSS 的 cubic-bezier(x1, y1, x2, y2)。
/// WPF 自带的 CubicEase 曲线是 (0.25,0.1,0.25,1)，和规范里的 (.4,0,.2,1) 不一样，所以自己实现。
/// </summary>
public sealed class SplineEase : EasingFunctionBase
{
    public double X1 { get; set; } = 0.4;
    public double Y1 { get; set; }
    public double X2 { get; set; } = 0.2;
    public double Y2 { get; set; } = 1;

    /// <summary>规范 §3.5 的标准曲线 cubic-bezier(0.4, 0, 0.2, 1)。</summary>
    public static SplineEase Standard() => new();

    protected override double EaseInCore(double normalizedTime)
    {
        // 解 x(t) = normalizedTime，再取 y(t)
        double t = SolveT(normalizedTime);
        return Cubic(t, Y1, Y2);
    }

    protected override Freezable CreateInstanceCore() => new SplineEase();

    private double SolveT(double x)
    {
        // 二分 + 牛顿混合，20 次足够精确到 1e-6
        double lo = 0, hi = 1, mid = x;

        for (int i = 0; i < 20; i++)
        {
            mid = (lo + hi) / 2;

            if (Cubic(mid, X1, X2) < x) lo = mid;
            else hi = mid;
        }

        return mid;
    }

    private static double Cubic(double t, double a, double b)
    {
        double mt = 1 - t;
        return 3 * mt * mt * t * a + 3 * mt * t * t * b + t * t * t;
    }
}
