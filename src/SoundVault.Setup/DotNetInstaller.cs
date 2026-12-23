using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace SoundVault.Setup;

/// <summary>微軟官方清單裡的一個 .NET 桌面執行環境安裝檔。</summary>
internal sealed record RuntimePackage(string Version, Uri Url, string Sha512);

/// <summary>
/// 缺少 .NET 桌面執行環境時的下載與安裝。
/// 版本、網址與 SHA-512 都來自微軟的發行清單；核對不符就不執行。
/// </summary>
internal static class DotNetInstaller
{
    public const string ManualUrl = "https://dotnet.microsoft.com/download/dotnet/10.0";

    private const string ReleasesUrl =
        "https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json";
    private const string InstallerFile = "windowsdesktop-runtime-win-x64.exe";

    /// <summary>這麼久沒收到任何資料就視為斷線。</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>從發行清單挑出最新的正式版（清單由新到舊排列）。</summary>
    public static RuntimePackage Parse(string releasesJson)
    {
        using var doc = JsonDocument.Parse(releasesJson);

        foreach (var release in doc.RootElement.GetProperty("releases").EnumerateArray())
        {
            if (!release.TryGetProperty("windowsdesktop", out var desktop) || desktop.ValueKind != JsonValueKind.Object) continue;

            var version = desktop.GetProperty("version").GetString() ?? "";
            if (version.Length == 0 || version.Contains('-')) continue;      // 預覽版

            foreach (var file in desktop.GetProperty("files").EnumerateArray())
            {
                if (file.GetProperty("name").GetString() != InstallerFile) continue;

                var hash = file.GetProperty("hash").GetString() ?? "";
                if (!Uri.TryCreate(file.GetProperty("url").GetString(), UriKind.Absolute, out var url)
                    || !IsMicrosoft(url) || hash.Length != 128)
                    throw new InvalidDataException("微軟的下載清單內容不符合預期，為了安全沒有下載。");

                return new RuntimePackage(version, url, hash);
            }
        }

        throw new InvalidDataException("微軟的下載清單裡找不到 .NET 10 桌面執行環境（x64）。");
    }

    public static bool IsMicrosoft(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps && url.Host.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>下載到 path；progress 回報 0–1（伺服器沒給大小時不回報）。</summary>
    public static async Task DownloadAsync(HttpClient http, Uri url, string path, Action<double> progress, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);

        try
        {
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            resp.EnsureSuccessStatusCode();

            long total = resp.Content.Headers.ContentLength ?? 0, done = 0;
            await using var src = await resp.Content.ReadAsStreamAsync(stall.Token);
            await using var dst = File.Create(path);

            var buffer = new byte[128 * 1024];
            int read;
            while ((read = await src.ReadAsync(buffer, stall.Token)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), stall.Token);
                done += read;
                stall.CancelAfter(StallTimeout);
                if (total > 0) progress((double)done / total);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("連線逾時，請檢查網路後重試。");
        }
    }

    public static bool HashMatches(Stream file, string sha512) =>
        Convert.ToHexString(SHA512.HashData(file)).Equals(sha512, StringComparison.OrdinalIgnoreCase);

    /// <summary>安裝程式的結束代碼：0 成功、1638 已有較新版本、3010/1641 成功但要重新開機。</summary>
    public static bool IsSuccess(int exitCode, out bool needRestart)
    {
        needRestart = exitCode is 3010 or 1641;
        return needRestart || exitCode is 0 or 1638;
    }

    /// <summary>下載、核對並安裝。回傳是否需要重新開機；使用者取消時丟 OperationCanceledException。</summary>
    public static async Task<bool> RunAsync(Action<double, string> progress, Action downloadDone, CancellationToken ct)
    {
        var temp = Path.Combine(Path.GetTempPath(), "SoundVault-dotnet-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(temp);

        try
        {
            using var http = new HttpClient { Timeout = StallTimeout };

            progress(0, "正在向微軟查詢 .NET 10 的最新版本…");
            var pkg = Parse(await http.GetStringAsync(ReleasesUrl, ct));
            SetupLog.Info(".NET", $"下載 {pkg.Version} ← {pkg.Url}");

            var exe = Path.Combine(temp, $"windowsdesktop-runtime-{pkg.Version}-win-x64.exe");
            await DownloadAsync(http, pkg.Url, exe,
                p => progress(p * 0.8, $"正在從微軟下載 .NET {pkg.Version}… {p:P0}"), ct);

            ct.ThrowIfCancellationRequested();
            downloadDone();
            progress(0.8, "正在核對下載的檔案…");

            // 核對後到安裝結束都不放開：只允許別人讀，避免檔案在執行前被換掉
            using var locked = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!await Task.Run(() => HashMatches(locked, pkg.Sha512), CancellationToken.None))
                throw new InvalidDataException("下載的 .NET 安裝檔與微軟公布的雜湊值不符，沒有執行。請重試。");

            progress(0.85, "正在安裝 .NET（請在 Windows 的權限視窗按「是」）…");

            using var p = Process.Start(new ProcessStartInfo(exe, "/install /passive /norestart")
            { UseShellExecute = true, Verb = "runas" })
                ?? throw new InvalidOperationException("無法啟動 .NET 安裝程式。");
            await p.WaitForExitAsync(CancellationToken.None);

            SetupLog.Info(".NET", "安裝程式結束代碼=" + p.ExitCode);
            if (p.ExitCode == 1602) throw new OperationCanceledException("使用者取消了 .NET 安裝");
            if (!IsSuccess(p.ExitCode, out var restart))
                throw new InvalidOperationException($".NET 安裝程式回報失敗（代碼 {p.ExitCode}）。");

            return restart;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)      // 使用者在 UAC 按「否」
        {
            throw new OperationCanceledException("使用者沒有同意系統管理員權限", ex);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }
}
