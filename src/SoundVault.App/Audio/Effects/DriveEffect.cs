using System;
using System.Collections.Generic;
using System.Globalization;

namespace SoundVault.App.Audio.Effects;

/// <summary>
/// 失真/饱和（软削、硬削、管味、比特劣化），带干湿混合。
///
/// 参数：
///   mode   0 软削（tanh）/ 1 硬削（clamp）/ 2 管味（对称偏移的 tanh）/ 3 比特（量化）
///   drive  驱动量（dB）：先乘上这个增益再进非线性，决定"压进去多少"
///   bits   比特模式的量化位数（q = 2^(bits-1)）
///   out    输出补偿（dB，≤ 0 用来把电平拉回来）
///   mix    干湿比（%）
///
/// DSP（逐样本，立体声各自独立，不联动）：
///   软削  y = tanh(x·g)
///   硬削  y = clamp(x·g, -1, 1)
///   管味  y = tanh(x·g + 0.1) - tanh(0.1)   ← 加固定偏置造出偶次谐波，再减回去去掉直流
///   比特  y = round(x·g·q) / q             ← 先按驱动放大，再落到 q 级台阶
///   最后乘 out 增益，与干信号按 mix 线性混合：out = dry·(1-m) + wet·m。
///   tanh 自带软限幅，所以不需要额外削顶。
/// </summary>
public sealed class DriveEffect : IEffect
{
    public string Id => "drive";
    public string DisplayName => "失真";
    public bool Enabled { get; set; } = true;
    public bool HasState => false;
    public int LatencySamples => 0;

    // ── 参数（字段即状态）──────────────────────────────────
    public int Mode = 0;        // 0 软削 / 1 硬削 / 2 管味 / 3 比特
    public double DriveDb = 6;  // 0–40
    public int Bits = 8;        // 4–16
    public double OutDb = 0;    // -24–0
    public double MixPct = 100; // 0–100

    public IReadOnlyList<EffectParam> Params { get; } = new[]
    {
        new EffectParam { Key = "mode", Label = "类型", Kind = ParamKind.Choice, Default = 0,
            Choices = new[] { "软削", "硬削", "管味", "比特" } },
        new EffectParam { Key = "drive", Label = "驱动", Min = 0, Max = 40, Default = 6, Step = 0.1, Unit = "dB",
            Tooltip = "进非线性的电平，越大越脏" },
        new EffectParam { Key = "bits", Label = "比特", Min = 4, Max = 16, Default = 8, Step = 1, Unit = "bit",
            Tooltip = "仅比特模式用" },
        new EffectParam { Key = "out", Label = "输出", Min = -24, Max = 0, Default = 0, Step = 0.1, Unit = "dB" },
        new EffectParam { Key = "mix", Label = "干湿", Min = 0, Max = 100, Default = 100, Step = 1, Unit = "%" }
    };

    public EffectBuffer Process(EffectBuffer input)
    {
        int n = input.Frames;
        var l = new float[n];
        var r = new float[n];
        if (n == 0) return new EffectBuffer(l, r, input.SampleRate);

        double gain = Math.Pow(10, DriveDb / 20.0);
        double outGain = Math.Pow(10, OutDb / 20.0);
        double q = Math.Pow(2, Math.Clamp(Bits, 4, 16) - 1);
        double dry = 1.0 - Math.Clamp(MixPct, 0, 100) / 100.0;
        double wet = 1.0 - dry;
        double tubeOffset = Math.Tanh(0.1);
        int mode = Mode;

        // 逐样本整形（含 out 与干湿）
        float Shape(double x)
        {
            double d = x * gain;
            double y = mode switch
            {
                1 => Math.Clamp(d, -1.0, 1.0),          // 硬削
                2 => Math.Tanh(d + 0.1) - tubeOffset,   // 管味
                3 => Math.Round(d * q) / q,             // 比特
                _ => Math.Tanh(d)                       // 软削
            };
            y *= outGain;
            return (float)(x * dry + y * wet);
        }

        for (int i = 0; i < n; i++)
        {
            l[i] = Shape(input.L[i]);
            r[i] = Shape(input.R[i]);
        }

        return new EffectBuffer(l, r, input.SampleRate).Resize(input.Frames);
    }

    public void Reset() { }   // 无内部状态

    public EffectRecipeItem Save() => new()
    {
        Id = Id, Enabled = Enabled,
        P = new Dictionary<string, string>
        {
            ["mode"] = Mode.ToString(CultureInfo.InvariantCulture),
            ["drive"] = Fmt.D(DriveDb),
            ["bits"] = Bits.ToString(CultureInfo.InvariantCulture),
            ["out"] = Fmt.D(OutDb),
            ["mix"] = Fmt.D(MixPct)
        }
    };

    public void Load(EffectRecipeItem item)
    {
        Enabled = item.Enabled;

        Mode = (int)Num(item.P, "mode", 0, 0, 3);
        DriveDb = Num(item.P, "drive", 6, 0, 40);
        Bits = (int)Num(item.P, "bits", 8, 4, 16);
        OutDb = Num(item.P, "out", 0, -24, 0);
        MixPct = Num(item.P, "mix", 100, 0, 100);
    }

    private static double Num(Dictionary<string, string> p, string key, double def, double min, double max)
    {
        if (p.TryGetValue(key, out var v) &&
            double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return Math.Clamp(d, min, max);
        return def;
    }
}
