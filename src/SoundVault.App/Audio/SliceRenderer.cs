using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using NAudio.Wave;
using SoundVault.App.Services;

namespace SoundVault.App.Audio;

/// <summary>
/// v1.0.4 地基（需求第二、三节、第七节第 1 步）：按 I/O 区间把一个音效渲染成独立的 WAV 文件。
///
/// 规则（写进文档的那几条）：
/// 1. **绝不修改原文件**，只读源、只写新文件；
/// 2. **不重采样**：保持源采样率与声道数，多声道原样保留；
/// 3. **输出 24-bit PCM WAV**：比 16-bit 保真，比 float 更被各家宿主接受；
/// 4. 首尾各加 5 ms 淡入淡出，避免切点爆音；选区短于 10 ms 时自动减半；
/// 5. 选区短于 <see cref="MinSliceMs"/> 毫秒直接拒绝，不产生空文件；
/// 6. 默认落在 <c>data\cache\slices</c>，按「原名 [mm:ss.cc-mm:ss.cc].wav」命名，可被清理。
/// </summary>
public static class SliceRenderer
{
    /// <summary>短于这个长度就不切了（避免 0 长度文件进宿主）。</summary>
    public const int MinSliceMs = 50;

    /// <summary>切点淡入淡出长度（毫秒）。</summary>
    public const int FadeMs = 5;

    /// <summary>切片默认落地目录。</summary>
    public static string SliceDir => Path.Combine(AppPaths.DataDir, "cache", "slices");

    public static string LastError { get; private set; } = "";

    /// <summary>按「原名 [0m01.20s-0m03.45s].wav」造名字。
    /// 注意：Windows 文件名不允许冒号，所以时间戳用 <c>0m01.20s</c> 这种写法，不要写成 00:01.20。</summary>
    public static string SliceFileName(string displayName, double startMs, double endMs)
    {
        var name = string.IsNullOrWhiteSpace(displayName) ? "slice" : displayName.Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        if (name.Length > 80) name = name[..80];
        return $"{name} [{Stamp(startMs)}-{Stamp(endMs)}].wav";
    }

    private static string Stamp(double ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return string.Format(CultureInfo.InvariantCulture, "{0}m{1:00}.{2:00}s",
            (int)t.TotalMinutes, t.Seconds, t.Milliseconds / 10);
    }

