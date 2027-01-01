using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// AI 白話搜尋（CLAP2-Large + GLAP 雙模融合 / 雙欄對照 + 遊戲詞庫 + 關鍵字加權 + 人聲抑制）。
/// 支援在搜尋列輸入 `~描述` 或點亮「AI 白話」切換鈕後直接打字按 Enter 搜尋，並開新分頁呈現。
/// </summary>
public partial class MainWindow
{
    private bool _aiTextMode;
    private readonly Dictionary<string, AiTextTabPayload> _aiTextTabPayloads = new(StringComparer.Ordinal);
    private AiTextTabPayload? _currentAiTextPayload;

    private sealed class AiTextTabPayload
    {
        public string NavKey { get; init; } = "";
        public string Query { get; init; } = "";
        public string Settings { get; init; } = "";
        public ViewLocation Location => ViewLocation.AiTextResult(Query, Settings);
        public AiQueryInfo? QueryInfo { get; init; }
        public List<AiSearchHit> FusedHits { get; init; } = new();
        public List<AiSearchHit> Clap2Hits { get; init; } = new();
        public List<AiSearchHit> GlapHits { get; init; } = new();
        public long ElapsedMs { get; init; }
    }

    private void AiModePill_Click(object sender, RoutedEventArgs e)
    {
        _aiTextMode = !_aiTextMode;
        RefreshAiModePill();
        SearchBox?.Focus();
        e.Handled = true;
    }

    private void RefreshAiModePill()
    {
        if (AiModePill is null || AiModeText is null) return;

        if (_aiTextMode)
        {
            AiModePill.Style = (Style)FindResource("BtnPillOn");
            AiModeText.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            Lang.SetText(SearchHint, "AI 白话搜音：直接输入描述按回车（例：重金属铁门关闭）…");
        }
        else
        {
            AiModePill.Style = (Style)FindResource("BtnPill");
            AiModeText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            Lang.SetText(SearchHint, "搜索音效、标签、拼音首字母…（~按意思找）");
        }
    }

    private async Task RunSemanticTextSearchAsync(string text, bool openInNewTab = true)
    {
        var q = (text ?? "").Trim();
        if (q.Length == 0) return;

        try
        {
            if (!await EnsureAiReadyAsync() || _aiClient is null) return;

            var ct = BeginAiQueryToken();
            ShowToast($"AI 白話搜尋「{q}」…");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var resp = await _aiClient.SearchAsync(q, k: 120, excludeVo: _store.AiExcludeVo, ct: ct);
            if (ct.IsCancellationRequested) return;

            if (resp is null || !string.IsNullOrEmpty(resp.Error))
            {
                ShowToast(resp?.Error ?? "AI 白話搜尋失敗");
                return;
            }

            if (resp.Hits.Count == 0 && (resp.Clap2Hits?.Count ?? 0) == 0 && (resp.GlapHits?.Count ?? 0) == 0)
            {
                ShowToast("沒有找到相近的音效");
                return;
            }

            string title = "AI 白话：" + q;
            if (openInNewTab) PrepareNewSimilarTab(title);

            var payload = new AiTextTabPayload
            {
                NavKey = $"ai-text|{q}|{(_store.AiExcludeVo ? "novo" : "all")}",
                Query = q,
                Settings = _store.AiExcludeVo ? "novo" : "all",
                QueryInfo = resp.QueryInfo,
                FusedHits = resp.Hits,
                Clap2Hits = resp.Clap2Hits ?? new List<AiSearchHit>(),
                GlapHits = resp.GlapHits ?? new List<AiSearchHit>(),
                ElapsedMs = sw.ElapsedMilliseconds
            };

            if (_activeTab >= 0 && _activeTab < _tabs.Count)
            {
                _aiTextTabPayloads[_tabs[_activeTab].Id] = payload;
                _aiSimilarTabPayloads.Remove(_tabs[_activeTab].Id);
            }

            RememberAiContext(AiQueryContext.FromText(q));
            ApplyAiTextPayload(payload, recordNav: true);

            Log.Action("search", $"ai-text q={q} mode={_store.AiTextViewMode} found={resp.Hits.Count} ms={sw.ElapsedMilliseconds}");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Warn("AI白話搜尋", "失敗", ex);
            ShowToast("AI 白話搜尋出錯，請查看記錄");
        }
    }

