using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// AI 找相似（CLAP2-Large + GLAP + Dasheng 三模融合）與視圖控制列（配方切換／排除人聲）。
/// </summary>
public partial class MainWindow
{
    private string _similarAnchor = "";
    private List<string> _similarOrder = new();
    private AiQueryContext? _aiContext;
    private bool _aiIsSimilarView;
    private readonly Dictionary<string, AiSimilarNavPayload> _aiSimilarTabPayloads = new(StringComparer.Ordinal);
    private string _currentAiNavKey = "";

    private sealed class AiSimilarNavPayload
    {
        public string NavKey { get; init; } = "";
        public string AnchorPath { get; init; } = "";
        public double? AnchorStartSec { get; init; }
        public double? AnchorEndSec { get; init; }
        public List<AiSearchHit> Hits { get; init; } = new();
        public Dictionary<string, double>? UsedWeights { get; init; }
        public string Title { get; init; } = "";
        public string StatText { get; init; } = "";
        public AiQueryContext? Context { get; init; }
        public string Settings { get; init; } = "";
        public ViewLocation Location => ViewLocation.AiSimilarResult(AnchorPath, AnchorStartSec, AnchorEndSec, Settings);
    }

    /// <summary>目前找相似用的設定：配方與是否排除人聲。</summary>
    private string AiSimilarSettings() => $"{_store.AiSimilarMode}|{(_store.AiExcludeVo ? "novo" : "all")}";

    private string BuildAiSimilarNavKey(string kind, string filePath, double? startSec, double? endSec)
    {
        string range = (startSec is double s && endSec is double e && e > s) ? $"{s:0.00}-{e:0.00}" : "";
        return $"ai-sim|{kind}|{filePath}|{range}|{AiSimilarSettings()}";
    }

    private sealed class AiQueryContext
    {
        public string Kind { get; init; } = ""; // "text" | "file" | "selection"
        public string Text { get; init; } = "";
        public string FilePath { get; init; } = "";
        public double? StartSec { get; init; }
        public double? EndSec { get; init; }

        public static AiQueryContext FromText(string text) => new() { Kind = "text", Text = text };
        public static AiQueryContext FromFile(string path, double? startSec = null, double? endSec = null) =>
            new() { Kind = "file", FilePath = path, StartSec = startSec, EndSec = endSec };
        public static AiQueryContext FromSelection(string path, double startSec, double endSec) =>
            new() { Kind = "selection", FilePath = path, StartSec = startSec, EndSec = endSec };
    }

    private void RememberAiContext(AiQueryContext ctx) => _aiContext = ctx;

    /// <summary>可拿來搜相似的外部音檔；.aac 不入庫，但 AI 引擎能解碼，故另外放行。</summary>
    private static bool IsExternalAudio(string path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path)
        && (AudioFormats.IsAudio(path) || Path.GetExtension(path).Equals(".aac", StringComparison.OrdinalIgnoreCase));

    private async void PlayerFindSimilar_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var item = _detailItem ?? _nowPlaying ?? (_selected.Count == 1 ? _selected.First() : null);
        if (item is null)
        {
            ShowToast("请先选中一个音效");
            return;
        }

        if (HasActiveDetailSelection(out double inMs, out double outMs))
        {
            if (outMs - inMs < Audio.SliceRenderer.MinSliceMs)
            {
                ShowToast($"选区太短（至少需 {Audio.SliceRenderer.MinSliceMs:0} 毫秒）");
                return;
            }
            await RunAiSimilarSelectionAsync(item.FilePath, item.DisplayName, inMs / 1000.0, outMs / 1000.0, openInNewTab: true);
            return;
        }

