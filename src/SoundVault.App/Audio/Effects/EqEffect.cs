using System;
using System.Collections.Generic;
using System.Globalization;
using SoundVault.App.Services;

namespace SoundVault.App.Audio.Effects;

/// <summary>
/// 六段式均衡（低切 → 低架 → 峰值1 → 峰值2 → 高架 → 高切 → 输出增益）。
///
/// 参数：
///   hp        低切截止（Hz，0 = 关）
///   hpSlope   低切斜率：0=12dB/oct（1 级）、1=24dB/oct（2 级）、2=48dB/oct（4 级）
///   lowGain   低架增益 / lowFreq 低架拐点
///   p1*       峰值 1 频率 / 增益 / Q
///   p2*       峰值 2 频率 / 增益 / Q
///   highGain  高架增益 / highFreq 高架拐点
///   lp        高切截止（Hz，0 = 关）
///   out       末端输出增益
///
/// DSP：
///   低切/高切直接复用 <see cref="AudioProcess.Biquad"/>（RBJ 二阶，Q=0.7071，12dB/oct 一级），
///   24dB = 级联 2 次、48dB = 级联 4 次（同样的双二阶重复套，滚降按 12dB/oct 逐级叠加）。
///   峰值与搁架在 <see cref="Peak"/> / <see cref="Shelf"/> 里按 RBJ cookbook 现算系数，
///   双二阶核心 <see cref="ApplyBiquad"/> 与 AudioProcess 的写法保持一致（DF1、逐声道状态、double 累加）。
///   所有级数都逐样本等长，所以整块不改长度。
/// </summary>
public sealed class EqEffect : IEffect
{
    public string Id => "eq";
    public string DisplayName => "均衡";
    public bool Enabled { get; set; } = true;
    public bool HasState => false;
    public int LatencySamples => 0;

    // ── 参数（字段即状态，Load 时 clamp）────────────────────
    public double HpHz = 0;            // 低切 0–800
    public int HpSlope = 1;            // 0=12 / 1=24 / 2=48 dB/oct
    public double LowGainDb = 0;       // 低架 -18–18
    public double LowFreq = 120;       // 低架 40–500
    public double P1Freq = 800, P1GainDb = 0, P1Q = 0.9;
    public double P2Freq = 3000, P2GainDb = 0, P2Q = 0.9;
    public double HighGainDb = 0;      // 高架 -18–18
    public double HighFreq = 8000;     // 高架 2000–16000
    public double LpHz = 0;            // 高切 0–20000
    public double OutGainDb = 0;       // 输出 -12–12

    public IReadOnlyList<EffectParam> Params { get; } = new[]
    {
        new EffectParam { Key = "hp", Label = "低切", Min = 0, Max = 800, Default = 0, Step = 1, Unit = "Hz", LogScale = true,
            Tooltip = "切掉这个频率以下的低频（0 = 关）" },
        new EffectParam { Key = "hpSlope", Label = "低切斜率", Kind = ParamKind.Choice, Default = 1,
            Choices = new[] { "12", "24", "48" }, Unit = "dB/oct",
            Tooltip = "12 = 1 级、24 = 级联 2 级、48 = 级联 4 级二阶" },
        new EffectParam { Key = "lowGain", Label = "低架增益", Min = -18, Max = 18, Default = 0, Step = 0.1, Unit = "dB" },
        new EffectParam { Key = "lowFreq", Label = "低架频率", Min = 40, Max = 500, Default = 120, Step = 1, Unit = "Hz", LogScale = true },
        new EffectParam { Key = "p1Freq", Label = "峰值1 频率", Min = 100, Max = 8000, Default = 800, Step = 1, Unit = "Hz", LogScale = true },
        new EffectParam { Key = "p1Gain", Label = "峰值1 增益", Min = -18, Max = 18, Default = 0, Step = 0.1, Unit = "dB" },
        new EffectParam { Key = "p1Q", Label = "峰值1 Q", Min = 0.3, Max = 8, Default = 0.9, Step = 0.01 },
        new EffectParam { Key = "p2Freq", Label = "峰值2 频率", Min = 800, Max = 16000, Default = 3000, Step = 1, Unit = "Hz", LogScale = true },
        new EffectParam { Key = "p2Gain", Label = "峰值2 增益", Min = -18, Max = 18, Default = 0, Step = 0.1, Unit = "dB" },
        new EffectParam { Key = "p2Q", Label = "峰值2 Q", Min = 0.3, Max = 8, Default = 0.9, Step = 0.01 },
        new EffectParam { Key = "highGain", Label = "高架增益", Min = -18, Max = 18, Default = 0, Step = 0.1, Unit = "dB" },
        new EffectParam { Key = "highFreq", Label = "高架频率", Min = 2000, Max = 16000, Default = 8000, Step = 1, Unit = "Hz", LogScale = true },
        new EffectParam { Key = "lp", Label = "高切", Min = 0, Max = 20000, Default = 0, Step = 1, Unit = "Hz", LogScale = true,
            Tooltip = "切掉这个频率以上的高频（0 = 关）" },
        new EffectParam { Key = "out", Label = "输出", Min = -12, Max = 12, Default = 0, Step = 0.1, Unit = "dB" }
    };

