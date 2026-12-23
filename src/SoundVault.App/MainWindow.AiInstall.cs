using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SoundVault.App.Dialogs;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>在別人的電腦下載並安裝 AI（開發機的引擎自帶環境，不會走到這裡）。</summary>
public partial class MainWindow
{
    private AiInstaller? _aiInstaller;

    /// <summary>安裝程式勾選了「同時安裝 AI」：啟動後直接開始。</summary>
    public static bool PendingAiInstall { get; set; }

    internal AiInstaller? AiInstaller => _aiInstaller;

    /// <summary>聲淵附有引擎，但執行環境或模型還沒裝好（含缺檔、版本更新與正在安裝）。</summary>
    internal bool AiNeedsInstall => _aiInstaller is { } i
        && (i.IsRunning || _aiClient is { HasEngine: false }
            || (_aiClient is { UsesInstalledRuntime: true } && !i.IsInstalled));

    private void OpenAiSettings() => SettingsBtn_Click(SemanticPill, new RoutedEventArgs(), page: 6);

    /// <summary>先說明下載量與授權，同意後才開始。</summary>
    internal async Task ConfirmAndInstallAiAsync(Window owner)
    {
        if (_aiInstaller is not { IsRunning: false } installer) return;
        bool gpu = AiInstaller.HasNvidia(), needVc = !AiInstaller.HasVcRuntime();
        var (download, disk) = installer.Remaining(gpu, needVc);

        string body = Lang.T($"需要下载约 {AiInstaller.Gb(download)}，过程中需要约 {AiInstaller.Gb(disk)} 可用空间。\n下载时可以照常使用声渊，也可以随时停止、下次继续。")
            + "\n\n" + Lang.T(gpu
                ? "已侦测到 NVIDIA 显卡，会安装显卡加速版。"
                : "没有侦测到 NVIDIA 显卡，会安装处理器版；可以使用，但建立索引会慢很多。")
            + (needVc ? "\n" + Lang.T("还会安装微软 VC++ 运行组件到系统，Windows 会询问管理员权限。") : "")
            + "\n\n" + Lang.T("授权提醒：GLAP 模型内含 Meta 的 SONAR 文字模型，部分版本限非商业使用。商业使用前请先确认授权。");
        if (MessageDialog.Confirm(owner, Lang.T("安装 AI"), body, Lang.T("下载安装"), Lang.T("取消")))
            await InstallAiAsync();
    }

    internal async Task InstallAiAsync()
    {
        if (_aiInstaller is not { IsRunning: false } installer || _aiClient is null) return;

        // 修復時引擎可能正在使用要替換的檔案
        StopAiPolling();
        await _aiClient.StopAsync();
        _aiStatus = null;

        var tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        tick.Tick += (_, _) => RefreshSemanticPill();
        tick.Start();
        bool ok;
        try
        {
            var run = installer.RunAsync(AiInstaller.HasNvidia());
            RefreshSemanticPill();
            ok = await run;
        }
        finally { tick.Stop(); }

        if (_aiClient is null) return;      // 安裝途中關閉了聲淵
        _aiClient.RefreshEngine();
        RefreshSemanticPill();
        if (ok)
        {
            ShowToast(Lang.T("AI 已安装完成，请到「设置 → AI 与语义」建立索引"));
            await StartAiEngineAsync(silent: true);
        }
        else if (installer.Error.Length > 0)
            ShowToast(Lang.T("AI 安装失败：") + installer.Error);
    }

    /// <summary>AI 初始化完成後呼叫（不等音效庫掃描，大型音效庫要掃很久）：安裝程式已說明下載量並取得同意，直接開始並打開設定頁讓使用者看到進度。</summary>
    private void StartPendingAiInstall()
    {
        if (!PendingAiInstall) return;
        PendingAiInstall = false;
        if (!AiNeedsInstall) return;
        _ = InstallAiAsync();
        Dispatcher.BeginInvoke(OpenAiSettings, DispatcherPriority.ApplicationIdle);
    }
}
