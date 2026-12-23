using System;
using System.IO;
using System.Threading;

namespace SoundVault.App.Services;

/// <summary>
/// 標準版資料資料夾的位置與改名搬移：主程式、安裝程式、解除安裝程式與單元測試共用這一份（以 Compile Include 連結）。
/// 程式改名前放在 `%LocalAppData%\SoundVault`，現在是 `%LocalAppData%\SounDrawde`。
/// 只有主程式啟動時會真的搬（Migrate）；其他程式只用 Resolve 判斷目前資料在哪裡。
/// </summary>
public static class DataLocation
{
    public const string FolderName = "SounDrawde";
    public const string OldFolderName = "SoundVault";

    public enum Outcome
    {
        /// <summary>沒有需要搬的資料。</summary>
        None,
        Moved,
        /// <summary>兩邊都有資料：用新的，舊的不動。</summary>
        BothExist,
        /// <summary>搬不動（例如檔案被占用）：這次繼續用舊資料夾。</summary>
        Failed
    }

    /// <summary>資料夾的上一層。SV_DATA_ROOT 只供隔離測試使用。</summary>
    public static string Root
    {
        get
        {
            var custom = Environment.GetEnvironmentVariable("SV_DATA_ROOT");
            return string.IsNullOrWhiteSpace(custom)
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                : custom!;
        }
    }

    /// <summary>有設定、索引或 AI 才算有資料；只有日誌或快取不算，否則空殼會擋住搬移。</summary>
    public static bool HasData(string dir) =>
        File.Exists(Path.Combine(dir, "store.json"))
        || File.Exists(Path.Combine(dir, "index.db"))
        || Directory.Exists(Path.Combine(dir, "ai"));

    /// <summary>目前資料所在的位置；還沒搬之前是舊資料夾。不改動任何檔案。</summary>
    public static string Resolve(string root)
    {
        var current = Path.Combine(root, FolderName);
        var old = Path.Combine(root, OldFolderName);
        return !HasData(current) && HasData(old) ? old : current;
    }

    /// <summary>
    /// 把舊資料夾整個改名成新名稱（同一層改名，不複製）。
    /// 必須在開啟日誌與索引之前呼叫；失敗時舊資料原封不動。
    /// </summary>
    public static Outcome Migrate(string root, out string detail, int attempts = 5)
    {
        var current = Path.Combine(root, FolderName);
        var old = Path.Combine(root, OldFolderName);
        detail = "";

        if (!HasData(old)) return Outcome.None;
        if (HasData(current))
        {
            detail = $"新舊資料夾都有資料，使用 {current}，舊的保留在 {old}";
            return Outcome.BothExist;
        }

        for (int i = 1; ; i++)
        {
            string? aside = null;
            try
            {
                // 新資料夾已經存在但沒有資料（例如只有日誌）：先讓開，不刪除
                if (Directory.Exists(current))
                {
                    var name = current + ".old-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
                    Directory.Move(current, name);
                    aside = name;
                }
                Directory.Move(old, current);
                detail = $"{old} → {current}" + (aside is null ? "" : $"（原本沒有資料的資料夾改名為 {aside}）");
                return Outcome.Moved;
            }
            catch (Exception ex)
            {
                if (aside is not null)
                    try { if (!Directory.Exists(current)) Directory.Move(aside, current); } catch { }

                detail = $"{old} 搬移失敗，這次繼續使用：{ex.Message}";
                if (i >= attempts) return Outcome.Failed;
                Thread.Sleep(200);      // 防毒或剛結束的程式可能還沒放開檔案
            }
        }
    }
}
