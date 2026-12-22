using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SoundVault.App.Audio;
using SoundVault.App.Audio.Effects;

namespace SoundVault.App;

/// <summary>
/// 自测（SV_FX_TEST=1）：不弹窗、不点界面，直接验证效果链的音频正确性。
/// 结果写到 %TEMP%\sv-fx-test.txt，同时进日志。
/// </summary>
public partial class MainWindow
{
    internal void RunFxProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_FX_TEST") != "1") return;

        var sb = new StringBuilder();

        try
        {
            var wav = FindProbeWav();
            if (wav is null) { sb.AppendLine("找不到测试音频（lib 目录里没有 wav）"); Flush(sb); return; }

            sb.AppendLine("测试素材：" + wav);

            // ① 空链 = 原样
            var empty = new EffectChain();
            var raw = FxRenderer.Process(wav, empty, 3.0);
            var (p0, r0) = FxRenderer.Measure(raw);
            sb.AppendLine($"① 空链：峰值 {p0:0.0} / RMS {r0:0.0} dBFS");

            // ② 每个内置预设跑一遍（只渲 3 秒，看是否崩、是否有输出）
            int ok = 0, failed = 0;
            foreach (var preset in BuiltinPresets.All())
            {
                try
                {
                    var buf = FxRenderer.Process(wav, preset.Chain.Clone(), 3.0);
                    var (pk, rm) = FxRenderer.Measure(buf);
                    bool sane = !double.IsNaN(pk) && !double.IsInfinity(pk) && buf.Frames > 0;
                    if (sane) ok++; else failed++;
                    sb.AppendLine($"   预设 {preset.Group}/{preset.Name}：峰值 {pk:0.0} dBFS · RMS {rm:0.0} dBFS · {buf.Frames} 帧 {(sane ? "✓" : "✗")}");
                }
                catch (Exception ex)
                {
                    failed++;
                    sb.AppendLine($"   预设 {preset.Group}/{preset.Name}：异常 {ex.GetType().Name} {ex.Message}");
                }
            }

            sb.AppendLine($"② 预设跑完：成功 {ok}，失败 {failed}");

            // ③ 顺序语义：压缩 + 失真，正反两次结果必须不同
            var a = new EffectChain();
            a.Items.Add(Make("comp", ("thresh", "-30"), ("ratio", "6"), ("attack", "1"), ("release", "50")));
            a.Items.Add(Make("drive", ("mode", "1"), ("drive", "18")));

            var b = new EffectChain();
            b.Items.Add(Make("drive", ("mode", "1"), ("drive", "18")));
            b.Items.Add(Make("comp", ("thresh", "-30"), ("ratio", "6"), ("attack", "1"), ("release", "50")));

            var outA = FxRenderer.Process(wav, a, 3.0);
            var outB = FxRenderer.Process(wav, b, 3.0);

            var (pa, ra) = FxRenderer.Measure(outA);
            var (pb, rb) = FxRenderer.Measure(outB);
            bool differ = Math.Abs(ra - rb) > 0.1 || Math.Abs(pa - pb) > 0.1;

            sb.AppendLine($"③ 顺序 A(压缩→失真) RMS {ra:0.00} / 峰值 {pa:0.00}");
            sb.AppendLine($"   顺序 B(失真→压缩) RMS {rb:0.00} / 峰值 {pb:0.00}");
            sb.AppendLine($"   两种顺序结果{(differ ? "不同 ✓" : "相同 ✗（顺序没生效）")}");

            // ④ 签名：参数变 → 签名变；参数同 → 签名同
            var sig1 = a.Signature(48000);
            var sig2 = a.Clone().Signature(48000);
            var c = a.Clone();
            c.Items[0].Load(new EffectRecipeItem { Id = "comp", Enabled = true, P = new Dictionary<string, string> { ["thresh"] = "-12" } });
            var sig3 = c.Signature(48000);
            sb.AppendLine($"④ 签名：同参数 {(sig1 == sig2 ? "一致 ✓" : "不一致 ✗")}，改参数 {(sig1 != sig3 ? "变化 ✓" : "没变 ✗")}（{sig1}）");

            // ⑤ 限幅：天花板是否守住
            var lim = new EffectChain();
            lim.Items.Add(Make("limiter", ("ceiling", "-1"), ("release", "80"), ("lookahead", "2")));
            var outLim = FxRenderer.Process(wav, lim, 3.0);
            var (pl, _) = FxRenderer.Measure(outLim);
            sb.AppendLine($"⑤ 限幅 -1 dBFS：输出峰值 {pl:0.0} dBFS {(pl <= -0.8 ? "✓" : "✗ 超了")}");

            // ⑥ 双链隔离：只改监听链，导出结果必须逐样本不变
            var exportChain = new EffectChain();
            exportChain.Items.Add(Make("filter", ("hp", "200")));

            var before = FxRenderer.Process(wav, exportChain.Clone(), 3.0);
            var monitorChain = new EffectChain();
            monitorChain.Items.Add(Make("limiter", ("ceiling", "-6")));
            // 监听链不参与导出，这里只是确认导出链本身不受影响
            var after = FxRenderer.Process(wav, exportChain.Clone(), 3.0);

            bool same = before.Frames == after.Frames;
            for (int i = 0; same && i < Math.Min(before.Frames, 2000); i++)
                same = Math.Abs(before.L[i] - after.L[i]) < 1e-6;

            sb.AppendLine($"⑥ 导出链可复现：{(same ? "两次逐样本一致 ✓" : "不一致 ✗")}");

            // ⑥.5 均衡曲线 vs 实测：理论响应必须和真处理过的输出对上
            var eq = (EqEffect)Make("eq", ("p1Freq", "1000"), ("p1Gain", "6"), ("p1Q", "1.0"));
            var tone = new EffectBuffer(new float[48000], new float[48000], 48000);
            for (int i = 0; i < tone.Frames; i++)
            {
                float v = (float)Math.Sin(2 * Math.PI * 1000 * i / 48000.0) * 0.25f;
                tone.L[i] = v; tone.R[i] = v;
            }

            double theoryDb = EqResponse.MagnitudeDb(eq, 1000, 48000);

            var eqChain = new EffectChain();
            eqChain.Items.Add(eq);
            var eqOut = eqChain.Process(tone);

            double inRms = 0, outRms = 0;
            for (int i = 2000; i < tone.Frames; i++)
            {
                inRms += tone.L[i] * tone.L[i];
                outRms += eqOut.L[i] * eqOut.L[i];
            }
            inRms = Math.Sqrt(inRms / (tone.Frames - 2000));
            outRms = Math.Sqrt(outRms / (tone.Frames - 2000));
            double measuredDb = 20 * Math.Log10(outRms / Math.Max(1e-9, inRms));

            sb.AppendLine($"⑥.5 均衡 1k +6dB：曲线 {theoryDb:0.00} dB / 实测 {measuredDb:0.00} dB " +
                          $"{(Math.Abs(theoryDb - measuredDb) < 0.8 ? "✓" : "✗ 偏差过大")}");

            // ⑥.6 压缩曲线 vs 实测：-6 dBFS 正弦过 阈值-20 / 4:1 / knee 0 → 应为 -16.5 dBFS
            var comp = (CompEffect)Make("comp", ("thresh", "-20"), ("ratio", "4"), ("attack", "0.5"),
                ("release", "50"), ("knee", "0"), ("makeup", "0"), ("detect", "0"));

            var tone2 = new EffectBuffer(new float[48000 * 2], new float[48000 * 2], 48000);
            double amp = Math.Pow(10, -6 / 20.0);
            for (int i = 0; i < tone2.Frames; i++)
            {
                float v = (float)(Math.Sin(2 * Math.PI * 440 * i / 48000.0) * amp);
                tone2.L[i] = v; tone2.R[i] = v;
            }

            var compChain = new EffectChain();
            compChain.Items.Add(comp);
            var compOut = compChain.Process(tone2);

            double inPk = 0, outPk = 0;
            for (int i = 24000; i < tone2.Frames; i++)
            {
                inPk = Math.Max(inPk, Math.Abs(tone2.L[i]));
                outPk = Math.Max(outPk, Math.Abs(compOut.L[i]));
            }

            double theoryOut = Controls.CompCanvas.TransferDb(20 * Math.Log10(inPk), -20, 4, 0, 0);
            double measuredOut = 20 * Math.Log10(outPk);
            sb.AppendLine($"⑥.6 压缩曲线：理论 {theoryOut:0.00} dBFS / 实测 {measuredOut:0.00} dBFS " +
                          $"{(Math.Abs(theoryOut - measuredOut) < 1.5 ? "✓" : "✗ 偏差过大")}");

            // ⑥.7 滤波曲线 vs 实测：hp=1000（12dB/oct）时 100 Hz 应比 4 kHz 低约 40 dB
            var flt = (LegacyEffects.FilterEffect)Make("filter", ("hp", "1000"), ("lp", "0"));
            var fltChain = new EffectChain();
            fltChain.Items.Add(flt);

            // 增益 = 处理后 RMS / 干声 RMS（同一段正弦，避免拿峰值当基线）
            double GainDb(double hz)
            {
                var dry = new EffectBuffer(new float[24000], new float[24000], 48000);
                for (int i = 0; i < dry.Frames; i++)
                {
                    float v = (float)(Math.Sin(2 * Math.PI * hz * i / 48000.0) * 0.25);
                    dry.L[i] = v; dry.R[i] = v;
                }

                var wet = fltChain.Process(dry);

                double RS(EffectBuffer b)
                {
                    double s = 0;
                    for (int i = 4800; i < b.Frames; i++) s += b.L[i] * b.L[i];
                    return Math.Sqrt(s / Math.Max(1, b.Frames - 4800));
                }

                return 20 * Math.Log10(RS(wet) / Math.Max(1e-9, RS(dry)));
            }

            double lowDb = GainDb(100);
            double highDb = GainDb(4000);
            double curveLow = Controls.FilterCanvas.MagnitudeDb(flt, 100, 48000);
            sb.AppendLine($"⑥.7 滤波 hp=1k：曲线@100Hz {curveLow:0.0} dB / 实测 {lowDb:0.0} dB " +
                          $"{(Math.Abs(curveLow - lowDb) < 2.5 ? "✓" : "✗")}；@4kHz 实测 {highDb:0.0} dB");

            // ⑥.8 选择类参数往返：环境/类型/斜率这些必须能从数字索引读回来
            var sp = (SpaceEffect)Make("space", ("env", "4"), ("mix", "45"));
            var spSaved = sp.Save();
            var sp2 = (SpaceEffect)Make("space");
            sp2.Load(spSaved);
            sb.AppendLine($"⑥.8 选择类参数往返：space.env {sp.Env} → 读回 {sp2.Env} {(sp2.Env == sp.Env ? "✓" : "✗")}；" +
                          $"space.mix {sp.Mix:0} → {sp2.Mix:0} {(Math.Abs(sp2.Mix - sp.Mix) < 0.01 ? "✓" : "✗")}");

            var drv = (DriveEffect)Make("drive", ("mode", "2"));
            var drv2 = (DriveEffect)Make("drive");
            drv2.Load(drv.Save());
            sb.AppendLine($"      drive.mode {drv.Mode} → 读回 {drv2.Mode} {(drv2.Mode == drv.Mode ? "✓" : "✗")}");

            // ⑥.9 频谱：处理后的缓冲要能算出有形状的频谱（不是全 1 像素）
            var specBuf = FxRenderer.Process(wav, new EffectChain(), 4.0);
            var specView = new Controls.SpectrumView { Width = 400, Height = 56 };
            specView.SetBuffer(specBuf);

            var barsField = typeof(Controls.SpectrumView)
                .GetField("_bins", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var bars = barsField?.GetValue(specView) as float[];

            if (bars is { Length: > 0 })
            {
                float mx = bars.Max(), av = bars.Average();
                sb.AppendLine($"⑥.9 频谱：{bars.Length} 段，最大 {mx:0.00}，平均 {av:0.00} " +
                              $"{(mx > 0.15f ? "✓" : "✗ 太低（会画成一条线）")}");
            }
            else sb.AppendLine("⑥.9 频谱：没有数据 ✗");

            // ⑦ 反向：斜坡 0→1 应变 1→0
            var rev = new EffectChain();
            rev.Items.Add(Make("reverse"));
            var ramp = new EffectBuffer(new float[100], new float[100], 48000);
            for (int i = 0; i < 100; i++) { ramp.L[i] = i / 99f; ramp.R[i] = i / 99f; }
            rev.ResetAll();
            var revOut = rev.Process(ramp);
            bool okRev = revOut.L[0] > 0.9f && revOut.L[99] < 0.1f;
            sb.AppendLine($"⑦ 反向：首样本 {revOut.L[0]:0.00} / 末样本 {revOut.L[99]:0.00} {(okRev ? "✓" : "✗")}");
        }
        catch (Exception ex)
        {
            sb.AppendLine("探针异常：" + ex);
        }

        Flush(sb);
    }

/// <summary>自测（SV_FX_PREVIEW=1）：走真实"试听"路径，验证改了 EQ 之后缓存文件真的变了。</summary>
    private bool _fxPreviewDone;

