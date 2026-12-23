using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace SoundVault.App.Services;

/// <summary>下載清單裡的一個檔案；path 只有模型有（相對於模型資料夾）。</summary>
public sealed record AiPackage(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("path")] string? Path = null);

/// <summary>ai-engine\packages.lock.json：由 tools\ai-lock 產生，網址、大小與 SHA-256 全部固定。</summary>
public sealed class AiPackageLock
{
    [JsonPropertyName("version")] public int Version { get; set; }
    [JsonPropertyName("python")] public AiPackage Python { get; set; } = null!;
    [JsonPropertyName("vcredist")] public AiPackage VcRedist { get; set; } = null!;
    [JsonPropertyName("common")] public List<AiPackage> Common { get; set; } = new();
    [JsonPropertyName("gpu")] public List<AiPackage> Gpu { get; set; } = new();
    [JsonPropertyName("cpu")] public List<AiPackage> Cpu { get; set; } = new();
    [JsonPropertyName("models")] public List<AiPackage> Models { get; set; } = new();
    /// <summary>要直接寫出的小檔（Hugging Face 快取用來指向版本）。</summary>
    [JsonPropertyName("refs")] public Dictionary<string, string> Refs { get; set; } = new();

    public static AiPackageLock Parse(string json)
    {
        var l = JsonSerializer.Deserialize<AiPackageLock>(json) ?? throw new InvalidDataException("AI 下載清單是空的。");
        var all = new[] { l.Python, l.VcRedist }.Concat(l.Common).Concat(l.Gpu).Concat(l.Cpu).Concat(l.Models).ToList();
        if (l.Version <= 0 || l.Common.Count == 0 || l.Gpu.Count == 0 || l.Cpu.Count == 0 || l.Models.Count == 0
            || all.Any(p => p is null || p.Size <= 0 || p.Sha256.Length != 64
                || !p.Url.StartsWith("https://", StringComparison.Ordinal)
                || p.Name.Length == 0 || p.Name != System.IO.Path.GetFileName(p.Name))
            || l.Models.Select(m => m.Path ?? "").Concat(l.Refs.Keys).Any(p =>
                p.Length == 0 || System.IO.Path.IsPathRooted(p) || p.Split('/', '\\').Contains("..")))
            throw new InvalidDataException("AI 下載清單內容不正確。");
        return l;
    }
}

/// <summary>AI 執行環境與模型的位置（&lt;資料資料夾&gt;\ai），以及啟動引擎時要給的環境變數。</summary>
public sealed class AiRuntime
{
    public sealed class Marker
    {
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("gpu")] public bool Gpu { get; set; }
        /// <summary>顯示卡太舊等原因無法計算，一律改用處理器。</summary>
        [JsonPropertyName("force_cpu")] public bool ForceCpu { get; set; }
        /// <summary>模型也下載完並通過檢查。</summary>
        [JsonPropertyName("verified")] public bool Verified { get; set; }
    }

    public AiRuntime(string aiDir) => Root = aiDir;

    public string Root { get; }
    public string RuntimeDir => Path.Combine(Root, "runtime");
    public string ModelsDir => Path.Combine(Root, "models");
    public string DownloadsDir => Path.Combine(Root, "downloads");
    public string PythonExe => Path.Combine(RuntimeDir, "python", "python.exe");
    /// <summary>放在 runtime 裡：執行環境被換掉時標記跟著消失，不會對不上。</summary>
    public string MarkerPath => Path.Combine(RuntimeDir, "install.json");

    public Marker? ReadMarker()
    {
        try { return File.Exists(PythonExe) ? JsonSerializer.Deserialize<Marker>(File.ReadAllText(MarkerPath)) : null; }
        catch { return null; }
    }

    public void WriteMarker(Marker m) => File.WriteAllText(MarkerPath, JsonSerializer.Serialize(m));

    public bool IsUsable => ReadMarker() is { Verified: true };

    /// <summary>只用聲淵自己的 Python 套件與模型，不讀也不寫使用者電腦上的其他 Python 環境與快取。</summary>
    public void ApplyEnvironment(IDictionary<string, string?> env, bool forceCpu)
    {
        foreach (var name in new[] { "PYTHONHOME", "PYTHONPATH", "PYTHONSTARTUP", "HUGGINGFACE_HUB_CACHE" }) env.Remove(name);
        env["PYTHONUTF8"] = "1";
        env["PYTHONNOUSERSITE"] = "1";
        env["PYTHONDONTWRITEBYTECODE"] = "1";      // 引擎程式在安裝資料夾，別留下解除安裝刪不掉的檔案
        env["HF_HOME"] = Path.Combine(ModelsDir, "huggingface");
        env["HF_HUB_CACHE"] = Path.Combine(ModelsDir, "huggingface", "hub");
        env["HF_HUB_OFFLINE"] = "1";
        env["TORCH_HOME"] = Path.Combine(ModelsDir, "torch");
        env["SV_GLAP_DIR"] = Path.Combine(ModelsDir, "glap");
        if (forceCpu) env["CUDA_VISIBLE_DEVICES"] = "-1";
    }
}

