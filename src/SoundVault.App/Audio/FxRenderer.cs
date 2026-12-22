using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NAudio.Wave;
using SoundVault.App.Audio.Effects;

namespace SoundVault.App.Audio;

/// <summary>
/// 效果台渲染器：把一条 <see cref="EffectChain"/> 应用到某个音频文件，写出新 WAV。
/// 与"音频处理"页共用同一套 DSP（整段进、整段出），保证试听与导出结果一致。
/// </summary>
public static class FxRenderer
{
    /// <summary>读文件 → 双声道整段缓冲（单声道复制到 L/R，>2 声道只取前两路）。</summary>
    public static EffectBuffer Load(string path, double maxSeconds = 0, double startSeconds = 0)
    {
        var (samples, channels, rate) = Services.AudioProcess.ReadAll(path);

        int totalFrames = samples.Length / Math.Max(1, channels);
        int startFrame = (int)Math.Clamp(startSeconds * rate, 0, Math.Max(0, totalFrames - 1));

        int frames = totalFrames - startFrame;
        if (maxSeconds > 0)
            frames = Math.Min(frames, (int)(maxSeconds * rate));

        if (frames <= 0) frames = totalFrames;

        var l = new float[frames];
        var r = new float[frames];

        for (int i = 0; i < frames; i++)
        {
            int src = (startFrame + i) * channels;
            float lv = samples[src];
            float rv = channels > 1 ? samples[src + 1] : lv;
            l[i] = lv;
            r[i] = rv;
        }

        return new EffectBuffer(l, r, rate);
    }

    /// <summary>处理并写 24-bit WAV（与现有导出格式一致）。返回峰值与耗时。</summary>
    public static (double PeakDb, double Ms) RenderToFile(string source, EffectChain chain,
        string targetPath, double maxSeconds = 0, double startSeconds = 0)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var buf = Load(source, maxSeconds, startSeconds);
        chain.ResetAll();
        var outp = chain.Process(buf);
        var (peak, _) = Measure(outp);

        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var fmt = new WaveFormat(outp.SampleRate, 24, 2);
        using var writer = new WaveFileWriter(targetPath, fmt);

        int frames = outp.Frames;
        var bytes = new byte[frames * 2 * 3];
        int bi = 0;

        for (int i = 0; i < frames; i++)
        {
            bi = Write24(bytes, bi, outp.L[i]);
            bi = Write24(bytes, bi, outp.R[i]);
        }

        writer.Write(bytes, 0, bytes.Length);
        writer.Flush();

        sw.Stop();
        return (peak, sw.Elapsed.TotalMilliseconds);
    }

    /// <summary>峰值 dBFS 与 RMS dBFS。</summary>
    public static (double PeakDb, double RmsDb) Measure(EffectBuffer buf)
    {
        double peak = 0, sum = 0;
        int n = buf.Frames;

        for (int i = 0; i < n; i++)
        {
            double a = Math.Abs(buf.L[i]);
            double b = Math.Abs(buf.R[i]);
            if (a > peak) peak = a;
            if (b > peak) peak = b;
            sum += buf.L[i] * (double)buf.L[i] + buf.R[i] * (double)buf.R[i];
        }

        double rms = n > 0 ? Math.Sqrt(sum / (n * 2.0)) : 0;

        return (ToDb(peak), ToDb(rms));
    }

    public static double ToDb(double linear) => linear <= 1e-9 ? -120 : 20 * Math.Log10(linear);

    /// <summary>只跑链不写文件（试听缓存、统计、频谱都能用）。</summary>
    public static EffectBuffer Process(string source, EffectChain chain, double maxSeconds = 0, double startSeconds = 0)
    {
        var buf = Load(source, maxSeconds, startSeconds);
        chain.ResetAll();
        return chain.Process(buf);
    }

    /// <summary>把处理结果写进缓存目录，文件名带链签名（同参数直接复用）。</summary>
    public static string WriteCache(EffectBuffer buf, string cacheDir, string key)
    {
        Directory.CreateDirectory(cacheDir);
        var path = Path.Combine(cacheDir, key + ".wav");

        var fmt = new WaveFormat(buf.SampleRate, 24, 2);
        using var writer = new WaveFileWriter(path, fmt);

        int frames = buf.Frames;
        var bytes = new byte[frames * 2 * 3];
        int bi = 0;

        for (int i = 0; i < frames; i++)
        {
            bi = Write24(bytes, bi, buf.L[i]);
            bi = Write24(bytes, bi, buf.R[i]);
        }

        writer.Write(bytes, 0, bytes.Length);
        return path;
    }

    private static int Write24(byte[] bytes, int bi, float v)
    {
        if (v > 1f) v = 1f;
        if (v < -1f) v = -1f;

        int s24 = (int)Math.Round(v * 8388607f);
        bytes[bi++] = (byte)(s24 & 0xFF);
        bytes[bi++] = (byte)((s24 >> 8) & 0xFF);
        bytes[bi++] = (byte)((s24 >> 16) & 0xFF);
        return bi;
    }

    /// <summary>简单峰值统计（给电平表用，20 段）。</summary>
    public static float[] Peaks(EffectBuffer buf, int buckets = 20)
    {
        var peaks = new float[Math.Max(1, buckets)];
        int n = buf.Frames;
        if (n == 0) return peaks;

        int per = Math.Max(1, n / peaks.Length);

        for (int b = 0; b < peaks.Length; b++)
        {
            double p = 0;
            int from = b * per;
            int to = Math.Min(n, from + per);

            for (int i = from; i < to; i++)
            {
                double a = Math.Max(Math.Abs(buf.L[i]), Math.Abs(buf.R[i]));
                if (a > p) p = a;
            }

            peaks[b] = (float)p;
        }

        return peaks;
    }
}