    /// <summary>
    /// 渲染切片。成功返回文件完整路径；失败抛异常，原因写进 <see cref="LastError"/>。
    /// </summary>
    /// <param name="targetPath">为空则落到 <see cref="SliceDir"/>，按区间自动命名。</param>
    public static string Render(string source, double startMs, double endMs,
                                string? targetPath = null, string? displayName = null)
    {
        LastError = "";
        string? tmpPath = null;
        try
        {
            if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
                throw new FileNotFoundException("源文件不存在（可能被移动或删除）", source);

            if (double.IsNaN(startMs) || double.IsNaN(endMs) || endMs <= startMs)
                throw new InvalidOperationException("选区无效：出点要在入点后面");

            if (endMs - startMs < MinSliceMs)
                throw new InvalidOperationException($"选区太短（{endMs - startMs:0} ms），至少要 {MinSliceMs} ms");

            string target = targetPath is { Length: > 0 }
                ? targetPath
                : Path.Combine(SliceDir, SliceFileName(displayName ?? Path.GetFileNameWithoutExtension(source), startMs, endMs));

            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            tmpPath = target + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";

            int rate = 0;
            int channels = 0;

            void RenderCore()
            {
                using var reader = AudioClip.OpenReader(source, background: true)
                    ?? throw new InvalidOperationException("打不开这个文件：" + AudioClip.LastError);

                var fmt = reader.WaveFormat;
                if (fmt.SampleRate <= 0 || fmt.Channels <= 0)
                    throw new InvalidOperationException("读不到音频格式");

                var sp = reader.ToSampleProvider();
                channels = sp.WaveFormat.Channels;
                rate = sp.WaveFormat.SampleRate;

                long startFrame = (long)Math.Round(startMs * rate / 1000.0);
                long endFrame = (long)Math.Round(endMs * rate / 1000.0);
                if (endFrame <= startFrame) endFrame = startFrame + 1;
                long totalFrames = endFrame - startFrame;

                int fadeFrames = Math.Min(FadeMs * rate / 1000, (int)(totalFrames / 2));

                var outFmt = new WaveFormat(rate, 24, channels);
                long skipped = 0;
                int chunk = 16384 - 16384 % Math.Max(1, channels);   // 必须是整帧，否则 NAudio 抛
                var buf = new float[chunk];
                var bytes = new byte[chunk * 3];

                using var writer = new WaveFileWriter(tmpPath, outFmt);
                // ① 快进到入点
                while (skipped < startFrame)
                {
                    int want = (int)Math.Min(chunk / channels, startFrame - skipped) * channels;
                    int n = sp.Read(buf, 0, want);
                    if (n <= 0) break;
                    skipped += n / channels;
                }

                // ② 逐块写，边写边做淡入淡出
                long done = 0;
                while (done < totalFrames)
                {
                    int framesWanted = (int)Math.Min(chunk / channels, totalFrames - done);
                    int n = sp.Read(buf, 0, framesWanted * channels);
                    if (n <= 0) break;

                    int frames = n / channels;
                    int bi = 0;
                    for (int f = 0; f < frames; f++)
                    {
                        float gain = 1f;
                        long at = done + f;
                        if (fadeFrames > 0)
                        {
                            if (at < fadeFrames) gain = (float)at / fadeFrames;
                            else if (at >= totalFrames - fadeFrames) gain = (float)(totalFrames - 1 - at) / fadeFrames;
                            if (gain < 0f) gain = 0f;
                        }

                        for (int c = 0; c < channels; c++)
                        {
                            float s = buf[f * channels + c] * gain;
                            if (s > 1f) s = 1f; else if (s < -1f) s = -1f;
                            int v = (int)Math.Round(s * 8388607f);
                            bytes[bi++] = (byte)(v & 0xFF);
                            bytes[bi++] = (byte)((v >> 8) & 0xFF);
                            bytes[bi++] = (byte)((v >> 16) & 0xFF);
                        }
                    }

                    writer.Write(bytes, 0, bi);
                    done += frames;
                }
            }

            if (AudioClip.IsManagedContainer(source))
                RenderCore();
            else
                lock (AudioClip.DecodeGate) RenderCore();

            File.Move(tmpPath, target, overwrite: true);
            tmpPath = null;

            Log.Action("切片", $"render ok {Path.GetFileName(target)}",
                null, $"src={Path.GetFileName(source)} from={startMs:0} to={endMs:0} rate={rate} ch={channels}");
            return target;
        }
        catch (Exception ex)
        {
            if (tmpPath is not null)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
            LastError = ex is FileNotFoundException or InvalidOperationException
                ? ex.Message
                : "切片失败：" + ex.Message;
            Log.Warn("切片", "render fail " + source, ex);
            throw;
        }
    }

    /// <summary>
    /// 清理旧切片：超过 <paramref name="maxAgeDays"/> 天的删掉；
    /// 剩下的若超过 <paramref name="keepMaxFiles"/> 个，从最旧的开始删。启动时调一次即可。
    /// </summary>
    public static int CleanupOldSlices(int maxAgeDays = 7, int keepMaxFiles = 200)
        => CleanupCacheDir(SliceDir, "*.wav", maxAgeDays, keepMaxFiles, "切片");

    /// <summary>通用快取目錄清理：移除逾期或超過數量上限的最舊檔案。</summary>
    public static int CleanupCacheDir(string dir, string pattern, int maxAgeDays = 7, int keepMaxFiles = 200, string tag = "缓存")
    {
        int removed = 0;
        try
        {
            if (!Directory.Exists(dir)) return 0;

            var files = new List<FileInfo>(new DirectoryInfo(dir).GetFiles(pattern));
            files.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));

            var cutoff = DateTime.UtcNow.AddDays(-maxAgeDays);
            foreach (var f in files)
            {
                if (f.LastWriteTimeUtc >= cutoff) continue;
                try { f.Delete(); removed++; } catch { }
            }

            var left = new List<FileInfo>(new DirectoryInfo(dir).GetFiles(pattern));
            left.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            int over = left.Count - keepMaxFiles;
            for (int i = 0; i < over && i < left.Count; i++)
            {
                try { left[i].Delete(); removed++; } catch { }
            }

            if (removed > 0) Log.Info(tag, $"清理旧缓存 {removed} 个（{Path.GetFileName(dir)}）");
        }
        catch (Exception ex)
        {
            Log.Warn(tag, "清理旧缓存失败", ex);
        }
        return removed;
    }
}
