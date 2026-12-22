using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoundVault.App.Dialogs;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// v1.0.4：收藏改成「用户自建的收藏夹」。
///
/// - 收藏夹有名字（魔法、打斗、环境…），可以建很多个；
/// - 收藏走**右键菜单**「收藏到 ▸」，卡片上的爱心已去掉；
/// - 旧的「爱心收藏」在第一次启动时整体迁进一个叫「我的收藏」的收藏夹（只迁一次）。
/// </summary>
public partial class MainWindow
{
    /// <summary>旧的爱心收藏 → 「我的收藏」（只跑一次）。</summary>
    private void EnsureFavMigration()
    {
        if (_store.FavMigrated) return;

        try
        {
            var old = _store.AccentFavorites
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (old.Count > 0 && !_store.FavFolders.Any(f => f.Name == "我的收藏"))
            {
                var folder = new FavFolder { Name = "我的收藏" };
                folder.Paths.AddRange(old);
                _store.FavFolders.Add(folder);

                Services.Log.Info("收藏", $"旧爱心收藏 {old.Count} 条已迁入「我的收藏」");
            }

            _store.FavMigrated = true;
            _store.Save();
        }
        catch (Exception ex)
        {
            CrashLog("迁移旧收藏失败：" + ex);
        }
    }

    // ── 收藏夹的新建 / 改名 / 删除 ─────────────────────────────
    private void FavFolderNew_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        CreateFavFolder(preset: null);
    }

    private void CreateFavFolder(string? preset)
    {
        var name = InputDialog.Ask(this, "新建收藏夹", "收藏夹名称", preset ?? "", "建好");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();

        if (_store.FavFolders.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            ShowToast("已经有一个叫「" + name + "」的收藏夹了");
            return;
        }

        var created = new FavFolder { Name = name };
        _store.FavFolders.Add(created);
        _store.FavAddedAt[SidebarReorder.FavFolderAddedKey(created.Id)] = DateTime.UtcNow.Ticks;
        _store.Save();
        BuildFavTree();
        ShowToast("已新建收藏夹：" + name);
    }

    private FavFolder? FindFavFolder(string id)
        => _store.FavFolders.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase));

    private bool IsPathInAnyFavorite(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        if (_store.FavRootPaths.Any(p => string.Equals(p, filePath, StringComparison.OrdinalIgnoreCase))) return true;
        return _store.FavFolders.Any(f => f.Paths.Any(p => string.Equals(p, filePath, StringComparison.OrdinalIgnoreCase)));
    }

    private void SyncFavoriteFlag(string filePath)
    {
        bool fav = IsPathInAnyFavorite(filePath);
        _store.For(filePath).Favorite = fav;
        MarkAssetStale(filePath);

        if (fav)
        {
            if (!_store.AccentFavorites.Any(p => string.Equals(p, filePath, StringComparison.OrdinalIgnoreCase)))
                _store.AccentFavorites.Add(filePath);
        }
        else
        {
            _store.AccentFavorites.RemoveAll(p => string.Equals(p, filePath, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var it in _all.Where(a => string.Equals(a.FilePath, filePath, StringComparison.OrdinalIgnoreCase)))
            it.IsFavorite = fav;

        if (_detailItem is not null && string.Equals(_detailItem.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
            UpdateFavButton(_detailItem);
    }

    private static string DisplayFolderLabel(string dirPath)
    {
        var trimmed = dirPath.TrimEnd('\\', '/');
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? dirPath : name;
    }

    /// <summary>把一條音效放進頂層收藏（folder=null）或指定收藏夾。</summary>
    private void AddFileToFavorites(AssetItem item, FavFolder? folder, bool notify = true)
    {
        var list = folder is null ? _store.FavRootPaths : folder.Paths;
        if (!list.Any(p => string.Equals(p, item.FilePath, StringComparison.OrdinalIgnoreCase)))
            list.Add(item.FilePath);
        if (!_store.FavAddedAt.ContainsKey(item.FilePath))
            _store.FavAddedAt[item.FilePath] = DateTime.UtcNow.Ticks;

        SyncFavoriteFlag(item.FilePath);
        _store.Save();
        BuildFavTree();
        if (notify)
        {
            ShowToast(folder is null
                ? $"已收藏：{item.DisplayName}"
                : $"已收藏到「{folder.Name}」：{item.DisplayName}");
        }
    }

    private void RemoveFileFromFavorites(string filePath, FavFolder? folder)
    {
        if (folder is null)
            _store.FavRootPaths.RemoveAll(p => string.Equals(p, filePath, StringComparison.OrdinalIgnoreCase));
        else
            folder.Paths.RemoveAll(p => string.Equals(p, filePath, StringComparison.OrdinalIgnoreCase));

        SyncFavoriteFlag(filePath);
        if (!IsPathInAnyFavorite(filePath))
            _store.FavAddedAt.Remove(filePath);
        _store.Save();
        BuildFavTree();

        if (_viewKind == ViewKind.Favorites)
        {
            InvalidateViewSig();
            if (_currentFavFolder is not null && _store.FavFolders.Contains(_currentFavFolder))
                LoadFavoritesView(_currentFavFolder.Paths, _currentFavFolder.Name, _currentFavFolder.Folders);
            else
                LoadFavoritesView();
        }

        ShowToast(folder is null ? "已从收藏移除" : $"已从「{folder.Name}」移除");
    }

    /// <summary>把整個資料夾放進頂層收藏（folder=null）或指定收藏夾。</summary>
    private void AddFolderToFavorites(string dirPath, FavFolder? folder)
    {
        if (string.IsNullOrWhiteSpace(dirPath)) return;
        var list = folder is null ? _store.FavRootFolders : folder.Folders;
        if (!list.Any(p => string.Equals(p, dirPath, StringComparison.OrdinalIgnoreCase)))
            list.Add(dirPath);
        if (!_store.FavAddedAt.ContainsKey(dirPath))
            _store.FavAddedAt[dirPath] = DateTime.UtcNow.Ticks;

        _store.Save();
        BuildFavTree();
        if (_viewKind == ViewKind.Favorites)
        {
            InvalidateViewSig();
            if (_currentFavFolder is not null && _store.FavFolders.Contains(_currentFavFolder))
                LoadFavoritesView(_currentFavFolder.Paths, _currentFavFolder.Name, _currentFavFolder.Folders);
            else
                LoadFavoritesView();
        }

        string label = DisplayFolderLabel(dirPath);
        ShowToast(folder is null
            ? $"已收藏资料夹：{label}"
            : $"已将「{label}」收藏到「{folder.Name}」");
    }

    private void RemoveFolderFromFavorites(string dirPath, FavFolder? folder)
    {
        if (folder is null)
            _store.FavRootFolders.RemoveAll(p => string.Equals(p, dirPath, StringComparison.OrdinalIgnoreCase));
        else
            folder.Folders.RemoveAll(p => string.Equals(p, dirPath, StringComparison.OrdinalIgnoreCase));

        bool stillFavFolder = _store.FavRootFolders.Any(p => string.Equals(p, dirPath, StringComparison.OrdinalIgnoreCase))
            || _store.FavFolders.Any(f => f.Folders.Any(p => string.Equals(p, dirPath, StringComparison.OrdinalIgnoreCase)));
        if (!stillFavFolder)
            _store.FavAddedAt.Remove(dirPath);

        _store.Save();
        BuildFavTree();
        if (_viewKind == ViewKind.Favorites)
        {
            InvalidateViewSig();
            if (_currentFavFolder is not null && _store.FavFolders.Contains(_currentFavFolder))
                LoadFavoritesView(_currentFavFolder.Paths, _currentFavFolder.Name, _currentFavFolder.Folders);
            else
                LoadFavoritesView();
        }

        ShowToast(folder is null ? "已从收藏移除" : $"已从「{folder.Name}」移除");
    }

    /// <summary>右键音效 →「收藏到 ▸」二级菜单。</summary>
    private void BuildFavMenu(MenuItem parent, params AssetItem[] items)
    {
        parent.Items.Clear();

        var direct = new MenuItem { Header = "直接收藏（不分类）" };
        direct.Click += (_, _) =>
        {
            foreach (var it in items) AddFileToFavorites(it, null, notify: items.Length == 1);
            if (items.Length > 1) ShowToast($"已收藏 {items.Length} 个音效");
        };
        parent.Items.Add(direct);

        if (_store.FavFolders.Count > 0)
        {
            parent.Items.Add(new Separator());
            foreach (var folder in _store.FavFolders)
            {
                var target = folder;
                var mi = new MenuItem { Header = target.Name };
                mi.Click += (_, _) =>
                {
                    foreach (var it in items) AddFileToFavorites(it, target, notify: items.Length == 1);
                    if (items.Length > 1) ShowToast($"已收藏 {items.Length} 个音效到「{target.Name}」");
                };
                parent.Items.Add(mi);
            }
        }

        parent.Items.Add(new Separator());

        var newFav = new MenuItem { Header = "新建收藏夹并收藏…" };
        newFav.Click += (_, _) =>
        {
            var name = InputDialog.Ask(this, "新建收藏夹", "收藏夹名称", "", "建好并收藏");
            if (string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim();
            if (_store.FavFolders.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                ShowToast("已经有一个叫「" + name + "」的收藏夹了");
                return;
            }
            var folder = new FavFolder { Name = name };
            _store.FavFolders.Add(folder);
            _store.FavAddedAt[SidebarReorder.FavFolderAddedKey(folder.Id)] = DateTime.UtcNow.Ticks;
            foreach (var it in items) AddFileToFavorites(it, folder, notify: items.Length == 1);
            if (items.Length > 1) ShowToast($"已收藏 {items.Length} 个音效到「{folder.Name}」");
        };
        parent.Items.Add(newFav);

        if (items.Length == 1)
        {
            var path = items[0].FilePath;
            bool inRoot = _store.FavRootPaths.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            var holders = _store.FavFolders.Where(f => f.Paths.Any(p =>
                string.Equals(p, path, StringComparison.OrdinalIgnoreCase))).ToList();

            if (inRoot || holders.Count > 0) parent.Items.Add(new Separator());

            if (inRoot)
            {
                var rmRoot = new MenuItem { Header = "从收藏移除" };
                rmRoot.Click += (_, _) => RemoveFileFromFavorites(path, null);
                parent.Items.Add(rmRoot);
            }

            foreach (var holder in holders)
            {
                var h = holder;
                var rm = new MenuItem { Header = $"从「{h.Name}」移除" };
                rm.Click += (_, _) => RemoveFileFromFavorites(path, h);
                parent.Items.Add(rm);
            }
        }

        parent.IsEnabled = true;
    }

    /// <summary>左栏目录右键文件夹 →「收藏到 ▸」二级菜单。</summary>
    private void BuildFolderFavMenu(MenuItem parent, string dirPath)
    {
        parent.Items.Clear();

        var direct = new MenuItem { Header = "直接收藏（不分类）" };
        direct.Click += (_, _) => AddFolderToFavorites(dirPath, null);
        parent.Items.Add(direct);

        if (_store.FavFolders.Count > 0)
        {
            parent.Items.Add(new Separator());
            foreach (var folder in _store.FavFolders)
            {
                var target = folder;
                var mi = new MenuItem { Header = target.Name };
                mi.Click += (_, _) => AddFolderToFavorites(dirPath, target);
                parent.Items.Add(mi);
            }
        }

        parent.Items.Add(new Separator());

        var newFav = new MenuItem { Header = "新建收藏夹并收藏…" };
        newFav.Click += (_, _) =>
        {
            var name = InputDialog.Ask(this, "新建收藏夹", "收藏夹名称", "", "建好并收藏");
            if (string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim();
            if (_store.FavFolders.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                ShowToast("已经有一个叫「" + name + "」的收藏夹了");
                return;
            }
            var folder = new FavFolder { Name = name };
            _store.FavFolders.Add(folder);
            _store.FavAddedAt[SidebarReorder.FavFolderAddedKey(folder.Id)] = DateTime.UtcNow.Ticks;
            AddFolderToFavorites(dirPath, folder);
        };
        parent.Items.Add(newFav);

        bool inRoot = _store.FavRootFolders.Any(p => string.Equals(p, dirPath, StringComparison.OrdinalIgnoreCase));
        var holders = _store.FavFolders.Where(f => f.Folders.Any(p =>
            string.Equals(p, dirPath, StringComparison.OrdinalIgnoreCase))).ToList();

        if (inRoot || holders.Count > 0) parent.Items.Add(new Separator());

        if (inRoot)
        {
            var rmRoot = new MenuItem { Header = "从收藏移除" };
            rmRoot.Click += (_, _) => RemoveFolderFromFavorites(dirPath, null);
            parent.Items.Add(rmRoot);
        }

        foreach (var holder in holders)
        {
            var h = holder;
            var rm = new MenuItem { Header = $"从「{h.Name}」移除" };
            rm.Click += (_, _) => RemoveFolderFromFavorites(dirPath, h);
            parent.Items.Add(rm);
        }

        parent.IsEnabled = true;
    }

    /// <summary>將已收藏的資料夾或音檔搬移到另一個收藏夾（或 targetOwner=null 移回頂層）。</summary>
    private void MoveFavEntryWithUi(bool isFolder, string path, FavFolder? sourceOwner, FavFolder? targetOwner)
    {
        if (!SidebarReorder.MoveFavItem(_store, isFolder, path, sourceOwner?.Id ?? "", targetOwner?.Id ?? "", null, true))
            return;

        if (targetOwner is not null)
            _favExpanded.Add("grp|" + targetOwner.Id);

        _store.Save();
        BuildFavTree();
        if (_viewKind == ViewKind.Favorites)
        {
            InvalidateViewSig();
            if (_currentFavFolder is not null && _store.FavFolders.Contains(_currentFavFolder))
                LoadFavoritesView(_currentFavFolder.Paths, _currentFavFolder.Name, _currentFavFolder.Folders);
            else
                LoadFavoritesView();
        }

        ShowToast(targetOwner is null ? "已移出收藏夹（放回顶层）" : $"已移至「{targetOwner.Name}」");
    }

    /// <summary>收藏區右鍵「移至收藏夹 ▸」子選單。</summary>
    private void BuildMoveToFavFolderMenu(MenuItem parent, bool isFolder, string path, FavFolder? currentOwner)
    {
        parent.Items.Clear();

        if (currentOwner is not null)
        {
            var toRoot = new MenuItem { Header = "移出收藏夹（放回顶层）" };
            toRoot.Click += (_, _) => MoveFavEntryWithUi(isFolder, path, currentOwner, null);
            parent.Items.Add(toRoot);
        }

        var targets = SidebarReorder.OrderFavItems(
                _store.FavFolders,
                _store.FavSortMode,
                _store.FavSortDesc,
                f => f.Name,
                f => SidebarReorder.FavFolderAddedKey(f.Id),
                _store.FavAddedAt)
            .Where(f => currentOwner is null || !string.Equals(f.Id, currentOwner.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (targets.Count > 0)
        {
            if (parent.Items.Count > 0) parent.Items.Add(new Separator());
            foreach (var folder in targets)
            {
                var target = folder;
                var mi = new MenuItem { Header = target.Name };
                mi.Click += (_, _) => MoveFavEntryWithUi(isFolder, path, currentOwner, target);
                parent.Items.Add(mi);
            }
        }

        if (parent.Items.Count > 0) parent.Items.Add(new Separator());

        var newFav = new MenuItem { Header = "新建收藏夹并移入…" };
        newFav.Click += (_, _) =>
        {
            var name = InputDialog.Ask(this, "新建收藏夹", "收藏夹名称", "", "建好并移入");
            if (string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim();
            if (_store.FavFolders.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                ShowToast("已经有一个叫「" + name + "」的收藏夹了");
                return;
            }
            var folder = new FavFolder { Name = name };
            _store.FavFolders.Add(folder);
            _store.FavAddedAt[SidebarReorder.FavFolderAddedKey(folder.Id)] = DateTime.UtcNow.Ticks;
            MoveFavEntryWithUi(isFolder, path, currentOwner, folder);
        };
        parent.Items.Add(newFav);
    }
}
