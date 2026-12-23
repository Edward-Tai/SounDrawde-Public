using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using SoundVault.App.Services;

namespace SoundVault.App.Dialogs;

public enum RecycleLimitAction { Cancel, Delete, Move }

/// <summary>回收筒放不下時，讓使用者選擇永久刪除或先移到指定的資料夾。</summary>
public partial class RecycleLimitDialog : Window
{
    private readonly IReadOnlyList<(string Path, long Size)> _files;
    private readonly IReadOnlyList<string> _libraries;
    private RecycleLimitAction _action = RecycleLimitAction.Cancel;
    private string _folder = "";

    private RecycleLimitDialog(string body, IReadOnlyList<(string Path, long Size)> files, IReadOnlyList<string> libraries)
    {
        InitializeComponent();
        BodyText.Text = body;
        _files = files;
        _libraries = libraries;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
    }

    /// <summary>選「移到資料夾」時，Folder 是這一批專用、已建立好的子資料夾。</summary>
    public static (RecycleLimitAction Action, string Folder) Ask(Window owner, string body,
        IReadOnlyList<(string Path, long Size)> files, IReadOnlyList<string> libraries)
    {
        var dlg = new RecycleLimitDialog(body, files, libraries) { Owner = owner };
        dlg.ShowDialog();
        return (dlg._action, dlg._folder);
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        _action = RecycleLimitAction.Delete;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Move_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = Lang.T("选择要存放这些音档的文件夹") };
        if (dlg.ShowDialog(this) == true) TryMoveTo(dlg.FolderName);
    }

    /// <summary>檢查選的位置；可以用就建立這一批的子資料夾並關閉，不行就說明原因、留在原畫面。</summary>
    private void TryMoveTo(string folder)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        try
        {
            if (_libraries.Any(l => IsInside(folder, l)))
            {
                Fail(Lang.T("这个文件夹在音效库里，移进去会再被扫描成重复音档。请选音效库以外的位置。"));
                return;
            }

            string target = RecycleBin.VolumeRoot(folder);
            long need = _files.GroupBy(f => Path.GetDirectoryName(f.Path) ?? "", StringComparer.OrdinalIgnoreCase)
                .Where(g => !string.Equals(RecycleBin.VolumeRoot(g.Key), target, StringComparison.OrdinalIgnoreCase))
                .Sum(g => g.Sum(f => f.Size));
            if (need > 0 && RecycleBin.FreeSpace(folder) is { } free && free < need)
            {
                Fail(string.Format(Lang.T("空间不足：需要 {0}，只剩 {1}。请选其他位置。"), Gb(need), Gb(free)));
                return;
            }

            string batch = Path.Combine(folder, $"{Lang.T("声渊重复音档")}_{DateTime.Now:yyyyMMdd_HHmmss}");
            Directory.CreateDirectory(batch);
            _folder = batch;
            _action = RecycleLimitAction.Move;
            Close();
        }
        catch (Exception ex) { Fail(Lang.T("无法使用这个文件夹：") + ex.Message); }
    }

    private void Fail(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }

    private static bool IsInside(string folder, string library)
    {
        static string Norm(string p) => Path.GetFullPath(p).TrimEnd('\\', '/') + "\\";
        return library.Length > 0 && Norm(folder).StartsWith(Norm(library), StringComparison.OrdinalIgnoreCase);
    }

    private static string Gb(long bytes) => $"{bytes / 1073741824.0:0.0} GB";

    private void Root_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        try { DragMove(); } catch { }
    }
}
