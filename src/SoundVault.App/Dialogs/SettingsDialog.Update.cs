using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoundVault.App.Services;

namespace SoundVault.App.Dialogs;

/// <summary>设置 → 关于 →「检查更新」的交互部分（需求 4.7）。</summary>
public partial class SettingsDialog
{
    private bool _checkingUpdate;

    private async void CheckUpdate_Click(object sender, MouseButtonEventArgs e)
    {
        if (_checkingUpdate) return;

        string feed = UpdateChecker.ResolveFeed(UpdateFeedBox?.Text);

        // 只有展开过「自定义更新源」才把内容写回设置，避免默认折叠时把已有地址清空
        if (UpdateFeedPanel?.Visibility == Visibility.Visible)
        {
            _store.UpdateFeedUrl = (UpdateFeedBox?.Text ?? "").Trim();
            _store.Save();
        }

        _checkingUpdate = true;

        try
        {
            if (CheckUpdateBtn is not null) CheckUpdateBtn.Opacity = 0.6;
            if (UpdateStatusText is not null) UpdateStatusText.Text = Lang.T("正在检查…");

            var result = await UpdateChecker.CheckAsync(feed);

            if (UpdateStatusText is not null)
            {
                UpdateStatusText.Text = result.Status switch
                {
                    UpdateStatus.Newer => "🆕 " + Lang.T(result.Message),
                    UpdateStatus.UpToDate => "✅ " + Lang.T(result.Message),
                    UpdateStatus.NoFeed => "⚠ " + Lang.T(result.Message),
                    _ => "❌ " + Lang.T(result.Message)
                };
            }

            Log.Info("更新", result.Status + "：" + result.Message);

            if (result.Status == UpdateStatus.Newer && result.Info is not null)
            {
                string body = result.Message;
                if (result.Info.Notes.Length > 0) body += "\n\n更新内容：\n" + result.Info.Notes;
                body += result.Info.Url.Length > 0
                    ? "\n\n要现在打开下载页吗？"
                    : "\n\n（更新源里没给下载页地址）";

                bool hasUrl = result.Info.Url.Length > 0;
                var answer = MessageBox.Show(this, body, "发现新版本",
                    hasUrl ? MessageBoxButton.YesNo : MessageBoxButton.OK,
                    MessageBoxImage.Information);

                if (hasUrl && answer == MessageBoxResult.Yes)
                {
                    try { Process.Start(new ProcessStartInfo(result.Info.Url) { UseShellExecute = true }); }
                    catch (Exception ex) { MessageBox.Show(this, "打不开浏览器：" + ex.Message, Lang.T("声渊")); }
                }
            }
            else if (result.Status == UpdateStatus.Failed || result.Status == UpdateStatus.NoFeed)
            {
                MessageBox.Show(this, Lang.T(result.Message), "检查更新", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("更新", "检查更新异常", ex);
            if (UpdateStatusText is not null) UpdateStatusText.Text = Lang.T("❌ 检查失败：") + ex.Message;
        }
        finally
        {
            _checkingUpdate = false;
            if (CheckUpdateBtn is not null) CheckUpdateBtn.Opacity = 1;
        }
    }

    /// <summary>展开 / 收起「自定义更新源」（默认收起，普通用户不用管）。</summary>
    private void ToggleFeedBox_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (UpdateFeedPanel is null) return;

        bool show = UpdateFeedPanel.Visibility != Visibility.Visible;
        UpdateFeedPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        if (show && UpdateFeedBox is not null)
        {
            UpdateFeedBox.Text = _store.UpdateFeedUrl;
            UpdateFeedBox.Focus();
            UpdateFeedBox.CaretIndex = UpdateFeedBox.Text.Length;
        }
    }
}
