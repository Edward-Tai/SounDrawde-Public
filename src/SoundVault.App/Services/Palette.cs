using System.Windows;
using System.Windows.Media;

namespace SoundVault.App.Services;

/// <summary>
/// 颜色兜底值唯一来源（规范 §3.7）。
///
/// 只服务于两类场景：
///  1. 自绘控件在资源字典尚未加载时取值（<see cref="Neutral"/>）；
///  2. 电平表的分段语义色（绿/黄/红）——跨主题锁死的语义色，规范 §3.7 第 2 条。
///
/// 注意：**兜底色要跟着主题走**。以前这里写死深色，浅色主题下自绘控件会突然冒出一块深底。
/// </summary>
public static class Palette
{
    /// <summary>资源缺失时的中性底色：优先读当前主题的 WindowBg，读不到才用深色兜底。</summary>
    public static Color Neutral => FromTheme("WindowBg") ?? Color.FromRgb(0x16, 0x1B, 0x24);

    /// <summary>电平表：安全区。</summary>
    public static readonly Color MeterGreen = Color.FromRgb(0x34, 0xD3, 0x99);

    /// <summary>电平表：注意区。</summary>
    public static readonly Color MeterYellow = Color.FromRgb(0xE8, 0xC5, 0x4E);

    /// <summary>电平表：过载区。</summary>
    public static readonly Color MeterRed = Color.FromRgb(0xF2, 0x6D, 0x6D);

    /// <summary>新手引导的压暗遮罩（浅色主题下减淡，否则会把白底压成一片灰）。</summary>
    public static Color OverlayDim =>
        AccentTheme.IsDarkSkin
            ? Color.FromArgb(0xB4, 0x05, 0x08, 0x0E)
            : Color.FromArgb(0x73, 0x05, 0x08, 0x0E);

    /// <summary>窗口底色兜底（云母不可用时）：同样跟着主题走。</summary>
    public static Color WindowFallback => FromTheme("WindowBg") ?? Color.FromArgb(0xFF, 0x0A, 0x0C, 0x10);

    private static Color? FromTheme(string key)
    {
        try
        {
            if (Application.Current?.Resources[key] is SolidColorBrush b) return b.Color;
        }
        catch
        {
            // 设计器 / 启动早期可能没有 Application，走兜底
        }

        return null;
    }
}
