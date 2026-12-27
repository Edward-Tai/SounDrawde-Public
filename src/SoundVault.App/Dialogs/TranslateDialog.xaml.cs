using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App.Dialogs;

/// <summary>需求 4.10 第一层：规则词表翻译（预览 → 写描述 / 改文件名）。</summary>
public partial class TranslateDialog : Window
{
    public sealed class Row : System.ComponentModel.INotifyPropertyChanged
    {
        public string Source { get; init; } = "";
        public AssetItem Item { get; init; } = null!;

        private string _result = "";
        private bool _ok;

        public string Result
        {
            get => _result;
            set { _result = value; Raise(nameof(Result)); }
        }

        public bool Ok
        {
            get => _ok;
            set { _ok = value; Raise(nameof(Ok)); }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        private void Raise(string n) =>
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(n));
    }

    private readonly List<Row> _rows = new();

    public bool Applied { get; private set; }
    public bool WriteDescription { get; private set; }
    public bool RenameFiles { get; private set; }
    public List<Row> Rows => _rows;

    private readonly Store? _store;
    private LlmSettings _llm;

    public TranslateDialog(IEnumerable<AssetItem> items, Store? store = null)
    {
        InitializeComponent();

        _store = store;
        _llm = store?.ToLlmSettings() ?? new LlmSettings();

        BuildEngineBoxes();

        foreach (var it in items)
        {
            var t = MetaTranslate.Translate(it.DisplayName);

            _rows.Add(new Row
            {
                Source = it.DisplayName,
                Result = t.Result.Length == 0 ? Lang.T("（一个词都没认出）") : t.Result,
                Ok = t.Matched > 0,
                Item = it
            });
        }

        Preview.ItemsSource = _rows;

        int ok = _rows.Count(r => r.Ok);
        SummaryText.Text = Lang.T($"共 {_rows.Count} 条：{ok} 条能翻，{_rows.Count - ok} 条词表里没有可对的词（会保持原样）");
        HintText.Text = Lang.T($"默认用离线词表（{MetaTranslate.DictSize} 条常见音效词，不上传任何内容）；配好上面的引擎后可改用模型翻译——那时只发送名称/描述文本。");

        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    public static TranslateDialog? Ask(Window? owner, IEnumerable<AssetItem> items, Store? store = null)
    {
        var list = items.ToList();
        if (list.Count == 0) return null;

        var dlg = new TranslateDialog(list, store) { Owner = owner };
        if (owner is null || !owner.IsLoaded) dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dlg.ShowDialog() == true ? dlg : null;
    }


    // ── 引擎（v1.0.4.5）：供应商 / 模型 / Key ─────────────────

    private bool _engineInit;

    private void BuildEngineBoxes()
    {
        // 显示名交给 XAML 里的 ItemTemplate；这里再设 DisplayMemberPath 会撞车
        // （WPF 明确禁止同时设 DisplayMemberPath 和 ItemTemplate）
        ProviderBox.ItemsSource = LlmCatalog.Providers;

        var current = LlmCatalog.Find(_llm.ProviderId);
        ProviderBox.SelectedItem = current;

        _engineInit = true;
        RefreshModels(current.ExampleModels.ToList(), _llm.Model);
        KeyBox.Password = _llm.ApiKey;
        _engineInit = false;

        UpdateEngineText();
    }

    private void RefreshModels(IReadOnlyList<string> models, string? select)
    {
        ModelBox.ItemsSource = models;

        var pick = !string.IsNullOrWhiteSpace(select) ? select
                 : models.FirstOrDefault();

        if (pick is not null) ModelBox.Text = pick;
    }

    private void Provider_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_engineInit) return;
        if (ProviderBox.SelectedItem is not LlmProviderInfo p) return;

