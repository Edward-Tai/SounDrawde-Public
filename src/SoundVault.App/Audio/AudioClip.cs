using System.IO;
using NAudio.Wave;

namespace SoundVault.App.Audio;

/// <summary>解码后的整段音频（交错 float），只保留预览所需的一小段。</summary>
public sealed class AudioClip
{
    public required float[] Samples { get; init; }
    public required int SampleRate { get; init; }
    public required int Channels { get; init; }
    public required string Path { get; init; }

    public int FrameCount => Samples.Length / Channels;
    public double DurationMs => FrameCount * 1000.0 / SampleRate;

    /// <summary>响度归一化增益：按 RMS 拉到约 -18 dBFS，限制在 0.2×–5×。</summary>
    public float NormalizeGain { get; private set; } = 1f;

    /// <summary>最近一次加载失败的原因（给界面提示用）。</summary>
    public static string LastError { get; private set; } = "";

    /// <summary>自检：把文件解码并统计降混后的音量，用来验证多声道是否真的混进来了。</summary>
    public static string RunDownmixStat(string path)
    {
        var clip = Load(path);
        if (clip is null) return "LOAD FAILED: " + LastError;

        double sum = 0, peak = 0;
        foreach (var s in clip.Samples)
        {
            sum += s * s;
            var a = Math.Abs(s);
            if (a > peak) peak = a;
        }
        double rms = clip.Samples.Length == 0 ? 0 : Math.Sqrt(sum / clip.Samples.Length);
        return string.Join('\n', new[]
        {
            "path = " + path,
            "load = ok",
            "channels = " + clip.Channels,
            "sampleRate = " + clip.SampleRate,
            "samples = " + clip.Samples.Length,
            "rms = " + rms.ToString("0.000000"),
            "peak = " + peak.ToString("0.000000"),
            "downmixLayout = " + Downmix.LastLayout,
            "downmixPeakBeforeLimit = " + Downmix.LastPeakBeforeLimit.ToString("0.000"),
            "downmixGain = " + Downmix.LastGain.ToString("0.000")
        });
    }

    /// <summary>
    /// 全局解码闸：NAudio 的 ACM / 系统解码器**不是线程安全的**，
    /// 两个线程同时开关 ACM 流会让进程直接 c0000005 崩掉（实测：索引后台 + 播放同时解码）。
    /// 所有"打开音频 → 读完 → 释放"的路径都必须套这把锁。
    /// </summary>
    public static readonly object DecodeGate = new();

    /// <summary>v1.0.4：给切片器用——按内容挑解码器并规范 fmt，调用方负责释放。</summary>
    /// <summary>
    /// 后台解码走 <paramref name="background"/> = true：
    /// mp3 不走 ACM（Mp3FileReader 的 ACM 解码器**不是线程安全的**，并发会让进程 c0000005 崩溃），
    /// 改用系统 MediaFoundation，可以和前台播放同时跑。
    /// </summary>
    public static WaveStream? OpenReader(string path, bool background = false) => CreateReader(path, background);

    /// <summary>是否為純受管 C# 解碼的容器（不觸碰系統 COM / Win32 ACM，可安全多執行緒並行）。</summary>
    public static bool IsManagedContainer(string path)
    {
        var kind = AudioProbe.Sniff(path);
        if (kind == AudioProbe.Container.Riff)
        {
            var info = WavReader.TryRead(path);
            if (info is not null && !info.IsPcmOrFloat && !info.IsAdpcm)
                return false;   // 罕見壓縮 WAV 將退回系統 MediaFoundation，需受 DecodeGate 保護
            return true;
        }
        return kind is AudioProbe.Container.Rf64
            or AudioProbe.Container.Aiff or AudioProbe.Container.Aifc or AudioProbe.Container.Ogg;
    }

    public static AudioClip? Load(string path)
    {
        if (IsManagedContainer(path)) return LoadCore(path);
        lock (DecodeGate) return LoadCore(path);
    }