        await RunAiSimilarFileAsync(item.FilePath, item.DisplayName, null, null, openInNewTab: true);
    }

    private async void ExternalSimilarBtn_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Lang.T("选择外部音档以声搜声"),
            Filter = Lang.T("音频文件") +
                     "|*.wav;*.mp3;*.flac;*.ogg;*.m4a;*.aiff;*.aif;*.aac;*.opus;*.wma|" +
                     Lang.T("所有文件") + "|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;
        if (!IsExternalAudio(dlg.FileName))      // 「所有文件」仍可能選到影片等非音檔
        {
            ShowToast("请选择音频文件");
            return;
        }
        await RunAiSimilarExternalFileAsync(dlg.FileName);
    }

    private void ExternalSimilarBtn_DragOver(object sender, DragEventArgs e)
    {
        bool ok = false;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
            ok = files.Any(IsExternalAudio);

        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        if (ok && ExternalSimilarDash is not null)
        {
            ExternalSimilarDash.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Accent");
            ExternalSimilarDash.StrokeThickness = 1.5;
        }
    }

    private void ExternalSimilarBtn_DragLeave(object sender, DragEventArgs e)
    {
        ResetExternalSimilarBorder();
    }

    private async void ExternalSimilarBtn_Drop(object sender, DragEventArgs e)
    {
        ResetExternalSimilarBorder();
        e.Handled = true;

        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] files)
            return;

        var hit = files.FirstOrDefault(IsExternalAudio);
        if (hit is null)
        {
            ShowToast("请选择音频文件");
            return;
        }

        await RunAiSimilarExternalFileAsync(hit);
    }

    private void ResetExternalSimilarBorder()
    {
        if (ExternalSimilarDash is null) return;
        ExternalSimilarDash.ClearValue(System.Windows.Shapes.Shape.StrokeProperty);
        ExternalSimilarDash.StrokeThickness = 1;
    }

    private Task RunAiSimilarExternalFileAsync(string filePath) =>
        RunAiSimilarFileAsync(filePath, Path.GetFileNameWithoutExtension(filePath), null, null, openInNewTab: true);

    private async void SemanticSimilar_Click(object sender, RoutedEventArgs e)
    {
        var item = _detailItem ?? (_selected.Count == 1 ? _selected.First() : null);
        if (item is null)
        {
            ShowToast("请先选中一个音效");
            return;
        }

        await RunAiSimilarFileAsync(item.FilePath, item.DisplayName, item.AiClipStartSec, item.AiClipEndSec, openInNewTab: true);
    }

    private async Task RunAiSimilarFileAsync(string filePath, string displayName, double? startSec = null, double? endSec = null, bool openInNewTab = true)
    {
        try
        {
            if (!await EnsureAiReadyAsync() || _aiClient is null) return;

            var ct = BeginAiQueryToken();
            ShowToast($"AI 找相似「{displayName}」…");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool needAnchorFallback = _db is null || _db.FilesByPaths(new[] { filePath }).Count == 0;
            var anchorTask = needAnchorFallback ? Task.Run(() => BuildExternalAnchorRow(filePath), ct) : null;
            var resp = await _aiClient.SimilarAsync(
                filePath,
                startSec,
                endSec,
                mode: _store.AiSimilarMode,
                k: 120,
                excludeVo: _store.AiExcludeVo,
                ct: ct);
            var anchorFallback = anchorTask is not null ? await anchorTask : null;
            if (ct.IsCancellationRequested) return;

            if (resp is null || !string.IsNullOrEmpty(resp.Error))
            {
                ShowToast(resp?.Error ?? "AI 找相似失败");
                return;
            }
            if (resp.Hits.Count == 0)
            {
                ShowToast("没有找到足够相似的音效");
                return;
            }

            var payload = new AiSimilarNavPayload
            {
                NavKey = BuildAiSimilarNavKey("file", filePath, startSec, endSec),
                Settings = AiSimilarSettings(),
                AnchorPath = filePath,
                AnchorStartSec = startSec,
                AnchorEndSec = endSec,
                Hits = resp.Hits,
                UsedWeights = resp.UsedWeights,
                Title = "相似：" + displayName,
                StatText = $"{resp.Hits.Count} 條 · 與「{Path.GetFileNameWithoutExtension(filePath)}」相似 · {sw.ElapsedMilliseconds} ms",
                Context = AiQueryContext.FromFile(filePath, startSec, endSec)
            };
            ApplyAiSimilarPayload(payload, openInNewTab: openInNewTab, anchorFallbackRow: anchorFallback, recordNav: true);

            Log.Action("search", $"ai-similar mode={_store.AiSimilarMode} file={Path.GetFileName(filePath)} found={resp.Hits.Count} ms={sw.ElapsedMilliseconds}");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Warn("AI找相似", "失敗", ex);
            ShowToast("AI 找相似出錯，請查看記錄");
        }
    }

    private void ApplyAiSimilarPayload(
        AiSimilarNavPayload payload,
        bool openInNewTab,
        FileRow? anchorFallbackRow = null,
        bool recordNav = true)
    {
        if (openInNewTab) PrepareNewSimilarTab(payload.Title);

        if (_activeTab >= 0 && _activeTab < _tabs.Count)
        {
            _aiSimilarTabPayloads[_tabs[_activeTab].Id] = payload;
            _aiTextTabPayloads.Remove(_tabs[_activeTab].Id);
        }

        if (payload.Context is not null)
            RememberAiContext(payload.Context);

        _currentAiNavKey = payload.NavKey;
        _currentAiLocation = payload.Location;

        LoadAiResultView(
            anchorPath: payload.AnchorPath,
            hits: payload.Hits,
            title: payload.Title,
            statText: payload.StatText,
            isSimilarMode: true,
            anchorStartSec: payload.AnchorStartSec,
            anchorEndSec: payload.AnchorEndSec,
            openInNewTab: false,
            anchorFallbackRow: anchorFallbackRow,
            usedWeights: payload.UsedWeights);

        if (recordNav)
            RecordAiSimilarNav(payload);
    }

    private void LoadAiResultView(
        string anchorPath,
        List<AiSearchHit> hits,
        string title,
        string statText,
        bool isSimilarMode,
        double? anchorStartSec = null,
        double? anchorEndSec = null,
        bool openInNewTab = false,
        FileRow? anchorFallbackRow = null,
        Dictionary<string, double>? usedWeights = null)
    {
        if (openInNewTab) PrepareNewSimilarTab(title);

        ClearSearch();
        _viewKind = ViewKind.Similar;
        _favoritesOnly = false;
        _globalScope = true;
        _viewLibRoot = "*";
        _currentFolder = null;
        _aiIsSimilarView = isSimilarMode;
        _preserveSimilarOrder = true;
        ClearColumnSortIndicator();
        UpdateSortLabel();

        var orderedHits = hits.OrderByDescending(h => h.Score).ToList();

        PrepareQuickView(title);

        var dbMap = new Dictionary<string, FileRow>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var neededPaths = new List<string>(orderedHits.Count + 1);
            if (!string.IsNullOrWhiteSpace(anchorPath)) neededPaths.Add(anchorPath);
            neededPaths.AddRange(orderedHits.Select(h => h.FullPath));
            foreach (var r in _db?.FilesByPaths(neededPaths) ?? new List<FileRow>())
                dbMap.TryAdd(r.Path, r);
        }
        catch (Exception ex)
        {
            CrashLog("讀取相似列表失敗：" + ex);
        }

        var rows = new List<FileRow>(orderedHits.Count + 1);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var orderList = new List<string>(orderedHits.Count + 1);
        var hitByPath = new Dictionary<string, AiSearchHit>(StringComparer.OrdinalIgnoreCase);

        // 第一列固定顯示參考音源自身，底下嚴格排除自己並依相似度由高至低排列
        if (isSimilarMode && !string.IsNullOrWhiteSpace(anchorPath) && seenPaths.Add(anchorPath))
        {
            if (dbMap.TryGetValue(anchorPath, out var anchorDb))
            {
                rows.Add(anchorDb);
                orderList.Add(anchorPath);
            }
            else if (anchorFallbackRow is not null)
            {
                rows.Add(anchorFallbackRow);
                orderList.Add(anchorPath);
            }
            else if (File.Exists(anchorPath))
            {
                rows.Add(BuildExternalAnchorRow(anchorPath));
                orderList.Add(anchorPath);
            }
        }

        foreach (var h in orderedHits)
        {
            if (string.IsNullOrWhiteSpace(h.FullPath)) continue;
            if (!seenPaths.Add(h.FullPath)) continue;
            hitByPath[h.FullPath] = h;

            if (dbMap.TryGetValue(h.FullPath, out var existing))
            {
                rows.Add(existing);
                orderList.Add(h.FullPath);
            }
            else if (File.Exists(h.FullPath))
            {
                rows.Add(BuildExternalAnchorRow(h.FullPath));
                orderList.Add(h.FullPath);
            }
        }

        _similarAnchor = anchorPath;
        _similarOrder = orderList;

        SetAssets(rows, statOverride: statText, after: () =>
        {
            foreach (var asset in _all)
            {
                if (isSimilarMode && !string.IsNullOrWhiteSpace(anchorPath) &&
                    string.Equals(asset.FilePath, anchorPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (anchorStartSec is double s && anchorEndSec is double e && e > s)
                    {
                        asset.AiClipStartSec = s;
                        asset.AiClipEndSec = e;
                        asset.AiTagText = Lang.T($"参考音源 · {FormatShortSec(s)}–{FormatShortSec(e)}");
                    }
                    else
                    {
                        asset.AiTagText = Lang.T("参考音源");
                    }
                    continue;
                }

                if (!hitByPath.TryGetValue(asset.FilePath, out var h)) continue;
                asset.AiClipStartSec = h.Start;
                asset.AiClipEndSec = h.End;
                asset.AiConsensus = h.Consensus;
                asset.AiTagText = AiTagFormatter.FormatTag(h, includeScore: true, usedWeights);
            }
        });

        ShowAiResultBar(isSimilarMode);
        SyncActiveTabFromView();
        CaptureActiveTab();
        SaveTabs();
    }

    /// <summary>為庫外參考音檔建立可顯示與試聽的列表行。</summary>
    private static FileRow BuildExternalAnchorRow(string filePath)
    {
        long sz = 0;
        try { sz = new FileInfo(filePath).Length; } catch { }

        double durMs = 0;
        int sr = 0, bits = 0, ch = 0;
        byte[]? peaks = null;

        try
        {
            var wav = Audio.WavReader.TryRead(filePath);
            if (wav is not null && wav.DurationMs > 0)
            {
                durMs = wav.DurationMs;
                sr = wav.SampleRate;
                bits = wav.Bits;
                ch = wav.Channels;
                peaks = Audio.WavReader.ComputePeaksQuantized(filePath, wav);
            }

            if (peaks is null && AudioFormats.IsAudio(filePath))
            {
                var clip = Audio.AudioClip.Load(filePath);
                if (clip is not null)
                {
                    durMs = clip.DurationMs;
                    sr = clip.SampleRate;
                    ch = clip.Channels;
                    bits = 16;
                    peaks = QuantizeSamplesToPeaks(clip.Samples, clip.Channels, Audio.WavReader.PeakPoints);
                }
            }
        }
        catch { }

        return new FileRow
        {
            Path = filePath,
            Dir = Path.GetDirectoryName(filePath) ?? "",
            Name = Path.GetFileNameWithoutExtension(filePath),
            Size = sz,
            DurationMs = durMs,
            SampleRate = sr,
            Bits = bits,
            Channels = ch,
            Peaks = peaks,
            Ok = true
        };
    }

    private static byte[]? QuantizeSamplesToPeaks(float[] samples, int channels, int points)
    {
        if (samples.Length == 0 || channels <= 0) return null;
        int totalFrames = samples.Length / channels;
        if (totalFrames <= 0) return null;

        int n = Math.Min(points, Math.Max(8, totalFrames));
        var outBytes = new byte[n];
        for (int i = 0; i < n; i++)
        {
            int f0 = (int)((long)i * totalFrames / n);
            int f1 = Math.Max(f0 + 1, (int)((long)(i + 1) * totalFrames / n));
            f1 = Math.Min(totalFrames, f1);
            float m = 0f;
            for (int f = f0; f < f1; f++)
            {
                int idx = f * channels;
                for (int c = 0; c < channels; c++)
                {
                    float v = Math.Abs(samples[idx + c]);
                    if (v > m) m = v;
                }
            }
            outBytes[i] = (byte)(Math.Clamp(m, 0f, 1f) * 255);
        }
        return outBytes;
    }

    private static string FormatAiTag(AiSearchHit h) => AiTagFormatter.FormatTag(h, includeScore: false);

    private static string FormatShortSec(double sec) => AiTagFormatter.FormatShortSec(sec);

    private void ShowAiResultBar(bool showSimMode)
    {
        if (AiResultBar is null) return;
        AiResultBar.Visibility = Visibility.Visible;
        if (AiSimModePill is not null)
            AiSimModePill.Visibility = showSimMode ? Visibility.Visible : Visibility.Collapsed;
        if (AiTextModePill is not null)
            AiTextModePill.Visibility = showSimMode ? Visibility.Collapsed : Visibility.Visible;
        RefreshAiResultBar();
    }

    private void HideAiResultBar()
    {
        _aiIsSimilarView = false;
        _currentAiNavKey = "";
        if (AiResultBar is not null)
            AiResultBar.Visibility = Visibility.Collapsed;
        if (AiDualPane is not null)
            AiDualPane.Visibility = Visibility.Collapsed;
        if (AssetAreaGrid is not null)
            AssetAreaGrid.Visibility = Visibility.Visible;
    }

    private void RefreshAiResultBar()
    {
        if (AiTextModeText is not null)
        {
            bool isFused = string.Equals(_store.AiTextViewMode, "fused", StringComparison.OrdinalIgnoreCase);
            Lang.SetText(AiTextModeText, isFused ? "视图：双模融合" : "视图：双栏对照");
        }
        if (AiSimModeText is not null)
        {
            string label = _store.AiSimilarMode switch
            {
                "acoustic" => "配方：纯声学",
                "semantic" => "配方：同类事件",
                _ => "配方：均衡"
            };
            Lang.SetText(AiSimModeText, label);
        }
        if (AiVoFilterText is not null)
        {
            Lang.SetText(AiVoFilterText, _store.AiExcludeVo ? "排除人声：开" : "排除人声：关");
        }
        if (AiVoFilterPill is not null)
        {
            AiVoFilterPill.Style = (Style)FindResource(_store.AiExcludeVo ? "BtnPillOn" : "BtnPill");
        }
    }

    private void AiSimModePill_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = AiSimModePill,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        void AddOpt(string key, string label)
        {
            var mi = new MenuItem { Header = label, IsCheckable = true, IsChecked = _store.AiSimilarMode == key };
            mi.Click += async (_, _) =>
            {
                _store.AiSimilarMode = key;
                _store.Save();
                RefreshAiResultBar();
                await RerunCurrentAiContextAsync();
            };
            menu.Items.Add(mi);
        }

        AddOpt("balanced", "⚖️ 均衡合力 (40% Dasheng + 35% CLAP2 + 25% GLAP)");
        AddOpt("acoustic", "🎧 純聲學疊層 (60% Dasheng + 40% CLAP2)");
        AddOpt("semantic", "🏷️ 同類事件語意 (55% CLAP2 + 45% GLAP)");
        menu.IsOpen = true;
        e.Handled = true;
    }

    private async void AiVoFilterPill_Click(object sender, RoutedEventArgs e)
    {
        _store.AiExcludeVo = !_store.AiExcludeVo;
        _store.Save();
        RefreshAiResultBar();
        e.Handled = true;
        await RerunCurrentAiContextAsync();
    }

    private async Task RerunCurrentAiContextAsync()
    {
        if (_aiContext is null) return;
        switch (_aiContext.Kind)
        {
            case "text":
                await RunSemanticTextSearchAsync(_aiContext.Text, openInNewTab: false);
                break;
            case "file":
                await RunAiSimilarFileAsync(_aiContext.FilePath, Path.GetFileNameWithoutExtension(_aiContext.FilePath), _aiContext.StartSec, _aiContext.EndSec, openInNewTab: false);
                break;
            case "selection":
                if (_aiContext.StartSec is double s && _aiContext.EndSec is double end)
                    await RunAiSimilarSelectionAsync(_aiContext.FilePath, Path.GetFileNameWithoutExtension(_aiContext.FilePath), s, end, openInNewTab: false);
                break;
        }
    }
}
