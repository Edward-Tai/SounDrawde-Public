using System;
using System.IO;
using System.Text;

namespace SoundVault.App;

/// <summary>自测（SV_UPDATE_TEST=1）：用本地 JSON 覆盖三种情况（有新版 / 已最新 / 地址错）。</summary>
public partial class MainWindow
{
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
