using System;
using System.Linq;

namespace SoundVault.App;

/// <summary>自测（SV_CONCEPT_TEST=1）：概念联想有没有把「可能相关」补出来。</summary>
public partial class MainWindow
{
    internal void RunConceptProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_CONCEPT_TEST") != "1") return;

        try
        {
            void Try(string q)
            {
                SearchBox.Text = q;
                RunSearchNow();

                int hits = _view.Count - _relatedCount;
                Services.Log.Info("联想自测",
                    $"查询「{q}」→ 显示 {_view.Count} 条（命中 {hits} · 可能相关 {_relatedCount}）；" +
                    "前几条=" + string.Join(", ", _view.Take(4).Select(x => x.DisplayName)));
            }

            var kw = Services.Concepts.KeywordsFor(new[] { "中世纪" });
            var byKw = _all.Count(a => kw.Any(k => a.DisplayName.Contains(k, StringComparison.OrdinalIgnoreCase)));
            Services.Log.Info("联想自测", $"概念词表：中世纪 → {kw.Count} 个关键词（{string.Join("/", kw.Take(6))}），库内名字命中 {byKw} 条");

            Try("车辆");     // 概念 → car/vehicle，库里 VEHCar_pass 应该被补进来
            Try("恐怖");     // 概念 → horror/zombie/…，库里可能一条都没有
            Try("工业");     // 工业 → clank/press，字面肯定搜不到，应作为「可能相关」
            Try("中世纪");   // 概念 → medieval/tavern，应作为「可能相关」补出来
            Try("开门");     // 同义词 → door open，AERODoor_open 应精确命中
        }
        catch (Exception ex) { Services.Log.Warn("联想自测", "失败", ex); }
    }
}
