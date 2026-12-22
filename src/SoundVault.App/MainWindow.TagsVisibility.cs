using System.Windows;

namespace SoundVault.App;

/// <summary>
/// 右栏「标签」页现在是右栏内容格的直接子元素（不在 ScrollViewer 里），
/// 所以必须和"没选中时的空态"互斥：只有「当前是标签页 + 真的选中了音效」才显示它。
/// （owner 反馈：刚打开软件时空态文字和标签面板叠在一起了。）
/// </summary>
public partial class MainWindow
{
    private void SyncTagsPaneVisibility()
    {
        if (DetailPaneTags is null) return;

        bool hasSelection = _detailItem is not null;
        DetailPaneTags.Visibility = (_detailTab == "tags" && hasSelection)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (Environment.GetEnvironmentVariable("SV_TAGS_VIS") == "1")
            Services.Log.Info("标签可见性", $"tab={_detailTab} 有选中={hasSelection} → {DetailPaneTags.Visibility}");
    }

    /// <summary>
    /// 没选中音效时，右栏只能有空态：详细信息 / 标签 / 音频处理 / 效果 全部收起。
    /// （owner 反馈：没选声音，效果台还挂在那儿。）
    /// </summary>
    private void SyncDetailPaneVisibility()
    {
        bool hasSelection = _detailItem is not null;

        if (DetailEmpty is not null)
            DetailEmpty.Visibility = hasSelection ? Visibility.Collapsed : Visibility.Visible;

        if (!hasSelection)
        {
            if (DetailPaneInfo is not null) DetailPaneInfo.Visibility = Visibility.Collapsed;
            if (DetailPaneFx is not null) DetailPaneFx.Visibility = Visibility.Collapsed;
            if (DetailPaneTags is not null) DetailPaneTags.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>按"当前页签 + 有没有选中"重新摆一遍右栏各面板（选中音效后调用）。</summary>
    private void ReapplyDetailPanes()
    {
        bool has = _detailItem is not null;

        if (DetailPaneInfo is not null)
            DetailPaneInfo.Visibility = has && _detailTab == "info" ? Visibility.Visible : Visibility.Collapsed;


        if (DetailPaneFx is not null)
            DetailPaneFx.Visibility = has && _detailTab == "fx" ? Visibility.Visible : Visibility.Collapsed;

        if (DetailEmpty is not null)
            DetailEmpty.Visibility = has ? Visibility.Collapsed : Visibility.Visible;

        SyncTagsPaneVisibility();
    }
}
