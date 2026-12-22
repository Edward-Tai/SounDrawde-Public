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
        if (AiEngineStatusText is null) return;

        var ownerClient = (Owner as MainWindow)?.AiClient;
        var client = ownerClient ?? new AiSidecarClient(_store.AiPort, _store.AiEngineDir);
        try
        {
            if (!client.HasEngine)
            {
                AiEngineStatusText.Text = Lang.T("未侦测到 ai-engine 目录，请确认 Python 环境与索引路径。");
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

            string models = st.Models.Count > 0 ? string.Join(" + ", st.Models) : "无";
            string vram = st.VramMb.HasValue ? $" · VRAM {st.VramMb} MB" : "";
            AiEngineStatusText.Text = $"{st.Message} · {models}{vram}\n索引：{st.IndexDir}";
            AiUpdateIndexBtn.IsEnabled = st.State == "ready";
        }
        finally
        {
            if (ownerClient is null) client.DisposeClientOnly();
        }
    }

    private async void AiUpdateIndex_Click(object sender, RoutedEventArgs e)
    {
        if (Owner is not MainWindow mw) return;
        AiUpdateIndexBtn.IsEnabled = false;
        AiEngineStatusText.Text = Lang.T("正在触发增量更新，请稍候…");
        try
        {
            await mw.TriggerAiIncrementalUpdateAsync();
            await System.Threading.Tasks.Task.Delay(600);
            await RefreshAiEngineStateAsync();
        }
        catch (Exception ex)
        {
            AiEngineStatusText.Text = Lang.T("增量更新失败：") + ex.Message;
        }
        finally
        {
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
