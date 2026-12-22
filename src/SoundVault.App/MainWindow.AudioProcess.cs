using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 音频处理入口（v1.0.4.3 起走右栏第三页，不再弹窗、也不在底部条上）。
/// 右键菜单和旧调用点都汇到这里。
/// </summary>
public partial class MainWindow
{
    private void OpenAudioProcess() => OpenAudioProcessFor(UcsTargets());

    private void OpenAudioProcessFor(List<AssetItem> targets)
    {
        if (targets.Count == 0 && _nowPlaying is not null)
            targets = new List<AssetItem> { _nowPlaying };

        if (targets.Count == 0) { ShowToast("先选一条音效（或悬停试听一条）"); return; }

        if (!_detailOpen) OpenDetail();
        ShowDetailTab("proc");

        ShowToast("音频处理在右栏：调参数 → 试听 → 导出");
    }

    /// <summary>自测（SV_PROC_TEST=1）：链参数与渲染的主流程（数据层）。</summary>
    internal void RunProcessProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_PROC_TEST") != "1") return;

        var sb = new System.Text.StringBuilder();

        try
        {
            int rate = 48000, ch = 2, frames = rate;
            var sine = new float[frames * ch];
            for (int i = 0; i < frames; i++)
            {
                float v = (float)Math.Sin(2 * Math.PI * 1000 * i / rate) * 0.5f;
                sine[i * ch] = v;
                sine[i * ch + 1] = v;
            }

            void Check(string name, ProcessChain chain, int expectCh, double expectFrames)
            {
                var outp = AudioProcess.Run(sine, ch, rate, chain, out int oc);
                int of = outp.Length / Math.Max(1, oc);
                bool nan = outp.Any(x => float.IsNaN(x) || float.IsInfinity(x));
                double peak = outp.Length == 0 ? 0 : outp.Max(x => Math.Abs(x));

                sb.AppendLine($"[{name}] 声道={oc}(期望{expectCh}) 帧={of}(期望≈{expectFrames:0}) 峰值={peak:0.###} NaN={nan}");
            }

            Check("原样", new ProcessChain(), 2, frames);
            Check("变调+12", new ProcessChain { PitchSemitones = 12 }, 2, frames);
            Check("变速2x", new ProcessChain { Speed = 2 }, 2, frames / 2.0);
            Check("滤波", new ProcessChain { HighPassHz = 200, LowPassHz = 8000 }, 2, frames);
            Check("单声道+倒放", new ProcessChain { Mono = true, Reverse = true }, 1, frames);

            // 倒放到底对不对：用 0→1 的斜坡，倒过来应该是 1→0
            var ramp = new float[frames * 2];
            for (int i = 0; i < frames; i++) { float v = (float)i / frames; ramp[i * 2] = v; ramp[i * 2 + 1] = v; }

            var rev = AudioProcess.Run(ramp, 2, rate, new ProcessChain { Reverse = true }, out int rc2);
            int rf = rev.Length / Math.Max(1, rc2);
            sb.AppendLine($"[倒放] 输入首={ramp[0]:0.###} 尾={ramp[(frames-1)*2]:0.###} → 输出首={rev[0]:0.###} 尾={rev[(rf-1)*rc2]:0.###} 帧={rf}");
        }
        catch (Exception ex) { sb.AppendLine("异常: " + ex.Message); }

        try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "sv-proc.txt"), sb.ToString()); } catch { }
    }
}
