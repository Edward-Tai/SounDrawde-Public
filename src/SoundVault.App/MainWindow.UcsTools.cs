using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// UCS 的两件"交付向"工具（v1.0.4.3）：
///   ① 导出 UCS 清单（CSV，给别人审）
///   ② 按 UCS 重命名成 `CatID_原名`（有预览、有日志、可撤销）
/// 只动文件名/清单，绝不改音频内容。
/// </summary>
public partial class MainWindow
{
    private string UcsRenameLogPath => Path.Combine(AppPaths.DataDir, "ucs-rename-log.csv");

    private List<AssetItem> UcsActionTargets()
        => _selected.Count > 0 ? _selected.ToList() : _all.ToList();

    // ── ① 导出清单 ───────────────────────────────────────────
    private void ExportUcsCsv()
    {
        var items = UcsActionTargets();
        if (items.Count == 0) { ShowToast("当前没有音效可导出"); return; }

        var dlg = new SaveFileDialog
        {
            Title = "导出 UCS 清单",
            Filter = "CSV 清单 (*.csv)|*.csv",
            FileName = Lang.T("声渊UCS清单_") + $"{DateTime.Now:yyyyMMdd_HHmm}.csv",
            AddExtension = true
        };
        if (dlg.ShowDialog(this) != true) return;

        var rows = new List<string>
        {
            "路径,文件名,UCS一级,UCS二级,一级中文,二级中文,描述,时长秒,采样率,声道,位深,格式,评分,标签"
        };

        foreach (var a in items)
        {
            var (cat, sub) = ResolveUcs(a.FilePath, a.DisplayName);
            string catCn = string.IsNullOrEmpty(cat) ? "" : Ucs.ChineseName(cat);
            string subCn = string.IsNullOrEmpty(sub) || string.IsNullOrEmpty(cat)
                ? ""
                : (Ucs.FindSub(cat, sub)?.Cn ?? "");

            rows.Add(string.Join(",", new[]
            {
                Csv(a.FilePath),
                Csv(Path.GetFileName(a.FilePath)),
                Csv(cat),
                Csv(sub),
                Csv(catCn),
                Csv(subCn),
                Csv(DescOf(a.FilePath)),
                (a.DurationMs / 1000.0).ToString("0.###"),
                a.SampleRate.ToString(),
                a.Channels.ToString(),
                a.Bits.ToString(),
                Csv(a.Extension.TrimStart('.')),
                a.Rating.ToString(),
                Csv(string.Join(" ", a.Tags))
            }));
        }

        try
        {
            File.WriteAllText(dlg.FileName, string.Join("\r\n", rows), new UTF8Encoding(true));
            Services.Log.Info("UCS", $"导出清单 {items.Count} 条 → {dlg.FileName}");
            ShowToast($"已导出 {items.Count} 条到 {(Path.GetFileName(dlg.FileName))}");
        }
        catch (Exception ex)
        {
            CrashLog("导出 UCS 清单失败：" + ex);
            ShowToast("导出失败：文件被占用？");
        }
    }