/// <summary>
/// 下載並安裝 AI（Python、套件、模型），全部放在聲淵的資料資料夾，不影響系統上的 Python。
/// 每個檔案核對 SHA-256 才使用；中斷後從停下的位元組繼續。
/// </summary>
public sealed class AiInstaller
{
    /// <summary>這麼久沒收到任何資料就視為斷線。</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);
    private const int MaxRetries = 5;
    /// <summary>解開後的執行環境大小（實測後取整）。</summary>
    private const long GpuInstalledBytes = 4_900_000_000, CpuInstalledBytes = 1_300_000_000, SpareBytes = 500_000_000;
    /// <summary>套件裡最長的檔案路徑，加上 runtime\python\Lib\site-packages 的長度。</summary>
    private const int LongestInnerPath = 160;

    private readonly string _engineDir;
    private readonly Func<HttpClient> _http;
    private CancellationTokenSource? _cts;

    public AiRuntime Runtime { get; }
    public AiPackageLock Lock { get; }

    public bool IsRunning => _cts is not null;
    /// <summary>0–1；沒有可計算的進度時為 null。</summary>
    public double? Progress { get; private set; }
    public string Message { get; private set; } = "";
    public string Error { get; private set; } = "";
    /// <summary>檢查後的提醒（例如顯示卡不能用）。</summary>
    public string Note { get; private set; } = "";

    public AiInstaller(string engineDir, string aiDir, Func<HttpClient>? http = null)
    {
        _engineDir = engineDir;
        _http = http ?? (() => new HttpClient { Timeout = Timeout.InfiniteTimeSpan });
        Runtime = new AiRuntime(aiDir);
        Lock = AiPackageLock.Parse(File.ReadAllText(Path.Combine(engineDir, "packages.lock.json"), Encoding.UTF8));
    }

    /// <summary>聲淵隨附引擎時才能安裝；開發機的引擎自帶 config.json，不經過這裡。</summary>
    public static AiInstaller? TryCreate(string appDir, string aiDir)
    {
        string dir = Path.Combine(appDir, "ai-engine");
        if (!File.Exists(Path.Combine(dir, "server.py")) || !File.Exists(Path.Combine(dir, "packages.lock.json"))
            || !AiEngineConfig.IsManaged(dir)) return null;
        try { return new AiInstaller(dir, aiDir); }
        catch (Exception ex) { Log.Warn("AI安裝", "讀取下載清單失敗", ex); return null; }
    }

    /// <summary>有 NVIDIA 驅動程式才下載顯示卡版的套件。</summary>
    public static bool HasNvidia() => File.Exists(Path.Combine(Environment.SystemDirectory, "nvcuda.dll"));

    /// <summary>PyTorch 需要的微軟 VC++ 執行元件。</summary>
    public static bool HasVcRuntime() => new[] { "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll" }
        .All(f => File.Exists(Path.Combine(Environment.SystemDirectory, f)));

    // ── 狀態 ──────────────────────────────────────────────