    public EffectBuffer Process(EffectBuffer input)
    {
        const int ch = 2;
        int rate = input.SampleRate;

        bool neutral = HpHz <= 0 && LpHz <= 0 &&
                       Math.Abs(LowGainDb) < 0.001 && Math.Abs(P1GainDb) < 0.001 &&
                       Math.Abs(P2GainDb) < 0.001 && Math.Abs(HighGainDb) < 0.001 &&
                       Math.Abs(OutGainDb) < 0.001;
        if (neutral) return input.Clone();

        var s = Interleave.Combine(input);

        // ① 低切：12dB/oct 一级，24 = 2 级，48 = 4 级（同一 biquad 重复套）
        if (HpHz > 0)
        {
            int stages = HpSlope switch { 0 => 1, 2 => 4, _ => 2 };
            for (int i = 0; i < stages; i++)
                s = AudioProcess.Biquad(s, ch, rate, HpHz, highPass: true);
        }

        // ② 低架 → 峰值1 → 峰值2 → 高架
        if (Math.Abs(LowGainDb) > 0.001) s = Shelf(s, ch, rate, LowFreq, LowGainDb, highShelf: false);
        if (Math.Abs(P1GainDb) > 0.001) s = Peak(s, ch, rate, P1Freq, P1GainDb, P1Q);
        if (Math.Abs(P2GainDb) > 0.001) s = Peak(s, ch, rate, P2Freq, P2GainDb, P2Q);
        if (Math.Abs(HighGainDb) > 0.001) s = Shelf(s, ch, rate, HighFreq, HighGainDb, highShelf: true);

        // ③ 高切（同样一级 12dB/oct）
        if (LpHz > 0) s = AudioProcess.Biquad(s, ch, rate, LpHz, highPass: false);

        // ④ 输出增益
        if (Math.Abs(OutGainDb) > 0.001)
        {
            double g = Math.Pow(10, OutGainDb / 20.0);
            for (int i = 0; i < s.Length; i++) s[i] = (float)(s[i] * g);
        }

        var (l, r) = Interleave.Split(s, rate);
        return new EffectBuffer(l, r, rate).Resize(input.Frames);
    }

    public void Reset() { }   // 无内部状态：每次整段重算

    public EffectRecipeItem Save() => new()
    {
        Id = Id, Enabled = Enabled,
        P = new Dictionary<string, string>
        {
            ["hp"] = Fmt.D(HpHz),
            ["hpSlope"] = HpSlope.ToString(CultureInfo.InvariantCulture),
            ["lowGain"] = Fmt.D(LowGainDb),
            ["lowFreq"] = Fmt.D(LowFreq),
            ["p1Freq"] = Fmt.D(P1Freq),
            ["p1Gain"] = Fmt.D(P1GainDb),
            ["p1Q"] = Fmt.D(P1Q),
            ["p2Freq"] = Fmt.D(P2Freq),
            ["p2Gain"] = Fmt.D(P2GainDb),
            ["p2Q"] = Fmt.D(P2Q),
            ["highGain"] = Fmt.D(HighGainDb),
            ["highFreq"] = Fmt.D(HighFreq),
            ["lp"] = Fmt.D(LpHz),
            ["out"] = Fmt.D(OutGainDb)
        }
    };

    public void Load(EffectRecipeItem item)
    {
        Enabled = item.Enabled;

        HpHz = Num(item.P, "hp", 0, 0, 800);
        HpSlope = (int)Num(item.P, "hpSlope", 1, 0, 2);
        LowGainDb = Num(item.P, "lowGain", 0, -18, 18);
        LowFreq = Num(item.P, "lowFreq", 120, 40, 500);
        P1Freq = Num(item.P, "p1Freq", 800, 100, 8000);
        P1GainDb = Num(item.P, "p1Gain", 0, -18, 18);
        P1Q = Num(item.P, "p1Q", 0.9, 0.3, 8);
        P2Freq = Num(item.P, "p2Freq", 3000, 800, 16000);
        P2GainDb = Num(item.P, "p2Gain", 0, -18, 18);
        P2Q = Num(item.P, "p2Q", 0.9, 0.3, 8);
        HighGainDb = Num(item.P, "highGain", 0, -18, 18);
        HighFreq = Num(item.P, "highFreq", 8000, 2000, 16000);
        LpHz = Num(item.P, "lp", 0, 0, 20000);
        OutGainDb = Num(item.P, "out", 0, -12, 12);
    }

