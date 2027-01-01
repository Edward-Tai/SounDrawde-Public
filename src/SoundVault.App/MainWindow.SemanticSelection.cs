using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 「用選區找相似」：直接把波形上框選的秒數區間交給 AI 引擎抽出 CLAP2-Large + GLAP + Dasheng 三模向量進行比對。
/// </summary>
public partial class MainWindow
{
    private async void SemanticSimilarToSelection_Click(object sender, RoutedEventArgs e)
    {
        var item = _detailItem ?? (_selected.Count == 1 ? _selected.First() : null);
        if (item is null)
        {
            ShowToast("請先選中一個音效");
            return;
        }

        double inMs = DetailWave?.InMs ?? 0;
        double outMs = DetailWave?.OutMs ?? 0;
        double lenMs = outMs - inMs;

        if (lenMs < Audio.SliceRenderer.MinSliceMs)
        {
            ShowToast($"請先在這條波形上拖出一段選區（至少 {Audio.SliceRenderer.MinSliceMs:0} 毫秒）");
            return;
        }

        await RunAiSimilarSelectionAsync(item.FilePath, item.DisplayName, inMs / 1000.0, outMs / 1000.0, openInNewTab: true);
    }

    private async Task RunAiSimilarSelectionAsync(string filePath, string displayName, double startSec, double endSec, bool openInNewTab = true)
    {
        try
        {
            if (!await EnsureAiReadyAsync() || _aiClient is null) return;

            var ct = BeginAiQueryToken();
            ShowToast($"AI 按選區找相似（{startSec:0.0}s–{endSec:0.0}s）…");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool needAnchorFallback = _db is null || _db.FilesByPaths(new[] { filePath }).Count == 0;
            var anchorTask = needAnchorFallback ? Task.Run(() => BuildExternalAnchorRow(filePath), ct) : null;
            var resp = await _aiClient.SimilarSelectionAsync(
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
                ShowToast(resp?.Error ?? "選區找相似失敗");
                return;
            }
            if (resp.Hits.Count == 0)
            {
                ShowToast("沒有找到相近的音效");
                return;
            }

            var payload = new AiSimilarNavPayload
            {
                NavKey = BuildAiSimilarNavKey("selection", filePath, startSec, endSec),
                Settings = AiSimilarSettings(),
                AnchorPath = filePath,
                AnchorStartSec = startSec,
                AnchorEndSec = endSec,
                Hits = resp.Hits,
                UsedWeights = resp.UsedWeights,
                Title = $"選區相似（{startSec:0.0}–{endSec:0.0}s）：{displayName}",
                StatText = $"{resp.Hits.Count} 條 · 選區「{Path.GetFileNameWithoutExtension(filePath)}」· {sw.ElapsedMilliseconds} ms",
                Context = AiQueryContext.FromSelection(filePath, startSec, endSec)
            };
            ApplyAiSimilarPayload(payload, openInNewTab: openInNewTab, anchorFallbackRow: anchorFallback, recordNav: true);

            Log.Action("search", $"ai-similar-selection file={Path.GetFileName(filePath)} range={startSec:0.00}-{endSec:0.00}s found={resp.Hits.Count} ms={sw.ElapsedMilliseconds}");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Warn("AI選區找相似", "失敗", ex);
            ShowToast("選區找相似出錯，請查看記錄");
        }
    }
}
