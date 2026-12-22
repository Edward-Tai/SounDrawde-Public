using System;
using System.Collections.Generic;
using System.Linq;
using SoundVault.App.Models;

namespace SoundVault.App.Services;

/// <summary>
/// 字面搜不到时的「可能相关」：不依赖模型，纯本地。
/// 打分 = 名称字符二元组相似度（Dice） + 拼音包含 + 同义词命中。
/// 内部使用预计算查询上下文与 stackalloc 无配置 DiceBigram，
/// 在保持与原版计分公式 100% 数学等价的前提下，支持全量 43 万音档高速扫描不截断。
/// </summary>
public static class FuzzyMatch
{
    private readonly struct QueryContext
    {
        public readonly string LowerQuery;
        public readonly bool IsLatin;
        public readonly string[] ExpandedTerms;
        public readonly int[] QueryBigrams;

        public QueryContext(string lowerQuery, bool isLatin, string[] expandedTerms, int[] queryBigrams)
        {
            LowerQuery = lowerQuery;
            IsLatin = isLatin;
            ExpandedTerms = expandedTerms;
            QueryBigrams = queryBigrams;
        }
    }

    private static QueryContext Prepare(string query)
    {
        string q = query.Trim().ToLowerInvariant();
        bool isLatin = PinyinSearch.IsLatinQuery(q);

        var expandedSet = new List<string>(8);
        foreach (var v in QueryExpander.Expand(q))
        {
            if (v.Length < 2) continue;
            string low = v.ToLowerInvariant();
            if (!expandedSet.Contains(low, StringComparer.Ordinal))
                expandedSet.Add(low);
        }

        int maxBg = Math.Max(0, q.Length - 1);
        var qbg = maxBg > 0 ? new List<int>(maxBg) : null;
        if (qbg is not null)
        {
            for (int i = 0; i + 1 < q.Length; i++)
            {
                char c1 = q[i], c2 = q[i + 1];
                if (char.IsWhiteSpace(c1) || char.IsWhiteSpace(c2)) continue;
                qbg.Add((c1 << 16) | c2);
            }
        }

        return new QueryContext(
            q,
            isLatin,
            expandedSet.Count == 0 ? Array.Empty<string>() : expandedSet.ToArray(),
            qbg is { Count: > 0 } ? qbg.ToArray() : Array.Empty<int>());
    }

    /// <summary>把 query 和条目做相似度打分，0~1。</summary>
    public static double Score(string query, AssetItem a)
    {
        if (string.IsNullOrWhiteSpace(query)) return 0;
        var ctx = Prepare(query);
        return ScorePrepared(in ctx, a, minThreshold: 0.0);
    }

    private static double ScorePrepared(in QueryContext ctx, AssetItem a, double minThreshold)
    {
        string rawName = a.DisplayName;
        if (string.IsNullOrEmpty(rawName)) return 0;

        // 拼音首字母包含（bd → 拔刀）
        double py = 0;
        if (ctx.IsLatin)
        {
            if (a.PinyinInitials.Contains(ctx.LowerQuery, StringComparison.OrdinalIgnoreCase)) py = 0.55;
            else if (a.PinyinFull.Contains(ctx.LowerQuery, StringComparison.OrdinalIgnoreCase)) py = 0.45;
        }

        // 同义词：查询词的任一写法出现在名字里
        double syn = 0;
        var terms = ctx.ExpandedTerms;
        for (int i = 0; i < terms.Length; i++)
        {
            if (rawName.IndexOf(terms[i], StringComparison.OrdinalIgnoreCase) >= 0)
            {
                syn = 0.5;
                break;
            }
        }

        double bestOther = Math.Max(py, syn);
        double diceTarget = Math.Max(minThreshold, bestOther);
        double dice = ctx.QueryBigrams.Length > 0 ? DiceBigramNoAlloc(ctx.QueryBigrams, rawName, diceTarget) : 0;

        return Math.Clamp(Math.Max(dice, bestOther), 0, 1);
    }

    /// <summary>无配置字符二元组 Dice 系数（与原 List 多重集交集 100% 等价，含精确数学上界早退）。</summary>
    private static double DiceBigramNoAlloc(int[] qa, string rawName, double minThreshold)
    {
        int qLen = qa.Length;
        int nLen = rawName.Length;
        if (qLen == 0 || nLen < 2) return 0;

        // 先做最大可能 bigram 数的快速上界剪枝，绝不漏掉任何 >= minThreshold 的真命中
        int maxPossibleB = nLen - 1;
        if (minThreshold > 0 && (2.0 * Math.Min(qLen, maxPossibleB)) / (qLen + maxPossibleB) < minThreshold)
        {
            // 若 bLen < maxPossibleB，需确认实际 bLen 是否可能使上界变高：
            // 仅当 maxPossibleB > qLen 时，缩小 bLen 会提高 2*qLen/(qLen+bLen)，因此只在 maxPossibleB <= qLen 时剪枝
            if (maxPossibleB <= qLen) return 0;
        }

        Span<int> stackBuf = maxPossibleB <= 128 ? stackalloc int[maxPossibleB] : new int[maxPossibleB];
        int bLen = 0;
        for (int i = 0; i + 1 < nLen; i++)
        {
            char c1 = rawName[i], c2 = rawName[i + 1];
            if (char.IsWhiteSpace(c1) || char.IsWhiteSpace(c2)) continue;
            stackBuf[bLen++] = (char.ToLowerInvariant(c1) << 16) | char.ToLowerInvariant(c2);
        }
        if (bLen == 0) return 0;

        if (minThreshold > 0 && (2.0 * Math.Min(qLen, bLen)) / (qLen + bLen) < minThreshold)
            return 0;

        Span<bool> used = bLen <= 128 ? stackalloc bool[bLen] : new bool[bLen];
        int hit = 0;
        for (int i = 0; i < qLen; i++)
        {
            int g = qa[i];
            for (int j = 0; j < bLen; j++)
            {
                if (used[j] || stackBuf[j] != g) continue;
                used[j] = true;
                hit++;
                break;
            }
        }
        return 2.0 * hit / (qLen + bLen);
    }

    /// <summary>从候选里挑出最相似的若干条（排除已经命中的，全量扫描不截断）。</summary>
    public static List<AssetItem> Pick(string query, IEnumerable<AssetItem> pool,
                                       HashSet<string> exclude, int limit = 20, double min = 0.34)
    {
        if (string.IsNullOrWhiteSpace(query) || limit <= 0) return new List<AssetItem>();
        var ctx = Prepare(query);

        var scored = new List<(AssetItem Item, double Score)>();
        foreach (var a in pool)
        {
            if (exclude.Contains(a.FilePath)) continue;
            double s = ScorePrepared(in ctx, a, min);
            if (s < min) continue;
            scored.Add((a, s));
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Item.DisplayName.Length)
            .Take(limit)
            .Select(x => x.Item)
            .ToList();
    }
}
