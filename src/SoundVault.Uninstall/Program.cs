using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SoundVault.Uninstall;

/// <summary>
/// 音匣卸载器（独立小程序，几十 KB）。
///
/// 以前卸载器是"把 127 MB 的安装包复制一份改名成 卸载 音匣.exe"，光卸载器就比主程序还大。
/// 现在改成这个独立项目：只做四件事 —— 结束进程、删快捷方式、删注册表、删目录。
///
/// 用法：
///   卸载 音匣.exe                  → 弹确认框
///   卸载 音匣.exe --uninstall --yes → 静默卸载（安装器升级时用）
///   卸载 音匣.exe --dir "D:\x"      → 指定目录（默认用自己所在的目录）
/// </summary>
internal static class Program
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SoundVault";
    private const string AppLinkName = "音匣 SoundVault.lnk";

    [STAThread]
    private static int Main(string[] args)
    {
        var silent = args.Any(a => a.Equals("--yes", StringComparison.OrdinalIgnoreCase));
        var dir = ReadArg(args, "--dir") ?? AppContext.BaseDirectory.TrimEnd('\\');

        if (!silent)
        {
            var answer = MessageBox(IntPtr.Zero,
                $"要从这台电脑上卸载「音匣 SoundVault」吗？\n\n安装位置：{dir}\n\n" +
                "只会删掉程序本身；你的库、评分、标签和索引（%LOCALAPPDATA%\\SoundVault）会保留。",
                "卸载 音匣 SoundVault",
                0x00000004 /* MB_YESNO */ | 0x00000040 /* MB_ICONINFORMATION */);

            if (answer != 6 /* IDYES */) return 0;
        }

        if (!LooksLikeInstallDir(dir))
        {
            if (!silent)
                MessageBox(IntPtr.Zero, $"这个位置看起来不像是音匣的安装目录，为了安全没有删除：\n\n{dir}",
                    "卸载 音匣 SoundVault", 0x00000030);
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "sv-uninstall.txt"),
                    $"ABORT not-install-dir dir={dir}{Environment.NewLine}");
            }
            catch { }

            return 2;
        }

        var errors = new List<string>();

        // ① 主程序还开着就请它退出（否则文件被占用删不掉）
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.ProcessName is "音匣" or "SoundVault.App")
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(3000);
                }
            }
            catch (Exception ex) { errors.Add("结束进程：" + ex.Message); }
        }

        // ② 快捷方式
        Try(errors, () => DeleteFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppLinkName)));
        Try(errors, () => DeleteFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppLinkName)));
        Try(errors, () =>
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "音匣 SoundVault");
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        });

        // ③ 注册表（只在 InstallLocation 指向本目录时才删，避免误删别的安装）
        Try(errors, () =>
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            var loc = key?.GetValue("InstallLocation") as string ?? "";

            if (loc.Length == 0 || string.Equals(loc.TrimEnd('\\'), dir, StringComparison.OrdinalIgnoreCase))
                Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
        });

        // ④ 删目录：先删自己以外的东西，再让 cmd 删掉整个目录（卸载器自己在被删名单里）
        var self = Environment.ProcessPath ?? "";

        Try(errors, () =>
        {
            if (!Directory.Exists(dir)) return;

            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
            {
                if (string.Equals(entry, self, StringComparison.OrdinalIgnoreCase)) continue;

                try
                {
                    if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                    else File.Delete(entry);
                }
                catch (Exception ex) { errors.Add(Path.GetFileName(entry) + "：" + ex.Message); }
            }
        });

        var leftover = Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any();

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

        if (leftover)
        {
            // 目录里还有东西（通常是卸载器自己）→ 交给 cmd 延迟删除
            Try(errors, () => Process.Start(new ProcessStartInfo("cmd.exe",
                $"/c ping -n 2 127.0.0.1 >nul & rmdir /s /q \"{dir}\"")
            { CreateNoWindow = true, UseShellExecute = false })?.Dispose());
        }

        if (!silent)
            MessageBox(IntPtr.Zero, errors.Count == 0
                ? "已卸载。\n\n你的库与索引保留在 %LOCALAPPDATA%\\SoundVault，需要彻底清空可以手动删除该目录。"
                : "卸载完成，但有几项没删干净：\n\n" + string.Join("\n", errors.Take(6)),
                "卸载 音匣 SoundVault", 0x00000040 /* MB_ICONINFORMATION */);

        return 0;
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

    /// <summary>读 "--dir 值"：值里可能带空格（"D:\我的 音效\音匣"），要把后续片段拼回去。</summary>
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
    /// 安全闸：只允许删"看起来确实是音匣安装目录"的地方。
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
            return File.Exists(Path.Combine(full, "音匣.exe"))
                || File.Exists(Path.Combine(full, "SoundVault.App.dll"))
                || File.Exists(Path.Combine(full, "SoundVault.App.exe"));
        }
        catch
        {
            return false;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);
}
