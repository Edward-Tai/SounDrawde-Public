using System;
using System.Collections.Generic;
using System.Globalization;
using SoundVault.App.Services;

namespace SoundVault.App.Audio.Effects;

/// <summary>
/// 空间 / 距离：卷积混响 + 距离模型。
///
/// 信号流：
///   干声 → 高通(hp) → 低通(damp_eff) ─┬───────────────────────────→ × dryGain ×(1-mix) ─┐
///                                      └→ 预延迟(predelay) → 卷积(IR) → × wetGain × mix ──┴→ 输出
///
/// 卷积用重叠相加（OLA）的两级分区实现：
///   头段 512 采样一块 / 1024 点 FFT，覆盖 IR 前 8192 个采样（16 个分块）——
///   这一段是"直达 + 最早反射"，必须精细；
///   尾段 8192 采样一块 / 16384 点 FFT，覆盖剩下的全部尾巴——
///   尾巴只是一片噪声状衰减，用大块换来 16 倍的 MAC 减少，听感上完全等价。
///   要是一律 512/1024，3.5 s 的教堂 IR 会分成 329 个分块，8 s 立体声要跑 3 GFLOP 以上，
///   单次 Process 直接超时；两级分区在同样的精确度下把运算量压到 ~0.3 GFLOP。
///
/// 左右声道共用同一个 IR，所以用"复数打包"技巧：一个 FFT 里把 L 放进实部、R 放进虚部，
/// 乘同一个 IR 频谱后一次逆变换就同时得到两路卷积结果（因为对实数 IR 而言卷积对实/虚部线性可分）。
/// 这一步把 FFT 与 MAC 的开销都砍了一半。
/// </summary>
public sealed class SpaceEffect : IEffect
{
    public string Id => "space";
    public string DisplayName => "空间/距离";
    public bool Enabled { get; set; } = true;
    public bool HasState => true;      // 预延迟环形缓冲 + 卷积的重叠尾巴
    public int LatencySamples => 0;    // 预延迟是效果本身的一部分，不补偿

    // ── 参数（字段即参数，与 LegacyEffects 里的类一个风格）────
    /// <summary>环境：0 = 关，1..8 = IrLibrary.Environments 下标 + 1。</summary>
    public int Env = 2;

    /// <summary>干湿比（%）。</summary>
    public double Mix = 30;

    /// <summary>声源距离（米）。</summary>
    public double Dist = 3;

    /// <summary>预延迟（ms）：直达声与混响之间的空隙，给人耳"先听到声音、再听到房间"的判断依据。</summary>
    public double PredelayMs = 15;

    /// <summary>低通截止（Hz）：越远/越软的表面，高频损失越多。</summary>
    public double DampHz = 8000;

    /// <summary>高通（Hz）：清掉混响堆出来的低频泥，0 = 关。</summary>
    public double HpHz = 80;

    private static readonly string[] EnvChoices =
    {
        "关", "小房间", "中厅", "大厅", "教堂", "室外", "隧道", "水下", "板式"
    };

    public IReadOnlyList<EffectParam> Params { get; } = new[]
    {
        new EffectParam { Key = "env", Label = "环境", Kind = ParamKind.Choice, Default = 2,
            Choices = EnvChoices, Tooltip = "内置 IR：小房间到教堂，另有室外/隧道/水下/板式" },
        new EffectParam { Key = "mix", Label = "干湿", Min = 0, Max = 100, Default = 30, Step = 1, Unit = "%",
            Tooltip = "0 = 完全干声，100 = 只剩混响" },
        new EffectParam { Key = "dist", Label = "距离", Min = 0, Max = 50, Default = 3, Step = 0.1, Unit = "m",
            Tooltip = "越远：干声越轻、湿声越响、高频越暗" },
        new EffectParam { Key = "predelay", Label = "预延迟", Min = 0, Max = 120, Default = 15, Step = 1, Unit = "ms",
            Tooltip = "干声与混响之间的距离感；大空间取 20–60 ms" },
        new EffectParam { Key = "damp", Label = "低通", Min = 500, Max = 20000, Default = 8000, Step = 1, Unit = "Hz",
            LogScale = true, Tooltip = "20000 = 不衰减；实际截止还会随距离自动降低" },
        new EffectParam { Key = "hp", Label = "高通", Min = 0, Max = 400, Default = 80, Step = 1, Unit = "Hz",
            Tooltip = "清掉低频泥（0 = 关）" }
    };

