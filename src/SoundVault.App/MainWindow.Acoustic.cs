using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 進階聲學屬性（LUFS / 峰值 / 估算調性 / 立體聲寬度）：
/// - 選中單一音檔時採「即時按需」背景計算並寫回 index.db。
/// - 右鍵資料夾或庫可啟動／停止範圍批次背景分析，支援斷點續算且不阻塞介面。
/// </summary>
public partial class MainWindow
{
    private readonly HashSet<string> _acousticInFlight = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _acousticBatchCts;
    private Task? _acousticBatchTask;
    private bool _acousticBatchRunning;
    private int _acousticBatchDone;
    private int _acousticBatchTotal;

    private void UpdateDetailAcousticUi(AssetItem item)
    {
        if (DetailLufs is null || DetailPeak is null || DetailKey is null || DetailWidth is null)
            return;

        if (item.HasAcoustic)
        {
            DetailLufs.Text = item.Lufs!.Value <= -69.5 ? Lang.T("静音") : $"{item.Lufs.Value:0.0} LUFS";
            DetailPeak.Text = item.PeakDb.HasValue && item.PeakDb.Value > -119.5
                ? $"{item.PeakDb.Value:0.0} dBFS"
                : "—";
            DetailKey.Text = string.IsNullOrEmpty(item.EstKey) ? Lang.T("无明显音高") : item.EstKey;
            DetailWidth.Text = Lang.T(AcousticAnalyzer.FormatWidth(item.StereoWidth, item.Channels));
            return;
        }

        DetailLufs.Text = Lang.T("分析中…");
        DetailPeak.Text = "—";
        DetailKey.Text = "—";
        DetailWidth.Text = item.Channels == 1 ? Lang.T("单声道") : "—";
        EnsureAcousticOnDemand(item);
    }

