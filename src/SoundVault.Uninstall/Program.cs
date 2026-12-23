using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SoundVault.App.Services;
using SoundVault.Setup;

namespace SoundVault.Uninstall;

/// <summary>
/// 声渊卸载器（独立小程序，几十 KB）。
///
/// 以前卸载器是"把 127 MB 的安装包复制一份改名成 解除安裝.exe"，光卸载器就比主程序还大。
/// 现在改成这个独立项目：只做三件事 —— 删快捷方式、删注册表、删声渊自己的文件（照 manifest.json）。
/// 声渊还开着就请用户先关，不强制结束；data\ 与用户放进来的文件一律保留。
///
/// 用法：
///   解除安裝.exe                  → 弹确认框
///   解除安裝.exe --uninstall --yes → 静默卸载（安装器升级时用）
///   解除安裝.exe --dir "D:\x"      → 指定目录（默认用自己所在的目录）
/// </summary>
internal static class Program
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SoundVault";
    private const string AppLinkName = "聲淵.lnk";

    [STAThread]
    private static int Main(string[] args)
    {
        var silent = args.Any(a => a.Equals("--yes", StringComparison.OrdinalIgnoreCase));
        var dir = ReadArg(args, "--dir") ?? AppContext.BaseDirectory.TrimEnd('\\');

        const string title = "解除安裝 聲淵";

        if (!LooksLikeInstallDir(dir))
        {
            if (!silent)
                MessageBox(IntPtr.Zero, $"這個位置看起來不是聲淵的安裝資料夾，為了安全沒有刪除：\n\n{dir}", title, 0x00000030);
            return Abort(2, "not-install-dir", dir);
        }

        // 可攜版的資料和程式在同一個資料夾，由使用者自己決定整個刪掉
        if (File.Exists(Path.Combine(dir, InstallLayout.PortableMarker)))
        {
            if (!silent)
                MessageBox(IntPtr.Zero, $"這是可攜版，不需要解除安裝。\n\n確定不再使用時，直接刪除整個資料夾即可（設定與索引也在裡面）：\n\n{dir}", title, 0x00000040);
            return Abort(4, "portable", dir);
        }

        if (!silent)
        {
            var answer = MessageBox(IntPtr.Zero,
                $"要從這台電腦解除安裝「聲淵」嗎？\n\n安裝位置：{dir}\n\n" +
                "只會移除程式；音效庫設定、評分、標籤、收藏與索引都會保留。",
                title,
                0x00000004 /* MB_YESNO */ | 0x00000040 /* MB_ICONINFORMATION */);

            if (answer != 6 /* IDYES */) return 0;
        }

        // ① 声渊还开着：请用户自己关（可能有没存的东西），静默模式直接放弃
        while (InstallLayout.RunningFrom(dir) > 0)
        {
            if (silent) return Abort(3, "app-running", dir);

            if (MessageBox(IntPtr.Zero,
                    "聲淵正在執行，請先退出再按「重試」。\n\n如果關掉視窗後還在系統匣（工作列右下角），請在圖示上按右鍵退出。",
                    title, 0x00000005 /* MB_RETRYCANCEL */ | 0x00000030) != 4 /* IDRETRY */) return 0;
        }

        // AI 環境與模型很大，而且可以重新下載：另外問，預設保留。由目前的使用者自己刪，不交給提權後的程序（可能是另一個帳號）
        var aiFolders = silent ? new List<string>() : InstallLayout.AiDownloadedFolders(InstallLayout.AiDir(null));
        if (aiFolders.Count > 0)
        {
            long bytes = 0;
            foreach (var folder in aiFolders)
                try { bytes += new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); } catch { }

            if (MessageBox(IntPtr.Zero,
                    $"要一併刪除 AI 執行環境與模型嗎？可以空出約 {bytes / 1e9:0.0} GB。\n\n" +
                    "以後要用時需要重新下載。已建立的 AI 索引會保留。\n\n" + string.Join("\n", aiFolders),
                    title, 0x00000004 /* MB_YESNO */ | 0x00000020 /* MB_ICONQUESTION */ | 0x00000100 /* 預設「否」*/) != 6)
                aiFolders.Clear();
        }

        // 装在 Program Files 这类受保护的位置：要管理员权限才删得动，换成提权的自己来做
        if (!CanWriteTo(dir) && !args.Contains("--elevated"))
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath ?? "", $"--yes --elevated --dir \"{dir}\"")
                { UseShellExecute = true, Verb = "runas" });
                p?.WaitForExit();
                if (p?.ExitCode == 0)
                    foreach (var folder in aiFolders) Try(new List<string>(), () => Directory.Delete(folder, recursive: true));
                if (!silent)
                    MessageBox(IntPtr.Zero, p?.ExitCode == 0 ? "已解除安裝。" : "解除安裝沒有完成，請重試。", title, 0x00000040);
                return p?.ExitCode ?? 1;
            }
            catch
            {
                if (!silent) MessageBox(IntPtr.Zero, "沒有取得系統管理員權限，聲淵沒有被移除。", title, 0x00000030);
                return Abort(5, "no-permission", dir);
            }
        }

        var errors = new List<string>();

        // ② 快捷方式与 ③ 注册表：只在登记的位置就是本目录（或没有登记）时才删，别动到另一份安装
        var registered = "";
        Try(errors, () =>
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            registered = key?.GetValue("InstallLocation") as string ?? "";
        });

        if (registered.Length == 0 || InstallLayout.SameDir(registered, dir))
        {
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            foreach (var link in new[] { AppLinkName, InstallLayout.OldLinkName })
            {
                Try(errors, () => DeleteFile(Path.Combine(desktop, link)));
                Try(errors, () => DeleteFile(Path.Combine(programs, link)));
            }
            Try(errors, () => DeleteFile(Path.Combine(programs, InstallLayout.OldMenuFolder, InstallLayout.OldLinkName)));      // 很旧的版本放在同名文件夹里
            Try(errors, () =>
            {
                var folder = Path.Combine(programs, InstallLayout.OldMenuFolder);
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            });
            Try(errors, () => Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false));
        }

        // ④ 删程序文件：只删清单里声渊自己的文件；正在运行的自己留到最后交给 cmd
        var self = Environment.ProcessPath ?? "";
        var files = InstallLayout.ProgramFiles(dir);

        foreach (var file in files)
        {
            if (string.Equals(file, self, StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(file); }
            catch (Exception ex) { errors.Add(Path.GetFileName(file) + "：" + ex.Message); }
        }
        InstallLayout.RemoveEmptyFolders(dir, files);
        foreach (var folder in aiFolders) Try(errors, () => Directory.Delete(folder, recursive: true));

        var leftover = Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir)
            .Any(e => !string.Equals(e, self, StringComparison.OrdinalIgnoreCase));

        if (silent)
        {
            // 给安装器/自测用的结果标记（和旧版行为一致）
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "sv-uninstall.txt"),
                    $"OK leftover={leftover} dir={dir}{Environment.NewLine}" +
                    (errors.Count > 0 ? string.Join(Environment.NewLine, errors) : ""));
            }
            catch { }
        }

        if (!silent)
            MessageBox(IntPtr.Zero, errors.Count > 0
                    ? "已解除安裝，但有幾項沒有刪除：\n\n" + string.Join("\n", errors.Take(6))
                    : leftover
                        ? $"已解除安裝。\n\n資料夾裡還有不屬於聲淵程式的檔案，所以保留：\n{dir}"
                        : $"已解除安裝。\n\n評分、標籤與索引保留在下面的資料夾，需要完全清除時可以自行刪除：\n{DataLocation.Resolve(DataLocation.Root)}",
                title, 0x00000040 /* MB_ICONINFORMATION */);

        // 最后删自己（等到所有卸载窗口都关掉、文件放开为止），再删安装目录：rmdir 不带 /s，只有空目录才删得掉，不会带走用户的文件
        if (self.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase))
            Try(errors, () => Process.Start(new ProcessStartInfo("cmd.exe",
                $"/c (for /l %i in (1,1,120) do @if exist \"{self}\" (ping -n 2 127.0.0.1 >nul & del /f /q \"{self}\")) & rmdir \"{dir}\"")
            { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() })?.Dispose());
        else
            Try(errors, () => { if (Directory.Exists(dir) && !leftover) Directory.Delete(dir); });

        return 0;
    }

    private static int Abort(int code, string reason, string dir)
    {
        try
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "sv-uninstall.txt"), $"ABORT {reason} dir={dir}{Environment.NewLine}");
        }
        catch { }
        return code;
    }

    private static bool CanWriteTo(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".sv-probe-" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    private static void Try(List<string> errors, Action action)
    {
        try { action(); }
        catch (Exception ex) { errors.Add(ex.Message); }
    }

    private static void DeleteFile(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>读 "--dir 值"：值里可能带空格（"D:\我的 音效\声渊"），要把后续片段拼回去。</summary>
    private static string? ReadArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].Equals(name, StringComparison.OrdinalIgnoreCase)) continue;

            var parts = new List<string>();

            for (int j = i + 1; j < args.Length && !args[j].StartsWith("--", StringComparison.Ordinal); j++)
                parts.Add(args[j]);

            return parts.Count == 0 ? null : string.Join(" ", parts);
        }

        return null;
    }

    /// <summary>
    /// 安全闸：只允许删"看起来确实是声渊安装目录"的地方。
    /// 防止 --dir 传错（或被路径里的空格截断）时误删别的目录 —— 这条比什么都重要。
    /// </summary>
    private static bool LooksLikeInstallDir(string dir)
    {
        try
        {
            var full = Path.GetFullPath(dir).TrimEnd('\\');

            // 盘根 / 用户目录 / 系统目录一律拒绝
            if (full.Length <= 3) return false;
            if (full.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return false;
            if (full.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase)) return false;

            // 必须能找到主程序或主程序集
            return InstallLayout.LooksLikeApp(full);
        }
        catch
        {
            return false;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);
}
