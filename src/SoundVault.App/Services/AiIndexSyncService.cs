using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoundVault.App.Services;

public sealed record AiIndexSyncResult(bool Ok, bool NoChanges, int ExitCode, double ElapsedSeconds, string Error);

/// <summary>
/// 本地 ai-engine\index_full 與跨機同步資料夾（&lt;SyncDir&gt;\index_full）之間的鏡像同步服務。
/// 透過 robocopy /MIR 執行差異複製，避免直接讀寫雲端同步檔造成鎖檔或損壞。
/// </summary>
public static class AiIndexSyncService
{
    public static readonly string[] RequiredFiles =
    {
        @"glap\embeddings.npy",
        @"clap2\embeddings.npy",
        @"dasheng\embeddings.npy",
        "file_stats.json"
    };

    private static readonly string[] ExcludedPatterns =
    {
        "_update_status.json",
        "errors.log",
        "*.tmp"
    };

    public static string ResolveLocalIndexDir(string engineDir)
    {
        string indexDir = "index_full";
        try
        {
            string cfgPath = Path.Combine(engineDir, "config.json");
            if (File.Exists(cfgPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath, Encoding.UTF8));
                if (doc.RootElement.TryGetProperty("index_dir", out var prop) &&
                    prop.ValueKind == JsonValueKind.String)
                {
                    var val = prop.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(val))
                        indexDir = val;
                }
            }
        }
        catch { }

        return Path.IsPathRooted(indexDir)
            ? Path.GetFullPath(indexDir)
            : Path.GetFullPath(Path.Combine(engineDir, indexDir));
    }

    /// <summary>單一音效庫與多音效庫的索引路徑寫法不同，互相覆蓋會讓搜尋結果全部找不到檔案。</summary>
    public static bool IsSameLayout(string sourceDir, string targetDir)
    {
        if (!File.Exists(Path.Combine(targetDir, "file_stats.json"))) return true;
        return File.Exists(Path.Combine(sourceDir, "libraries.json")) == File.Exists(Path.Combine(targetDir, "libraries.json"));
    }

    public static string ResolveSyncIndexDir(string syncDir)
        => Path.Combine(syncDir.Trim(), "index_full");

    public static (bool Ok, string Error) ValidateSourceDir(string sourceDir)
    {
        if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir))
            return (false, $"找不到來源索引資料夾：\n{sourceDir}");

        var problems = new List<string>();
        foreach (var rel in RequiredFiles)
        {
            string full = Path.Combine(sourceDir, rel);
            if (!File.Exists(full))
            {
                problems.Add($"- {rel}（不存在）");
                continue;
            }
            try
            {
                if (new FileInfo(full).Length <= 0)
                    problems.Add($"- {rel}（檔案為 0 byte）");
            }
            catch (Exception ex)
            {
                problems.Add($"- {rel}（無法讀取：{ex.Message}）");
            }
        }

        if (problems.Count > 0)
        {
            return (false, "來源索引不完整，已攔截鏡像以防覆蓋毀損：\n" + string.Join("\n", problems));
        }

        return (true, "");
    }

    public static DateTime? GetLatestIndexTimeUtc(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;

        DateTime? latest = null;
        foreach (var rel in RequiredFiles)
        {
            string full = Path.Combine(dir, rel);
            if (!File.Exists(full)) continue;
            try
            {
                var t = File.GetLastWriteTimeUtc(full);
                if (latest is null || t > latest.Value) latest = t;
            }
            catch { }
        }
        return latest;
    }

    public static bool IsTargetNewer(string sourceDir, string targetDir, out DateTime? srcUtc, out DateTime? dstUtc)
    {
        srcUtc = GetLatestIndexTimeUtc(sourceDir);
        dstUtc = null;
        if (string.IsNullOrWhiteSpace(targetDir) || !File.Exists(Path.Combine(targetDir, "file_stats.json")))
            return false;

        dstUtc = GetLatestIndexTimeUtc(targetDir);
        if (srcUtc is null || dstUtc is null) return false;
        return (dstUtc.Value - srcUtc.Value).TotalSeconds > 2.0;
    }

    private static string NormalizeRoboPath(string path)
    {
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return full;
        return full.TrimEnd('\\', '/');
    }

    public static async Task<AiIndexSyncResult> MirrorAsync(string sourceDir, string targetDir, CancellationToken ct = default)
    {
        var (ok, err) = ValidateSourceDir(sourceDir);
        if (!ok)
            return new AiIndexSyncResult(false, false, -1, 0, err);

        try
        {
            Directory.CreateDirectory(targetDir);
        }
        catch (Exception ex)
        {
            return new AiIndexSyncResult(false, false, -1, 0, $"無法建立目標資料夾：\n{targetDir}\n\n{ex.Message}");
        }

        string srcNorm = NormalizeRoboPath(sourceDir);
        string dstNorm = NormalizeRoboPath(targetDir);

        var psi = new ProcessStartInfo
        {
            FileName = "robocopy",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add(srcNorm);
        psi.ArgumentList.Add(dstNorm);
        psi.ArgumentList.Add("/MIR");
        psi.ArgumentList.Add("/R:2");
        psi.ArgumentList.Add("/W:2");
        psi.ArgumentList.Add("/NP");
        psi.ArgumentList.Add("/NDL");
        psi.ArgumentList.Add("/XF");
        foreach (var exPat in ExcludedPatterns)
            psi.ArgumentList.Add(exPat);

        var sw = Stopwatch.StartNew();
        using var proc = new Process { StartInfo = psi };
        try
        {
            if (!proc.Start())
                return new AiIndexSyncResult(false, false, -1, 0, "無法啟動 robocopy。");

            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            sw.Stop();

            int rc = proc.ExitCode;
            if (rc >= 8)
            {
                string tail = ExtractErrorTail(stderr, stdout);
                return new AiIndexSyncResult(false, false, rc, sw.Elapsed.TotalSeconds,
                    $"robocopy 同步失敗（結束碼：{rc}）。" + (string.IsNullOrEmpty(tail) ? "" : "\n" + tail));
            }

            return new AiIndexSyncResult(true, rc == 0, rc, sw.Elapsed.TotalSeconds, "");
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new AiIndexSyncResult(false, false, -2, sw.Elapsed.TotalSeconds, "同步已取消。");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new AiIndexSyncResult(false, false, -1, sw.Elapsed.TotalSeconds, $"同步發生錯誤：{ex.Message}");
        }
    }

    private static string ExtractErrorTail(string stderr, string stdout)
    {
        string combined = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        if (string.IsNullOrWhiteSpace(combined)) return "";
        var lines = combined
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .TakeLast(6);
        return string.Join("\n", lines);
    }
}
