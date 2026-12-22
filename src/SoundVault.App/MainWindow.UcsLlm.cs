using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 「AI 建议 UCS 分类」（v1.0.4.5）：把选中素材的名字交给 LLM，让它按 UCS 一级表挑分类 + 拟一个二级。
///
/// 安全边界（很重要）：
///  · 只用**素材名字**，不发音频、不发路径以外的信息
///  · 结果先给**预览确认**，用户点头才写库；写库只改索引里的 UCS 字段，不动文件
///  · 一级分类必须落在官方 82 类里（提示词里强制，本地再校验一次），不在表里的整条丢掉
/// </summary>
public partial class MainWindow
{
    private async void SuggestUcsWithLlm()
    {
        var targets = UcsTargets();
        if (targets.Count == 0) { ShowToast("先选几条音效"); return; }

        var settings = _store.ToLlmSettings();

        if (!settings.Ready)
        {
            ShowToast("还没配翻译引擎（设置 → AI 与语义），不配也能手动填 UCS");
            return;
        }

        var batch = targets.Take(30).ToList();
        var names = batch.Select(t => t.DisplayName).ToList();
        var categories = Services.UcsData.Categories;

        try
        {
            ShowToast($"正在让模型看这 {batch.Count} 条的名字…");

            var list = await Task.Run(() => UcsPrompt.SuggestAsync(settings, names, categories, CancellationToken.None));

            // 本地再校验：一级必须在官方表里
            var allowed = new HashSet<string>(categories, StringComparer.OrdinalIgnoreCase);
            list = list.Where(s => allowed.Contains(s.Cat)).ToList();

            if (list.Count == 0)
            {
                ShowToast("模型没给出可用的分类（或这家模型不支持这种格式）");
                return;
            }

            var preview = string.Join("\n", list.Take(6)
                .Select(s => $"· {batch[s.Index - 1].DisplayName} → {s.Cat} / {(s.Sub.Length > 0 ? s.Sub : "（空）")}"));

            var answer = MessageBox.Show(
                $"模型建议了 {list.Count} 条分类（只写索引里的 UCS 字段，不动文件）：\n\n{preview}" +
                (list.Count > 6 ? "\n…" : "") + "\n\n要写入吗？",
                "AI 建议 UCS 分类", MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (answer != MessageBoxResult.Yes)
            {
                ShowToast("已取消，什么都没改");
                return;
            }

            int applied = 0;

            foreach (var s in list)
            {
                var item = batch[s.Index - 1];
                var old = _meta.TryGetValue(item.FilePath, out var m) ? m : (Cat: "", Sub: "", Desc: "");

                _db?.SetMeta(item.FilePath, s.Cat, s.Sub, old.Desc);
                _meta[item.FilePath] = (s.Cat, s.Sub, old.Desc);
                MarkAssetStale(item.FilePath);
                applied++;
            }

            Log.Action("ucs", $"ai-suggest applied={applied} model={settings.ProviderId}/{settings.Model}");
            ShowToast($"已写入 {applied} 条 UCS 分类（可在右栏「详细信息」核对，也可手动改）");

            if (_detailItem is not null) ShowDetail(_detailItem);
        }
        catch (Exception ex)
        {
            Log.Warn("UCS", "AI 建议失败", ex);
            ShowToast("模型调用失败：" + ex.Message);
        }
    }
}