    private static AudioClip? LoadCore(string path)
    {
        try
        {
            using var reader = CreateReader(path);
            if (reader is null)
            {
                LastError = DescribeFailure(path) + "（没有可用的解码器）";
                return null;
            }

            var sp = reader is ISampleProvider direct ? direct : reader.ToSampleProvider();
            int channels = sp.WaveFormat.Channels;
            int rate = sp.WaveFormat.SampleRate;

            var all = new List<float>(1 << 18);
            var buf = new float[16384];
            // 一次读的样本数必须是"整帧"：多声道时 16384 不是 channels 的整数倍，NAudio 会抛
            // "Must read complete blocks"（6 声道 16bit 实测踩到）
            int chunk = 16384 - 16384 % Math.Max(1, channels);
            int n;
            while ((n = sp.Read(buf, 0, chunk)) > 0)
            {
                for (int i = 0; i < n; i++) all.Add(buf[i]);
                if (all.Count > 40_000_000) break;
            }
            if (all.Count == 0)
            {
                LastError = DescribeFailure(path);
                return null;
            }

            var data = all.ToArray();
            if (channels > 2)
            {
                // 按通道掩码降混（中置/环绕不再被丢掉），叠加超过 0 dBFS 时整体缩一次
                int mask = WavReader.TryRead(path)?.ChannelMask ?? 0;
                data = Downmix.ToStereo(data, channels, mask);
                Services.Log.Info("播放", $"{Downmix.LastLayout} → 立体声，限幅前峰值 {Downmix.LastPeakBeforeLimit:0.00}，增益 {Downmix.LastGain:0.00}：{path}");
                channels = 2;
            }

            return new AudioClip
            {
                Samples = data,
                SampleRate = rate,
                Channels = channels,
                Path = path,
                NormalizeGain = 1f
            };
        }
        catch (Exception ex)
        {
            LastError = FriendlyError(ex);
            Services.Log.Warn("播放", "解码失败 " + path, ex);
            return null;
        }
    }

        // 正規化按鈕已移除且啟動固定 Normalize = false，不再每次播放白算 48 MB LUFS；保留 Services.Loudness 供單元測試使用。

    /// <summary>把各种底层异常翻译成用户能看懂的一句话。</summary>
    private static string FriendlyError(Exception ex)
    {
        if (ex is FileNotFoundException) return "文件不存在（可能被移动、改名，或所在硬盘没接上）";
        if (ex is DirectoryNotFoundException) return "文件夹不见了（外部硬盘没插？）";
        if (ex is UnauthorizedAccessException) return "没有权限读这个文件（被别的程序独占，或目录权限不够）";
        if (ex is IOException) return "文件被占用或读到一半断了：" + ex.Message;
        if (ex is InvalidDataException) return "文件内容不完整或格式不对：" + ex.Message;

        // COM / 系统解码器只给 HRESULT，这里翻成人话
        if (ex is System.Runtime.InteropServices.COMException com)
        {
            uint code = (uint)com.HResult;

            return code switch
            {
                0xC00D36C4 or 0xC00D36B4 => "系统解码器不支持这种格式（先转成 WAV 再导入）",
                0xC00D36BB => "这个文件不是有效音频（容器损坏）",
                0xC00D001A => "文件被别的程序锁住了，关掉它再试",
                0xC00D36B3 => "采样格式不认识（可能是压缩码流）",
                0x80070002 => "文件不存在",
                0x80070005 => "没有权限读这个文件",
                0x8007000E => "内存不够了（关掉一些大工程再试）",
                0x80004005 => "解码器内部错误（这种格式先转 WAV）",
                _ => $"解码失败（错误码 0x{code:X8}）"
            };
        }

        return ex.Message;
    }

    /// <summary>
    /// 打不开时的现场信息：人话原因 + 格式嗅探 + 扩展名 + 大小。
    /// 让用户一眼看出是"格式不认识"还是"文件坏了 / 是 0 字节"。
    /// </summary>
    public static string DescribeFailure(string path, Exception? ex = null)
    {
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        string sniff = AudioProbe.Describe(AudioProbe.Sniff(path));
        long size = 0;

        try { size = new System.IO.FileInfo(path).Length; } catch { }

        if (size == 0 && System.IO.File.Exists(path))
            return "打不开：文件是 0 字节（拷贝中断了）";

        string head = ex is null ? "打不开" : FriendlyError(ex);
        return $"{head}：格式={sniff}，扩展名={(ext.Length > 0 ? ext : "无")}，大小={size / 1024.0:0.#} KB";
    }

