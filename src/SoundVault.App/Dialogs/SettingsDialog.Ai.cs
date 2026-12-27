using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using SoundVault.App.Services;

namespace SoundVault.App.Dialogs;

/// <summary>
/// 設定第 6 頁「AI 與語意」：
///   · 內建 AI 引擎（CLAP2-Large + GLAP + Dasheng）設定與一鍵增量更新
///   · 翻譯引擎（LLM）設定
/// </summary>
public partial class SettingsDialog
{
    private bool _aiPageInit;
    private System.Windows.Threading.DispatcherTimer? _aiStateTimer;
    private bool _aiStateRefreshing;
    private bool _aiUpdating;

    private void LoadAiPage()
    {
        try
        {
            AiAutoStartBox.IsChecked = _store.AiAutoStart;
            AiExcludeVoBox.IsChecked = _store.AiExcludeVo;

            foreach (ComboBoxItem it in AiSimModeBox.Items)
                if ((it.Tag as string) == _store.AiSimilarMode) AiSimModeBox.SelectedItem = it;
            if (AiSimModeBox.SelectedItem is null) AiSimModeBox.SelectedIndex = 0;

            if (!_aiPageInit)
            {
                AiAutoStartBox.Checked += (_, _) => _store.AiAutoStart = true;
                AiAutoStartBox.Unchecked += (_, _) => _store.AiAutoStart = false;
                AiExcludeVoBox.Checked += (_, _) => _store.AiExcludeVo = true;
                AiExcludeVoBox.Unchecked += (_, _) => _store.AiExcludeVo = false;
                AiSimModeBox.SelectionChanged += (_, _) =>
                {
                    if (AiSimModeBox.SelectedItem is ComboBoxItem it && it.Tag is string m)
                        _store.AiSimilarMode = m;
                };

                LlmProviderBox.ItemsSource = LlmCatalog.Providers;
                var current = LlmCatalog.Find(_store.LlmProviderId);
                LlmProviderBox.SelectedItem = current;
                RefreshLlmModels(current.ExampleModels.ToList(), _store.LlmModel);
                LlmKeyBox.Password = _store.LlmApiKey;

                // 建立索引要跑很久，停在這一頁時持續更新進度
                _aiStateTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                _aiStateTimer.Tick += async (_, _) => { if (PageAi.IsVisible) await RefreshAiEngineStateAsync(); };
                _aiStateTimer.Start();
                Closed += (_, _) => _aiStateTimer.Stop();

                _aiPageInit = true;
            }

            _ = RefreshAiEngineStateAsync();
            RefreshLlmState();
        }
        catch (Exception ex)
        {
            Log.Warn("设置", "AI 页初始化失败", ex);
        }
    }

