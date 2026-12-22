using System;
using System.Numerics;
using System.Windows;
using System.Windows.Media;
using SoundVault.App.Audio.Effects;
using SoundVault.App.Services;

namespace SoundVault.App.Controls;

/// <summary>
/// 预览频谱：对最近一次试听渲染的音频做 FFT，按对数频率画 48 段柱状图。
/// 横轴 = 频率 20 Hz → 20 kHz（对数，标 20/100/1k/10k/20k）；
/// 纵轴 = 该频段能量，-70 dB → 0 dB（标 -60/-40/-20/0 dB）。
/// 只用于"看得见"——调 EQ、找共振时有参照。
/// </summary>
public sealed class SpectrumView : FrameworkElement
{
    private const int FftSize = 2048;
    /// <summary>柱数（播放条里用 96 更密）。</summary>
    public int Columns { get; set; } = 48;

    private const double PadTop = 2;
    private const double PadBottom = 13;     // 横轴刻度文字
    private const double PadRight = 22;      // 纵轴刻度文字

    private float[] _bins = Array.Empty<float>();      // 0..1

    public SpectrumView()
    {
        Height = 78;
        ClipToBounds = true;
        IsHitTestVisible = false;
    }

    /// <summary>直接给一段单声道采样（播放器实时取样用）。</summary>
    public void SetSamples(float[] mono, int sampleRate)
    {
        if (mono is null || mono.Length < 256) return;
        Compute(mono, sampleRate, 0);
    }
    /// <summary>停播后让柱子淡下去（每帧衰减 12%），全暗后清空显示提示文字。</summary>
    /// <summary>立刻清空（删库 / 数据全清时用，别让旧频谱留在底栏）。</summary>
    public void Clear()
    {
        _bins = Array.Empty<float>();
        InvalidateVisual();
    }

    public void Decay()
    {
        if (_bins.Length == 0) return;

        bool any = false;
        for (int i = 0; i < _bins.Length; i++)
        {
            _bins[i] *= 0.88f;
            if (_bins[i] > 0.004f) any = true;
            else _bins[i] = 0;
        }

        if (!any) _bins = Array.Empty<float>();
        InvalidateVisual();
    }
    /// <summary>静态模式：取中段算一次（没在播放时用）。</summary>
    public void SetBuffer(EffectBuffer? buf) => SetBufferAt(buf, (buf?.Frames ?? 0) / 4);

    /// <summary>实时模式：按播放位置取窗口（播放中用，帧帧变化）。</summary>
    /// <summary>把一段采样（从 offset 开始的 2048 点）算成 48 段柱。</summary>
    private void Compute(float[] mono, int rate, int offset)
    {
        try
        {
            if (mono.Length < offset + FftSize) return;

            var re = new Complex[FftSize];
            for (int i = 0; i < FftSize; i++)
            {
                double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1));
                re[i] = new Complex(mono[offset + i] * w, 0);
            }

            Fft(re);

            var bins = new float[Columns];
            const double minHz = 20, maxHz = 20000;

            for (int c = 0; c < Columns; c++)
            {
                double f0 = minHz * Math.Pow(maxHz / minHz, (double)c / Columns);
                double f1 = minHz * Math.Pow(maxHz / minHz, (double)(c + 1) / Columns);

                int k0 = Math.Max(1, (int)(f0 * FftSize / rate));
                int k1 = Math.Min(FftSize / 2 - 1, (int)(f1 * FftSize / rate));
                if (k1 < k0) k1 = k0;

                double peak = 0;
                for (int k = k0; k <= k1; k++)
                {
                    double mag = re[k].Magnitude / (FftSize / 4.0);
                    if (mag > peak) peak = mag;
                }

                double db = 20 * Math.Log10(Math.Max(1e-9, peak));
                bins[c] = (float)Math.Clamp((db + 70) / 70.0, 0, 1);
            }

            if (_bins.Length == bins.Length)
                for (int c = 0; c < bins.Length; c++) bins[c] = _bins[c] * 0.4f + bins[c] * 0.6f;

            float maxBin = 0;
            foreach (var b in bins) if (b > maxBin) maxBin = b;
            if (maxBin > 0.02f)
            {
                float boost = Math.Min(1.6f, 0.85f / maxBin);
                for (int c = 0; c < Columns; c++) bins[c] = Math.Min(1f, bins[c] * boost);
            }

