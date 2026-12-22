using System.Windows;
using System.Windows.Controls;

namespace SoundVault.App.Services;

/// <summary>把资源键挂成"动态资源引用"，换肤时会自动跟着变（别用 FindResource 赋本地值）。</summary>
public static class UiRes
{
    public static void Set(FrameworkElement target, DependencyProperty property, string key) =>
        target.SetResourceReference(property, key);
}
