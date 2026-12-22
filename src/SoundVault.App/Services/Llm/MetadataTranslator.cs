using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoundVault.App.Services;

/// <summary>
/// 需求 4.10 第二层：**LLM 翻译**（第一层是离线词表 <see cref="MetaTranslate"/>）。
///
/// 做法刻意做得很窄，只翻译"名字 / 描述"这类短文本：
///  1. 把 N 条待译文本编号后一起发过去，要求**只回 JSON 数组**（和输入同序、同长度）
///  2. 解析容错：允许 ```json 代码块、允许前后有多余文字、允许缺项（缺的留空）
///  3. 任一条失败 → 那一条回落到离线词表，不整批失败
///
/// 提示词和解析都是纯函数，可单测（不联网）。
/// </summary>
public static class MetadataTranslator
{
    /// <summary>调一次模型翻译一批（不联网测试请只调 BuildPrompt / ParseTranslations）。</summary>
    public static async Task<string[]> TranslateAsync(LlmSettings settings, IReadOnlyList<string> terms,
                                                     CancellationToken ct = default)
    {
        if (terms.Count == 0) return Array.Empty<string>();

        var client = LlmClientFactory.Create(settings);
        var raw = await client.ChatAsync(settings, LlmPrompt.SystemPrompt, LlmPrompt.BuildPrompt(terms), ct);

        return LlmPrompt.ParseTranslations(raw, terms.Count);
    }

    /// <summary>带兜底：LLM 不可用或某条为空时，用离线词表补上。</summary>
    public static async Task<string[]> TranslateWithFallbackAsync(LlmSettings? settings, IReadOnlyList<string> terms,
                                                                CancellationToken ct = default)
    {
        var result = new string[terms.Count];

        if (settings is { Ready: true })
        {
            try
            {
                result = await TranslateAsync(settings, terms, ct);
            }
            catch (Exception ex)
            {
                Services.Log.Warn("翻译", "LLM 翻译失败，整批回落词表：" + ex.Message);
            }
        }

        for (int i = 0; i < terms.Count; i++)
            if (string.IsNullOrWhiteSpace(result[i]))
                result[i] = MetaTranslate.Translate(terms[i]).Result;

        return result;
    }
}
