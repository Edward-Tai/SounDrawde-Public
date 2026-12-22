using System;
using System.Collections.Generic;
using System.IO;
using NAudio.Wave;
using SoundVault.App.Audio;

namespace SoundVault.App.Services;

/// <summary>一条处理链的参数（v1.0.4.3 · 需求 4.4）。</summary>
public sealed class ProcessChain
{
    /// <summary>变调（半音，可小数）。内部用 2^(n/12)。</summary>
    public double PitchSemitones { get; set; }

    /// <summary>变速倍率（1 = 原速；2 = 快一倍，音高不变）。</summary>
    public double Speed { get; set; } = 1.0;

    /// <summary>高通截止频率（Hz，0 = 关）。</summary>
    public double HighPassHz { get; set; }

    /// <summary>低通截止频率（Hz，0 = 关）。</summary>
    public double LowPassHz { get; set; }

    public bool Mono { get; set; }
    public bool Reverse { get; set; }

    public bool IsIdentity =>
        Math.Abs(PitchSemitones) < 0.001 && Math.Abs(Speed - 1) < 0.001 &&
        HighPassHz <= 0 && LowPassHz <= 0 && !Mono && !Reverse;

    /// <summary>文件名后缀，如 `_p+2.00st_s1.50x_hp80`。</summary>
    public string Suffix()
    {
        var parts = new List<string>();
        if (Math.Abs(PitchSemitones) > 0.001) parts.Add($"p{(PitchSemitones >= 0 ? "+" : "")}{PitchSemitones:0.##}st");
        if (Math.Abs(Speed - 1) > 0.001) parts.Add($"s{Speed:0.##}x");
        if (HighPassHz > 0) parts.Add($"hp{HighPassHz:0}");
        if (LowPassHz > 0) parts.Add($"lp{LowPassHz:0}");
        if (Mono) parts.Add("mono");
        if (Reverse) parts.Add("rev");
        return parts.Count == 0 ? "" : "_" + string.Join("_", parts);
    }
}

/// <summary>
/// 离线音频处理（需求 4.4）：变调 / 变速 / 高通 / 低通 / 单声道 / 倒放。
/// 全部在手算的 float 缓冲上做，**不覆盖原文件**，导出新 WAV。
///
/// 变调：WSOLA 先按 2^(n/12) 拉长，再按同比例重采样（时长不变、音高变），
/// 这样不会像"频移"那样把所有频率加法平移导致不谐和。
/// 变速：只做 WSOLA 时间伸缩，音高不变。
/// 滤波：RBJ biquad（Q=0.707）。
/// </summary>
public static class AudioProcess
{
    public const int MaxSeconds = 600;      // 单条最长 10 分钟，防内存炸

    // ── 读 ──────────────────────────────────────────────────
    public static (float[] Samples, int Channels, int Rate) ReadAll(string path)
    {
        using var reader = AudioClip.OpenReader(path, background: true)
            ?? throw new InvalidOperationException("打不开这个文件：" + AudioClip.LastError);

        var sp = reader.ToSampleProvider();
        int ch = sp.WaveFormat.Channels;
        int rate = sp.WaveFormat.SampleRate;
        if (ch <= 0 || rate <= 0) throw new InvalidOperationException("读不到音频格式");

        var list = new List<float>(rate * ch * 4);
        var buf = new float[8192 * ch];
        long frames = 0;
        long limit = (long)rate * MaxSeconds;

        while (frames < limit)
        {
            int n = sp.Read(buf, 0, buf.Length);
            if (n <= 0) break;
            for (int i = 0; i < n; i++) list.Add(buf[i]);
            frames += n / ch;
        }

        return (list.ToArray(), ch, rate);
    }

    // ── 跑整条链 ────────────────────────────────────────────
    public static float[] Run(float[] src, int channels, int rate, ProcessChain chain, out int outChannels)
    {
        var s = src;
        int ch = channels;

        if (chain.Mono && ch > 1) { s = ToMono(s, ch); ch = 1; }
        if (chain.HighPassHz > 0) s = Biquad(s, ch, rate, chain.HighPassHz, highPass: true);
        if (chain.LowPassHz > 0) s = Biquad(s, ch, rate, chain.LowPassHz, highPass: false);

        if (Math.Abs(chain.PitchSemitones) > 0.001)
        {
            double r = Math.Pow(2, chain.PitchSemitones / 12.0);
            s = Wsola(s, ch, rate, r);          // 先拉长 r 倍
            s = Resample(s, ch, r);             // 再按 r 重采样 → 时长回原、音高变了
        }

        if (Math.Abs(chain.Speed - 1) > 0.001)
            s = Wsola(s, ch, rate, 1.0 / chain.Speed);

        if (chain.Reverse) s = ReverseFrames(s, ch);

        outChannels = ch;
        return s;
    }

    // ── 导出 ────────────────────────────────────────────────
    public static string RenderToFile(string source, ProcessChain chain, string targetPath)
    {
        var (samples, ch, rate) = ReadAll(source);
        int outCh;
        var outp = Run(samples, ch, rate, chain, out outCh);

        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var fmt = new WaveFormat(rate, 24, outCh);
        using var writer = new WaveFileWriter(targetPath, fmt);

        int frames = outp.Length / Math.Max(1, outCh);
        var bytes = new byte[frames * outCh * 3];
        int bi = 0;

        for (int i = 0; i < outp.Length; i++)
        {
            float v = outp[i];
            if (v > 1f) v = 1f;
            if (v < -1f) v = -1f;

            int s24 = (int)Math.Round(v * 8388607f);
            bytes[bi++] = (byte)(s24 & 0xFF);
            bytes[bi++] = (byte)((s24 >> 8) & 0xFF);
            bytes[bi++] = (byte)((s24 >> 16) & 0xFF);
        }

        writer.Write(bytes, 0, bytes.Length);
        return targetPath;
    }

