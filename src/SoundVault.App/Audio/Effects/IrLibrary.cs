using System;
using System.Collections.Generic;
using System.IO;

namespace SoundVault.App.Audio.Effects;

/// <summary>
/// 内置脉冲响应（IR）的程序化生成器。
///
/// 为什么自己做而不是塞 WAV：发布包不想多带 8 个二进制资源，且"能生成的"永远比"拷进去的"好维护；
/// 生成过程完全确定性（固定种子），所以同一环境在任何机器、任何次运行都得到逐样本一致的 IR，
/// 便于回归测试与 A/B 对比。
///
/// 信号模型（物理上够用的简化）：
///   1. 扩散尾巴 = 白噪声 × 指数衰减包络。包络取 exp(-t/tau)，tau = RT60/6.9，
///      因为 e^-6.9 ≈ 0.001 = -60 dB，正好是 RT60 的定义（衰减到 -60 dB 所需时间）。
///   2. 早期反射 = 3–8 条离散 tap，幅度 0.3–0.9，时间 2–40 ms；房间越小越早越密（模态密度高）。
///   3. 频段塑形 = 一阶低通（y += a(x-y)，a = 1-e^{-2πfc/fs}）。
///      真实空间的高频吸收永远比低频快，所以每个环境有一个固定的截止：水下 2 kHz、教堂 3 kHz、
///      隧道 4 kHz、室外 6 kHz、板式 12 kHz……
///   4. 低频模态 = 2–3 个 &lt;200 Hz 的正弦短脉冲，衰减比主尾巴快 5–10 倍。
///      小房间的"箱子感"、教堂的低频轰鸣都来自这些模态。
///   5. 末尾 20 ms 淡出 + 峰值归一化到 -6 dBFS（避免截断咔嚓声，也给下游留 6 dB 余量）。
/// </summary>
public static class IrLibrary
{
    /// <summary>IR 一律生成在 48 kHz（工程内所有 IR 的约定采样率）。</summary>
    public const int SampleRate = 48000;

    /// <summary>环境名（下标即 SpaceEffect 的 env 参数减 1）。顺序与需求表一致。</summary>
    public static IReadOnlyList<string> Environments { get; } = new[]
    {
        "小房间", "中厅", "大厅", "教堂", "室外", "隧道", "水下", "板式"
    };

    // ── 参数表（写死，改这里就能调性格）────────────────────────
    //  名称        RT60(s) 反射数  反射窗口(ms)   低通(Hz)  调制   时长(s)  低频模态数
    private static readonly EnvSpec[] Specs =
    {
        // 小房间：极短、极密、高频保留多 —— 6 m² 左右的贴脸感，反射全挤在 15 ms 内
        new("小房间", 0.60, 8,   2.0, 14.0,  8000, false, 0.60, 2),
        // 中厅：2 s 级的"房间味"，是默认环境；反射略散，6 kHz 以上开始被吸收
        new("中厅",   1.20, 6,   4.0, 25.0,  6000, false, 1.20, 2),
        // 大厅：大空间 + 轻微调制（空气流动/人群），2.2 s 尾巴开始有"翻滚"
        new("大厅",   2.20, 5,   8.0, 35.0,  5000, true,  2.20, 3),
        // 教堂：最长 3.5 s，石墙把高频压到 3 kHz，低频模态最多（管风琴/诵经的轰鸣）
        new("教堂",   3.50, 4,  12.0, 40.0,  3000, true,  3.50, 3),
        // 室外：没有墙，只有地面反射和远处障碍 —— tap 少、低通 6 kHz、不上调制
        new("室外",   1.00, 3,   5.0, 20.0,  6000, false, 1.00, 2),
        // 隧道：长且窄，反射密集（对着洞壁来回），4 kHz 低通，调制做出"风在动"的漂移
        new("隧道",   2.80, 6,   8.0, 32.0,  4000, true,  2.80, 3),
        // 水下：2 kHz 低通砍掉几乎所有高频（水的吸收极强），调制最明显（水流）
        new("水下",   1.50, 4,   4.0, 22.0,  2000, true,  1.50, 2),
        // 板式：金属板混响 —— 扩散极密、几乎不丢高频（12 kHz）、没有真正的早期反射
        new("板式",   2.00, 5,   2.0, 16.0, 12000, true,  2.00, 2)
    };

