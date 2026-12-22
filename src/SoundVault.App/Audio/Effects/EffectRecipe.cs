using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SoundVault.App.Audio.Effects;

/// <summary>链上一项的可序列化形式（写进 file_fx / 预设 JSON）。</summary>
public sealed class EffectRecipeItem
{
    public string Id { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public Dictionary<string, string> P { get; set; } = new();

    /// <summary>参数拼串，用于链签名（顺序稳定）。</summary>
    public string ParamString()
    {
        var keys = new List<string>(P.Keys);
        keys.Sort(StringComparer.Ordinal);

        var sb = new StringBuilder();
        foreach (var k in keys) sb.Append(k).Append('=').Append(P[k]).Append(',');
        return sb.ToString();
    }
}

/// <summary>一条链的完整配方（＝预设文件的内容）。</summary>
public sealed class EffectRecipe
{
    public string Name { get; set; } = "";
    public int Version { get; set; } = 1;

    /// <summary>"export" 或 "monitor"</summary>
    public string Target { get; set; } = "export";

    public List<EffectRecipeItem> Items { get; set; } = new();
}

/// <summary>小工具：把 double 转成稳定的短字符串（给签名与 JSON 用）。</summary>
internal static class Fmt
{
    public static string D(double v)
    {
        if (Math.Abs(v) < 1e-9) v = 0;
        return v.ToString("0.####", CultureInfo.InvariantCulture);
    }

    public static string B(bool v) => v ? "1" : "0";
}
