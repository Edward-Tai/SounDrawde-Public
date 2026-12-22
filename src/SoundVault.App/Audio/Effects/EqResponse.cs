using System;

namespace SoundVault.App.Audio.Effects;

/// <summary>
/// 均衡的理论频响计算（用于画曲线，不参与音频处理）。
/// 公式必须与 <see cref="EqEffect"/> 里实际用的 RBJ 系数**逐项一致**，否则曲线和听感会对不上：
///  · 低切/高切：Q = 0.7071 的二阶 RBJ，12 dB/oct；斜率 24 = 套 2 级，48 = 套 4 级
///  · 峰值：RBJ peaking（A = 10^(gain/40)）
///  · 搁架：RBJ low/high shelf，S = 1
/// </summary>
public static class EqResponse
{
    /// <summary>整体响应（dB）。freq 超出范围会被夹到 10 Hz … 0.49×采样率。</summary>
    public static double MagnitudeDb(EqEffect eq, double freq, int rate)
    {
        double db = eq.OutGainDb;

        if (eq.HpHz > 0)
        {
            int stages = eq.HpSlope switch { 0 => 1, 1 => 2, 2 => 4, _ => 2 };
            var hp = HighLow(freq, rate, eq.HpHz, highPass: true);
            db += 20 * Math.Log10(Math.Max(1e-9, hp * stages));
        }

        db += 20 * Math.Log10(Math.Max(1e-9, ShelfMag(freq, rate, eq.LowFreq, eq.LowGainDb, highShelf: false)));

        db += 20 * Math.Log10(Math.Max(1e-9, PeakMag(freq, rate, eq.P1Freq, eq.P1GainDb, eq.P1Q)));
        db += 20 * Math.Log10(Math.Max(1e-9, PeakMag(freq, rate, eq.P2Freq, eq.P2GainDb, eq.P2Q)));

        db += 20 * Math.Log10(Math.Max(1e-9, ShelfMag(freq, rate, eq.HighFreq, eq.HighGainDb, highShelf: true)));

        if (eq.LpHz > 0)
        {
            var lp = HighLow(freq, rate, eq.LpHz, highPass: false);
            db += 20 * Math.Log10(Math.Max(1e-9, lp));
        }

        return db;
    }

    // ── 单个二阶段的幅频 ────────────────────────────────────
    private static double PeakMag(double freq, int rate, double center, double gainDb, double q)
    {
        double A = Math.Pow(10, gainDb / 40.0);
        double w0 = 2 * Math.PI * Clamp(center, rate) / rate;
        double cw = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2 * Math.Clamp(q, 0.05, 20));

        double b0 = 1 + alpha * A;
        double b1 = -2 * cw;
        double b2 = 1 - alpha * A;
        double a0 = 1 + alpha / A;
        double a1 = -2 * cw;
        double a2 = 1 - alpha / A;

        return Evaluate(b0, b1, b2, a0, a1, a2, freq, rate);
    }

    private static double ShelfMag(double freq, int rate, double corner, double gainDb, bool highShelf)
    {
        if (Math.Abs(gainDb) < 0.001) return 1.0;

        double A = Math.Pow(10, gainDb / 40.0);
        double w0 = 2 * Math.PI * Clamp(corner, rate) / rate;
        double cw = Math.Cos(w0), sw = Math.Sin(w0);

        // S = 1（与 EqEffect.Shelf 一致）
        double alpha = sw / 2 * Math.Sqrt(2);
        double beta = 2 * Math.Sqrt(A) * alpha;

        double b0, b1, b2, a0, a1, a2;

        if (!highShelf)
        {
            b0 = A * ((A + 1) - (A - 1) * cw + beta);
            b1 = 2 * A * ((A - 1) - (A + 1) * cw);
            b2 = A * ((A + 1) - (A - 1) * cw - beta);
            a0 = (A + 1) + (A - 1) * cw + beta;
            a1 = -2 * ((A - 1) + (A + 1) * cw);
            a2 = (A + 1) + (A - 1) * cw - beta;
        }
        else
        {
            b0 = A * ((A + 1) + (A - 1) * cw + beta);
            b1 = -2 * A * ((A - 1) + (A + 1) * cw);
            b2 = A * ((A + 1) + (A - 1) * cw - beta);
            a0 = (A + 1) - (A - 1) * cw + beta;
            a1 = 2 * ((A - 1) - (A + 1) * cw);
            a2 = (A + 1) - (A - 1) * cw - beta;
        }

        return Evaluate(b0, b1, b2, a0, a1, a2, freq, rate);
    }

    /// <summary>RBJ 二阶高通/低通（Q = 0.7071 = 12 dB/oct），与 AudioProcess.Biquad 同参。</summary>
    private static double HighLow(double freq, int rate, double cutoff, bool highPass)
    {
        const double q = 0.7071;
        double w0 = 2 * Math.PI * Clamp(cutoff, rate) / rate;
        double cw = Math.Cos(w0), sw = Math.Sin(w0);
        double alpha = sw / (2 * q);

        double b0, b1, b2, a0, a1, a2;

        if (highPass)
        {
            b0 = (1 + cw) / 2; b1 = -(1 + cw); b2 = (1 + cw) / 2;
        }
        else
        {
            b0 = (1 - cw) / 2; b1 = 1 - cw; b2 = (1 - cw) / 2;
        }

        a0 = 1 + alpha; a1 = -2 * cw; a2 = 1 - alpha;

        return Evaluate(b0, b1, b2, a0, a1, a2, freq, rate);
    }

    /// <summary>在频率 f 处对 H(z) 求模。</summary>
    private static double Evaluate(double b0, double b1, double b2, double a0, double a1, double a2,
        double freq, int rate)
    {
        double w = 2 * Math.PI * Math.Clamp(freq, 1, rate * 0.4999) / rate;
        double cw = Math.Cos(w), sw = Math.Sin(w);
        double c2 = Math.Cos(2 * w), s2 = Math.Sin(2 * w);

        double numRe = b0 + b1 * cw + b2 * c2;
        double numIm = -(b1 * sw + b2 * s2);
        double denRe = a0 + a1 * cw + a2 * c2;
        double denIm = -(a1 * sw + a2 * s2);

        double num = Math.Sqrt(numRe * numRe + numIm * numIm);
        double den = Math.Sqrt(denRe * denRe + denIm * denIm);

        return den < 1e-12 ? 1.0 : num / den;
    }

    private static double Clamp(double hz, int rate) =>
        Math.Clamp(hz, 10, rate * 0.49);
}