    // ── 状态：预延迟环形缓冲 ─────────────────────────────────
    private float[] _preL = Array.Empty<float>();
    private float[] _preR = Array.Empty<float>();
    private int _preIdx;

    // ── 卷积器缓存（按 "环境@采样率" 键）─────────────────────
    private static readonly Dictionary<string, IrConvolver> ConvCache = new(StringComparer.Ordinal);
    private static readonly object ConvGate = new();

    public EffectBuffer Process(EffectBuffer input)
    {
        int n = input.Frames;
        if (!Enabled || Env <= 0 || n == 0) return input.Clone();

        int rate = input.SampleRate > 0 ? input.SampleRate : IrLibrary.SampleRate;

        // 参数按声明区间夹一遍：Save/Load 会夹，但直接改字段的 UI 路径不会
        int env = Math.Clamp(Env, 1, EnvChoices.Length - 1);
        double mixPct = Math.Clamp(Mix, 0, 100);
        double dist = Math.Clamp(Dist, 0, 50);
        double preMs = Math.Clamp(PredelayMs, 0, 120);
        double dampHz = Math.Clamp(DampHz, 500, 20000);
        double hpHz = Math.Clamp(HpHz, 0, 400);

        string envName = IrLibrary.Environments[env - 1];

        // ── 距离模型 ────────────────────────────────────────
        // 干声（直达声）按自由场 1/r 衰减，这里用 1/(1+d/10) 做平滑近似：
        // d=0 → 1.0；d=10 m → -6 dB；d=50 m → -15 dB。比真实 1/r 温和，
        // 因为近场的 1/r 在 d→0 时会爆掉，而素材本身已经是"贴脸录"的。
        double dryGain = 1.0 / (1.0 + dist / 10.0);

        // 湿声（扩散场）几乎不随距离衰减（房间混响能量只跟房间有关），
        // 相对地就"越来越湿"。给一点点抬升（最多 +35%），让远处听起来更远，
        // 同时不把总电平顶爆。
        double wetGain = 1.0 + 0.35 * (1.0 - dryGain);

        // 距离还带来额外的高频吸收（空气 + 远处掠射）：
        // damp_eff = damp / (1 + d/12)，12 m 时减半，50 m 时约 1/5，下限 800 Hz。
        double dampEff = dampHz / (1.0 + dist / 12.0);
        if (dampEff < 800) dampEff = 800;                   // 再低就不是"远"而是"闷"了

        // ── 滤波（复用现有 RBJ biquad）──────────────────────
        var inter = Interleave.Combine(input);

        if (hpHz > 0)
            inter = AudioProcess.Biquad(inter, 2, rate, hpHz, highPass: true);

        // 20000 Hz 视为"不衰减"：默认值下不应该白挨一次滤波，测试也依赖这条直通语义
        if (dampEff < 19999.5)
            inter = AudioProcess.Biquad(inter, 2, rate, dampEff, highPass: false);

        var (dryL, dryR) = Interleave.Split(inter, rate);

        double m = mixPct / 100.0;

        // 混响为 0 时不做卷积：省掉整段计算，且保证"干声 = 输入"的逐样本精确
        if (m <= 0)
        {
            var outL0 = new float[n];
            var outR0 = new float[n];
            float g0 = (float)dryGain;
            for (int i = 0; i < n; i++) { outL0[i] = (float)(dryL[i] * g0); outR0[i] = (float)(dryR[i] * g0); }
            return new EffectBuffer(outL0, outR0, rate).Resize(input.Frames);
        }

        // ── 预延迟（环形缓冲，跨 Process 保留状态）──────────
        var conv = GetConvolver(envName, rate);

        int d = (int)Math.Round(preMs / 1000.0 * rate);
        if (d > 0) EnsurePreRing(d);

        var feedL = new float[n];
        var feedR = new float[n];

        if (d <= 0)
        {
            Array.Copy(dryL, feedL, n);
            Array.Copy(dryR, feedR, n);
        }
        else
        {
            // 先读后写：读到的正好是 d 个采样之前的值
            int idx = _preIdx;
            for (int i = 0; i < n; i++)
            {
                feedL[i] = _preL[idx];
                feedR[i] = _preR[idx];
                _preL[idx] = dryL[i];
                _preR[idx] = dryR[i];

                if (++idx >= d) idx = 0;
            }
            _preIdx = idx;
        }

        // ── 卷积 ────────────────────────────────────────────
        var wetL = new float[n];
        var wetR = new float[n];
        conv.Run(feedL, feedR, wetL, wetR, n);

        // ── 混合 ────────────────────────────────────────────
        // wetGain 里还含一个 conv.IrGain = 1/sqrt(Σh²)：IR 是峰值归一化的，
        // 长尾巴的 IR 能量和很大会把湿声顶到爆，这里按能量归一回单位增益。
        float dryCoef = (float)(dryGain * (1.0 - m));
        float wetCoef = (float)(wetGain * m * conv.IrGain);

        var outL = new float[n];
        var outR = new float[n];
        for (int i = 0; i < n; i++)
        {
            outL[i] = dryL[i] * dryCoef + wetL[i] * wetCoef;
            outR[i] = dryR[i] * dryCoef + wetR[i] * wetCoef;
        }

        return new EffectBuffer(outL, outR, rate).Resize(input.Frames);
    }

