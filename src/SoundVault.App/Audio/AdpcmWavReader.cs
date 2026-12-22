using System.IO;
using System.Text;
using NAudio.Wave;

namespace SoundVault.App.Audio;

/// <summary>
/// 4-bit ADPCM WAV 解碼器（純受管實作，支援 Microsoft ADPCM 0x0002 與 IMA/DVI ADPCM 0x0011，單聲道與雙聲道）。
/// 繼承 <see cref="WaveStream"/> 並實作 <see cref="ISampleProvider"/>，可安全在多執行緒背景計算波形與指紋。
/// </summary>
public sealed class AdpcmWavReader : WaveStream, ISampleProvider
{
    private const int FormatMsAdpcm = 0x0002;
    private const int FormatImaAdpcm = 0x0011;

    private static readonly int[] MsAdaptationTable =
    {
        230, 230, 230, 230, 307, 409, 512, 614,
        768, 614, 512, 409, 307, 230, 230, 230
    };

    private static readonly (short Coef1, short Coef2)[] DefaultMsCoefs =
    {
        (256, 0), (512, -256), (0, 0), (192, 64),
        (240, 0), (460, -208), (392, -232)
    };

    private static readonly int[] ImaIndexTable =
    {
        -1, -1, -1, -1, 2, 4, 6, 8,
        -1, -1, -1, -1, 2, 4, 6, 8
    };

    private static readonly int[] ImaStepTable =
    {
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
        19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
        50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
        130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
        337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
        876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
        2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
        5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
        15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
    };

    private readonly FileStream _fs;
    private readonly WaveFormat _format;
    private readonly int _formatTag;
    private readonly int _channels;
    private readonly int _blockAlign;
    private readonly int _samplesPerBlock;
    private readonly long _dataOffset;
    private readonly long _dataLength;
    private readonly (short Coef1, short Coef2)[] _msCoefs;
    private readonly byte[] _blockBytes;
    private readonly float[] _blockSamples;
    private float[]? _scratch;

    private long _currentFrame;
    private long _decodedBlockIndex = -1;
    private int _decodedBlockFrames;

    public long TotalFrames { get; }

    public override WaveFormat WaveFormat => _format;
    public override long Length => TotalFrames * _format.BlockAlign;

    public override long Position
    {
        get => _currentFrame * _format.BlockAlign;
        set => _currentFrame = Math.Clamp(value / Math.Max(1, _format.BlockAlign), 0, TotalFrames);
    }