    private async System.Threading.Tasks.Task RefreshAiEngineStateAsync()
    {
        if (AiEngineStatusText is null || _aiStateRefreshing) return;
        _aiStateRefreshing = true;

        var ownerClient = (Owner as MainWindow)?.AiClient;
        var client = ownerClient ?? new AiSidecarClient(_store.AiPort, _store.AiEngineDir, AiEngineConfig.ConfigPathIn(AppPaths.DataDir));
        try
        {
            _aiUpdating = false;
            AiUpdateProgress.Visibility = Visibility.Collapsed;
            AiUpdateIndexBtn.Content = Lang.T("立即增量更新索引");
            if (ShowAiInstallState()) return;
            if (!client.HasEngine)
            {
                AiEngineStatusText.Text = Lang.T("这台电脑尚未安装 AI，仍可使用一般关键字搜索。");
                AiUpdateIndexBtn.IsEnabled = false;
                return;
            }

            var st = await client.GetStatusAsync();
            if (st is null)
            {
                AiEngineStatusText.Text = Lang.T("AI 引擎尚未启动（或已手动释放显存）。引擎目录：") + client.EngineDir;
                AiUpdateIndexBtn.IsEnabled = false;
                return;
            }

            if (st.State == "updating")
            {
                _aiUpdating = true;
                var up = st.UpdateStatus;
                AiEngineStatusText.Text = string.IsNullOrWhiteSpace(up?.Message) ? st.Message : up.Message;
                AiUpdateProgress.Visibility = Visibility.Visible;
                AiUpdateProgress.IsIndeterminate = up is not { State: "running", Total: > 0 };
                AiUpdateProgress.Maximum = Math.Max(1, up?.Total ?? 1);
                AiUpdateProgress.Value = up?.Done ?? 0;
                AiUpdateIndexBtn.Content = Lang.T("停止");
                AiUpdateIndexBtn.IsEnabled = true;
                return;
            }

            if (st.Managed && st.State != "ready")
            {
                string text = st.Message;
                if (st.State == "no_index")
                {
                    text = Lang.T(st.Resumable
                        ? "AI 索引还没建立完成，可以从上次停下的地方继续。"
                        : "尚未建立 AI 索引。会分析声渊里的所有音效库，可以随时停止、下次继续。");
                    AiUpdateIndexBtn.Content = Lang.T(st.Resumable ? "继续建立索引" : "建立 AI 索引");
                }
                AiEngineStatusText.Text = text + OfflineNote(st) + InstallNote();
                AiUpdateIndexBtn.IsEnabled = MainWindow.CanUpdateAiIndex(st);
                return;
            }

            string models = st.Models.Count > 0 ? string.Join(" + ", st.Models) : Lang.T("无");
            string vram = st.VramMb.HasValue ? $" · VRAM {st.VramMb} MB" : "";
            AiEngineStatusText.Text = $"{Lang.T(st.Message)} · {models}{vram}\n{Lang.T("索引：")}{st.IndexDir}{OfflineNote(st)}";
            AiUpdateIndexBtn.IsEnabled = st.State == "ready";
        }
        finally
        {
            _aiStateRefreshing = false;
            if (ownerClient is null) client.DisposeClientOnly();
        }
    }

    /// <summary>AI 還沒裝好（或正在安裝）時顯示安裝狀態；已裝好回傳 false，照常顯示引擎狀態。</summary>
    private bool ShowAiInstallState()
    {
        if (Owner is not MainWindow { AiNeedsInstall: true, AiInstaller: { } installer }) return false;

        AiUpdateIndexBtn.IsEnabled = true;
        if (installer.IsRunning)
        {
            AiEngineStatusText.Text = Lang.T(_aiInstallStopping ? "正在停止…" : installer.Message);
            AiUpdateProgress.Visibility = Visibility.Visible;
            AiUpdateProgress.IsIndeterminate = installer.Progress is null;
            AiUpdateProgress.Maximum = 1;
            AiUpdateProgress.Value = installer.Progress ?? 0;
            AiUpdateIndexBtn.Content = Lang.T("停止");
            AiUpdateIndexBtn.IsEnabled = !_aiInstallStopping;
            return true;
        }

        _aiInstallStopping = false;
        AiUpdateIndexBtn.Content = Lang.T(installer.Resumable ? "继续安装 AI" : "下载安装 AI");
        AiEngineStatusText.Text = installer.Error.Length > 0
            ? Lang.T("AI 安装失败：") + installer.Error
            : Lang.T(installer.Resumable
                ? "AI 还没安装完成，可以从上次停下的地方继续。"
                : "这台电脑尚未安装 AI，仍可使用一般关键字搜索。");
        return true;
    }

    private bool _aiInstallStopping;

    private string InstallNote() =>
        Owner is MainWindow { AiInstaller.Note: { Length: > 0 } note } ? "\n" + Lang.T(note) : "";