    private string ModelPath(AiPackage p) => Path.Combine(Runtime.ModelsDir, p.Path!.Replace('/', '\\'));
    private string DownloadPath(AiPackage p) => Path.Combine(Runtime.DownloadsDir, p.Name);
    private static bool Done(string path, AiPackage p) => new FileInfo(path) is { Exists: true } f && f.Length == p.Size;

    /// <summary>執行環境可以沿用：版本相同，而且裝置種類沒變（換了顯示卡要重裝套件）。</summary>
    private bool RuntimeReady(bool gpu) => Runtime.ReadMarker() is { } m && m.Version == Lock.Version && m.Gpu == gpu;

    public bool IsInstalled => Runtime.ReadMarker() is { Verified: true } m && m.Version == Lock.Version
        && Lock.Models.All(p => Done(ModelPath(p), p));

    /// <summary>之前下載到一半。</summary>
    public bool Resumable => Directory.Exists(Runtime.DownloadsDir) || Directory.Exists(Runtime.ModelsDir);

    private List<(AiPackage Package, string Path)> Plan(bool gpu, bool needVc)
    {
        var list = new List<(AiPackage, string)>();
        if (needVc) list.Add((Lock.VcRedist, DownloadPath(Lock.VcRedist)));
        if (!RuntimeReady(gpu))
            list.AddRange(new[] { Lock.Python }.Concat(Lock.Common).Concat(gpu ? Lock.Gpu : Lock.Cpu).Select(p => (p, DownloadPath(p))));
        list.AddRange(Lock.Models.Select(p => (p, ModelPath(p))));
        return list;
    }

    private static long BytesOnDisk(AiPackage p, string path) =>
        Done(path, p) ? p.Size : new FileInfo(path + ".part") is { Exists: true } f ? Math.Min(f.Length, p.Size) : 0;

    /// <summary>還要下載多少，以及過程中需要多少可用空間。</summary>
    public (long Download, long Disk) Remaining(bool gpu, bool needVc)
    {
        long download = Plan(gpu, needVc).Sum(x => x.Package.Size - BytesOnDisk(x.Package, x.Path));
        return (download, download + (RuntimeReady(gpu) ? 0 : gpu ? GpuInstalledBytes : CpuInstalledBytes) + SpareBytes);
    }

    public static string Gb(long bytes) => $"{Math.Max(0.1, bytes / 1e9):0.0} GB";

    // ── 執行 ──────────────────────────────────────────────

