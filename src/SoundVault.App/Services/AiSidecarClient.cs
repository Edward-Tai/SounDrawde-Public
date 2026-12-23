using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace SoundVault.App.Services;

public sealed class AiUpdateStatus
{
    [JsonPropertyName("state")] public string State { get; set; } = "";
    [JsonPropertyName("message")] public string Message { get; set; } = "";
    [JsonPropertyName("done")] public int Done { get; set; }
    [JsonPropertyName("total")] public int Total { get; set; }
    [JsonPropertyName("error")] public string Error { get; set; } = "";
    /// <summary>需要使用者確認才能繼續的原因；"removed"＝大量音檔消失，同意後以 force 重跑。</summary>
    [JsonPropertyName("confirm")] public string Confirm { get; set; } = "";
}

public sealed class AiDuplicateGroup
{
    [JsonPropertyName("similarity")] public double Similarity { get; set; }
    [JsonPropertyName("paths")] public List<string> Paths { get; set; } = new();
}

public sealed class AiDuplicateResponse
{
    [JsonPropertyName("groups")] public List<AiDuplicateGroup> Groups { get; set; } = new();
    [JsonPropertyName("scanned")] public int Scanned { get; set; }
    [JsonPropertyName("total_in_scope")] public int TotalInScope { get; set; }
    [JsonPropertyName("truncated")] public bool Truncated { get; set; }
    [JsonPropertyName("elapsed_ms")] public int ElapsedMs { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
}

public sealed class AiStatus
{
    [JsonPropertyName("state")] public string State { get; set; } = "stopped";
    [JsonPropertyName("message")] public string Message { get; set; } = "";
    [JsonPropertyName("error")] public string Error { get; set; } = "";
    [JsonPropertyName("clap2_ready")] public bool Clap2Ready { get; set; }
    [JsonPropertyName("models")] public List<string> Models { get; set; } = new();
    [JsonPropertyName("total_clips")] public int TotalClips { get; set; }
    [JsonPropertyName("unique_files")] public int UniqueFiles { get; set; }
    [JsonPropertyName("index_dir")] public string IndexDir { get; set; } = "";
    [JsonPropertyName("lib_root")] public string LibRoot { get; set; } = "";
    [JsonPropertyName("vram_mb")] public int? VramMb { get; set; }
    [JsonPropertyName("update_status")] public AiUpdateStatus? UpdateStatus { get; set; }

    // 以下只有聲淵管理的 AI（多音效庫）才會回報
    [JsonPropertyName("managed")] public bool Managed { get; set; }
    [JsonPropertyName("has_gpu")] public bool HasGpu { get; set; } = true;
    [JsonPropertyName("resumable")] public bool Resumable { get; set; }
    [JsonPropertyName("offline_libraries")] public List<string> OfflineLibraries { get; set; } = new();
    [JsonPropertyName("removed_libraries")] public List<string> RemovedLibraries { get; set; } = new();
}

public sealed class AiQueryInfo
{
    [JsonPropertyName("raw")] public string Raw { get; set; } = "";
    [JsonPropertyName("has_cjk")] public bool HasCjk { get; set; }
    [JsonPropertyName("zh_hans")] public string ZhHans { get; set; } = "";
    [JsonPropertyName("en")] public string En { get; set; } = "";
    [JsonPropertyName("keywords")] public List<string> Keywords { get; set; } = new();
}

public sealed class AiSearchHit
{
    [JsonPropertyName("rel_path")] public string RelPath { get; set; } = "";
    [JsonPropertyName("full_path")] public string FullPath { get; set; } = "";
    [JsonPropertyName("start")] public double? Start { get; set; }
    [JsonPropertyName("end")] public double? End { get; set; }
    [JsonPropertyName("score")] public double Score { get; set; }
    [JsonPropertyName("vec_score")] public double? VecScore { get; set; }
    [JsonPropertyName("kw_boost")] public double KwBoost { get; set; }
    [JsonPropertyName("consensus")] public bool Consensus { get; set; }
    [JsonPropertyName("models")] public Dictionary<string, double> Models { get; set; } = new();
}

public sealed class AiSearchResponse
{
    [JsonPropertyName("hits")] public List<AiSearchHit> Hits { get; set; } = new();
    [JsonPropertyName("clap2_hits")] public List<AiSearchHit>? Clap2Hits { get; set; }
    [JsonPropertyName("glap_hits")] public List<AiSearchHit>? GlapHits { get; set; }
    [JsonPropertyName("query_info")] public AiQueryInfo? QueryInfo { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("models_used")] public List<string>? ModelsUsed { get; set; }
    [JsonPropertyName("used_weights")] public Dictionary<string, double>? UsedWeights { get; set; }
}

/// <summary>AI 檢索分數與藍字標註格式化純函式（供列表顯示與單元測試共用）。</summary>
public static class AiTagFormatter
{
    public static double? ComputeWeightedVecScore(AiSearchHit hit, IReadOnlyDictionary<string, double>? usedWeights = null)
    {
        if (hit.VecScore.HasValue)
            return hit.VecScore.Value;

        if (hit.Models is not { Count: > 0 })
            return null;

        if (usedWeights is { Count: > 0 })
        {
            double wSum = 0;
            double vSum = 0;
            foreach (var (model, weight) in usedWeights)
            {
                if (weight <= 0) continue;
                if (hit.Models.TryGetValue(model, out var val))
                {
                    wSum += weight;
                    vSum += weight * val;
                }
            }
            if (wSum > 0)
                return vSum / wSum;
        }

        double total = 0;
        foreach (var val in hit.Models.Values) total += val;
        return total / hit.Models.Count;
    }

