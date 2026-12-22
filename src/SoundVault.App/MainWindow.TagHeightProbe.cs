using System;
using System.Windows.Threading;

namespace SoundVault.App;

/// <summary>自测（SV_TAGHEIGHT=1）：切到「标签」页，看底部那排是否被顶到面板底部。</summary>
public partial class MainWindow
{
    internal void RunTagHeightProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_TAGHEIGHT") != "1") return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                if (_all.Count > 0) { _selection.SelectOnly(_all[0]); ApplySelection(); }
                OpenDetail();
                ShowDetailTab("tags");

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        UpdateTagsPaneHeight();
                        Services.Log.Info("标签高度",
                            $"viewport={DetailContent?.ViewportHeight:0} actual={DetailContent?.ActualHeight:0} " +
                            $"pane={DetailPaneTags?.Height:0} 底部区高度={TagModeHint?.ActualHeight:0}");
                    }
                    catch (Exception ex) { Services.Log.Warn("标签高度", "二次失败", ex); }
                }), DispatcherPriority.ContextIdle);
            }
            catch (Exception ex) { Services.Log.Warn("标签高度", "失败", ex); }
        }), DispatcherPriority.Background);
    }
}