    public AdpcmWavReader(string path)
    {
        _fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            using var br = new BinaryReader(_fs, Encoding.ASCII, leaveOpen: true);
            if (_fs.Length < 44)
                throw new InvalidDataException("檔案過小，不是有效的 WAV 檔");
            if (Encoding.ASCII.GetString(br.ReadBytes(4)) != "RIFF")
                throw new InvalidDataException("不是 RIFF 容器");
            br.ReadInt32();
            if (Encoding.ASCII.GetString(br.ReadBytes(4)) != "WAVE")
                throw new InvalidDataException("不是 WAVE 格式");

            int fmt = 0, channels = 0, sampleRate = 0, blockAlign = 0, bits = 0, spb = 0;
            long dataOffset = 0, dataLength = 0, factSamples = 0;
            var coefs = DefaultMsCoefs;
            bool gotFmt = false;

            while (_fs.Position + 8 <= _fs.Length)
            {
                string id = Encoding.ASCII.GetString(br.ReadBytes(4));
                int size = br.ReadInt32();
                if (size < 0) break;
                long dataStart = _fs.Position;
                long chunkEnd = dataStart + size + (size & 1);

                if (id == "fmt " && size >= 16)
                {
                    fmt = br.ReadUInt16();
                    channels = br.ReadUInt16();
                    sampleRate = br.ReadInt32();
                    br.ReadInt32(); // nAvgBytesPerSec
                    blockAlign = br.ReadUInt16();
                    bits = br.ReadUInt16();
                    gotFmt = true;

                    if (size >= 18)
                    {
                        int cbSize = br.ReadUInt16();
                        int availExtra = Math.Min(cbSize, size - 18);
                        if (availExtra >= 2)
                            spb = br.ReadUInt16();

                        if (fmt == FormatMsAdpcm && availExtra >= 4)
                        {
                            int numCoef = br.ReadUInt16();
                            int maxPossibleCoef = (availExtra - 4) / 4;
                            int readCount = Math.Min(numCoef, maxPossibleCoef);
                            if (readCount > 0)
                            {
                                coefs = new (short, short)[readCount];
                                for (int i = 0; i < readCount; i++)
                                    coefs[i] = (br.ReadInt16(), br.ReadInt16());
                            }
                        }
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
                }

                if (chunkEnd > _fs.Length || chunkEnd < dataStart) break;
                _fs.Position = chunkEnd;
            }

            if (!gotFmt || fmt is not (FormatMsAdpcm or FormatImaAdpcm))
                throw new InvalidDataException($"不支援的 WAV 編碼：0x{fmt:X4}");
            if (channels is not (1 or 2))
                throw new InvalidDataException($"不支援的 ADPCM 聲道數：{channels}");
            if (bits != 4)
                throw new InvalidDataException($"不支援的 ADPCM 位元深度：{bits}bit");
            if (sampleRate <= 0 || blockAlign <= 0 || dataOffset <= 0 || dataLength <= 0)
                throw new InvalidDataException("ADPCM WAV 標頭參數無效");

            int headerBytes = fmt == FormatMsAdpcm ? 7 * channels : 4 * channels;
            if (blockAlign < headerBytes)
                throw new InvalidDataException($"ADPCM BlockAlign ({blockAlign}) 小於區塊標頭長度");

            if (spb <= 0)
                spb = fmt == FormatMsAdpcm
                    ? ((blockAlign - 7 * channels) * 2) / channels + 2
                    : ((blockAlign - 4 * channels) * 2) / channels + 1;

            if (spb <= 0)
                throw new InvalidDataException("無法計算 ADPCM 每區塊樣本數");

            long availData = Math.Min(dataLength, Math.Max(0, _fs.Length - dataOffset));
            long blockFrames = ComputeBlockFrames(fmt, channels, blockAlign, spb, availData);
            if (blockFrames <= 0)
                throw new InvalidDataException("ADPCM 資料長度為 0");

            _formatTag = fmt;
            _channels = channels;
            _blockAlign = blockAlign;
            _samplesPerBlock = spb;
            _dataOffset = dataOffset;
            _dataLength = availData;
            _msCoefs = coefs;

            TotalFrames = factSamples > 0 && factSamples <= blockFrames ? factSamples : blockFrames;
            _format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            _blockBytes = new byte[blockAlign];
            _blockSamples = new float[spb * channels];
        }
        catch
        {
            _fs.Dispose();
            throw;
        }
    }

    internal static long ComputeBlockFrames(int formatTag, int channels, int blockAlign, int samplesPerBlock, long dataLength)
    {
        if (channels <= 0 || blockAlign <= 0 || samplesPerBlock <= 0 || dataLength <= 0) return 0;

        long fullBlocks = dataLength / blockAlign;
        long rem = dataLength % blockAlign;
        int headerBytes = formatTag == FormatMsAdpcm ? 7 * channels : 4 * channels;
        int initSamples = formatTag == FormatMsAdpcm ? 2 : 1;

        long remFrames = rem >= headerBytes
            ? Math.Min(samplesPerBlock, ((rem - headerBytes) * 2) / channels + initSamples)
            : 0;

        return fullBlocks * samplesPerBlock + remFrames;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int aligned = count - (count % _channels);
        if (aligned <= 0 || _currentFrame >= TotalFrames) return 0;

        int framesWanted = (int)Math.Min(aligned / _channels, TotalFrames - _currentFrame);
        int writtenFrames = 0;

        while (writtenFrames < framesWanted)
        {
            long blockIndex = _currentFrame / _samplesPerBlock;
            int inBlock = (int)(_currentFrame % _samplesPerBlock);

            if (_decodedBlockIndex != blockIndex)
                DecodeBlock(blockIndex);

            if (inBlock >= _decodedBlockFrames) break;

            int availFrames = Math.Min(_decodedBlockFrames - inBlock, framesWanted - writtenFrames);
            Array.Copy(_blockSamples, inBlock * _channels, buffer, offset + writtenFrames * _channels, availFrames * _channels);

            writtenFrames += availFrames;
            _currentFrame += availFrames;
        }

        return writtenFrames * _channels;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int floatsWanted = count / sizeof(float);
        floatsWanted -= floatsWanted % _channels;
        if (floatsWanted <= 0) return 0;

        if (_scratch is null || _scratch.Length < floatsWanted)
            _scratch = new float[floatsWanted];

        int got = Read(_scratch, 0, floatsWanted);
        if (got <= 0) return 0;

        int bytes = got * sizeof(float);
        Buffer.BlockCopy(_scratch, 0, buffer, offset, bytes);
        return bytes;
    }

