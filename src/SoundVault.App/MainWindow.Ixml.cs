using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using SoundVault.App.Audio;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 需求 4.12 尾巴：把 UCS 分类写进 WAV 的 **iXML 块**（BWF bext 那条已经有了）。
/// 写之前弹预览；原文件先备份到 data/cache/ixml-backup/，日志写 data/ucs-ixml-log.csv。
/// </summary>
public partial class MainWindow
{
    private void WriteUcsToIxmlWithPreview()
    {
        var items = UcsActionTargets();
        if (items.Count == 0) { ShowToast("当前没有音效"); return; }

        var candidates = new List<(AssetItem Item, string Cat, string Sub, string Note)>();
        int noClass = 0, notWav = 0;

        foreach (var a in items)
        {
            if (!string.Equals(a.Extension, ".wav", StringComparison.OrdinalIgnoreCase)) { notWav++; continue; }

            var (cat, sub) = ResolveUcs(a.FilePath, a.DisplayName);
            if (string.IsNullOrEmpty(cat)) { noClass++; continue; }

            string note = Path.GetFileNameWithoutExtension(a.FilePath);
            candidates.Add((a, cat, sub, note));
        }

        if (candidates.Count == 0)
        {
            ShowToast("没有可写的：都要么不是 wav，要么没认出 UCS 分类");
            return;
        }

        string preview = string.Join("\n", candidates.Take(12).Select(c => $"{Path.GetFileName(c.Item.FilePath)} → {c.Cat}/{c.Sub}"));
        if (candidates.Count > 12) preview += $"\n… 还有 {candidates.Count - 12} 个";

        string msg = $"要给 {candidates.Count} 个 WAV 写入 iXML（CATEGORY / SUBCATEGORY / NOTE）。\n" +
                     (notWav > 0 ? $"跳过 {notWav} 个非 WAV；" : "") +
                     (noClass > 0 ? $" 跳过 {noClass} 个没分类的；" : "") +
                     "\n\n原文件会先备份到 data/cache/ixml-backup/，PCM 数据原样不动。\n\n" + preview +
                     "\n\n继续吗？";

        if (MessageBox.Show(this, msg, "写入 iXML", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        int ok = 0, failed = 0;
        var log = new List<string>();

        foreach (var (item, cat, sub, note) in candidates)
        {
            try
            {
                string xml = IxmlMeta.Merge(IxmlMeta.ReadIxml(item.FilePath), note, cat, sub);
                if (IxmlMeta.TryWrite(item.FilePath, xml, out string err))
                {
                    ok++;
                    log.Add(IxmlCsv(item.FilePath) + "," + IxmlCsv(cat) + "," + IxmlCsv(sub));
                }
                else
                {
                    failed++;
                    Log.Warn("iXML", $"写失败 {item.FilePath}：{err}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Log.Warn("iXML", "写异常 " + item.FilePath, ex);
            }
        }

        if (log.Count > 0) WriteIxmlLog(log);

        ShowToast($"iXML 写入完成：成功 {ok}" + (failed > 0 ? $"，失败 {failed}" : ""));
        Log.Info("iXML", $"成功={ok} 失败={failed}");
    }

    private static string IxmlCsv(string v) => "\"" + (v ?? "").Replace("\"", "\"\"") + "\"";

    private static void WriteIxmlLog(List<string> rows)
    {
        try
        {
            string path = Path.Combine(AppPaths.DataDir, "ucs-ixml-log.csv");
            Directory.CreateDirectory(AppPaths.DataDir);

            if (!File.Exists(path))
                File.WriteAllText(path, "时间,文件,一级,二级\n", new UTF8Encoding(true));

            var sb = new StringBuilder();
            foreach (var r in rows) sb.AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "," + r);

            File.AppendAllText(path, sb.ToString(), new UTF8Encoding(true));
        }
        catch { }
    }

    /// <summary>自测（SV_IXML_TEST=1）：把库里第一个 wav 复制一份，写 iXML 再读回来。</summary>
    internal void RunIxmlProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_IXML_TEST") != "1") return;

        try
        {
            var lib = _store.Libraries.FirstOrDefault();
            if (string.IsNullOrEmpty(lib) || !Directory.Exists(lib)) { Services.Log.Info("iXML自测", "没有库，跳过"); return; }

            var src = Directory.GetFiles(lib, "*.wav", SearchOption.AllDirectories).FirstOrDefault();
            if (src is null) { Services.Log.Info("iXML自测", "库里没有 wav"); return; }

            string tmp = Path.Combine(Path.GetTempPath(), "sv-ixml-test.wav");
            File.Copy(src, tmp, overwrite: true);

            long before = new FileInfo(tmp).Length;
            var beforeInfo = AudioClip.OpenReader(tmp);
            long framesBefore = beforeInfo?.Length ?? 0;
            beforeInfo?.Dispose();

            string? orig = IxmlMeta.ReadIxml(tmp);
            string mergedXml = IxmlMeta.Merge(orig, "测试NOTE", "AMBIENCE", "AMBInt");
            bool wrote = IxmlMeta.TryWrite(tmp, mergedXml, out string err);
            string? back = IxmlMeta.ReadIxml(tmp);
            long after = new FileInfo(tmp).Length;

            var afterInfo = AudioClip.OpenReader(tmp);
            long framesAfter = afterInfo?.Length ?? 0;
            afterInfo?.Dispose();

            Services.Log.Info("iXML自测",
                $"写入={wrote}{(wrote ? "" : "（" + err + "）")} 字节 {before}→{after}，帧数 {framesBefore}→{framesAfter}，" +
                $"读回={(back is null ? "（空）" : back.Replace("\n", " "))}");

            // 再写一次：应走「替换」而不是叠加
            string mergedXml2 = IxmlMeta.Merge(IxmlMeta.ReadIxml(tmp), "第二次", "FOLEY", "FOLEYProp");
            bool again = IxmlMeta.TryWrite(tmp, mergedXml2, out string err2);
            long after2 = new FileInfo(tmp).Length;
            Services.Log.Info("iXML自测", $"二次写入={again}{(again ? "" : "（" + err2 + "）")} 字节 {after}→{after2}");

            File.Delete(tmp);
        }
        catch (Exception ex) { Services.Log.Warn("iXML自测", "异常", ex); }
    }
}