    // ── 内部：声道 ──────────────────────────────────────────
    private static int Frames(float[] s, int ch) => s.Length / Math.Max(1, ch);

    internal static float[] ToMono(float[] src, int ch)
    {
        int frames = Frames(src, ch);
        var dst = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            float sum = 0;
            for (int c = 0; c < ch; c++) sum += src[i * ch + c];
            dst[i] = sum / ch;
        }
        return dst;
    }

    internal static float[] ReverseFrames(float[] src, int ch)
    {
        int frames = Frames(src, ch);
        var dst = new float[src.Length];
        for (int i = 0; i < frames; i++)
            for (int c = 0; c < ch; c++)
                dst[i * ch + c] = src[(frames - 1 - i) * ch + c];
        return dst;
    }

    // ── 内部：biquad（RBJ）──────────────────────────────────
    internal static float[] Biquad(float[] src, int ch, int rate, double freq, bool highPass)
    {
        int frames = Frames(src, ch);
        var dst = new float[src.Length];

        double nyq = rate / 2.0;
        double f = Math.Clamp(freq, 10, nyq * 0.98);
        double w0 = 2 * Math.PI * f / rate;
        double cos = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2 * 0.7071);

        double b0, b1, b2, a0, a1, a2;

        if (highPass)
        {
            b0 = (1 + cos) / 2; b1 = -(1 + cos); b2 = (1 + cos) / 2;
        }
        else
        {
            b0 = (1 - cos) / 2; b1 = 1 - cos; b2 = (1 - cos) / 2;
        }

        a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha;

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

    // ── 内部：线性重采样 ────────────────────────────────────
    internal static float[] Resample(float[] src, int ch, double factor)
    {
        int inFrames = Frames(src, ch);
        int outFrames = Math.Max(1, (int)Math.Round(inFrames / factor));
        var dst = new float[outFrames * ch];

        for (int i = 0; i < outFrames; i++)
        {
            double pos = i * factor;
            int i0 = (int)pos;
            double frac = pos - i0;
            int i1 = Math.Min(inFrames - 1, i0 + 1);
            if (i0 >= inFrames) i0 = inFrames - 1;

            for (int c = 0; c < ch; c++)
            {
                float a = src[i0 * ch + c];
                float b = src[i1 * ch + c];
                dst[i * ch + c] = (float)(a + (b - a) * frac);
            }
        }

        return dst;
    }

    // ── 内部：WSOLA 时间伸缩 ────────────────────────────────
    /// <summary>
    /// timeScale = 输出时长 / 输入时长。0.5 = 快一倍，2 = 慢一倍。音高不变。
    /// 40ms 帧、50% 重叠、±10ms 搜索窗，找最相似的接缝再加窗叠加。
    /// </summary>
    internal static float[] Wsola(float[] src, int ch, int rate, double timeScale)
    {
        int inFrames = Frames(src, ch);
        if (inFrames <= 0) return src;

        int frame = Math.Max(256, (int)(rate * 0.04));
        if (frame % 2 != 0) frame++;
        int hop = frame / 2;
        int search = Math.Max(64, (int)(rate * 0.01));

        int outFrames = Math.Max(frame, (int)Math.Round(inFrames * timeScale));
        var dst = new float[outFrames * ch];
        var win = new float[frame];
        for (int i = 0; i < frame; i++) win[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / frame));

        double analysisHop = hop / timeScale;
        double inPos = 0;

        for (int outPos = 0; outPos < outFrames; outPos += hop)
        {
            int basePos = (int)Math.Round(inPos);

            int start = basePos;
            if (outPos > 0)
                start = FindBestStart(src, ch, basePos, search, Math.Min(hop, inFrames - basePos));

            if (start < 0) start = 0;
            if (start >= inFrames) break;

            for (int i = 0; i < frame; i++)
            {
                int o = outPos + i;
                if (o >= outFrames) break;

                int si = start + i;
                if (si >= inFrames) break;

                float w = win[i];
                for (int c = 0; c < ch; c++) dst[o * ch + c] += src[si * ch + c] * w;
            }

            inPos += analysisHop;
        }

        // Hann 在 50% 重叠下叠加和为 1，不需要再归一化；保险起见做一次峰值检查
        for (int i = 0; i < dst.Length; i++)
            if (float.IsNaN(dst[i]) || float.IsInfinity(dst[i])) dst[i] = 0;

        return dst;
    }

    /// <summary>在 base±search 里找与"上一个块尾部"最相似的起点。</summary>
    private static int FindBestStart(float[] src, int ch, int basePos, int search, int len)
    {
        int inFrames = Frames(src, ch);
        int best = Math.Clamp(basePos, 0, Math.Max(0, inFrames - 1));
        if (len <= 0) return best;

        int expect = basePos;               // 期望接缝位置（理想连续）
        double bestScore = double.MinValue;

        int from = Math.Max(0, basePos - search);
        int to = Math.Min(inFrames - len, basePos + search);
        if (to < from) return best;

        for (int cand = from; cand <= to; cand += 8)   // 8 采样步进，够用且快
        {
            double score = 0;
            int step = Math.Max(1, len / 64);            // 只比 64 个点

            for (int k = 0; k < len; k += step)
            {
                int a = expect + k;
                int b = cand + k;
                if (a >= inFrames || b >= inFrames) break;
                for (int c = 0; c < ch; c++)
                    score += src[a * ch + c] * (double)src[b * ch + c];
            }

            if (score > bestScore) { bestScore = score; best = cand; }
        }

        return best;
    }
}


