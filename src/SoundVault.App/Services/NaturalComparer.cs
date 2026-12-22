using System;
using System.Collections.Generic;

namespace SoundVault.App.Services;

/// <summary>
/// 自然排序（人类顺序）：把连续数字当成数字比，而不是逐字符比。
/// 例：1_ / 2_ / 9_ / 10_ / 11_ / 100_  「10」排在「9」后面，而不是排在「1」后面。
/// </summary>
public sealed class NaturalComparer : IComparer<string?>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? a, string? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a is null) return -1;
        if (b is null) return 1;

        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            char ca = a[i], cb = b[j];

            if (IsDigit(ca) && IsDigit(cb))
            {
                // 取两边的完整数字段
                int si = i, sj = j;
                while (i < a.Length && IsDigit(a[i])) i++;
                while (j < b.Length && IsDigit(b[j])) j++;

                var na = a.AsSpan(si, i - si);
                var nb = b.AsSpan(sj, j - sj);

                // 去掉前导 0 再比长度（长度不同说明数量级不同）
                var ta = TrimZeros(na);
                var tb = TrimZeros(nb);
                if (ta.Length != tb.Length) return ta.Length < tb.Length ? -1 : 1;

                int cmpNum = ta.SequenceCompareTo(tb);
                if (cmpNum != 0) return cmpNum < 0 ? -1 : 1;

                // 数值相等时：位数少的排前面（007 < 7 这种按原样稳定一下）
                if (na.Length != nb.Length) return na.Length < nb.Length ? -1 : 1;
                continue;
            }

            char la = char.ToLowerInvariant(ca), lb = char.ToLowerInvariant(cb);
            if (la != lb) return la < lb ? -1 : 1;
            i++; j++;
        }

        if (i < a.Length) return 1;
        if (j < b.Length) return -1;
        return 0;
    }

    private static bool IsDigit(char c) => c >= '0' && c <= '9';

    private static ReadOnlySpan<char> TrimZeros(ReadOnlySpan<char> s)
    {
        int k = 0;
        while (k < s.Length - 1 && s[k] == '0') k++;
        return s[k..];
    }

    /// <summary>给 LINQ 用的比较器。</summary>
    public static readonly IComparer<string?> Values = Instance;

    /// <summary>
    /// 认「名字开头的序号」，只认同真正表示顺序的写法（v1.0.4）：
    /// <list type="bullet">
    /// <item>`一-刀剑动作`、`二、单人动作`、`十二 环境音` → 中文数字 + 分隔符，算序号；</item>
    /// <item>`一个男人拔刀`、`一群人哄然大笑` → "一"是量词不是序号，不算；</item>
    /// <item>阿拉伯数字只在这里处理「名字里带着的」，带分隔符的（`198_xxx`）由调用方用文件编号处理。</item>
    /// </list>
    /// 返回 null 表示"这不是序号，按普通文字排"。
    /// </summary>
    public static int? ChineseNumberPrefix(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;

        int i = 0;
        while (i < text.Length && NumeralValue(text[i]) >= 0) i++;
        if (i == 0) return null;                        // 不是中文数字开头

        // 后面必须跟分隔符，才把它当序号（"一-" 是序号，"一个" 不是）
        if (i >= text.Length || !IsSeqSeparator(text[i])) return null;

        int value = ParseNumerals(text.AsSpan(0, i));
        return value > 0 ? value : null;
    }

    private static bool IsSeqSeparator(char c) =>
        c is '-' or '_' or '、' or '，' or ',' or '.' or '．' or '·' or ':' or '：' or ' ' or '\t';

    private static int NumeralValue(char c) => c switch
    {
        '零' => 0,
        '一' => 1, '二' => 2, '三' => 3, '四' => 4, '五' => 5,
        '六' => 6, '七' => 7, '八' => 8, '九' => 9,
        '十' => 10, '百' => 100,
        _ => -1
    };

    /// <summary>把「一 / 十二 / 二十三 / 一百零五」这类简单中文数字转成整数。</summary>
    private static int ParseNumerals(ReadOnlySpan<char> s)
    {
        int total = 0;      // 已结算的百位段
        int pending = 0;    // 还没乘单位的数字
        bool any = false;

        foreach (var ch in s)
        {
            int v = NumeralValue(ch);
            if (v < 0) return 0;              // 有怪字符就当不是序号
            any = true;

            if (v < 10)
            {
                pending = v;                   // 零/一..九：先记着，等看后面是不是十/百
            }
            else if (v == 10)                  // 十
            {
                total += (pending == 0 ? 1 : pending) * 10;
                pending = 0;
            }
            else                               // 百
            {
                total += (pending == 0 ? 1 : pending) * 100;
                pending = 0;
            }
        }

        return any ? total + pending : 0;
    }
}
