using System;
using System.Collections.Generic;
using System.Globalization;

namespace SoundVault.App.Audio.Effects;

/// <summary>
/// 立体声联动压缩器（软拐点、dB 域增益、一阶 attack/release 平滑）。
///
/// 参数：
///   thresh   阈值（dBFS）
///   ratio    压缩比（1 = 不压）
///   attack   启动时间（ms）：增益衰减"变多"的速度
///   release  释放时间（ms）：增益衰减"变少"的速度
///   knee     拐点宽度（dB，0 = 硬拐点）
///   makeup   补偿增益（dB）
///   detect   检测方式：0 = 峰值（峰值包络 hold + release 回落）、1 = RMS（均方一阶平滑）
///
/// DSP：
///   1. 检测：取 L/R 较大的那一路（立体声联动，不会把声像拉偏）。
///      峰值用"瞬间抬起、按 release 时间常数回落"的包络，避免只在正弦峰值瞬间压一下；
///      RMS 用 x² 的一阶平滑再开方，读数更接近听感响度。
///   2. 静态曲线在 dB 域算增益衰减：
///        |x-T| ≥ W/2  → GR = (x-T)·(1-1/R)
///        |x-T| < W/2  → GR = (1-1/R)·(x-T+W/2)² / (2W)   （软拐点，两端与硬拐点连续）
///      得到的是 ≤ 0 的 dB 值，直接加到电平上。
///   3. 平滑：GR 更负时用 attack 系数逼近，更正时用 release 系数逼近（都是 exp(-1/(τ·fs)) 的一阶）。
///   4. 应用：g = 10^(GR/20) · 10^(makeup/20)，逐样本乘（L/R 同一个 g）。
///
/// HasState = true：_grDb 是包络的延续值，Reset() 把它清回 0（无压缩）。
/// </summary>
public sealed class CompEffect : IEffect
{
    public string Id => "comp";
    public string DisplayName => "压缩";
    public bool Enabled { get; set; } = true;
    public bool HasState => true;
    public int LatencySamples => 0;

    // ── 参数（字段即状态）──────────────────────────────────
    public double ThreshDb = -18;   // -60–0
    public double Ratio = 3;        // 1–20
    public double AttackMs = 10;    // 0.1–200
    public double ReleaseMs = 120;  // 5–2000
    public double KneeDb = 6;       // 0–24
    public double MakeupDb = 0;     // 0–24
    public int Detect = 1;          // 0 峰值 / 1 RMS

    /// <summary>平滑后的增益衰减（dB，≤ 0）。跨块延续的内部状态。</summary>
    private double _grDb;

    public IReadOnlyList<EffectParam> Params { get; } = new[]
    {
        new EffectParam { Key = "thresh", Label = "阈值", Min = -60, Max = 0, Default = -18, Step = 0.1, Unit = "dB" },
        new EffectParam { Key = "ratio", Label = "比率", Min = 1, Max = 20, Default = 3, Step = 0.1, Unit = ":1" },
        new EffectParam { Key = "attack", Label = "启动", Min = 0.1, Max = 200, Default = 10, Step = 0.1, Unit = "ms", LogScale = true },
        new EffectParam { Key = "release", Label = "释放", Min = 5, Max = 2000, Default = 120, Step = 1, Unit = "ms", LogScale = true },
        new EffectParam { Key = "knee", Label = "拐点", Min = 0, Max = 24, Default = 6, Step = 0.1, Unit = "dB" },
        new EffectParam { Key = "makeup", Label = "补偿", Min = 0, Max = 24, Default = 0, Step = 0.1, Unit = "dB" },
        new EffectParam { Key = "detect", Label = "检测", Kind = ParamKind.Choice, Default = 1,
            Choices = new[] { "峰值", "RMS" } }
    };

