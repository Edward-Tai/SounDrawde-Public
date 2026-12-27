using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media;
using SoundVault.App.Services;

namespace SoundVault.App.Dialogs;

/// <summary>设置面板：外观、窗口置顶、导出模板、数据目录、重建索引。</summary>
public partial class SettingsDialog : Window
{
    public bool Topmost2 => TopmostBox.IsChecked == true;
    public new string Template => string.IsNullOrWhiteSpace(TemplateBox.Text) ? ExportNames.DefaultTemplate : TemplateBox.Text.Trim();

    /// <summary>清洗规则（去掉空行）。</summary>
    public List<string> CleanupRules => RulesBox.Text
        .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
        .Select(s => s.Trim())
        .Where(s => s.Length > 0)
        .ToList();

    /// <summary>用户点了「重建索引」。</summary>
    public bool RebuildRequested { get; private set; }

    /// <summary>用户点了「排查重复音档…」。</summary>
    public bool DuplicateCheckRequested { get; private set; }

    /// <summary>外观：主色（HEX）、面板强度、圆角、云母。取消时保持原值。</summary>
    public string AccentHex => _accentHex;
    private string _accentHex = "";

    public bool HoverPreviewEnabled => HoverPreviewBox.IsChecked == true;
    public bool UcsBadgeEnabled => UcsBadgeBox.IsChecked == true;
    public bool TrayEnabled2 => TrayBox.IsChecked == true;
    public bool CheckUpdateOnStart2 => UpdateOnStartBox.IsChecked == true;
    public bool AutostartEnabled2 => AutostartBox.IsChecked == true;

    public bool SmoothScrollEnabled => ScrollAnimBox.IsChecked == true;
    public int SmoothScrollMs => _animMs;
    private int _animMs = 140;

    public bool AutoTrimSilenceEnabled => AutoTrimSilenceBox.IsChecked == true;
    public double AutoTrimThresholdDb2 => _autoTrimDb;
    private double _autoTrimDb = Audio.SilenceTrimmer.DefaultThresholdDb;

    public string SpotTarget2 => _spotTarget;
    public int ReaperSpotMode2 => _reaperSpotMode;
    public bool SpotBringReaperToFront2 => SpotBringReaperFrontBox.IsChecked == true;
    public string CubaseImportHotkey2 => CubaseHotkeyBox.Text.Trim();
    public bool CubaseAutoConfirmImportDialog2 => CubaseAutoConfirmBox.IsChecked == true;
    public int CubaseSpotMode2 => _cubaseSpotMode;
    public string CubaseAddTrackHotkey2 => CubaseAddTrackHotkeyBox.Text.Trim();
    private string _spotTarget = "auto";
    private int _reaperSpotMode = 0;
    private int _cubaseSpotMode = 0;

    public double GlassValue => GlassSlider.Value;
    public double RadiusValue => RadiusSlider.Value;
    public string PillStyleValue => _pillStyle;
    public bool MicaEnabled => MicaBox.IsChecked == true;

    private Color _startAccent;
    private double _startGlass;
    private double _startRadius;
    private string _startPillStyle = SurfaceTheme.DefaultPillStyle;
    private string _pillStyle = SurfaceTheme.DefaultPillStyle;
    private bool _suppressAccentSync;

    private readonly List<string> _recent = new();
    private readonly List<string> _favorites = new();
    public IReadOnlyList<string> RecentAccents => _recent;
    public IReadOnlyList<string> FavoriteAccents => _favorites;

    private readonly Store _store;
    private readonly Action? _onUiChanged;
    private readonly Action<bool>? _onThemeChanged;
    private readonly bool _startDark;
    private bool _isDark;

    /// <summary>最终选择的深浅色。</summary>
    public bool UseDark => _isDark;

    /// <summary>最終選擇的介面語言。</summary>
    public string LangCode2 => _langCode;
    private string _startLang = Lang.Hant;
    private string _langCode = Lang.Hant;
    private bool _fillingLang;