    // ── ② 按 UCS 重命名 ─────────────────────────────────────
    private void RenameToUcsWithPreview()
    {
        var items = UcsActionTargets();
        if (items.Count == 0) { ShowToast("当前没有音效可改名"); return; }

        var plan = new List<(string Old, string New)>();
        int skipped = 0;

        foreach (var a in items)
        {
            var (cat, sub) = ResolveUcs(a.FilePath, a.DisplayName);
            if (string.IsNullOrEmpty(cat) || string.Equals(cat, Ucs.Uncategorized, StringComparison.OrdinalIgnoreCase))
            {
                skipped++;
                continue;
            }

            string catId = Ucs.FindSub(cat, sub)?.CatId ?? cat;
            string dir = Path.GetDirectoryName(a.FilePath) ?? "";
            string fileName = Path.GetFileName(a.FilePath);

            if (fileName.StartsWith(catId + "_", StringComparison.OrdinalIgnoreCase))
            {
                skipped++;
                continue;
            }

            string newName = $"{catId}_{fileName}";
            string target = Path.Combine(dir, newName);

            if (File.Exists(target) || string.Equals(target, a.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                skipped++;
                continue;
            }

            plan.Add((a.FilePath, target));
        }

        if (plan.Count == 0)
        {
            ShowToast(skipped > 0 ? "没有需要改名的（都已带 CatID 或无法分类）" : "没有可改名的");
            return;
        }

        var preview = new StringBuilder();
        foreach (var (oldP, newP) in plan.Take(12))
            preview.AppendLine($"  {Path.GetFileName(oldP)}\n    → {Path.GetFileName(newP)}");
        if (plan.Count > 12) preview.AppendLine($"  … 还有 {plan.Count - 12} 个");

        bool ok = Dialogs.MessageDialog.Confirm(this, "按 UCS 重命名",
            $"会给 {plan.Count} 个文件在名字前面加上 UCS 的 CatID（磁盘上的文件名会变，内容不动）。\n" +
            (skipped > 0 ? $"跳过 {skipped} 个（已带 CatID / 未分类 / 重名）。\n\n" : "\n") +
            preview + "\n可以在「右键 → 撤销上次 UCS 重命名」撤回。",
            "开始改名", "取消");

        if (!ok) return;

        int done = 0;
        var logs = new List<string> { "old,new,time" };

        foreach (var (oldP, newP) in plan)
        {
            try
            {
                File.Move(oldP, newP);
                logs.Add($"{Csv(oldP)},{Csv(newP)},{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                done++;
            }
            catch (Exception ex)
            {
                CrashLog("改名失败：" + ex);
            }
        }

        try
        {
            // 日志按行追加，最后一行永远是最新的一批；撤销只看最后一批
            var existing = File.Exists(UcsRenameLogPath) ? File.ReadAllLines(UcsRenameLogPath).Skip(1).ToList() : new List<string>();
            File.WriteAllLines(UcsRenameLogPath, new[] { "old,new,time" }.Concat(existing).Concat(logs.Skip(1)),
                               new UTF8Encoding(true));
        }
        catch (Exception ex) { CrashLog("写改名日志失败：" + ex); }

        Services.Log.Info("UCS", $"改名 {done} 个（跳过 {skipped}）");
        ShowToast($"已改名 {done} 个，正在重建索引…");
        RebuildIndex();
    }

    // ── ③ 写回 BWF（bext.Description）────────────────────────
    private string BwfLogPath => Path.Combine(AppPaths.DataDir, "ucs-bwf-log.csv");

    /// <summary>把 UCS 分类写进 WAV 的 bext.Description（只写已有 bext 的文件，原地改 256 字节）。</summary>
    private void WriteUcsToBwfWithPreview()
    {
        var items = UcsActionTargets();
        if (items.Count == 0) { ShowToast("当前没有音效"); return; }

        var candidates = new List<(AssetItem Item, string Text)>();
        int noBext = 0, noClass = 0;

        foreach (var a in items)
        {
            if (!string.Equals(a.Extension, ".wav", StringComparison.OrdinalIgnoreCase)) continue;

            var (cat, sub) = ResolveUcs(a.FilePath, a.DisplayName);
            if (string.IsNullOrEmpty(cat) || string.Equals(cat, Ucs.Uncategorized, StringComparison.OrdinalIgnoreCase))
            {
                noClass++;
                continue;
            }

            if (!BwfMeta.HasBext(a.FilePath)) { noBext++; continue; }

            string text = string.IsNullOrEmpty(sub) ? cat : $"{cat}/{sub}";
            string desc = DescOf(a.FilePath);
            if (!string.IsNullOrWhiteSpace(desc)) text += " - " + desc.Trim();

            candidates.Add((a, text));
        }

        if (candidates.Count == 0)
        {
            ShowToast($"没有可写的：{noBext} 个 WAV 没有 bext 块，{noClass} 个还没分类");
            return;
        }

        var preview = new StringBuilder();
        foreach (var (a, text) in candidates.Take(10))
            preview.AppendLine($"  {Path.GetFileName(a.FilePath)}\n    → {text}");
        if (candidates.Count > 10) preview.AppendLine($"  … 还有 {candidates.Count - 10} 个");

        bool ok = Dialogs.MessageDialog.Confirm(this, "写入 BWF 描述",
            $"会把 UCS 分类写进 {candidates.Count} 个 WAV 的 bext.Description（原地改 256 字节，体不动）。\n" +
            (noBext + noClass > 0 ? $"跳过 {noBext} 个没有 bext 的、{noClass} 个未分类的。\n\n" : "\n") +
            preview + "\n原来的 Description 会记进 ucs-bwf-log.csv。",
            "写入", "取消");

        if (!ok) return;

        int done = 0;
        var logs = new List<string> { "path,old,new,time" };

        foreach (var (a, text) in candidates)
        {
            if (!BwfMeta.TryWriteDescription(a.FilePath, text, out string oldValue)) continue;
            logs.Add($"{Csv(a.FilePath)},{Csv(oldValue)},{Csv(text)},{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            done++;
        }

        try
        {
            var existing = File.Exists(BwfLogPath) ? File.ReadAllLines(BwfLogPath).Skip(1).ToList() : new List<string>();
            File.WriteAllLines(BwfLogPath, new[] { "path,old,new,time" }.Concat(existing).Concat(logs.Skip(1)),
                               new UTF8Encoding(true));
        }
        catch (Exception ex) { CrashLog("写 BWF 日志失败：" + ex); }

        Services.Log.Info("UCS", $"写 BWF 描述 {done} 个");
        ShowToast($"已写入 {done} 个文件的 BWF 描述");
    }

    // ── ④ 按 UCS 整理一份副本（不动原件）───────────────────
    private void OrganizeCopyByUcs()
    {
        var items = UcsActionTargets();
        if (items.Count == 0) { ShowToast("当前没有音效"); return; }

        var dlg = new OpenFolderDialog { Title = $"把 {items.Count} 个音效按 UCS 复制到…" };
        if (dlg.ShowDialog(this) != true) return;

        string root = dlg.FolderName;
        int copied = 0, skipped = 0;
        var errors = new List<string>();

        foreach (var a in items)
        {
            var (cat, sub) = ResolveUcs(a.FilePath, a.DisplayName);
            if (string.IsNullOrEmpty(cat) || string.Equals(cat, Ucs.Uncategorized, StringComparison.OrdinalIgnoreCase))
            {
                skipped++;
                continue;
            }

            string dir = Path.Combine(root, cat);
            if (!string.IsNullOrEmpty(sub)) dir = Path.Combine(dir, sub.Replace('/', '_'));

            try
            {
                Directory.CreateDirectory(dir);
                string target = UniquePath(dir, Path.GetFileNameWithoutExtension(a.FilePath), Path.GetExtension(a.FilePath));
                File.Copy(a.FilePath, target, overwrite: false);
                copied++;
            }
            catch (Exception ex)
            {
                CrashLog("按 UCS 复制失败：" + ex);
                errors.Add(a.DisplayName);
            }
        }

        Services.Log.Info("UCS", $"按 UCS 复制 {copied} 个 → {root}（跳过 {skipped}）");
        ShowToast(errors.Count > 0
            ? $"复制 {copied} 个，{skipped} 个未分类跳过，{errors.Count} 个失败"
            : $"复制 {copied} 个到 UCS 目录结构，{skipped} 个未分类跳过");
    }

    // ── ⑤ UCS 覆盖统计 ───────────────────────────────────────
    private void ShowUcsStats()
    {
        var rows = _db?.FilesAllLight() ?? new List<FileRow>();
        if (rows.Count == 0) { ShowToast("索引里还没有音效"); return; }

        var catCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int uncategorized = 0;

        foreach (var r in rows)
        {
            var (cat, _) = ResolveUcs(r.Path, r.Name);
            if (string.Equals(cat, Ucs.Uncategorized, StringComparison.OrdinalIgnoreCase)) { uncategorized++; continue; }
            catCount[cat] = catCount.TryGetValue(cat, out var n) ? n + 1 : 1;
        }

        int total = rows.Count;
        int classified = total - uncategorized;

        var sb = new StringBuilder();
        sb.AppendLine($"共 {total} 个音效：已分类 {classified} 个（{Percent(classified, total)}），未分类 {uncategorized} 个。");
        sb.AppendLine();

        foreach (var item in Ucs.Categories
                     .Where(c => c.Id != Ucs.Uncategorized)
                     .Select(c => (Id: c.Id, Cn: c.Cn))
                     .OrderByDescending(c => catCount.TryGetValue(c.Id, out var n) ? n : 0))
        {
            if (!catCount.TryGetValue(item.Id, out var n) || n == 0) continue;
            sb.AppendLine($"  {item.Id} {item.Cn}：{n} 条（{Percent(n, total)}）");
            if (sb.Length > 2800) { sb.AppendLine("  …"); break; }
        }

        if (catCount.Count == 0) sb.AppendLine("  （还没有任何一条被分类）");

        Dialogs.MessageDialog.Show(this, "UCS 覆盖统计", sb.ToString());

        static string Percent(int a, int b) => b <= 0 ? "0%" : $"{a * 100.0 / b:0.#}%";
    }

    // ── ⑥ 自己的词表（CSV）────────────────────────────────
    private void EditUcsVocab()
    {
        string path = Path.Combine(AppPaths.DataDir, "ucs-categories.csv");

        try
        {
            if (!File.Exists(path))
                File.WriteAllText(path,
                    "# 自己加的 UCS 二级：一级,二级,中文（一级必须是官方那 82 个之一）\r\n" +
                    "# 例：DOORS,电子锁,电子锁\r\n",
                    new UTF8Encoding(true));

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            ShowToast("改完保存，重启声渊生效");
        }
        catch (Exception ex)
        {
            CrashLog("打开词表失败：" + ex);
            ShowToast("打开失败：" + path);
        }
    }

    private void UndoLastUcsRename()
    {
        if (!File.Exists(UcsRenameLogPath)) { ShowToast("没有可撤销的改名记录"); return; }

        string[] lines;
        try { lines = File.ReadAllLines(UcsRenameLogPath); }
        catch (Exception ex) { CrashLog("读改名日志失败：" + ex); return; }

        var entries = lines.Skip(1).Where(l => l.Trim().Length > 0).ToList();
        if (entries.Count == 0) { ShowToast("改名记录是空的"); return; }

        if (!Dialogs.MessageDialog.Confirm(this, "撤销 UCS 重命名",
                $"撤回最近一次「按 UCS 重命名」（{entries.Count} 个文件），把名字前面的 CatID 去掉？",
                "撤销", "取消"))
            return;

        int n = 0;
        foreach (var line in entries)
        {
            var parts = SplitCsv(line);
            if (parts.Count < 2) continue;

            string oldP = parts[0], newP = parts[1];
            try
            {
                if (!File.Exists(newP)) continue;
                if (File.Exists(oldP)) continue;      // 原名已存在，别覆盖
                File.Move(newP, oldP);
                n++;
            }
            catch (Exception ex) { CrashLog("撤销改名失败：" + ex); }
        }

        try { File.Delete(UcsRenameLogPath); } catch { }

        Services.Log.Info("UCS", $"撤销改名 {n} 个");
        ShowToast($"已撤销 {n} 个，正在重建索引…");
        RebuildIndex();
    }

    /// <summary>极简 CSV 拆行（只处理本工具自己写出去的格式）。</summary>
    private static List<string> SplitCsv(string line)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else quoted = false;
                }
                else sb.Append(c);
            }
            else
            {
                if (c == '"') quoted = true;
                else if (c == ',') { list.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(c);
            }
        }

        list.Add(sb.ToString());
        return list;
    }
}


