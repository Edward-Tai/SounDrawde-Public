using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SoundVault.App;

/// <summary>
/// 取色菜单的统一做法（v1.0.4.3，写进 UI-规范）：
///   每条前面一个 16×16 圆角色块（圆角 4），色块与文字间隔 8，
///   当前颜色打勾；最后固定「默认颜色」「自定义颜色…」两项。
/// 文件夹、群组、标签……凡是要改颜色的地方都走这里，别再各写一套。
/// </summary>
public partial class MainWindow
{
    private MenuItem ColorMenuItem(string hex, string cn, bool isCurrent, Action<string> onPick)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };

        row.Children.Add(new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(4),
            Background = BrushOf(hex, Brushes.Transparent),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });

        row.Children.Add(new TextBlock
        {
            Text = cn,
            FontSize = Services.Typo.Side,
            VerticalAlignment = VerticalAlignment.Center
        });

        var item = new MenuItem { Header = row, IsCheckable = true, IsChecked = isCurrent };
        item.Click += (_, _) => onPick(hex);
        return item;
    }

    /// <summary>
    /// 往一个「颜色」子菜单里填标准条目。
    /// </summary>
    /// <param name="colors">要列出来的颜色（hex, 显示名）；不传就用默认 8 色。</param>
    /// <param name="current">当前选中的 hex；空表示"默认"。</param>
    /// <param name="onDefault">给了就显示「默认颜色」。</param>
    /// <param name="onCustom">给了就显示「自定义颜色…」。</param>
    private void FillColorMenu(MenuItem root,
                               string? current,
                               Action<string> onPick,
                               IReadOnlyList<(string Hex, string Cn)>? colors = null,
                               Action? onDefault = null,
                               Action? onCustom = null)
    {
        var list = colors ?? PaletteColors;

        foreach (var (hex, cn) in list)
        {
            bool isCurrent = !string.IsNullOrEmpty(current) &&
                             string.Equals(current, hex, StringComparison.OrdinalIgnoreCase);
            root.Items.Add(ColorMenuItem(hex, cn, isCurrent, onPick));
        }

        if (onDefault is null && onCustom is null) return;

        root.Items.Add(new Separator());

        if (onDefault is not null)
        {
            var def = new MenuItem { Header = "默认颜色", IsCheckable = true, IsChecked = string.IsNullOrEmpty(current) };
            def.Click += (_, _) => onDefault();
            root.Items.Add(def);
        }

        if (onCustom is not null)
        {
            var custom = new MenuItem { Header = "自定义颜色…" };
            custom.Click += (_, _) => onCustom();
            root.Items.Add(custom);
        }
    }

    /// <summary>
    /// 把调色板变成菜单条目：默认那 8 个用中文名（蓝/紫/橙…），
    /// 自己加的颜色没有名字，才退回显示 #RRGGBB。
    /// </summary>
    private List<(string Hex, string Cn)> ColorChoices()
    {
        var list = new List<(string, string)>();

        foreach (var h in _store.TagPalette.Where(x => !string.IsNullOrWhiteSpace(x))
                                          .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var known = PaletteColors.FirstOrDefault(p =>
                string.Equals(p.Hex, h, StringComparison.OrdinalIgnoreCase));

            list.Add((h, string.IsNullOrEmpty(known.Hex) ? h : known.Name));
        }

        return list;
    }
}

