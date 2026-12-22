using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NAudio.Wave;

namespace SoundVault.App.Audio;

/// <summary>雙聲道峰值資料（左右各一組 0..1 正規化振幅）。</summary>
public sealed record StereoPeakData(float[] Left, float[] Right);

/// <summary>
/// 供下方播放區使用的雙聲道峰值計算器（清單區仍維持單聲道預覽峰值不變）。
/// - 支援純記憶體樣本計算（便於單元測試）；
/// - 檔案端採串流分桶讀取，避免將整檔載入記憶體；
/// - 非純受管容器嚴格受 <see cref="AudioClip.DecodeGate"/> 保護，防止 ACM 多執行緒崩潰。
/// </summary>
public static class StereoPeaks
{
    private const int CacheCapacity = 16;
    private static readonly object CacheGate = new();
    private static readonly LinkedList<string> CacheOrder = new();
    private static readonly Dictionary<string, (StereoPeakData Data, LinkedListNode<string> Node)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>由交錯式浮點樣本計算左右聲道峰值；單聲道或無效資料回傳 null。</summary>
    public static StereoPeakData? ComputeFromSamples(float[] interleaved, int channels, int points = 1024)
    {
        if (interleaved is null || interleaved.Length == 0 || channels < 2 || points <= 0)
            return null;

        float[] stereo = interleaved;
        int ch = channels;
        if (ch > 2)
        {
            stereo = Downmix.ToStereo(interleaved, ch, 0);
            ch = 2;
        }

        int frameCount = stereo.Length / ch;
        if (frameCount <= 0) return null;

        int n = Math.Min(points, Math.Max(8, frameCount));
        var left = new float[n];
        var right = new float[n];

        for (int i = 0; i < n; i++)
        {
            int f0 = (int)((long)i * frameCount / n);
            int f1 = Math.Max(f0 + 1, (int)((long)(i + 1) * frameCount / n));
            if (f1 > frameCount) f1 = frameCount;

            float ml = 0f, mr = 0f;
            for (int f = f0; f < f1; f++)
            {
                int idx = f * 2;
                float al = Math.Abs(stereo[idx]);
                float ar = Math.Abs(stereo[idx + 1]);
                if (al > ml) ml = al;
                if (ar > mr) mr = ar;
            }
            left[i] = Math.Clamp(ml, 0f, 1f);
            right[i] = Math.Clamp(mr, 0f, 1f);
        }

        return new StereoPeakData(left, right);
    }

    /// <summary>從音檔串流計算左右雙聲道峰值（含 16 筆記憶體 LRU 快取與取消支援）。</summary>
    public static StereoPeakData? TryComputeFromFile(string path, int points = 1024, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || points <= 0 || ct.IsCancellationRequested)
            return null;

