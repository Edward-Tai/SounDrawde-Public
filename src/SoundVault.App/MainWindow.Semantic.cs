using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SoundVault.App.Dialogs;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// AI 智慧檢索背景引擎生命週期與狀態膠囊（CLAP2-Large + GLAP + Dasheng）。
/// </summary>
public partial class MainWindow
{
    private AiSidecarClient? _aiClient;
    private AiStatus? _aiStatus;
    private DispatcherTimer? _aiTimer;
    private bool _aiPolling;
    private bool _aiWasUpdating;
    private string? _aiConfigSignature;
    private int _aiNullPollCount;
    private CancellationTokenSource? _aiQueryCts;
    private bool _aiIndexSyncing;
    private string _aiIndexSyncLabel = "";
    private CancellationTokenSource? _aiIndexSyncCts;

    internal AiSidecarClient? AiClient => _aiClient;

    private CancellationToken BeginAiQueryToken()
    {
        try { _aiQueryCts?.Cancel(); _aiQueryCts?.Dispose(); } catch { }
        _aiQueryCts = new CancellationTokenSource();
        return _aiQueryCts.Token;
    }

    private void StartAiPolling(int intervalSeconds = 2)
    {
        if (_aiTimer is null) return;
        _aiNullPollCount = 0;
        _aiTimer.Interval = TimeSpan.FromSeconds(intervalSeconds);
        if (!_aiTimer.IsEnabled) _aiTimer.Start();
    }

    private void StopAiPolling()
    {
        _aiNullPollCount = 0;
        _aiTimer?.Stop();
    }

    private void InitSemantic()
    {
        try
        {
            _aiClient = new AiSidecarClient(_store.AiPort, _store.AiEngineDir, AiEngineConfig.ConfigPathIn(AppPaths.DataDir));

            _aiInstaller = AiInstaller.TryCreate(AppContext.BaseDirectory, Path.Combine(AppPaths.DataDir, "ai"));

            _aiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _aiTimer.Tick += async (_, _) => await PollAiStatusAsync();

            if (_store.AiAutoStart && _aiClient.HasEngine)
            {
                StartAiPolling(2);
                _ = StartAiEngineAsync(silent: true);
            }
            else
            {
                RefreshSemanticPill();
                if (_aiClient.HasEngine) _ = ProbeAiOnceAsync();
            }
            StartPendingAiInstall();
        }
        catch (Exception ex)
        {
            Log.Warn("AI引擎", "初始化失敗", ex);
        }
    }

    /// <summary>把目前的音效庫清單交給 AI 引擎（開發機的引擎自帶設定，不寫）。</summary>
    private void SaveAiEngineConfig()
    {
        if (_aiClient is not { IsManaged: true }) return;
        string signature = string.Join("|", _store.Libraries);
        if (signature == _aiConfigSignature) return;
        try
        {
            AiEngineConfig.Save(AppPaths.DataDir, _store.Libraries);
            _aiConfigSignature = signature;
        }
        catch (Exception ex)
        {
            Log.Warn("AI引擎", "寫入 AI 設定失敗", ex);
        }
    }

    private async Task ProbeAiOnceAsync()
    {
        if (_aiClient is null) return;
        try
        {
            var st = await _aiClient.GetStatusAsync();
            if (st is not null)
            {
                _aiStatus = st;
                RefreshSemanticPill();
                StartAiPolling(st.State == "ready" ? 10 : 2);
            }
        }
        catch { }
    }

    private async Task StartAiEngineAsync(bool silent = false)
    {
        if (_aiClient is null || _aiInstaller is { IsRunning: true }) return;
        if (!_aiClient.HasEngine)
        {
            if (!silent) ShowToast(Lang.T("这台电脑尚未安装 AI"));
            RefreshSemanticPill();
            return;
        }

        if (!silent) ShowToast("正在啟動 AI 引擎…");
        SaveAiEngineConfig();
        StartAiPolling(2);
        bool ok = await _aiClient.StartAsync();
        await PollAiStatusAsync();
        if (!ok && !silent) ShowToast("AI 引擎啟動失敗，請查看記錄");
    }

