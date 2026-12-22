using System;
using System.Collections.Generic;

namespace SoundVault.App.Audio.Effects;

/// <summary>双声道整段音频（长度可被效果改变）。离线处理的通用货币。</summary>
public sealed class EffectBuffer
{
    public float[] L = Array.Empty<float>();
    public float[] R = Array.Empty<float>();
    public int SampleRate;

    public int Frames => L.Length;

    public EffectBuffer() { }

    public EffectBuffer(float[] l, float[] r, int sampleRate)
    {
        L = l; R = r; SampleRate = sampleRate;
    }

    /// <summary>按当前长度复制一份（保证 L/R 等长）。</summary>
    public EffectBuffer Clone()
    {
        var n = Frames;
        var l = new float[n];
        var r = new float[n];
        Array.Copy(L, l, n);
        Array.Copy(R, r, Math.Min(n, R.Length));
        return new EffectBuffer(l, r, SampleRate);
    }

    /// <summary>把长度对齐到 frames（多截少补零），用于"不该改长度"的块收尾。</summary>
    public EffectBuffer Resize(int frames)
    {
        if (Frames == frames) return this;

        var l = new float[frames];
        var r = new float[frames];
        Array.Copy(L, l, Math.Min(frames, L.Length));
        Array.Copy(R, r, Math.Min(frames, R.Length));
        return new EffectBuffer(l, r, SampleRate);
    }
}

/// <summary>参数种类（决定 UI 生成什么控件）。</summary>
public enum ParamKind { Float, Int, Bool, Choice }

/// <summary>一个效果参数的完整描述。UI 完全据此生成，效果类里不写 XAML。</summary>
public sealed class EffectParam
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public ParamKind Kind { get; init; } = ParamKind.Float;

    public double Min { get; init; }
    public double Max { get; init; } = 1;
    public double Default { get; init; }
    public double Step { get; init; }                 // 0 = 连续
    public string Unit { get; init; } = "";
    public string[]? Choices { get; init; }
    public bool LogScale { get; init; }
    public string? Tooltip { get; init; }

    /// <summary>把字符串（来自配方）解析成数值并 clamp 到合法区间。</summary>
    public double Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Default;

        if (Kind == ParamKind.Bool)
            return (text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase)) ? 1 : 0;

        if (Kind == ParamKind.Choice && Choices is { Length: > 0 })
        {
            // 配方里存的是"数字索引"（如 "3"），旧实现只按文字标签匹配 → 永远落回默认值。
            // 先按数字解析，再退回按标签匹配（兼容手写配方）。
            if (int.TryParse(text, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var idxNum))
                return Math.Clamp(idxNum, 0, Choices.Length - 1);

            int idx = Array.IndexOf(Choices, text);
            if (idx >= 0) return idx;
        }

        if (!double.TryParse(text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v))
            return Default;

        return Math.Clamp(v, Min, Max);
    }
}

/// <summary>一个可排序的效果块。整段进、整段出。</summary>
public interface IEffect
{
    string Id { get; }
    string DisplayName { get; }

    /// <summary>关闭 = 直通（参数保留，不参与处理）。</summary>
    bool Enabled { get; set; }

    /// <summary>有内部记忆（压缩包络 / 混响尾巴 / 延迟缓冲）。</summary>
    bool HasState { get; }

    /// <summary>块引入的延迟（采样）；块内部自己补齐或截断，保证长度语义不变。</summary>
    int LatencySamples { get; }

    /// <summary>整段处理，返回新缓冲（不得修改输入）。</summary>
    EffectBuffer Process(EffectBuffer input);

    /// <summary>清掉内部状态（顺序/开关/参数变化时调用）。</summary>
    void Reset();

    IReadOnlyList<EffectParam> Params { get; }

    /// <summary>当前参数的可序列化快照。</summary>
    EffectRecipeItem Save();

    /// <summary>从配方恢复（缺字段取默认，越界 clamp）。</summary>
    void Load(EffectRecipeItem item);
}
