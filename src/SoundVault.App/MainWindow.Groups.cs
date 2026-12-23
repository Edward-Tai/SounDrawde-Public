using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoundVault.App.Dialogs;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// v1.0.4：群组支持子群组（像文件夹一样）。
/// 行样式和「目录」一致：14px 缩进 + 三角；子群组在父群组下缩进一层。
/// </summary>
public partial class MainWindow
{
    /// <summary>三角：只展开/收起子群组或子资料夹，不切换视图。</summary>
    private void GroupChevron_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CollectionItem row || !row.CanExpand) return;
        e.Handled = true;
        FocusKeyboard(true);
        SetGroupRowExpanded(row, !row.IsExpanded);
    }

    /// <summary>在某个群组下面建子群组。</summary>
    private void CreateSubGroup(Collection parent)
    {
        var name = InputDialog.Ask(this, "新建子群组", $"放在「{parent.Name}」下面", "", "建好");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();

        var child = new Collection { Name = name, ParentId = parent.Id };
        _store.Collections.Add(child);
        _groupExpanded.Add(parent.Id);          // 建完直接把父级展开，能看见

        _store.Save();
        RefreshCollections();
        ShowToast($"已在「{parent.Name}」下新建：{name}");
    }

    /// <summary>某个群组（含所有子群组）里的全部路径、挂载文件夹与排除路径。</summary>
    private (List<string> Paths, List<string> Folders, List<string> ExcludedPaths) CollectGroupTree(Collection root)
    {
        if (_groupTreeCache.TryGetValue(root.Id, out var cached))
            return cached;

        var cols = new List<Collection>();
        var seenCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Walk(Collection c)
        {
            if (!seenCols.Add(c.Id)) return;
            cols.Add(c);
            foreach (var k in _store.Collections.Where(x => string.Equals(x.ParentId, c.Id, StringComparison.OrdinalIgnoreCase)))
                Walk(k);
        }
        Walk(root);

        var paths = cols.SelectMany(c => c.Paths).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var folders = GroupFolderResolver.PruneNestedFolders(cols.SelectMany(c => c.Folders));
        var excluded = cols.SelectMany(c => c.ExcludedPaths).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = (paths, folders, excluded);
        _groupTreeCache[root.Id] = result;
        return result;
    }

    /// <summary>找出指定資料夾所屬的最長前綴已登記庫根。</summary>
    private string? FindOwnerLibRootForDir(string dir)
    {
        var norm = GroupFolderResolver.NormalizeDir(dir);
        if (norm.Length == 0) return null;

        string? best = null;
        void Check(string rawRoot)
        {
            var r = Indexer.Normalize(rawRoot);
            if (r.Length == 0) return;
            if (!GroupFolderResolver.IsUnderOrSame(norm, r)) return;
            if (best is null || r.Length > best.Length)
                best = r;
        }

        foreach (var k in _libs.Keys) Check(k);
        foreach (var l in _store.Libraries) Check(l);
        return best;
    }

    private int CountIndexedFolder(string dir)
    {
        var libRoot = FindOwnerLibRootForDir(dir);
        if (libRoot is null) return 0;
        return CountForFolder(FolderCountsOf(libRoot), dir);
    }

    private IReadOnlyList<string> DirectIndexedSubDirs(string dir)
    {
        var libRoot = FindOwnerLibRootForDir(dir);
        if (libRoot is null) return Array.Empty<string>();
        var norm = GroupFolderResolver.NormalizeDir(dir);
        return ChildDirsOf(libRoot).TryGetValue(norm, out var list) ? list : Array.Empty<string>();
    }

    private int CountGroupDir(Collection col, string dir)
    {
        var tree = CollectGroupTree(col);
        return GroupFolderResolver.CountUnderDir(dir, tree.Paths, tree.Folders, tree.ExcludedPaths, CountIndexedFolder, GroupDirIndexOf(col));
    }

    private List<string> GetGroupSubDirs(Collection col, string dir)
    {
        var tree = CollectGroupTree(col);
        return GroupFolderResolver.GetDirectSubDirs(dir, tree.Paths, tree.Folders, tree.ExcludedPaths,
            DirectIndexedSubDirs, CountIndexedFolder, GroupDirIndexOf(col), Services.NaturalComparer.Instance);
    }

    private bool HasGroupSubDirs(Collection col, string dir)
    {
        var tree = CollectGroupTree(col);
        return GroupFolderResolver.HasSubDirs(dir, tree.Paths, tree.Folders, tree.ExcludedPaths,
            DirectIndexedSubDirs, CountIndexedFolder, GroupDirIndexOf(col));
    }

    /// <summary>深度模式：群組（或群組裡某個資料夾）連同所有子資料夾的音檔，已排除的不列。</summary>
    private List<FileRow> GroupFilesDeep(Collection col, string? dir)
    {
        var rows = new List<FileRow>();
        if (_db is null) return rows;

        var tree = CollectGroupTree(col);
        var (dirs, loose) = GroupFolderResolver.DeepScope(dir, tree.Paths, tree.Folders, tree.ExcludedPaths);
        var seen = new HashSet<string>(tree.ExcludedPaths, StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var d in dirs)
                rows.AddRange(_db.FilesUnderDir(d).Where(r => seen.Add(r.Path)));
            if (loose.Count > 0)
                rows.AddRange(_db.FilesByPaths(loose).Where(r => seen.Add(r.Path)));
        }
        catch (Exception ex) { CrashLog("读取群组深度列表失败：" + ex); }
        return rows;
    }

    /// <summary>删除群组：连同所有子群组一起删（调用方负责先确认）。</summary>
    private void DeleteGroupTree(Collection root)
    {
        var cols = new List<Collection>();
        void Walk(Collection c)
        {
            cols.Add(c);
            foreach (var k in _store.Collections.Where(x => string.Equals(x.ParentId, c.Id, StringComparison.OrdinalIgnoreCase)).ToList())
                Walk(k);
        }
        Walk(root);

        foreach (var c in cols)
        {
            _store.Collections.Remove(c);
            _groupExpanded.Remove(c.Id);
        }

        _store.Save();
        RefreshCollections();
        ShowToast(cols.Count > 1 ? $"已删除群组「{root.Name}」及 {cols.Count - 1} 个子群组" : $"已删除群组：{root.Name}");
    }

    /// <summary>
    /// v1.0.4 迁移：旧结构里"群组 + 文件夹条目"转成真正的**子群组**。
    /// 旧数据长这样：群组「武器」的 Folders 里有 H:\...\刀剑动作 —— 左侧没有三角、没法展开。
    /// 迁移后变成：武器 ▸ 刀剑动作（子群组），层级和目录一致。
    /// </summary>
    private void EnsureGroupMigration()
    {
        // v1.0.4.2 正确顺序：
        //   ① 先把"父子指向同一文件夹"的深层重复收掉（父留下、子删除、子孙上挂）
        //   ② 再把顶层群组里残留的文件夹条目迁成一个子群组
        // 顺序反了就会只剩最深层那一级（曾经这么错过一次）。
        BreakCycles();
        int collapsed = CollapseDuplicateChains();
        int migrated = MigrateRootFoldersToChildren();

        if (collapsed > 0 || migrated > 0)
        {
            _store.GroupMigrated = true;
            _store.Save();
            Services.Log.Info("群组", "结构整理：收掉重复层级 " + collapsed + " 层、迁出子群组 " + migrated + " 个");
        }
        else
        {
            _store.GroupMigrated = true;
        }
    }

    /// <summary>① 父群组与子群组指向同一个文件夹 → 删子群组、把它下面的子孙挂到父群组。</summary>
    private int CollapseDuplicateChains()
    {
        int removed = 0;

        try
        {
            bool again = true;
            int guard = 0;

            while (again && guard++ < 200)
            {
                again = false;

                foreach (var child in _store.Collections.ToList())
                {
                    if (string.IsNullOrEmpty(child.ParentId)) continue;
                    if (child.Folders is not { Count: 1 }) continue;

                    var parent = _store.Collections.FirstOrDefault(c =>
                        string.Equals(c.Id, child.ParentId, StringComparison.OrdinalIgnoreCase));
                    if (parent is null) continue;

                    bool same = parent.Folders is { Count: 1 } &&
                                string.Equals(parent.Folders[0], child.Folders[0], StringComparison.OrdinalIgnoreCase);
                    if (!same) continue;

                    foreach (var grand in _store.Collections.Where(x =>
                                 string.Equals(x.ParentId, child.Id, StringComparison.OrdinalIgnoreCase)).ToList())
                        grand.ParentId = parent.Id;

                    _store.Collections.Remove(child);
                    removed++;
                    again = true;
                    break;
                }
            }
        }
        catch (Exception ex) { CrashLog("群组去重失败：" + ex); }

        return removed;
    }

    /// <summary>② 顶层群组里残留的文件夹条目 → 迁成子群组（幂等：已有等价子群组就只清路径）。</summary>
    private int MigrateRootFoldersToChildren()
    {
        int made = 0;

        try
        {
            foreach (var root in _store.Collections.ToList())
            {
                if (!string.IsNullOrEmpty(root.ParentId)) continue;
                if (root.Folders is not { Count: > 0 }) continue;

                foreach (var path in root.Folders.ToList())
                {
                    if (string.IsNullOrWhiteSpace(path)) { root.Folders.Remove(path); continue; }

                    bool exists = _store.Collections.Any(c =>
                        string.Equals(c.ParentId, root.Id, StringComparison.OrdinalIgnoreCase) &&
                        c.Folders.Any(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase)));

                    if (!exists)
                    {
                        var child = new Collection
                        {
                            Name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/')),
                            ParentId = root.Id
                        };
                        child.Folders.Add(path);
                        _store.Collections.Add(child);
                        made++;
                    }

                    root.Folders.Remove(path);
                }
            }
        }
        catch (Exception ex) { CrashLog("群组迁移失败：" + ex); }

        return made;
    }

    /// <summary>把 ParentId 成环的群组断开（自己指自己、A→B→A），并记录一次。</summary>
    private void BreakCycles()
    {
        try
        {
            int fixedCount = 0;

            foreach (var c in _store.Collections.ToList())
            {
                if (string.IsNullOrEmpty(c.ParentId)) continue;

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { c.Id };
                var pid = c.ParentId;
                int guard = 0;

                while (!string.IsNullOrEmpty(pid) && guard++ < 64)
                {
                    if (!seen.Add(pid)) { c.ParentId = ""; fixedCount++; break; }   // 成环 → 提到顶层

                    var parent = _store.Collections.FirstOrDefault(x =>
                        string.Equals(x.Id, pid, StringComparison.OrdinalIgnoreCase));
                    pid = parent?.ParentId ?? "";
                }
            }

            if (fixedCount > 0)
            {
                _store.Save();
                Services.Log.Info("群组", "断开成环引用 " + fixedCount + " 处");
            }
        }
        catch (Exception ex) { CrashLog("群组环检测失败：" + ex); }
    }
}