    /// <summary>確保 AI 引擎已就緒；若仍在載入或未啟動則自動喚起並等待最多 45 秒。</summary>
    private async Task<bool> EnsureAiReadyAsync()
    {
        if (_aiIndexSyncing)
        {
            ShowToast(Lang.T("AI 索引正在同步中，請完成後再檢索"));
            return false;
        }
        if (_aiClient is null)
        {
            ShowToast("AI 引擎尚未初始化");
            return false;
        }
        if (_aiInstaller is { IsRunning: true })
        {
            ShowToast(Lang.T("正在安装 AI，完成后即可使用"));
            return false;
        }
        if (!_aiClient.HasEngine)
        {
            ShowToast(Lang.T("这台电脑尚未安装 AI"));
            return false;
        }

        var st = await _aiClient.GetStatusAsync();
        if (st is null)
        {
            ShowToast("正在啟動 AI 引擎，請稍候…");
            SaveAiEngineConfig();
            StartAiPolling(2);
            bool started = await _aiClient.StartAsync();
            if (!started)
            {
                ShowToast("AI 引擎啟動失敗，請檢查 ai-engine 環境");
                return false;
            }
            st = await _aiClient.GetStatusAsync();
        }

        if (st is { State: "updating" })
        {
            ShowToast("AI 索引正在增量更新中，完成後即可檢索");
            return false;
        }

        if (st is { State: "loading" })
        {
            ShowToast("AI 模型載入中，請稍候…");
            for (int i = 0; i < 90; i++)
            {
                await Task.Delay(500);
                st = await _aiClient.GetStatusAsync();
                _aiStatus = st;
                RefreshSemanticPill();
                if (st is not null && st.State != "loading") break;
            }
            if (st is { State: "loading" })
            {
                ShowToast("AI 模型載入逾時，請稍後再試");
                return false;
            }
        }

        if (st is { State: "no_index" })
        {
            ShowToast(Lang.T("尚未建立 AI 索引，请到「设置 → AI 与语义」建立"));
            return false;
        }

        if (st is { State: "no_models" })
        {
            ShowToast(st.Message);
            return false;
        }

        if (st is null || st.State == "error")
        {
            ShowToast(string.IsNullOrWhiteSpace(st?.Error) ? "AI 引擎異常，請從右鍵選單重啟" : $"AI 引擎錯誤：{st.Error}");
            return false;
        }

        return st.State == "ready";
    }

    private async Task PollAiStatusAsync()
    {
        if (_aiPolling || _aiClient is null) return;
        _aiPolling = true;
        try
        {
            SaveAiEngineConfig();
            var st = await _aiClient.GetStatusAsync();
            _aiStatus = st;
            RefreshSemanticPill();
            if (st is not null) NoticeAiUpdateFinished(st);

            if (_aiTimer is not null)
            {
                if (st is null)
                {
                    if (!_aiClient.IsProcessAlive && ++_aiNullPollCount >= 3)
                        StopAiPolling();
                }
                else
                {
                    _aiNullPollCount = 0;
                    var desired = TimeSpan.FromSeconds(st.State is "ready" or "no_index" or "no_models" ? 10 : 2);
                    if (_aiTimer.Interval != desired) _aiTimer.Interval = desired;
                }
            }
        }
        catch { }
        finally { _aiPolling = false; }
    }

    private void RefreshSemanticPill()
    {
        if (SemanticPill is null || SemanticText is null) return;

        SemanticPill.Visibility = Visibility.Visible;
        if (_aiIndexSyncing)
        {
            Lang.SetText(SemanticText, _aiIndexSyncLabel);
            SemanticPill.ToolTip = Lang.T("正在背景同步 AI 索引，請稍候…");
            return;
        }
        if (_aiInstaller is { IsRunning: true } installing)
        {
            Lang.SetText(SemanticText, installing.Progress is { } done ? $"AI 安装中 {done:P0}" : "AI 安装中…");
            SemanticPill.ToolTip = installing.Message;
            return;
        }
        if (_aiClient is null || !_aiClient.HasEngine)
        {
            Lang.SetText(SemanticText, "AI 尚未安装");
            SemanticPill.ToolTip = Lang.T(AiNeedsInstall
                ? "这台电脑尚未安装 AI，点一下前往安装；仍可使用一般关键字搜索"
                : "这台电脑尚未安装 AI，仍可使用一般关键字搜索");
            return;
        }

        var st = _aiStatus;
        if (st is null)
        {
            Lang.SetText(SemanticText, _aiClient.IsProcessAlive ? "AI 启动中…" : "AI 已停止");
            SemanticPill.ToolTip = Lang.T("左鍵啟動 AI 引擎；右鍵顯示更多操作");
            return;
        }

        string countStr = st.TotalClips >= 1000 ? $"{st.TotalClips / 1000.0:0.#}K" : st.TotalClips.ToString();
        string text = st.State switch
        {
            "loading" => "AI 载入中…",
            "updating" => string.IsNullOrWhiteSpace(st.UpdateStatus?.Message) ? "AI 索引更新中…" : st.UpdateStatus.Message,
            "error" => "AI 异常",
            "no_index" => "AI 尚未建立索引",
            "no_models" => "AI 缺少模型",
            "ready" => st.Clap2Ready ? $"AI 就绪 · {countStr}" : $"AI 就绪 · 待补CLAP2",
            _ => "AI 已停止"
        };
        Lang.SetText(SemanticText, text);

        string vram = st.VramMb.HasValue ? $"\n顯存佔用：{st.VramMb} MB" : "";
        string models = st.Models.Count > 0 ? $"\n已載入：{string.Join(" + ", st.Models)}" : "";
        SemanticPill.ToolTip = $"{st.Message}{models}{vram}\n索引目錄：{st.IndexDir}";
    }

