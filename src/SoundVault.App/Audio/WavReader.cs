using System.IO;
using NAudio.Wave;

namespace SoundVault.App.Audio;

public sealed class WavInfo
{
    public int FormatTag { get; init; }
    public int Channels { get; init; }
    public int SampleRate { get; init; }
    public int Bits { get; init; }
    public int ChannelMask { get; init; }
    public int BlockAlign { get; init; }
    public int SamplesPerBlock { get; init; }
    public long FactSampleLength { get; init; }
    public long DataOffset { get; init; }
    public long DataLength { get; init; }

    public bool IsFloat => FormatTag == 3;
    public bool IsPcmOrFloat => FormatTag is 1 or 3;
    public bool IsAdpcm => FormatTag is 0x0002 or 0x0011;

    /// <summary>計算總取樣幀數（同時支援未壓縮 PCM/Float 與 4-bit MS/IMA ADPCM）。</summary>
    public long ComputeTotalFrames()
    {
        if (IsPcmOrFloat)
        {
            int bytesPerSample = Bits / 8;
            if (Channels <= 0 || bytesPerSample <= 0 || DataLength <= 0) return 0;
            return DataLength / (bytesPerSample * Channels);
        }

        if (IsAdpcm)
        {
            if (Channels <= 0 || BlockAlign <= 0 || DataLength <= 0) return 0;
            int spb = SamplesPerBlock > 0
                ? SamplesPerBlock
                : (FormatTag == 0x0002
                    ? ((BlockAlign - 7 * Channels) * 2) / Channels + 2
                    : ((BlockAlign - 4 * Channels) * 2) / Channels + 1);
            if (spb <= 0) return 0;

            long blockFrames = AdpcmWavReader.ComputeBlockFrames(FormatTag, Channels, BlockAlign, spb, DataLength);
            return FactSampleLength > 0 && FactSampleLength <= blockFrames ? FactSampleLength : blockFrames;
        }

        return FactSampleLength > 0 ? FactSampleLength : 0;
    }

    public double DurationMs
    {
        get
        {
            if (SampleRate <= 0 || Channels <= 0) return 0;
            long frames = ComputeTotalFrames();
            if (frames <= 0) return 0;
            return frames * 1000.0 / SampleRate;
        }
    }

    public string Describe()
    {
        string sr = SampleRate % 1000 == 0 ? $"{SampleRate / 1000}k" : $"{SampleRate / 1000.0:0.#}k";
        return $"{sr} · {Bits}bit · {Channels}ch";
    }
}

public static class WavReader
{
    public static WavInfo? TryRead(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);
            if (fs.Length < 44) return null;
            if (new string(br.ReadChars(4)) != "RIFF") return null;
            br.ReadInt32();
            if (new string(br.ReadChars(4)) != "WAVE") return null;

            int fmt = 0, channels = 0, sr = 0, bits = 0, mask = 0, blockAlign = 0, samplesPerBlock = 0;
            long dataOffset = 0, dataLength = 0, factSamples = 0;

            while (fs.Position + 8 <= fs.Length)
            {
                string id = new string(br.ReadChars(4));
                int size = br.ReadInt32();
                if (size < 0) break;
                long dataStart = fs.Position;
                long chunkEnd = dataStart + size + (size & 1);

                if (id == "fmt ")
                {
                    fmt = br.ReadInt16() & 0xFFFF;   // 0xFFFE 必须按无符号读，否则被符号扩展成 -2，Extensible 分支永远进不去
                    channels = br.ReadInt16();
                    sr = br.ReadInt32();
                    br.ReadInt32();                  // byte rate
                    blockAlign = br.ReadUInt16();    // block align
                    bits = br.ReadInt16();

                    if (fmt == 0xFFFE && size >= 40)   // WAVE_FORMAT_EXTENSIBLE
                    {
                        br.ReadInt16();      // cbSize
                        br.ReadInt16();      // valid bits
                        mask = br.ReadInt32();   // channel mask
                        fmt = br.ReadInt16() & 0xFFFF;   // 0xFFFE 必须按无符号读，否则被符号扩展成 -2，Extensible 分支永远进不去 // 子格式前两字节即真实 format tag
                    }
                    else if (fmt is 0x0002 or 0x0011 && size >= 20)
                    {
                        int cbSize = br.ReadUInt16();
                        if (cbSize >= 2)
                            samplesPerBlock = br.ReadUInt16();
                    }
                }
                else if (id == "fact" && size >= 4)
                {
                    factSamples = br.ReadUInt32();
                }
                else if (id == "data")
                {
                    dataOffset = dataStart;
                    dataLength = size;
                    // 未壓縮 PCM/Float 不需 fact，找到 data 即可提前結束以維持掃描效能；壓縮格式若尚未見到 fact 才繼續往後讀
                    if (fmt is 1 or 3 || factSamples > 0) break;
                }

                if (chunkEnd > fs.Length || chunkEnd < dataStart) break;
                fs.Position = chunkEnd;
            }