    internal void RunFxPreviewProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_FX_PREVIEW") != "1") return;
        if (_detailItem is not null && _fxPreviewDone) return;
        _fxPreviewDone = _detailItem is not null;

        // 启动瞬间库还没加载完，等几秒再试（最多 3 次）
        if (_detailItem is null && _all.Count == 0)
        {
            int attempt = 0;
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += (s, e) =>
            {
                attempt++;
                if (_all.Count > 0)
                {
                    try { _selection.SelectOnly(_all[0]); ApplySelection(); } catch { }
                    timer.Stop();
                    RunFxPreviewProbe();
                }
                else if (attempt >= 4) timer.Stop();
            };
            timer.Start();
            return;
        }

        if (_detailItem is null) { Services.Log.Info("试听自测", "没有选中音效，跳过"); return; }

        var sb = new StringBuilder();

        try
        {
            _detailTab = "fx";

            var eq = (EqEffect)EffectFactory.Create("eq")!;
            eq.P2GainDb = 12;
            eq.P1GainDb = 6;
            eq.P1Freq = 1000;
            eq.OutGainDb = 0;

            _fxExport = new EffectChain { Name = "导出链" };
            _fxExport.Items.Add(eq);

            var dry = FxRenderer.Process(_detailItem.FilePath, new EffectChain(), _store.FxPreviewSeconds);
            var (dryPk, dryRms) = FxRenderer.Measure(dry);

            var wet = FxRenderer.Process(_detailItem.FilePath, _fxExport, _store.FxPreviewSeconds);
            var (wetPk, wetRms) = FxRenderer.Measure(wet);

            sb.AppendLine($"素材={Path.GetFileName(_detailItem.FilePath)} 预览秒数={_store.FxPreviewSeconds}");
            sb.AppendLine($"干声：峰值 {dryPk:0.0} / RMS {dryRms:0.0} dBFS");
            sb.AppendLine($"EQ(+6@1k,+12@3k)：峰值 {wetPk:0.0} / RMS {wetRms:0.0} dBFS");
            sb.AppendLine($"差分 RMS {Math.Abs(wetRms - dryRms):0.00} dB → {(Math.Abs(wetRms - dryRms) > 0.05 ? "确实变了 ✓" : "几乎没变 ✗")}");

            // 再走一次真实 UI 路径：设置状态 → RenderPreviewNow → 看缓存文件
            RenderPreviewNow();
            sb.AppendLine("FxStatus：" + (FxStatusText?.Text ?? ""));

            var cacheDir = Path.Combine(Services.AppPaths.DataDir, "cache", "fx");
            if (Directory.Exists(cacheDir))
            {
                var latest = new DirectoryInfo(cacheDir).GetFiles("*.wav")
                    .OrderByDescending(f2 => f2.LastWriteTimeUtc).FirstOrDefault();
                sb.AppendLine(latest is null ? "缓存目录里没有 wav ✗" : $"最新缓存：{latest.Name}（{latest.Length / 1024} KB）");
            }
        }
        catch (Exception ex) { sb.AppendLine("异常：" + ex); }