    private void SemanticPill_Click(object sender, RoutedEventArgs e)
    {
        if (_aiClient is null) return;
        if (AiNeedsInstall)
        {
            OpenAiSettings();
            return;
        }
        if (_aiStatus is null)
        {
            _ = StartAiEngineAsync(silent: false);
            return;
        }
        OpenSemanticMenu();
        e.Handled = true;
    }

    private void StartSemantic() => _ = StartAiEngineAsync(silent: false);

    private void SemanticPill_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (_aiClient is null) return;
        if (AiNeedsInstall)
        {
            OpenAiSettings();
            e.Handled = true;
            return;
        }
        OpenSemanticMenu();
        e.Handled = true;
    }

    private void OpenSemanticMenu()
    {
        if (_aiClient is null) return;

        var menu = new ContextMenu
        {
            PlacementTarget = SemanticPill,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Top
        };

        string headerInfo = _aiStatus is null
            ? "AI 引擎未啟動"
            : $"{_aiStatus.Message} ({string.Join("+", _aiStatus.Models)})";
        menu.Items.Add(new MenuItem { Header = headerInfo, IsEnabled = false });
        if (_aiStatus?.VramMb is int vram)
            menu.Items.Add(new MenuItem { Header = $"顯存佔用：{vram} MB · 庫：{_aiStatus.IndexDir}", IsEnabled = false });
        menu.Items.Add(new Separator());

        var miUpdate = new MenuItem
        {
            Header = Lang.T(_aiStatus is { State: "no_index" } ? "建立 AI 索引" : "增量更新 AI 索引…"),
            IsEnabled = !_aiIndexSyncing && CanUpdateAiIndex(_aiStatus)
        };
        miUpdate.Click += async (_, _) => await TriggerAiIncrementalUpdateAsync();
        menu.Items.Add(miUpdate);

        bool canSyncIndex = !_aiIndexSyncing && _aiClient.HasEngine && _aiStatus is not { State: "updating" };
        var miPushIndex = new MenuItem
        {
            Header = Lang.T("推送 AI 索引到同步資料夾…"),
            IsEnabled = canSyncIndex
        };
        miPushIndex.Click += async (_, _) => await SyncAiIndexAsync(push: true);
        menu.Items.Add(miPushIndex);

        var miPullIndex = new MenuItem
        {
            Header = Lang.T("從同步資料夾拉取 AI 索引…"),
            IsEnabled = canSyncIndex
        };
        miPullIndex.Click += async (_, _) => await SyncAiIndexAsync(push: false);
        menu.Items.Add(miPullIndex);

        var miRestart = new MenuItem
        {
            Header = Lang.T(_aiStatus is null ? "啟動 AI 引擎" : "重新載入 AI 引擎"),
            IsEnabled = !_aiIndexSyncing
        };
        miRestart.Click += async (_, _) =>
        {
            ShowToast("正在重新載入 AI 引擎…");
            await _aiClient.StopAsync();
            _aiStatus = null;
            RefreshSemanticPill();
            await StartAiEngineAsync(silent: false);
        };
        menu.Items.Add(miRestart);

        var miStop = new MenuItem
        {
            Header = Lang.T("釋放顯存（停止 AI 引擎）"),
            IsEnabled = !_aiIndexSyncing && (_aiStatus is not null || _aiClient.IsProcessAlive)
        };
        miStop.Click += async (_, _) =>
        {
            StopAiPolling();
            await _aiClient.StopAsync();
            _aiStatus = null;
            RefreshSemanticPill();
            ShowToast("已停止 AI 引擎並釋放顯存");
        };
        menu.Items.Add(miStop);

        menu.Items.Add(new Separator());
        var miSettings = new MenuItem { Header = "AI 與檢索設定…" };
        miSettings.Click += (_, _) => SettingsBtn_Click(SemanticPill, new RoutedEventArgs(), page: 6);
        menu.Items.Add(miSettings);

        menu.IsOpen = true;
    }

    private async Task SyncAiIndexAsync(bool push)
    {
        if (_aiIndexSyncing) return;
        if (_aiClient is null || !_aiClient.HasEngine || string.IsNullOrEmpty(_aiClient.EngineDir))
        {
            ShowToast(Lang.T("未找到 ai-engine 目錄或 Python 虛擬環境"));
            return;
        }

        if (string.IsNullOrWhiteSpace(_store.SyncDir) || !Directory.Exists(_store.SyncDir))
        {
            bool go = MessageDialog.Confirm(
                this,
                Lang.T("AI 索引同步"),
                Lang.T("尚未設定同步資料夾，是否前往「設定 → 數據與日誌」指定同步資料夾？"),
                Lang.T("前往設定"),
                Lang.T("取消"));
            if (go) SettingsBtn_Click(SemanticPill, new RoutedEventArgs(), page: 3);
            return;
        }

        if (_aiStatus is { State: "updating" })
        {
            ShowToast(Lang.T("AI 索引正在增量更新中，請完成後再同步"));
            return;
        }

        string localDir = _aiClient.IsManaged
            ? AiEngineConfig.IndexDirIn(AppPaths.DataDir)
            : AiIndexSyncService.ResolveLocalIndexDir(_aiClient.EngineDir);
        string remoteDir = AiIndexSyncService.ResolveSyncIndexDir(_store.SyncDir);
        string src = push ? localDir : remoteDir;
        string dst = push ? remoteDir : localDir;

        var (valid, validErr) = AiIndexSyncService.ValidateSourceDir(src);
        if (!valid)
        {
            MessageDialog.Show(this, Lang.T("AI 索引同步"), validErr);
            return;
        }

        if (!AiIndexSyncService.IsSameLayout(src, dst))
        {
            MessageDialog.Show(this, Lang.T("AI 索引同步"),
                Lang.T("两边的 AI 索引格式不同（单一音效库与多音效库），不能互相覆盖。"));
            return;
        }

        if (AiIndexSyncService.IsTargetNewer(src, dst, out var srcUtc, out var dstUtc))
        {
            string srcStr = srcUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—";
            string dstStr = dstUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—";
            string msg = Lang.T("目標端的 AI 索引比來源端更新！")
                + $"\n\n{Lang.T("來源最新時間")}：{srcStr}\n{Lang.T("目標最新時間")}：{dstStr}\n\n"
                + Lang.T("確定仍要以較舊的來源覆蓋目標嗎？");
            bool overwrite = MessageDialog.Confirm(this, Lang.T("AI 索引同步"), msg, Lang.T("仍要覆蓋"), Lang.T("取消"));
            if (!overwrite) return;
        }

        _aiIndexSyncing = true;
        _aiIndexSyncLabel = push ? "AI 索引推送中…" : "AI 索引拉取中…";
        var cts = new CancellationTokenSource();
        _aiIndexSyncCts = cts;
        RefreshSemanticPill();

        bool wasRunning = false;
        AiIndexSyncResult res;
        try
        {
            if (!push)
            {
                wasRunning = _aiStatus is not null || _aiClient.IsProcessAlive;
                if (wasRunning)
                {
                    StopAiPolling();
                    await _aiClient.StopAsync();
                    _aiStatus = null;
                    RefreshSemanticPill();
                    await Task.Delay(300, cts.Token);
                }
            }

            ShowToast(Lang.T(push ? "正在背景推送 AI 索引到同步資料夾…" : "正在背景從同步資料夾拉取 AI 索引…"));
            res = await AiIndexSyncService.MirrorAsync(src, dst, cts.Token);
        }
        catch (OperationCanceledException)
        {
            res = new AiIndexSyncResult(false, false, -2, 0, Lang.T("同步已取消。"));
        }
        finally
        {
            if (ReferenceEquals(_aiIndexSyncCts, cts)) _aiIndexSyncCts = null;
            cts.Dispose();
            _aiIndexSyncing = false;
            _aiIndexSyncLabel = "";
            RefreshSemanticPill();
        }

        if (!res.Ok)
        {
            MessageDialog.Show(this, Lang.T("AI 索引同步"), res.Error);
        }
        else if (push)
        {
            ShowToast(res.NoChanges
                ? Lang.T("AI 索引已是最新，無需推送")
                : Lang.T($"AI 索引推送完成（{res.ElapsedSeconds:0.0} 秒），請等 Dropbox 同步完成"));
        }
        else
        {
            ShowToast(res.NoChanges
                ? Lang.T("本機 AI 索引已是最新，無需拉取")
                : Lang.T($"AI 索引拉取完成（{res.ElapsedSeconds:0.0} 秒）"));
        }

        if (!push && wasRunning && _aiClient is not null)
            await StartAiEngineAsync(silent: true);
    }

    internal static bool CanUpdateAiIndex(AiStatus? st) =>
        st is { State: "ready" or "no_index" } or { Managed: true, State: "error" };

    /// <summary>更新結束的那一刻檢查是否失敗，或需要使用者同意才能繼續。</summary>
    private void NoticeAiUpdateFinished(AiStatus st)
    {
        // 更新後引擎會先重新載入，等它閒下來再處理，否則使用者同意後送出的更新會被拒絕
        bool finished = _aiWasUpdating && st.State is not ("updating" or "loading");
        _aiWasUpdating = st.State == "updating" || (_aiWasUpdating && !finished);
        if (!finished || !st.Managed || st.UpdateStatus is not { } up) return;

        if (up.Confirm == "removed")
        {
            // 對話框不能擋住輪詢本身
            Dispatcher.BeginInvoke(async () =>
            {
                bool go = MessageDialog.Confirm(this, Lang.T("更新 AI 索引"),
                    Lang.T($"有 {up.Total:N0} 个已建立索引的音档不见了。\n如果只是硬盘没接好，请选「保留索引」。"),
                    Lang.T("移除它们的索引"), Lang.T("保留索引"));
                if (go) await StartAiUpdateAsync(force: true, purgeRemoved: false);
            });
        }
        else if (up.State == "error")
        {
            ShowToast(Lang.T("AI 索引更新失败：") + up.Error);
        }
    }

    internal async Task TriggerAiIncrementalUpdateAsync()
    {
        if (_aiClient is null || _aiIndexSyncing) return;
        if (!_aiClient.IsManaged)
        {
            if (await EnsureAiReadyAsync()) await StartAiUpdateAsync(force: false, purgeRemoved: false);
            return;
        }

        SaveAiEngineConfig();
        var st = await _aiClient.GetStatusAsync();
        if (!CanUpdateAiIndex(st))
        {
            if (st is not null) ShowToast(st.Message);
            return;
        }

        if (st!.State == "no_index" && !st.HasGpu && !MessageDialog.Confirm(this, Lang.T("建立 AI 索引"),
                Lang.T("没有侦测到可用的 NVIDIA 显卡，只能用处理器计算，音档多的时候会非常慢。\n可以随时停止，下次从中断处继续。"),
                Lang.T("开始建立"), Lang.T("取消")))
            return;

        bool purge = st.RemovedLibraries.Count > 0 && MessageDialog.Confirm(this, Lang.T("更新 AI 索引"),
            Lang.T("这些音效库已经从声渊移除，要一并清除它们的 AI 索引吗？\n清除后若再加回来，需要重新计算。")
                + "\n\n" + string.Join("\n", st.RemovedLibraries),
            Lang.T("清除索引"), Lang.T("保留索引"));
        await StartAiUpdateAsync(force: false, purge);
    }

    internal async Task StopAiUpdateAsync()
    {
        if (_aiClient is null) return;
        try { await _aiClient.StopUpdateAsync(); }
        catch (Exception ex) { Log.Warn("AI引擎", "停止更新索引失敗", ex); }
        await PollAiStatusAsync();
    }

    private async Task StartAiUpdateAsync(bool force, bool purgeRemoved)
    {
        if (_aiClient is null) return;
        StartAiPolling(2);
        var (started, msg) = await _aiClient.StartUpdateAsync(force, purgeRemoved);
        if (started) _aiWasUpdating = true;
        ShowToast(string.IsNullOrWhiteSpace(msg) ? (started ? "已開始增量更新" : "無法啟動更新") : msg);
        await PollAiStatusAsync();
    }

    private void ShutdownSemantic()
    {
        StopAiPolling();
        _aiTimer = null;
        _aiInstaller?.Cancel();
        try { _aiIndexSyncCts?.Cancel(); _aiIndexSyncCts?.Dispose(); } catch { }
        _aiIndexSyncCts = null;
        try { _aiQueryCts?.Cancel(); _aiQueryCts?.Dispose(); } catch { }
        _aiQueryCts = null;
        try { _aiClient?.Dispose(); } catch { }
        _aiClient = null;
    }
}