            if (channels <= 0 || sr <= 0 || bits <= 0 || dataLength <= 0) return null;

            return new WavInfo
            {
                FormatTag = fmt, Channels = channels, SampleRate = sr, Bits = bits, ChannelMask = mask,
                BlockAlign = blockAlign, SamplesPerBlock = samplesPerBlock, FactSampleLength = factSamples,
                DataOffset = dataOffset, DataLength = dataLength
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 从任意 WaveStream 算 512 根量化峰值（给 AIFF 这类非 RIFF 容器用）。
    /// 整段读一遍，和 WAV 路径的成本一致；将来做两阶段索引时会改成后台补算。
    /// </summary>
    public static byte[]? ComputePeaksFromReader(WaveStream reader, int points = PeakPoints)
    {
        try
        {
            var sp = reader.ToSampleProvider();
            int channels = sp.WaveFormat.Channels;
            if (channels <= 0) return null;

            long totalFrames = reader.Length / Math.Max(1, reader.WaveFormat.BlockAlign);
            if (totalFrames <= 0) totalFrames = 1;

            int n = (int)Math.Min(points, Math.Max(8, totalFrames));
            var max = new float[n];

            var buf = new float[16384];
            long frame = 0;
            int read;
            while ((read = sp.Read(buf, 0, buf.Length)) > 0)
            {
                int frames = read / channels;
                for (int f = 0; f < frames; f++)
                {
                    long pi = (frame + f) * n / totalFrames;
                    if (pi >= n) pi = n - 1;
                    float m = max[pi];
                    for (int c = 0; c < channels; c++)
                    {
                        float v = Math.Abs(buf[f * channels + c]);
                        if (v > m) m = v;
                    }
                    max[pi] = m;
                }
                frame += frames;
            }

            var outBytes = new byte[n];
            for (int i = 0; i < n; i++)
            {
                float v = Math.Clamp(max[i], 0f, 1f);
                outBytes[i] = (byte)(v * 255);
            }
            return outBytes;
        }
        catch
        {
            return null;
        }
    }
    /// <summary>波形柱数：索引里统一存 512 根，画的时候按像素宽度降采样。</summary>
    public const int PeakPoints = 512;

    public static float[]? ComputePeaks(string path, WavInfo info, int maxPoints = PeakPoints)
    {
        var q = ComputePeaksQuantized(path, info, maxPoints);
        return q is null ? null : QuantizedToFloats(q);
    }

    /// <summary>
    /// 流式算峰值（分块读，不受文件大小限制），返回 0–255 的量化值，便于直接存进 SQLite BLOB。
    /// 每根柱子取该段内所有采样绝对值的最大值，所以瞬态不会被漏掉。
    /// </summary>
    public static byte[]? ComputePeaksQuantized(string path, WavInfo info, int points = PeakPoints)
    {
        try
        {
            if (info.IsAdpcm)
            {
                using var adpcm = new AdpcmWavReader(path);
                return ComputePeaksFromSamples(adpcm, adpcm.TotalFrames, points);
            }
            if (!info.IsPcmOrFloat) return null;

            int bps = info.Bits / 8;
            if (bps <= 0 || info.Channels <= 0) return null;

            int frameSize = bps * info.Channels;
            if (frameSize <= 0) return null;

            // 坏文件保护：RIFF 头声称的数据长度可能比文件本身大得多（截断/伪造），
            // 按它算会一直读到 EOF 空转。以实际文件长度为上限。
            long fileLength = new FileInfo(path).Length;
            long dataLength = Math.Min(info.DataLength, Math.Max(0, fileLength - info.DataOffset));

            long totalFrames = dataLength / frameSize;
            if (totalFrames <= 0) return null;

            int n = (int)Math.Min(points, Math.Max(8, totalFrames));
            var max = new float[n];

            using var fs = File.OpenRead(path);
            if (fs.Length < info.DataOffset) return null;
            fs.Position = info.DataOffset;

            const int ChunkFrames = 32768;
            var buf = new byte[ChunkFrames * frameSize];
            long frame = 0;

            while (frame < totalFrames)
            {
                int wantFrames = (int)Math.Min(ChunkFrames, totalFrames - frame);
                int wantBytes = wantFrames * frameSize;

                int read = 0;
                while (read < wantBytes)
                {
                    int r = fs.Read(buf, read, wantBytes - read);
                    if (r <= 0) break;
                    read += r;
                }
                int gotFrames = read / frameSize;
                if (gotFrames <= 0) break;

                int off = 0;
                for (int f = 0; f < gotFrames; f++, off += frameSize)
                {
                    long pi = (frame + f) * n / totalFrames;
                    if (pi >= n) pi = n - 1;

                    float m = max[pi];
                    for (int c = 0; c < info.Channels; c++)
                    {
                        float v = ReadSample(buf, off + c * bps, info);
                        if (v < 0) v = -v;
                        if (v > m) m = v;
                    }
                    max[pi] = m;
                }

                frame += gotFrames;
            }

            var q = new byte[n];
            for (int i = 0; i < n; i++)
            {
                int v = (int)(max[i] * 255f + 0.5f);
                q[i] = (byte)Math.Clamp(v, 0, 255);
            }
            return q;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>从任意解码器（mp3 / flac 等）整段解码算峰值。</summary>
    public static byte[]? ComputePeaksFromSamples(NAudio.Wave.ISampleProvider sp, long totalFrames, int points = PeakPoints)
    {
        try
        {
            int channels = sp.WaveFormat.Channels;
            if (channels <= 0 || totalFrames <= 0) return null;

            int n = (int)Math.Min(points, Math.Max(8, totalFrames));
            var max = new float[n];
            var buf = new float[16384 - 16384 % channels];

            long frame = 0;
            int read;
            while ((read = sp.Read(buf, 0, buf.Length)) > 0)
            {
                int frames = read / channels;
                for (int f = 0; f < frames; f++)
                {
                    long pi = (frame + f) * n / totalFrames;
                    if (pi >= n) pi = n - 1;
                    float m = max[pi];
                    for (int c = 0; c < channels; c++)
                    {
                        float v = Math.Abs(buf[f * channels + c]);
                        if (v > m) m = v;
                    }
                    max[pi] = m;
                }
                frame += frames;
            }

            var q = new byte[n];
            for (int i = 0; i < n; i++)
                q[i] = (byte)Math.Clamp((int)(max[i] * 255f + 0.5f), 0, 255);
            return q;
        }
        catch { return null; }
    }
    public static float[] QuantizedToFloats(byte[] q)
    {
        var f = new float[q.Length];
        for (int i = 0; i < q.Length; i++) f[i] = q[i] / 255f;
        return f;
    }

    private static float ReadSample(byte[] d, int off, WavInfo info)
    {
        if (info.IsFloat && info.Bits == 32)
            return BitConverter.ToSingle(d, off);

        switch (info.Bits)
        {
            case 16:
                return BitConverter.ToInt16(d, off) / 32768f;
            case 24:
            {
                int v = d[off] | (d[off + 1] << 8) | (d[off + 2] << 16);
                v = (v << 8) >> 8;
                return v / 8388608f;
            }
            case 32:
                return BitConverter.ToInt32(d, off) / 2147483648f;
            case 8:
                return (d[off] - 128) / 128f;
            default:
                return 0f;
        }
    }
}
