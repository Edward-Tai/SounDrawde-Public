using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 页签恢复自测（`SV_TABS_TEST=1`）：
/// 把 owner 走的那条路径用代码复现一遍 —— 文件夹视图 → 找相似（新页签）→ 切回文件夹页签 → 切回相似页签，
/// 每一步都检查 `_viewKind` 和标题，结果写 `%TEMP%\sv-tabs-test.txt`。
///
/// 为什么要写它：这两个 bug 都是"切页签后视图没变"，靠人点 + 截图来回确认太慢。
/// </summary>
public partial class MainWindow
{
    private void RunTabsProbe()
    {
        var lines = new List<string>();

        void Say(string s)
        {
            lines.Add(s);
            Services.Log.Info("页签自测", s);
        }

        try
        {
            // ── 准备：找一个真实存在的文件夹（库里挑第一个有文件的目录） ──
            var folder = _db?.FilesAll()
                .Select(f => f.Dir)
                .FirstOrDefault(d => !string.IsNullOrEmpty(d) && Directory.Exists(d));

            if (folder is null)
            {
                Say("跳过：库里没有可用文件夹");
                return;
            }

            Say($"① 打开文件夹 {folder}");
            SwitchToPath(folder);
            Say($"   kind={_viewKind} 标题={ContentTitle?.Text} 页签数={_tabs.Count}");

            // 保证当前页签就是"文件夹页签"
            CaptureActiveTab();
            int folderTab = _activeTab;

            // ── ② 模拟「找相似音效…」：开一个 similar 页签 ──
            var anchor = _db!.FilesAll().FirstOrDefault(f => f.Dir.Equals(folder, StringComparison.OrdinalIgnoreCase))?.Path
                         ?? _db.FilesAll().FirstOrDefault()?.Path;

            if (anchor is null)
            {
                Say("跳过：库是空的");
                return;
            }

            var similarTab = new ViewTab
            {
                Title = "相似：" + Path.GetFileNameWithoutExtension(anchor),
                Kind = "similar",
                SimilarTo = anchor,
                SimilarPaths = string.Join("|", _db.FilesAll().Take(30).Select(f => f.Path))
            };

            Say($"② 打开相似页签 anchor={Path.GetFileName(anchor)}");
            OpenViewInNewTab(similarTab);
            Say($"   kind={_viewKind} 标题={ContentTitle?.Text} 页签数={_tabs.Count} 活动={_activeTab}");

            // ── ③ 切回文件夹页签（Tab_Click 的等价动作） ──
            Say("③ 点回文件夹页签");
            CaptureActiveTab();
            _activeTab = folderTab;
            ApplyTab(_tabs[_activeTab]);
            bool ok1 = _viewKind == ViewKind.Folder;
            Say($"   kind={_viewKind} 标题={ContentTitle?.Text} → {(ok1 ? "PASS" : "FAIL")}");

            // ── ④ 再切回相似页签 ──
            Say("④ 点回相似页签");
            CaptureActiveTab();
            _activeTab = _tabs.FindIndex(t => t.Kind == "similar");
            ApplyTab(_tabs[_activeTab]);
            bool ok2 = _viewKind == ViewKind.Similar;
            Say($"   kind={_viewKind} 标题={ContentTitle?.Text} → {(ok2 ? "PASS" : "FAIL")}");

            Say(ok1 && ok2 ? "结果：两处都 PASS" : "结果：有 FAIL，详见上面步骤");
        }
        catch (Exception ex)
        {
            Say("自测异常：" + ex);
        }
        finally
        {
            try
            {
                File.WriteAllLines(Path.Combine(Path.GetTempPath(), "sv-tabs-test.txt"), lines);
            }
            catch { }
        }
    }
}
