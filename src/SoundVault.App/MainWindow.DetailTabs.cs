using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SoundVault.App;

/// <summary>
/// v1.0.4（需求 4.9）：右栏拆成「详细信息 / 标签」两个 tab，并支持用 ≡ 勾选要显示哪些面板。
/// 宽度拖动与整体关闭沿用 v1.0.3 的 DetailSplitter / DetailVisible，没有改动。
/// </summary>
public partial class MainWindow
{
    private string _detailTab = "info";

    private void DetailTabInfo_Click(object sender, RoutedEventArgs e) => ShowDetailTab("info");

    private void DetailTabTags_Click(object sender, RoutedEventArgs e) => ShowDetailTab("tags");

    /// <summary>切到某一页；被关掉的页会自动落到还开着的那个。</summary>
    /// <param name="save">启动恢复时传 false，避免立刻回写。</param>
    private void ShowDetailTab(string tab, bool save = true)
    {
        // v1.0.4.3：三个页签固定都在（详细信息 / 标签 / 音频处理），没有"显示/隐藏"开关
        // 「音频处理」页已删除（内容并入「效果」），旧配置落到「效果」
        if (tab == "proc") tab = "fx";
        if (tab != "info" && tab != "fx") tab = "tags";

        _detailTab = tab;

        if (DetailPaneInfo is not null) DetailPaneInfo.Visibility = tab == "info" ? Visibility.Visible : Visibility.Collapsed;
        SyncTagsPaneVisibility();   // 标签页要和"没选中"的空态互斥
        if (DetailPaneFx is not null) DetailPaneFx.Visibility = tab == "fx" ? Visibility.Visible : Visibility.Collapsed;

        SyncDetailPaneVisibility();

        // 页签头永远可见
        if (DetailTabInfoBtn is not null) DetailTabInfoBtn.Visibility = Visibility.Visible;
        if (DetailTabTagsBtn is not null) DetailTabTagsBtn.Visibility = Visibility.Visible;

        // 颜色全交给样式（Tag=on / 悬停各有一套），这里只管切状态
        if (DetailTabInfoBtn is not null) DetailTabInfoBtn.Tag = tab == "info" ? "on" : "off";
        if (DetailTabTagsBtn is not null) DetailTabTagsBtn.Tag = tab == "tags" ? "on" : "off";
        if (DetailTabFxBtn is not null) DetailTabFxBtn.Tag = tab == "fx" ? "on" : "off";

        if (tab == "fx" && _detailItem is not null) { if (_fxCurrentPath != _detailItem.FilePath) LoadFxChainsFor(_detailItem.FilePath); }
        if (DetailContent is not null)
        {
            // 标签页自己管滚动（分组区），外层不让滚；其它页照旧可滚
            DetailContent.VerticalScrollBarVisibility =
                System.Windows.Controls.ScrollBarVisibility.Auto;
        }

        if (tab == "tags")
        {
            Dispatcher.BeginInvoke(new Action(UpdateTagsPaneHeight), System.Windows.Threading.DispatcherPriority.Loaded);
            Dispatcher.BeginInvoke(new Action(UpdateTagsPaneHeight), System.Windows.Threading.DispatcherPriority.ContextIdle);
        }

        // 切页后滚动位置归零：否则从长内容（详细信息）切到短内容会停在空白处
        try { DetailContent?.ScrollToTop(); } catch { }

        UpdateTabStripLine();
        UpdateDetailTitleVisibility();

        if (save)
        {
            _store.DetailTab = tab;
            _store.Save();
        }
    }