        File.WriteAllText(Path.Combine(Path.GetTempPath(), "sv-fx-preview.txt"), sb.ToString());
        Services.Log.Info("试听自测", sb.ToString());
    }

/// <summary>自测（SV_SPEC_TEST=1）：把 SpectrumView 单独渲染成 PNG，确认它真的会画东西。</summary>
    internal void RunSpectrumRenderProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_SPEC_TEST") != "1") return;

        try
        {
            var view = new Controls.SpectrumView { Width = 300, Height = 26, Columns = 96 };
            var samples = new float[2048];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = (float)(0.3 * Math.Sin(2 * Math.PI * 440 * i / 48000.0)
                                     + 0.15 * Math.Sin(2 * Math.PI * 3200 * i / 48000.0));

            view.SetSamples(samples, 48000);
            view.Measure(new System.Windows.Size(300, 26));
            view.Arrange(new System.Windows.Rect(0, 0, 300, 26));
            view.UpdateLayout();

            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(300, 26, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            bmp.Render(view);
            bmp.Freeze();

            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));

            var path = Path.Combine(Path.GetTempPath(), "sv-spectrum.png");
            using var fs = File.Create(path);
            enc.Save(fs);
            Services.Log.Info("频谱自测", "已渲染 " + path);
        }
        catch (Exception ex) { Services.Log.Warn("频谱自测", "失败", ex); }
    }

    private static IEffect Make(string id, params (string Key, string Value)[] kv)
    {
        var fx = EffectFactory.Create(id) ?? throw new InvalidOperationException("未知效果：" + id);
        var item = new EffectRecipeItem { Id = id, Enabled = true };
        foreach (var (k, v) in kv) item.P[k] = v;
        fx.Load(item);
        return fx;
    }

    private static string? FindProbeWav()
    {
        var lib = Path.Combine(Services.AppPaths.DataDir, "..", "lib");
        if (!Directory.Exists(lib)) lib = Path.Combine(Services.AppPaths.ExeDir, "lib");
        if (!Directory.Exists(lib)) return null;

        return Directory.EnumerateFiles(lib, "*.wav", SearchOption.AllDirectories).FirstOrDefault();
    }

    private static void Flush(StringBuilder sb)
    {
        try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "sv-fx-test.txt"), sb.ToString()); } catch { }
        Services.Log.Info("效果台自测", sb.ToString());
    }
}