    private static readonly Dictionary<string, float[]> Cache = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    /// <summary>
    /// 取某个环境的 IR（48 kHz 单声道，峰值 -6 dBFS）。首次调用时生成并缓存。
    /// 返回的是缓存本体，调用方只读，不要改。
    /// </summary>
    public static float[] Get(string env)
    {
        var spec = Find(env) ?? Find("中厅")!;   // 认不出的环境名退回中厅，而不是抛异常

        lock (Gate)
        {
            if (Cache.TryGetValue(spec.Name, out var hit)) return hit;

            var ir = Build(spec);
            Cache[spec.Name] = ir;
            return ir;
        }
    }

    /// <summary>这个环境名在参数表里存在吗（UI / 测试用）。</summary>
    public static bool Contains(string env) => Find(env) is not null;

    // ── 生成 ────────────────────────────────────────────────
    private static float[] Build(EnvSpec s)
    {
        int len = (int)Math.Round(s.LengthSec * SampleRate);
        var buf = new double[len];
        var rng = new Rng(s.Name);          // 固定种子：按环境名做种 → 逐样本可复现

        // 1) 扩散尾巴：白噪声 × exp(-t/tau)
        double tau = s.Rt60 / 6.9;          // -60 dB 时间 ↔ 时间常数 的换算
        for (int n = 0; n < len; n++)
        {
            double t = (double)n / SampleRate;
            double env = Math.Exp(-t / tau);

            // 调制：0.7 Hz 的慢速幅度起伏，模拟空气流动 / 人群移动导致的尾音"呼吸"。
            // 只做 ±12%，再多就会听成颤音而不是空间感。
            double mod = s.Modulated ? 1.0 + 0.12 * Math.Sin(2 * Math.PI * 0.7 * t + 0.7) : 1.0;

            buf[n] = (rng.NextDouble() * 2 - 1) * env * mod;
        }

        // 2) 早期反射：taps 均匀铺在 [TapMin, TapMax] 区间上，再叠加 ±12% 抖动。
        //    等间距的 tap 会产生金属味的梳状音，抖动能把它打散成"墙"。
        int taps = s.Taps;
        for (int i = 0; i < taps; i++)
        {
            double frac = taps <= 1 ? 0 : (double)i / (taps - 1);
            double ms = s.TapMinMs + (s.TapMaxMs - s.TapMinMs) * frac;
            ms += (rng.NextDouble() - 0.5) * (s.TapMaxMs - s.TapMinMs) * 0.12;

            int pos = (int)Math.Round(ms / 1000.0 * SampleRate);
            if (pos < 1 || pos >= len) continue;

            // 幅度 0.3–0.9：离得近的反射强，用随机符号模拟不同表面的相位反转
            double amp = 0.3 + 0.6 * rng.NextDouble();
            double sign = rng.NextDouble() < 0.5 ? -1.0 : 1.0;
            buf[pos] += sign * amp;
        }

        // 3) 频段塑形：一阶低通同时作用于噪声与 taps（taps 也会被"墙"糊开一点，这正是想要的）
        double a = 1.0 - Math.Exp(-2 * Math.PI * s.LowPassHz / SampleRate);
        double y = 0;
        for (int n = 0; n < len; n++)
        {
            y += a * (buf[n] - y);
            buf[n] = y;
        }

        // 4) 低频模态：<200 Hz 的正弦短脉冲，衰减比主尾巴快（管子/箱体的阻尼远高于空气）
        int modes = s.ModalCount;
        for (int m = 0; m < modes; m++)
        {
            double f = 45.0 + rng.NextDouble() * 130.0;       // 45–175 Hz，全部 < 200 Hz
            double amp = 0.12 + rng.NextDouble() * 0.18;      // 相对尾巴的权重
            double tauM = tau * (0.12 + rng.NextDouble() * 0.2);
            double phase = rng.NextDouble() * Math.PI * 2;

            // 衰减到 -52 dB（e^-6 × tauM）就截断，省掉无意义的尾部
            int modeLen = (int)Math.Min(len, tauM * 6.0 * SampleRate);
            for (int n = 0; n < modeLen; n++)
            {
                double t = (double)n / SampleRate;
                buf[n] += amp * Math.Exp(-t / tauM) * Math.Sin(2 * Math.PI * f * t + phase);
            }
        }

        // 5) 末尾 20 ms 线性淡出：截断处留阶跃会听见"咔"
        int fade = Math.Min(len, (int)(0.02 * SampleRate));
        for (int i = 0; i < fade; i++)
        {
            int n = len - fade + i;
            buf[n] *= (double)i / fade;
        }

        // 6) 归一化到 -6 dBFS（10^(-6/20) ≈ 0.5012）。留 6 dB 余量，混响叠在干声上不易削顶。
        double peak = 0;
        for (int n = 0; n < len; n++)
        {
            double v = Math.Abs(buf[n]);
            if (v > peak) peak = v;
        }

        double gain = peak > 1e-12 ? 0.5011872336272722 / peak : 0;

        var ir = new float[len];
        for (int n = 0; n < len; n++) ir[n] = (float)(buf[n] * gain);
        return ir;
    }