    public static string FormatShortSec(double sec)
    {
        int total = Math.Max(0, (int)Math.Floor(sec));
        return $"{total / 60}:{total % 60:00}";
    }

    public static string FormatTag(AiSearchHit hit, bool includeScore, IReadOnlyDictionary<string, double>? usedWeights = null)
    {
        var parts = new List<string>(5);
        if (hit.Consensus)
            parts.Add(Lang.T("双模共识"));

        if (hit.Start is double s && hit.End is double e && e > s)
            parts.Add($"{FormatShortSec(s)}–{FormatShortSec(e)}");

        if (includeScore)
        {
            var vec = ComputeWeightedVecScore(hit, usedWeights);
            if (vec.HasValue)
                parts.Add(Lang.T($"向量 {vec.Value:0.000}"));

            parts.Add($"Z {hit.Score:0.00}");

            if (hit.KwBoost > 0.001)
                parts.Add(Lang.T($"+关键字 {hit.KwBoost:0.00}"));
        }

        return string.Join(" · ", parts);
    }
}

/// <summary>
/// 聲淵本機 Python AI Sidecar 客戶端：
///   - 無視窗靜默啟動 ai-engine/server.py，提供 CLAP2-Large + GLAP + Dasheng 檢索服務；
///   - 關閉聲淵或釋放顯存時自動透過 /api/shutdown 與子行程樹清理，不留殘餘背景行程。
/// </summary>
public sealed class AiSidecarClient : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
    private readonly object _procLock = new();
    private readonly Queue<string> _stderrTail = new();
    private Process? _proc;
    private bool _disposed;

    private readonly string? _configPath;
    private readonly AiRuntime? _runtime;      // 聲淵替使用者安裝的 Python 與模型（和 AI 設定檔同一個資料夾）

