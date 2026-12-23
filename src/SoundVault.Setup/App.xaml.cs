using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;

namespace SoundVault.Setup;

public partial class App : Application
{
    /// <summary>取 `--name value` 形式的参数值（没给返回 null）。</summary>
    private static string? ArgValue(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];

        return null;
    }

    /// <summary>从卸载注册表里读安装目录（用户没传 --dir 时用）。</summary>
    private static string? ReadInstallDirFromRegistry()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SoundVault")
                ?? Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SoundVault");

            var location = key?.GetValue("InstallLocation") as string;

            if (!string.IsNullOrWhiteSpace(location) && Directory.Exists(location)) return location;

            var uninstall = key?.GetValue("UninstallString") as string;

            if (!string.IsNullOrWhiteSpace(uninstall))
            {
                var dir = Path.GetDirectoryName(uninstall.Trim('"'));

                if (dir is not null && Directory.Exists(dir)) return dir;
            }
        }
        catch { }

        return null;
    }
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool Has(string flag) => e.Args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

        // 日志：安装/卸载全程留痕，失败时用户把日志发回来就能定位
        string mode =
            Has("--elevated") ? "提权安装" :
            Has("--update") ? "更新" :
            Has("--silent") ? "静默安装" :
            Has("--patch") ? "增量更新" : "安装";
        SetupLog.Start(mode, deferred: mode == "安装" || Has("--portable"));

        // ① 提权重开安装：聲淵安裝程式.exe --elevated <目录> → 带界面安装（有进度条、有完成提示）
        int elev = Array.FindIndex(e.Args, a => a.Equals("--elevated", StringComparison.OrdinalIgnoreCase));
        if (elev >= 0 && elev + 1 < e.Args.Length)
        {
            var target = Installer.ResolveInstallDir(e.Args[elev + 1]);
            SetupLog.Info("提权安装", $"目标={target} 管理员={SetupLog.IsElevated()}");
            var w = new SetupWindow();
            w.PresetTarget(target, autoStart: true, startMenu: !Has("--no-startmenu"), desktop: !Has("--no-desktop"), ai: Has("--ai"));
            MainWindow = w;
            w.Show();
            return;
        }

        // ①b 由聲淵下載後啟動的更新：--update <目錄> [--portable] → 原地更新，不問版本與位置
        if (ArgValue(e.Args, "--update") is { } updateDir && InstallLayout.LooksLikeApp(updateDir))
        {
            SetupLog.Info("更新", $"目標={updateDir} 可攜={Has("--portable")} 管理員={SetupLog.IsElevated()}");
            var w = new SetupWindow();
            w.PresetUpdate(Path.GetFullPath(updateDir), Has("--portable"));
            MainWindow = w;
            w.Show();
            return;
        }

        // ② 静默安装：--silent <目录> [--portable] [--no-startmenu] [--no-desktop]（验收 / 批量部署用）
        //    不会自动下载 .NET，也不会关闭正在运行的声渊：条件不满足就失败，退出代码 1
        int silent = Array.FindIndex(e.Args, a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase));
        if (silent >= 0 && silent + 1 < e.Args.Length)
        {
            try
            {
                var target = Installer.ResolveInstallDir(e.Args[silent + 1]);
                var portable = Has("--portable");
                SetupLog.Info("静默安装", $"目标={target} 可攜={portable}");

                if (!DotNetRuntime.IsDesktopRuntimeInstalled(out var detail))
                    throw new InvalidOperationException("缺少 .NET 10 桌面執行環境：" + detail);

                var place = InstallLayout.Check(target, portable, SetupWindow.RegisteredDir());
                if (place is InstallLayout.Location.IsStandard or InstallLayout.Location.IsPortable)
                    throw new InvalidOperationException("這個資料夾已有另一種版本的聲淵：" + target);

                Installer.Install(target, portable,
                    createStartMenu: !Has("--no-startmenu"), createDesktop: !Has("--no-desktop"), progress: (_, _) => { });
                SetupLog.Info("静默安装", "完成");
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "sv-install.txt"),
                    "OK dir=" + e.Args[silent + 1] + Environment.NewLine);
            }
            catch (Exception ex)
            {
                SetupLog.Error("静默安装", "失败", ex);
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "sv-install.txt"), "FAILED: " + ex + Environment.NewLine);
                Shutdown(1);
                return;
            }
            Shutdown();
            return;
        }

        // ③ 增量更新：--patch <zip> [--dir 安装目录] —— 只替换变了的文件
        var patchArg = ArgValue(e.Args, "--patch");

        if (patchArg is not null)
        {
            try
            {
                var dir = ArgValue(e.Args, "--dir") ?? ReadInstallDirFromRegistry() ?? AppContext.BaseDirectory;

                SetupLog.Info("增量更新", "补丁=" + patchArg + " 目录=" + dir);
                var summary = Patcher.Apply(patchArg, dir!, m => SetupLog.Info("增量更新", m));

                if (!Has("--yes"))
                    MessageBox.Show(summary + "\n\n可以直接启动声渊。", "声渊 · 增量更新",
                                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                SetupLog.Info("增量更新", "失败：" + ex);
                if (!Has("--yes"))
                    MessageBox.Show("补丁没能应用：" + ex.Message, "声渊 · 增量更新",
                                    MessageBoxButton.OK, MessageBoxImage.Error);
            }

            Shutdown();
            return;
        }

        // ④ 默认：显示安装界面
        var win = new SetupWindow();
        MainWindow = win;
        win.Show();
    }
}
