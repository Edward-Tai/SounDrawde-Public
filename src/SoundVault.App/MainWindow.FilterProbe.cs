using System;
using System.IO;
using System.Text;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 自测（SV_FILTER_TEST=1）：量滤波器的实际频响，确认
/// 高通 = 高于截止才通过（低频被压），低通 = 低于截止才通过（高频被压）。
/// </summary>
public partial class MainWindow
{
    internal void RunFilterProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_FILTER_TEST") != "1") return;

        var sb = new StringBuilder();

        try
        {
            int rate = 48000;
            int frames = rate;                     // 1 秒

            double Rms(double[] memo, ProcessChain chain)
            {
                var src = new float[frames * 2];
                for (int i = 0; i < frames; i++)
                {
                    float v = (float)(0.5 * Math.Sin(2 * Math.PI * memo[0] * i / rate));
                    src[i * 2] = v;
                    src[i * 2 + 1] = v;
                }

                var outp = AudioProcess.Run(src, 2, rate, chain, out int ch);
                int outFrames = outp.Length / Math.Max(1, ch);

                double sum = 0;
                int counted = 0;
                int from = outFrames / 5;          // 跳过起始瞬态
                for (int i = from; i < outFrames; i++)
                {
                    for (int c = 0; c < ch; c++)
                    {
                        double x = outp[i * ch + c];
                        sum += x * x;
                    }
                    counted++;
                }

                return Math.Sqrt(sum / Math.Max(1, counted * ch));
            }

            double Ref(double[] m) => Rms(m, new ProcessChain());

            sb.AppendLine("频率(Hz)  原样  高通1k后  低通1k后");

            foreach (int f in new[] { 100, 300, 800, 1000, 2000, 5000, 8000 })
            {
                var memo = new[] { (double)f };
                double a = Ref(memo);
                double hp = Rms(memo, new ProcessChain { HighPassHz = 1000 });
                double lp = Rms(memo, new ProcessChain { LowPassHz = 1000 });

                sb.AppendLine($"{f,8}  {a:0.0000}  {hp:0.0000}  {lp:0.0000}");
            }
        }
        catch (Exception ex) { sb.AppendLine("异常: " + ex); }

        try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "sv-filter.txt"), sb.ToString()); } catch { }
    }
}
