#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 檢視位置自測（只在 DEBUG 版）：每種位置各開一個分頁，切走再切回，確認回到原處。
/// 用法：SV_LOCATION_TEST=save 建立資料與分頁並比對；重開後 SV_LOCATION_TEST=check 列出還原結果。
/// 會寫入測試用的類別與收藏夾，所以**必須**同時設定 SV_DATA_ROOT 隔離，否則不執行。
/// 結果寫到 SV_LOCATION_OUT 指定的檔案。
/// </summary>
public partial class MainWindow
{
    private async void RunLocationProbe()
    {
        string mode = Environment.GetEnvironmentVariable("SV_LOCATION_TEST") ?? "";
        string outFile = Environment.GetEnvironmentVariable("SV_LOCATION_OUT") ?? "";
        if (mode.Length == 0 || outFile.Length == 0) return;
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SV_DATA_ROOT"))) return;

        var lines = new List<string>();
        try
        {
            await ProbeIdle(400);
            if (mode == "save") await ProbeSaveLocations(lines);
            else await ProbeCheckLocations(lines);
        }
        catch (Exception ex) { lines.Add("異常：" + ex); }
        finally
        {
            try { File.WriteAllLines(outFile, lines); } catch { }
            Application.Current.Shutdown();
        }
    }

    private async System.Threading.Tasks.Task ProbeIdle(int ms = 250)
    {
        await System.Threading.Tasks.Task.Delay(ms);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle).Task;
    }

    private string ProbeState()
    {
        string kind = _viewKind.ToString();
        string where = _viewKind switch
        {
            ViewKind.Library => _viewLibRoot,
            ViewKind.Folder => _currentFolder?.Path ?? "",
            ViewKind.Collection => $"{_currentCollection?.Name} > {_collectionDir}",
            ViewKind.Favorites => _currentFavFolder?.Name ?? "",
            ViewKind.Ucs => $"{_ucsCat}/{(_ucsSubSet ? "[" + _ucsSub + "]" : "*")}",
            ViewKind.Similar => $"參考={_all.FirstOrDefault(a => a.AiTagText.StartsWith(Lang.T("参考音源"), StringComparison.Ordinal))?.DisplayName ?? "無"} 找相似列={AiSimModePill?.Visibility == Visibility.Visible}",
            _ => ""
        };
        return $"{kind} | {where} | 搜尋={(IsSearchActive ? _activeSearchQuery : "")} | 標題={ContentTitle?.Text} | 分頁={(_activeTab >= 0 && _activeTab < _tabRows.Count ? _tabRows[_activeTab].Title : "")} | 清單={_all.Count} 資料夾={(FolderScroll.Visibility == Visibility.Visible ? _subFolders.Count : 0)} | 說明={(_viewKind == ViewKind.Similar ? ContentStat.Text : "")}";
    }

    private void ProbeSwitchTo(int index)
    {
        CaptureActiveTab();
        _activeTab = index;
        ApplyTab(_tabs[index]);
        for (int k = 0; k < _tabRows.Count && k < _tabs.Count; k++) _tabRows[k].IsActive = k == _activeTab;
        SaveTabs();
    }

    private async System.Threading.Tasks.Task ProbeSaveLocations(List<string> lines)
    {
        string root = _libs.Keys.First();
        string wood = Path.Combine(root, "木頭"), metal = Path.Combine(root, "金屬");
        var files = _db!.FilesAll().Select(f => f.Path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

        var parent = new Collection { Id = "probecol", Name = "測試類別", Folders = { wood, metal } };
        var fav = new FavFolder { Id = "probefav", Name = "測試收藏夾", Folders = { wood }, Paths = { files[0] } };
        _store.Collections.Add(parent);
        _store.FavFolders.Add(fav);
        _store.Save();

        void Search(string q, Action load)
        {
            _searchMode = true;
            _activeSearchQuery = q;
            InvalidateViewSig();
            EnsureGlobalSearchHits(q);
            load();
        }

        var hits = files.Take(3).Select((p, i) => new AiSearchHit { FullPath = p, Score = 0.9 - i * 0.1 }).ToList();
        var places = new List<(string Name, Action Go)>
        {
            ("全部音檔", LoadAllView),
            ("音效庫", () => ShowLibrary(root)),
            ("資料夾", () => OpenFolder(ResolveFolderNodeForPath(wood, false)!)),
            ("資料夾＋搜尋", () => Search("door", () => OpenFolder(ResolveFolderNodeForPath(wood, false)!))),
            ("全庫搜尋", () => EnterGlobalSearch("door", recordNav: false)),
            ("類別總覽", ShowGroupsLanding),
            ("類別", () => LoadCollectionView(parent)),
            ("類別子資料夾", () => LoadCollectionView(parent, wood)),
            ("收藏", () => LoadFavoritesView()),
            ("單一收藏夾", () => ShowFavFolder(fav)),
            ("UCS 整個大類", () => LoadUcsView("DOORS", null)),
            ("UCS 未指定", () => LoadUcsView("DOORS", "")),
            ("UCS 子類", () => LoadUcsView("DOORS", "WOOD")),
            ("AI 白話", () => { PrepareNewSimilarTab("x"); ProbeAiText(hits); }),
            ("AI 找相似", () => { PrepareNewSimilarTab("x"); ProbeAiSimilar(files[0], hits); }),
        };

        while (_tabs.Count > 0) CloseTab(_tabs.Count - 1);
        var expected = new List<string>();
        foreach (var (name, go) in places)
        {
            if (!name.StartsWith("AI", StringComparison.Ordinal))
                OpenViewInNewTab(new ViewTab { Title = "暫時", Kind = "all" });
            await ProbeIdle();
            go();
            SyncActiveTabFromView();
            CaptureActiveTab();
            await ProbeIdle();
            expected.Add(ProbeState());
        }

        for (int i = 0; i < places.Count; i++)
        {
            ProbeSwitchTo((i + 1) % places.Count);
            await ProbeIdle();
            ProbeSwitchTo(i);
            await ProbeIdle();
            string now = ProbeState();
            bool ok = now == expected[i];
            lines.Add($"{(ok ? "PASS" : "FAIL")} {places[i].Name}");
            lines.Add("     原本 " + expected[i]);
            if (!ok) lines.Add("     切回 " + now);
        }
        ProbeSwitchTo(2);
        await ProbeIdle();
        SaveTabs();
    }

    private void ProbeAiText(List<AiSearchHit> hits)
    {
        var payload = new AiTextTabPayload { NavKey = "ai-text|木門|all", Query = "木門", FusedHits = hits, Clap2Hits = hits, GlapHits = hits };
        _aiTextTabPayloads[_tabs[_activeTab].Id] = payload;
        ApplyAiTextPayload(payload, recordNav: false);
    }

    private void ProbeAiSimilar(string anchor, List<AiSearchHit> hits) =>
        ApplyAiSimilarPayload(new AiSimilarNavPayload
        {
            NavKey = "ai-sim|file|" + anchor, AnchorPath = anchor, Hits = hits, Title = "相似：測試", StatText = "3 條",
            Context = AiQueryContext.FromFile(anchor)
        }, openInNewTab: false, recordNav: false);

    private async System.Threading.Tasks.Task ProbeCheckLocations(List<string> lines)
    {
        lines.Add($"啟動分頁 {_activeTab}：{ProbeState()} | 空白提示={(EmptyView.Visibility == Visibility.Visible ? EmptyViewTitle.Text : "")}");
        if (Environment.GetEnvironmentVariable("SV_LOCATION_DELETE") == "1")
        {
            // 刪掉類別與收藏夾，另開一個指向已不存在資料夾的分頁，確認都退到上層
            _store.Collections.RemoveAll(c => c.Id == "probecol");
            _store.FavFolders.RemoveAll(f => f.Id == "probefav");
            string gone = Path.Combine(_libs.Keys.First(), "木頭", "已刪除", "更深");
            _tabs.Add(new ViewTab { Title = "已刪除", Kind = "folder", LibRoot = _libs.Keys.First(), FolderPath = gone });
            _tabs.Add(new ViewTab { Title = "最近播放", Kind = "played" });
            RefreshTabRows();
        }
        int start = _activeTab;
        for (int i = 0; i < _tabs.Count; i++)
        {
            if (i != _activeTab) ProbeSwitchTo(i);
            await ProbeIdle();
            lines.Add($"{i,2} {ProbeState()} | 空白提示={(EmptyView.Visibility == Visibility.Visible ? EmptyViewTitle.Text : "")}");
        }
        if (start >= 0) ProbeSwitchTo(start);
        await ProbeIdle();

        // 側欄切到收藏再切回目錄，應回到同一個位置
        string before = ProbeState();
        ShowSidePane("fav");
        await ProbeIdle();
        ShowSidePane("nav");
        await ProbeIdle();
        lines.Add($"{(ProbeState() == before ? "PASS" : "FAIL")} 側欄切走再切回：{before} → {ProbeState()}");
    }
}
#endif