    public void Cancel()
    {
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>安裝或修復。成功回傳 true；失敗原因在 Error，使用者停止時 Error 為空。</summary>
    public async Task<bool> RunAsync(bool gpu)
    {
        if (IsRunning) return false;
        using var cts = _cts = new CancellationTokenSource();
        Error = Note = "";
        Report("正在準備安裝 AI…", null);
        try
        {
            await Task.Run(() => InstallAsync(gpu, cts.Token)).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Log.Info("AI安裝", "使用者停止");
        }
        catch (Exception ex)
        {
            Error = IsDiskFull(ex) ? "磁碟空間不足，清出空間後可以從中斷處繼續。" : ex.Message;
            Log.Error("AI安裝", "安裝失敗", ex);
        }
        finally
        {
            _cts = null;
        }
        return false;
    }

    private void Report(string message, double? progress)
    {
        Message = message;
        Progress = progress;
    }

    private async Task InstallAsync(bool gpu, CancellationToken ct)
    {
        if (Runtime.Root.Length + LongestInnerPath > 259)
            throw new InvalidOperationException("聲淵的資料夾路徑太長，AI 套件無法安裝。請把聲淵移到較短的路徑再試。");

        bool needVc = !HasVcRuntime();
        var (_, disk) = Remaining(gpu, needVc);
        Directory.CreateDirectory(Runtime.Root);
        long free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Runtime.Root))!).AvailableFreeSpace;
        if (free < disk)
            throw new InvalidOperationException($"磁碟空間不足：需要約 {Gb(disk)}，目前剩 {Gb(free)}。");

        var plan = Plan(gpu, needVc);
        Log.Info("AI安裝", $"開始 gpu={gpu} vc={needVc} 檔案={plan.Count} 位置={Runtime.Root}");
        using (var http = _http())
            await DownloadAllAsync(http, plan, ct).ConfigureAwait(false);

        if (needVc) await InstallVcRuntimeAsync(ct).ConfigureAwait(false);
        if (!RuntimeReady(gpu)) await InstallRuntimeAsync(gpu, ct).ConfigureAwait(false);

        foreach (var (path, text) in Lock.Refs)
        {
            string full = Path.Combine(Runtime.ModelsDir, path.Replace('/', '\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }

        await VerifyAsync(gpu, ct).ConfigureAwait(false);
        try { if (Directory.Exists(Runtime.DownloadsDir)) Directory.Delete(Runtime.DownloadsDir, recursive: true); }
        catch (Exception ex) { Log.Warn("AI安裝", "安裝暫存檔沒有清掉", ex); }
        Report("AI 已安裝完成。", 1);
        Log.Info("AI安裝", "完成 " + Note);
    }

    // ── 下載 ──────────────────────────────────────────────

    private async Task DownloadAllAsync(HttpClient http, List<(AiPackage Package, string Path)> plan, CancellationToken ct)
    {
        long total = plan.Sum(x => x.Package.Size), finished = 0;
        var clock = Stopwatch.StartNew();
        long lastBytes = plan.Sum(x => BytesOnDisk(x.Package, x.Path));
        double lastTime = 0, speed = 0;

        foreach (var (p, path) in plan)
        {
            long before = finished;
            if (!Done(path, p))
                await DownloadAsync(http, p, path, (bytes, checking) =>
                {
                    long now = before + bytes;
                    double t = clock.Elapsed.TotalSeconds;
                    if (t - lastTime >= 1)
                    {
                        double s = Math.Max(0, now - lastBytes) / (t - lastTime);
                        speed = speed <= 0 ? s : speed * 0.8 + s * 0.2;
                        (lastTime, lastBytes) = (t, now);
                    }
                    string text = checking
                        ? $"正在核對 {Title(p)}…"
                        : $"正在下載 {Title(p)}… {Gb(now)} / {Gb(total)}"
                          + (speed > 1000 ? $" · {speed / 1e6:0.0} MB/s · {Eta((total - now) / speed)}" : "");
                    Report(text, (double)now / total);
                }, ct).ConfigureAwait(false);
            finished += p.Size;
        }
    }

    private static string Title(AiPackage p) => p.Path is not null ? p.Name + " 模型" : p.Name.Split('-', '_')[0];

    private static string Eta(double seconds) => seconds < 60 ? "剩不到 1 分鐘"
        : seconds < 3600 ? $"剩約 {Math.Ceiling(seconds / 60):0} 分鐘"
        : $"剩約 {Math.Floor(seconds / 3600):0} 小時 {Math.Floor(seconds % 3600 / 60):0} 分鐘";

    /// <summary>下載一個檔案到 path：先寫 .part，核對 SHA-256 後才改成正式檔名。</summary>
    public static async Task DownloadAsync(HttpClient http, AiPackage p, string path, Action<long, bool>? progress,
        CancellationToken ct, Func<int, TimeSpan>? retryDelay = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string part = path + ".part";
        retryDelay ??= n => TimeSpan.FromSeconds(Math.Pow(2, n));

        for (int fail = 0, badHash = 0; ;)
        {
            long before = new FileInfo(part) is { Exists: true } f ? f.Length : 0;
            try
            {
                await FetchAsync(http, p, part, progress, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsRetryable(ex) && !ct.IsCancellationRequested)
            {
                long now = new FileInfo(part) is { Exists: true } g ? g.Length : 0;
                fail = now > before ? 1 : fail + 1;      // 有進展就重新計算次數，慢速網路才不會下載到一半放棄
                if (fail > MaxRetries)
                    throw new HttpRequestException($"下載 {Title(p)} 時連線中斷，請檢查網路；再按一次會從中斷處繼續。", ex);
                await Task.Delay(retryDelay(fail), ct).ConfigureAwait(false);
                continue;
            }

            progress?.Invoke(p.Size, true);
            string hash;
            await using (var file = File.OpenRead(part))
                hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
            if (hash.Equals(p.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Move(part, path, overwrite: true);
                return;
            }

            File.Delete(part);
            Log.Warn("AI安裝", $"核對不符 {p.Name}：{hash}");
            if (++badHash > 1) throw new InvalidDataException($"{Title(p)} 的下載內容核對不符，為了安全沒有使用。");
        }
    }

    private static async Task FetchAsync(HttpClient http, AiPackage p, string part, Action<long, bool>? progress, CancellationToken ct)
    {
        long offset = new FileInfo(part) is { Exists: true } f ? f.Length : 0;
        if (offset > p.Size) { File.Delete(part); offset = 0; }
        if (offset == p.Size) return;

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);
        using var req = new HttpRequestMessage(HttpMethod.Get, p.Url);
        if (offset > 0) req.Headers.Range = new RangeHeaderValue(offset, null);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        if (offset > 0 && (resp.StatusCode != HttpStatusCode.PartialContent || resp.Content.Headers.ContentRange?.From != offset))
            offset = 0;      // 伺服器不支援續傳，從頭來

        await using var src = await resp.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        await using var dst = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        dst.SetLength(offset);
        dst.Position = offset;

        var buffer = new byte[256 * 1024];
        int read;
        while ((read = await src.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
        {
            offset += read;
            if (offset > p.Size) throw new InvalidDataException($"{Title(p)} 的大小不符，為了安全沒有使用。");
            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            progress?.Invoke(offset, false);
            stall.CancelAfter(StallTimeout);
        }
        if (offset < p.Size) throw new HttpRequestException("連線提早結束。");
    }

    private static bool IsDiskFull(Exception ex) => ex is IOException && (ex.HResult & 0xFFFF) is 0x70 or 0x27;

    private static bool IsRetryable(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: { } code } => (int)code >= 500 || (int)code is 408 or 416 or 429,
        InvalidDataException => false,
        HttpRequestException or OperationCanceledException => true,      // 取消由呼叫端另外判斷，這裡只會是逾時
        IOException => !IsDiskFull(ex),
        _ => false
    };

    // ── 安裝 ──────────────────────────────────────────────

    private async Task InstallVcRuntimeAsync(CancellationToken ct)
    {
        Report("正在安裝微軟 VC++ 執行元件，請在 Windows 詢問時選「是」…", null);
        int code;
        try
        {
            using var proc = Process.Start(new ProcessStartInfo(DownloadPath(Lock.VcRedist), "/install /passive /norestart") { UseShellExecute = true })
                ?? throw new InvalidOperationException("無法啟動 VC++ 安裝程式。");
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);      // 停止時不強制結束系統安裝程式
            code = proc.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("沒有取得系統管理員同意，微軟 VC++ 執行元件沒有安裝，AI 無法使用。");
        }
        if (!HasVcRuntime()) throw new InvalidOperationException($"微軟 VC++ 執行元件沒有安裝成功（代碼 {code}）。");
    }

    private async Task InstallRuntimeAsync(bool gpu, CancellationToken ct)
    {
        // 直接裝在正式位置，最後才寫標記：中途停止時沒有標記，下次會重裝。
        // 不用「先裝到暫存資料夾再改名」，防毒軟體掃描剛寫入的幾萬個檔案時會擋住改名。
        string dir = Runtime.RuntimeDir;
        Report("正在解開 Python…", null);
        if (File.Exists(Runtime.MarkerPath)) File.Delete(Runtime.MarkerPath);      // 先拿掉標記，刪到一半中斷才不會被當成可用
        for (int i = 1; Directory.Exists(dir); i++)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception ex) when (i < 60 && ex is (IOException or UnauthorizedAccessException))
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
        Directory.CreateDirectory(dir);
        await using (var file = File.OpenRead(DownloadPath(Lock.Python)))
        await using (var gzip = new GZipStream(file, CompressionMode.Decompress))
            await TarFile.ExtractToDirectoryAsync(gzip, dir, overwriteFiles: true, ct).ConfigureAwait(false);

        Report("正在安裝 AI 套件，需要幾分鐘…", null);
        var wheels = Lock.Common.Concat(gpu ? Lock.Gpu : Lock.Cpu);
        await File.WriteAllLinesAsync(Path.Combine(Runtime.DownloadsDir, "wheels.txt"), wheels.Select(w => "./" + w.Name), ct).ConfigureAwait(false);
        // --no-index：只用已核對的檔案，pip 不會自己連網
        var (code, _, error) = await RunPythonAsync(Runtime.PythonExe, Runtime.DownloadsDir, false, ct, "-I", "-m", "pip", "--isolated", "install",
            "--no-index", "--no-deps", "--no-cache-dir", "--no-warn-script-location", "--disable-pip-version-check", "-r", "wheels.txt").ConfigureAwait(false);
        if (code != 0) throw new InvalidOperationException("AI 套件安裝失敗：" + LastLine(error));

        Runtime.WriteMarker(new AiRuntime.Marker { Version = Lock.Version, Gpu = gpu });
    }

    private async Task VerifyAsync(bool gpu, CancellationToken ct)
    {
        Report("正在載入模型做最後檢查…", null);
        bool forceCpu = false;
        var (ok, device, error) = await TryLoadAsync(false, ct).ConfigureAwait(false);
        if (!ok && gpu)
        {
            // 顯示卡記憶體只是暫時不夠，不要因此永遠改用處理器
            bool outOfMemory = error.Contains("out of memory", StringComparison.OrdinalIgnoreCase);
            Log.Warn("AI安裝", "顯示卡檢查失敗，改用處理器：" + error);
            Report("顯示卡無法使用，正在改用處理器檢查…", null);
            (ok, device, _) = await TryLoadAsync(true, ct).ConfigureAwait(false);
            forceCpu = ok && !outOfMemory;
            if (ok) Note = outOfMemory
                ? "檢查時顯示卡記憶體不足，使用 AI 時請先關閉其他占用顯示卡的程式。"
                : "這張顯示卡無法執行 AI，會改用處理器，建立索引會慢很多。";
        }
        else if (ok && gpu && device == "cpu")
            Note = "找不到可用的 NVIDIA 顯示卡，會改用處理器；更新顯示卡驅動程式後可能就能使用。";
        if (!ok) throw new InvalidOperationException("AI 安裝後檢查沒有通過：" + error);

        Runtime.WriteMarker(new AiRuntime.Marker { Version = Lock.Version, Gpu = gpu, ForceCpu = forceCpu, Verified = true });
    }

    private async Task<(bool Ok, string Device, string Error)> TryLoadAsync(bool forceCpu, CancellationToken ct)
    {
        var (code, output, stderr) = await RunPythonAsync(Runtime.PythonExe, _engineDir, forceCpu, ct,
            "-W", "ignore", Path.Combine(_engineDir, "verify_install.py")).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(LastLine(output));
            var r = doc.RootElement;
            return code == 0 && r.GetProperty("ok").GetBoolean()
                ? (true, r.GetProperty("device").GetString() ?? "", "")
                : (false, "", r.GetProperty("error").GetString() ?? "");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (false, "", $"檢查程式異常結束（代碼 {code}）{LastLine(stderr)}");
        }
    }

    private static string LastLine(string output) =>
        output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";

    private async Task<(int Code, string Output, string Error)> RunPythonAsync(string exe, string workDir, bool forceCpu, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workDir,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Runtime.ApplyEnvironment(psi.Environment, forceCpu);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("無法啟動 Python。");
        var stdout = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); proc.WaitForExit(5000); } catch { }
            throw;
        }
        string outText = await stdout.ConfigureAwait(false), errText = await stderr.ConfigureAwait(false);
        if (proc.ExitCode != 0) Log.Warn("AI安裝", $"Python 結束代碼 {proc.ExitCode}\n{errText}\n{outText}");
        return (proc.ExitCode, outText, errText);
    }
}
