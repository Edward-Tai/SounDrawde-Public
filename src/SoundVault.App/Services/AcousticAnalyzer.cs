using System;
using System.Collections.Generic;
using System.IO;
using NAudio.Wave;
using SoundVault.App.Audio;

namespace SoundVault.App.Services;

/// <summary>
/// 進階聲學屬性分析器（單次串流解碼同步計算 4 項指標，不配置大型整檔陣列）：
/// - Lufs：ITU-R BS.1770-4 綜合響度（與 Loudness.cs 共用 K 加權係數）
/// - PeakDb：樣本峰值 dBFS
/// - EstKey：Chroma + Krumhansl-Schmuckler 調性估算（附音高顯著性門檻，無音高音效回傳空字串）
/// - StereoWidth：左右聲道相關係數寬度（0.0 = 單聲道/同相，1.0 = 獨立立體聲，2.0 = 完全反相）
/// </summary>
public static class AcousticAnalyzer
{
    public const int CurrentVersion = 1;
    private const int MaxLufsChannels = 6;
    private const int FftSize = 2048;
    private const int FftHop = 1024;
    private const int MaxChromaFrames = 96;
    private const double MinKeyFreqHz = 65.0;
    private const double MaxKeyFreqHz = 2200.0;
    private const double MaxKeySeconds = 20.0;

    private static readonly string[] NoteNames =
    {
        "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"
    };

    private static readonly double[] MajorProfile =
    {
        6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88
    };

    private static readonly double[] MinorProfile =
    {
        6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17
    };

    private static readonly float[] HannWindow = BuildHannWindow(FftSize);

    public readonly record struct AcousticResult(double Lufs, double PeakDb, string EstKey, double StereoWidth);