    public int Port { get; private set; }
    /// <summary>AI 的音效庫與索引位置由聲淵提供；引擎資料夾自帶 config.json（開發機）時為 false，一切照該檔執行。</summary>
    public bool IsManaged => EngineDir is not null && _configPath is not null && AiEngineConfig.IsManaged(EngineDir);
    public string? ConfigPath => _configPath;
    public string? EngineDir { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public bool HasEngine => !string.IsNullOrEmpty(EngineDir);
    public bool IsProcessAlive
    {
        get
        {
            lock (_procLock)
                return _proc is not null && !_proc.HasExited;
        }
    }

    public string LastErrorTail
    {
        get
        {
            lock (_stderrTail)
                return string.Join("\n", _stderrTail);
        }
    }

    public AiSidecarClient(int port, string? configuredEngineDir, string? configPath = null)
    {
        _configPath = configPath;
        _configuredEngineDir = configuredEngineDir;
        _runtime = Path.GetDirectoryName(configPath) is { Length: > 0 } aiDir ? new AiRuntime(aiDir) : null;
        Port = port > 0 ? port : 17860;
        RefreshEngine();
    }

    private readonly string? _configuredEngineDir;

    /// <summary>重新尋找引擎（AI 剛安裝完成時）。</summary>
    public void RefreshEngine() => EngineDir = DiscoverEngineDir(_configuredEngineDir, _runtime);

    private static string VenvPython(string engineDir) => Path.Combine(engineDir, ".venv", "Scripts", "python.exe");

    /// <summary>引擎資料夾自帶 .venv（開發機）就用它，否則用聲淵安裝的執行環境。</summary>
    public bool UsesInstalledRuntime => EngineDir is not null && !File.Exists(VenvPython(EngineDir));

    public static string? DiscoverEngineDir(string? configured, AiRuntime? runtime = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured))
            candidates.Add(configured.Trim());

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "ai-engine"));

        // 從執行目錄與目前工作目錄向上探索（開發期直接從 _local\dist 或 bin\Release 啟動也能找到）
        // 可攜版只認自己資料夾裡的引擎，不誤用外層其他安裝
        foreach (var seed in AppPaths.Portable ? Array.Empty<string>() : new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var cur = new DirectoryInfo(seed);
            for (int i = 0; i < 6 && cur is not null; i++, cur = cur.Parent)
                candidates.Add(Path.Combine(cur.FullName, "ai-engine"));
        }

        bool installed = runtime is { IsUsable: true };
        foreach (var c in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(Path.Combine(c, "server.py"))
                && (File.Exists(VenvPython(c)) || (installed && AiEngineConfig.IsManaged(c))))
                return c;
        }
        return null;
    }

    public async Task<AiStatus?> GetStatusAsync(CancellationToken ct = default)
    {
        try
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(2));
            using var resp = await _http.GetAsync($"{BaseUrl}/api/status", reqCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync(reqCts.Token).ConfigureAwait(false);
            var st = JsonSerializer.Deserialize<AiStatus>(json);
            // 同一台電腦的另一份聲淵可能正用著同一個埠口，別把它的引擎當成自己的
            return st is not null && st.Managed == IsManaged ? st : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> StartAsync(CancellationToken ct = default)
    {
        if (_disposed) return false;

        // 若該埠口已有服務運行則直接沿用
        var existing = await GetStatusAsync(ct).ConfigureAwait(false);
        if (existing is not null) return true;

        if (EngineDir is null) RefreshEngine();
        if (EngineDir is null) return false;

        var pyExe = UsesInstalledRuntime ? _runtime!.PythonExe : VenvPython(EngineDir);
        var serverPy = Path.Combine(EngineDir, "server.py");
        if (!File.Exists(pyExe) || !File.Exists(serverPy)) return false;

        if (IsManaged && !IsProcessAlive && !IsPortFree(Port)) Port = FindFreePort();

        lock (_procLock)
        {
            if (_proc is not null && !_proc.HasExited) return true;
            lock (_stderrTail) _stderrTail.Clear();

            var psi = new ProcessStartInfo
            {
                FileName = pyExe,
                Arguments = $"-u -W ignore \"{serverPy}\" --port {Port}",
                WorkingDirectory = EngineDir,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardErrorEncoding = Encoding.UTF8,
                StandardOutputEncoding = Encoding.UTF8
            };
            psi.Environment["PYTHONUTF8"] = "1";
            if (IsManaged) psi.Environment["SV_AI_CONFIG"] = _configPath;
            if (UsesInstalledRuntime) _runtime!.ApplyEnvironment(psi.Environment, _runtime.ReadMarker()?.ForceCpu == true);

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                lock (_stderrTail)
                {
                    if (_stderrTail.Count >= 30) _stderrTail.Dequeue();
                    _stderrTail.Enqueue(e.Data);
                }
            };
            proc.OutputDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                Log.Info("AI引擎", e.Data);
            };
            proc.Start();
            proc.BeginErrorReadLine();
            proc.BeginOutputReadLine();
            _proc = proc;
        }

        // 等 Flask 開始回應 /api/status（放寬至 18s，避免冷載入 torch_cuda.dll 誤判失敗；
        // 別人的電腦硬碟可能較慢、防毒會逐檔掃描，給 90s，行程提早結束時會直接離開）
        for (int i = 0; i < (UsesInstalledRuntime ? 300 : 60) && !ct.IsCancellationRequested; i++)
        {
            var st = await GetStatusAsync(ct).ConfigureAwait(false);
            if (st is not null) return true;
            if (!IsProcessAlive)
            {
                Log.Warn("AI引擎", "背景 AI 引擎提早結束：\n" + LastErrorTail);
                return false;
            }
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
        return await GetStatusAsync(ct).ConfigureAwait(false) is not null;
    }

    private static bool IsPortFree(int port)
    {
        try
        {
            var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
            l.Start();
            l.Stop();
            return true;
        }
        catch (System.Net.Sockets.SocketException) { return false; }
    }

    private static int FindFreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public async Task StopAsync()
    {
        // 管理模式只關自己啟動的引擎，不對同埠口的其他引擎送關閉要求
        if (!IsManaged || IsProcessAlive) try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1200));
            using var content = new StringContent("{}", Encoding.UTF8, "application/json");
            await _http.PostAsync($"{BaseUrl}/api/shutdown", content, cts.Token).ConfigureAwait(false);
        }
        catch { }

        Process? p;
        lock (_procLock)
        {
            p = _proc;
            _proc = null;
        }
        if (p is not null)
        {
            try
            {
                if (!p.HasExited)
                {
                    await Task.Delay(400).ConfigureAwait(false);
                    if (!p.HasExited) p.Kill(entireProcessTree: true);
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
    }

    private static AiSearchResponse ParseSearchResponse(HttpResponseMessage resp, string body)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<AiSearchResponse>(body);
            if (parsed is not null)
            {
                if (!resp.IsSuccessStatusCode && string.IsNullOrEmpty(parsed.Error))
                    parsed.Error = $"AI 服務回應異常（HTTP {(int)resp.StatusCode}）";
                return parsed;
            }
        }
        catch { }
        return new AiSearchResponse
        {
            Error = resp.IsSuccessStatusCode
                ? "AI 服務回傳格式無法解析"
                : $"AI 服務回應異常（HTTP {(int)resp.StatusCode}）"
        };
    }

    public async Task<AiSearchResponse?> SearchAsync(string query, int k = 120, bool excludeVo = true, CancellationToken ct = default)
    {
        var url = $"{BaseUrl}/api/search?q={Uri.EscapeDataString(query)}&k={k}&exclude_vo={(excludeVo ? "1" : "0")}";
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseSearchResponse(resp, json);
    }

    public async Task<AiSearchResponse?> SimilarAsync(
        string filePath, double? startSec = null, double? endSec = null,
        string mode = "balanced", int k = 120, bool excludeVo = true, CancellationToken ct = default)
    {
        var sb = new StringBuilder($"{BaseUrl}/api/similar?path={Uri.EscapeDataString(filePath)}");
        if (startSec is double s) sb.Append($"&start={s.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}");
        if (endSec is double e) sb.Append($"&end={e.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}");
        sb.Append($"&mode={Uri.EscapeDataString(mode)}&k={k}&exclude_vo={(excludeVo ? "1" : "0")}");

        using var resp = await _http.GetAsync(sb.ToString(), ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseSearchResponse(resp, json);
    }

    public async Task<AiSearchResponse?> SimilarSelectionAsync(
        string filePath, double startSec, double endSec,
        string mode = "balanced", int k = 120, bool excludeVo = true, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            file_path = filePath,
            start_sec = startSec,
            end_sec = endSec,
            mode,
            k,
            exclude_vo = excludeVo
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"{BaseUrl}/api/similar_selection", content, ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseSearchResponse(resp, json);
    }

    public async Task<AiDuplicateResponse> FindDuplicatesAsync(
        string? scopePrefix,
        bool crossLibrary,
        double threshold = 0.97,
        int maxGroups = 200,
        CancellationToken ct = default)
    {
        try
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(120));
            var payload = JsonSerializer.Serialize(new
            {
                scope_prefix = scopePrefix ?? "",
                cross_library = crossLibrary,
                threshold,
                max_groups = maxGroups,
                max_scan = 15000
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync($"{BaseUrl}/api/duplicates", content, reqCts.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(reqCts.Token).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<AiDuplicateResponse>(body);
            if (parsed is not null)
            {
                if (!resp.IsSuccessStatusCode && string.IsNullOrWhiteSpace(parsed.Error))
                    parsed.Error = $"AI 服务返回 {(int)resp.StatusCode}";
                return parsed;
            }
            return new AiDuplicateResponse { Error = $"AI 服务返回 {(int)resp.StatusCode}" };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new AiDuplicateResponse { Error = "连接 AI 引擎失败：" + ex.Message };
        }
    }

    /// <summary>停止進行中的建立／更新索引；已算好的批次保留，下次接續。</summary>
    public async Task StopUpdateAsync(CancellationToken ct = default)
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"{BaseUrl}/api/update/stop", content, ct).ConfigureAwait(false);
    }

    /// <param name="force">同意移除大量已消失音檔的索引。</param>
    /// <param name="purgeRemoved">一併清除已移出聲淵的音效庫索引。</param>
    public async Task<(bool Started, string Message)> StartUpdateAsync(bool force = false, bool purgeRemoved = false, CancellationToken ct = default)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { force, purge_removed = purgeRemoved }), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"{BaseUrl}/api/update/start", content, ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(json);
            bool started = doc.RootElement.TryGetProperty("started", out var s) && s.GetBoolean();
            string msg = doc.RootElement.TryGetProperty("message", out var m) ? (m.GetString() ?? "") : "";
            return (started, msg);
        }
        catch
        {
            return (false, resp.IsSuccessStatusCode ? "AI 服務回傳格式無法解析" : $"AI 服務回應異常（HTTP {(int)resp.StatusCode}）");
        }
    }

    /// <summary>僅釋放 HttpClient 資源，不停止背景 AI 引擎行程（供設定窗臨時客戶端使用）。</summary>
    internal void DisposeClientOnly()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
        _http.Dispose();
    }
}
