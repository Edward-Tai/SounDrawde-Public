using System.IO;
using NAudio.Wave;
using NVorbis;

namespace SoundVault.App.Audio;

/// <summary>
/// Ogg Vorbis 讀取器（純受管實作，支援多執行緒背景波形與指紋計算，不依賴系統 MediaFoundation 擴充套件）。
/// 同時實作 <see cref="ISampleProvider"/>，避免多餘的 byte[] ↔ float[] 往返拷貝。
/// </summary>
public sealed class OggReader : WaveStream, ISampleProvider
{
    private readonly VorbisReader _vorbis;
    private readonly WaveFormat _format;
    private readonly long _lengthBytes;
    private float[]? _scratch;

    public override WaveFormat WaveFormat => _format;
    public override long Length => _lengthBytes;

    public override long Position
    {
        get => _vorbis.SamplePosition * _format.BlockAlign;
        set
        {
            long frame = Math.Max(0, value / Math.Max(1, _format.BlockAlign));
            if (_vorbis.TotalSamples > 0) frame = Math.Min(frame, _vorbis.TotalSamples);
            _vorbis.SamplePosition = frame;
        }
    }

    public OggReader(string path)
    {
        _vorbis = new VorbisReader(path);
        try
        {
            if (_vorbis.Channels <= 0 || _vorbis.SampleRate <= 0)
                throw new InvalidDataException("不是有效的 Ogg Vorbis 音訊流");

            _format = WaveFormat.CreateIeeeFloatWaveFormat(_vorbis.SampleRate, _vorbis.Channels);
            long totalFrames = Math.Max(0, _vorbis.TotalSamples);
            _lengthBytes = totalFrames * _format.BlockAlign;
        }
        catch
        {
            _vorbis.Dispose();
            throw;
        }
    }

    /// <summary>只讀頭部與總時長，給索引掃描階段用（不解碼音訊內容）。</summary>
    public static bool TryReadInfo(string path, out int channels, out int sampleRate, out int bits, out double durationMs)
    {
        channels = sampleRate = bits = 0;
        durationMs = 0;
        try
        {
            using var v = new VorbisReader(path);
            channels = v.Channels;
            sampleRate = v.SampleRate;
            bits = 32;
            durationMs = v.TotalTime.TotalMilliseconds;
            return channels > 0 && sampleRate > 0 && durationMs > 0;
        }
        catch
        {
            return false;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int ch = _format.Channels;
        int aligned = count - (count % ch);
        if (aligned <= 0) return 0;
        return _vorbis.ReadSamples(buffer, offset, aligned);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int floatsWanted = count / sizeof(float);
        int ch = _format.Channels;
        floatsWanted -= floatsWanted % ch;
        if (floatsWanted <= 0) return 0;

        if (_scratch is null || _scratch.Length < floatsWanted)
            _scratch = new float[floatsWanted];

        int got = _vorbis.ReadSamples(_scratch, 0, floatsWanted);
        if (got <= 0) return 0;

        int bytes = got * sizeof(float);
        Buffer.BlockCopy(_scratch, 0, buffer, offset, bytes);
        return bytes;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _vorbis.Dispose();
        base.Dispose(disposing);
    }
}