    private void DecodeBlock(long blockIndex)
    {
        _decodedBlockIndex = blockIndex;
        _decodedBlockFrames = 0;

        long blockOffset = blockIndex * _blockAlign;
        if (blockOffset >= _dataLength) return;

        int toRead = (int)Math.Min(_blockAlign, _dataLength - blockOffset);
        _fs.Position = _dataOffset + blockOffset;

        int got = 0;
        while (got < toRead)
        {
            int r = _fs.Read(_blockBytes, got, toRead - got);
            if (r <= 0) break;
            got += r;
        }

        _decodedBlockFrames = _formatTag == FormatMsAdpcm
            ? DecodeMsBlock(got)
            : DecodeImaBlock(got);
    }

    private int DecodeMsBlock(int blockLen)
    {
        int headerBytes = 7 * _channels;
        if (blockLen < headerBytes) return 0;

        int off = 0;
        Span<int> coefIdx = stackalloc int[2];
        Span<int> delta = stackalloc int[2];
        Span<int> samp1 = stackalloc int[2];
        Span<int> samp2 = stackalloc int[2];

        for (int c = 0; c < _channels; c++)
            coefIdx[c] = Math.Clamp(_blockBytes[off++], 0, _msCoefs.Length - 1);

        for (int c = 0; c < _channels; c++)
        {
            delta[c] = (short)(_blockBytes[off] | (_blockBytes[off + 1] << 8));
            off += 2;
        }

        for (int c = 0; c < _channels; c++)
        {
            samp1[c] = (short)(_blockBytes[off] | (_blockBytes[off + 1] << 8));
            off += 2;
        }

        for (int c = 0; c < _channels; c++)
        {
            samp2[c] = (short)(_blockBytes[off] | (_blockBytes[off + 1] << 8));
            off += 2;
        }

        int outFrames = 0;

        // Microsoft ADPCM 每個區塊先輸出 iSamp2，再輸出 iSamp1
        if (outFrames < _samplesPerBlock)
        {
            for (int c = 0; c < _channels; c++)
                _blockSamples[outFrames * _channels + c] = samp2[c] / 32768f;
            outFrames++;
        }

        if (outFrames < _samplesPerBlock)
        {
            for (int c = 0; c < _channels; c++)
                _blockSamples[outFrames * _channels + c] = samp1[c] / 32768f;
            outFrames++;
        }

        while (off < blockLen && outFrames < _samplesPerBlock)
        {
            byte b = _blockBytes[off++];
            int hi = (b >> 4) & 0x0F;
            int lo = b & 0x0F;

            if (_channels == 1)
            {
                int s1 = DecodeMsNibble(hi, coefIdx[0], ref delta[0], ref samp1[0], ref samp2[0]);
                _blockSamples[outFrames++] = s1 / 32768f;

                if (outFrames < _samplesPerBlock)
                {
                    int s2 = DecodeMsNibble(lo, coefIdx[0], ref delta[0], ref samp1[0], ref samp2[0]);
                    _blockSamples[outFrames++] = s2 / 32768f;
                }
            }
            else
            {
                int sL = DecodeMsNibble(hi, coefIdx[0], ref delta[0], ref samp1[0], ref samp2[0]);
                int sR = DecodeMsNibble(lo, coefIdx[1], ref delta[1], ref samp1[1], ref samp2[1]);
                _blockSamples[outFrames * 2] = sL / 32768f;
                _blockSamples[outFrames * 2 + 1] = sR / 32768f;
                outFrames++;
            }
        }

        return outFrames;
    }