    public void Reset()
    {
        if (_preL.Length > 0) Array.Clear(_preL, 0, _preL.Length);
        if (_preR.Length > 0) Array.Clear(_preR, 0, _preR.Length);
        _preIdx = 0;
    }

    public EffectRecipeItem Save() => new()
    {
        Id = Id, Enabled = Enabled,
        P = new Dictionary<string, string>
        {
            ["env"] = Env.ToString(CultureInfo.InvariantCulture),
            ["mix"] = Fmt.D(Mix),
            ["dist"] = Fmt.D(Dist),
            ["predelay"] = Fmt.D(PredelayMs),
            ["damp"] = Fmt.D(DampHz),
            ["hp"] = Fmt.D(HpHz)
        }
    };

    public void Load(EffectRecipeItem item)
    {
        Enabled = item.Enabled;

        if (item.P.TryGetValue("env", out var e) && int.TryParse(e, out var env))
            Env = Math.Clamp(env, 0, EnvChoices.Length - 1);

        Mix = Read(item, "mix", Mix, 0, 100);
        Dist = Read(item, "dist", Dist, 0, 50);
        PredelayMs = Read(item, "predelay", PredelayMs, 0, 120);
        DampHz = Read(item, "damp", DampHz, 500, 20000);
        HpHz = Read(item, "hp", HpHz, 0, 400);
    }

