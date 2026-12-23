using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace SoundVault.Setup;

/// <summary>
/// 安裝資料夾的共用規則：安裝程式、解除安裝程式與單元測試都用這一份。
/// 重點是「只動聲淵自己裝進去的檔案」：以 manifest.json 為準，data\ 與可攜標記一律不碰。
/// </summary>
internal static class InstallLayout
{
    public const string AppExeName = "聲淵.exe";
    public const string UninstallerName = "解除安裝.exe";

    // 改名前（音匣 SoundVault）裝的版本：升級與解除安裝時還要認得
    public const string OldUninstallerName = "卸载 音匣.exe";
    public const string OldLinkName = "音匣 SoundVault.lnk";
    public const string OldMenuFolder = "音匣 SoundVault";

    public const string ManifestName = "manifest.json";

    /// <summary>可攜標記與資料夾：名稱要和主程式的 AppPaths 一致。</summary>
    public const string PortableMarker = "portable.txt";
    public const string DataFolder = "data";

    public static bool LooksLikeApp(string dir) =>
        File.Exists(Path.Combine(dir, AppExeName))
        || File.Exists(Path.Combine(dir, "SoundVault.App.dll"))
        || File.Exists(Path.Combine(dir, "SoundVault.App.exe"));

    public static bool LooksPortable(string dir) =>
        File.Exists(Path.Combine(dir, PortableMarker)) || Directory.Exists(Path.Combine(dir, DataFolder));

