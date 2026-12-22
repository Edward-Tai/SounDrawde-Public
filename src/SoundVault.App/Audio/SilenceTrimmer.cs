using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using NAudio.Wave;
using SoundVault.App.Services;

namespace SoundVault.App.Audio;

/// <summary>
/// 自動去頭尾靜音（Auto Trim Silence）：
/// - 絕不修改原檔，只讀來源並在需要時於快取目錄產出 24-bit PCM WAV。
/// - 預設偵測門檻 -50 dBFS，保留頭 5 ms pre-roll 與尾 30 ms post-roll 緩衝，避免切傷起音與自然尾音。
/// - 若整檔無明顯頭尾靜音（單端裁切不足 15 ms）或為純靜音，直接回傳原路徑且不寫檔。
/// </summary>
public static class SilenceTrimmer
{
    public const double DefaultThresholdDb = -50.0;
    public const double DefaultPreRollMs = 5.0;
    public const double DefaultPostRollMs = 30.0;
    public const double MinTrimDiffMs = 15.0;

    public readonly record struct TrimBounds(double StartMs, double EndMs, double TotalMs, bool HasTrim);

    public static double NormalizeThresholdDb(double db) =>
        double.IsFinite(db) ? Math.Clamp(db, -70.0, -20.0) : DefaultThresholdDb;

    /// <summary>從交錯 float 音訊緩衝偵測頭尾有效範圍。</summary>
    public static TrimBounds DetectBounds(
        float[] samples,
        int channels,
        int sampleRate,
        double thresholdDb = DefaultThresholdDb,
        double preRollMs = DefaultPreRollMs,
        double postRollMs = DefaultPostRollMs)
    {
        if (samples.Length == 0 || channels <= 0 || sampleRate <= 0)
            return new TrimBounds(0, 0, 0, false);

        int totalFrames = samples.Length / channels;
        if (totalFrames <= 0)
            return new TrimBounds(0, 0, 0, false);

        float thresh = (float)Math.Pow(10.0, NormalizeThresholdDb(thresholdDb) / 20.0);
        long firstActive = -1;
        long lastActive = -1;

        for (int f = 0; f < totalFrames; f++)
        {
            int baseIdx = f * channels;
            bool active = false;
            for (int c = 0; c < channels; c++)
            {
                if (Math.Abs(samples[baseIdx + c]) >= thresh)
                {
                    active = true;
                    break;
                }
            }
            if (!active) continue;
            if (firstActive < 0) firstActive = f;
            lastActive = f;
        }

        return FinalizeBounds(firstActive, lastActive, totalFrames, sampleRate, preRollMs, postRollMs);
    }

    /// <summary>串流掃描音訊檔案以偵測頭尾有效範圍（不將整檔載入記憶體）。</summary>
    public static TrimBounds DetectBounds(
        string sourcePath,
        double thresholdDb = DefaultThresholdDb,
        double preRollMs = DefaultPreRollMs,
        double postRollMs = DefaultPostRollMs)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return new TrimBounds(0, 0, 0, false);

        if (AudioClip.IsManagedContainer(sourcePath))
            return DetectBoundsFileCore(sourcePath, thresholdDb, preRollMs, postRollMs);

