using System;
using System.Windows.Input;
using SoundVault.App.Services;

namespace SoundVault.App.Dialogs;

/// <summary>设置页推子：双击回默认（DAW 习惯）。</summary>
public partial class SettingsDialog
{
    private void Glass_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (GlassSlider is null) return;

        GlassSlider.Value = SurfaceTheme.Default;
        if (GlassText is not null) GlassText.Text = ((int)Math.Round(GlassSlider.Value * 100)) + "%";
    }

    private void Radius_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (RadiusSlider is null) return;

        RadiusSlider.Value = SurfaceTheme.DefaultRadius;
        if (RadiusText is not null) RadiusText.Text = RadiusSlider.Value.ToString("0.00") + "×";
    }
}