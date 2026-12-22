using System;
using System.Collections.Generic;
using System.Diagnostics;
using SoundVault.App.Audio.Effects;

namespace SoundVault.Tests;

/// <summary>
/// 空间/距离（SpaceEffect）与内置 IR（IrLibrary）的测试。
///
/// 这个项目的 minimal runner 用 top-level 语句，共享不了局部函数，
/// 所以这里带自己的计数器，由 Program.cs 调 Run() 之后把数字并进总数。
/// </summary>
internal static class FxSpaceTests
{
    public static int Pass { get; private set; }
    public static int Fail { get; private set; }
    public static List<string> Failures { get; } = new();

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok) { Pass++; Console.WriteLine($"  ✓ {name}"); }
        else { Fail++; Failures.Add(name + (detail is null ? "" : $"  ({detail})")); Console.WriteLine($"  ✗ {name}  {detail}"); }
    }

    // 固定种子 → 每次跑同样的素材
    private static EffectBuffer Noise(int rate, int frames, int seed)
    {
        var rnd = new Random(seed);
        var l = new float[frames];
        var r = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            l[i] = (float)(rnd.NextDouble() * 2 - 1) * 0.3f;
            r[i] = (float)(rnd.NextDouble() * 2 - 1) * 0.3f;
        }
        return new EffectBuffer(l, r, rate);
    }

    private static double MaxDiff(EffectBuffer a, EffectBuffer b)
    {
        double max = 0;
        int n = Math.Min(a.Frames, b.Frames);
        for (int i = 0; i < n; i++)
        {
            max = Math.Max(max, Math.Abs(a.L[i] - b.L[i]));
            max = Math.Max(max, Math.Abs(a.R[i] - b.R[i]));
        }
        return max;
    }

    private static double Energy(EffectBuffer b, int from)
    {
        double sum = 0;
        for (int i = Math.Max(0, from); i < b.Frames; i++)
            sum += (double)b.L[i] * b.L[i] + (double)b.R[i] * b.R[i];
        return sum;
    }

    public static void Run()
    {
        const int Rate = 48000;

        // ── IR 生成器 ────────────────────────────────────────
        Check("8 个环境", IrLibrary.Environments.Count == 8,
            string.Join(",", IrLibrary.Environments));

        var lengths = new List<int>();
        bool peakOk = true, lenOk = true, finite = true;

        foreach (var env in IrLibrary.Environments)
        {
            var ir = IrLibrary.Get(env);
            lengths.Add(ir.Length);

            double peak = 0;
            foreach (var v in ir)
            {
                if (float.IsNaN(v) || float.IsInfinity(v)) finite = false;
                peak = Math.Max(peak, Math.Abs(v));
            }

            // 归一化到 -6 dBFS ≈ 0.5012
            if (Math.Abs(peak - 0.5011872336272722) > 1e-3) peakOk = false;

            // 长度 0.6–3.5 s
            double sec = ir.Length / (double)IrLibrary.SampleRate;
            if (sec < 0.59 || sec > 3.51) lenOk = false;
        }

        Console.WriteLine($"    IR 长度：{string.Join(" / ", lengths)}");

        Check("IR 峰值归一化到 -6 dBFS", peakOk);
        Check("IR 长度在 0.6–3.5 s", lenOk);
        Check("IR 无 NaN/Inf", finite);
        Check("IR 采样率约定 48k", IrLibrary.SampleRate == 48000);

        // 确定性：同一环境两次取到的是同一份缓存，重新生成的也逐样本一致
        var irChurchA = IrLibrary.Get("教堂");
        var irChurchB = IrLibrary.Get("教堂");
        bool sameRef = ReferenceEquals(irChurchA, irChurchB);
        Check("同一环境命中缓存", sameRef);

        int nonZero = 0;
        foreach (var v in irChurchA) if (Math.Abs(v) > 1e-6) nonZero++;
        Check("教堂 IR 有实际能量", nonZero > irChurchA.Length / 10, $"非零 {nonZero}/{irChurchA.Length}");

        // 尾巴确实是衰减的：后半段能量明显小于前半段
        double e1 = 0, e2 = 0;
        for (int i = 0; i < irChurchA.Length / 2; i++) e1 += (double)irChurchA[i] * irChurchA[i];
        for (int i = irChurchA.Length / 2; i < irChurchA.Length; i++) e2 += (double)irChurchA[i] * irChurchA[i];
        Check("教堂 IR 后半段能量低于前半段", e2 < e1 * 0.5, $"前 {e1:0.###} 后 {e2:0.###}");

        // ── 干湿 0% → 逐样本等于输入 ─────────────────────────
        {
            var input = Noise(Rate, 4800, 7);

            var fx = new SpaceEffect
            {
                Env = 2, Mix = 0, Dist = 0, PredelayMs = 0,
                DampHz = 20000, HpHz = 0           // 两个滤波都关掉，纯直通
            };

            var outp = fx.Process(input);
            double diff = MaxDiff(outp, input);

            Check("干湿 0% 输出长度不变", outp.Frames == input.Frames, $"{outp.Frames} vs {input.Frames}");
            Check("干湿 0% 逐样本近似相等", diff < 1e-4, $"最大差 {diff:E3}");
        }

        // ── 卷积正确性：δ 激励 → 输出应正比于 IR ─────────────
        // 这条同时验证头段 512/1024 与尾段 8192/16384 两级分区的对齐
        {
            var irSmall = IrLibrary.Get("小房间");
            int n = irSmall.Length + 4000;

            var inp = new EffectBuffer(new float[n], new float[n], Rate);
            inp.L[0] = 1f;
            inp.R[0] = 1f;

            var fx = new SpaceEffect
            {
                Env = 1, Mix = 100, Dist = 0, PredelayMs = 0,
                DampHz = 20000, HpHz = 0
            };

            var outp = fx.Process(inp);

            // out[k] = IR[k] × 常数（那个常数是能量归一的 IrGain，不必知道具体值）
            double minR = double.MaxValue, maxR = double.MinValue;
            for (int k = 100; k < irSmall.Length; k += 997)
            {
                if (Math.Abs(irSmall[k]) < 1e-3) continue;
                double ratio = outp.L[k] / irSmall[k];
                minR = Math.Min(minR, ratio);
                maxR = Math.Max(maxR, ratio);
            }

            Check("卷积结果正比于 IR（两级分区对齐）",
                maxR > 0 && minR > 0 && maxR / minR < 1.02,
                $"比值 {minR:E4}–{maxR:E4}");

            double tailLeak = 0;
            for (int k = irSmall.Length + 200; k < n; k++)
                tailLeak = Math.Max(tailLeak, Math.Abs(outp.L[k]));
            Check("IR 结束后无残留", tailLeak < 1e-5, $"残留 {tailLeak:E3}");
        }

        // ── 干湿 100% → 尾巴有能量 ───────────────────────────
        {
            int frames = Rate * 2;              // 2 s：前 0.25 s 是一声噪声，后面全静音
            var inp = new EffectBuffer(new float[frames], new float[frames], Rate);
            var rnd = new Random(11);
            for (int i = 0; i < Rate / 4; i++)
            {
                inp.L[i] = (float)(rnd.NextDouble() * 2 - 1) * 0.5f;
                inp.R[i] = (float)(rnd.NextDouble() * 2 - 1) * 0.5f;
            }

            var fx = new SpaceEffect
            {
                Env = 4,                        // 教堂：3.5 s 尾巴
                Mix = 100, Dist = 0, PredelayMs = 8,
                DampHz = 12000, HpHz = 0
            };

            var outp = fx.Process(inp);

            int tailFrom = Rate / 2;            // 输入在 0.25 s 后就没声了，0.5 s 起算尾巴
            double inTail = Energy(inp, tailFrom);
            double outTail = Energy(outp, tailFrom);

            Check("干湿 100% 尾巴能量 > 输入尾巴能量",
                outTail > inTail && outTail > 1e-6,
                $"输入 {inTail:E3} / 输出 {outTail:E3}");

            Check("干湿 100% 长度不变", outp.Frames == frames);
        }

        // ── env=0 → 直通 ────────────────────────────────────
        {
            var input = Noise(Rate, 4000, 3);

            var fx = new SpaceEffect
            {
                Env = 0, Mix = 80, Dist = 20, PredelayMs = 60,
                DampHz = 2000, HpHz = 200
            };

            var outp = fx.Process(input);
            double diff = MaxDiff(outp, input);

            Check("环境=关 完全直通", diff == 0, $"最大差 {diff:E3}");
        }

        // ── 配方存档往返 ────────────────────────────────────
        {
            var fx = new SpaceEffect
            {
                Env = 6, Mix = 42, Dist = 12.5, PredelayMs = 33, DampHz = 4500, HpHz = 120
            };

            var item = fx.Save();
            var back = new SpaceEffect();
            back.Load(item);

            Check("Save/Load 往返",
                back.Env == 6 && Math.Abs(back.Mix - 42) < 1e-9 && Math.Abs(back.Dist - 12.5) < 1e-9 &&
                Math.Abs(back.PredelayMs - 33) < 1e-9 && Math.Abs(back.DampHz - 4500) < 1e-9 &&
                Math.Abs(back.HpHz - 120) < 1e-9,
                $"env={back.Env} mix={back.Mix} dist={back.Dist} pre={back.PredelayMs} damp={back.DampHz} hp={back.HpHz}");

            // 越界值要被夹回
            var bad = new EffectRecipeItem
            {
                Id = "space", Enabled = true,
                P = new Dictionary<string, string>
                {
                    ["env"] = "99", ["mix"] = "500", ["dist"] = "-3",
                    ["predelay"] = "999", ["damp"] = "1", ["hp"] = "9999"
                }
            };
            back.Load(bad);
            Check("Load 越界夹紧",
                back.Env == 8 && back.Mix == 100 && back.Dist == 0 &&
                back.PredelayMs == 120 && back.DampHz == 500 && back.HpHz == 400,
                $"env={back.Env} mix={back.Mix} dist={back.Dist} pre={back.PredelayMs} damp={back.DampHz} hp={back.HpHz}");
        }

        // ── 性能：8 s / 48 kHz / 立体声 ─────────────────────
        {
            int frames = Rate * 8;
            var input = Noise(Rate, frames, 5);

            var fx = new SpaceEffect
            {
                Env = 4,                        // 教堂（3.5 s IR）＝ 最坏情况
                Mix = 50, Dist = 3, PredelayMs = 15,
                DampHz = 8000, HpHz = 80
            };

            fx.Process(Noise(Rate, 1024, 9));   // 预热：IR 生成 + 频谱缓存 + FFT 计划

            var sw = Stopwatch.StartNew();
            var outp = fx.Process(input);
            sw.Stop();

            long ms = sw.ElapsedMilliseconds;
            Console.WriteLine($"    8 s / 48 kHz / 立体声（教堂 3.5 s IR）：{ms} ms");

            Check("8 秒立体声 Process 耗时 < 1500 ms", ms < 1500, $"{ms} ms");
            Check("8 秒输出长度不变", outp.Frames == frames, $"{outp.Frames}");
        }
    }
}
