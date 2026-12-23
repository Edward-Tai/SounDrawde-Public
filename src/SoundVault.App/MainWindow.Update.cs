using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using SoundVault.App.Dialogs;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>啟動時檢查更新；自测（SV_UPDATE_TEST=1）：用本地 JSON 覆盖三种情况（有新版 / 已最新 / 地址错）。</summary>
public partial class MainWindow
{
    /// <summary>啟動後在背景檢查新版本；連不上、已是最新或使用者略過的版本都不打擾。</summary>
    private async Task CheckUpdateOnStartAsync()
    {
        if (BackgroundMode) return;
        try
        {
            _ = Task.Run(UpdateInstaller.CleanUp);
            if (!_store.CheckUpdateOnStart) return;

            await Task.Delay(TimeSpan.FromSeconds(3));
            var result = await UpdateChecker.CheckAsync(UpdateChecker.ResolveFeed(_store.UpdateFeedUrl));
            Log.Info("更新", $"啟動檢查 {result.Status}：{result.Message}");
            if (result.Status != UpdateStatus.Newer || result.Info is not { } info) return;
            if (UpdateChecker.SameVersion(info.Version, _store.SkippedUpdateVersion)) return;

            // 主視窗收在系統匣，或正開著其他對話框時，等使用者回到主視窗再問
            while (!IsVisible || WindowState == WindowState.Minimized
                   || Application.Current.Windows.OfType<Window>().Any(w => w.Owner == this && w.IsVisible))
            {
                await Task.Delay(1000);
                if (_quitting || _loadsClosed) return;
            }
            if (_quitting || _loadsClosed) return;

            if (UpdateDialog.Ask(this, info, _store)) QuitForUpdate();
        }
        catch (Exception ex) { Log.Warn("更新", "啟動檢查更新異常", ex); }
    }

    /// <summary>安裝程式已啟動：真正結束程式（不縮到系統匣），讓它能替換檔案。</summary>
    internal void QuitForUpdate() => QuitApp();

    internal void RunUpdateProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_UPDATE_TEST") != "1") return;

        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "sv-update");
            Directory.CreateDirectory(dir);

            string newer = Path.Combine(dir, "newer.json");
            File.WriteAllText(newer,
                "{\"version\":\"99.0.0\",\"notes\":\"测试用：修了 A，加了 B\",\"url\":\"https://example.com/download\"}",
                new UTF8Encoding(false));

            string same = Path.Combine(dir, "same.json");
            File.WriteAllText(same,
                "{\"version\":\"" + UpdateCheckerCurrent + "\",\"notes\":\"\",\"url\":\"\"}",
                new UTF8Encoding(false));

            string missing = Path.Combine(dir, "nope.json");

            void Try(string name, string feed)
            {
                var r = Services.UpdateChecker.CheckAsync(feed).GetAwaiter().GetResult();
                Services.Log.Info("更新自测", $"{name} → {r.Status}：{r.Message}");
            }

            Try("有新版", newer);
            Try("已最新", same);
            Try("地址错", missing);
            Try("没填", "");

            // 真实更新源（GitHub releases/latest）
            var real = Services.UpdateChecker.CheckAsync(Services.UpdateChecker.DefaultFeedUrl).GetAwaiter().GetResult();
            Services.Log.Info("更新自测", $"GitHub → {real.Status}：{real.Message}；远端版本={real.Info?.Version} 链接={real.Info?.Url}");
        }
        catch (Exception ex) { Services.Log.Warn("更新自测", "异常", ex); }
    }

    private static string UpdateCheckerCurrent => Services.UpdateChecker.CurrentVersion;
}
