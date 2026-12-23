using System.IO;

namespace SoundVault.App.Services;

/// <summary>
/// 数据放在哪里：
/// - 普通模式：`%LocalAppData%\SounDrawde`（改名前是 `SoundVault`，啟動時由 MigrateData 搬過來）
/// - **便携模式**：exe 旁边有 `data\` 目录（或 `portable.txt` 标记）时，配置和索引都放那儿，整个文件夹拷走就能用
/// </summary>
public static class AppPaths
{
    public static string ExeDir => AppContext.BaseDirectory;

    public static string PortableDir => Path.Combine(ExeDir, "data");

    public static bool Portable =>
        Directory.Exists(PortableDir) || File.Exists(Path.Combine(ExeDir, "portable.txt"));

    public static string DataDir => Portable ? PortableDir : StandardDir;

    /// <summary>標準版的資料夾。同一次執行只判斷一次，避免中途換位置。</summary>
    private static string StandardDir => _standardDir ??= DataLocation.Resolve(DataLocation.Root);
    private static string? _standardDir;

    /// <summary>
    /// 把改名前的資料夾搬到新位置。只能在啟動時、開啟日誌與索引之前呼叫；可攜版不處理。
    /// </summary>
    public static DataLocation.Outcome MigrateData(out string detail)
    {
        detail = "";
        if (Portable) return DataLocation.Outcome.None;
        var outcome = DataLocation.Migrate(DataLocation.Root, out detail);
        _standardDir = DataLocation.Resolve(DataLocation.Root);
        return outcome;
    }

    public static string StorePath => Path.Combine(DataDir, "store.json");

    public static string DbPath => Path.Combine(DataDir, "index.db");

    /// <summary>日誌目錄：跟著資料走，可攜模式才不會在別人的電腦留下紀錄。</summary>
    public static string LogDir => Path.Combine(DataDir, "logs");

    /// <summary>崩潰紀錄：一般模式維持寫 temp；可攜模式寫進自己的資料夾。</summary>
    public static string CrashPath => Path.Combine(Portable ? LogDir : Path.GetTempPath(), "sv-crash.txt");

    public static string ModeText => Portable ? "便携模式（配置在 exe 旁边的 data 文件夹）" : $"普通模式（配置在 {StandardDir}）";

    /// <summary>把现有配置搬到 exe 旁边，进入便携模式。返回是否成功。</summary>
    public static bool SwitchToPortable(out string message)
    {
        try
        {
            if (Portable) { message = "已经是便携模式了"; return true; }

            Directory.CreateDirectory(PortableDir);

            var store = Path.Combine(StandardDir, "store.json");
            var db = Path.Combine(StandardDir, "index.db");

            if (File.Exists(store)) File.Copy(store, Path.Combine(PortableDir, "store.json"), overwrite: true);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var src = db + suffix;
                if (File.Exists(src)) File.Copy(src, Path.Combine(PortableDir, "index.db" + suffix), overwrite: true);
            }

            message = "已把配置复制到 " + PortableDir + "，重启后生效。";
            return true;
        }
        catch (Exception ex)
        {
            message = "切换失败：" + ex.Message;
            return false;
        }
    }
}
