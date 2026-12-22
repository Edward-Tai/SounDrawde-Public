using NAudio.Wave;

namespace SoundVault.App.Audio;

/// <summary>
/// 即時變速變調（Varispeed）重取樣提供者：使用 4 點 Catmull-Rom / Hermite 三次插值，
/// 播放中拖曳速度滑桿即同步改變輸出速度與音調（0.2x–5.0x）。
/// </summary>
public sealed class VarispeedSampleProvider : ISampleProvider
{
    public const float MinSpeed = 0.2f;
    public const float MaxSpeed = 5.0f;

    private readonly ISampleProvider _source;
    private readonly int _sourceRate;
    private readonly int _outputRate;
    private readonly int _ch;
    private readonly object _gate = new();

    private volatile float _speed;
    private float[] _srcBuf;
    private float[] _readScratch = new float[4096];
    private int _bufferedFrames;
    private double _fracPos;
    private bool _sourceEof;

    public WaveFormat WaveFormat { get; }

    public float Speed
    {
        get => _speed;
        set
        {
            float clean = float.IsFinite(value) && value > 0f ? value : 1f;
            _speed = Math.Clamp(clean, MinSpeed, MaxSpeed);
        }
    }

    public VarispeedSampleProvider(ISampleProvider source, int outputSampleRate, float initialSpeed = 1f)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _sourceRate = Math.Max(1, source.WaveFormat.SampleRate);
        _outputRate = Math.Max(1, outputSampleRate);
        _ch = Math.Max(1, source.WaveFormat.Channels);
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(_outputRate, _ch);

        _srcBuf = new float[4096 * _ch];
        Speed = initialSpeed;
    }

    /// <summary>定位（Seek）後清空內部滑動視窗緩衝，避免殘留跳轉前的舊音訊。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _bufferedFrames = 0;
            _fracPos = 0.0;
            _sourceEof = false;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int outFrames = count / _ch;
        if (outFrames <= 0) return 0;

        lock (_gate)
        {
            double step = (_sourceRate / (double)_outputRate) * _speed;
            if (!double.IsFinite(step) || step <= 0) step = 1.0;

            int written = 0;
            for (int f = 0; f < outFrames; f++)
            {
                int i1 = (int)Math.Floor(_fracPos);
                if (i1 < 0) i1 = 0;

                // 確保來源緩衝至少涵蓋到 i1 + 2（Hermite 需要 i1-1, i1, i1+1, i1+2）
                int neededFrames = i1 + 3;
                if (!_sourceEof && _bufferedFrames < neededFrames)
                {
                    int remainingOut = outFrames - f;
                    int batchTarget = (int)Math.Ceiling(_fracPos + remainingOut * step) + 3;
                    // 每次最多補齊到本次輸出需求（並保留最低 256 幀減少小讀次數）
                    int targetFrames = Math.Max(neededFrames, Math.Min(batchTarget, i1 + 2048));
                    FillSourceBuffer(targetFrames);
                }

                if (i1 >= _bufferedFrames)
                {
                    // 來源已播完且無剩餘幀可插值
                    break;
                }

                int i0 = Math.Max(0, i1 - 1);
                int i2 = Math.Min(_bufferedFrames - 1, i1 + 1);
                int i3 = Math.Min(_bufferedFrames - 1, i1 + 2);

                double tDouble = _fracPos - i1;
                float t = (float)Math.Clamp(tDouble, 0.0, 1.0);

                int base0 = i0 * _ch;
                int base1 = i1 * _ch;
                int base2 = i2 * _ch;
                int base3 = i3 * _ch;

                for (int c = 0; c < _ch; c++)
                {
                    float y0 = _srcBuf[base0 + c];
                    float y1 = _srcBuf[base1 + c];
                    float y2 = _srcBuf[base2 + c];
                    float y3 = _srcBuf[base3 + c];

                    float c0 = y1;
                    float c1 = 0.5f * (y2 - y0);
                    float c2 = y0 - 2.5f * y1 + 2f * y2 - 0.5f * y3;
                    float c3 = 0.5f * (y3 - y0) + 1.5f * (y1 - y2);

                    float sample = ((c3 * t + c2) * t + c1) * t + c0;
                    if (!float.IsFinite(sample)) sample = 0f;
                    buffer[offset + written++] = sample;
                }

                _fracPos += step;
            }

            // 回收已消費過的前段幀，保留 1 幀歷史給下次插值的 y0
            int keepFrom = Math.Max(0, (int)Math.Floor(_fracPos) - 1);
            if (keepFrom > 0)
            {
                if (keepFrom >= _bufferedFrames)
                {
                    _fracPos -= _bufferedFrames;
                    if (_fracPos < 0) _fracPos = 0;
                    _bufferedFrames = 0;
                }
                else
                {
                    int remain = _bufferedFrames - keepFrom;
                    Array.Copy(_srcBuf, keepFrom * _ch, _srcBuf, 0, remain * _ch);
                    _bufferedFrames = remain;
                    _fracPos -= keepFrom;
                }
            }

            return written;
        }
    }

    private void FillSourceBuffer(int targetFrames)
    {
        if (targetFrames * _ch > _srcBuf.Length)
        {
            int newCap = Math.Max(targetFrames + 512, (_srcBuf.Length / _ch) * 2);
            Array.Resize(ref _srcBuf, newCap * _ch);
        }

        while (!_sourceEof && _bufferedFrames < targetFrames)
        {
            int framesWant = targetFrames - _bufferedFrames;
            int samplesWant = framesWant * _ch;
            if (_readScratch.Length < samplesWant)
                _readScratch = new float[samplesWant];

            int readSamples = _source.Read(_readScratch, 0, samplesWant);
            if (readSamples <= 0)
            {
                _sourceEof = true;
                break;
            }

            int readFrames = readSamples / _ch;
            if (readFrames <= 0)
            {
                _sourceEof = true;
                break;
            }

            int usedSamples = readFrames * _ch;
            EnsureSourceCapacity(_bufferedFrames + readFrames);
            Array.Copy(_readScratch, 0, _srcBuf, _bufferedFrames * _ch, usedSamples);
            _bufferedFrames += readFrames;
        }
    }

    private void EnsureSourceCapacity(int frames)
    {
        int needed = frames * _ch;
        if (needed <= _srcBuf.Length) return;
        int newCap = Math.Max(frames + 512, (_srcBuf.Length / _ch) * 2);
        Array.Resize(ref _srcBuf, newCap * _ch);
    }
}
