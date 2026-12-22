using System;
using System.Collections.Generic;
using NAudio.Wave;
using SoundVault.App.Services;

namespace SoundVault.App.Audio;

public enum TransientSensitivity
{
    Low = 0,
    Medium = 1,
    High = 2
}

/// <summary>
/// 波形音頭偵測與多段切點導覽（Hysteresis Onset Gate + Pre-Valley Contrast）：
/// - 支援既有 peaks 陣列（0ms 即時運算）、記憶體取樣陣列與檔案串流三種模式，三者共用同一套音頭狀態機。
/// - 僅在振幅真正自靜音／低谷明顯拔起且前次發聲已回落至低谷時才標記切點，大幅減少尾音與殘響波動誤切。
/// - 所有導覽與框選輔助皆為純函式，方便單元測試驗證。
/// </summary>
public static class TransientDetector
{
    public const double DefaultMinGapMs = 220.0;
    public const int MaxTransients = 256;
    private const double EnvelopeWindowMs = 10.0;
    private const double EnvelopeHopMs = 5.0;

    public static TransientSensitivity NormalizeSensitivity(int value) => value switch
    {
        0 => TransientSensitivity.Low,
        2 => TransientSensitivity.High,
        _ => TransientSensitivity.Medium
    };

    /// <summary>從波形縮圖 peaks 陣列即時偵測音頭切點（單位：毫秒）。</summary>
    public static double[] DetectFromPeaks(
        float[]? peaks,
        double durationMs,
        TransientSensitivity sensitivity = TransientSensitivity.Medium,
        double minGapMs = 0.0)
    {
        if (peaks is null || peaks.Length < 4 || durationMs < 100.0)
            return Array.Empty<double>();

        int n = peaks.Length;
        var env = new float[n];
        for (int i = 0; i < n; i++) env[i] = Math.Abs(peaks[i]);

        double hopMs = durationMs / n;
        return DetectOnsetsFromEnvelope(env, hopMs, sensitivity, minGapMs);
    }

    /// <summary>從交錯 float 取樣緩衝計算 5ms 步進混合包絡並偵測音頭切點（單位：毫秒）。</summary>
    public static double[] DetectFromSamples(
        float[] samples,
        int channels,
        int sampleRate,
        TransientSensitivity sensitivity = TransientSensitivity.Medium,
        double minGapMs = 0.0)
    {
        if (samples.Length == 0 || channels <= 0 || sampleRate <= 0)
            return Array.Empty<double>();

        int totalFrames = samples.Length / channels;
        if (totalFrames < 4) return Array.Empty<double>();

        int winFrames = Math.Max(1, (int)Math.Round(sampleRate * EnvelopeWindowMs / 1000.0));
        int hopFrames = Math.Max(1, (int)Math.Round(sampleRate * EnvelopeHopMs / 1000.0));
        if (totalFrames < hopFrames * 2) return Array.Empty<double>();

        int estBins = totalFrames / hopFrames + 2;
        var env = new List<float>(estBins);

        for (int start = 0; start < totalFrames; start += hopFrames)
        {
            int end = Math.Min(totalFrames, start + winFrames);
            int count = end - start;
            if (count <= 0) break;

            double sumSq = 0.0;
            float peak = 0f;
            for (int f = start; f < end; f++)
            {
                int baseIdx = f * channels;
                float frameAbs = 0f;
                for (int c = 0; c < channels; c++)
                {
                    float a = Math.Abs(samples[baseIdx + c]);
                    if (a > frameAbs) frameAbs = a;
                }
                if (frameAbs > peak) peak = frameAbs;
                sumSq += frameAbs * (double)frameAbs;
            }
            float rms = (float)Math.Sqrt(sumSq / count);
            env.Add(0.65f * rms + 0.35f * peak);
        }

        double hopMs = hopFrames * 1000.0 / sampleRate;
        return DetectOnsetsFromEnvelope(env, hopMs, sensitivity, minGapMs);
    }

