using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using SoundVault.App.Models;

namespace SoundVault.App;

/// <summary>
/// 自检探针：<c>SV_NAV_TEST=1</c> 时启动后自动跑一遍「选中历史 / 定位 / 左栏折叠」，
/// 结果写到 <c>%TEMP%\sv-nav.txt</c> 再自动退出。和 SV_RESIZE_TEST / SV_GRIP_LOG 是同一套路子。
/// 只在探针模式下生效，正常启动完全不跑。
/// </summary>
public partial class MainWindow
{
    private void RunNavProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_NAV_TEST") != "1") return;

        var sb = new StringBuilder();
        int ticks = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            if (++ticks > 80) { timer.Stop(); sb.AppendLine("TIMEOUT 等不到扫描完成"); Finish(); return; }
            if (_all.Count < 2) return;

            timer.Stop();
            try { ProbeBody(sb); }
            catch (Exception ex) { sb.AppendLine("EXCEPTION " + ex.GetType().Name + ": " + ex.Message); }
            Finish();
        };
        timer.Start();

        void Finish()
        {
            try
            {
                sb.AppendLine("sidebarCollapsed_after=" + _sidebarCollapsed);
                sb.AppendLine("storeSidebarCollapsed=" + _store.SidebarCollapsed);
                sb.AppendLine("navBack=" + _history.BackCount + " navForward=" + _history.ForwardCount);
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "sv-nav.txt"), sb.ToString(), Encoding.UTF8);
                Services.Log.Info("导航探针", "完成，写入 sv-nav.txt");
            }
            catch { }
            Application.Current.Shutdown();
        }
    }

    private void ProbeBody(StringBuilder sb)
    {
        var items = _all.ToList();
        sb.AppendLine("assets_in_view=" + items.Count);
        sb.AppendLine("view=" + _viewKind + " folder=" + (_currentFolder?.Name ?? "(root)"));

        // ① 连选三个 → 历史应该记三步
        Pick(items[0]);
        Pick(items[1]);
        Pick(items[2]);
        var third = _selected.FirstOrDefault();
        sb.AppendLine($"step1_history={_history.BackCount} third={third?.DisplayName}");

        // ② 后退一步 → 应回到第二个（三个互不相同才说明真退了）
        NavBack();
        var back = _selected.FirstOrDefault();
        sb.AppendLine($"step2_back_ok={SamePath(back?.FilePath, items[1].FilePath)} got={back?.DisplayName} expect={items[1].DisplayName}");
        sb.AppendLine($"step2_forwardDepth={_history.ForwardCount}");

        // ③ 前进 → 回到第三个
        NavForward();
        var fwd = _selected.FirstOrDefault();
        sb.AppendLine($"step3_forward_ok={SamePath(fwd?.FilePath, third?.FilePath)} got={fwd?.DisplayName}");

        // ④ 同一个音效连点两下 → 不重复记
        int before = _history.BackCount;
        Pick(third!);
        Pick(third!);
        sb.AppendLine($"step4_no_dup={_history.BackCount == before} depth={_history.BackCount}");

        // ⑤ 跨文件夹：选好一个，切到别的文件夹（选中被清空），再后退 → 应切回原文件夹并选中它
        if (_subFolders.Count >= 2)
        {
            var folderA = _subFolders[0];
            var folderB = _subFolders[1];
            OpenFolder(folderA);
            if (_all.Count > 0)
            {
                var a0 = _all[0];
                Pick(a0);
                OpenFolder(folderB);
                sb.AppendLine($"step5_inB_sel={_selected.Count} inB_count={_all.Count} folder={_currentFolder?.Name}");
                NavBack();
                sb.AppendLine($"step5_crossview_ok={SamePath(_selected.FirstOrDefault()?.FilePath, a0.FilePath)} folderNow={_currentFolder?.Name}");
            }
            else sb.AppendLine("step5 SKIP A 里没有音效");
        }
        else sb.AppendLine($"step5 SKIP 子文件夹只有 {_subFolders.Count} 个");

        // ⑥ 定位（⌖）：选中一条，装成"滚远了"（不改选中），按一下应该还是它
        if (_selected.Count > 0)
        {
            var keep = _selected.First();
            LocateCurrent();
            sb.AppendLine($"step6_locate_ok={SamePath(_selected.FirstOrDefault()?.FilePath, keep.FilePath)}");
        }

        // ⑦ 左栏折叠 / 展开 / 记忆
        double w0 = SidebarColumn.ActualWidth;
        ToggleSidebar();
        sb.AppendLine($"step7_collapsed={_sidebarCollapsed} width={SidebarColumn.Width.Value:0} vis={SidebarPanel.Visibility} splitter={SidebarSplitter?.Visibility} saved={_store.SidebarCollapsed} w0={w0:0}");
        ToggleSidebar();
        sb.AppendLine($"step7_expanded={!_sidebarCollapsed} width={SidebarColumn.Width.Value:0} vis={SidebarPanel.Visibility} saved={_store.SidebarCollapsed}");

        // ⑧ 快捷键解析（Alt+← 的 SystemKey 分支）
        sb.AppendLine($"step8_navkeys_src_ok={typeof(MainWindow).GetMethod("HandleNavKeys", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance) is not null}");

        // ⑨ 右栏 tab（详细信息 / 标签）与 ≡ 面板勾选
        ShowDetailTab("tags", save: false);
        sb.AppendLine($"step9_toTags tab={_detailTab} info={DetailPaneInfo.Visibility} tags={DetailPaneTags.Visibility}");
        ShowDetailTab("info", save: false);
        sb.AppendLine($"step9_toInfo tab={_detailTab} info={DetailPaneInfo.Visibility} tags={DetailPaneTags.Visibility}");

        _store.DetailShowTags = false;
        ShowDetailTab("tags", save: false);   // 标签被关掉后再切过去，应自动落到详细信息
        sb.AppendLine($"step9_guard tab={_detailTab} tagsHead={DetailTabTagsBtn.Visibility}");
        _store.DetailShowTags = true;
        _store.DetailShowInfo = false;
        ShowDetailTab("info", save: false);   // 反过来同理
        sb.AppendLine($"step9_guard2 tab={_detailTab} infoHead={DetailTabInfoBtn.Visibility}");
        _store.DetailShowInfo = true;
        ShowDetailTab("info", save: false);

        // ⑩ 群组（自建库）：配色 + 排序
        if (_store.Collections.Count >= 2)
        {
            var first = _store.Collections[0];
            var second = _store.Collections[1];
            var firstId = first.Id;

            MoveCollection(first, +1);
            sb.AppendLine($"step10_move_down_ok={_store.Collections[1].Id == firstId}");
            MoveCollection(first, -1);
            sb.AppendLine($"step10_move_up_ok={_store.Collections[0].Id == firstId}");

            first.Color = "#4C8DF6";
            RefreshCollections();
            var row = _collections.FirstOrDefault(x => x.Id == firstId);
            sb.AppendLine($"step10_color_ok={row is not null && row.DotBrush is System.Windows.Media.SolidColorBrush}");
            first.Color = "";
            RefreshCollections();
        }
        else sb.AppendLine($"step10 SKIP 群组只有 {_store.Collections.Count} 个");

        // ⑪ 切片：渲染 50–200 ms，读回来核对格式与时长，并确认原文件没被动过
        if (_all.Count > 0)
        {
            var src = _all[0];
            string hash0 = Sha256Of(src.FilePath);
            try
            {
                var outPath = Audio.SliceRenderer.Render(src.FilePath, 50, 200, null, src.DisplayName);
                using (var r = new NAudio.Wave.WaveFileReader(outPath))
                {
                    sb.AppendLine($"step11_slice name={Path.GetFileName(outPath)}");
                    sb.AppendLine($"step11_fmt rate={r.WaveFormat.SampleRate} ch={r.WaveFormat.Channels} bits={r.WaveFormat.BitsPerSample} durMs={r.TotalTime.TotalMilliseconds:0.0}");
                }
                sb.AppendLine($"step11_src_untouched={Sha256Of(src.FilePath) == hash0}");
                try { File.Delete(outPath); } catch { }
            }
            catch (Exception ex) { sb.AppendLine("step11 FAIL " + ex.Message); }

            bool rejected = false;
            try { Audio.SliceRenderer.Render(src.FilePath, 0, 10); } catch { rejected = true; }
            sb.AppendLine($"step11_reject_short={rejected}");

            // ⑫ 走真实入口：设好选区 → TryCopySlice → 看剪贴板里是不是切片
            try
            {
                _detailItem = src;
                _selInMs = 50;
                _selOutMs = 200;
                bool ok = TryCopySlice();
                int n = Clipboard.ContainsFileDropList() ? Clipboard.GetFileDropList().Count : 0;
                string first = n > 0 ? Path.GetFileName(Clipboard.GetFileDropList()[0]!) : "-";
                sb.AppendLine($"step12_clipboard ok={ok} files={n} first={first}");
                if (n > 0) { try { File.Delete(Clipboard.GetFileDropList()[0]!); } catch { } }
            }
            catch (Exception ex) { sb.AppendLine("step12 FAIL " + ex.Message); }
            finally { _selInMs = _selOutMs = null; _detailItem = null; }
        }
    }

    private void Pick(AssetItem item)
    {
        _selection.SelectOnly(item);
        ApplySelection();
    }

    private static bool SamePath(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string Sha256Of(string path)
    {
        try
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            using var fs = File.OpenRead(path);
            return Convert.ToHexString(sha.ComputeHash(fs));
        }
        catch { return ""; }
    }
}
