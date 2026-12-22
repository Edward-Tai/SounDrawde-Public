using System;
using System.Collections.Generic;
using System.Globalization;

namespace SoundVault.App.Audio.Effects;

/// <summary>
/// 前瞻限幅（brickwall limiter）：峰值检测 + 前瞻预压 + 增益平滑 + 天花板硬保证。
///
/// 参数：
///   ceiling    天花板（dBFS，-12–0）：输出绝对值不会超过它
///   release    释放（ms）：增益"往回涨"的时间常数
///   lookahead  前瞻（ms）：提前多久开始压，顺带决定内部延迟
///
/// DSP：
///   1. 每个样本算出"要压到天花板所需的最大增益" req[i] = min(1, ceilLin / peak[i])，
///      peak 取 L/R 较大值（立体声联动）。
///   2. 前瞻：tgt[k] = min{ req[k..k+L] }（单调队列滑窗最小值，O(n)）。
///      这样在峰值到达之前 L 个样本，增益目标就已经掉下来了 —— 这就是"提前量"。
///   3. 增益平滑：目标更小时按 attack 系数（τ ≈ L/3 个样本，保证在 L 内基本到位）逼近，
///      更大时按 release 系数（τ = release）回升；两者都是 exp(-1/(τ·fs)) 的一阶。
///   4. 长度对齐（关键）：内部按"延迟 L 个样本"的方式算，
///      out[k] = x[k-L] · g[k]，k 遍历 [0, n+L)；
///      最后整体前移 L（即取 k = L..L+n-1 那一段）输出，末尾 L 个样本用 0 补足后自然被截掉。
///      结果：返回长度 == input.Frames，且 out[i] 对应 input[i]（首样本对齐），
///      但块本身声明 LatencySamples = L（链上做对齐/补偿时用它）。
///   5. 保底：g[k] 平滑滞后时可能略高于 tgt，末尾再做一次 ±ceiling 的逐样本 clamp，
///      保证"逐样本 ≤ ceiling"这条硬约束不被破坏（正常情况下 clamp 不参与）。
///
/// HasState = true：_gain 是增益包络的延续值，Reset() 清回 1.0。
/// </summary>
public sealed class LimiterEffect : IEffect
{
    public string Id => "limiter";
    public string DisplayName => "限幅";
    public bool Enabled { get; set; } = true;
    public bool HasState => true;

    /// <summary>按上一次 Process 的采样率算出的前瞻样本数（0 表示还没跑过 / 前瞻为 0）。</summary>
    public int LatencySamples => _latencySamples;

    // ── 参数（字段即状态）──────────────────────────────────
    public double CeilingDb = -1;   // -12–0
    public double ReleaseMs = 80;   // 10–500
    public double LookaheadMs = 2;  // 0–10

    private int _latencySamples;
    private double _gain = 1.0;     // 增益包络延续值

    public IReadOnlyList<EffectParam> Params { get; } = new[]
    {
        new EffectParam { Key = "ceiling", Label = "天花板", Min = -12, Max = 0, Default = -1, Step = 0.1, Unit = "dBFS" },
        new EffectParam { Key = "release", Label = "释放", Min = 10, Max = 500, Default = 80, Step = 1, Unit = "ms", LogScale = true },
        new EffectParam { Key = "lookahead", Label = "前瞻", Min = 0, Max = 10, Default = 2, Step = 0.1, Unit = "ms" }
    };

    public EffectBuffer Process(EffectBuffer input)
    {
        int n = input.Frames;
        int rate = Math.Max(8000, input.SampleRate);
        var l = new float[n];
        var r = new float[n];
        if (n == 0) return new EffectBuffer(l, r, input.SampleRate);

        double ceilLin = Math.Pow(10, Math.Clamp(CeilingDb, -12, 0) / 20.0);
        int look = (int)Math.Round(Math.Clamp(LookaheadMs, 0, 10) * rate / 1000.0);
        if (look > n) look = n;              // 前瞻不能比整段还长
        _latencySamples = look;

        // ① 每个样本所需的最大增益（1 = 不用压）
        var req = new double[n];
        for (int i = 0; i < n; i++)
        {
            double peak = Math.Max(Math.Abs(input.L[i]), Math.Abs(input.R[i]));
            req[i] = peak > ceilLin ? ceilLin / peak : 1.0;
        }

        // ② 扩展时间轴：模拟"输入延迟 look 个样本"，前 look 个位置是延迟线的空位（增益 1）
        int m = n + look;
        var reqExt = new double[m];
        for (int k = 0; k < m; k++)
            reqExt[k] = k >= look ? req[k - look] : 1.0;

        // ③ 前瞻：滑窗最小值（窗口 [k, k+look]，单调递增队列，O(n)）
        var tgt = new double[m];
        var dq = new int[m];
        int head = 0, tail = 0;

        for (int j = 0; j < m; j++)
        {
            while (tail > head && reqExt[dq[tail - 1]] >= reqExt[j]) tail--;
            dq[tail++] = j;

            int k = j - look;
            if (k >= 0)
            {
                while (dq[head] < k) head++;
                tgt[k] = reqExt[dq[head]];
            }
        }

        // ④ 增益平滑 + 输出（延迟 look 后再整体前移，长度回到 n）
        double relCoef = Math.Exp(-1.0 / Math.Max(1.0, Math.Clamp(ReleaseMs, 10, 500) / 1000.0 * rate));
        double attCoef = Math.Exp(-1.0 / Math.Max(1.0, look / 3.0));
        double g = _gain;

        for (int k = 0; k < m; k++)
        {
            double t = tgt[k];
            double coef = t < g ? attCoef : relCoef;
            g = t + (g - t) * coef;
            if (g > 1.0) g = 1.0;

            int i = k - look;            // 前移 look：k 处的增益作用在 x[k-look] 上
            if (i < 0 || i >= n) continue;

            double vl = input.L[i] * g;
            double vr = input.R[i] * g;

            // 保底硬约束：逐样本不超过天花板
            if (vl > ceilLin) vl = ceilLin; else if (vl < -ceilLin) vl = -ceilLin;
            if (vr > ceilLin) vr = ceilLin; else if (vr < -ceilLin) vr = -ceilLin;

            l[i] = (float)vl;
            r[i] = (float)vr;
        }

        _gain = g;
        return new EffectBuffer(l, r, input.SampleRate).Resize(input.Frames);
    }

    public void Reset()
    {
        _gain = 1.0;
        _latencySamples = 0;
    }

    public EffectRecipeItem Save() => new()
    {
        Id = Id, Enabled = Enabled,
        P = new Dictionary<string, string>
        {
            ["ceiling"] = Fmt.D(CeilingDb),
            ["release"] = Fmt.D(ReleaseMs),
            ["lookahead"] = Fmt.D(LookaheadMs)
        }
    };

    public void Load(EffectRecipeItem item)
    {
        Enabled = item.Enabled;

        CeilingDb = Num(item.P, "ceiling", -1, -12, 0);
        ReleaseMs = Num(item.P, "release", 80, 10, 500);
        LookaheadMs = Num(item.P, "lookahead", 2, 0, 10);
    }

    private static double Num(Dictionary<string, string> p, string key, double def, double min, double max)
    {
        if (p.TryGetValue(key, out var v) &&
            double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return Math.Clamp(d, min, max);
        return def;
    }
}