    private void EnsureAcousticOnDemand(AssetItem item)
    {
        string path = item.FilePath;
        if (string.IsNullOrWhiteSpace(path)) return;

        lock (_acousticInFlight)
        {
            if (!_acousticInFlight.Add(path)) return;
        }

        _ = Task.Run(() =>
        {
            AcousticAnalyzer.AcousticResult? res = null;
            try
            {
                res = AcousticAnalyzer.AnalyzeFile(path);
                if (res is { } r && _db is not null)
                {
                    _db.SetAcousticBatch(new[]
                    {
                        new AcousticRow(path, r.Lufs, r.PeakDb, r.EstKey, r.StereoWidth, AcousticAnalyzer.CurrentVersion)
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Warn("声学", "按需分析失敗：" + path, ex);
            }
            finally
            {
                lock (_acousticInFlight) _acousticInFlight.Remove(path);
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (res is { } r)
                {
                    item.Lufs = r.Lufs;
                    item.PeakDb = r.PeakDb;
                    item.EstKey = r.EstKey;
                    item.StereoWidth = r.StereoWidth;
                    item.AcousticVer = AcousticAnalyzer.CurrentVersion;
                    MarkAssetStale(item);
                    if (ReferenceEquals(_detailItem, item))
                        UpdateDetailAcousticUi(item);
                }
                else if (ReferenceEquals(_detailItem, item))
                {
                    if (DetailLufs is not null) DetailLufs.Text = "—";
                    if (DetailPeak is not null) DetailPeak.Text = "—";
                    if (DetailKey is not null) DetailKey.Text = "—";
                    if (DetailWidth is not null) DetailWidth.Text = item.Channels == 1 ? Lang.T("单声道") : "—";
                }
            }));
        });
    }

    private void StopAcousticBatchAnalysis(bool waitForExit = false)
    {
        var task = _acousticBatchTask;
        try { _acousticBatchCts?.Cancel(); } catch { }
        if (waitForExit)
        {
            if (task is not null && !task.IsCompleted)
            {
                try { task.Wait(1500); } catch { }
            }
            return;
        }
        if (_acousticBatchRunning)
            ShowToast($"正在停止声学属性分析（{_acousticBatchDone}/{_acousticBatchTotal}）");
    }

    private void StartAcousticBatchAnalysis(string? scopeDir, string scopeLabel)
    {
        if (_db is null)
        {
            ShowToast("索引库未就绪");
            return;
        }
        if (_acousticBatchRunning)
        {
            ShowToast($"已有分析任务进行中（{_acousticBatchDone}/{_acousticBatchTotal}）");
            return;
        }

        var db = _db;
        var cts = new CancellationTokenSource();
        _acousticBatchCts = cts;
        _acousticBatchRunning = true;
        _acousticBatchDone = 0;
        _acousticBatchTotal = 0;

        _acousticBatchTask = Task.Run(() =>
        {
            var ct = cts.Token;
            int done = 0;
            int total = 0;
            var batch = new List<AcousticRow>(32);
            var batchGate = new object();
            long lastToastTick = Environment.TickCount64;

            void FlushBatch()
            {
                AcousticRow[]? snap = null;
                lock (batchGate)
                {
                    if (batch.Count == 0) return;
                    snap = batch.ToArray();
                    batch.Clear();
                }
                try { db.SetAcousticBatch(snap); }
                catch (Exception ex) { Log.Warn("声学", "批次寫入 index.db 失敗", ex); }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    foreach (var row in snap)
                    {
                        MarkAssetStale(row.Path);
                        if (!_itemsByPath.TryGetValue(row.Path, out var a)) continue;
                        a.Lufs = row.Lufs;
                        a.PeakDb = row.PeakDb;
                        a.EstKey = row.EstKey;
                        a.StereoWidth = row.StereoWidth;
                        a.AcousticVer = row.Ver;
                        if (ReferenceEquals(_detailItem, a))
                            UpdateDetailAcousticUi(a);
                    }
                }));
            }

            try
            {
                var pending = db.PathsMissingAcoustic(scopeDir, AcousticAnalyzer.CurrentVersion);
                total = pending.Count;
                _acousticBatchTotal = total;

                if (total == 0)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                        ShowToast($"「{scopeLabel}」所有音档皆已完成声学属性分析")));
                    return;
                }

                Dispatcher.BeginInvoke(new Action(() =>
                    ShowToast($"开始分析「{scopeLabel}」声学属性：共 {total:N0} 条")));

                var opts = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2),
                    CancellationToken = ct
                };

                Parallel.ForEach(pending, opts, path =>
                {
                    if (ct.IsCancellationRequested) return;
                    var res = AcousticAnalyzer.AnalyzeFile(path);
                    if (res is { } r)
                    {
                        bool needFlush = false;
                        lock (batchGate)
                        {
                            batch.Add(new AcousticRow(path, r.Lufs, r.PeakDb, r.EstKey, r.StereoWidth, AcousticAnalyzer.CurrentVersion));
                            if (batch.Count >= 32) needFlush = true;
                        }
                        if (needFlush) FlushBatch();
                    }

                    int cur = Interlocked.Increment(ref done);
                    _acousticBatchDone = cur;
                    long nowTick = Environment.TickCount64;
                    long prevTick = Volatile.Read(ref lastToastTick);
                    if (nowTick - prevTick >= 2500 && Interlocked.CompareExchange(ref lastToastTick, nowTick, prevTick) == prevTick)
                    {
                        Log.Info("声学", $"分析進度 {scopeLabel}: {cur}/{total}");
                        Dispatcher.BeginInvoke(new Action(() =>
                            ShowToast($"声学分析中：{cur:N0} / {total:N0}（右键文件夹可停止）")));
                    }
                });

                FlushBatch();
                Log.Info("声学", $"完成分析 {scopeLabel}: {done}/{total}");
                Dispatcher.BeginInvoke(new Action(() =>
                    ShowToast($"「{scopeLabel}」声学属性分析完成：{done:N0} 条")));
            }
            catch (OperationCanceledException)
            {
                FlushBatch();
                Log.Info("声学", $"已取消分析 {scopeLabel}: {done}/{total}");
                Dispatcher.BeginInvoke(new Action(() =>
                    ShowToast($"已停止声学分析（已完成 {done:N0} / {total:N0}，下次可续算）")));
            }
            catch (Exception ex)
            {
                FlushBatch();
                Log.Warn("声学", "批次分析例外：" + scopeLabel, ex);
                Dispatcher.BeginInvoke(new Action(() =>
                    ShowToast($"声学分析中断：{ex.Message}")));
            }
            finally
            {
                _acousticBatchRunning = false;
                if (ReferenceEquals(_acousticBatchCts, cts))
                {
                    _acousticBatchCts = null;
                    _acousticBatchTask = null;
                }
                cts.Dispose();
            }
        });
    }
}
