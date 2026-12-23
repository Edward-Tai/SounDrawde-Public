using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace SoundVault.App.Services;

/// <summary>啟動更新安裝檔：固定更新目前這一份聲淵的資料夾，並告訴安裝程式是標準版還是可攜版。</summary>
public static class UpdateInstaller
{
    /// <summary>下載的安裝檔放這裡；下次啟動會清掉。</summary>
    public static string DownloadDir => Path.Combine(Path.GetTempPath(), "SounDrawde-Update");

    /// <summary>
    /// 目前這一份能不能原地更新：可攜版可以；標準版要是安裝程式裝的那一份，
    /// 直接從建置資料夾執行的程式不更新，免得動到另一份安裝。
    /// </summary>
    public static bool CanUpdateInPlace()
    {
        if (AppPaths.Portable) return true;
        if (!File.Exists(Path.Combine(AppPaths.ExeDir, "解除安裝.exe"))) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\SoundVault");
            var dir = key?.GetValue("InstallLocation") as string;
            return !string.IsNullOrWhiteSpace(dir) && string.Equals(
                Path.GetFullPath(dir).TrimEnd('\\'), Path.GetFullPath(AppPaths.ExeDir).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static void Launch(string setupPath)
    {
        var psi = new ProcessStartInfo(setupPath) { UseShellExecute = true };
        psi.ArgumentList.Add("--update");
        psi.ArgumentList.Add(Path.TrimEndingDirectorySeparator(AppPaths.ExeDir));
        if (AppPaths.Portable) psi.ArgumentList.Add("--portable");
        Log.Info("更新", $"啟動安裝檔 可攜={AppPaths.Portable} 目錄={AppPaths.ExeDir}");
        Process.Start(psi);
    }

    /// <summary>清掉上次下載的安裝檔；還在使用就留到下次。</summary>
    public static void CleanUp()
    {
        try { if (Directory.Exists(DownloadDir)) Directory.Delete(DownloadDir, recursive: true); } catch { }
    }
}