    /// <summary>串流掃描音訊檔案並偵測音頭切點（不將整檔載入記憶體）。</summary>
    public static double[] DetectFromFile(
        string sourcePath,
        TransientSensitivity sensitivity = TransientSensitivity.Medium,
        double minGapMs = 0.0)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !System.IO.File.Exists(sourcePath))
            return Array.Empty<double>();

        if (AudioClip.IsManagedContainer(sourcePath))
            return DetectFromFileCore(sourcePath, sensitivity, minGapMs);

        lock (AudioClip.DecodeGate)
            return DetectFromFileCore(sourcePath, sensitivity, minGapMs);
    }

    private static double[] DetectFromFileCore(
        string sourcePath,
        TransientSensitivity sensitivity,
        double minGapMs)
    {
        try
        {
            using var reader = AudioClip.OpenReader(sourcePath, background: true);
            if (reader is null) return Array.Empty<double>();

            var sp = reader is ISampleProvider direct ? direct : reader.ToSampleProvider();
            int channels = sp.WaveFormat.Channels;
            int sampleRate = sp.WaveFormat.SampleRate;
            if (channels <= 0 || sampleRate <= 0) return Array.Empty<double>();

            int hopFrames = Math.Max(1, (int)Math.Round(sampleRate * EnvelopeHopMs / 1000.0));
            int bufSamples = hopFrames * channels;
            var buf = new float[bufSamples];
            var hopRms = new List<float>(512);
            var hopPeak = new List<float>(512);

            while (true)
            {
                int read = ReadExact(sp, buf, bufSamples);
                if (read < channels) break;

                int frames = read / channels;
                double sumSq = 0.0;
                float peak = 0f;
                for (int f = 0; f < frames; f++)
                {
                    int baseIdx = f * channels;
                    float frameAbs = 0f;
                    for (int c = 0; c < channels; c++)
                    {
                        float a = Math.Abs(buf[baseIdx + c]);
                        if (a > frameAbs) frameAbs = a;
                    }
                    if (frameAbs > peak) peak = frameAbs;
                    sumSq += frameAbs * (double)frameAbs;
                }
                hopRms.Add((float)Math.Sqrt(sumSq / frames));
                hopPeak.Add(peak);
            }

            if (hopRms.Count < 4) return Array.Empty<double>();

            var env = new List<float>(hopRms.Count);
            for (int i = 0; i < hopRms.Count; i++)
            {
                float rms = i + 1 < hopRms.Count
                    ? MathF.Sqrt(0.5f * (hopRms[i] * hopRms[i] + hopRms[i + 1] * hopRms[i + 1]))
                    : hopRms[i];
                float pk = i + 1 < hopPeak.Count
                    ? Math.Max(hopPeak[i], hopPeak[i + 1])
                    : hopPeak[i];
                env.Add(0.65f * rms + 0.35f * pk);
            }

            double hopMs = hopFrames * 1000.0 / sampleRate;
            return DetectOnsetsFromEnvelope(env, hopMs, sensitivity, minGapMs);
        }
        catch (Exception ex)
        {
            Log.Warn("瞬态", "偵測瞬態失敗：" + sourcePath, ex);
            return Array.Empty<double>();
        }
    }

    private static int ReadExact(ISampleProvider sp, float[] buf, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = sp.Read(buf, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>
    /// 遲滯音頭狀態機 + 前導低谷對比（供 peaks / samples / file 三條路徑共用）。
    /// </summary>
    private static double[] DetectOnsetsFromEnvelope(
        IReadOnlyList<float> env,
        double hopMs,
        TransientSensitivity sensitivity,
        double minGapMs)
    {
        int n = env.Count;
        if (n < 4 || hopMs <= 0) return Array.Empty<double>();

        float maxEnv = 0f;
        var sorted = new float[n];
        for (int i = 0; i < n; i++)
        {
            float v = env[i];
            sorted[i] = v;
            if (v > maxEnv) maxEnv = v;
        }
        if (maxEnv < 1e-4f) return Array.Empty<double>();

        Array.Sort(sorted);
        float p15 = sorted[Math.Clamp((int)(n * 0.15), 0, n - 1)];
        float noiseFloor = Math.Max(p15, maxEnv * 0.015f);

        var (ampRatio, rearmRatio, riseRatio, valleyMs, defaultGapMs) = sensitivity switch
        {
            TransientSensitivity.Low => (0.22f, 0.16f, 4.2f, 60.0, 300.0),
            TransientSensitivity.High => (0.07f, 0.40f, 2.2f, 20.0, 150.0),
            _ => (0.14f, 0.28f, 3.0f, 35.0, DefaultMinGapMs)
        };

        double effectiveGapMs = minGapMs > 0.0 ? minGapMs : defaultGapMs;
        float ampFloor = Math.Max(maxEnv * ampRatio, noiseFloor * 1.8f);
        int valleyFrames = hopMs >= 35.0 ? 1 : Math.Max(1, (int)Math.Round(valleyMs / hopMs));
        int preWin = Math.Max(2, (int)Math.Round(60.0 / hopMs));
        int postWin = Math.Max(2, (int)Math.Round(80.0 / hopMs));
        int backMax = Math.Max(1, (int)Math.Round(20.0 / hopMs));

        var kept = new List<double>();
        bool armed = true;
        float activePeak = 0f;
        int quietRun = 0;

        for (int i = 0; i < n; i++)
        {
            float cur = env[i];

            if (!armed)
            {
                if (cur > activePeak) activePeak = cur;
                float rearmThresh = Math.Max(noiseFloor * 1.4f, activePeak * rearmRatio);
                if (cur <= rearmThresh)
                {
                    quietRun++;
                    if (quietRun >= valleyFrames)
                    {
                        armed = true;
                        activePeak = 0f;
                        quietRun = 0;
                    }
                }
                else
                {
                    quietRun = 0;
                }
                continue;
            }

            if (cur < ampFloor) continue;

            // 前導低谷與起音後峰值
            float preMin;
            if (i == 0)
            {
                preMin = 0f;
            }
            else
            {
                int pStart = Math.Max(0, i - preWin);
                preMin = env[pStart];
                for (int k = pStart + 1; k < i; k++)
                    if (env[k] < preMin) preMin = env[k];
            }

            int postEnd = Math.Min(n - 1, i + postWin);
            float postPeak = cur;
            for (int k = i + 1; k <= postEnd; k++)
                if (env[k] > postPeak) postPeak = env[k];

            bool validContrast = postPeak >= ampFloor
                                 && postPeak >= (preMin + 1e-6f) * riseRatio
                                 && preMin <= postPeak * rearmRatio;
            if (!validContrast) continue;

            // 回溯至真正開始拉起的邊緣
            int onset = i;
            float edgeThresh = Math.Max(preMin * 1.5f, postPeak * 0.08f);
            int minIdx = Math.Max(0, i - backMax);
            for (int k = i - 1; k >= minIdx; k--)
            {
                if (env[k] <= edgeThresh) break;
                onset = k;
            }

            double onsetMs = onset * hopMs;
            if (kept.Count == 0 || onsetMs - kept[^1] >= effectiveGapMs)
            {
                kept.Add(onsetMs);
                if (kept.Count >= MaxTransients) break;
            }

            armed = false;
            activePeak = postPeak;
            quietRun = 0;
        }

        return kept.ToArray();
    }

    /// <summary>回傳目前位置前一個瞬態時間點（ms）；無則回傳 null。</summary>
    public static double? FindPrevious(IReadOnlyList<double> transientsMs, double currentMs, double epsilonMs = 15.0)
    {
        double cutoff = currentMs - Math.Max(0.0, epsilonMs);
        for (int i = transientsMs.Count - 1; i >= 0; i--)
        {
            if (transientsMs[i] < cutoff)
                return transientsMs[i];
        }
        return null;
    }

    /// <summary>回傳目前位置下一個瞬態時間點（ms）；無則回傳 null。</summary>
    public static double? FindNext(IReadOnlyList<double> transientsMs, double currentMs, double epsilonMs = 15.0)
    {
        double cutoff = currentMs + Math.Max(0.0, epsilonMs);
        for (int i = 0; i < transientsMs.Count; i++)
        {
            if (transientsMs[i] > cutoff)
                return transientsMs[i];
        }
        return null;
    }

    /// <summary>尋找包含指定時間點的瞬態區間（至少 ≥2 個切點）。</summary>
    public static (double StartMs, double EndMs)? FindSegmentAround(
        IReadOnlyList<double> transientsMs,
        double posMs,
        double durationMs)
    {
        if (transientsMs.Count < 2 || durationMs <= SliceRenderer.MinSliceMs)
            return null;

        int idx = -1;
        for (int i = 0; i < transientsMs.Count; i++)
        {
            if (transientsMs[i] <= posMs + 15.0) idx = i;
            else break;
        }

        double start, end;
        if (idx < 0)
        {
            start = 0.0;
            end = transientsMs[0];
            if (end - start < SliceRenderer.MinSliceMs)
            {
                start = transientsMs[0];
                end = transientsMs[1];
            }
        }
        else
        {
            start = transientsMs[idx];
            end = idx + 1 < transientsMs.Count ? transientsMs[idx + 1] : durationMs;
        }

        start = Math.Clamp(start, 0.0, durationMs);
        end = Math.Clamp(end, 0.0, durationMs);
        if (end - start < SliceRenderer.MinSliceMs)
            return null;

        return (start, end);
    }
}
