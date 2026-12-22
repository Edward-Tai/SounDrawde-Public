using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 需求 4.10 第一层：把选中的音效按规则词表翻成中文。
/// 两种输出：写进「描述」（索引库，不动文件）、或真的改文件名（写日志可回滚）。
/// </summary>
public partial class MainWindow
{
    private void TranslateMeta()
    {
        var targets = UcsTargets();
        if (targets.Count == 0) { ShowToast("先选几条音效"); return; }

        var dlg = Dialogs.TranslateDialog.Ask(this, targets, _store);
        if (dlg is null || !dlg.Applied) return;

        int descDone = 0, renamed = 0, failed = 0;
        var logRows = new List<string>();
        var renamedMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in dlg.Rows)
        {
            if (!row.Ok) continue;

            var item = row.Item;

            // ① 写进描述（索引库）
            if (dlg.WriteDescription)
            {
                try
                {
                    var old = _meta.TryGetValue(item.FilePath, out var m) ? m : (Cat: "", Sub: "", Desc: "");
                    _db?.SetMeta(item.FilePath, old.Cat, old.Sub, row.Result);
                    _meta[item.FilePath] = (old.Cat, old.Sub, row.Result);
                    MarkAssetStale(item.FilePath);
                    descDone++;
                }
                catch (Exception ex) { failed++; CrashLog("翻译写描述失败：" + ex); }
            }

            // ② 改文件名
            if (dlg.RenameFiles)
            {
                try
                {
                    string dir = Path.GetDirectoryName(item.FilePath) ?? "";
                    string ext = Path.GetExtension(item.FilePath);

                    string baseName = row.Result.Replace(" ", "_")
                                                 .Replace("（", "").Replace("）", "");

                    foreach (char bad in Path.GetInvalidFileNameChars())
                        baseName = baseName.Replace(bad, '_');

                    if (baseName.Length == 0) baseName = "untitled";
                    if (baseName.Length > 80) baseName = baseName.Substring(0, 80);

                    string target = Path.Combine(dir, baseName + ext);

                    for (int i = 2; File.Exists(target); i++)
                        target = Path.Combine(dir, $"{baseName}_{i}{ext}");

                    string oldPath = item.FilePath;
                    File.Move(oldPath, target);
                    logRows.Add(CsvCell(oldPath) + "," + CsvCell(target));

                    _db?.RenamePath(oldPath, target);
                    if (_meta.Remove(oldPath, out var metaVal)) _meta[target] = metaVal;
                    renamedMap[oldPath] = target;
                    item.FilePath = target;
                    renamed++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.Warn("翻译", "改名失败 " + item.FilePath, ex);
                }
            }
        }

        if (logRows.Count > 0) WriteRenameLog(logRows);
        if (renamedMap.Count > 0)
        {
            _store.MigratePaths(renamedMap);
            BumpDataVersion();
        }

        RefreshUcsBadges();
        if (_detailItem is not null) RefreshDetailTags(_detailItem);
        if (_searchMode) ApplyFilter();

        ShowToast($"翻译完成：写描述 {descDone} 条，改名 {renamed} 条" + (failed > 0 ? $"，失败 {failed}" : ""));
        Log.Info("翻译", $"写描述={descDone} 改名={renamed} 失败={failed}");
    }

    private static string CsvCell(string v) => "\"" + (v ?? "").Replace("\"", "\"\"") + "\"";

    private static void WriteRenameLog(List<string> rows)
    {
        try
        {
            string path = Path.Combine(AppPaths.DataDir, "translate-log.csv");
            Directory.CreateDirectory(AppPaths.DataDir);

            if (!File.Exists(path))
                File.WriteAllText(path, "时间,原路径,新路径\n", new UTF8Encoding(true));

            var sb = new StringBuilder();
            foreach (var r in rows) sb.AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "," + r);

            File.AppendAllText(path, sb.ToString(), new UTF8Encoding(true));
        }
        catch { /* 记不上不拦主流程 */ }
    }

    /// <summary>自测（SV_TRANSLATE_TEST=1）：看几条典型命名的翻译结果。</summary>
    internal void RunTranslateProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_TRANSLATE_TEST") != "1") return;

        try
        {
            var samples = new[]
            {
                "001_FOLEY_Prop_paper",
                "AERODoor_open",
                "MAGSpel_charge_03",
                "whoosh_metal_impact_heavy",
                "gravel_footsteps_run",
                "horror_zombie_growl_02",
                "UI_button_click_short",
                "MedievalSwordHit"
            };

            foreach (var s in samples)
            {
                var t = MetaTranslate.Translate(s);
                Services.Log.Info("翻译自测", $"{s} → {(t.Result.Length == 0 ? "（无）" : t.Result)}  [认出 {t.Matched}/{t.Tokens}]");
            }

            Services.Log.Info("翻译自测", $"词表 {MetaTranslate.DictSize} 条");

            // 写描述链路：挑一条，写进去再读回来，然后恢复
            var first = _all.FirstOrDefault();
            if (first is not null && _db is not null)
            {
                var old = _meta.TryGetValue(first.FilePath, out var m) ? m : (Cat: "", Sub: "", Desc: "");
                var tr = MetaTranslate.Translate(first.DisplayName);

                _db.SetMeta(first.FilePath, old.Cat, old.Sub, tr.Result);
                var back = _db.GetMeta(first.FilePath);
                Services.Log.Info("翻译自测", $"写描述往返：{first.DisplayName} → descr=[{back.Desc}]（原 descr=[{old.Desc}]）");

                _db.SetMeta(first.FilePath, old.Cat, old.Sub, old.Desc);
            }
        }
        catch (Exception ex) { Services.Log.Warn("翻译自测", "异常", ex); }
    }
}
