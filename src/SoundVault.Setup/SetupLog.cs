using System.IO;
using System.Text;
using SoundVault.App.Services;

namespace SoundVault.Setup;

/// <summary>
/// 安装器/卸载器的日志（独立于主程序，简单同步写）。
/// 文件：%LocalAppData%\SounDrawde\logs\setup-yyyyMMdd.log，单文件 2 MB，保留 3 个。
/// 互動安裝時先留在記憶體，等選定版本再決定寫哪裡（UseDir）：可攜版寫進自己的 data\logs，不在系統留檔。
/// 安装失败时用户能从这里看出卡在哪一步。
/// </summary>
public static class SetupLog
{
    private const int Keep = 3;
    private const long MaxBytes = 2L * 1024 * 1024;

    private static readonly object Gate = new();
    private static string? _file;
    private static bool _failed;
    private static int _suffix = 1;

    private static List<string>? _pending;
    private static string? _dir;

    public static string Dir
    {
        get
        {
            if (_dir is not null) return _dir;
            var custom = Environment.GetEnvironmentVariable("SV_LOG_DIR");
            if (!string.IsNullOrWhiteSpace(custom)) return custom!;
            // 還沒搬移的舊資料留給主程式搬，這裡跟著寫進目前的位置，不先建出新資料夾
            return Path.Combine(DataLocation.Resolve(DataLocation.Root), "logs");
        }
    }

    public static string? File_Path => _file;

    /// <summary>決定日誌位置（null = 預設位置），並把先前暫存的內容寫進去。</summary>
    public static void UseDir(string? dir)
    {
        lock (Gate)
        {
            try
            {
                _dir = dir;
                Directory.CreateDirectory(Dir);
                Open();
                if (_pending is { Count: > 0 } lines) File.AppendAllLines(_file!, lines, new UTF8Encoding(false));
                _pending = null;
                _failed = false;
            }
            catch { _failed = true; }
        }
    }

    /// <summary>要開日誌資料夾時，把還留在記憶體的內容寫出來。</summary>
    public static void EnsureFile()
    {
        if (_pending is not null) UseDir(null);
    }

    public static void Start(string mode, bool deferred = false)
    {
        try
        {
            if (deferred) _pending = [];
            else UseDir(null);
            Info("启动", $"{mode} 版本={typeof(SetupLog).Assembly.GetName().Version} " +
                        $"参数=[{string.Join(' ', Environment.GetCommandLineArgs().Skip(1))}]");
            Info("环境", $"Windows={Environment.OSVersion.VersionString} / {(Environment.Is64BitOperatingSystem ? "64位" : "32位")} " +
                        $"管理员={(IsElevated() ? "是" : "否")} 目录={Dir}");
        }
        catch
        {
            _failed = true;
        }
    }

    public static void Info(string module, string text) => Write("INFO ", module, text);
    public static void Warn(string module, string text) => Write("WARN ", module, text);
    public static void Error(string module, string text, Exception? ex = null)
        => Write("ERROR", module, ex is null ? text : text + " | " + ex.GetType().Name + ": " + ex.Message);

    private static void Write(string level, string module, string text)
    {
        if (_failed) return;
        try
        {
            lock (Gate)
            {
                var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] [{module}] " +
                           text.Replace("\r", " ").Replace("\n", " ⏎ ");
                if (_pending is not null) { _pending.Add(line); return; }
                if (_file is null) return;
                using var fs = new FileStream(_file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var sw = new StreamWriter(fs, new UTF8Encoding(false));
                sw.WriteLine(line);

                if (fs.Length > MaxBytes) Rotate();
            }
        }
        catch
        {
            _failed = true;
        }
    }

    private static void Open()
    {
        string name = $"setup-{DateTime.Now:yyyyMMdd}{(_suffix > 1 ? "-" + _suffix : "")}.log";
        _file = Path.Combine(Dir, name);
    }

    private static void Rotate()
    {
        _suffix++;
        Open();
        try
        {
            var files = new DirectoryInfo(Dir).GetFiles("setup-*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc).ToArray();
            foreach (var f in files.Skip(Keep)) { try { f.Delete(); } catch { } }
        }
        catch { }
    }

    /// <summary>读当前日志最后 N 行（诊断信息里贴给作者看）。</summary>
    public static string Tail(int lines = 40)
    {
        try
        {
            lock (Gate)
                if (_pending is not null) return string.Join(Environment.NewLine, _pending.TakeLast(lines));
            if (_file is null || !File.Exists(_file)) return "（没有日志文件）";
            using var fs = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, new UTF8Encoding(false));
            var all = new List<string>();
            string? line;
            while ((line = sr.ReadLine()) is not null) all.Add(line);
            return string.Join(Environment.NewLine, all.Skip(Math.Max(0, all.Count - lines)));
        }
        catch (Exception ex) { return "（读日志失败：" + ex.Message + "）"; }
    }

    /// <summary>日志目录里最新的几个文件，诊断信息里列出来。</summary>
    public static string[] RecentFiles(int take = 3)
    {
        try
        {
            return new DirectoryInfo(Dir).GetFiles("setup-*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc).Take(take)
                .Select(f => f.FullName).ToArray();
        }
        catch { return Array.Empty<string>(); }
    }
    public static bool IsElevated()
    {
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            var p = new System.Security.Principal.WindowsPrincipal(id);
            return p.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }
}
