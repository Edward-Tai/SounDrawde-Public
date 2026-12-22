using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoundVault.App.Services;

/// <summary>
/// LLM 供应商目录与调用（照 Cherry Studio 的形态：一个"供应商 + BaseURL + Key + 模型"四件套，
/// OpenAI 兼容的一大片共用同一个客户端，Anthropic / Gemini / Ollama 各一个）。
///
/// 只做**文本翻译**这一件事，所以接口很小：列模型、发一轮对话。
/// </summary>
public enum LlmKind
{
    OpenAiCompatible,
    Anthropic,
    Gemini,
    Ollama
}

public sealed record LlmProviderInfo(
    string Id,
    string Name,
    LlmKind Kind,
    string DefaultBaseUrl,
    IReadOnlyList<string> ExampleModels,
    bool NeedsKey,
    string Hint);

public static class LlmCatalog
{
    /// <summary>供应商清单。加新家只改这里（OpenAI 兼容的都不需要新客户端）。</summary>
    public static readonly IReadOnlyList<LlmProviderInfo> Providers = new List<LlmProviderInfo>
    {
        new("openai", "OpenAI", LlmKind.OpenAiCompatible, "https://api.openai.com/v1",
            new[] { "gpt-4o-mini", "gpt-4o", "gpt-4.1-mini" }, true, "官方 API"),

        new("deepseek", "DeepSeek", LlmKind.OpenAiCompatible, "https://api.deepseek.com/v1",
            new[] { "deepseek-chat", "deepseek-reasoner" }, true, "便宜、中文好，翻译够用"),

        new("moonshot", "Moonshot 月之暗面", LlmKind.OpenAiCompatible, "https://api.moonshot.cn/v1",
            new[] { "moonshot-v1-8k", "moonshot-v1-32k" }, true, ""),

        new("zhipu", "智谱 GLM", LlmKind.OpenAiCompatible, "https://open.bigmodel.cn/api/paas/v4",
            new[] { "glm-4-flash", "glm-4-plus" }, true, "glm-4-flash 免费额度多"),

        new("dashscope", "通义千问（兼容模式）", LlmKind.OpenAiCompatible,
            "https://dashscope.aliyuncs.com/compatible-mode/v1",
            new[] { "qwen-plus", "qwen-turbo", "qwen-max" }, true, ""),

        new("siliconflow", "硅基流动", LlmKind.OpenAiCompatible, "https://api.siliconflow.cn/v1",
            new[] { "Qwen/Qwen2.5-7B-Instruct", "deepseek-ai/DeepSeek-V3" }, true, "聚合多家开源模型"),

        new("anthropic", "Anthropic Claude", LlmKind.Anthropic, "https://api.anthropic.com",
            new[] { "claude-3-5-haiku-20241022", "claude-3-5-sonnet-20241022" }, true, ""),

        new("gemini", "Google Gemini", LlmKind.Gemini,
            "https://generativelanguage.googleapis.com/v1beta",
            new[] { "gemini-1.5-flash", "gemini-1.5-pro" }, true, ""),

        new("ollama", "Ollama（本地）", LlmKind.Ollama, "http://127.0.0.1:11434",
            new[] { "qwen2.5:7b", "llama3.1:8b" }, false, "本地跑，不联网、不要 key"),

        new("openai-compatible", "自定义（OpenAI 兼容）", LlmKind.OpenAiCompatible, "http://127.0.0.1:1234/v1",
            Array.Empty<string>(), false, "LM Studio / vLLM / OneAPI 等自建服务"),
    };

    public static LlmProviderInfo Find(string id) =>
        Providers.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? Providers[0];
}

/// <summary>一次翻译任务的设置（存 Store）。</summary>
public sealed class LlmSettings
{
    public string ProviderId { get; set; } = "deepseek";
    public string BaseUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public double Temperature { get; set; } = 0.2;
    public int TimeoutSeconds { get; set; } = 60;

    public LlmProviderInfo Provider => LlmCatalog.Find(ProviderId);

    public string EffectiveBaseUrl =>
        string.IsNullOrWhiteSpace(BaseUrl) ? Provider.DefaultBaseUrl.TrimEnd('/') : BaseUrl.TrimEnd('/');

    public bool Ready => !string.IsNullOrWhiteSpace(Model)
                         && (!Provider.NeedsKey || !string.IsNullOrWhiteSpace(ApiKey));
}

public interface ILlmClient
{
    Task<List<string>> ListModelsAsync(LlmSettings s, CancellationToken ct);
    Task<string> ChatAsync(LlmSettings s, string system, string user, CancellationToken ct);
}

public static class LlmClientFactory
{
    public static ILlmClient Create(LlmSettings s) => s.Provider.Kind switch
    {
        LlmKind.Anthropic => new AnthropicClient(),
        LlmKind.Gemini => new GeminiClient(),
        LlmKind.Ollama => new OllamaClient(),
        _ => new OpenAiCompatibleClient()
    };
}

// ── OpenAI 兼容（OpenAI / DeepSeek / Moonshot / 智谱 / 通义兼容 / 硅基流动 / 自建）──

internal sealed class OpenAiCompatibleClient : ILlmClient
{
    public async Task<List<string>> ListModelsAsync(LlmSettings s, CancellationToken ct)
    {
        using var http = Make(s);
        using var resp = await http.GetAsync(s.EffectiveBaseUrl + "/models", ct);

        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {Trim(body)}");

        using var doc = JsonDocument.Parse(body);
        var list = new List<string>();

        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            foreach (var m in data.EnumerateArray())
                if (m.TryGetProperty("id", out var id)) list.Add(id.GetString() ?? "");

        return list.Where(x => x.Length > 0).OrderBy(x => x).ToList();
    }

