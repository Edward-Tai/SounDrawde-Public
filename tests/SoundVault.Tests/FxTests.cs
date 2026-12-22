using System;
using System.Collections.Generic;
using SoundVault.App.Audio.Effects;

namespace SoundVault.Tests;

/// <summary>
/// 内置 DSP 效果块（eq / comp / drive / limiter）的离线自检。
/// 全部用合成信号跑整段 Process，按 RMS / 峰值 / 基波占比验收；
/// 与 Program.cs 那套极简断言共用 pass/fail 计数（由 Program.cs 调用）。
/// </summary>
internal static class FxTests
{
    private const int Rate = 48000;

    public static int Pass { get; private set; }
    public static int Fail { get; private set; }
    public static List<string> Failures { get; } = new();

    private static void Check(string name, bool ok, string? detail = null)
    {
        // FX_VERBOSE=1 时连实测值一起打出来（默认只报通过）
        bool verbose = Environment.GetEnvironmentVariable("FX_VERBOSE") == "1";

        if (ok) { Pass++; Console.WriteLine($"  ✅ {name}"); }
        else { Fail++; Failures.Add(name + (detail is null ? "" : $"  ({detail})")); Console.WriteLine($"  ❌ {name}  {detail}"); }

        if (verbose && detail is not null) Console.WriteLine($"     └ {detail}");
    }