    // ── 内部：参数解析（缺字段取默认，越界 clamp）──────────
    private static double Num(Dictionary<string, string> p, string key, double def, double min, double max)
    {
        if (p.TryGetValue(key, out var v) &&
            double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return Math.Clamp(d, min, max);
        return def;
    }

    // ── 内部：RBJ 峰值（peaking EQ）─────────────────────────
    /// <summary>峰值/凹陷：freq 处按 gainDb 抬升或压低，Q 决定带宽。</summary>
    private static float[] Peak(float[] src, int ch, int rate, double freq, double gainDb, double q)
    {
        double A = Math.Pow(10, gainDb / 40.0);
        double w0 = 2 * Math.PI * Math.Clamp(freq, 10, rate * 0.49) / rate;
        double cw = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2 * Math.Clamp(q, 0.05, 20));

        double b0 = 1 + alpha * A;
        double b1 = -2 * cw;
        double b2 = 1 - alpha * A;
        double a0 = 1 + alpha / A;
        double a1 = -2 * cw;
        double a2 = 1 - alpha / A;

        return ApplyBiquad(src, ch, b0, b1, b2, a0, a1, a2);
    }

    // ── 内部：RBJ 搁架（low/high shelf，S = 1）──────────────
    /// <summary>搁架：lowShelf 抬/压 freq 以下全部，highShelf 抬/压 freq 以上。</summary>
    private static float[] Shelf(float[] src, int ch, int rate, double freq, double gainDb, bool highShelf)
    {
        double A = Math.Pow(10, gainDb / 40.0);
        double w0 = 2 * Math.PI * Math.Clamp(freq, 10, rate * 0.49) / rate;
        double cw = Math.Cos(w0);
        double sw = Math.Sin(w0);

        // S = 1 时的 alpha（RBJ cookbook）
        double alpha = sw / 2 * Math.Sqrt((A + 1 / A) * (1 / 1.0 - 1) + 2);
        double beta = 2 * Math.Sqrt(A) * alpha;

        double b0, b1, b2, a0, a1, a2;

        if (!highShelf)
        {
            b0 = A * ((A + 1) - (A - 1) * cw + beta);
            b1 = 2 * A * ((A - 1) - (A + 1) * cw);
            b2 = A * ((A + 1) - (A - 1) * cw - beta);
            a0 = (A + 1) + (A - 1) * cw + beta;
            a1 = -2 * ((A - 1) + (A + 1) * cw);
            a2 = (A + 1) + (A - 1) * cw - beta;
        }
        else
        {
            b0 = A * ((A + 1) + (A - 1) * cw + beta);
            b1 = -2 * A * ((A - 1) + (A + 1) * cw);
            b2 = A * ((A + 1) + (A - 1) * cw - beta);
            a0 = (A + 1) - (A - 1) * cw + beta;
            a1 = 2 * ((A - 1) - (A + 1) * cw);
            a2 = (A + 1) - (A - 1) * cw - beta;
        }

        return ApplyBiquad(src, ch, b0, b1, b2, a0, a1, a2);
    }

    // ── 内部：双二阶核心（DF1，逐声道独立状态）─────────────
    /// <summary>与 AudioProcess.Biquad 同一套写法：先按 a0 归一，再逐声道 DF1 递推。</summary>
    private static float[] ApplyBiquad(float[] src, int ch,
        double b0, double b1, double b2, double a0, double a1, double a2)
    {
        var dst = new float[src.Length];
        int frames = src.Length / Math.Max(1, ch);

        b0 /= a0; b1 /= a0; b2 /= a0; a1 /= a0; a2 /= a0;

        for (int c = 0; c < ch; c++)
        {
            double x1 = 0, x2 = 0, y1 = 0, y2 = 0;

            for (int i = 0; i < frames; i++)
            {
                double x = src[i * ch + c];
                double y = b0 * x + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
                x2 = x1; x1 = x;
                y2 = y1; y1 = y;
                dst[i * ch + c] = (float)y;
            }
        }

        return dst;
    }
}