    /// <summary>兩個路徑是不是同一個資料夾（忽略大小寫與結尾分隔符）。</summary>
    public static bool SameDir(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // ── 安裝位置檢查 ───────────────────────────────────────

    public enum Location { Ok, NotEmpty, IsStandard, IsPortable }

    /// <summary>
    /// 選的位置能不能裝這個版本。registeredDir 是登錄檔裡標準版的位置（沒有就是空字串）。
    /// 標準版與可攜版不能疊在同一個資料夾：主程式看到 data\ 就會改用可攜模式。
    /// </summary>
    public static Location Check(string dir, bool portable, string registeredDir)
    {
        if (!Directory.Exists(dir)) return Location.Ok;

        bool registered = registeredDir.Length > 0 && SameDir(registeredDir, dir);

        if (portable && (registered || (LooksLikeApp(dir) && !LooksPortable(dir)))) return Location.IsStandard;
        if (!portable && !registered && LooksPortable(dir)) return Location.IsPortable;

        return LooksLikeApp(dir) || !Directory.EnumerateFileSystemEntries(dir).Any() ? Location.Ok : Location.NotEmpty;
    }

    // ── 清單 ───────────────────────────────────────────────

    /// <summary>讀安裝清單裡的相對路徑；沒有清單或讀不懂回傳 null。</summary>
    public static List<string>? ReadManifest(string dir)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, ManifestName)));
            return doc.RootElement.EnumerateArray()
                .Select(e => e.GetProperty("Path").GetString() ?? "")
                .Where(p => p.Length > 0).ToList();
        }
        catch { return null; }
    }

    /// <summary>
    /// 把清單的相對路徑換成完整路徑；跑出安裝資料夾、或指向使用者資料的一律回傳 null。
    /// </summary>
    public static string? ResolveProgramFile(string dir, string relative)
    {
        try
        {
            var root = Path.GetFullPath(dir).TrimEnd('\\', '/') + "\\";
            var full = Path.GetFullPath(Path.Combine(root, relative));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;

            var inside = full[root.Length..];
            if (inside.Length == 0
                || inside.Equals(PortableMarker, StringComparison.OrdinalIgnoreCase)
                || inside.Equals(DataFolder, StringComparison.OrdinalIgnoreCase)
                || inside.StartsWith(DataFolder + "\\", StringComparison.OrdinalIgnoreCase)) return null;

            return full;
        }
        catch { return null; }
    }

    /// <summary>
    /// 解除安裝要刪的檔案：有清單就照清單。沒有清單（很舊的版本）退回列出整個資料夾，但仍避開使用者資料。
    /// </summary>
    public static List<string> ProgramFiles(string dir)
    {
        if (!Directory.Exists(dir)) return [];

        IEnumerable<string> relative = ReadManifest(dir) is { } listed
            ? listed.Append(ManifestName)
            : Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dir, f));

        return relative.Select(r => ResolveProgramFile(dir, r)).OfType<string>()
            .Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>升級時，上一版清單有、這一版沒有的檔案。</summary>
    public static List<string> ObsoleteFiles(string dir, IEnumerable<string> newFiles)
    {
        if (ReadManifest(dir) is not { } old) return [];

        var keep = newFiles.Select(r => ResolveProgramFile(dir, r)).OfType<string>()
            .Append(Path.Combine(Path.GetFullPath(dir), ManifestName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return old.Select(r => ResolveProgramFile(dir, r)).OfType<string>()
            .Where(f => !keep.Contains(f) && File.Exists(f)).ToList();
    }

    /// <summary>刪掉這些檔案原本所在、現在已經空了的子資料夾（安裝資料夾本身不刪）。</summary>
    public static void RemoveEmptyFolders(string dir, IEnumerable<string> deletedFiles)
    {
        var root = Path.GetFullPath(dir).TrimEnd('\\', '/');

        foreach (var file in deletedFiles)
        {
            var d = Path.GetDirectoryName(file);
            while (d is not null && d.Length > root.Length && d.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    if (Directory.Exists(d))
                    {
                        if (Directory.EnumerateFileSystemEntries(d).Any()) break;
                        Directory.Delete(d, recursive: false);
                    }
                }
                catch { break; }
                d = Path.GetDirectoryName(d);
            }
        }
    }

    // ── AI（由聲淵下載，放在資料資料夾的 ai\ 裡）──────────────

    /// <summary>給使用者看的大小（GB）；單元測試會和 AI 下載清單核對。</summary>
    public static double AiDownloadGb(bool gpu) => gpu ? 7.6 : 5.0;
    public static double AiDiskGb(bool gpu) => gpu ? 13.1 : 6.8;

    /// <summary>有 NVIDIA 驅動程式；判斷方式要和主程式的 AiInstaller.HasNvidia 一致。</summary>
    public static bool HasNvidia() => File.Exists(Path.Combine(Environment.SystemDirectory, "nvcuda.dll"));

    /// <summary>AI 資料夾：可攜版在自己的 data\，標準版在使用者資料夾。</summary>
    public static string AiDir(string? portableDir) => Path.Combine(portableDir is not null
        ? Path.Combine(portableDir, DataFolder)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SoundVault"), "ai");

    public static bool HasAi(string aiDir) => File.Exists(Path.Combine(aiDir, "runtime", "install.json"));

    /// <summary>可以重新下載的部分；index（使用者花時間建立的索引）與 config.json 不列入。</summary>
    public static List<string> AiDownloadedFolders(string aiDir) =>
        new[] { "runtime", "models", "downloads" }
            .Select(n => Path.Combine(aiDir, n)).Where(Directory.Exists).ToList();

    // ── 執行中的聲淵 ───────────────────────────────────────

    /// <summary>
    /// 從這個資料夾執行的聲淵有幾個。別處的聲淵（例如另一份可攜版）不擋安裝；
    /// 讀不到執行檔路徑（權限較高的程序）時當成有，寧可請使用者確認。
    /// </summary>
    public static int RunningFrom(string dir)
    {
        int n = 0;
        foreach (var name in new[] { "聲淵", "音匣", "SoundVault.App" })
        {
            Process[] list;
            try { list = Process.GetProcessesByName(name); } catch { continue; }

            foreach (var p in list)
            {
                using (p)
                {
                    try
                    {
                        if (p.HasExited) continue;
                        var folder = Path.GetDirectoryName(p.MainModule?.FileName ?? "") ?? "";
                        if (folder.Length == 0 || SameDir(folder, dir)) n++;
                    }
                    catch (InvalidOperationException) { }   // 剛好結束
                    catch { n++; }
                }
            }
        }
        return n;
    }
}
