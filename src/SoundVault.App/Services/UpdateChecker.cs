using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SoundVault.App.Services;

public enum UpdateStatus
{
    /// <summary>已经是最新。</summary>
    UpToDate,
    /// <summary>有更新。</summary>
    Newer,
    /// <summary>没配置更新源。</summary>
    NoFeed,
    /// <summary>连不上 / 解析不了。</summary>
    Failed
}

public sealed record UpdateInfo(string Version, string Notes, string Url, string Sha256,
    string AssetUrl = "", string AssetName = "", long AssetSize = 0);

public sealed record UpdateResult(UpdateStatus Status, string Message, UpdateInfo? Info);

/// <summary>
/// 需求 4.7：检查更新、下载安装包并核对 SHA-256；安装由安装程式进行，见 UpdateDialog。
/// 更新源是一个 JSON：
///   { "version": "1.0.5", "notes": "修了什么", "url": "https://…下载页", "sha256": "可选" }
/// 也可以填本地文件路径（便于离线自测）。
/// </summary>
public static class UpdateChecker
{
    /// <summary>
    /// 内置更新源。打包发布时把这里换成你自己的地址（GitHub releases/latest 或自家 update.json 都行）。
    /// 环境变量 SV_UPDATE_FEED 可以覆盖它（内测用）。
    /// </summary>
    public const string DefaultFeedUrl = "https://api.github.com/repos/Edward-Tai/SounDrawde-Public/releases/latest";

    private static readonly HttpClient Http = BuildHttp();

    /// <summary>GitHub API 不接受没有 User-Agent 的请求（会 403），这里统一带上。</summary>
    private static HttpClient BuildHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SounDrawde-Updater/1.0");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    /// <summary>实际用的更新源：store 里填了就用它，否则再退回内置地址 / 环境变量。</summary>
    public static string ResolveFeed(string? fromStore)
    {
        string env = Environment.GetEnvironmentVariable("SV_UPDATE_FEED") ?? "";
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        if (!string.IsNullOrWhiteSpace(fromStore)) return fromStore.Trim();
        return DefaultFeedUrl;
    }

    /// <summary>当前版本，去掉第 4 位（1.0.4.2 → 1.0.4）。</summary>
    public static string CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            if (v is null) return "1.0.0";
            return $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public static async Task<UpdateResult> CheckAsync(string feed, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(feed))
            return new UpdateResult(UpdateStatus.NoFeed, "还没配置更新源", null);

        // 打包时忘了填占位地址：给一句人话，不要抛 404 给用户看
        if (feed.Contains("OWNER/REPO", StringComparison.OrdinalIgnoreCase))
            return new UpdateResult(UpdateStatus.NoFeed, "这个版本还没配置更新源（开发者打包时填一下就好）", null);

        string json;

        try
        {
            string f = feed.Trim();

            if (f.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                f.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                json = await Http.GetStringAsync(f, ct).ConfigureAwait(false);
            }
            else
            {
                string path = f.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                    ? new Uri(f).LocalPath
                    : f;

                if (!File.Exists(path))
                    return new UpdateResult(UpdateStatus.Failed, "更新源文件不存在：" + path, null);

                json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            }
        }
        catch (TaskCanceledException)
        {
            return new UpdateResult(UpdateStatus.Failed, "连更新源超时了（网络慢或者地址不对）", null);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // GitHub 專案未公開或尚未發布 Release 時都回 404
            return new UpdateResult(UpdateStatus.NoFeed, "目前还没有公开发布的版本", null);
        }
        catch (HttpRequestException ex)
        {
            return new UpdateResult(UpdateStatus.Failed, "连不上更新源：" + ex.Message, null);
        }
        catch (Exception ex)
        {
            return new UpdateResult(UpdateStatus.Failed, "读更新源失败：" + ex.Message, null);
        }

        UpdateInfo? info;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // 兼容自家 update.json 与 GitHub releases/latest 两种返回
            string ver = Get(root, "version");
            if (ver.Length == 0) ver = Get(root, "tag_name");
            if (ver.Length == 0) ver = Get(root, "name");
            if (ver.Length == 0)
                return new UpdateResult(UpdateStatus.Failed, "更新源里没有 version 字段", null);

            string notes = Get(root, "notes");
            if (notes.Length == 0) notes = Get(root, "body");

            // GitHub 的 url 是 API 地址，给人用要用 html_url
            string url = Get(root, "html_url");
            if (url.Length == 0) url = Get(root, "url");
            if (url.Length == 0) url = Get(root, "browser_download_url");

            string sha = Get(root, "sha256");
            if (sha.Length == 0) sha = AssetDigest(root);