    private int DecodeMsNibble(int nibble, int coefIndex, ref int delta, ref int samp1, ref int samp2)
    {
        var (coef1, coef2) = _msCoefs[coefIndex];
        int signedNibble = (nibble & 8) != 0 ? nibble - 16 : nibble;
        int pred = ((samp1 * coef1) + (samp2 * coef2)) / 256 + signedNibble * delta;
        pred = Math.Clamp(pred, short.MinValue, short.MaxValue);

        samp2 = samp1;
        samp1 = pred;

        delta = (MsAdaptationTable[nibble] * delta) / 256;
        if (delta < 16) delta = 16;

        return pred;
    }

    private int DecodeImaBlock(int blockLen)
    {
        int headerBytes = 4 * _channels;
        if (blockLen < headerBytes) return 0;

        int off = 0;
        Span<int> predictor = stackalloc int[2];
        Span<int> stepIndex = stackalloc int[2];

        for (int c = 0; c < _channels; c++)
        {
            predictor[c] = (short)(_blockBytes[off] | (_blockBytes[off + 1] << 8));
            stepIndex[c] = Math.Clamp((int)_blockBytes[off + 2], 0, 88);
            off += 4; // 第 4 個位元組為保留位元組
        }

        int outFrames = 0;
        if (outFrames < _samplesPerBlock)
        {
            for (int c = 0; c < _channels; c++)
                _blockSamples[outFrames * _channels + c] = predictor[c] / 32768f;
            outFrames++;
        }

        if (_channels == 1)
        {
            while (off < blockLen && outFrames < _samplesPerBlock)
            {
                byte b = _blockBytes[off++];
                int s1 = DecodeImaNibble(b & 0x0F, ref predictor[0], ref stepIndex[0]);
                _blockSamples[outFrames++] = s1 / 32768f;

                if (outFrames < _samplesPerBlock)
                {
                    int s2 = DecodeImaNibble((b >> 4) & 0x0F, ref predictor[0], ref stepIndex[0]);
                    _blockSamples[outFrames++] = s2 / 32768f;
                }
            }
        }
        else
        {
            // 立體聲 IMA ADPCM 以 4 bytes 左聲道 + 4 bytes 右聲道（各 8 樣本）交錯存放
            while (off + 1 < blockLen && outFrames < _samplesPerBlock)
            {
                int rem = blockLen - off;
                int bytesPerCh = rem >= 8 ? 4 : rem / 2;
                if (bytesPerCh <= 0) break;

                int leftStart = off;
                int rightStart = off + bytesPerCh;
                off += bytesPerCh * 2;

                for (int i = 0; i < bytesPerCh && outFrames < _samplesPerBlock; i++)
                {
                    byte bL = _blockBytes[leftStart + i];
                    byte bR = _blockBytes[rightStart + i];

                    int l0 = DecodeImaNibble(bL & 0x0F, ref predictor[0], ref stepIndex[0]);
                    int r0 = DecodeImaNibble(bR & 0x0F, ref predictor[1], ref stepIndex[1]);
                    _blockSamples[outFrames * 2] = l0 / 32768f;
                    _blockSamples[outFrames * 2 + 1] = r0 / 32768f;
                    outFrames++;

                    if (outFrames < _samplesPerBlock)
                    {
                        int l1 = DecodeImaNibble((bL >> 4) & 0x0F, ref predictor[0], ref stepIndex[0]);
                        int r1 = DecodeImaNibble((bR >> 4) & 0x0F, ref predictor[1], ref stepIndex[1]);
                        _blockSamples[outFrames * 2] = l1 / 32768f;
                        _blockSamples[outFrames * 2 + 1] = r1 / 32768f;
                        outFrames++;
                    }
                }
            }
        }

        return outFrames;
    }

    private static int DecodeImaNibble(int nibble, ref int predictor, ref int stepIndex)
    {
        int step = ImaStepTable[stepIndex];
        int diff = step >> 3;
        if ((nibble & 1) != 0) diff += step >> 2;
        if ((nibble & 2) != 0) diff += step >> 1;
        if ((nibble & 4) != 0) diff += step;
        if ((nibble & 8) != 0) diff = -diff;

        predictor = Math.Clamp(predictor + diff, short.MinValue, short.MaxValue);
        stepIndex = Math.Clamp(stepIndex + ImaIndexTable[nibble & 0x0F], 0, 88);
        return predictor;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _fs.Dispose();
        base.Dispose(disposing);
    }
}