    public async Task<string> ChatAsync(LlmSettings s, string system, string user, CancellationToken ct)
    {
        using var http = Make(s);

        var payload = new Dictionary<string, object>
        {
            ["model"] = s.Model,
            ["temperature"] = s.Temperature,
            ["messages"] = new object[]
            {
                new { role = "system", content = system },
                new { role = "user", content = user }
            }
        };

        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await http.PostAsync(s.EffectiveBaseUrl + "/chat/completions", content, ct);

        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {Trim(body)}");

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
    }

    private static HttpClient Make(LlmSettings s)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(Math.Max(5, s.TimeoutSeconds)) };

        if (!string.IsNullOrWhiteSpace(s.ApiKey))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", s.ApiKey);

        return http;
    }

    private static string Trim(string s) => s.Length > 200 ? s[..200] : s;
}

// ── Anthropic ──

internal sealed class AnthropicClient : ILlmClient
{
    public async Task<List<string>> ListModelsAsync(LlmSettings s, CancellationToken ct)
    {
        using var http = Make(s);
        using var resp = await http.GetAsync(s.EffectiveBaseUrl + "/v1/models", ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {Trim(body)}");

        using var doc = JsonDocument.Parse(body);
        var list = new List<string>();

        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            foreach (var m in data.EnumerateArray())
                if (m.TryGetProperty("id", out var id)) list.Add(id.GetString() ?? "");

        return list.Where(x => x.Length > 0).ToList();
    }

    public async Task<string> ChatAsync(LlmSettings s, string system, string user, CancellationToken ct)
    {
        using var http = Make(s);

        var payload = new Dictionary<string, object>
        {
            ["model"] = s.Model,
            ["max_tokens"] = 2048,
            ["temperature"] = s.Temperature,
            ["system"] = system,
            ["messages"] = new object[] { new { role = "user", content = user } }
        };

        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await http.PostAsync(s.EffectiveBaseUrl + "/v1/messages", content, ct);

        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {Trim(body)}");

        using var doc = JsonDocument.Parse(body);
        var sb = new StringBuilder();

        foreach (var block in doc.RootElement.GetProperty("content").EnumerateArray())
            if (block.TryGetProperty("text", out var t)) sb.Append(t.GetString());

        return sb.ToString();
    }

    private static HttpClient Make(LlmSettings s)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(Math.Max(5, s.TimeoutSeconds)) };
        http.DefaultRequestHeaders.Add("anthropic-version", "2023-06-01");

        if (!string.IsNullOrWhiteSpace(s.ApiKey)) http.DefaultRequestHeaders.Add("x-api-key", s.ApiKey);

        return http;
    }

    private static string Trim(string s) => s.Length > 200 ? s[..200] : s;
}

// ── Gemini ──

internal sealed class GeminiClient : ILlmClient
{
    public async Task<List<string>> ListModelsAsync(LlmSettings s, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(Math.Max(5, s.TimeoutSeconds)) };
        using var resp = await http.GetAsync($"{s.EffectiveBaseUrl}/models?key={Uri.EscapeDataString(s.ApiKey)}", ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {Trim(body)}");

        using var doc = JsonDocument.Parse(body);
        var list = new List<string>();

        if (doc.RootElement.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
            foreach (var m in models.EnumerateArray())
                if (m.TryGetProperty("name", out var n))
                {
                    var name = n.GetString() ?? "";

                    if (name.StartsWith("models/", StringComparison.Ordinal)) name = name[7..];

                    if (name.Length > 0) list.Add(name);
                }

        return list;
    }

    public async Task<string> ChatAsync(LlmSettings s, string system, string user, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(Math.Max(5, s.TimeoutSeconds)) };

        var payload = new Dictionary<string, object>
        {
            ["system_instruction"] = new { parts = new[] { new { text = system } } },
            ["contents"] = new object[] { new { role = "user", parts = new[] { new { text = user } } } },
            ["generationConfig"] = new { temperature = s.Temperature }
        };

        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var url = $"{s.EffectiveBaseUrl}/models/{Uri.EscapeDataString(s.Model)}:generateContent?key={Uri.EscapeDataString(s.ApiKey)}";
        using var resp = await http.PostAsync(url, content, ct);

        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {Trim(body)}");

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("candidates")[0]
                  .GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString() ?? "";
    }

    private static string Trim(string s) => s.Length > 200 ? s[..200] : s;
}

// ── Ollama（本地）──

internal sealed class OllamaClient : ILlmClient
{
    public async Task<List<string>> ListModelsAsync(LlmSettings s, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(Math.Max(5, s.TimeoutSeconds)) };
        using var resp = await http.GetAsync(s.EffectiveBaseUrl + "/api/tags", ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {Trim(body)}");

        using var doc = JsonDocument.Parse(body);
        var list = new List<string>();

        if (doc.RootElement.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
            foreach (var m in models.EnumerateArray())
                if (m.TryGetProperty("name", out var n)) list.Add(n.GetString() ?? "");

        return list.Where(x => x.Length > 0).OrderBy(x => x).ToList();
    }

    public async Task<string> ChatAsync(LlmSettings s, string system, string user, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(Math.Max(10, s.TimeoutSeconds)) };

        var payload = new Dictionary<string, object>
        {
            ["model"] = s.Model,
            ["stream"] = false,
            ["options"] = new { temperature = s.Temperature },
            ["messages"] = new object[]
            {
                new { role = "system", content = system },
                new { role = "user", content = user }
            }
        };

        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await http.PostAsync(s.EffectiveBaseUrl + "/api/chat", content, ct);

        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {Trim(body)}");

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
    }

    private static string Trim(string s) => s.Length > 200 ? s[..200] : s;
}
