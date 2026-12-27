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

    /// <summary>第二批已改用滿寬分段頁籤，不再繪製舊版底線缺口。</summary>
    private void UpdateTabStripLine() { }

    /// <summary>保留相容簽名（舊版底線頁籤寬度變動回呼）。</summary>
    private void DetailTabStrip_SizeChanged(object sender, SizeChangedEventArgs e) { }

    // ── 右下角的面板开关（对齐 Studio One 的浏览器按钮）────────────
    private void DetailToggle_Click(object sender, RoutedEventArgs e)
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
        if (DetailToggleBtn is not null)
            DetailToggleBtn.Style = (Style)FindResource(open ? "BtnPillOn" : "BtnPill");
        DetailToggleFill.SetResourceReference(Border.BackgroundProperty, open ? "Accent" : "TextSecondary");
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