        _llm.ProviderId = p.Id;
        _llm.BaseUrl = "";
        _llm.Model = "";
        RefreshModels(p.ExampleModels.ToList(), null);
        KeyBox.Password = "";
        UpdateEngineText();
    }

    private void UpdateEngineText()
    {
        if (EngineText is null) return;

        var p = LlmCatalog.Find(_llm.ProviderId);
        EngineText.Text = p.NeedsKey && string.IsNullOrWhiteSpace(KeyBox.Password)
            ? "还没填 Key —— 会先用离线词表"
            : "引擎：" + p.Name + (string.IsNullOrWhiteSpace(ModelBox.Text) ? "" : " · " + ModelBox.Text);
    }

    private void CollectEngine()
    {
        _llm.ProviderId = (ProviderBox.SelectedItem as LlmProviderInfo)?.Id ?? _llm.ProviderId;
        _llm.Model = ModelBox.Text?.Trim() ?? "";
        _llm.ApiKey = KeyBox.Password;

        if (_store is not null)
        {
            _store.LlmProviderId = _llm.ProviderId;
            _store.LlmModel = _llm.Model;
            _store.LlmApiKey = _llm.ApiKey;
        }
    }

    private async void Fetch_Click(object sender, RoutedEventArgs e)
    {
        CollectEngine();

        var client = LlmClientFactory.Create(_llm);
        FetchBtn.IsEnabled = false;
        EngineText.Text = Lang.T("正在拉取模型列表…");

        try
        {
            var models = await client.ListModelsAsync(_llm, CancellationToken.None);
            RefreshModels(models, _llm.Model);
            EngineText.Text = models.Count == 0 ? Lang.T("这家没返回模型列表（可手动填模型名）") : Lang.T($"拉到 {models.Count} 个模型");
        }
        catch (Exception ex)
        {
            EngineText.Text = Lang.T("拉取失败：") + ex.Message;
            Services.Log.Warn("翻译", "拉取模型失败", ex);
        }
        finally
        {
            FetchBtn.IsEnabled = true;
        }
    }

    private async void TranslateLlm_Click(object sender, RoutedEventArgs e)
    {
        CollectEngine();

        if (string.IsNullOrWhiteSpace(_llm.Model))
        {
            EngineText.Text = Lang.T("先选一个模型（或点「拉取模型」）");
            return;
        }

        _llm.Ready.ToString();   // 保持属性被引用（Ready 用于下面的分支判断）
        LlmBtn.IsEnabled = false;
        EngineText.Text = Lang.T("正在翻译…");

        try
        {
            var terms = _rows.Select(r => r.Source).ToList();
            var settings = _llm.Ready ? _llm : null;      // Key 没填就走词表
            var results = await MetadataTranslator.TranslateWithFallbackAsync(settings, terms);

            for (int i = 0; i < _rows.Count && i < results.Length; i++)
            {
                _rows[i].Result = string.IsNullOrWhiteSpace(results[i]) ? Lang.T("（没翻出来）") : results[i];
                _rows[i].Ok = !string.IsNullOrWhiteSpace(results[i]);
            }

            RefreshSummary(settings is not null ? Lang.T("（模型）") : Lang.T("（词表）"));
        }
        catch (Exception ex)
        {
            EngineText.Text = Lang.T("翻译失败：") + ex.Message;
            Services.Log.Warn("翻译", "LLM 翻译失败", ex);
        }
        finally
        {
            LlmBtn.IsEnabled = true;
            UpdateEngineText();
        }
    }

    private void RefreshSummary(string via)
    {
        int ok = _rows.Count(r => r.Ok);
        SummaryText.Text = Lang.T($"共 {_rows.Count} 条：{ok} 条有译文，{_rows.Count - ok} 条留空 ") + via;
    }

    private void Root_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        CollectEngine();          // 用户可能只改了引擎设置就直接应用，这里补存一次
        WriteDescription = WriteDescBox.IsChecked == true;
        RenameFiles = RenameBox.IsChecked == true;

        if (!WriteDescription && !RenameFiles)
        {
            MessageBox.Show(this, "两个都没勾，那不用应用了。", Lang.T("声渊"));
            return;
        }

        if (RenameFiles)
        {
            var answer = MessageBox.Show(this,
                "改文件名会真的动磁盘上的文件（同名会自动加序号）。\n\n" +
                "会写一份日志到 data/translate-log.csv，需要时可以照着改回去。\n\n继续吗？",
                "改文件名", MessageBoxButton.YesNo, MessageBoxImage.Warning);

            if (answer != MessageBoxResult.Yes) return;
        }

        Applied = true;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