        lock (AudioClip.DecodeGate)
            return DetectBoundsFileCore(sourcePath, thresholdDb, preRollMs, postRollMs);
    }

    private static TrimBounds DetectBoundsFileCore(
        string sourcePath,
        double thresholdDb,
        double preRollMs,
        double postRollMs)
    {
        try
        {
            using var reader = AudioClip.OpenReader(sourcePath, background: true);
            if (reader is null) return new TrimBounds(0, 0, 0, false);

            var sp = reader is ISampleProvider direct ? direct : reader.ToSampleProvider();
            int channels = sp.WaveFormat.Channels;
            int sampleRate = sp.WaveFormat.SampleRate;
            if (channels <= 0 || sampleRate <= 0) return new TrimBounds(0, 0, 0, false);

            float thresh = (float)Math.Pow(10.0, NormalizeThresholdDb(thresholdDb) / 20.0);
            int chunk = 16384 - 16384 % Math.Max(1, channels);
            var buf = new float[chunk];

            long totalFrames = 0;
            long firstActive = -1;
            long lastActive = -1;

            while (true)
            {
                int n = sp.Read(buf, 0, chunk);
                if (n <= 0) break;

                int frames = n / channels;
                for (int f = 0; f < frames; f++)
                {
                    int baseIdx = f * channels;
                    bool active = false;
                    for (int c = 0; c < channels; c++)
                    {
                        if (Math.Abs(buf[baseIdx + c]) >= thresh)
                        {
                            active = true;
                            break;
                        }
                    }
                    if (!active) continue;
                    long frameIdx = totalFrames + f;
                    if (firstActive < 0) firstActive = frameIdx;
                    lastActive = frameIdx;
                }

                totalFrames += frames;
            }

            return FinalizeBounds(firstActive, lastActive, totalFrames, sampleRate, preRollMs, postRollMs);
        }
        catch (Exception ex)
        {
            Log.Warn("去静音", "偵測靜音失敗：" + sourcePath, ex);
            return new TrimBounds(0, 0, 0, false);
        }
    }

    private static TrimBounds FinalizeBounds(
        long firstActive,
        long lastActive,
        long totalFrames,
        int sampleRate,
        double preRollMs,
        double postRollMs)
    {
        if (totalFrames <= 0 || sampleRate <= 0)
            return new TrimBounds(0, 0, 0, false);

        double totalMs = totalFrames * 1000.0 / sampleRate;
        if (firstActive < 0 || lastActive < firstActive)
            return new TrimBounds(0, totalMs, totalMs, false);

        long preFrames = (long)Math.Round(Math.Max(0.0, preRollMs) * sampleRate / 1000.0);
        long postFrames = (long)Math.Round(Math.Max(0.0, postRollMs) * sampleRate / 1000.0);

        long startFrame = Math.Clamp(firstActive - preFrames, 0, totalFrames);
        long endFrame = Math.Clamp(lastActive + 1 + postFrames, startFrame, totalFrames);

        double startMs = startFrame * 1000.0 / sampleRate;
        double endMs = endFrame * 1000.0 / sampleRate;

        bool hasTrim = (startMs >= MinTrimDiffMs || (totalMs - endMs) >= MinTrimDiffMs)
                       && (endMs - startMs) >= SliceRenderer.MinSliceMs;

        return hasTrim
            ? new TrimBounds(startMs, endMs, totalMs, true)
            : new TrimBounds(0, totalMs, totalMs, false);
    }

    /// <summary>
    /// 偵測並將去除頭尾靜音的結果輸出至快取目錄（同來源與參數直接複用快取）。
    /// 若無明顯頭尾靜音，直接回傳原路徑且 Trimmed = false。
    /// </summary>
    public static (string OutputPath, bool Trimmed) TrimToCacheIfNeeded(
        string sourcePath,
        string cacheDir,
        double thresholdDb = DefaultThresholdDb,
        double preRollMs = DefaultPreRollMs,
        double postRollMs = DefaultPostRollMs,
        string? displayName = null)
    {
        double normDb = NormalizeThresholdDb(thresholdDb);
        var bounds = DetectBounds(sourcePath, normDb, preRollMs, postRollMs);
        if (!bounds.HasTrim) return (sourcePath, false);

        var fi = new FileInfo(sourcePath);
        if (!fi.Exists) return (sourcePath, false);

        string sig = ComputeCacheKey(sourcePath, fi.LastWriteTimeUtc.Ticks, fi.Length, normDb, preRollMs, postRollMs);
        string rawBase = string.IsNullOrWhiteSpace(displayName)
            ? Path.GetFileNameWithoutExtension(sourcePath)
            : displayName.Trim();
        string safeBase = SanitizeFileName(rawBase);
        if (safeBase.Length > 70) safeBase = safeBase[..70];

        Directory.CreateDirectory(cacheDir);
        string outPath = Path.Combine(cacheDir, $"{safeBase}_trim_{sig}.wav");

        if (File.Exists(outPath))
        {
            try
            {
                if (new FileInfo(outPath).Length > 44) return (outPath, true);
            }
            catch { }
        }

        string tmpPath = outPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            SliceRenderer.Render(sourcePath, bounds.StartMs, bounds.EndMs, tmpPath, rawBase);
            File.Move(tmpPath, outPath, overwrite: true);
            Log.Action("去静音", $"trim ok {Path.GetFileName(outPath)}", null,
                $"from={bounds.StartMs:0.0} to={bounds.EndMs:0.0} total={bounds.TotalMs:0.0} thresh={normDb:0.#}dB");
            return (outPath, true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    private static string ComputeCacheKey(
        string sourcePath,
        long mtimeTicks,
        long sizeBytes,
        double thresholdDb,
        double preRollMs,
        double postRollMs)
    {
        string raw = string.Format(
            CultureInfo.InvariantCulture,
            "{0}|{1}|{2}|{3:0.##}|{4:0.##}|{5:0.##}",
            sourcePath.ToLowerInvariant(),
            mtimeTicks,
            sizeBytes,
            thresholdDb,
            preRollMs,
            postRollMs);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant();
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "audio";
        var sb = new StringBuilder(name.Length);
        var bad = Path.GetInvalidFileNameChars();
        foreach (char c in name)
            sb.Append(Array.IndexOf(bad, c) >= 0 ? '_' : c);
        return sb.Length == 0 ? "audio" : sb.ToString();
    }
}