    /// <summary>
    /// 按内容而不是扩展名选解码器。
    /// RIFF/RF64 用 WaveFileReader；AIFF/AIFC 与其它容器交给系统解码器（MediaFoundation）。
    /// </summary>
    /// <summary>
    /// 把"不规范 fmt"的流换成等价的普通格式（见 CanonicalWaveStream）。
    /// WAVE_FORMAT_EXTENSIBLE（fmt 块 40 字节）会让 NAudio 的 ToSampleProvider 抛
    /// "Unsupported source encoding"，表现就是"能导入、不能播"。
    /// </summary>
    private static WaveStream NormalizeFormat(WaveStream reader, string path)
    {
        var wf = reader.WaveFormat;
        bool playable = wf.Encoding switch
        {
            WaveFormatEncoding.Pcm => wf.BitsPerSample is 8 or 16 or 24 or 32,
            WaveFormatEncoding.IeeeFloat => wf.BitsPerSample == 32,
            _ => false
        };
        if (playable) return reader;

        var info = WavReader.TryRead(path);
        bool isFloat = info?.FormatTag == 3 || wf.Encoding == WaveFormatEncoding.IeeeFloat;
        int effectiveBits = info?.Bits is > 0 ? info.Bits : wf.BitsPerSample;
        bool supportedEncoding = wf.Encoding is WaveFormatEncoding.Pcm or WaveFormatEncoding.IeeeFloat or WaveFormatEncoding.Extensible;
        bool validBits = isFloat ? effectiveBits == 32 : effectiveBits is 8 or 16 or 24 or 32;

        if (!supportedEncoding || (info is not null && !info.IsPcmOrFloat) || !validBits)
        {
            reader.Dispose();
            throw new NotSupportedException($"不支援直接以 PCM 讀取 WAV 編碼：{wf.Encoding}/{wf.BitsPerSample}bit");
        }

        WaveFormat canonical = isFloat
            ? WaveFormat.CreateIeeeFloatWaveFormat(wf.SampleRate, wf.Channels)
            : new WaveFormat(wf.SampleRate, effectiveBits, wf.Channels);

        Services.Log.Info("播放", $"fmt 不规范（{wf.Encoding}/{wf.BitsPerSample}bit），按 {canonical.Encoding}/{canonical.BitsPerSample}bit 读取：{path}");
        return new CanonicalWaveStream(reader, canonical);
    }

    private static WaveStream? CreateReader(string path, bool background = false)
    {
        var kind = AudioProbe.Sniff(path);

        if (kind == AudioProbe.Container.Riff || kind == AudioProbe.Container.Rf64)
        {
            var wavInfo = kind == AudioProbe.Container.Riff ? WavReader.TryRead(path) : null;
            if (wavInfo is { IsAdpcm: true })
            {
                try
                {
                    return new AdpcmWavReader(path);
                }
                catch (Exception ex)
                {
                    Services.Log.Warn("播放", $"ADPCM 自帶解碼失敗，改試系統解碼器 {path}", ex);
                }
            }
            else if (wavInfo is not null && !wavInfo.IsPcmOrFloat)
            {
                // 非 PCM / IEEE Float / ADPCM 的其他壓縮 WAV，直接交由下方系統解碼器處理
            }
            else
            {
                try
                {
                    return NormalizeFormat(new WaveFileReader(path), path);
                }
                catch (Exception ex)
                {
                    Services.Log.Warn("播放", $"WaveFileReader 打不开（{AudioProbe.Describe(kind)}），改试系统解码器 {path}", ex);
                }
            }
        }

        if (kind == AudioProbe.Container.Aiff || kind == AudioProbe.Container.Aifc)
        {
            // 系统解码器对 AIFF 不可靠（本机 MF 直接报 0xC00D36C4），优先用自带解析
            try
            {
                return new AiffReader(path);
            }
            catch (Exception ex)
            {
                Services.Log.Warn("播放", "AIFF 自带解析失败，改试系统解码器 " + path, ex);
                return new MediaFoundationReader(path);
            }
        }

        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (kind == AudioProbe.Container.Ogg || ext == ".ogg")
        {
            try
            {
                return new OggReader(path);
            }
            catch (Exception ex)
            {
                Services.Log.Warn("播放", "Ogg 自带解析失败，改试系统解码器 " + path, ex);
            }
        }

        if (ext == ".mp3")
        {
            // 前台與背景一律優先走系統 MediaFoundation：避免 NAudio Mp3FileReader 內部 Win32 ACM 跨執行緒 / GC Finalizer 觸發 0xc0000005 崩潰
            try
            {
                return new MediaFoundationReader(path);
            }
            catch (Exception ex)
            {
                if (background) throw;
                Services.Log.Warn("播放", "MediaFoundation 打不开 MP3，回退 Mp3FileReader " + path, ex);
                return new Mp3FileReader(path);
            }
        }

        return new MediaFoundationReader(path);
    }
}

