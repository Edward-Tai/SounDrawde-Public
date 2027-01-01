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
/// 用法：SV_LOCATION_TEST=save 建立資料與分頁並比對；重開後 SV_LOCATION_TEST=check 列出還原結果；
/// SV_LOCATION_TEST=nav 檢查上一頁／下一頁與重新整理。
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
            await ProbeScanDone();
            if (mode == "save") await ProbeSaveLocations(lines);
            else if (mode == "nav") await ProbeNavigation(lines);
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
        // 大型音效庫的清單在背景載入，等它換上才算數
        for (int i = 0; i < 300 && (_allViewPending || _searchWaiting); i++) await System.Threading.Tasks.Task.Delay(50);
    }

    private async System.Threading.Tasks.Task ProbeScanDone()
    {
        for (int i = 0; i < 600 && (_scanRunning || _ucsBackfillRunning); i++) await System.Threading.Tasks.Task.Delay(100);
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

    /// <summary>建立測試用的類別與收藏夾，並列出每一種位置怎麼前往。</summary>
    private List<(string Name, Action Go)> ProbePlaces()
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
        return new List<(string Name, Action Go)>
        {
            ("全部音檔", LoadAllView),
            ("音效庫", () => ShowLibrary(root)),
            ("資料夾", () => OpenFolder(ResolveFolderNodeForPath(wood, false)!)),
            ("資料夾＋搜尋", () => Search("door", () => OpenFolder(ResolveFolderNodeForPath(wood, false)!))),
            ("全庫搜尋", () => EnterGlobalSearch("door", recordNav: true)),
            ("類別總覽", ShowGroupsLanding),
            ("類別", () => LoadCollectionView(parent)),
            ("類別子資料夾", () => LoadCollectionView(parent, wood)),
            ("收藏", () => LoadFavoritesView()),
            ("單一收藏夾", () => ShowFavFolder(fav)),
            ("UCS 整個大類", () => LoadUcsView("DOORS", null)),
            ("UCS 未指定", () => LoadUcsView("DOORS", "")),
            ("UCS 子類", () => LoadUcsView("DOORS", "WOOD")),
            ("AI 白話", () => ProbeAiText(hits)),
            ("AI 找相似", () => ProbeAiSimilar(files[0], hits)),
        };
    }

    private async System.Threading.Tasks.Task ProbeSaveLocations(List<string> lines)
    {
        var places = ProbePlaces();
        while (_tabs.Count > 0) CloseTab(_tabs.Count - 1);
        var expected = new List<string>();
        foreach (var (name, go) in places)
        {
            if (name.StartsWith("AI", StringComparison.Ordinal)) PrepareNewSimilarTab("x");
            else OpenViewInNewTab(new ViewTab { Title = "暫時", Kind = "all" });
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
        var payload = new AiTextTabPayload { Query = "木門", FusedHits = hits, Clap2Hits = hits, GlapHits = hits };
        _aiTextTabPayloads[_tabs[_activeTab].Id] = payload;
        ApplyAiTextPayload(payload, recordNav: true);
    }

    private void ProbeAiSimilar(string anchor, List<AiSearchHit> hits) =>
        ApplyAiSimilarPayload(new AiSimilarNavPayload
        {
            AnchorPath = anchor, Hits = hits, Title = "相似：測試", StatText = "3 條",
            Context = AiQueryContext.FromFile(anchor)
        }, openInNewTab: false, recordNav: true);

    private async System.Threading.Tasks.Task ProbeNavigation(List<string> lines)
    {
        void Result(string name, string want, string got)
        {
            lines.Add($"{(want == got ? "PASS" : "FAIL")} {name}");
            if (want == got) return;
            lines.Add("     應為 " + want);
            lines.Add("     實際 " + got);
        }

        string root = _libs.Keys.First(), wood = Path.Combine(root, "木頭");
        var places = ProbePlaces();
        Action Place(string name) => places.First(p => p.Name == name).Go;
        async System.Threading.Tasks.Task<string> Go(Action go)
        {
            if (IsSearchActive) ClearSearch();
            go();
            SyncActiveTabFromView();
            CaptureActiveTab();
            await ProbeIdle(60);
            return ProbeState();
        }

        while (_tabs.Count > 1) CloseTab(_tabs.Count - 1);

        // ① 走過每一種位置，再一路退回、一路前進
        var seen = new List<string>();
        foreach (var p in places) seen.Add(await Go(p.Go));
        for (int i = places.Count - 2; i >= 0; i--)
        {
            NavBack();
            await ProbeIdle(60);
            Result("上一頁 → " + places[i].Name, seen[i], ProbeState());
        }
        for (int i = 1; i < places.Count; i++)
        {
            NavForward();
            await ProbeIdle(60);
            Result("下一頁 → " + places[i].Name, seen[i], ProbeState());
        }

        // ② 類別 → 全部音檔 → 資料夾，連按兩次上一頁不可卡住
        string col = await Go(Place("類別子資料夾"));
        string all = await Go(Place("全部音檔"));
        await Go(Place("資料夾"));
        NavBack(); await ProbeIdle(60);
        Result("類別之後的全部音檔：第一次上一頁", all, ProbeState());
        NavBack(); await ProbeIdle(60);
        Result("類別之後的全部音檔：第二次上一頁", col, ProbeState());

        // ③ 重新整理要停在原位、保留選取，也不留下瀏覽紀錄
        foreach (var p in places)
        {
            string from = await Go(p.Name == "音效庫" ? Place("資料夾") : Place("音效庫"));
            string here = await Go(p.Go);
            string? picked = null;
            if (_view.Count > 1 && !p.Name.StartsWith("AI", StringComparison.Ordinal))
            {
                picked = _view[1].FilePath;
                _selection.SelectOnly(_view[1]);
                ApplySelection();
            }
            ReloadCurrentView(_viewLibRoot);
            await ProbeIdle(60);
            Result("重新整理 " + p.Name, here + picked, ProbeState() + (picked is null ? null : _selected.FirstOrDefault()?.FilePath));
            NavBack(); await ProbeIdle(60);
            Result("重新整理後的上一頁 " + p.Name, from, ProbeState());
        }

        // ④ 中途看過收藏夾或 AI 結果，再點回同一個資料夾
        string folder = await Go(Place("資料夾"));
        await Go(Place("單一收藏夾"));
        Result("收藏夾之後點回同一個資料夾", folder, await Go(Place("資料夾")));
        await Go(Place("AI 白話"));
        Result("AI 結果之後點回同一個資料夾", folder, await Go(Place("資料夾")));

        // ⑤ 掃描到新檔案後，正在看的清單要更新
        int n = 0;
        foreach (var name in new[] { "全部音檔", "全庫搜尋", "UCS 整個大類", "資料夾", "類別子資料夾", "單一收藏夾", "AI 白話" })
        {
            await Go(Place(name));
            int before = _all.Count;
            _selection.SelectOnly(_view[0]);
            ApplySelection();
            string picked = _view[0].FilePath;
            File.Copy(Path.Combine(wood, "door open.wav"), Path.Combine(wood, $"door new{++n}.wav"));
            EnqueueLibraryScan(new[] { root });
            await ProbeIdle(1200);
            await ProbeScanDone();
            await ProbeIdle(300);
            int want = name is "AI 白話" or "單一收藏夾" ? before : before + 1;
            Result("掃描後更新 " + name, $"{want} 筆，選取 {picked}", $"{_all.Count} 筆，選取 {_selected.FirstOrDefault()?.FilePath}");
        }

        // ⑥ 經過的位置被刪掉：退到上層，且不會卡在那裡
        string first = await Go(Place("音效庫"));
        await Go(Place("類別子資料夾"));
        await Go(Place("UCS 整個大類"));
        _store.Collections.RemoveAll(c => c.Id == "probecol");
        NavBack(); await ProbeIdle(60);
        lines.Add("     刪除類別後上一頁：" + ProbeState());
        NavBack(); await ProbeIdle(60);
        Result("刪除類別後再按上一頁", first, ProbeState());

        // ⑦ 切換分頁不留紀錄，但從切過去的分頁離開後要能回來
        await Go(Place("音效庫"));
        OpenViewInNewTab(new ViewTab { Title = "暫時", Kind = "folder", LibRoot = root, FolderPath = wood });
        await ProbeIdle(60);
        string tabPlace = ProbeState();
        await Go(Place("UCS 整個大類"));
        NavBack(); await ProbeIdle(60);
        Result("從切換過去的分頁離開後的上一頁", tabPlace, ProbeState());
    }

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
