using System;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// v1.0.4 自测：跨页签的「定位到当前选中」和「Alt+←/→」。
/// 用法：设环境变量 SV_TABNAV_TEST=1 启动，跑完写 %TEMP%\sv-tabnav.txt。
///
/// 场景（owner 描述的原样）：
///   1. 搜「拔刀」→ 点第一条 → 记录
///   2. 搜「打斗」→ 点第一条 → 记录
///   3. 回到「拔刀」页签、清掉选中 → 按 ⌖ → 应该切回「打斗」页签并选中那条
///   4. Alt+← → 回到「拔刀」页签的那条；Alt+→ → 再回到「打斗」那条
/// </summary>
public partial class MainWindow
{
    private async void RunTabNavProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_TABNAV_TEST") != "1") return;

        var sb = new System.Text.StringBuilder();
        string outFile = Path.Combine(Path.GetTempPath(), "sv-tabnav.txt");

        void Line(string s) { sb.AppendLine(s); }

        async System.Threading.Tasks.Task Idle(int ms = 220)
            => await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background).Task
               .ContinueWith(_ => System.Threading.Tasks.Task.Delay(ms)).Unwrap();

        try
        {
            await Idle(600);

            // ① 搜「拔刀」，点第一条
            OpenViewInNewTab(new ViewTab { Title = "拔刀", Kind = "search", Query = "拔刀" });
            await Idle();
            Line($"① 拔刀页签: 整库={_all.Count} 结果={_view.Count} 首条={(_view.FirstOrDefault()?.DisplayName ?? "无")}");
            if (_view.Count > 0)
            {
                _selection.SelectOnly(_view.First());
                ApplySelection();
                await Idle(120);
            }
            string aPath = _selected.FirstOrDefault()?.FilePath ?? "";

            // ② 搜「打斗」，点第一条
            OpenViewInNewTab(new ViewTab { Title = "打斗", Kind = "search", Query = "打斗" });
            await Idle();
            Line($"② 打斗页签: 整库={_all.Count} 结果={_view.Count} 首条={(_view.FirstOrDefault()?.DisplayName ?? "无")}");
            if (_view.Count > 0)
            {
                _selection.SelectOnly(_view.First());
                ApplySelection();
                await Idle(120);
            }
            string bPath = _selected.FirstOrDefault()?.FilePath ?? "";
            Line($"② 记录: navBack={_history.BackCount}");

            // ③ 切回拔刀页签并清掉选中，然后按 ⌖
            int ai = _tabs.FindIndex(t => t.Query == "拔刀");
            if (ai >= 0) { _activeTab = ai; ApplyTab(_tabs[ai], remember: false); RefreshTabRows(); }
            await Idle();
            _selection.Clear();
            _selected.Clear();
            ApplySelection();
            await Idle(120);
            Line($"③ 切回拔刀后: active={_tabs[_activeTab].Title} 选中={_selected.Count}");

            LocateCurrent();
            await Idle(700);
            Line($"③ 按⌖后: active={_tabs[_activeTab].Title} 查询={SearchBox?.Text} " +
                 $"选中={( _selected.FirstOrDefault()?.DisplayName ?? "无")}");

            // ④ Alt+← / Alt+→
            NavBack();
            await Idle(600);
            Line($"④ Alt+← 后: active={_tabs[_activeTab].Title} 选中={(_selected.FirstOrDefault()?.DisplayName ?? "无")}");

            NavForward();
            await Idle(600);
            Line($"④ Alt+→ 后: active={_tabs[_activeTab].Title} 选中={(_selected.FirstOrDefault()?.DisplayName ?? "无")}");

            Line($"期望: A={System.IO.Path.GetFileNameWithoutExtension(aPath)} B={System.IO.Path.GetFileNameWithoutExtension(bPath)}");
            Line("done");
        }
        catch (Exception ex)
        {
            Line("异常: " + ex);
        }
        finally
        {
            try { File.WriteAllText(outFile, sb.ToString(), System.Text.Encoding.UTF8); } catch { }
        }
    }