/// <summary>
/// 一次播放的通道。内部时间轴 = 文件真实时间轴：
/// TrimStart/TrimEnd 只是"循环区间"，播放位置永远可以用文件毫秒定位。
/// </summary>
public sealed class LoopProvider : ISampleProvider
{
    private readonly float[] _loop;
    private readonly int _ch;
    private readonly int _frames;
    private readonly int _trimStartFrame;
    private readonly bool _loopPlayback;
    private readonly object _gate = new();

    private long _pos;
    private float _gain = 1f;
    private float _target = 1f;
    private float _step;
    private volatile float _volume = 1f;
    private bool _endedRaised;

    /// <summary>单次播放读到末尾时触发（在音频线程上）。</summary>
    public event Action? Ended;

    /// <summary>输出音量（含归一化增益）。拖动滑杆时实时生效。</summary>
    public float Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0f, 2f);
    }

    public int SourceFrames { get; }
    public WaveFormat WaveFormat { get; }

    /// <summary>循环区间起点（文件毫秒）。悬停时自动跳过开头静音。</summary>
    public double TrimStartMs { get; }
    /// <summary>循环区间终点（文件毫秒）。</summary>
    public double TrimEndMs { get; }

    public LoopProvider(AudioClip clip, bool loop, double startMs = 0, int crossfadeMs = 8,
                        bool trimSilence = false, double? endMs = null)
    {
        _ch = clip.Channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(clip.SampleRate, _ch);
        _loopPlayback = loop;

        int rate = clip.SampleRate;
        int total = clip.FrameCount;

        int trimS = 0, trimE = total;
        if (trimSilence) FindSoundSpan(clip, out trimS, out trimE);

        // 显式指定起点（用户点了波形）就尊重它，哪怕落在静音里
        int start = startMs > 0.5 ? Ms2Frame(startMs, rate) : trimS;
        int end = endMs is double em ? Ms2Frame(em, rate) : trimE;

        start = Math.Clamp(start, 0, Math.Max(0, total - 8));
        end = Math.Clamp(end, start + 8, total);
        // 点在末尾附近时保证循环段至少 200ms，避免退化成几毫秒的蜂鸣
        if (end - start < rate / 20) end = Math.Min(total, start + rate / 5);

        _trimStartFrame = start;
        TrimStartMs = start * 1000.0 / rate;
        TrimEndMs = end * 1000.0 / rate;
        SourceFrames = total;

        _loop = Build(clip, loop, crossfadeMs, start, end, out int loopFrames);
        _frames = Math.Max(1, loopFrames);
    }

    public double PositionMs => (_trimStartFrame + _pos) * 1000.0 / WaveFormat.SampleRate;
    public bool Loops => _loopPlayback;
    public double LoopLengthMs => _frames * 1000.0 / WaveFormat.SampleRate;

    /// <summary>把播放头挪到文件的某个毫秒位置（区间内即时生效）。</summary>
    public void SeekFileMs(double ms)
    {
        int rate = WaveFormat.SampleRate;
        long rel = Ms2Frame(ms, rate) - _trimStartFrame;
        lock (_gate) _pos = Math.Clamp(rel, 0, _frames - 1);
    }

    public void FadeTo(float target, int ms)
    {
        lock (_gate)
        {
            _target = Math.Clamp(target, 0f, 1f);
            int ramp = Math.Max(1, ms * WaveFormat.SampleRate / 1000);
            _step = (_target - _gain) / ramp;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int frames = count / _ch;
        int written = 0;
        lock (_gate)
        {
            for (int f = 0; f < frames; f++)
            {
                // 单次播放：播到末尾就返回，让上层（WASAPI）收到流结束信号并停止
                if (!_loopPlayback && _pos >= _frames) break;

                int src = (int)(_pos * _ch);
                float vol = _volume;
                for (int c = 0; c < _ch; c++)
                    buffer[offset + written++] = _loop[src + c] * _gain * vol;

                if (++_pos >= _frames)
                {
                    if (!_loopPlayback)
                    {
                        _pos = _frames;
                        if (!_endedRaised) { _endedRaised = true; }
                        break;
                    }
                    _pos = 0;
                }

                if (_step != 0f)
                {
                    _gain += _step;
                    if ((_step > 0 && _gain >= _target) || (_step < 0 && _gain <= _target))
                    {
                        _gain = _target;
                        _step = 0f;
                    }
                }
            }
        }

        if (_endedRaised && !_loopPlayback)
        {
            // 只触发一次，避免每个缓冲回调都通知
            var handler = Ended;
            if (handler is not null)
            {
                Ended = null;
                handler();
            }
        }

        return written;
    }

    private static int Ms2Frame(double ms, int rate) => (int)Math.Max(0, ms * rate / 1000.0);

    private static void FindSoundSpan(AudioClip clip, out int start, out int end)
    {
        var d = clip.Samples;
        int ch = clip.Channels;
        int total = clip.FrameCount;
        start = 0;
        end = total;
        if (total <= 64) return;

        const float Th = 0.0025f;
        int s = 0, e = total - 1;
        while (s < total && MaxAbs(d, s, ch) <= Th) s++;
        while (e > s && MaxAbs(d, e, ch) <= Th) e--;
        if (e - s > total / 4) { start = s; end = e + 1; }
    }

    private static float[] Build(AudioClip clip, bool loop, int crossfadeMs, int start, int end,
                                 out int loopFrames)
    {
        var d = clip.Samples;
        int ch = clip.Channels;
        int frames = end - start;

        if (!loop || frames <= 8)
        {
            loopFrames = frames;
            var copy = new float[frames * ch];
            Array.Copy(d, start * ch, copy, 0, copy.Length);
            return copy;
        }

        int xf = 0;
        if (crossfadeMs > 0)
        {
            // 只有接缝本身不连续时才做交叉淡化：两端都在静音里就保持采样级无缝循环，
            // 否则淡化会把开头 8ms 的起音削掉（听感上就是"掐头"）。
            float seam = Math.Max(Math.Abs(d[start * ch]), Math.Abs(d[(end - 1) * ch]));
            if (seam > 0.01f) xf = Math.Min(crossfadeMs * clip.SampleRate / 1000, frames / 2);
        }
        if (xf < 8)
        {
            loopFrames = frames;
            var copy = new float[frames * ch];
            Array.Copy(d, start * ch, copy, 0, copy.Length);
            return copy;
        }

        loopFrames = frames - xf;
        var buf = new float[loopFrames * ch];
        Array.Copy(d, start * ch, buf, 0, buf.Length);

        for (int i = 0; i < xf; i++)
        {
            float a = i / (float)xf;
            int headIdx = i * ch;
            int tailIdx = (start + loopFrames + i) * ch;
            for (int c = 0; c < ch; c++)
                buf[headIdx + c] = buf[headIdx + c] * a + d[tailIdx + c] * (1f - a);
        }
        return buf;
    }

    private static float MaxAbs(float[] d, int frame, int ch)
    {
        float m = 0f;
        int i = frame * ch;
        for (int c = 0; c < ch; c++) m = Math.Max(m, Math.Abs(d[i + c]));
        return m;
    }
}