    private static EnvSpec? Find(string env)
    {
        if (string.IsNullOrWhiteSpace(env)) return null;
        foreach (var s in Specs)
            if (string.Equals(s.Name, env.Trim(), StringComparison.Ordinal)) return s;
        return null;
    }

    // ── 内部：确定性伪随机（xorshift64）──────────────────────
    /// <summary>
    /// 不用 Random：Random 的实现细节在不同 .NET 版本上会变，而 IR 必须逐样本可复现。
    /// xorshift64 只有三次移位异或，种子由环境名的 FNV-1a 哈希给出 → 同名同 IR。
    /// </summary>
    private struct Rng
    {
        private ulong _s;

        public Rng(string seedName)
        {
            ulong h = 1469598103934665603UL;                 // FNV-1a 64 偏移基
            foreach (char c in seedName)
            {
                h ^= (byte)(c & 0xFF); h *= 1099511628211UL;
                h ^= (byte)((c >> 8) & 0xFF); h *= 1099511628211UL;
            }
            _s = h | 1UL;                                     // 0 是 xorshift 的不动点
        }

        public double NextDouble()
        {
            _s ^= _s << 13;
            _s ^= _s >> 7;
            _s ^= _s << 17;
            return (_s >> 11) * (1.0 / 9007199254740992.0);   // 取高 53 位 → [0,1)
        }
    }

    private sealed class EnvSpec
    {
        public string Name { get; }
        public double Rt60 { get; }
        public int Taps { get; }
        public double TapMinMs { get; }
        public double TapMaxMs { get; }
        public double LowPassHz { get; }
        public bool Modulated { get; }
        public double LengthSec { get; }
        public int ModalCount { get; }

        public EnvSpec(string name, double rt60, int taps, double tapMinMs, double tapMaxMs,
                       double lowPassHz, bool modulated, double lengthSec, int modalCount)
        {
            Name = name; Rt60 = rt60; Taps = taps;
            TapMinMs = tapMinMs; TapMaxMs = tapMaxMs;
            LowPassHz = lowPassHz; Modulated = modulated;
            LengthSec = lengthSec; ModalCount = modalCount;
        }
    }
}