    private static string FormatAiTextStatText(AiTextTabPayload p, int displayCount)
    {
        var parts = new List<string>(4) { $"{displayCount} 条结果" };
        string raw = (p.QueryInfo?.Raw ?? p.Query).Trim();
        string zh = (p.QueryInfo?.ZhHans ?? "").Trim();
        string en = (p.QueryInfo?.En ?? "").Trim();

        if (!string.IsNullOrEmpty(zh) && !string.Equals(zh, raw, StringComparison.OrdinalIgnoreCase))
            parts.Add($"简中「{zh}」");
        else if (!string.IsNullOrEmpty(zh) && (p.QueryInfo?.HasCjk ?? false))
            parts.Add($"简中「{zh}」");

        if (!string.IsNullOrEmpty(en) && !string.Equals(en, raw, StringComparison.OrdinalIgnoreCase))
            parts.Add($"EN「{en}」");

        if (parts.Count == 1)
            parts.Add($"白话「{p.Query}」");

        parts.Add($"{p.ElapsedMs} ms");
        return Lang.T(string.Join(" · ", parts));
    }

    private void ApplyAiTextPayload(AiTextTabPayload payload, bool recordNav = true)
    {
        _currentAiTextPayload = payload;
        _currentAiNavKey = payload.NavKey;
        _currentAiLocation = payload.Location;
        string title = "AI 白话：" + payload.Query;
        bool isDual = !string.Equals(_store.AiTextViewMode, "fused", StringComparison.OrdinalIgnoreCase);

        if (!isDual)
        {
            if (AiDualPane is not null) AiDualPane.Visibility = Visibility.Collapsed;
            if (AssetAreaGrid is not null) AssetAreaGrid.Visibility = Visibility.Visible;

            string stat = FormatAiTextStatText(payload, payload.FusedHits.Count);
            LoadAiResultView(
                anchorPath: payload.FusedHits.FirstOrDefault()?.FullPath ?? "",
                hits: payload.FusedHits,
                title: title,
                statText: stat,
                isSimilarMode: false,
                openInNewTab: false);
            if (ContentStat is not null) ContentStat.ToolTip = stat;
            if (recordNav) RecordAiTextNav(payload);
            SetKeyZone(KeyZone.Content);
            FocusKeyboard(true);
            return;
        }

        // 雙欄對照模式（CLAP2 左 / GLAP 右）
        ClearSearch();
        _viewKind = ViewKind.Similar;
        _favoritesOnly = false;
        _globalScope = true;
        _viewLibRoot = "*";
        _currentFolder = null;
        _aiIsSimilarView = false;
        _preserveSimilarOrder = true;
        ClearColumnSortIndicator();
        UpdateSortLabel();

        var clapHits = payload.Clap2Hits.OrderByDescending(h => h.Score).ToList();
        var glapHits = payload.GlapHits.OrderByDescending(h => h.Score).ToList();
        int totalUnique = clapHits.Select(h => h.FullPath)
            .Concat(glapHits.Select(h => h.FullPath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        string dualStat = FormatAiTextStatText(payload, totalUnique);
        PrepareQuickView(title);
        if (ContentTitle is not null) ContentTitle.Text = Lang.T(title);
        if (ContentStat is not null)
        {
            ContentStat.Text = dualStat;
            ContentStat.ToolTip = dualStat;
        }

        var paths = clapHits.Select(h => h.FullPath).Concat(glapHits.Select(h => h.FullPath)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var dbMap = new Dictionary<string, FileRow>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var r in _db?.FilesByPaths(paths) ?? new List<FileRow>())
                dbMap.TryAdd(r.Path, r);
        }
        catch (Exception ex) { CrashLog("讀取雙欄列表失敗：" + ex); }

        Dictionary<string, List<string>> tags = new(StringComparer.OrdinalIgnoreCase);
        if (_db is not null)
        {
            try
            {
                tags = _db.TagsByPath(paths);
            }
            catch { }
        }

        var clapItems = BuildDualAssetItems(clapHits, dbMap, tags);
        var glapItems = BuildDualAssetItems(glapHits, dbMap, tags);

        _all.Clear();
        _all.AddRange(clapItems);
        _all.AddRange(glapItems);
        _selection.Clear();
        _selected.Clear();
        _anchor = null;
        RebuildItemIndex();
        ShowDetail(null);

        if (AssetAreaGrid is not null) AssetAreaGrid.Visibility = Visibility.Collapsed;
        if (AiDualPane is not null) AiDualPane.Visibility = Visibility.Visible;
        if (DualClap2List is not null) DualClap2List.ItemsSource = clapItems;
        if (DualGlapList is not null) DualGlapList.ItemsSource = glapItems;

        if (DualClap2Empty is not null) DualClap2Empty.Visibility = clapItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (DualGlapEmpty is not null) DualGlapEmpty.Visibility = glapItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (DualClap2Stat is not null) DualClap2Stat.Text = Lang.T($"{clapItems.Count} 条 · 32kHz 高频/跨模态语义");
        if (DualGlapStat is not null) DualGlapStat.Text = Lang.T($"{glapItems.Count} 条 · 16kHz 原生多语中英融合");

        _similarAnchor = payload.FusedHits.FirstOrDefault()?.FullPath ?? "";
        _similarOrder = payload.FusedHits.Select(h => h.FullPath).ToList();

        ShowAiResultBar(showSimMode: false);
        SyncActiveTabFromView();
        CaptureActiveTab();
        SaveTabs();
        if (recordNav) RecordAiTextNav(payload);
        SetKeyZone(KeyZone.Content);
        FocusKeyboard(true);
    }

    private List<AssetItem> BuildDualAssetItems(
        List<AiSearchHit> hits,
        Dictionary<string, FileRow> dbMap,
        Dictionary<string, List<string>> tags)
    {
        var list = new List<AssetItem>(hits.Count);
        foreach (var h in hits)
        {
            if (string.IsNullOrWhiteSpace(h.FullPath)) continue;
            FileRow row;
            if (dbMap.TryGetValue(h.FullPath, out var existing))
                row = existing;
            else if (File.Exists(h.FullPath))
                row = BuildExternalAnchorRow(h.FullPath);
            else
                continue;

            var item = CreateAsset(row);
            if (tags.TryGetValue(row.Path, out var t)) item.SetTags(t);

            item.AiClipStartSec = h.Start;
            item.AiClipEndSec = h.End;
            item.AiConsensus = h.Consensus;
            item.AiTagText = FormatAiTag(h);

            item.AiRelPathText = !string.IsNullOrWhiteSpace(h.RelPath) ? h.RelPath.TrimStart('@') : row.Dir;
            item.AiBestClipText = (h.Start is double s && h.End is double e && e > s)
                ? Lang.T($"最佳段 {FormatShortSec(s)}–{FormatShortSec(e)}")
                : "";
            item.AiScoreText = h.Score.ToString("0.000");

            double vecVal = h.VecScore
                ?? (h.Models.Count > 0 ? h.Models.Values.First() : h.Score);
            item.AiVecScoreText = Lang.T($"(向量 {vecVal:0.000})");
            item.AiKwBoostText = h.KwBoost > 0.001
                ? Lang.T($"+关键字 {h.KwBoost:0.00}")
                : "";

            list.Add(item);
        }
        return list;
    }

    private void AiTextModePill_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = AiTextModePill,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        string cur = string.Equals(_store.AiTextViewMode, "fused", StringComparison.OrdinalIgnoreCase) ? "fused" : "dual";
        void AddMode(string key, string label)
        {
            var mi = new MenuItem { Header = Lang.T(label), IsCheckable = true, IsChecked = cur == key };
            mi.Click += (_, _) =>
            {
                _store.AiTextViewMode = key;
                _store.Save();
                RefreshAiResultBar();
                if (_currentAiTextPayload is not null)
                    ApplyAiTextPayload(_currentAiTextPayload, recordNav: false);
            };
            menu.Items.Add(mi);
        }

        AddMode("dual", "双栏对照（CLAP2 / GLAP 長方形卡片）");
        AddMode("fused", "双模融合（CLAP2 + GLAP Z-score）");
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void DualCardFav_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is AssetItem item)
            ToggleFavorite(item);
    }

    private void DualCardLocate_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is AssetItem item)
            RevealAssetFolderInSidebar(item, inNewTab: true);
    }

    private async void DualCardSimilar_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not AssetItem item) return;

        if (item.AiClipStartSec is double s && item.AiClipEndSec is double end && (end - s) * 1000.0 >= Audio.SliceRenderer.MinSliceMs)
            await RunAiSimilarSelectionAsync(item.FilePath, item.DisplayName, s, end, openInNewTab: true);
        else
            await RunAiSimilarFileAsync(item.FilePath, item.DisplayName, null, null, openInNewTab: true);
    }
}
