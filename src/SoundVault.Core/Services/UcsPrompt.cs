using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoundVault.App.Services;

/// <summary>
/// 「AI 建议 UCS 分类」的**纯函数**部分：拼提示词 + 解析回复。不联网，可单测。
///
/// 输出格式刻意做得很死：只回一个 JSON 数组，元素 {"i":序号,"cat":"一级","sub":"二级"}，
/// 这样解析失败时能逐条丢掉、不影响其它条目。
/// </summary>
public static class UcsPrompt
{
    public static string Build(IReadOnlyList<string> names, IReadOnlyList<string> categories)
    {
        var sb = new StringBuilder();

        sb.AppendLine("你是音效素材编目员。给下面每条音效选一个 UCS 一级分类（必须从给定列表里原样挑），");
        sb.AppendLine("再写一个简短的二级分类（中文 2–6 个字，没有把握就留空串）。");
        sb.AppendLine();
        sb.AppendLine("只输出一个 JSON 数组，元素形如 {\"i\":1,\"cat\":\"GUNS\",\"sub\":\"手枪\"}；");
        sb.AppendLine("不要解释、不要代码块、不要多余文字。");
        sb.AppendLine();
        sb.AppendLine("可选一级分类（原样使用，不要改写）：");
        sb.AppendLine(string.Join(" / ", categories));
        sb.AppendLine();
        sb.AppendLine("待分类素材：");

        for (int i = 0; i < names.Count; i++)
            sb.AppendLine((i + 1) + ". " + names[i]);

        return sb.ToString();
    }

    public sealed record Suggestion(int Index, string Cat, string Sub);

    /// <summary>解析模型回复；容错：代码块、夹带解释、缺项、字段缺失都只影响那一条。</summary>
    public static List<Suggestion> Parse(string raw, int expected)
    {
        var result = new List<Suggestion>();
        if (string.IsNullOrWhiteSpace(raw)) return result;

        foreach (var candidate in Candidates(raw))
        {
            try
            {
                using var doc = JsonDocument.Parse(candidate);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;

                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;

                    int idx = 0;
                    string cat = "", sub = "";

                    if (el.TryGetProperty("i", out var iEl) && iEl.TryGetInt32(out var iv)) idx = iv;
                    if (el.TryGetProperty("cat", out var cEl)) cat = cEl.GetString() ?? "";
                    if (el.TryGetProperty("sub", out var sEl)) sub = sEl.GetString() ?? "";

                    if (idx < 1 || idx > expected) continue;
                    if (cat.Trim().Length == 0) continue;

                    result.Add(new Suggestion(idx, cat.Trim(), sub.Trim()));
                }

                if (result.Count > 0) return result;
            }
            catch
            {
                // 换下一个候选
            }
        }

        return result;
    }

    private static IEnumerable<string> Candidates(string raw)
    {
        yield return raw.Trim();

        int a = raw.IndexOf('[');
        int b = raw.LastIndexOf(']');

        if (a >= 0 && b > a) yield return raw.Substring(a, b - a + 1);
    }

    /// <summary>调一次模型；失败抛异常，由调用方决定退路。</summary>
    public static async Task<List<Suggestion>> SuggestAsync(LlmSettings settings, IReadOnlyList<string> names,
                                                            IReadOnlyList<string> categories, CancellationToken ct = default)
    {
        if (names.Count == 0) return new List<Suggestion>();

        var client = LlmClientFactory.Create(settings);
        var raw = await client.ChatAsync(settings, "你是音效编目助手，只输出 JSON。",
                                         Build(names, categories), ct);

        return Parse(raw, names.Count);
    }
}
