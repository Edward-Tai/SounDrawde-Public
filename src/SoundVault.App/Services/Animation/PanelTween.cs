using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace SoundVault.App.Services.Animation;

/// <summary>
/// 面板开合的补间。
///
/// 两条经验都在这里固化：
/// 1. **不补间 ColumnDefinition.Width**（自定义 GridLength 动画在列上不生效），补间面板自身 Width；
/// 2. 面板变窄/变宽时**内容会重排**，所以补间期间把子元素宽度钉死、面板 ClipToBounds，
///    视觉上是"整块滑动 + 裁剪"，文字不会重排。
///    注意：**展开时要钉目标宽度**（不然钉成 0，内容在动画期间是空的，收尾才出现）。
/// </summary>
public static class PanelTween
{
    /// <param name="pinnedWidth">把内容钉在这个宽度：展开传目标宽度，收起传当前宽度。</param>
    public static void PinContent(FrameworkElement panel, double pinnedWidth)
    {
        if (panel is not Border border || border.Child is not FrameworkElement child) return;

        if (pinnedWidth < 1) pinnedWidth = panel.ActualWidth;

        panel.ClipToBounds = true;
        child.HorizontalAlignment = HorizontalAlignment.Left;
        child.Width = pinnedWidth;
    }

    public static void UnpinContent(FrameworkElement panel)
    {
        if (panel is not Border border || border.Child is not FrameworkElement child) return;

        child.ClearValue(FrameworkElement.WidthProperty);
        child.HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    /// <summary>补间元素宽度（列宽设 Auto，让它跟着走）。</summary>
    public static void AnimateElementWidth(FrameworkElement element, double toWidth, TimeSpan duration, Action? done = null)
    {
        if (element is null) return;

        double from = double.IsNaN(element.Width) ? element.ActualWidth : element.Width;

        if (!Services.Motion.Enabled || Math.Abs(from - toWidth) < 0.5)
        {
            element.BeginAnimation(FrameworkElement.WidthProperty, null);
            element.Width = toWidth;
            done?.Invoke();
            return;
        }

        var anim = new DoubleAnimationUsingKeyFrames
        {
            Duration = duration,
            FillBehavior = FillBehavior.HoldEnd
        };

        anim.KeyFrames.Add(new SplineDoubleKeyFrame(toWidth, duration, new KeySpline(0.4, 0, 0.2, 1)));

        anim.Completed += (_, _) =>
        {
            element.BeginAnimation(FrameworkElement.WidthProperty, null);
            element.Width = toWidth;
            done?.Invoke();
        };

        element.BeginAnimation(FrameworkElement.WidthProperty, anim);
    }
}