        FileInfo fi;
        try
        {
            fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= 0) return null;
        }
        catch { return null; }

        string cacheKey = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{points}";
        if (TryGetCache(cacheKey, out var cached))
            return cached;

        StereoPeakData? result;
        if (AudioClip.IsManagedContainer(path))
            result = ComputeFileCore(path, points, ct);
        else
        {
            lock (AudioClip.DecodeGate)
                result = ComputeFileCore(path, points, ct);
        }

        if (result is not null && !ct.IsCancellationRequested)
            SetCache(cacheKey, result);

        return result;
    }

    private static StereoPeakData? ComputeFileCore(string path, int points, CancellationToken ct)
    {
        try
        {
            using var reader = AudioClip.OpenReader(path, background: true);
            if (reader is null) return null;

            var wf = reader.WaveFormat;
            int channels = wf.Channels;
            if (channels < 2) return null;

            var sp = reader is ISampleProvider direct ? direct : reader.ToSampleProvider();
            int bytesPerFrame = Math.Max(1, wf.BlockAlign);
            long estFrames = reader.Length > 0 && bytesPerFrame > 0 ? reader.Length / bytesPerFrame : 0;

            int chunkFloats = 16384 - 16384 % channels;
            if (chunkFloats <= 0) chunkFloats = channels * 1024;
            var buf = new float[chunkFloats];

            // 若可預估總幀數且夠長，直接串流分桶填滿 L/R，零大陣列配置
            if (estFrames >= points)
            {
                var left = new float[points];
                var right = new float[points];
                long frameIdx = 0;
                int n;
                while ((n = sp.Read(buf, 0, chunkFloats)) > 0)
                {
                    if (ct.IsCancellationRequested) return null;
                    int framesRead = n / channels;
                    if (channels == 2)
                    {
                        for (int f = 0; f < framesRead; f++)
                        {
                            int bucket = (int)Math.Min(points - 1, (frameIdx + f) * points / estFrames);
                            float al = Math.Abs(buf[f * 2]);
                            float ar = Math.Abs(buf[f * 2 + 1]);
                            if (al > left[bucket]) left[bucket] = al;
                            if (ar > right[bucket]) right[bucket] = ar;
                        }
                    }
                    else
                    {
                        // >2 聲道直接按左右對稱粗混至 L/R，避免爆記憶體
                        for (int f = 0; f < framesRead; f++)
                        {
                            int bucket = (int)Math.Min(points - 1, (frameIdx + f) * points / estFrames);
                            int baseIdx = f * channels;
                            float l = buf[baseIdx];
                            float r = buf[baseIdx + 1];
                            if (channels >= 3)
                            {
                                float c = buf[baseIdx + 2] * 0.7071f;
                                l += c;
                                r += c;
                            }
                            for (int ch = 3; ch < channels; ch++)
                            {
                                float v = buf[baseIdx + ch] * 0.5f;
                                if ((ch & 1) == 0) l += v;
                                else r += v;
                            }
                            float al = Math.Abs(l);
                            float ar = Math.Abs(r);
                            if (al > left[bucket]) left[bucket] = al;
                            if (ar > right[bucket]) right[bucket] = ar;
                        }
                    }
                    frameIdx += framesRead;
                }

                if (frameIdx <= 0) return null;
                for (int i = 0; i < points; i++)
                {
                    if (left[i] > 1f) left[i] = 1f;
                    if (right[i] > 1f) right[i] = 1f;
                }
                return new StereoPeakData(left, right);
            }

            // 長度未知或極短音檔：收集有限樣本（上限 8M float）後走純函式計算
            var all = new List<float>(Math.Min(1 << 18, Math.Max(4096, (int)(estFrames * channels))));
            int read;
            while ((read = sp.Read(buf, 0, chunkFloats)) > 0)
            {
                if (ct.IsCancellationRequested) return null;
                for (int i = 0; i < read; i++) all.Add(buf[i]);
                if (all.Count >= 8_000_000) break;
            }
            if (all.Count == 0) return null;
            return ComputeFromSamples(all.ToArray(), channels, points);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryGetCache(string key, out StereoPeakData? data)
    {
        lock (CacheGate)
        {
            if (Cache.TryGetValue(key, out var entry))
            {
                CacheOrder.Remove(entry.Node);
                CacheOrder.AddFirst(entry.Node);
                data = entry.Data;
                return true;
            }
        }
        data = null;
        return false;
    }

    private static void SetCache(string key, StereoPeakData data)
    {
        lock (CacheGate)
        {
            if (Cache.TryGetValue(key, out var existing))
            {
                CacheOrder.Remove(existing.Node);
                CacheOrder.AddFirst(existing.Node);
                Cache[key] = (data, existing.Node);
                return;
            }

            var node = CacheOrder.AddFirst(key);
            Cache[key] = (data, node);

            while (Cache.Count > CacheCapacity && CacheOrder.Last is { } last)
            {
                CacheOrder.RemoveLast();
                Cache.Remove(last.Value);
            }
        }
    }
}
