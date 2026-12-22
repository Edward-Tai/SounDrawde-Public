using System.Windows;

namespace SoundVault.App.Services;

/// <summary>
/// 字号的代码侧入口（规范 §3.1）：C# 里不许写 FontSize 字面量，一律用这里的值。
/// 值来自 Themes/Metrics.xaml（唯一来源），取不到时用规范里的默认值兜底。
/// </summary>
public static class Typo
{
    private static double Get(string key, double fallback)
        => Application.Current?.TryFindResource(key) is double d ? d : fallback;

    public static double CardMeta => Get("FontCardMeta", 10);
    public static double ListMeta => Get("FontListMeta", 10);
    public static double DetailSmall => Get("FontDetailSmall", 10.5);
    public static double Side => Get("FontSide", 11.5);
    public static double List => Get("FontList", 11.5);
    public static double Detail => Get("FontDetail", 11.5);
    public static double Card => Get("FontCard", 13);
    public static double Input => Get("FontInput", 14);
    public static double Section => Get("FontSection", 16);
    public static double Title => Get("FontTitle", 18);
    public static double Page => Get("FontPage", 22);
}
