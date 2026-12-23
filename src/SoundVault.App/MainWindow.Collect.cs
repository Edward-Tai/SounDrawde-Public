using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 需求 4.2（B）：把选中的素材收集（复制）到项目文件夹，并生成清单 CSV。
/// 不动原文件；同内容按哈希去重。
/// </summary>
public partial class MainWindow
{
    /// <summary>自测（SV_COLLECT_TEST=1）：把库里前 3 个 wav 收集到 %TEMP%\\sv-collect，打印结果。</summary>
    internal void RunCollectProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_COLLECT_TEST") != "1") return;

        try
        {
            var lib = _store.Libraries.FirstOrDefault();
            if (string.IsNullOrEmpty(lib) || !Directory.Exists(lib)) { Services.Log.Info("收集自测", "没有库，跳过"); return; }

            var files = Directory.GetFiles(lib, "*.wav", SearchOption.AllDirectories).Take(3).ToList();
            string dest = Path.Combine(Path.GetTempPath(), "sv-collect");
            if (Directory.Exists(dest)) Directory.Delete(dest, true);

            var r1 = MediaCollector.Collect(files, dest);
            Services.Log.Info("收集自测", $"第一次: 复制={r1.Copied} 复用={r1.Reused} 失败={r1.Failed} 清单={File.Exists(r1.ManifestPath)}");

            // 同一批再收集一次（同名同内容）→ 应改名而不是覆盖
            var r2 = MediaCollector.Collect(files, dest);
            Services.Log.Info("收集自测", $"第二次: 复制={r2.Copied} 复用={r2.Reused} 失败={r2.Failed}");

            var csv = File.ReadAllLines(r1.ManifestPath);
            Services.Log.Info("收集自测", $"清单行数={csv.Length} 表头={csv[0]}");
            Services.Log.Info("收集自测", "文件: " + string.Join(", ", Directory.GetFiles(dest).Select(Path.GetFileName)));
        }
        catch (Exception ex) { Services.Log.Warn("收集自测", "异常", ex); }
    }

    private void CollectMedia()
    {
        var targets = UcsTargets();
        if (targets.Count == 0) { ShowToast("先选几条音效"); return; }

        var files = targets.Select(t => t.FilePath).Where(File.Exists).ToList();
        if (files.Count == 0) { ShowToast("文件不在了"); return; }

        var dlg = new OpenFolderDialog
        {
            Title = $"把这 {files.Count} 条素材复制到…",
            InitialDirectory = _store.Libraries.FirstOrDefault() ?? AppPaths.DataDir
        };

        if (dlg.ShowDialog(this) != true) return;

        try
        {
            Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;

            var result = MediaCollector.Collect(files, dlg.FolderName);

            ShowToast(result.Failed == 0
                ? $"已收集 {files.Count} 个素材（新复制 {result.Copied}，同内容复用 {result.Reused}）到 {Path.GetFileName(result.Folder)}"
                : $"收集完成：{result.Copied + result.Reused} 个成功，{result.Failed} 个失败");

            Log.Info("收集", $"目标={result.Folder} 复制={result.Copied} 复用={result.Reused} 失败={result.Failed}");

            if (result.Failed > 0)
                MessageBox.Show(this,
                    "有 " + result.Failed + " 个没复制成功：\n\n" + string.Join("\n", result.Errors.Take(6)),
                    Lang.T("声渊"));
        }
        catch (Exception ex)
        {
            Log.Warn("收集", "收集失败", ex);
            ShowToast("收集失败：" + ex.Message);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }
}


