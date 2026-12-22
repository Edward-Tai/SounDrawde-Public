using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace SoundVault.App.Services;

/// <summary>LLM 翻译的**纯函数**部分（提示词构造 + 回复解析），不联网、可单测。</summary>
public static class LlmPrompt
{    public const string SystemPrompt =
        "你是音效素材元数据翻译器。把用户给的英文（或其他语言）音效名称/描述译成简体中文。\n" +
        "要求：\n" +
        "1. 只输出一个 JSON 数组，长度与输入相同、顺序与输入相同，元素是字符串；\n" +
        "2. 不要输出解释、不要加代码块标记、不要加编号；\n" +
        "3. 专业术语保留行业习惯（如 whoosh→呼啸，foley→拟音，IR→脉冲响应，UCS→UCS 分类）；\n" +
        "4. 已经含中文的项原样返回；无法判断时按字面直译。";

    /// <summary>把待译文本拼成请求正文。</summary>
    public static string BuildPrompt(IReadOnlyList<string> terms)
    {
        var sb = new StringBuilder();
        sb.AppendLine("待翻译（共 " + terms.Count + " 条，按顺序输出同样数量的中文）：");
        sb.AppendLine("[");

        for (int i = 0; i < terms.Count; i++)
        {
            sb.Append("  \"");
            sb.Append(JsonEscape(terms[i]));
            sb.Append(i == terms.Count - 1 ? "\"" : "\",");
            sb.AppendLine();
        }

        sb.AppendLine("]");
        return sb.ToString();
    }

    /// <summary>
    /// 从模型回复里抽出译文数组。容错顺序：整体 JSON 数组 → 代码块里的数组 → 逐行。
    /// 返回长度 = 期望长度，缺的填空串（调用方再回落到词表）。
    /// </summary>
    public static string[] ParseTranslations(string raw, int expected)
    {
        var result = new string[Math.Max(0, expected)];
        if (result.Length == 0) return result;

        Array.Fill(result, string.Empty);   // 未解析到的项必须是空串，不能是 null

        foreach (var candidate in Candidates(raw))
        {
            if (TryParseArray(candidate, result)) return result;
        }

        // 最后退路：按行取，去掉编号 / 引号
        var lines = raw.Split('\n')
                       .Select(l => l.Trim().Trim(',', '"', ' ', '\r'))
                       .Where(l => l.Length > 0 && !l.StartsWith("```", StringComparison.Ordinal))
                       .Take(result.Length)
                       .ToArray();

        for (int i = 0; i < result.Length; i++) result[i] = i < lines.Length ? lines[i] : "";

        return result;
    }

    private static IEnumerable<string> Candidates(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) yield break;

        yield return raw.Trim();

        int first = raw.IndexOf('[');
        int last = raw.LastIndexOf(']');

        if (first >= 0 && last > first) yield return raw.Substring(first, last - first + 1);
    }

    private static bool TryParseArray(string text, string[] into)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);

            if (doc.RootElement.ValueKind != JsonValueKind.Array) return false;

            int i = 0;

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (i >= into.Length) break;
                into[i++] = el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : el.ToString();
            }

            return i > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string JsonEscape(string s)
    {
        var sb = new StringBuilder(s.Length + 8);

        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }

        return sb.ToString();
    }
}
