using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using SoundVault.App.Audio;
using SoundVault.App.Models;

namespace SoundVault.App;

/// <summary>
/// v1.0.4：把当前 I/O 选区变成真正的音频文件（需求第二节方案 1 的落地部分）。
/// 入口有三个：详情栏「导出选区…」、右键「复制选区文件」、`Ctrl+C`（有选区时自动走切片）。
/// 没有选区时全部退回原来的整条行为，老习惯不受影响。
/// </summary>
public partial class MainWindow
{
    /// <summary>当前是否有可切的选区（必须真的标了入点和出点）。</summary>
    private bool HasSliceSelection(out AssetItem? item, out double startMs, out double endMs)
    {
        item = _detailItem ?? (_selected.Count == 1 ? _selected.First() : null);
        startMs = _selInMs ?? 0;
        endMs = _selOutMs ?? 0;

        if (item is null) return false;
        if (_selInMs is null || _selOutMs is null) return false;
        if (endMs <= startMs) return false;
        return endMs - startMs >= SliceRenderer.MinSliceMs;
    }

    /// <summary>右键「复制选区文件」/ Ctrl+C 用：切一份进剪贴板（CF_HDROP，宿主里 Ctrl+V）。</summary>
    /// <returns>true = 已经处理（哪怕失败），调用方不要再走整条复制的老路。</returns>
    private bool TryCopySlice()
    {
        if (!HasSliceSelection(out var item, out var a, out var b)) return false;

        try
        {
            var path = SliceRenderer.Render(item!.FilePath, a, b, null, item.DisplayName);
            var files = new System.Collections.Specialized.StringCollection { path };
            Clipboard.SetFileDropList(files);
            ShowToast($"已复制选区 {a / 1000:0.00}s – {b / 1000:0.00}s");
            return true;
        }
        catch (Exception ex)
        {
            ShowToast(SliceRenderer.LastError.Length > 0 ? SliceRenderer.LastError : "复制选区失败");
            CrashLog("复制选区失败：" + ex);
            return true;
        }
    }

    /// <summary>右键菜单里的那一项：只在真的有选区时出现。</summary>
    private bool CanCopySlice() => HasSliceSelection(out _, out _, out _);

    /// <summary>
    /// 拖动波形上的选区块 → 把这一段切成文件直接拖给宿主（DAW / NLE / 资源管理器都行）。
    /// 只在真的标了 I/O 时用；没标时拖拽仍是原来的整条行为。
    /// </summary>
    private void DragSliceOut(double startMs, double endMs)
    {
        if (_detailItem is null) return;

        try
        {
            var path = SliceRenderer.Render(_detailItem.FilePath, startMs, endMs, null, _detailItem.DisplayName);
            Services.Log.Action("drag", "slice out", path, $"from={startMs:0} to={endMs:0}");

            var data = new DataObject(DataFormats.FileDrop, new[] { path });
            ShowDragGhost(new[] { path });
            try
            {
                DragDrop.DoDragDrop(DetailWave, data, DragDropEffects.Copy);
            }
            finally
            {
                HideDragGhost();
            }
        }
        catch (Exception ex)
        {
            ShowToast(SliceRenderer.LastError.Length > 0 ? SliceRenderer.LastError : "拖出切片失败");
            CrashLog("拖出切片失败：" + ex);
        }
    }
}