    private static string OfflineNote(AiStatus st) => (st.OfflineLibraries.Count == 0 ? "" :
            "\n" + Lang.T("音效库未连接（保留原索引）：") + string.Join("、", st.OfflineLibraries))
        + (st.UpdateStatus is { State: "error", Error.Length: > 0 } up && st.Managed ? "\n" + Lang.T("AI 索引更新失败：") + up.Error : "");

    private async void AiUpdateIndex_Click(object sender, RoutedEventArgs e)
    {
        if (Owner is not MainWindow mw) return;
        if (mw.AiNeedsInstall)
        {
            if (mw.AiInstaller is { IsRunning: true } running)
            {
                _aiInstallStopping = true;
                running.Cancel();
            }
            else
                _ = mw.ConfirmAndInstallAiAsync(this);
            await RefreshAiEngineStateAsync();
            return;
        }
        AiUpdateIndexBtn.IsEnabled = false;
        AiEngineStatusText.Text = Lang.T(_aiUpdating ? "正在停止…" : "正在触发增量更新，请稍候…");
        try
        {
            if (_aiUpdating) await mw.StopAiUpdateAsync();
            else await mw.TriggerAiIncrementalUpdateAsync();
            await System.Threading.Tasks.Task.Delay(600);
            await RefreshAiEngineStateAsync();
        }
        catch (Exception ex)
        {
            AiEngineStatusText.Text = Lang.T("增量更新失败：") + ex.Message;
            AiUpdateIndexBtn.IsEnabled = true;
        }
    }

    // ── LLM ──────────────────────────────────────────────

    private void LlmProvider_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_aiPageInit) return;
        if (LlmProviderBox.SelectedItem is not LlmProviderInfo p) return;

        _store.LlmProviderId = p.Id;
        _store.LlmModel = "";
        _store.LlmBaseUrl = "";

        RefreshLlmModels(p.ExampleModels.ToList(), null);
        RefreshLlmState();
    }

    private void RefreshLlmModels(IReadOnlyList<string> models, string? select)
    {
        LlmModelBox.ItemsSource = models;
        var pick = !string.IsNullOrWhiteSpace(select) ? select : models.FirstOrDefault();
        if (pick is not null) LlmModelBox.Text = pick;
    }

    private void RefreshLlmState()
    {
        if (LlmStateText is null) return;

        var p = LlmCatalog.Find(_store.LlmProviderId);
        bool ready = !string.IsNullOrWhiteSpace(LlmModelBox.Text) && (!p.NeedsKey || LlmKeyBox.Password.Length > 0);
        LlmStateText.Text = ready ? $"{Lang.T("已配置：")}{p.Name} · {LlmModelBox.Text}" : $"{p.Name}{Lang.T("：还没配好（不配也可以，翻译会用离线词表）")}";
    }

    private async void LlmFetch_Click(object sender, RoutedEventArgs e)
    {
        var p = LlmProviderBox.SelectedItem as LlmProviderInfo ?? LlmCatalog.Find(_store.LlmProviderId);
        var settings = new LlmSettings
        {
            ProviderId = p.Id,
            ApiKey = LlmKeyBox.Password,
            Model = LlmModelBox.Text?.Trim() ?? ""
        };

        LlmFetchBtn.IsEnabled = false;
        LlmStateText.Text = Lang.T("正在拉取…");

        try
        {
            var models = await LlmClientFactory.Create(settings).ListModelsAsync(settings, System.Threading.CancellationToken.None);
            RefreshLlmModels(models, settings.Model);
            LlmStateText.Text = models.Count == 0 ? Lang.T("这家没返回列表（可手动填模型名）") : Lang.T($"拉到 {models.Count} 个模型");
            _store.LlmApiKey = settings.ApiKey;
            _store.LlmModel = LlmModelBox.Text ?? "";
        }
        catch (Exception ex)
        {
            LlmStateText.Text = Lang.T("拉取失败：") + ex.Message;
        }
        finally
        {
            LlmFetchBtn.IsEnabled = true;
        }
    }
}
