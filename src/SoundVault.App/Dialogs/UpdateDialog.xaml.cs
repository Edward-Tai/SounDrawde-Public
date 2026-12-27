using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using SoundVault.App.Services;

namespace SoundVault.App.Dialogs;

/// <summary>發現新版本：顯示更新內容，並可下載、核對後交給安裝程式更新。</summary>
public partial class UpdateDialog : Window
{
    private readonly UpdateInfo _info;
    private readonly Store _store;
    private readonly bool _canInstall;
    private CancellationTokenSource? _cts;

    /// <summary>安裝程式已啟動，呼叫端要接著結束聲淵。</summary>
    public bool InstallStarted { get; private set; }

    public UpdateDialog(UpdateInfo info, Store store)
    {
        InitializeComponent();
        _info = info;
        _store = store;
        _canInstall = UpdateChecker.CanInstall(info) && UpdateInstaller.CanUpdateInPlace();

        VersionText.Text = $"{UpdateChecker.CurrentVersion} → {info.Version.TrimStart('v', 'V')}";
        var notes = UpdateChecker.ReleaseNotes(info.Notes);
        NotesText.Text = notes.Length > 0 ? notes : Lang.T("（这个版本没有附更新说明）");
        StatusText.Text = Lang.T(_canInstall
            ? "更新时会关闭声渊，设置与索引都会保留。"
            : "这份声渊无法自动更新，请到下载页取得安装档。");
        if (!_canInstall)
        {
            UpdateBtn.Content = Lang.T("打开下载页");
            UpdateBtn.IsEnabled = IsWebPage(info.Url);
        }

        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Closed += (_, _) => _cts?.Cancel();
    }

    /// <summary>顯示對話框；回傳 true 表示安裝程式已啟動，聲淵要結束。</summary>
    public static bool Ask(Window owner, UpdateInfo info, Store store)
    {
        var dlg = new UpdateDialog(info, store) { Owner = owner };
        dlg.ShowDialog();
        return dlg.InstallStarted;
    }

    private static bool IsWebPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp);

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        _store.SkippedUpdateVersion = _info.Version;
        _store.Save();
        Log.Info("更新", "略過版本 " + _info.Version);
        Close();
    }

    /// <summary>平常是「稍後」，下載中是「取消」。</summary>
    private void Later_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is { } cts) cts.Cancel();
        else Close();
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null) return;
        if (!_canInstall)
        {
            try { Process.Start(new ProcessStartInfo(_info.Url) { UseShellExecute = true }); Close(); }
            catch (Exception ex) { StatusText.Text = Lang.T("打不开浏览器：") + ex.Message; }
            return;
        }

        var cts = _cts = new CancellationTokenSource();
        SkipBtn.Visibility = Visibility.Collapsed;
        UpdateBtn.IsEnabled = false;
        LaterBtn.Content = Lang.T("取消");
        Progress.Value = 0;
        Progress.Visibility = Visibility.Visible;

        try
        {
            UpdateInstaller.CleanUp();
            string path = Path.Combine(UpdateInstaller.DownloadDir, Path.GetFileName(_info.AssetName));
            var progress = new Progress<double>(p =>
            {
                if (!ReferenceEquals(_cts, cts)) return;
                Progress.Value = p;
                StatusText.Text = $"{Lang.T("正在下载")}… {p * 100:0}%";
            });
            StatusText.Text = Lang.T("正在下载") + "…";
            await UpdateChecker.DownloadAsync(_info.AssetUrl, path, progress, cts.Token);

            StatusText.Text = Lang.T("正在核对安装档") + "…";
            string sha = await UpdateChecker.Sha256OfFileAsync(path, cts.Token);
            if (!sha.Equals(_info.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                UpdateInstaller.CleanUp();
                throw new InvalidDataException(Lang.T("安装档核对不符，已删除，没有安装。"));
            }
            cts.Token.ThrowIfCancellationRequested();

            UpdateInstaller.Launch(path);
            InstallStarted = true;
            Close();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            StatusText.Text = Lang.T("已取消下载。");
        }
        catch (Exception ex)
        {
            Log.Warn("更新", "更新失敗", ex);
            StatusText.Text = Lang.T("更新失败：") + ex.Message;
        }
        finally
        {
            _cts = null;
            cts.Dispose();
            Progress.Visibility = Visibility.Collapsed;
            SkipBtn.Visibility = Visibility.Visible;
            UpdateBtn.IsEnabled = true;
            LaterBtn.Content = Lang.T("稍后");
        }
    }

    private void Root_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        try { DragMove(); } catch { }
    }
}