    private static float[] BuildHannWindow(int n)
    {
        var w = new float[n];
        for (int i = 0; i < n; i++)
            w[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / (n - 1)));
        return w;
    }

    public static AcousticResult AnalyzeSamples(float[] samples, int channels, int sampleRate)
    {
        if (samples.Length == 0 || channels <= 0 || sampleRate <= 0)
            return new AcousticResult(-70.0, -120.0, "", 0.0);

        int frames = samples.Length / channels;
        if (frames <= 0)
            return new AcousticResult(-70.0, -120.0, "", 0.0);

        var acc = new Accumulator(channels, sampleRate);
        acc.Push(samples, frames);
        return acc.FinalizeResult();
    }

    public static AcousticResult? AnalyzeFile(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return null;

        if (AudioClip.IsManagedContainer(sourcePath))
            return AnalyzeFileCore(sourcePath);

        lock (AudioClip.DecodeGate)
            return AnalyzeFileCore(sourcePath);
    }

    private static AcousticResult? AnalyzeFileCore(string sourcePath)
    {
        try
        {
            using var reader = AudioClip.OpenReader(sourcePath, background: true);
            if (reader is null) return null;

            var sp = reader is ISampleProvider direct ? direct : reader.ToSampleProvider();
            int channels = sp.WaveFormat.Channels;
            int sampleRate = sp.WaveFormat.SampleRate;
            if (channels <= 0 || sampleRate <= 0) return null;

            var acc = new Accumulator(channels, sampleRate);
            int chunk = 16384 - 16384 % Math.Max(1, channels);
            var buf = new float[chunk];

            while (true)
            {
                int n = sp.Read(buf, 0, chunk);
                if (n <= 0) break;
                int frames = n / channels;
                if (frames > 0) acc.Push(buf, frames);
            }

            return acc.FinalizeResult();
        }
        catch (Exception ex)
        {
            Log.Warn("声学", "分析音檔失敗：" + sourcePath, ex);
            return null;
        }
    }

    /// <summary>將調性查詢正規化為大寫升號格式（如 ebm → D#m；none/無 → NONE）。</summary>
    public static string NormalizeKeyQuery(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        string lower = s.ToLowerInvariant();
        if (lower is "none" or "无" or "無" or "no" or "-") return "NONE";

        bool isMinor = false;
        if (lower.EndsWith("minor")) { isMinor = true; s = s[..^5]; }
        else if (lower.EndsWith("min")) { isMinor = true; s = s[..^3]; }
        else if (lower.EndsWith("major")) { isMinor = false; s = s[..^5]; }
        else if (lower.EndsWith("maj")) { isMinor = false; s = s[..^3]; }
        else if (s.Length >= 2 && s[^1] == 'm') { isMinor = true; s = s[..^1]; }
        else if (s.Length >= 2 && s[^1] == 'M') { isMinor = false; s = s[..^1]; }

        s = s.Trim();
        if (s.Length == 0) return "";

        char root = char.ToUpperInvariant(s[0]);
        if (root < 'A' || root > 'G') return "";

        string note = root.ToString();
        if (s.Length >= 2)
        {
            char acc = s[1];
            if (acc is '#' or '♯') note += "#";
            else if (acc is 'b' or '♭')
            {
                note = note switch
                {
                    "D" => "C#",
                    "E" => "D#",
                    "G" => "F#",
                    "A" => "G#",
                    "B" => "A#",
                    "C" => "B",
                    "F" => "E",
                    _ => note
                };
            }
        }

        // 處理罕見的 E# / B#
        note = note switch
        {
            "E#" => "F",
            "B#" => "C",
            _ => note
        };

        return isMinor ? note + "m" : note;
    }

    /// <summary>將立體聲寬度格式化為詳情欄文案。</summary>
    public static string FormatWidth(double? width, int channels)
    {
        if (channels == 1) return "单声道";
        if (width is not double w || !double.IsFinite(w)) return "—";
        int pct = (int)Math.Round(w * 100.0);
        if (w < 0.08) return $"单声道 {pct}%";
        if (w < 0.35) return $"偏窄 {pct}%";
        if (w <= 0.85) return $"立体声 {pct}%";
        if (w <= 1.15) return $"宽立体声 {pct}%";
        return $"反相警示 {pct}%";
    }

    private sealed class Accumulator
    {
        private readonly int _channels;
        private readonly int _lufsCh;
        private readonly int _sampleRate;
        private readonly (double B0, double B1, double B2) _b1;
        private readonly (double A1, double A2) _a1;
        private readonly (double B0, double B1, double B2) _b2;
        private readonly (double A1, double A2) _a2;
        private readonly double[] _z1, _z2, _z3, _z4;

        private readonly int _subBlockFrames;
        private int _subCount;
        private double _subEnergySum;
        private readonly List<double> _subBlocks = new(128);

        private double _maxAbs;
        private double _sumLR, _sumL2, _sumR2;

        // Key / Chroma 累加器
        private readonly int _decim;
        private readonly int _keyRate;
        private int _decimIdx;
        private readonly long _maxKeyFrames;
        private long _keyFramesSeen;
        private readonly float[] _winBuf = new float[FftSize];
        private int _winPos;
        private readonly double[] _fftRe = new double[FftSize];
        private readonly double[] _fftIm = new double[FftSize];
        private readonly double[] _chroma = new double[12];
        private int _totalKeyWindows;
        private int _tonalWindows;

        public Accumulator(int channels, int sampleRate)
        {
            _channels = Math.Max(1, channels);
            _lufsCh = Math.Min(_channels, MaxLufsChannels);
            _sampleRate = sampleRate;
            (_b1, _a1, _b2, _a2) = Loudness.Coefficients(sampleRate);

            _z1 = new double[_lufsCh];
            _z2 = new double[_lufsCh];
            _z3 = new double[_lufsCh];
            _z4 = new double[_lufsCh];

            _subBlockFrames = Math.Max(1, sampleRate / 10); // 100ms
            _decim = sampleRate > 48000 ? 2 : 1;
            _keyRate = Math.Max(1, sampleRate / _decim);
            _maxKeyFrames = (long)Math.Round(MaxKeySeconds * _keyRate);
        }

        public void Push(float[] samples, int frames)
        {
            for (int f = 0; f < frames; f++)
            {
                int baseIdx = f * _channels;
                double frameEnergy = 0.0;
                double mono = 0.0;

                for (int c = 0; c < _channels; c++)
                {
                    float s = samples[baseIdx + c];
                    double abs = Math.Abs(s);
                    if (abs > _maxAbs) _maxAbs = abs;
                    mono += s;

                    if (c < _lufsCh)
                    {
                        double x = s;
                        double y1 = _b1.B0 * x + _z1[c];
                        _z1[c] = _b1.B1 * x - _a1.A1 * y1 + _z2[c];
                        _z2[c] = _b1.B2 * x - _a1.A2 * y1;

                        double y2 = _b2.B0 * y1 + _z3[c];
                        _z3[c] = _b2.B1 * y1 - _a2.A1 * y2 + _z4[c];
                        _z4[c] = _b2.B2 * y1 - _a2.A2 * y2;

                        frameEnergy += y2 * y2;
                    }
                }

                // 與既有 Loudness.IntegratedLufs 一致：採各聲道平均平方能量
                _subEnergySum += frameEnergy / _lufsCh;
                _subCount++;
                if (_subCount >= _subBlockFrames)
                {
                    _subBlocks.Add(_subEnergySum / _subCount);
                    _subEnergySum = 0.0;
                    _subCount = 0;
                }

                // Stereo width (前兩聲道 L/R 相關係數)
                if (_channels >= 2)
                {
                    double l = samples[baseIdx];
                    double r = samples[baseIdx + 1];
                    _sumLR += l * r;
                    _sumL2 += l * l;
                    _sumR2 += r * r;
                }

                // Key chroma 視窗收集
                if (_totalKeyWindows < MaxChromaFrames && _keyFramesSeen < _maxKeyFrames)
                {
                    if (_decimIdx == 0)
                    {
                        _winBuf[_winPos++] = (float)(mono / _channels);
                        _keyFramesSeen++;
                        if (_winPos >= FftSize)
                        {
                            ProcessChromaWindow();
                            Array.Copy(_winBuf, FftHop, _winBuf, 0, FftSize - FftHop);
                            _winPos = FftSize - FftHop;
                        }
                    }
                    _decimIdx++;
                    if (_decimIdx >= _decim) _decimIdx = 0;
                }
            }
        }

        private void ProcessChromaWindow()
        {
            _totalKeyWindows++;
            double energySum = 0.0;
            for (int i = 0; i < FftSize; i++)
            {
                double v = _winBuf[i] * HannWindow[i];
                _fftRe[i] = v;
                _fftIm[i] = 0.0;
                energySum += v * v;
            }

            if (energySum / FftSize < 1e-6) return;

            FftInPlace(_fftRe, _fftIm);

            int minBin = Math.Max(1, (int)Math.Ceiling(MinKeyFreqHz * FftSize / _keyRate));
            int maxBin = Math.Min(FftSize / 2 - 1, (int)Math.Floor(MaxKeyFreqHz * FftSize / _keyRate));
            if (maxBin <= minBin) return;

            double logSum = 0.0;
            double linSum = 0.0;
            int binCount = 0;

            for (int k = minBin; k <= maxBin; k++)
            {
                double mag = Math.Sqrt(_fftRe[k] * _fftRe[k] + _fftIm[k] * _fftIm[k]);
                logSum += Math.Log(mag + 1e-12);
                linSum += mag;
                binCount++;
            }

            if (binCount == 0 || linSum <= 1e-9) return;
            double flatness = Math.Exp(logSum / binCount) / (linSum / binCount + 1e-12);
            if (flatness >= 0.32) return;

            _tonalWindows++;
            // 僅取頻譜局部極大峰並以對數幅值二次插值還原精準頻率，避免低頻 Hann 窗旁瓣洩漏到相鄰半音
            double meanMag = linSum / binCount;
            double peakFloor = meanMag * 2.0;
            for (int k = minBin; k <= maxBin; k++)
            {
                double m = Math.Sqrt(_fftRe[k] * _fftRe[k] + _fftIm[k] * _fftIm[k]);
                if (m < peakFloor) continue;

                double ml = Math.Sqrt(_fftRe[k - 1] * _fftRe[k - 1] + _fftIm[k - 1] * _fftIm[k - 1]);
                double mr = Math.Sqrt(_fftRe[k + 1] * _fftRe[k + 1] + _fftIm[k + 1] * _fftIm[k + 1]);
                if (m < ml || m < mr) continue;

                double alpha = Math.Log(ml + 1e-12);
                double beta = Math.Log(m + 1e-12);
                double gamma = Math.Log(mr + 1e-12);
                double denom = alpha - 2.0 * beta + gamma;
                double delta = Math.Abs(denom) > 1e-12 ? Math.Clamp(0.5 * (alpha - gamma) / denom, -0.5, 0.5) : 0.0;

                double freq = (k + delta) * _keyRate / FftSize;
                if (freq < MinKeyFreqHz || freq > MaxKeyFreqHz) continue;

                double midi = 69.0 + 12.0 * Math.Log2(freq / 440.0);
                int pc = ((int)Math.Round(midi) % 12 + 12) % 12;
                _chroma[pc] += m * m;
            }
        }

        public AcousticResult FinalizeResult()
        {
            double peakDb = _maxAbs <= 1e-9 ? -120.0 : Math.Round(20.0 * Math.Log10(_maxAbs), 2);
            double lufs = ComputeLufs();
            double width = ComputeStereoWidth();
            string key = ComputeEstKey();
            return new AcousticResult(lufs, peakDb, key, width);
        }

        private double ComputeLufs()
        {
            if (_subBlocks.Count == 0)
            {
                if (_subCount > 0)
                {
                    double ms = _subEnergySum / _subCount;
                    if (ms > 0)
                    {
                        double v = -0.691 + 10.0 * Math.Log10(ms);
                        return v > -70.0 ? Math.Round(v, 1) : -70.0;
                    }
                }
                return -70.0;
            }

            static double ToLufs(double meanSq) => -0.691 + 10.0 * Math.Log10(meanSq);

            var energies = new List<double>();
            if (_subBlocks.Count < 4)
            {
                double totalEnergy = _subEnergySum;
                long totalSamples = _subCount;
                for (int i = 0; i < _subBlocks.Count; i++)
                {
                    totalEnergy += _subBlocks[i] * _subBlockFrames;
                    totalSamples += _subBlockFrames;
                }
                double ms = totalSamples > 0 ? totalEnergy / totalSamples : 0.0;
                if (ms > 0) energies.Add(ms);
            }
            else
            {
                for (int i = 0; i + 4 <= _subBlocks.Count; i++)
                {
                    double ms = (_subBlocks[i] + _subBlocks[i + 1] + _subBlocks[i + 2] + _subBlocks[i + 3]) * 0.25;
                    if (ms > 0) energies.Add(ms);
                }
            }

            if (energies.Count == 0) return -70.0;

            var kept = new List<double>(energies.Count);
            double keptSum = 0.0;
            foreach (double e in energies)
            {
                if (ToLufs(e) > -70.0)
                {
                    kept.Add(e);
                    keptSum += e;
                }
            }
            if (kept.Count == 0) return -70.0;

            double relThresh = ToLufs(keptSum / kept.Count) - 10.0;
            double gatedSum = 0.0;
            int gatedCount = 0;
            foreach (double e in kept)
            {
                if (ToLufs(e) > relThresh)
                {
                    gatedSum += e;
                    gatedCount++;
                }
            }

            double finalMs = gatedCount > 0 ? gatedSum / gatedCount : keptSum / kept.Count;
            double res = ToLufs(finalMs);
            return double.IsFinite(res) ? Math.Round(res, 1) : -70.0;
        }

        private double ComputeStereoWidth()
        {
            if (_channels <= 1) return 0.0;
            if (_sumL2 <= 1e-12 && _sumR2 <= 1e-12) return 0.0;
            if (_sumL2 <= 1e-12 || _sumR2 <= 1e-12) return 1.0;

            double corr = Math.Clamp(_sumLR / Math.Sqrt(_sumL2 * _sumR2), -1.0, 1.0);
            return Math.Round(Math.Clamp(1.0 - corr, 0.0, 2.0), 3);
        }

        private string ComputeEstKey()
        {
            if (_totalKeyWindows == 0) return "";
            if (_tonalWindows == 0 || (double)_tonalWindows / _totalKeyWindows < 0.15) return "";

            double chromaSum = 0.0;
            int maxIdx = 0;
            for (int i = 0; i < 12; i++)
            {
                chromaSum += _chroma[i];
                if (_chroma[i] > _chroma[maxIdx]) maxIdx = i;
            }
            if (chromaSum <= 1e-9) return "";

            // 單音純音直接判定音高
            if (_chroma[maxIdx] / chromaSum >= 0.72)
                return NoteNames[maxIdx];

            double bestCorr = -1.0;
            string bestKey = "";

            for (int root = 0; root < 12; root++)
            {
                double maj = CorrelateRotated(_chroma, MajorProfile, root);
                if (maj > bestCorr)
                {
                    bestCorr = maj;
                    bestKey = NoteNames[root];
                }

                double min = CorrelateRotated(_chroma, MinorProfile, root);
                if (min > bestCorr)
                {
                    bestCorr = min;
                    bestKey = NoteNames[root] + "m";
                }
            }

            return bestCorr >= 0.55 ? bestKey : "";
        }

        private static double CorrelateRotated(double[] chroma, double[] profile, int root)
        {
            double meanX = 0.0, meanY = 0.0;
            for (int i = 0; i < 12; i++)
            {
                meanX += chroma[(i + root) % 12];
                meanY += profile[i];
            }
            meanX /= 12.0;
            meanY /= 12.0;

            double num = 0.0, denX = 0.0, denY = 0.0;
            for (int i = 0; i < 12; i++)
            {
                double dx = chroma[(i + root) % 12] - meanX;
                double dy = profile[i] - meanY;
                num += dx * dy;
                denX += dx * dx;
                denY += dy * dy;
            }

            double den = Math.Sqrt(denX * denY);
            return den <= 1e-12 ? 0.0 : num / den;
        }
    }

    private static void FftInPlace(double[] re, double[] im)
    {
        int n = re.Length;
        // Bit-reversal permutation
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wLenRe = Math.Cos(ang);
            double wLenIm = Math.Sin(ang);
            int half = len >> 1;

            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0, wIm = 0.0;
                for (int k = 0; k < half; k++)
                {
                    int even = i + k;
                    int odd = even + half;
                    double tRe = wRe * re[odd] - wIm * im[odd];
                    double tIm = wRe * im[odd] + wIm * re[odd];
                    re[odd] = re[even] - tRe;
                    im[odd] = im[even] - tIm;
                    re[even] += tRe;
                    im[even] += tIm;

                    double nextWRe = wRe * wLenRe - wIm * wLenIm;
                    wIm = wRe * wLenIm + wIm * wLenRe;
                    wRe = nextWRe;
                }
            }
        }
    }
}