            info = new UpdateInfo(ver, notes, url, sha, AssetUrlOf(root), AssetNameOf(root), AssetSizeOf(root));
        }
        catch (Exception ex)
        {
            return new UpdateResult(UpdateStatus.Failed, "更新源不是合法 JSON：" + ex.Message, null);
        }

        int cmp = Compare(Normalize(info.Version), Normalize(CurrentVersion));

        return cmp > 0
            ? new UpdateResult(UpdateStatus.Newer, $"发现新版本 {info.Version}（当前 {CurrentVersion}）", info)
            : new UpdateResult(UpdateStatus.UpToDate, $"已是最新版本（{CurrentVersion}）", info);
    }

    /// <summary>Release 的安裝檔：優先取「…-Setup.exe」，沒有就用第一個附件。</summary>
    private static JsonElement? PickAsset(JsonElement root)
    {
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        var list = assets.EnumerateArray().ToList();
        if (list.Count == 0) return null;
        int i = list.FindIndex(a => Get(a, "name").EndsWith("-Setup.exe", StringComparison.OrdinalIgnoreCase));
        return list[Math.Max(i, 0)];
    }

    /// <summary>能不能由程式下載並安裝：要有安全連線的安裝檔，而且有 SHA-256 可以核對。</summary>
    public static bool CanInstall(UpdateInfo info) =>
        Uri.TryCreate(info.AssetUrl, UriKind.Absolute, out var u)
        && (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback))
        && info.AssetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        && Regex.IsMatch(info.Sha256, "^[0-9a-fA-F]{64}$");

    public static bool SameVersion(string a, string b) => Compare(Normalize(a), Normalize(b)) == 0;

    private static readonly Regex Heading = new(@"^(#{1,6})\s+(.+?)\s*#*$", RegexOptions.Compiled);

    /// <summary>
    /// 從 Release 說明取出「更新內容」段落（到下一個同級或更高級標題為止），並轉成純文字；沒有這段就用全文。
    /// </summary>
    public static string ReleaseNotes(string markdown)
    {
        var lines = (markdown ?? "").Replace("\r\n", "\n").Split('\n');
        var part = new List<string>();
        int level = 0;
        bool fence = false;

        foreach (var line in lines)
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal)) fence = !fence;
            var m = fence ? Match.Empty : Heading.Match(line);
            if (level == 0)
            {
                if (m.Success && Regex.IsMatch(m.Groups[2].Value, "更新[內内]容|what.?s new|changelog|changes", RegexOptions.IgnoreCase))
                    level = m.Groups[1].Length;
                continue;
            }
            if (m.Success && m.Groups[1].Length <= level) break;
            part.Add(line);
        }

        string text = PlainText(part);
        return text.Length > 0 ? text : PlainText(lines);
    }

    private static string PlainText(IEnumerable<string> lines)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var raw in lines)
        {
            if (raw.TrimStart().StartsWith("```", StringComparison.Ordinal)) continue;
            string s = Heading.Replace(raw.TrimEnd(), "$2");
            s = Regex.Replace(s, @"^(\s*)[-*+]\s+", "$1• ");
            s = Regex.Replace(s, @"!?\[([^\]]*)\]\([^)]*\)", "$1");
            s = s.Replace("**", "").Replace("`", "");
            sb.Append(s).Append('\n');
        }
        return Regex.Replace(sb.ToString(), "\n{3,}", "\n\n").Trim();
    }

    /// <summary>GitHub 安裝檔附件的下載直鏈（自家 update.json 沒有則為空）。</summary>
    private static string AssetUrlOf(JsonElement root) => AssetField(root, "browser_download_url");

    private static string AssetNameOf(JsonElement root) => AssetField(root, "name");

    private static long AssetSizeOf(JsonElement root)
    {
        try
        {
            if (PickAsset(root) is { } a && a.TryGetProperty("size", out var s) && s.TryGetInt64(out var n)) return n;
        }
        catch { }
        return 0;
    }

    private static string AssetField(JsonElement root, string name)
    {
        try
        {
            if (PickAsset(root) is { } a) return Get(a, name);
        }
        catch { }
        return "";
    }

    /// <summary>下载更新包，边下边报进度（0..1），返回保存路径。失败抛异常。</summary>
    public static async Task<string> DownloadAsync(string url, string targetPath,
        IProgress<double>? progress, CancellationToken ct = default)
    {
        string dir = Path.GetDirectoryName(targetPath) ?? "";
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        long total = resp.Content.Headers.ContentLength ?? -1;
        long done = 0;

        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        await using (var dst = File.Create(targetPath))
        {
            var buf = new byte[81920];
            int n;

            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (total > 0) progress?.Report((double)done / total);
            }
        }

        return targetPath;
    }

    /// <summary>算文件 SHA-256（小写十六进制）。</summary>
    public static async Task<string> Sha256OfFileAsync(string path, CancellationToken ct = default)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        await using var fs = File.OpenRead(path);

        var hash = await sha.ComputeHashAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
    /// <summary>GitHub 的 asset.digest 形如 "sha256:xxxx"，取出来备用。</summary>
    private static string AssetDigest(JsonElement root)
    {
        try
        {
            if (PickAsset(root) is { } a)
            {
                string s = Get(a, "digest");
                return s.Substring(s.IndexOf(':') + 1);
            }
        }
        catch { }
        return "";
    }

    private static string Get(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "").Trim()
            : "";

    private static string Normalize(string v)
    {
        var s = (v ?? "").Trim().TrimStart('v', 'V');
        return s.Length == 0 ? "0" : s;
    }

    /// <summary>按点分数字比较；不像版本号的按字符串比。</summary>
    private static int Compare(string a, string b)
    {
        var pa = a.Split('.');
        var pb = b.Split('.');

        int n = Math.Max(pa.Length, pb.Length);

        for (int i = 0; i < n; i++)
        {
            string sa = i < pa.Length ? pa[i] : "0";
            string sb = i < pb.Length ? pb[i] : "0";

            if (int.TryParse(sa, out int x) && int.TryParse(sb, out int y))
            {
                if (x != y) return x.CompareTo(y);
            }
            else
            {
                int c = string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
            }
        }

        return 0;
    }
}