    /// <summary>
    /// 标题块（名字 + 路径）只在「详细信息」页显示；
    /// 标签页里没必要再重复一次文件名，把版面让给标签本身。
    /// </summary>
    private void UpdateDetailTitleVisibility()
    {
        if (DetailTitleBlock is null) return;

        bool show = _detailItem is not null && _detailTab == "info";
        DetailTitleBlock.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 把「选中页签的位置」喂给底线控件：它据此把底线在选中项处断开，并把三边框画在那个位置上。
    /// 菜单位置变化（切页签、换语言、面板被关掉）都要重算一次。
    /// </summary>
    private void UpdateTabStripLine()
    {
        if (DetailTabLine is null || DetailTabStrip is null) return;

        var btn = _detailTab switch
        {
            "tags" => DetailTabTagsBtn,
            "fx"   => DetailTabFxBtn,      // v1.0.4.3：漏了这个分支 → 底线缺口会画到"详细信息"上
            _ => DetailTabInfoBtn
        };

        if (btn is null || btn.Visibility != Visibility.Visible || btn.ActualWidth <= 0)
        {
            DetailTabLine.ShowActiveBox = false;   // 没有可框的页签：只留一条通线
            DetailTabLine.GapOnly = false;
            DetailTabLine.InvalidateVisual();
            return;
        }

        try
        {
            var p = btn.TranslatePoint(new Point(0, 0), DetailTabStrip);
            DetailTabLine.ActiveLeft = Math.Round(p.X);
            DetailTabLine.ActiveWidth = Math.Round(btn.ActualWidth);

            // v1.0.4：边框由页签自己的模板画（只有一圈），这里只负责把底线断开 —— 不再画第二圈框（重线）
            DetailTabLine.ShowActiveBox = false;
            DetailTabLine.GapOnly = true;
            DetailTabLine.InvalidateVisual();

            // 诊断（SV_TABLINE_LOG=1）：把"按钮底边"和"线画在哪一行"量出来，肉眼看不准时用数字
            if (Environment.GetEnvironmentVariable("SV_TABLINE_LOG") == "1")
            {
                try
                {
                    var lineTop = DetailTabLine.TranslatePoint(new Point(0, 0), DetailTabStrip).Y;
                    Services.Log.Info("页签线",
                        $"按钮 x={p.X:0.0} y={p.Y:0.0} 高={btn.ActualHeight:0.0} 底边={p.Y + btn.ActualHeight:0.0} " +
                        $"| 线元素 y={lineTop:0.0} 高={DetailTabLine.ActualHeight:0.0} " +
                        $"| 线画在 y≈{lineTop + DetailTabLine.ActualHeight - 0.5:0.0} " +
                        $"| 缝={(lineTop + DetailTabLine.ActualHeight - 0.5) - (p.Y + btn.ActualHeight):0.0}px");
                }
                catch { }
            }
        }
        catch
        {
            DetailTabLine.ShowActiveBox = false;
            DetailTabLine.GapOnly = false;
        }
    }

    /// <summary>页签宽度一变（换语言、字号变化）就重新对齐。</summary>
    private void DetailTabStrip_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTabStripLine();

    // ── 右下角的面板开关（对齐 Studio One 的浏览器按钮）────────────
    private void DetailToggle_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ToggleDetailPanel();
    }

    /// <summary>右下角按钮 / Ctrl+D：收起或展开右侧面板；展开时没选中就显示空态。</summary>
    private void ToggleDetailPanel()
    {
        if (_detailOpen) { CloseDetail(); return; }

        _store.DetailVisible = true;
        _store.Save();

        if (_selected.Count == 1) ShowDetail(_selected.First());
        else ShowDetailEmpty();

        if (!_detailOpen) OpenDetail();     // 兜底：上面两条都没把面板打开时自己开
        UpdateDetailToggleVisual();
    }

    /// <summary>开关按钮的外观跟着面板开合走。</summary>
    private void UpdateDetailToggleVisual()
    {
        if (DetailToggleFill is null) return;

        bool open = _detailOpen;
        DetailToggleFill.Background = open ? TryBrush("Accent") : TryBrush("TextSecondary");
        DetailToggleFill.Opacity = open ? 1.0 : 0.35;
    }

    private Brush TryBrush(string key)
    {
        try
        {
            if (TryFindResource(key) is Brush b) return b;
        }
        catch { }
        return Brushes.Gray;
    }
}

