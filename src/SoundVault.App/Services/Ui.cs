using System.Windows;
using System.Windows.Media;

namespace SoundVault.App.Services;

/// <summary>
/// 控件级可覆盖参数的挂载点（规范 §2.1 / B2）。
///
/// 目前只有圆角：按钮模板统一只有一个，但"页内 R6 / 弹窗 R8"要靠样式覆盖，
/// 所以把圆角做成附加属性，样式里 `Setter Property="ui:Ui.Corner"` 就能改。
/// </summary>
public static class Ui
{
    public static readonly DependencyProperty CornerProperty =
        DependencyProperty.RegisterAttached(
            "Corner",
            typeof(CornerRadius),
            typeof(Ui),
            new FrameworkPropertyMetadata(new CornerRadius(6), FrameworkPropertyMetadataOptions.Inherits));

    public static CornerRadius GetCorner(DependencyObject d) => (CornerRadius)d.GetValue(CornerProperty);

    public static void SetCorner(DependencyObject d, CornerRadius value) => d.SetValue(CornerProperty, value);
}