            _bins = bins;
            InvalidateVisual();
        }
        catch { }
    }
    public void SetBufferAt(EffectBuffer? buf, int offsetFrames)
    {
        if (buf is null || buf.Frames < FftSize) { _bins = Array.Empty<float>(); InvalidateVisual(); return; }

        try
        {
            int start = Math.Clamp(offsetFrames, 0, Math.Max(0, buf.Frames - FftSize));
            var re = new Complex[FftSize];

            for (int i = 0; i < FftSize; i++)
            {
                double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1));   // Hann
                double s = (buf.L[start + i] + buf.R[start + i]) * 0.5 * w;
                re[i] = new Complex(s, 0);
            }

            Fft(re);

            var bins = new float[Columns];
            const double minHz = 20, maxHz = 20000;
            int rate = buf.SampleRate;

            for (int c = 0; c < Columns; c++)
            {
                double f0 = minHz * Math.Pow(maxHz / minHz, (double)c / Columns);
                double f1 = minHz * Math.Pow(maxHz / minHz, (double)(c + 1) / Columns);

                int k0 = Math.Max(1, (int)(f0 * FftSize / rate));
                int k1 = Math.Min(FftSize / 2 - 1, (int)(f1 * FftSize / rate));
                if (k1 < k0) k1 = k0;

                double peak = 0;
                for (int k = k0; k <= k1; k++)
                {
                    double mag = re[k].Magnitude / (FftSize / 4.0);
                    if (mag > peak) peak = mag;
                }

                double db = 20 * Math.Log10(Math.Max(1e-9, peak));
                bins[c] = (float)Math.Clamp((db + 70) / 70.0, 0, 1);
            }

            // 平滑：和上一帧做加权平均，避免抖动
            if (_bins.Length == bins.Length)
            {
                for (int c = 0; c < bins.Length; c++)
                    bins[c] = _bins[c] * 0.45f + bins[c] * 0.55f;
            }

            // 相对提升：小音量素材也能看清形状（只影响显示）
            float maxBin = 0;
            foreach (var b in bins) if (b > maxBin) maxBin = b;

            if (maxBin > 0.02f)
            {
                float boost = Math.Min(1.6f, 0.85f / maxBin);
                for (int c = 0; c < Columns; c++) bins[c] = Math.Min(1f, bins[c] * boost);
            }

            _bins = bins;
            InvalidateVisual();
        }
        catch { }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 20 || h < 12) return;   // 播放条里只有 26px 高，别把自己挡掉

        var bg = GraphBrush.Get(this, "SearchBg", Palette.Neutral);
        var grid = GraphBrush.Get(this, "PanelBorder", Palette.Neutral);
        var faint = GraphBrush.Get(this, "TextTertiary", Palette.Neutral);
        var accent = GraphBrush.Get(this, "Accent", Palette.Neutral);

        dc.DrawRoundedRectangle(bg, null, new Rect(0, 0, w, h), 6, 6);

        // 紧凑模式（播放条里那条 26px 的）：不画刻度文字，整块都是柱子
        bool compact = h < 40;
        double padRight = compact ? 2 : PadRight;
        double padBottom = compact ? 2 : PadBottom;

        double plotW = Math.Max(10, w - padRight);
        double plotH = Math.Max(6, h - PadTop - padBottom);

        var dash = new Pen(grid, 0.8) { DashStyle = new DashStyle(new double[] { 2, 3 }, 0) };

        // ── 纵轴刻度：-60 / -40 / -20 / 0 dB（映射 -70..0 → 0..1）
        foreach (var db in compact ? Array.Empty<int>() : new[] { -60, -40, -20, 0 })
        {
            double t = (db + 70) / 70.0;
            double y = PadTop + plotH * (1 - t);

            dc.DrawLine(dash, new Point(0, y), new Point(plotW, y));

            var ft = new FormattedText(db == 0 ? "0" : db.ToString(),
                System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 7.5, faint, 1.0);
            dc.DrawText(ft, new Point(plotW + 3, y - ft.Height / 2));
        }

        // ── 横轴刻度：20 / 100 / 1k / 10k / 20k
        var xTicks = compact
            ? Array.Empty<(double Hz, string Label)>()
            : new (double Hz, string Label)[] { (20, "20"), (100, "100"), (1000, "1k"), (10000, "10k"), (20000, "20k") };

        foreach (var (hz, label) in xTicks)
        {
            double t = (Math.Log10(hz) - Math.Log10(20)) / (Math.Log10(20000) - Math.Log10(20));
            double x = plotW * t;

            dc.DrawLine(dash, new Point(x, PadTop), new Point(x, PadTop + plotH));

            var ft = new FormattedText(label, System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI"), 7.5, faint, 1.0);

            double tx = Math.Clamp(x - ft.Width / 2, 0, plotW - ft.Width);
            dc.DrawText(ft, new Point(tx, PadTop + plotH + 2));
        }

        // 横轴单位
        var unit = new FormattedText("Hz", System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, new Typeface("Segoe UI"), 7.5, faint, 1.0);
        dc.DrawText(unit, new Point(plotW + 3, PadTop + plotH + 2));

        if (_bins.Length == 0)
        {
            var ft = new FormattedText("点「试听」后这里显示频谱", System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface("Microsoft YaHei UI"), 9, faint, 1.0);
            dc.DrawText(ft, new Point(Math.Max(4, (plotW - ft.Width) / 2), (h - ft.Height) / 2));
            return;
        }

        var color = ((SolidColorBrush)accent).Color;
        double colW = plotW / _bins.Length;

        for (int i = 0; i < _bins.Length; i++)
        {
            double v = Math.Pow(_bins[i], 0.85);
            double bh = Math.Max(1, v * plotH);

            var brush = new SolidColorBrush(color) { Opacity = 0.32 + 0.68 * v };
            brush.Freeze();

            dc.DrawRectangle(brush, null,
                new Rect(i * colW + 0.5, PadTop + plotH - bh, Math.Max(1, colW - 1.2), bh));
        }
    }

    /// <summary>原地基 2 迭代 FFT。</summary>
    private static void Fft(Complex[] a)
    {
        int n = a.Length;

        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (a[i], a[j]) = (a[j], a[i]);
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len;
            var wl = new Complex(Math.Cos(ang), Math.Sin(ang));

            for (int i = 0; i < n; i += len)
            {
                var w = Complex.One;
                for (int k = 0; k < len / 2; k++)
                {
                    var u = a[i + k];
                    var v = a[i + k + len / 2] * w;
                    a[i + k] = u + v;
                    a[i + k + len / 2] = u - v;
                    w *= wl;
                }
            }
        }
    }
}