/// <summary>自测：点群组列表第一项，内容区是否真的切过去（SV_GROUP_TEST=1）。</summary>
    private async void RunGroupProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_GROUP_TEST") != "1") return;

        var sb = new System.Text.StringBuilder();
        void Line(string s) => sb.AppendLine(s);

        try
        {
            await System.Threading.Tasks.Task.Delay(1200);
            ShowSidePane("groups", save: false);
            Line($"切到群组页: 列表数={CollectionList.Items.Count} 群组总数={_store.Collections.Count}");

            if (CollectionList.Items.Count > 0)
            {
                string before = ContentTitle?.Text ?? "";
                CollectionList.SelectedIndex = 0;
                await System.Threading.Tasks.Task.Delay(900);
                Line($"点第0项后: 标题「{before}」→「{ContentTitle?.Text}」 视图={_viewKind} 条数={_view.Count} 群组={_currentCollection?.Name ?? "无"}");
            }

            var col = new SoundVault.App.Services.Collection { Name = "探针群组" };
            foreach (var a in _all.Take(2)) col.Paths.Add(a.FilePath);
            _store.Collections.Add(col);
            RefreshCollections();
            await System.Threading.Tasks.Task.Delay(500);
            Line($"新增含 {col.Paths.Count} 条的群组后: 列表数={CollectionList.Items.Count}");
            CollectionList.SelectedIndex = CollectionList.Items.Count - 1;
            await System.Threading.Tasks.Task.Delay(900);
            Line($"点它之后: 标题=「{ContentTitle?.Text}」 视图={_viewKind} 条数={_view.Count}");
            Line("done");
        }
        catch (Exception ex) { Line("异常: " + ex); }
        finally
        {
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "sv-group.txt"), sb.ToString(), System.Text.Encoding.UTF8); } catch { }
        }
    }

    /// <summary>
    /// 自测「从群组中移除」是否真的生效（SV_EXCLUDE_TEST=1）：
    /// 逐个群组打开，记录"排除前条数 / 排除后条数 / 被排除的文件是否还在列表里"。
    /// 结果写到 %TEMP%\sv-exclude.txt。
    /// </summary>
    private string CardsText()
        => _subFolders.Count == 0
            ? "(无卡片)"
            : string.Join("，", _subFolders.Select(f => $"{f.Name}={f.FileCount}"));

    private async void RunExcludeProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_EXCLUDE_TEST") != "1") return;

        var sb = new System.Text.StringBuilder();

        try
        {
            await System.Threading.Tasks.Task.Delay(1500);

            foreach (var col in _store.Collections.ToList())
            {
                if (col.Folders.Count == 0 && col.Paths.Count == 0 &&
                    !_store.Collections.Any(x => string.Equals(x.ParentId, col.Id, StringComparison.OrdinalIgnoreCase))) continue;

                LoadCollectionView(col);
                await System.Threading.Tasks.Task.Delay(700);
                sb.AppendLine($"[{col.Name}] 根视图: 显示 {_view.Count} 条（成员 {col.Paths.Count}，左栏计数 {CollectionTotalCount(col)}，卡片 {CardsText()}）");

                if (col.Folders.Count > 0)
                {
                    LoadCollectionView(col, col.Folders[0]);
                    await System.Threading.Tasks.Task.Delay(700);
                    sb.AppendLine($"[{col.Name}] 文件夹视图: 显示 {_view.Count} 条（左栏计数 {CollectionTotalCount(col)}，卡片 {CardsText()}）");

                    // 真的删一条，看三处数字是否一起减 1
                    if (_view.Count > 0)
                    {
                        string victim = _view[0].FilePath;
                        int before = _view.Count;
                        RemoveOneFromGroup(col, new[] { victim });
                        await System.Threading.Tasks.Task.Delay(900);

                        bool stillThere = _view.Any(v => string.Equals(v.FilePath, victim, StringComparison.OrdinalIgnoreCase));
                        sb.AppendLine($"[{col.Name}] 移除「{System.IO.Path.GetFileName(victim)}」后: {before} → 显示 {_view.Count} 条" +
                                      $"（左栏计数 {CollectionTotalCount(col)}，卡片 {CardsText()}，那条还在吗：{(stillThere ? "★ 还在" : "已消失")}）");
                    }
                }
            }
        }
        catch (Exception ex) { sb.AppendLine("异常: " + ex); }

        try { System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sv-exclude.txt"), sb.ToString()); }
        catch { }
    }
}