    private static double Read(EffectRecipeItem item, string key, double fallback, double min, double max)
    {
        if (item.P.TryGetValue(key, out var v) &&
            double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return Math.Clamp(d, min, max);
        return fallback;
    }

    private void EnsurePreRing(int d)
    {
        if (_preL.Length == d) return;

        _preL = new float[d];
        _preR = new float[d];
        _preIdx = 0;
    }

    private static IrConvolver GetConvolver(string envName, int rate)
    {
        string key = envName + "@" + rate.ToString(CultureInfo.InvariantCulture);

        lock (ConvGate)
        {
            if (ConvCache.TryGetValue(key, out var hit)) return hit;

            var ir = IrLibrary.Get(envName);

            // IR 是 48 kHz 生成的；输入采样率不同就线性重采样一次（缓存起来，只做一次）
            if (rate != IrLibrary.SampleRate && ir.Length > 1)
            {
                double factor = (double)IrLibrary.SampleRate / rate;
                ir = AudioProcess.Resample(ir, 1, factor);
            }

            var conv = new IrConvolver(ir);
            ConvCache[key] = conv;
            return conv;
        }
    }

    // ══════════════════════════════════════════════════════════
    //  两级分区重叠相加卷积
    // ══════════════════════════════════════════════════════════
    private sealed class IrConvolver
    {
        private const int HeadHop = 512;     // 头段：块 512 / FFT 1024
        private const int HeadParts = 16;    // 覆盖 IR 前 8192 采样
        private const int TailHop = 8192;    // 尾段：块 8192 / FFT 16384

        private readonly Stage[] _stages;
        private readonly float[] _ir;

        /// <summary>1/sqrt(Σh²)：把峰值归一化的 IR 再按能量归到单位增益。</summary>
        public double IrGain { get; }

        public IrConvolver(float[] ir)
        {
            _ir = ir;

            double energy = 0;
            for (int i = 0; i < ir.Length; i++) energy += (double)ir[i] * ir[i];
            IrGain = energy > 1e-20 ? 1.0 / Math.Sqrt(energy) : 0;

            var stages = new List<Stage>(2);

            // 头段：精细，覆盖 [0, HeadParts*HeadHop)
            int headParts = Math.Min(HeadParts, (ir.Length + HeadHop - 1) / HeadHop);
            if (headParts > 0)
                stages.Add(new Stage(ir, 0, HeadHop, headParts));

            // 尾段：粗粒度，覆盖头段之后的全部
            int offset = headParts * HeadHop;
            if (offset < ir.Length)
            {
                int tailParts = (ir.Length - offset + TailHop - 1) / TailHop;
                stages.Add(new Stage(ir, offset, TailHop, tailParts));
            }

            _stages = stages.ToArray();
        }

        /// <summary>就地叠加：把 wetL/wetR 填成（注意是累加）卷积结果。</summary>
        public void Run(float[] inL, float[] inR, float[] wetL, float[] wetR, int n)
        {
            foreach (var st in _stages) st.Run(inL, inR, wetL, wetR, n);
        }

        private sealed class Stage
        {
            public readonly int Hop;
            public readonly int Fft;
            public readonly int IrOffset;
            public readonly int Parts;
            public readonly double[] SpecRe;   // Parts * Fft
            public readonly double[] SpecIm;

            public Stage(float[] ir, int irOffset, int hop, int parts)
            {
                IrOffset = irOffset;
                Hop = hop;
                Fft = hop * 2;                 // 块长 × 2：保证 块+IR块-1 ≤ FFT，循环卷积 = 线性卷积
                Parts = parts;

                SpecRe = new double[parts * Fft];
                SpecIm = new double[parts * Fft];

                var plan = FftPlan.Get(Fft);
                var re = new double[Fft];
                var im = new double[Fft];

                for (int p = 0; p < parts; p++)
                {
                    Array.Clear(re, 0, Fft);
                    Array.Clear(im, 0, Fft);

                    int src = irOffset + p * hop;
                    int cnt = Math.Min(hop, ir.Length - src);
                    for (int i = 0; i < cnt; i++) re[i] = ir[src + i];

                    FftPlan.Transform(re, im, plan, inverse: false);

                    Array.Copy(re, 0, SpecRe, p * Fft, Fft);
                    Array.Copy(im, 0, SpecIm, p * Fft, Fft);
                }
            }

            public void Run(float[] inL, float[] inR, float[] wetL, float[] wetR, int n)
            {
                var plan = FftPlan.Get(Fft);

                int hop = Hop, fft = Fft;
                int blocks = (n + hop - 1) / hop;

                var re = new double[fft];
                var im = new double[fft];
                var accRe = new double[fft];
                var accIm = new double[fft];

                // 频域延迟线（FDL）：保存最近 Parts 块的输入频谱。
                // 第 p 个 IR 分块必须与"p 块之前"的输入相乘，否则每个分块的贡献都会
                // 堆到同一时刻 —— 那就是把整条 IR 折成一坨，听起来像梳状滤波而不是混响。
                var histRe = new double[Parts * fft];
                var histIm = new double[Parts * fft];
                int slot = 0;

                // 上一块溢出到本块的那半段（OLA 的"重叠"部分）
                var carryRe = new double[hop];
                var carryIm = new double[hop];

                for (int b = 0; b < blocks; b++)
                {
                    int start = b * hop;
                    int cnt = Math.Min(hop, n - start);

                    Array.Clear(re, 0, fft);
                    Array.Clear(im, 0, fft);
                    for (int i = 0; i < cnt; i++)
                    {
                        re[i] = inL[start + i];
                        im[i] = inR[start + i];    // 复数打包：实部 = 左，虚部 = 右
                    }

                    FftPlan.Transform(re, im, plan, inverse: false);

                    // 本块频谱进延迟线
                    int cur = slot * fft;
                    Array.Copy(re, 0, histRe, cur, fft);
                    Array.Copy(im, 0, histIm, cur, fft);

                    Array.Clear(accRe, 0, fft);
                    Array.Clear(accIm, 0, fft);

                    for (int p = 0; p < Parts; p++)
                    {
                        int po = p * fft;
                        int ho = ((slot - p + Parts) % Parts) * fft;

                        for (int k = 0; k < fft; k++)
                        {
                            double xr = histRe[ho + k], xi = histIm[ho + k];
                            double hr = SpecRe[po + k], hi = SpecIm[po + k];
                            accRe[k] += xr * hr - xi * hi;
                            accIm[k] += xr * hi + xi * hr;
                        }
                    }

                    slot = (slot + 1) % Parts;

                    FftPlan.Transform(accRe, accIm, plan, inverse: true);

                    // 写到输出：本块结果从 start + IrOffset 开始
                    long basePos = (long)start + IrOffset;

                    for (int i = 0; i < hop; i++)
                    {
                        long pos = basePos + i;
                        if (pos < 0 || pos >= n) continue;
                        wetL[pos] += (float)(accRe[i] + carryRe[i]);
                        wetR[pos] += (float)(accIm[i] + carryIm[i]);
                    }

                    // 后半段留到下一块相加
                    for (int i = 0; i < hop; i++)
                    {
                        carryRe[i] = accRe[hop + i];
                        carryIm[i] = accIm[hop + i];
                    }
                }
            }
        }
    }

    // ══════════════════════════════════════════════════════════
    //  迭代 radix-2 FFT（自写，零依赖）
    // ══════════════════════════════════════════════════════════
    private sealed class FftPlan
    {
        public readonly int N;
        private readonly int[] _rev;
        private readonly double[] _cos;    // cos(2πk/N), k ∈ [0, N/2)
        private readonly double[] _sin;    // sin(2πk/N)

        private static readonly Dictionary<int, FftPlan> Cache = new();
        private static readonly object Gate = new();

        private FftPlan(int n)
        {
            N = n;
            _rev = new int[n];

            int bits = 0;
            while ((1 << bits) < n) bits++;

            for (int i = 0; i < n; i++)
            {
                int r = 0;
                for (int b = 0; b < bits; b++)
                    if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
                _rev[i] = r;
            }

            _cos = new double[n / 2];
            _sin = new double[n / 2];
            for (int k = 0; k < n / 2; k++)
            {
                double w = 2 * Math.PI * k / n;
                _cos[k] = Math.Cos(w);
                _sin[k] = Math.Sin(w);
            }
        }

        public static FftPlan Get(int n)
        {
            lock (Gate)
            {
                if (!Cache.TryGetValue(n, out var p))
                {
                    p = new FftPlan(n);
                    Cache[n] = p;
                }
                return p;
            }
        }

        /// <summary>原地变换。inverse=true 时用共轭旋转因子并除以 N。</summary>
        public static void Transform(double[] re, double[] im, FftPlan p, bool inverse)
        {
            int n = p.N;
            var rev = p._rev;

            for (int i = 0; i < n; i++)
            {
                int j = rev[i];
                if (j > i)
                {
                    (re[i], re[j]) = (re[j], re[i]);
                    (im[i], im[j]) = (im[j], im[i]);
                }
            }

            var cos = p._cos;
            var sin = p._sin;

            for (int len = 2; len <= n; len <<= 1)
            {
                int half = len >> 1;
                int step = n / len;

                for (int i = 0; i < n; i += len)
                {
                    int k = 0;
                    for (int j = i; j < i + half; j++)
                    {
                        double c = cos[k];
                        double s = inverse ? sin[k] : -sin[k];

                        int a = j, b = j + half;
                        double tr = re[b] * c - im[b] * s;
                        double ti = re[b] * s + im[b] * c;

                        re[b] = re[a] - tr;
                        im[b] = im[a] - ti;
                        re[a] += tr;
                        im[a] += ti;

                        k += step;
                    }
                }
            }

            if (inverse)
            {
                double inv = 1.0 / n;
                for (int i = 0; i < n; i++) { re[i] *= inv; im[i] *= inv; }
            }
        }
    }
}