    public SettingsDialog(Store store, bool isDark, Action<bool>? onThemeChanged, Action? onUiChanged = null, IndexDb? db = null)
    {
        InitializeComponent();

        _store = store;
        _onUiChanged = onUiChanged;
        _onThemeChanged = onThemeChanged;
        _startDark = isDark;
        SetDark(isDark, apply: false);

        TopmostBox.IsChecked = store.Topmost;
        TemplateBox.Text = string.IsNullOrWhiteSpace(store.ExportTemplate) ? ExportNames.DefaultTemplate : store.ExportTemplate;
        RulesBox.Text = string.Join(Environment.NewLine, NameCleaner.Normalize(store.CleanupRules));

        // 外观：预设色块 + 当前值
        _startAccent = AccentTheme.Parse(store.Accent) ?? AccentTheme.Base;
        _startGlass = store.Glass > 0 ? store.Glass : SurfaceTheme.Default;
        _startRadius = store.Radius > 0 ? store.Radius : SurfaceTheme.DefaultRadius;
        _startPillStyle = SurfaceTheme.NormalizePillStyle(store.PillStyle);
        _pillStyle = _startPillStyle;

        BuildPresets();
        _recent.AddRange(store.AccentHistory ?? new List<string>());
        _favorites.AddRange(store.AccentFavorites ?? new List<string>());
        BuildRecent();
        BuildFavorites();
        _suppressAccentSync = true;
        _accentHex = AccentTheme.ToHex(_startAccent);
        HexBox.Text = _accentHex;
        FillRgbBoxes(_startAccent);
        AccentPicker.SetColor(_startAccent);
        _suppressAccentSync = false;
        var startFill = new SolidColorBrush(_startAccent);
        startFill.Freeze();
        Swatch.Background = startFill;
        AccentPicker.ColorChanged += OnPickerColorChanged;
        AccentPicker.ColorCommitted += OnPickerColorCommitted;

        GlassSlider.Value = _startGlass;
        RadiusSlider.Value = _startRadius;
        GlassText.Text = ((int)Math.Round(_startGlass * 100)) + "%";
        RadiusText.Text = _startRadius.ToString("0.00") + "×";
        UpdatePillStyleButtons();
        MicaBox.IsChecked = store.Mica;
        ScrollAnimBox.IsChecked = store.ScrollAnim;
        HoverPreviewBox.IsChecked = store.HoverPreview;
        UcsBadgeBox.IsChecked = store.ShowUcsBadge;
        if (BoldFileNameBox is not null) BoldFileNameBox.IsChecked = store.BoldFileName;
        if (UpdateFeedBox is not null) UpdateFeedBox.Text = store.UpdateFeedUrl;
        UpdateUiPills();          // 界面尺寸那三组药丸的选中态
        InitFontCombo();          // 界面字体下拉
        InitKnobSens();           // 旋钮灵敏度

        TrayBox.IsChecked = store.TrayEnabled;
        UpdateOnStartBox.IsChecked = store.CheckUpdateOnStart;
        AutostartBox.IsChecked = store.AutostartEnabled;
        InitLangCombo(store.LangCode);
        _animMs = store.ScrollAnimMs > 0 ? store.ScrollAnimMs : 140;
        UpdateSpeedPills();
        AutoTrimSilenceBox.IsChecked = store.AutoTrimSilence;
        _autoTrimDb = Audio.SilenceTrimmer.NormalizeThresholdDb(store.AutoTrimThresholdDb);
        UpdateTrimThreshPills();
        _spotTarget = string.IsNullOrWhiteSpace(store.SpotTarget) ? "auto" : store.SpotTarget.Trim().ToLowerInvariant();
        _reaperSpotMode = store.ReaperSpotMode == 1 ? 1 : 0;
        _cubaseSpotMode = store.CubaseSpotMode == 1 ? 1 : 0;
        SpotBringReaperFrontBox.IsChecked = store.SpotBringReaperToFront;
        CubaseHotkeyBox.Text = store.CubaseImportHotkey ?? "";
        CubaseAddTrackHotkeyBox.Text = store.CubaseAddTrackHotkey ?? "";
        CubaseAutoConfirmBox.IsChecked = store.CubaseAutoConfirmImportDialog;
        UpdateSpotSettingPills();
        RefreshReaperBridgeStatusText();
        InitShortcutsPage(store);
        InitSyncSection(store, db);

        PathText.Text = "配置：store.json（库/评分/标签归属/外观）\n索引：index.db（波形峰值与元信息，删了会自动重建）\n\n" + AppPaths.DataDir;
        PortableText.Text = AppPaths.ModeText;
        AssocText.Text = FileAssociation.IsRegistered ? "移除右键「添加到声渊」" : "注册右键「添加到声渊」";
        if (AppPaths.Portable) PortableBtn.Visibility = Visibility.Collapsed;

        var v = Assembly.GetExecutingAssembly().GetName().Version;
        VersionText.Text = $"声渊 SounDrawde · {v?.ToString(3) ?? "0.17"}";
        AboutVersion.Text = "版本 " + (v?.ToString(3) ?? "?") + "　·　数据目录：" + AppPaths.DataDir;
        SelectNav(0);

        PreviewKeyDown += (_, e) =>
        {
            if (e.Handled || _shortcutRecording) return;
            if (e.Key == Key.Escape) { RevertAndCancel(); }
        };
    }

    private void InitLangCombo(string? code)
    {
        _startLang = string.IsNullOrWhiteSpace(code) ? Lang.Hant : code;
        _langCode = _startLang;
        _fillingLang = true;
        try
        {
            ComboBoxItem? target = null;
            foreach (var obj in LangCombo.Items)
            {
                if (obj is ComboBoxItem item && string.Equals(item.Tag as string, _langCode, StringComparison.OrdinalIgnoreCase))
                {
                    target = item;
                    break;
                }
            }
            LangCombo.SelectedItem = target ?? LangCombo.Items[1];
        }
        finally { _fillingLang = false; }
    }

