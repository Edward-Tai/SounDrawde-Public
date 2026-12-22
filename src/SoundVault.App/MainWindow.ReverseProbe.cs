using System;
using System.IO;
using System.Linq;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>自测（SV_REV_TEST=1）：真文件走一遍「倒放」渲染，比较首尾能量是否交换。</summary>
public partial class MainWindow
{
    internal void RunReverseProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_REV_TEST") != "1") return;

        try
        {
            var lib = _store.Libraries.FirstOrDefault();
            if (string.IsNullOrEmpty(lib) || !Directory.Exists(lib)) { Services.Log.Info("倒放自测", "没有库"); return; }

            var src = Directory.GetFiles(lib, "*.wav", SearchOption.AllDirectories).FirstOrDefault();
            if (src is null) { Services.Log.Info("倒放自测", "库里没有 wav"); return; }

            double HeadTail(string path, int which)   // which=0 头 20%，1 尾 20%
            {
                var (s, ch, _) = AudioProcess.ReadAll(path);
                int frames = s.Length / Math.Max(1, ch);
                int span = Math.Max(1, frames / 5);

                int from = which == 0 ? 0 : frames - span;
                double sum = 0;

                for (int i = from; i < from + span && i < frames; i++)
                    for (int c = 0; c < ch; c++)
                        sum += s[i * ch + c] * (double)s[i * ch + c];

                return Math.Sqrt(sum / (span * ch));
            }

            string outPath = Path.Combine(Path.GetTempPath(), "sv-rev.wav");
            AudioProcess.RenderToFile(src, new ProcessChain { Reverse = true }, outPath);

            double inHead = HeadTail(src, 0), inTail = HeadTail(src, 1);
            double outHead = HeadTail(outPath, 0), outTail = HeadTail(outPath, 1);

            Services.Log.Info("倒放自测",
                $"{Path.GetFileName(src)}：原 首={inHead:0.0000} 尾={inTail:0.0000} → 倒放后 首={outHead:0.0000} 尾={outTail:0.0000}");
            Services.Log.Info("倒放自测",
                $"交换是否成立：首接近原尾={Math.Abs(outHead - inTail) < 0.02}  尾接近原首={Math.Abs(outTail - inHead) < 0.02}");

            File.Delete(outPath);
        }
        catch (Exception ex) { Services.Log.Warn("倒放自测", "异常", ex); }
    }
}
