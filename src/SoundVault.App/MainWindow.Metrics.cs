using System;
using System.Windows;
using System.Windows.Media;

namespace SoundVault.App;

/// <summary>
/// 界面尺寸相关的统一入口（需求 4.16 第一步）：
/// 全局缩放 / 列表行高 / 卡片高度。改完立刻生效，写入 store。
/// </summary>
public partial class MainWindow
{
    internal static readonly double[] UiScaleSteps = { 0.9, 1.0, 1.1, 1.25 };

    /// <summary>字号倍率只允许 0.85~1.4，别让手改 store 搞出负数。</summary>
    private static double SafeScale(double v) => v < 0.5 || v > 2.0 ? 1.0 : v;

    /// <summary>自测（SV_UI_TEST=1）：把算出来的资源值写日志，肉眼之外留个数。</summary>
    internal void RunMetricsProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_UI_TEST") != "1") return;
        if (Application.Current?.Resources is not { } res) return;

        string V(string k) => res[k] is double d ? d.ToString("0.##") : "(缺)";

        Services.Log.Info("界面自测",
            $"缩放={_store.UiScale:0.##} 行高={V("RowHeight")} 左栏行高={V("SidebarRowHeight")} 卡片={V("CardHeight")}/{V("CardCellHeight")} " +
            $"字号 左栏={V("FontSide")} 卡片={V("FontCard")}/{V("FontCardMeta")} " +
            $"列表={V("FontList")}/{V("FontListMeta")} 右栏={V("FontDetail")}/{V("FontDetailSmall")} " +
            $"字体={FontFamily?.Source}");
    }

    /// <summary>子資料夾卡片條與清單並存時的高度上限：兩列卡片＋上下內距，多了自己捲動。</summary>
    private double FolderStripMaxHeight() => 2 * (double)FindResource("FolderCellHeight") + FolderScroll.Padding.Top + FolderScroll.Padding.Bottom;

    /// <summary>把 store 里的界面尺寸套到资源和窗口上。</summary>
    internal void ApplyUiMetrics()
    {
        double scale = _store.UiScale;
        if (scale < 0.5 || scale > 2) scale = 1.0;

        if (Application.Current?.Resources is { } res)
        {
            double row = _store.ListRowHeight;
            if (row < 24 || row > 80) row = 46;
            res["RowHeight"] = row;
            res["ListRowMargin"] = row <= 32 ? new Thickness(0, 1, 0, 1) : new Thickness(0, 2, 0, 2);
            res["ListWaveHeight"] = row <= 32 ? Math.Max(18, row - 6) : 28.0;

            double sideRow = _store.SidebarRowHeight;
            if (sideRow < 20 || sideRow > 48) sideRow = 26;
            res["SidebarRowHeight"] = sideRow;
            res["SidebarRowMargin"] = sideRow <= 26 ? new Thickness(0, 1, 0, 1) : new Thickness(0, 2, 0, 2);

            // 分区字号：倍率 × 规范基准值（需求 4.16 第二步）
            double sSide = SafeScale(_store.FontSideScale);
            double sCard = SafeScale(_store.FontCardScale);
            double sList = SafeScale(_store.FontListScale);
            double sDetail = SafeScale(_store.FontDetailScale);

            res["FontSide"] = Math.Round(11.5 * sSide, 2);
            res["FontCard"] = Math.Round(12 * sCard, 2);
            double folderCard = Math.Ceiling((double)res["FontCard"] * 1.5) + 2;      // 一行字高 + 上下框線
            res["FolderCardHeight"] = folderCard;
            res["FolderCellHeight"] = folderCard + 8;                                  // 卡片上下外距各 4
            if (!double.IsInfinity(FolderScroll.MaxHeight)) FolderScroll.MaxHeight = FolderStripMaxHeight();
            res["FontCardMeta"] = Math.Round(10 * sCard, 2);
            res["FontList"] = Math.Round(11.5 * sList, 2);
            res["FontListMeta"] = Math.Round(10 * sList, 2);
            res["FontListBadge"] = Math.Round(9 * sList, 2);
            res["FontDetail"] = Math.Round(11.5 * sDetail, 2);
            res["FontDetailSmall"] = Math.Round(10.5 * sDetail, 2);
            res["AssetNameFontWeight"] = _store.BoldFileName ? FontWeights.SemiBold : FontWeights.Normal;
        }

        // 界面字体（需求 4.16 第三步）：只换正文字体，图标字体 / 等宽字体在各自模板里写死，不受影响
        try
        {
            string fam = (_store.UiFontFamily ?? "").Trim();
            FontFamily = fam.Length == 0
                ? new FontFamily("Microsoft YaHei UI")
                : new FontFamily(fam);
        }
        catch { /* 字体名无效就用默认 */ }

        // 卡片高度：基数 + UCS 标签的额外高度
        ApplyUcsCardMetrics();

        try
        {
            Root.LayoutTransform = Math.Abs(scale - 1.0) < 0.001
                ? Transform.Identity
                : new ScaleTransform(scale, scale);

            // 缩放后内容变大，仅在未自订过视窗尺寸时自动放大
            if (!_store.WinWidth.HasValue && Math.Abs(scale - 1.0) > 0.001 && WindowState == WindowState.Normal)
            {
                var wa = SystemParameters.WorkArea;
                Width = Math.Min(1280 * scale, wa.Width - 40);
                Height = Math.Min(800 * scale, wa.Height - 40);
            }
        }
        catch { /* 还没建好就不管 */ }
    }
}