    private void LangCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingLang) return;
        if (LangCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string code) return;
        _langCode = code;
        Lang.Set(_langCode);
        Lang.ApplyToAllWindows();
    }

    private void ScrollAnim_Click(object sender, System.Windows.RoutedEventArgs e) => UpdateSpeedPills();

    private void Speed_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender == SpeedFast) _animMs = 100;
        else if (sender == SpeedStd) _animMs = 140;
        else _animMs = 220;
        UpdateSpeedPills();
    }

    /// <summary>三档速度：选中的那颗亮主色。</summary>
    private void UpdateSpeedPills()
    {
        foreach (var (border, text, ms) in new[]
                 {
                     (SpeedFast, SpeedFastText, 100),
                     (SpeedStd, SpeedStdText, 140),
                     (SpeedSlow, SpeedSlowText, 220)
                 })
        {
            bool on = ms == _animMs;
            text.SetResourceReference(TextBlock.ForegroundProperty, on ? "OnAccent" : "TextSecondary");
            border.SetResourceReference(Border.BackgroundProperty, on ? "Accent" : "SearchBg");
        }
        if (SpeedRow is not null) SpeedRow.IsEnabled = ScrollAnimBox.IsChecked == true;
    }

    private void AutoTrimBox_Click(object sender, System.Windows.RoutedEventArgs e) => UpdateTrimThreshPills();

    private void TrimThresh_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender == TrimDb60Btn) _autoTrimDb = -60.0;
        else if (sender == TrimDb50Btn) _autoTrimDb = -50.0;
        else _autoTrimDb = -40.0;
        UpdateTrimThreshPills();
    }

    private void UpdateTrimThreshPills()
    {
        foreach (var (border, text, db) in new[]
                 {
                     (TrimDb60Btn, TrimDb60Text, -60.0),
                     (TrimDb50Btn, TrimDb50Text, -50.0),
                     (TrimDb40Btn, TrimDb40Text, -40.0)
                 })
        {
            bool on = Math.Abs(_autoTrimDb - db) < 0.5;
            text.SetResourceReference(TextBlock.ForegroundProperty, on ? "OnAccent" : "TextSecondary");
            border.SetResourceReference(Border.BackgroundProperty, on ? "Accent" : "SearchBg");
        }
        if (TrimThreshRow is not null) TrimThreshRow.IsEnabled = AutoTrimSilenceBox.IsChecked == true;
    }

    private void SpotTarget_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ReferenceEquals(sender, SpotTargetReaperBtn)) _spotTarget = "reaper";
        else if (ReferenceEquals(sender, SpotTargetCubaseBtn)) _spotTarget = "cubase";
        else _spotTarget = "auto";
        UpdateSpotSettingPills();
        e.Handled = true;
    }

    private void ReaperMode_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _reaperSpotMode = ReferenceEquals(sender, ReaperModeStackBtn) ? 1 : 0;
        UpdateSpotSettingPills();
        e.Handled = true;
    }

    private void CubaseMode_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _cubaseSpotMode = ReferenceEquals(sender, CubaseModeNewBtn) ? 1 : 0;
        UpdateSpotSettingPills();
        e.Handled = true;
    }

    private void UpdateSpotSettingPills()
    {
        foreach (var (border, text, val) in new[]
                 {
                     (SpotTargetAutoBtn, SpotTargetAutoText, "auto"),
                     (SpotTargetReaperBtn, SpotTargetReaperText, "reaper"),
                     (SpotTargetCubaseBtn, SpotTargetCubaseText, "cubase")
                 })
        {
            bool on = string.Equals(_spotTarget, val, StringComparison.OrdinalIgnoreCase);
            text.SetResourceReference(TextBlock.ForegroundProperty, on ? "OnAccent" : "TextSecondary");
            border.SetResourceReference(Border.BackgroundProperty, on ? "Accent" : "SearchBg");
        }

        foreach (var (border, text, mode) in new[]
                 {
                     (ReaperModeSeqBtn, ReaperModeSeqText, 0),
                     (ReaperModeStackBtn, ReaperModeStackText, 1)
                 })
        {
            bool on = _reaperSpotMode == mode;
            text.SetResourceReference(TextBlock.ForegroundProperty, on ? "OnAccent" : "TextSecondary");
            border.SetResourceReference(Border.BackgroundProperty, on ? "Accent" : "SearchBg");
        }

        foreach (var (border, text, mode) in new[]
                 {
                     (CubaseModeCurBtn, CubaseModeCurText, 0),
                     (CubaseModeNewBtn, CubaseModeNewText, 1)
                 })
        {
            bool on = _cubaseSpotMode == mode;
            text.SetResourceReference(TextBlock.ForegroundProperty, on ? "OnAccent" : "TextSecondary");
            border.SetResourceReference(Border.BackgroundProperty, on ? "Accent" : "SearchBg");
        }
    }

    private void RefreshReaperBridgeStatusText()
    {
        var rs = DawSpotter.GetReaperBridgeStatus(_store.ReaperResourceDir);
        if (string.IsNullOrEmpty(rs.ResourceDir))
        {
            ReaperBridgeStatusText.Text = Lang.T("REAPER 桥接：未检测到资源目录（请先开启 REAPER 便携版或标准版）。");
        }
        else if (rs.Alive)
        {
            ReaperBridgeStatusText.Text = Lang.T("REAPER 桥接：在线 · ") + rs.ResourceDir;
        }
        else if (rs.Installed)
        {
            ReaperBridgeStatusText.Text = Lang.T("REAPER 桥接：已安装（等待 REAPER 启动监听）· ") + rs.ResourceDir;
        }
        else
        {
            ReaperBridgeStatusText.Text = Lang.T("REAPER 桥接：尚未安装 · 检测到目录 ") + rs.ResourceDir;
        }
        UninstallReaperBridgeBtn.IsEnabled = rs.Installed;
        UninstallReaperBridgeBtn.Opacity = rs.Installed ? 1.0 : 0.45;
    }

    private void InstallReaperBridge_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        var dir = DawSpotter.DetectReaperResourceDir(_store.ReaperResourceDir);
        if (string.IsNullOrEmpty(dir))
        {
            MessageDialog.Show(this, "未找到 REAPER 目录", "请先打开 REAPER（便携版或标准版皆可），再重试安装。");
            return;
        }

        string body =
            $"即将把轻量的 SounDrawde 监听脚本安装到以下 REAPER 目录：\n\n" +
            $"• {System.IO.Path.Combine(dir, "Scripts", "SoundVault", "sv_spot_listener.lua")}\n" +
            $"• 安全追加标记区块至 {System.IO.Path.Combine(dir, "Scripts", "__startup.lua")}\n\n" +
            $"不会覆盖你原有的任何 REAPER 脚本，随时可一键移除。是否继续？";

        if (!MessageDialog.Confirm(this, "安装 REAPER 桥接脚本", body, yesText: "安装", noText: "取消"))
            return;

        var (ok, msg) = DawSpotter.InstallReaperBridge(dir);
        RefreshReaperBridgeStatusText();
        MessageDialog.Show(this, ok ? "安装完成" : "安装失败", msg);
    }

    private void UninstallReaperBridge_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        var dir = DawSpotter.DetectReaperResourceDir(_store.ReaperResourceDir);
        if (string.IsNullOrEmpty(dir)) return;

        if (!MessageDialog.Confirm(
                this,
                "移除 REAPER 桥接脚本",
                $"确定移除 SounDrawde 在 {dir} 的桥接脚本与 __startup.lua 启动区块吗？（不会影响你原本的其他脚本）",
                yesText: "移除",
                noText: "取消"))
            return;

        var (ok, msg) = DawSpotter.UninstallReaperBridge(dir);
        RefreshReaperBridgeStatusText();
        MessageDialog.Show(this, ok ? "已移除" : "移除失败", msg);
    }

    private void DetectCubaseHotkey_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        var foundImport = DawSpotter.DetectCubaseImportHotkey();
        var foundAdd = DawSpotter.DetectCubaseAddAudioTrackHotkey();
        if (!string.IsNullOrEmpty(foundImport)) CubaseHotkeyBox.Text = foundImport;
        if (!string.IsNullOrEmpty(foundAdd)) CubaseAddTrackHotkeyBox.Text = foundAdd;

        if (!string.IsNullOrEmpty(foundImport) || !string.IsNullOrEmpty(foundAdd))
        {
            MessageDialog.Show(this, "检测完成",
                $"已从 Key Commands.xml 读取：\n• 导入音频文件（Import Audio File）：{foundImport ?? "未绑定"}\n• 新建音轨（AddTrack → Audio）：{foundAdd ?? "未绑定"}");
        }
        else
        {
            MessageDialog.Show(this, "未检测到 Cubase 快捷键",
                "请在 Cubase 的 Edit → Key Commands 绑定：\n• File → Import Audio File（如 Ctrl+Shift+I）\n• AddTrack → Audio（如 Ctrl+Shift+T，单档新建轨时用）\n然后再重新检测或手动填写。");
        }
    }
    public static SettingsDialog? Open(Window? owner, Store store, bool isDark, Action<bool>? onThemeChanged, int page = 0, Action? onUiChanged = null, IndexDb? db = null)
    {
        var dlg = new SettingsDialog(store, isDark, onThemeChanged, onUiChanged, db) { Owner = owner };
        dlg.SelectNav(page);
        if (owner is null || !owner.IsLoaded) dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        bool ok = dlg.ShowDialog() == true;
        return ok ? dlg : null;
    }

    private Brush R(string key) => key == "Transparent" ? Brushes.Transparent : (Brush)FindResource(key);

    private void Dark_Click(object sender, MouseButtonEventArgs e) { e.Handled = true; SetDark(true); }
    private void Light_Click(object sender, MouseButtonEventArgs e) { e.Handled = true; SetDark(false); }

    private void SetDark(bool dark, bool apply = true)
    {
        _isDark = dark;
        if (apply) _onThemeChanged?.Invoke(dark);

        UiRes.Set(DarkBtn, Border.BorderBrushProperty, dark ? "Accent" : "PanelBorder");
        if (dark) UiRes.Set(DarkBtn, Border.BackgroundProperty, "PanelBg");
        else DarkBtn.Background = Brushes.Transparent;
        UiRes.Set(LightBtn, Border.BorderBrushProperty, dark ? "PanelBorder" : "Accent");
        if (dark) LightBtn.Background = Brushes.Transparent;
        else UiRes.Set(LightBtn, Border.BackgroundProperty, "PanelBg");

        // 主题一换，导航那几处颜色是代码里取的画刷，必须重新取一遍（否则浅色下字还是浅色）
        if (_navIndex >= 0) SelectNav(_navIndex);
    }
    // ── 外观（内嵌，不再单开窗口）────────────────────────
    private void BuildPresets()
    {
        PresetRow.Children.Clear();
        foreach (var (name, color) in AccentTheme.Presets)
        {
            var fill = new SolidColorBrush(color);
            fill.Freeze();
            var b = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(0, 0, 8, 0),
                Background = fill,
                Cursor = Cursors.Hand,
                ToolTip = name,
                BorderThickness = new Thickness(1)
            };
            UiRes.Set(b, Border.BorderBrushProperty, "PanelBorder");
            b.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                SetAccent(color);
            };
            PresetRow.Children.Add(b);
        }
    }

    private void OnPickerColorChanged(Color c)
    {
        if (_suppressAccentSync) return;
        ApplyAccentLive(c, updatePicker: false);
    }

    private void OnPickerColorCommitted(Color c)
    {
        if (_suppressAccentSync) return;
        ApplyAccentLive(c, updatePicker: false);
        PushRecent(_accentHex);
    }

    private void ApplyAccentLive(Color c, bool updatePicker)
    {
        _suppressAccentSync = true;
        _accentHex = AccentTheme.ToHex(c);
        if (HexBox.Text != _accentHex) HexBox.Text = _accentHex;
        FillRgbBoxes(c);
        if (updatePicker) AccentPicker?.SetColor(c);
        _suppressAccentSync = false;
        var fill = new SolidColorBrush(c);
        fill.Freeze();
        Swatch.Background = fill;
        AccentTheme.Apply(c);
    }

    private void SetAccent(Color c)
    {
        ApplyAccentLive(c, updatePicker: true);          // 实时预览
        PushRecent(_accentHex);
    }

    /// <summary>把颜色回填到 R / G / B 三个输入框（v1.0.4.2）。</summary>
    private void FillRgbBoxes(Color c)
    {
        if (AccentR is null || AccentG is null || AccentB is null) return;

        if (AccentR.Text != c.R.ToString()) AccentR.Text = c.R.ToString();
        if (AccentG.Text != c.G.ToString()) AccentG.Text = c.G.ToString();
        if (AccentB.Text != c.B.ToString()) AccentB.Text = c.B.ToString();
    }

    /// <summary>v1.0.4.2：R / G / B 输入 → 主色（实时预览、HEX 跟着变，不重复记"最近使用"）。</summary>
    private void AccentRgb_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressAccentSync) return;
        if (AccentR is null || AccentG is null || AccentB is null) return;

        static byte B(string? s) => byte.TryParse((s ?? "").Trim(), out var v) ? v : (byte)0;

        var color = Color.FromRgb(B(AccentR.Text), B(AccentG.Text), B(AccentB.Text));

        _suppressAccentSync = true;
        _accentHex = AccentTheme.ToHex(color);
        HexBox.Text = _accentHex;
        AccentPicker?.SetColor(color);
        _suppressAccentSync = false;

        var fill = new SolidColorBrush(color);
        fill.Freeze();
        Swatch.Background = fill;
        AccentTheme.Apply(color);
    }

    private void HexBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressAccentSync) return;
        var c = AccentTheme.Parse(HexBox.Text);
        if (c is null) return;
        _suppressAccentSync = true;
        _accentHex = AccentTheme.ToHex(c.Value);
        FillRgbBoxes(c.Value);
        AccentPicker?.SetColor(c.Value);
        _suppressAccentSync = false;
        var fill = new SolidColorBrush(c.Value);
        fill.Freeze();
        Swatch.Background = fill;
        AccentTheme.Apply(c.Value);
    }

    private void Glass_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (GlassText is null) return;
        GlassText.Text = ((int)Math.Round(e.NewValue * 100)) + "%";
        SurfaceTheme.Apply(e.NewValue, RadiusSlider.Value);
    }

    private void Radius_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (RadiusText is null) return;
        RadiusText.Text = e.NewValue.ToString("0.00") + "×";
        SurfaceTheme.Apply(GlassSlider.Value, e.NewValue);
    }

    private void PillStyle_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is not Border b || b.Tag is not string style) return;
        _pillStyle = SurfaceTheme.NormalizePillStyle(style);
        SurfaceTheme.ApplyPillStyle(_pillStyle);
        UpdatePillStyleButtons();
    }

    private void UpdatePillStyleButtons()
    {
        void Mark(Border? b, string style)
        {
            if (b is null) return;
            bool on = string.Equals(_pillStyle, style, StringComparison.OrdinalIgnoreCase);
            Services.UiRes.Set(b, System.Windows.Controls.Border.BackgroundProperty, on ? "AccentSoft" : "PanelBg");
            Services.UiRes.Set(b, System.Windows.Controls.Border.BorderBrushProperty, on ? "Accent" : "PanelBorder");
        }
        Mark(PillFlat, "flat");
        Mark(PillBevel, "bevel");
        Mark(PillKeycap, "keycap");
        Mark(PillGlass, "glass");
        Mark(PillTactile, "tactile");
        Mark(PillMetal, "metal");
    }

    private void PushRecent(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        _recent.RemoveAll(x => string.Equals(x, hex, StringComparison.OrdinalIgnoreCase));
        _recent.Insert(0, hex);
        while (_recent.Count > 8) _recent.RemoveAt(_recent.Count - 1);
        BuildRecent();
    }

    private void BuildRecent()
    {
        RecentRow.Children.Clear();
        foreach (var hex in _recent)
        {
            var c = AccentTheme.Parse(hex);
            if (c is null) continue;
            RecentRow.Children.Add(MakeSwatch(c.Value, 22, null, "最近使用：" + hex));
        }
        RecentEmpty.Visibility = _recent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildFavorites()
    {
        FavoriteRow.Children.Clear();
        foreach (var hex in _favorites.ToList())
        {
            var c = AccentTheme.Parse(hex);
            if (c is null) continue;
            var h = hex;
            FavoriteRow.Children.Add(MakeSwatch(c.Value, 22, () =>
            {
                _favorites.RemoveAll(x => string.Equals(x, h, StringComparison.OrdinalIgnoreCase));
                BuildFavorites();
            }, "收藏：" + hex + "（右键取消收藏）"));
        }
    }

    /// <summary>做一个 22×22 的色块；rightClick 不为 null 时支持右键删除。</summary>
    private Border MakeSwatch(Color color, double size, Action? rightClick, string tip)
    {
        var fill = new SolidColorBrush(color);
        fill.Freeze();
        var b = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 6, 0),
            Background = fill,
            Cursor = Cursors.Hand,
            ToolTip = tip,
            BorderThickness = new Thickness(1)
        };
        UiRes.Set(b, Border.BorderBrushProperty, "PanelBorder");
        b.MouseLeftButtonDown += (_, e) => { e.Handled = true; SetAccent(color); };
        if (rightClick is not null)
            b.MouseRightButtonDown += (_, e) => { e.Handled = true; rightClick(); };
        return b;
    }

    private void FavoriteAccent_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var hex = _accentHex;
        if (string.IsNullOrWhiteSpace(hex)) return;
        _favorites.RemoveAll(x => string.Equals(x, hex, StringComparison.OrdinalIgnoreCase));
        _favorites.Insert(0, hex);
        while (_favorites.Count > 10) _favorites.RemoveAt(_favorites.Count - 1);
        BuildFavorites();
    }

    private void ResetAccent_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SetAccent(AccentTheme.Base is var _ ? AccentTheme.Presets[0].Color : AccentTheme.Base);
    }

    private void RevertAppearance()
    {
        AccentTheme.Apply(_startAccent);
        SurfaceTheme.Apply(_startGlass, _startRadius, _startPillStyle);
    }
    private void Feedback_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/Edward-Tai/SounDrawde-Public/issues/new/choose")
            { UseShellExecute = true });
        }
        catch { }
    }

    private void OpenLogs2_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        try
        {
            Directory.CreateDirectory(Log.Dir);
            Process.Start(new ProcessStartInfo(Log.Dir) { UseShellExecute = true });
        }
        catch { }
    }

    // ── 左侧导航 ─────────────────────────────────────────
    // 用 5 个 Border 而不是 ListBox：自绘模板的 ListBox 在这套样式下点击不选中（试过，不稳）
    private void Nav_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement fe) return;
        if (!int.TryParse(fe.Tag?.ToString(), out var idx)) return;
        SelectNav(idx);
    }

    private int _navIndex = -1;

    private void Nav_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        if (!int.TryParse(fe.Tag?.ToString(), out var idx)) return;
        if (idx == _navIndex) return;          // 选中的那个不用再变
        if (fe is Border b) UiRes.Set(b, Border.BackgroundProperty, "CardHover");
    }

    private void Nav_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        if (!int.TryParse(fe.Tag?.ToString(), out var idx)) return;
        if (idx == _navIndex) return;
        if (fe is Border b) b.Background = Brushes.Transparent;
    }

    private void SelectNav(int idx)
    {
        var items = new (int Id, Border Border, Border Bar, TextBlock Text)[]
        {
            (0, Nav0, NavBar0, NavText0),
            (1, Nav1, NavBar1, NavText1),
            (2, Nav2, NavBar2, NavText2),
            (3, Nav3, NavBar3, NavText3),
            (4, Nav4, NavBar4, NavText4),
            (6, Nav6, NavBar6, NavText6),
            (7, Nav7, NavBar7, NavText7)
        };
        if (!items.Any(x => x.Id == idx)) idx = 0;
        _navIndex = idx;

        foreach (var item in items)
        {
            bool on = item.Id == idx;
            if (on)
            {
                UiRes.Set(item.Border, Border.BackgroundProperty, "AccentSoft");
                UiRes.Set(item.Bar, Border.BackgroundProperty, "Accent");
                UiRes.Set(item.Text, TextBlock.ForegroundProperty, "TextPrimary");
            }
            else
            {
                item.Border.Background = Brushes.Transparent;
                item.Bar.Background = Brushes.Transparent;
                UiRes.Set(item.Text, TextBlock.ForegroundProperty, "TextSecondary");
            }
            item.Text.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }

        ShowPage(idx);
    }

    private void ShowPage(int i)
    {
        PageGeneral.Visibility = i == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageAppearance.Visibility = i == 1 ? Visibility.Visible : Visibility.Collapsed;
        PageExport.Visibility = i == 2 ? Visibility.Visible : Visibility.Collapsed;
        PageData.Visibility = i == 3 ? Visibility.Visible : Visibility.Collapsed;
        PageAbout.Visibility = i == 4 ? Visibility.Visible : Visibility.Collapsed;
        PageAi.Visibility = i == 6 ? Visibility.Visible : Visibility.Collapsed;
        PageShortcuts.Visibility = i == 7 ? Visibility.Visible : Visibility.Collapsed;

        if (i == 6) LoadAiPage();
        if (i == 7) RefreshShortcutsPage();
    }

    private void OpenData_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        try { Process.Start(new ProcessStartInfo(AppPaths.DataDir) { UseShellExecute = true }); }
        catch { }
    }

    /// <summary>便携模式（#45）：把配置复制到 exe 旁边的 data\\，重启后生效。</summary>
    /// <summary>文件关联（#49）：注册/移除资源管理器右键项。</summary>
    private void Assoc_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;

        if (FileAssociation.IsRegistered)
        {
            FileAssociation.Unregister(out var msg);
            AssocText.Text = Lang.T(FileAssociation.IsRegistered ? "移除右键「添加到声渊」" : "注册右键「添加到声渊」");
            PortableText.Text = Lang.T(msg);
        }
        else
        {
            FileAssociation.Register(out var msg);
            AssocText.Text = Lang.T(FileAssociation.IsRegistered ? "移除右键「添加到声渊」" : "注册右键「添加到声渊」");
            PortableText.Text = Lang.T(msg);
        }
    }

    /// <summary>打开日志目录（%LocalAppData%\SounDrawde\logs）。</summary>
    private void OpenLogs_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        try
        {
            System.IO.Directory.CreateDirectory(SoundVault.App.Services.Log.Dir);
            Process.Start(new ProcessStartInfo(SoundVault.App.Services.Log.Dir) { UseShellExecute = true });
            SoundVault.App.Services.Log.Info("设置", "用户打开日志目录");
        }
        catch (Exception ex)
        {
            SoundVault.App.Services.Log.Warn("设置", "打开日志目录失败", ex);
            if (PortableText != null) PortableText.Text = Lang.T("打开日志目录失败：") + ex.Message;
        }
    }

    /// <summary>导出诊断包：日志 + 系统信息 + 设置，打成一个 zip。</summary>
    /// <summary>导出日志：先选时间窗（10/20/30 分钟、1/2 小时、1 天、全部），再打 zip。</summary>
    private void ExportDiag_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var dlg = new SoundVault.App.Dialogs.LogExportDialog { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true && PortableText != null)
        {
            PortableText.Text = Lang.T("日志已导出：") + dlg.ExportedPath;
        }
    }

    /// <summary>把 store.json / index.db 备份到用户选的文件夹（带时间戳子目录）。</summary>
    private void Backup_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择备份到哪里" };
        if (dlg.ShowDialog() != true) return;

        var src = SoundVault.App.Services.AppPaths.DataDir;
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var target = System.IO.Path.Combine(dlg.FolderName, Lang.T("声渊备份_") + stamp);
        try
        {
            System.IO.Directory.CreateDirectory(target);
            int n = 0;
            foreach (var name in new[] { "store.json", "index.db" })
            {
                var from = System.IO.Path.Combine(src, name);
                if (!System.IO.File.Exists(from)) continue;
                System.IO.File.Copy(from, System.IO.Path.Combine(target, name), overwrite: true);
                n++;
            }
            if (PortableText != null)
                PortableText.Text = Lang.T($"已备份 {n} 个文件到：") + target;
        }
        catch (Exception ex)
        {
            if (PortableText != null) PortableText.Text = Lang.T("备份失败：") + ex.Message;
        }
    }
    private void Portable_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!AppPaths.SwitchToPortable(out var msg))
        {
            PortableText.Text = Lang.T(msg);
            return;
        }

        PortableText.Text = Lang.T(msg);
        PortableBtn.Visibility = Visibility.Collapsed;
    }

    private void Rebuild_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        RebuildRequested = true;
        DialogResult = true;
        Close();
    }

    private void DuplicateCheck_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        DuplicateCheckRequested = true;
        DialogResult = true;
        Close();
    }

    // ── 界面尺寸（需求 4.16）：缩放 / 行高 / 卡片高度 ─────────
    private void UiScale_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string tag) return;
        if (!double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return;

        _store.UiScale = v;
        _store.Save();
        UpdateUiPills();
        _onUiChanged?.Invoke();
    }

    private void RowHeight_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string tag) return;
        if (!double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return;

        _store.ListRowHeight = v;
        _store.Save();
        UpdateUiPills();
        _onUiChanged?.Invoke();
    }

    private void SidebarRowHeight_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string tag) return;
        if (!double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return;

        _store.SidebarRowHeight = v;
        _store.Save();
        UpdateUiPills();
        _onUiChanged?.Invoke();
    }

    private void CardHeight_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string tag) return;
        if (!double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return;

        _store.CardHeightBase = v;
        _store.Save();
        UpdateUiPills();
        _onUiChanged?.Invoke();
    }

    /// <summary>分区字号：按 x:Name 前缀判断是哪一区。</summary>
    private void FontScale_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        if (fe.Tag is not string tag) return;
        if (!double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return;

        string name = fe.Name ?? "";

        if (name.StartsWith("SideFont", StringComparison.Ordinal)) _store.FontSideScale = v;
        else if (name.StartsWith("CardFont", StringComparison.Ordinal)) _store.FontCardScale = v;
        else if (name.StartsWith("ListFont", StringComparison.Ordinal)) _store.FontListScale = v;
        else if (name.StartsWith("DetailFont", StringComparison.Ordinal)) _store.FontDetailScale = v;
        else return;

        _store.Save();
        UpdateUiPills();
        _onUiChanged?.Invoke();
    }
    // ── 界面字体（需求 4.16 第三步）─────────────────────────
    private bool _fillingFonts;

    private void InitFontCombo()
    {
        if (FontCombo is null) return;

        _fillingFonts = true;
        try
        {
            var names = Fonts.SystemFontFamilies
                             .Select(f => f.Source)
                             .Distinct(StringComparer.OrdinalIgnoreCase)
                             .OrderBy(s => s, StringComparer.CurrentCulture)
                             .ToList();

            // 常用中文字体放最前面，剩下的按名字排
            var preferred = new[] { "Microsoft YaHei UI", "Microsoft YaHei", "DengXian", "SimHei", "SimSun", "KaiTi", "FangSong" };
            var ordered = preferred.Where(n => names.Contains(n, StringComparer.OrdinalIgnoreCase))
                                   .Concat(names.Where(n => !preferred.Contains(n, StringComparer.OrdinalIgnoreCase)))
                                   .ToList();

            FontCombo.ItemsSource = ordered;

            string cur = (_store.UiFontFamily ?? "").Trim();
            FontCombo.SelectedItem = ordered.FirstOrDefault(n => string.Equals(n, cur, StringComparison.OrdinalIgnoreCase))
                                     ?? "Microsoft YaHei UI";
        }
        finally { _fillingFonts = false; }
    }

    // ── 旋钮灵敏度（效果台）────────────────────────────────
    private static readonly (string Label, double Value)[] KnobSensOptions =
    {
        ("很慢", 0.0006), ("慢", 0.0012), ("标准", 0.0022), ("快", 0.0040)
    };

    private void InitKnobSens()
    {
        if (KnobSensCombo is null) return;

        KnobSensCombo.Items.Clear();
        foreach (var (label, _) in KnobSensOptions) KnobSensCombo.Items.Add(label);

        int idx = Array.FindIndex(KnobSensOptions, o => Math.Abs(o.Value - _store.KnobSensitivity) < 1e-6);
        KnobSensCombo.SelectedIndex = idx >= 0 ? idx : 1;
    }

    private void KnobSens_Changed(object sender, SelectionChangedEventArgs e)
    {
        int i = KnobSensCombo?.SelectedIndex ?? 1;
        if (i < 0 || i >= KnobSensOptions.Length) return;

        _store.KnobSensitivity = KnobSensOptions[i].Value;
        Controls.Knob.GlobalSensitivity = KnobSensOptions[i].Value;
        _store.Save();
    }

    private void FontCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingFonts) return;
        if (FontCombo.SelectedItem is not string name) return;

        _store.UiFontFamily = string.Equals(name, "Microsoft YaHei UI", StringComparison.OrdinalIgnoreCase) ? "" : name;
        _store.Save();
        _onUiChanged?.Invoke();
    }

    private void BoldFileName_Click(object sender, RoutedEventArgs e)
    {
        if (BoldFileNameBox is null) return;
        _store.BoldFileName = BoldFileNameBox.IsChecked == true;
        _store.Save();
        _onUiChanged?.Invoke();
    }

    /// <summary>把当前选中的那个药丸涂成强调色。</summary>
    private void UpdateUiPills()
    {
        void Mark(Border? b, bool on)
        {
            if (b is null) return;
            Services.UiRes.Set(b, System.Windows.Controls.Border.BackgroundProperty, on ? "AccentSoft" : "PanelBg");
            Services.UiRes.Set(b, System.Windows.Controls.Border.BorderBrushProperty, on ? "Accent" : "PanelBorder");
        }

        double scale = _store.UiScale;
        Mark(Scale90, Math.Abs(scale - 0.9) < 0.01);
        Mark(Scale100, Math.Abs(scale - 1.0) < 0.01);
        Mark(Scale110, Math.Abs(scale - 1.1) < 0.01);
        Mark(Scale125, Math.Abs(scale - 1.25) < 0.01);

        double row = _store.ListRowHeight;
        Mark(Row28, Math.Abs(row - 28) < 0.5);
        Mark(Row40, Math.Abs(row - 40) < 0.5);
        Mark(Row46, Math.Abs(row - 46) < 0.5);
        Mark(Row56, Math.Abs(row - 56) < 0.5);

        double sideRow = _store.SidebarRowHeight;
        Mark(SideRow22, Math.Abs(sideRow - 22) < 0.5);
        Mark(SideRow26, Math.Abs(sideRow - 26) < 0.5);
        Mark(SideRow32, Math.Abs(sideRow - 32) < 0.5);
        Mark(SideRow36, Math.Abs(sideRow - 36) < 0.5);

        double card = _store.CardHeightBase;
        Mark(Card136, Math.Abs(card - 136) < 0.5);
        Mark(Card156, Math.Abs(card - 156) < 0.5);
        Mark(Card180, Math.Abs(card - 180) < 0.5);

        void MarkFont(string prefix, double v)
        {
            Mark(FindName(prefix + "90") as Border, Math.Abs(v - 0.9) < 0.01);
            Mark(FindName(prefix + "100") as Border, Math.Abs(v - 1.0) < 0.01);
            Mark(FindName(prefix + "115") as Border, Math.Abs(v - 1.15) < 0.01);
        }

        MarkFont("SideFont", _store.FontSideScale);
        MarkFont("CardFont", _store.FontCardScale);
        MarkFont("ListFont", _store.FontListScale);
        MarkFont("DetailFont", _store.FontDetailScale);
    }
    private void Ok_Click(object sender, MouseButtonEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, MouseButtonEventArgs e) => RevertAndCancel();

    private void RevertAndCancel()
    {
        if (_isDark != _startDark) _onThemeChanged?.Invoke(_startDark);   // 取消：主题还原
        if (!string.Equals(_langCode, _startLang, StringComparison.OrdinalIgnoreCase))
        {
            Lang.Set(_startLang);
            Lang.ApplyToAllWindows();
        }
        RevertAppearance();                                               // 取消：主色/面板强度/圆角还原
        DialogResult = false;
        Close();
    }

    private void Root_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        try { DragMove(); } catch { }
    }
}