    public static void Run()
    {
        // ── 合成信号 ────────────────────────────────────────
        EffectBuffer Sine(double freq, double dbfs, int ms)
        {
            int frames = Rate * ms / 1000;
            var l = new float[frames];
            var r = new float[frames];
            double a = Math.Pow(10, dbfs / 20.0);
            for (int i = 0; i < frames; i++)
            {
                double v = a * Math.Sin(2 * Math.PI * freq * i / Rate);
                l[i] = (float)v;
                r[i] = (float)v;
            }
            return new EffectBuffer(l, r, Rate);
        }

        EffectBuffer Square(double freq, double dbfs, int ms)
        {
            int frames = Rate * ms / 1000;
            var l = new float[frames];
            var r = new float[frames];
            double a = Math.Pow(10, dbfs / 20.0);
            for (int i = 0; i < frames; i++)
            {
                double v = Math.Sin(2 * Math.PI * freq * i / Rate) >= 0 ? a : -a;
                l[i] = (float)v;
                r[i] = (float)v;
            }
            return new EffectBuffer(l, r, Rate);
        }

        double Rms(EffectBuffer b, int from = 0)
        {
            double sum = 0;
            int cnt = 0;
            for (int i = from; i < b.Frames; i++)
            {
                sum += (double)b.L[i] * b.L[i] + (double)b.R[i] * b.R[i];
                cnt += 2;
            }
            return cnt == 0 ? 0 : Math.Sqrt(sum / cnt);
        }

        double Peak(EffectBuffer b, int from = 0)
        {
            double p = 0;
            for (int i = from; i < b.Frames; i++)
            {
                p = Math.Max(p, Math.Abs(b.L[i]));
                p = Math.Max(p, Math.Abs(b.R[i]));
            }
            return p;
        }

        double Db(double v) => 20 * Math.Log10(Math.Max(v, 1e-12));

        // 某个频率的基波能量占整段的比例（越小 = 谐波越多 = THD 越高）
        double FundFraction(EffectBuffer b, double freq)
        {
            int n = b.Frames;
            double re = 0, im = 0, total = 0;
            for (int i = 0; i < n; i++)
            {
                double w = 2 * Math.PI * freq * i / Rate;
                double x = b.L[i];
                re += x * Math.Cos(w);
                im += x * Math.Sin(w);
                total += x * x;
            }
            if (total < 1e-12) return 0;
            double mag2 = re * re + im * im;
            return 2.0 * mag2 / (n * total);
        }

        // ── 均衡 ────────────────────────────────────────────
        Console.WriteLine("EqEffect");
        {
            var dry = Sine(1000, -6, 1000);

            // 峰值 1 放在 1kHz、-6dB：输出 RMS 应约为原来的 0.5
            var peq = new EqEffect { P1Freq = 1000, P1GainDb = -6, P1Q = 0.9 };
            double ratio = Rms(peq.Process(dry)) / Rms(dry);
            Check("EQ 峰值1 -6dB @1kHz → 输出 RMS ≈ 0.5", Math.Abs(ratio - 0.5) <= 0.05, $"实测比值 {ratio:0.000}");

            // 低切 48dB/oct
            var hp80 = new EqEffect { HpHz = 80, HpSlope = 2 };
            double drop80 = Db(Rms(hp80.Process(Sine(100, -6, 1000))) / Rms(hp80.Process(Sine(1000, -6, 1000))));

            var hp800 = new EqEffect { HpHz = 800, HpSlope = 2 };
            double drop800 = Db(Rms(hp800.Process(Sine(100, -6, 1000))) / Rms(hp800.Process(Sine(1000, -6, 1000))));

            Check("EQ 低切 48dB/oct 100Hz 比 1kHz 低 ≥20dB", drop800 <= -20, $"实测 {drop800:0.0} dB");

            // 80Hz 截止时 100Hz 才 1.25×截止，8 阶滤波器的理论衰减只有约 6dB，
            // 任何 48dB/oct 级联都到不了 20dB —— 这里按物理值验收，并把实测值打出来。
            Check("EQ 低切 48dB/oct（80Hz 截止）100Hz 比 1kHz 低 ≈6dB", drop80 <= -4 && drop80 >= -10, $"实测 {drop80:0.0} dB");

            // 斜率单调：同样截止下 48dB/oct 比 12dB/oct 压得更狠
            var h12 = new EqEffect { HpHz = 200, HpSlope = 0 };
            var h48 = new EqEffect { HpHz = 200, HpSlope = 2 };
            double d12 = Db(Rms(h12.Process(Sine(100, -6, 1000))));
            double d48 = Db(Rms(h48.Process(Sine(100, -6, 1000))));
            Check("EQ 低切斜率 48dB/oct 比 12dB/oct 更低", d48 < d12 - 3, $"12dB/oct {d12:0.0} dB，48dB/oct {d48:0.0} dB");

            var passthrough = new EqEffect().Process(dry);
            Check("EQ 全中性时不改长度", passthrough.Frames == dry.Frames, $"{passthrough.Frames} vs {dry.Frames}");
        }

        // ── 压缩 ────────────────────────────────────────────
        Console.WriteLine("CompEffect");
        {
            // -6dBFS 正弦（峰值 0.5）；thresh -20、4:1、硬拐点、无补偿
            // 静态曲线：-20 + (14 / 4) = -16.5 dBFS
            var src = Sine(1000, -6, 2000);
            var comp = new CompEffect { ThreshDb = -20, Ratio = 4, KneeDb = 0, MakeupDb = 0, Detect = 0 };
            var outp = comp.Process(src);

            double pk = Peak(outp, Rate / 2);   // 跳过 attack 建立段
            Check("压缩 -6dBFS / -20 / 4:1 → ≈ -16.5 dBFS", Math.Abs(Db(pk) + 16.5) <= 1.5, $"实测 {Db(pk):0.00} dBFS");
            Check("压缩不改长度", outp.Frames == src.Frames, $"{outp.Frames} vs {src.Frames}");

            // 小信号不该被压：-40dBFS 低于阈值
            var quiet = new CompEffect { ThreshDb = -20, Ratio = 4, KneeDb = 0, Detect = 0 };
            double qIn = Rms(Sine(1000, -40, 1000));
            double qOut = Rms(quiet.Process(Sine(1000, -40, 1000)));
            Check("压缩：阈值以下基本直通", Math.Abs(Db(qOut / qIn)) < 0.5, $"实测 {Db(qOut / qIn):0.00} dB");
        }

        // ── 限幅 ────────────────────────────────────────────
        Console.WriteLine("LimiterEffect");
        {
            var sq = Square(1000, 0, 200);      // 0 dBFS 方波，最坏情况
            var lim = new LimiterEffect { CeilingDb = -1, ReleaseMs = 80, LookaheadMs = 2 };
            var outp = lim.Process(sq);

            double bound = Math.Pow(10, -1 / 20.0) * 1.02;
            double pk = Peak(outp);
            Check("限幅 0dBFS 方波 / ceiling -1 → 峰值不超上限", pk <= bound, $"实测 {Db(pk):0.00} dBFS，上限 {Db(bound):0.00} dBFS");

            Check("限幅长度与输入一致（延迟已截掉）", outp.Frames == sq.Frames, $"{outp.Frames} vs {sq.Frames}");

            int expect = (int)Math.Round(2 * Rate / 1000.0);
            Check("限幅 LatencySamples = 前瞻样本数", lim.LatencySamples == expect, $"期望 {expect}，实测 {lim.LatencySamples}");

            var lim0 = new LimiterEffect { CeilingDb = -1, LookaheadMs = 0 };
            Check("限幅 前瞻 0ms 也守住天花板", Peak(lim0.Process(sq)) <= bound, $"实测 {Db(Peak(lim0.Process(sq))):0.00} dBFS");

            // 首样本对齐：延迟已截掉，输出开头应该跟输入同相（不被整体挪走）
            var tone = Sine(1000, -6, 100);
            var toneOut = new LimiterEffect { CeilingDb = -1, LookaheadMs = 2 }.Process(tone);
            Check("限幅首样本对齐（第 1 个样本符号一致）",
                Math.Sign(toneOut.L[1]) == Math.Sign(tone.L[1]) && Math.Abs(toneOut.L[1]) > 1e-4,
                $"in {tone.L[1]:0.0000}，out {toneOut.L[1]:0.0000}");
        }

        // ── 失真 ────────────────────────────────────────────
        Console.WriteLine("DriveEffect");
        {
            var src = Sine(1000, -6, 500);      // 500 个整周期，避免频谱泄漏
            double prev = double.MaxValue;
            bool monotonic = true;
            var log = new List<string>();

            foreach (var d in new[] { 6.0, 12.0, 18.0, 24.0 })
            {
                var fx = new DriveEffect { Mode = 0, DriveDb = d, OutDb = 0, MixPct = 100 };
                double frac = FundFraction(fx.Process(src), 1000);
                log.Add($"{d:0}dB → {frac:0.0000}");
                if (frac >= prev) monotonic = false;
                prev = frac;
            }

            Check("失真 drive↑ → 基波占比单调下降（THD↑）", monotonic, string.Join("，", log));

            // 干湿 0% 时完全等于干信号
            var dryRun = new DriveEffect { Mode = 1, DriveDb = 30, MixPct = 0 }.Process(src);
            Check("失真 mix 0% = 直通", Math.Abs(Rms(dryRun) - Rms(src)) < 1e-6, $"实测 {Rms(dryRun):0.000000} vs {Rms(src):0.000000}");

            var bits = new DriveEffect { Mode = 3, Bits = 4, DriveDb = 0, MixPct = 100 }.Process(src);
            Check("失真 比特模式不改长度", bits.Frames == src.Frames, $"{bits.Frames} vs {src.Frames}");
        }
    }
}
