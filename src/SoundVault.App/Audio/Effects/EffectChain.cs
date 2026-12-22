using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using SoundVault.App.Services;

namespace SoundVault.App.Audio.Effects;

/// <summary>
/// 有序效果链。顺序即处理顺序（①→②→③）。
/// 只在 UI 线程改；渲染线程必须拿到 <see cref="Clone"/> 的快照。
/// </summary>
public sealed class EffectChain
{
    public List<IEffect> Items { get; } = new();

    public string Name { get; set; } = "";

    public bool IsEmpty => Items.Count == 0 || Items.All(e => !e.Enabled);

    /// <summary>整段处理：依次跑所有启用的块。</summary>
    public EffectBuffer Process(EffectBuffer input)
    {
        var buf = input;

        foreach (var e in Items)
        {
            if (!e.Enabled) continue;
            buf = e.Process(buf);
        }

        return buf;
    }

    /// <summary>顺序 / 开关 / 参数变化时清状态（压缩包络、混响尾巴等）。</summary>
    public void ResetAll()
    {
        foreach (var e in Items) e.Reset();
    }

    /// <summary>深拷贝快照：渲染线程只读这份，避免"边改边渲"。</summary>
    public EffectChain Clone()
    {
        var c = new EffectChain { Name = Name };
        foreach (var e in Items)
        {
            var copy = EffectFactory.Create(e.Id);
            if (copy is null) continue;
            copy.Load(e.Save());
            copy.Enabled = e.Enabled;
            c.Items.Add(copy);
        }
        return c;
    }

    /// <summary>链签名：排序 + Id + 开关 + 参数 + 采样率。用于试听缓存与 A/B 比较。</summary>
    public string Signature(int sampleRate)
    {
        var sb = new StringBuilder();
        sb.Append("sr").Append(sampleRate).Append('|');

        foreach (var e in Items)
        {
            sb.Append(e.Id).Append(':').Append(e.Enabled ? '1' : '0')
              .Append(':').Append(e.Save().ParamString()).Append(';');
        }

        return Fnv1a64(sb.ToString());
    }

    /// <summary>人话描述（导出日志 / 提示行用）。</summary>
    public string Describe()
    {
        var names = Items.Where(e => e.Enabled).Select(e => e.DisplayName).ToList();
        return names.Count == 0 ? "无处理" : string.Join(" → ", names);
    }

    public EffectRecipe ToRecipe(string name, string target)
    {
        return new EffectRecipe
        {
            Name = name,
            Target = target,
            Items = Items.Select(e => e.Save()).ToList()
        };
    }

    public static EffectChain FromRecipe(EffectRecipe recipe)
    {
        var chain = new EffectChain { Name = recipe.Name };

        foreach (var item in recipe.Items)
        {
            var e = EffectFactory.Create(item.Id);
            if (e is null) continue;      // 不认识的块：跳过（向前兼容）
            e.Load(item);
            chain.Items.Add(e);
        }

        return chain;
    }

    private static string Fnv1a64(string s)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        ulong h = offset;
        foreach (var ch in s)
        {
            h ^= ch;
            h *= prime;
        }

        return h.ToString("x16", CultureInfo.InvariantCulture);
    }
}
