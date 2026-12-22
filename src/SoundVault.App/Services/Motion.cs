using System;
using System.Windows;
using System.Windows.Media.Animation;

namespace SoundVault.App.Services;

/// <summary>
/// 动效唯一来源（规范 §2.3）：4 档时长 + 一条标准曲线。
///
/// 标准曲线 = cubic-bezier(0.4, 0, 0.2, 1)，
/// 在 WPF 里用 KeySpline(0.4, 0, 0.2, 1) 精确等价（不是近似）。
/// 系统关闭“显示动画”时（ClientAreaAnimation=false）全部降级为直接赋值。
///
/// 用法：Motion.Fade(panel, 0.0, Motion.Slow);
/// </summary>
public static class Motion
{
    public static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(150);
    public static readonly TimeSpan Base = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan Slow = TimeSpan.FromMilliseconds(320);
    public static readonly TimeSpan Slower = TimeSpan.FromMilliseconds(450);

    private static readonly KeySpline Standard = new(0.4, 0, 0.2, 1);

    /// <summary>系统是否允许动效（“减少动画”关掉时不补间）。</summary>
    public static bool Enabled => SystemParameters.ClientAreaAnimation;

    /// <summary>透明度淡入 / 淡出。</summary>
    public static void Fade(UIElement el, double to, TimeSpan? dur = null)
    {
        if (!Enabled)
        {
            el.BeginAnimation(UIElement.OpacityProperty, null);
            el.Opacity = to;
            return;
        }

        var d = dur ?? Base;
        var anim = new DoubleAnimationUsingKeyFrames { Duration = d, FillBehavior = FillBehavior.HoldEnd };
        anim.KeyFrames.Add(new SplineDoubleKeyFrame(to, d, Standard));
        el.BeginAnimation(UIElement.OpacityProperty, anim);
    }
}