    public EffectBuffer Process(EffectBuffer input)
    {
        int n = input.Frames;
        int rate = Math.Max(8000, input.SampleRate);
        var l = new float[n];
        var r = new float[n];
        if (n == 0) return new EffectBuffer(l, r, input.SampleRate);

        double thresh = ThreshDb;
        double ratio = Math.Max(1, Ratio);
        double knee = Math.Max(0, KneeDb);
        double attCoef = Coef(AttackMs, rate);
        double relCoef = Coef(ReleaseMs, rate);
        double rmsCoef = Coef(10, rate);          // RMS 检测窗（10ms）
        double makeup = Math.Pow(10, MakeupDb / 20.0);
        double slope = 1.0 - 1.0 / ratio;         // 超过阈值每 dB 压掉多少

        double peakEnv = 0;   // 峰值包络（线性）
        double msEnv = 0;     // 均方（RMS 检测）
        double grDb = _grDb;  // 平滑后的增益衰减（dB）

        for (int i = 0; i < n; i++)
        {
            double al = Math.Abs(input.L[i]);
            double ar = Math.Abs(input.R[i]);
            double peak = Math.Max(al, ar);

            double level;
            if (Detect == 1)
            {
                msEnv += ((al * al + ar * ar) * 0.5 - msEnv) * (1 - rmsCoef);
                level = Math.Sqrt(Math.Max(msEnv, 0));
            }
            else
            {
                peakEnv = peak > peakEnv ? peak : peakEnv * relCoef;
                level = peakEnv;
            }

            double lvlDb = level > 1e-9 ? 20 * Math.Log10(level) : -120;
            double over = lvlDb - thresh;

            // 静态曲线：目标增益衰减（≤ 0）
            //   硬拐点（knee = 0）：over ≤ 0 不压，over > 0 按斜率压
            //   软拐点：|over| < knee/2 的区间用二次曲线过渡，两端与硬拐点连续
            double target;
            if (knee <= 1e-6)
            {
                target = over > 0 ? -over * slope : 0;
            }
            else if (2 * over <= -knee)
            {
                target = 0;
            }
            else if (2 * over >= knee)
            {
                target = -over * slope;
            }
            else
            {
                double t = over + knee / 2;
                target = -slope * t * t / (2 * knee);
            }

            // 一阶平滑：更负 = 启动（attack），更正 = 释放（release）
            double coef = target < grDb ? attCoef : relCoef;
            grDb = target + (grDb - target) * coef;

            double g = Math.Pow(10, grDb / 20.0) * makeup;
            l[i] = (float)(input.L[i] * g);
            r[i] = (float)(input.R[i] * g);
        }

        _grDb = grDb;
        return new EffectBuffer(l, r, input.SampleRate).Resize(input.Frames);
    }

    public void Reset()
    {
        _grDb = 0;
    }

    public EffectRecipeItem Save() => new()
    {
        Id = Id, Enabled = Enabled,
        P = new Dictionary<string, string>
        {
            ["thresh"] = Fmt.D(ThreshDb),
            ["ratio"] = Fmt.D(Ratio),
            ["attack"] = Fmt.D(AttackMs),
            ["release"] = Fmt.D(ReleaseMs),
            ["knee"] = Fmt.D(KneeDb),
            ["makeup"] = Fmt.D(MakeupDb),
            ["detect"] = Detect.ToString(CultureInfo.InvariantCulture)
        }
    };

    public void Load(EffectRecipeItem item)
    {
        Enabled = item.Enabled;

        ThreshDb = Num(item.P, "thresh", -18, -60, 0);
        Ratio = Num(item.P, "ratio", 3, 1, 20);
        AttackMs = Num(item.P, "attack", 10, 0.1, 200);
        ReleaseMs = Num(item.P, "release", 120, 5, 2000);
        KneeDb = Num(item.P, "knee", 6, 0, 24);
        MakeupDb = Num(item.P, "makeup", 0, 0, 24);
        Detect = (int)Num(item.P, "detect", 1, 0, 1);
    }

    // ── 内部 ────────────────────────────────────────────────
    /// <summary>时间常数（ms）→ 一阶平滑系数（exp(-1/(τ·fs))）。</summary>
    private static double Coef(double ms, int rate)
        => Math.Exp(-1.0 / Math.Max(1.0, ms / 1000.0 * rate));

    private static double Num(Dictionary<string, string> p, string key, double def, double min, double max)
    {
        if (p.TryGetValue(key, out var v) &&
            double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return Math.Clamp(d, min, max);
        return def;
    }
}
