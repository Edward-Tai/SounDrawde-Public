using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SoundVault.App.Audio;
using SoundVault.App.Audio.Effects;

namespace SoundVault.App;

/// <summary>
/// 右栏「效果」页：可排序效果链（监听链 / 导出链）、预设、A/B、电平、试听与导出。
/// 界面完全按 IEffect.Params 动态生成——加新效果不需要改这里。
/// </summary>
public partial class MainWindow
{
    private EffectChain _fxMonitor = new() { Name = "监听链" };
    private EffectChain _fxExport = new() { Name = "导出链" };

    private EffectChain? _fxA;
    private EffectChain? _fxB;
    private bool _fxShowingB;

    private string _fxCurrentPath = "";


    // ── 初始化 ─────────────────────────────────────────────
    private void InitFxRack()
    {
        try
        {
            PruneDefaultLimiterChains();
            FillPresetBox();
            UpdateDragApplyText();
            UpdatePreviewLenText();
            UpdateAbText();
            RebuildFxPanes();
        }
        catch (Exception ex) { Services.Log.Warn("效果台", "初始化失败", ex); }
    }

    private void PruneDefaultLimiterChains()
    {
        if (_store.FxChains is not { Count: > 0 }) return;

        var deadKeys = new List<string>();
        foreach (var (path, json) in _store.FxChains)
        {
            if (string.IsNullOrWhiteSpace(json)) { deadKeys.Add(path); continue; }
            try
            {
                var payload = JsonSerializer.Deserialize<FxChainPayload>(json);
                if (payload is null) continue;
                bool emptyExport = payload.Export?.Items is not { Count: > 0 };
                bool noAb = payload.A is null && payload.B is null;
                var monItems = payload.Monitor?.Items;
                bool isLegacyDefaultLimiter = monItems is { Count: 1 }
                    && string.Equals(monItems[0].Id, "limiter", StringComparison.OrdinalIgnoreCase)
                    && monItems[0].P is { Count: 3 } p
                    && p.TryGetValue("ceiling", out var c) && c == "-1"
                    && p.TryGetValue("release", out var r) && r == "80"
                    && p.TryGetValue("lookahead", out var l) && l == "2";
                if (emptyExport && noAb && (monItems is not { Count: > 0 } || isLegacyDefaultLimiter))
                    deadKeys.Add(path);
            }
            catch { }
        }

        if (deadKeys.Count == 0) return;
        foreach (var k in deadKeys) _store.FxChains.Remove(k);
        _store.Save();
    }

    private void DetailTabFx_Click(object sender, RoutedEventArgs e) => ShowDetailTab("fx");

    // ── 预设 ───────────────────────────────────────────────
    private void FillPresetBox()
    {
        if (FxPresetBox is null) return;

        FxPresetBox.Items.Clear();
        FxPresetBox.Items.Add(Services.Lang.T("（不用预设）"));

        foreach (var g in BuiltinPresets.Groups())
        {
            FxPresetBox.Items.Add("── " + Services.Lang.T(g) + " ──");
            foreach (var p in BuiltinPresets.All().Where(x => x.Group == g))
                FxPresetBox.Items.Add(Services.Lang.T(p.Name));
        }

        foreach (var custom in _store.FxPresets.Keys.OrderBy(k => k))
            FxPresetBox.Items.Add("★ " + custom);

        FxPresetBox.SelectedIndex = 0;
    }

    private void FxPreset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (FxPresetBox?.SelectedItem is not string name) return;
        if (name.StartsWith("──") || name.StartsWith("（") || name.StartsWith("(")) return;

        try
        {
            if (name.StartsWith("★ "))
            {
                var key = name[2..];
                if (_store.FxPresets.TryGetValue(key, out var json) && !string.IsNullOrWhiteSpace(json))
                {
                    var recipe = JsonSerializer.Deserialize<EffectRecipe>(json);
                    if (recipe is not null) _fxExport = EffectChain.FromRecipe(recipe);
                }
            }
            else
            {
                var preset = BuiltinPresets.All().FirstOrDefault(p => p.Name == name || Services.Lang.T(p.Name) == name);
                if (preset is not null) _fxExport = preset.Chain.Clone();
            }

            _fxExport.Name = "导出链";
            RebuildFxPanes();
            FxStatus("已应用预设：" + name + "（" + _fxExport.Describe() + "）");
            RequestPreview();
        }
        catch (Exception ex) { FxStatus("应用预设失败：" + ex.Message); }
    }

    private void FxSavePreset_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_fxExport.Items.Count == 0) { FxStatus("导出链是空的，没什么可存"); return; }

        var name = Dialogs.InputDialog.Ask(this, "存为预设", "给这条链起个名字", "我的预设");
        if (string.IsNullOrWhiteSpace(name)) return;

        var recipe = _fxExport.ToRecipe(name.Trim(), "export");
        _store.FxPresets[name.Trim()] = JsonSerializer.Serialize(recipe);
        _store.Save();
        FillPresetBox();
        FxStatus("已存为预设：" + name.Trim());
    }

    // ── 预设管理：删除 / 改名 / 导入 / 导出 ─────────────────
    private void FxPresetMenu_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;

        var menu = new ContextMenu();

        var del = new MenuItem { Header = "删除预设", IsEnabled = _store.FxPresets.Count > 0 };
        foreach (var name in _store.FxPresets.Keys.OrderBy(k => k))
        {
            var item = new MenuItem { Header = name };
            item.Click += (_, _) =>
            {
                if (!Dialogs.MessageDialog.Confirm(this, "删除预设", $"删除自定义预设「{name}」？（不影响已有音效的链）")) return;
                _store.FxPresets.Remove(name);
                _store.Save();
                FillPresetBox();
                FxStatus("已删除预设：" + name);
            };
            del.Items.Add(item);
        }
        menu.Items.Add(del);

        var rename = new MenuItem { Header = "重命名预设", IsEnabled = _store.FxPresets.Count > 0 };
        foreach (var name in _store.FxPresets.Keys.OrderBy(k => k))
        {
            var item = new MenuItem { Header = name };
            item.Click += (_, _) =>
            {
                var newName = Dialogs.InputDialog.Ask(this, "重命名预设", "新名字", name);
                if (string.IsNullOrWhiteSpace(newName) || newName.Trim() == name) return;

                var json = _store.FxPresets[name];
                _store.FxPresets.Remove(name);
                _store.FxPresets[newName.Trim()] = json;
                _store.Save();
                FillPresetBox();
                FxStatus($"预设已改名为：{newName.Trim()}");
            };
            rename.Items.Add(item);
        }
        menu.Items.Add(rename);

        menu.Items.Add(new Separator());

        var export = new MenuItem { Header = "导出当前预设到文件…", IsEnabled = _fxExport.Items.Count > 0 };
        export.Click += (_, _) => ExportPresetFile();
        menu.Items.Add(export);

        var import = new MenuItem { Header = "从文件导入预设…" };
        import.Click += (_, _) => ImportPresetFile();
        menu.Items.Add(import);

        menu.PlacementTarget = sender as FrameworkElement;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private void ExportPresetFile()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = Services.Lang.T("导出预设"),
            Filter = Services.Lang.T("声渊预设") + "|*.svpreset.json|JSON|*.json",
            FileName = (_fxExport.Name.Length > 0 ? _fxExport.Name : Services.Lang.T("我的预设")) + ".svpreset.json"
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            var recipe = _fxExport.ToRecipe(_fxExport.Name.Length > 0 ? _fxExport.Name : "我的预设", "export");
            File.WriteAllText(dlg.FileName, JsonSerializer.Serialize(recipe,
                new JsonSerializerOptions { WriteIndented = true }));
            FxStatus("预设已导出：" + Path.GetFileName(dlg.FileName));
        }
        catch (Exception ex) { FxStatus("导出预设失败：" + ex.Message); }
    }

    private void ImportPresetFile()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Services.Lang.T("导入预设"),
            Filter = Services.Lang.T("音效预设") + "|*.json;*.svpreset.json|" + Services.Lang.T("所有文件") + "|*.*"
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            var recipe = JsonSerializer.Deserialize<EffectRecipe>(File.ReadAllText(dlg.FileName));
            if (recipe is null || recipe.Items.Count == 0) { FxStatus("这个文件里没有效果块"); return; }

            string name = string.IsNullOrWhiteSpace(recipe.Name)
                ? Path.GetFileNameWithoutExtension(dlg.FileName)
                : recipe.Name;

            _store.FxPresets[name] = JsonSerializer.Serialize(recipe);
            _store.Save();

            _fxExport = EffectChain.FromRecipe(recipe);
            _fxExport.Name = "导出链";
            FillPresetBox();
            RebuildFxPanes();
            FxStatus($"已导入预设「{name}」并应用：" + _fxExport.Describe());
            RequestPreview();
        }
        catch (Exception ex) { FxStatus("导入预设失败：" + ex.Message); }
    }

    // ── 试听长度 ───────────────────────────────────────────
    private void FxPreviewLen_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        double[] steps = { 3, 5, 8, 15, 30 };
        int i = Array.FindIndex(steps, v => Math.Abs(v - _store.FxPreviewSeconds) < 0.01);
        _store.FxPreviewSeconds = steps[(i + 1) % steps.Length];
        _store.Save();
        UpdatePreviewLenText();
        FxStatus($"试听长度：前 {_store.FxPreviewSeconds:0.#} 秒（点一下换下一档）");
    }

    private void UpdatePreviewLenText()
    {
        if (FxPreviewLenText is null) return;
        FxPreviewLenText.Text = $"{Services.Lang.T("试听")} {_store.FxPreviewSeconds:0.#}s";
    }
    private void FxClearPreset_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _fxExport = new EffectChain { Name = "导出链" };
        _fxMonitor = new EffectChain { Name = "监听链" };
        RebuildFxPanes();
        FxStatus("两条链都清空了");
    }

    // ── 链的增删与排序 ─────────────────────────────────────
    private void FxAddMonitorBlock_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ShowAddBlockMenu(_fxMonitor, true);
    }

    private void FxAddExportBlock_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ShowAddBlockMenu(_fxExport, false);
    }

    private void ShowAddBlockMenu(EffectChain chain, bool monitor)
    {
        var menu = new ContextMenu();

        foreach (var id in EffectFactory.Order)
        {
            var name = EffectFactory.DisplayNameOf(id);
            var item = new MenuItem { Header = name };
            item.Click += (_, _) =>
            {
                var fx = EffectFactory.Create(id);
                if (fx is null) return;
                chain.Items.Add(fx);
                RebuildFxPanes();
                SaveFxChainsFor(_detailItem?.FilePath ?? "");
                FxStatus($"已加入「{name}」→ {(monitor ? "监听链" : "导出链")}（{chain.Describe()}）");
                RequestPreview();
            };
            menu.Items.Add(item);
        }

        menu.PlacementTarget = monitor ? FxMonitorPanel : FxExportPanel;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private void MoveFx(EffectChain chain, int index, int delta)
    {
        int to = index + delta;
        if (index < 0 || index >= chain.Items.Count || to < 0 || to >= chain.Items.Count) return;

        var item = chain.Items[index];
        chain.Items.RemoveAt(index);
        chain.Items.Insert(to, item);

        RebuildFxPanes();
        SaveFxChainsFor(_detailItem?.FilePath ?? "");
        FxStatus("顺序：" + chain.Describe());
        RequestPreview();          // 换顺序 = 立刻重渲（去抖在 RequestPreview 里）
    }

    // ── 界面生成 ───────────────────────────────────────────
    private void RebuildFxPanes()
    {
        if (FxMonitorPanel is null || FxExportPanel is null)
        {
            Services.Log.Warn("效果台", "重建时面板还是 null（XAML 未就绪？）");
            return;
        }

        FxMonitorPanel.Children.Clear();
        FxExportPanel.Children.Clear();

        BuildChainUi(_fxMonitor, FxMonitorPanel, true);
        BuildChainUi(_fxExport, FxExportPanel, false);
        Services.Lang.ApplyTo(FxMonitorPanel);
        Services.Lang.ApplyTo(FxExportPanel);
    }

    private void BuildChainUi(EffectChain chain, Panel host, bool monitor)
    {
        if (chain.Items.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = Services.Lang.T(monitor ? "（空）试听时不做额外处理" : "（空）导出时就是原文件"),
                FontSize = Services.Typo.CardMeta,
                Margin = new Thickness(2, 4, 0, 4)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
            host.Children.Add(empty);
            return;
        }

        for (int i = 0; i < chain.Items.Count; i++)
            host.Children.Add(BuildBlockCard(chain, chain.Items[i], i, monitor));
    }

    private Border BuildBlockCard(EffectChain chain, IEffect fx, int index, bool monitor)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 6),
            Opacity = fx.Enabled ? 1.0 : 0.65
        };
        card.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");

        var shell = new Grid();
        shell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var rail = new Border
        {
            Width = 2,
            CornerRadius = new CornerRadius(1),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        rail.SetResourceReference(Border.BackgroundProperty, fx.Enabled ? "Accent" : "BorderSubtle");
        shell.Children.Add(rail);

        var root = new StackPanel();
        Grid.SetColumn(root, 1);
        shell.Children.Add(root);
        card.Child = shell;

        // ① 头部：序号 + 名称 + 开关 + 排序 + 删除
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var idx = new TextBlock
        {
            Text = (index + 1).ToString(),
            FontSize = Services.Typo.CardMeta,
            Width = 14,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        idx.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        head.Children.Add(idx);

        var title = new TextBlock
        {
            Text = fx.DisplayName,
            FontSize = Services.Typo.DetailSmall,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, fx.Enabled ? "TextPrimary" : "TextTertiary");
        Grid.SetColumn(title, 1);
        head.Children.Add(title);

        var tools = new StackPanel { Orientation = Orientation.Horizontal };
        Grid.SetColumn(tools, 2);

        tools.Children.Add(TinyButton("↑", "上移", (_, _) => MoveFx(chain, index, -1)));
        tools.Children.Add(TinyButton("↓", "下移", (_, _) => MoveFx(chain, index, +1)));
        tools.Children.Add(TinyButton(fx.Enabled ? "开" : "关", "开关这个块", (_, _) =>
        {
            fx.Enabled = !fx.Enabled;
            RebuildFxPanes();
                SaveFxChainsFor(_detailItem?.FilePath ?? "");
            FxStatus((fx.Enabled ? "启用 " : "关闭 ") + fx.DisplayName + " → " + chain.Describe());
            RequestPreview();
        }));
        tools.Children.Add(TinyButton("×", "删除这个块", (_, _) =>
        {
            chain.Items.Remove(fx);
            RebuildFxPanes();
                SaveFxChainsFor(_detailItem?.FilePath ?? "");
            FxStatus("已删除 " + fx.DisplayName);
            RequestPreview();
        }));

        head.Children.Add(tools);
        root.Children.Add(head);

        // 拖动换序：只从标题栏抓起（序号/名称那一行），拖到别的卡片上松手即换位
        AttachFxDrag(card, head, chain, index);

        // ② 参数：均衡走"图形界面"，其余按 Params 动态生成
        if (fx is EqEffect eq)
        {
            root.Children.Add(BuildEqGraph(eq));
        }
        else if (fx is CompEffect comp)
        {
            root.Children.Add(BuildCompGraph(comp));
        }
        else if (fx is DriveEffect drive)
        {
            root.Children.Add(BuildDriveGraph(drive));
        }
        else if (fx is SpaceEffect space)
        {
            root.Children.Add(BuildSpaceGraph(space));
        }
        else if (fx is LegacyEffects.FilterEffect filter)
        {
            root.Children.Add(BuildFilterGraph(filter));
        }
        else if (fx.Params.Count > 0)
        {
            root.Children.Add(BuildParamArea(fx, fx.Params));
        }

        return card;
    }

    /// <summary>
    /// 均衡的图形界面：曲线 + 4 个可拖节点 + 低切/高切手柄，下面只留"斜率 / 输出 / 数值读数"。
    /// 拖动松手才重渲试听（Changed 事件），避免拖动时卡。
    /// </summary>
    private FrameworkElement BuildEqGraph(EqEffect eq)
    {
        var box = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };

        var canvas = new Controls.EqCanvas();
        canvas.Bind(eq, _detailItem?.SampleRate ?? 48000);
        canvas.Changed += () =>
        {
            SaveFxChainsFor(_detailItem?.FilePath ?? "");
            FxStatus($"均衡：低切 {eq.HpHz:0} · 低架 {eq.LowGainDb:+0;-0;0}dB@{eq.LowFreq:0} · " +
                     $"{eq.P1GainDb:+0;-0;0}dB@{eq.P1Freq:0} Q{eq.P1Q:0.0} · " +
                     $"{eq.P2GainDb:+0;-0;0}dB@{eq.P2Freq:0} Q{eq.P2Q:0.0} · 高架 {eq.HighGainDb:+0;-0;0}dB@{eq.HighFreq:0}");
            RequestPreview();
        };

        box.Children.Add(canvas);

        // 顶部一行说明
        var hint = new TextBlock
        {
            Text = "拖动圆点改频率/增益 · 滚轮改 Q · 右键把该段归零 · 左右竖线拖低切/高切",
            FontSize = Services.Typo.CardMeta,
            Margin = new Thickness(2, 4, 0, 2),
            TextWrapping = TextWrapping.Wrap
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
        box.Children.Add(hint);

        // 低切斜率 + 输出增益（这两项不适合画在曲线上）
        var row = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lab = new TextBlock
        {
            Text = "低切斜率", FontSize = Services.Typo.CardMeta, VerticalAlignment = VerticalAlignment.Center
        };
        lab.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        row.Children.Add(lab);

        var slope = new ComboBox { FontSize = Services.Typo.CardMeta, Height = 20, VerticalContentAlignment = VerticalAlignment.Center };
        slope.Items.Add("12 dB/oct");
        slope.Items.Add("24 dB/oct");
        slope.Items.Add("48 dB/oct");
        slope.SelectedIndex = Math.Clamp(eq.HpSlope, 0, 2);
        slope.SelectionChanged += (_, _) =>
        {
            eq.HpSlope = slope.SelectedIndex;
            canvas.InvalidateVisual();
            SaveFxChainsFor(_detailItem?.FilePath ?? "");
            RequestPreview();
        };
        Grid.SetColumn(slope, 1);
        row.Children.Add(slope);

        box.Children.Add(row);

        // 输出增益：仍用滑条（数值型）
        var outParam = eq.Params.FirstOrDefault(p => p.Key == "out");
        if (outParam is not null) box.Children.Add(BuildParamArea(eq, new[] { outParam }));

        return box;
    }
    private void FxDragApply_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        _store.DragAppliesExportChain = !_store.DragAppliesExportChain;
        _store.Save();
        UpdateDragApplyText();
    }

    private void UpdateDragApplyText()
    {
        if (FxDragApplyText is null) return;

        bool on = _store.DragAppliesExportChain;
        FxDragApplyText.Text = Services.Lang.T(on ? "拖出带效果：开" : "拖出带效果：关");
        if (FxDragApplyPill is not null)
            FxDragApplyPill.Style = (Style)FindResource(on ? "BtnPillOn" : "BtnPill");
        FxDragApplyText.SetResourceReference(TextBlock.ForegroundProperty, on ? "Accent" : "TextSecondary");
    }
    // ── 拖出去时带效果 ─────────────────────────────────────
    /// <summary>
    /// 把要被拖出去的文件列表，按"每条音效自己的导出链"渲染成临时文件。
    /// 没有链 / 开关关闭 / 渲染失败 → 原路径照原样返回，绝不阻断拖拽。
    /// </summary>
    private string[] PrepareDragPaths(string[] paths)
    {
        if ((!_store.DragAppliesExportChain && !_store.AutoTrimSilence) || paths.Length == 0) return paths;

        var result = new List<string>(paths.Length);
        var cacheDir = Path.Combine(Services.AppPaths.DataDir, "cache", "drag");
        int rendered = 0;
        int trimmedCount = 0;

        foreach (var path in paths)
        {
            string workPath = path;

            if (_store.DragAppliesExportChain)
            {
                try
                {
                    if (_store.FxChains.TryGetValue(path, out var json) && !string.IsNullOrWhiteSpace(json))
                    {
                        var payload = JsonSerializer.Deserialize<FxChainPayload>(json);
                        if (payload?.Export is not null)
                        {
                            var chain = EffectChain.FromRecipe(payload.Export);
                            if (chain.Items.Count > 0)
                            {
                                var sig = chain.Signature(48000);
                                var outPath = Path.Combine(cacheDir, SanitizeKey($"{Path.GetFileNameWithoutExtension(path)}_{sig}.wav"));

                                if (!File.Exists(outPath))
                                {
                                    Directory.CreateDirectory(cacheDir);
                                    FxRenderer.RenderToFile(path, chain, outPath);
                                }

                                workPath = outPath;
                                rendered++;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Services.Log.Warn("效果台", "拖出渲染失败，改用原文件：" + path, ex);
                }
            }

            if (_store.AutoTrimSilence)
            {
                try
                {
                    var (trimPath, trimmed) = SilenceTrimmer.TrimToCacheIfNeeded(
                        workPath,
                        cacheDir,
                        _store.AutoTrimThresholdDb,
                        displayName: Path.GetFileNameWithoutExtension(path));
                    if (trimmed)
                    {
                        workPath = trimPath;
                        trimmedCount++;
                    }
                }
                catch (Exception ex)
                {
                    Services.Log.Warn("去静音", "自动去静音失败，改用未裁切文件：" + workPath, ex);
                }
            }

            result.Add(workPath);
        }

        if (rendered > 0) FxStatus($"拖出：{rendered} 个已按各自效果链渲染（其余原样）");
        if (trimmedCount > 0)
        {
            ShowToast(rendered > 0
                ? $"已套用效果并去头尾静音（{trimmedCount} 个）"
                : $"已自动去头尾静音（{trimmedCount} 个，不改原档）");
        }
        return result.ToArray();
    }
    // ── 拖动换序（从标题栏抓起）────────────────────────────
    private EffectChain? _fxDragChain;
    private int _fxDragFrom = -1;
    private Panel? _fxDragPanel;
    private Border? _fxDragCard;
    private Grid? _fxDragHandle;
    private Point _fxDragStart;
    private bool _fxDragActive;
    private Border? _fxDropTarget;

    /// <summary>把拖动能力挂到卡片标题栏上（画布/旋钮/按钮都不会被误触）。</summary>
    private void AttachFxDrag(Border card, Grid head, EffectChain chain, int index)
    {
        head.Cursor = Cursors.SizeAll;
        head.ToolTip = "按住这一行拖动可以换顺序";

        head.PreviewMouseLeftButtonDown += (s, e) =>
        {
            _fxDragChain = chain;
            _fxDragFrom = index;
            _fxDragPanel = card.Parent as Panel;
            _fxDragCard = card;
            _fxDragHandle = head;
            _fxDragStart = e.GetPosition(this);
            _fxDragActive = false;
        };

        head.PreviewMouseMove += (s, e) =>
        {
            if (!ReferenceEquals(_fxDragHandle, head)) return;
            if (e.LeftButton != MouseButtonState.Pressed) return;

            var p = e.GetPosition(this);

            if (!_fxDragActive)
            {
                if (Math.Abs(p.Y - _fxDragStart.Y) < 5 && Math.Abs(p.X - _fxDragStart.X) < 5) return;
                _fxDragActive = true;

                // 先做影子快照，再压暗原卡片 —— 反了的话快照里是 35% 透明度的卡片，影子会发虚
                try { head.CaptureMouse(); } catch { }
                _fxGhost = new Controls.CardGhost(card, DragLayer);
                _fxGhost.Show(p);
                card.Opacity = 0.35;

                Services.Log.Info("拖拽", $"开始拖动 fx 卡片 from={_fxDragFrom} y={p.Y:0} 面板卡片数={_fxDragPanel?.Children.Count ?? -1}");
            }


            UpdateAdorner(p);
            HighlightDropTarget(p);
        };

        head.PreviewMouseLeftButtonUp += (s, e) =>
        {
            if (!ReferenceEquals(_fxDragHandle, head)) return;

            if (_fxDragActive) DropFxCard(e);
            EndFxDrag();
        };

        head.LostMouseCapture += (s, e) =>
        {
            if (ReferenceEquals(_fxDragHandle, head) && _fxDragActive) EndFxDrag();
        };
    }

    /// <summary>把鼠标下面的那张卡片描个边，告诉用户"放到这里"。</summary>
    private void HighlightDropTarget(Point windowPoint)
    {
        if (_fxDragPanel is null) return;

        Border? hit = null;
        var p = TranslateToPanel(windowPoint);

        foreach (var child in _fxDragPanel.Children)
        {
            if (child is not Border b || ReferenceEquals(b, _fxDragCard)) continue;

            var topLeft = b.TranslatePoint(new Point(0, 0), _fxDragPanel);
            var rect = new Rect(topLeft.X, topLeft.Y, b.ActualWidth, b.ActualHeight);

            if (rect.Contains(p)) { hit = b; break; }
        }

        if (ReferenceEquals(hit, _fxDropTarget)) return;

        if (_fxDropTarget is not null)
        {
            _fxDropTarget.SetResourceReference(Border.BorderBrushProperty, "CardBorder");
            _fxDropTarget.BorderThickness = new Thickness(1);
        }

        _fxDropTarget = hit;

        if (_fxDropTarget is not null)
        {
            _fxDropTarget.SetResourceReference(Border.BorderBrushProperty, "Accent");
            _fxDropTarget.BorderThickness = new Thickness(2);
        }
    }

    private Point TranslateToPanel(Point windowPoint)
    {
        try { return this.TranslatePoint(windowPoint, _fxDragPanel!); }
        catch { return windowPoint; }
    }

    private Controls.CardGhost? _fxGhost;

    /// <summary>影子卡片跟着鼠标走。</summary>
    private void UpdateAdorner(Point windowPoint) => _fxGhost?.Move(windowPoint);

    private void DropAdorner()
    {
        _fxGhost?.Dispose();
        _fxGhost = null;
    }
    private void EndFxDrag()
    {
        DropAdorner();

        if (_fxDropTarget is not null)
        {
            try
            {
                _fxDropTarget.SetResourceReference(Border.BorderBrushProperty, "CardBorder");
                _fxDropTarget.BorderThickness = new Thickness(1);
            }
            catch { }
            _fxDropTarget = null;
        }

        if (_fxDragHandle is not null)
        {
            try { _fxDragHandle.ReleaseMouseCapture(); } catch { }
            _fxDragHandle = null;
        }

        if (_fxDragCard is not null)
        {
            _fxDragCard.Opacity = 1.0;
            try { _fxDragCard.ReleaseMouseCapture(); } catch { }
        }

        _fxDragChain = null;
        _fxDragFrom = -1;
        _fxDragPanel = null;
        _fxDragCard = null;
        _fxDragActive = false;
    }

    /// <summary>松手：落在哪张卡片上，就和它换位置。</summary>
    private void DropFxCard(MouseButtonEventArgs e)
    {
        if (_fxDragChain is null || _fxDragPanel is null || _fxDragFrom < 0) return;

        var p = TranslateToPanel(e.GetPosition(this));

        int to = -1;
        for (int i = 0; i < _fxDragPanel.Children.Count; i++)
        {
            if (_fxDragPanel.Children[i] is not Border b) continue;

            var topLeft = b.TranslatePoint(new Point(0, 0), _fxDragPanel);
            var rect = new Rect(topLeft.X, topLeft.Y, b.ActualWidth, b.ActualHeight);

            if (rect.Contains(p)) { to = i; break; }
        }

        if (to < 0 || to == _fxDragFrom) return;

        MoveFxTo(_fxDragChain, _fxDragFrom, to);
    }

    private void MoveFxTo(EffectChain chain, int from, int to)
    {
        if (from < 0 || from >= chain.Items.Count) return;
        if (to < 0) to = 0;
        if (to >= chain.Items.Count) to = chain.Items.Count - 1;
        if (from == to) return;

        var item = chain.Items[from];
        chain.Items.RemoveAt(from);
        chain.Items.Insert(to, item);

        RebuildFxPanes();
        SaveFxChainsFor(_detailItem?.FilePath ?? "");
        FxStatus("顺序：" + chain.Describe());
        RequestPreview();
    }
    private FrameworkElement GraphShell(FrameworkElement canvas, string hint, Action changed)
    {
        var box = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        box.Children.Add(canvas);
        var hintText = new TextBlock
        {
            Text = hint,
            FontSize = Services.Typo.CardMeta,
            Margin = new Thickness(2, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        hintText.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
        box.Children.Add(hintText);
        _ = changed;
        return box;
    }

    private FrameworkElement BuildCompGraph(CompEffect comp)
    {
        var canvas = new Controls.CompCanvas();
        canvas.Bind(comp);
        canvas.Changed += () =>
        {
            SaveFxChainsFor(_detailItem?.FilePath ?? "");
            FxStatus($"压缩：阈值 {comp.ThreshDb:0.#} dB · 比率 {comp.Ratio:0.#}:1 · 补偿 {comp.MakeupDb:0.#} dB");
            RequestPreview();
        };

        var box = (StackPanel)GraphShell(canvas, "左右拖 = 阈值 · 上下拖 = 补偿 · 滚轮 = 比率", () => { });

        // 启动 / 释放 / 拐点：曲线表达不了时间，用旋钮
        var compExtras = comp.Params.Where(x => x.Key is "attack" or "release" or "knee").ToList();
        if (compExtras.Count > 0) box.Children.Add(BuildParamArea(comp, compExtras));

        return box;
    }

    private FrameworkElement BuildDriveGraph(DriveEffect drive)
    {
        var canvas = new Controls.DriveCanvas();
        canvas.Bind(drive);
        canvas.Changed += () =>
        {
            SaveFxChainsFor(_detailItem?.FilePath ?? "");
            FxStatus($"失真：驱动 {drive.DriveDb:0.#} dB · 干湿 {drive.MixPct:0}%");
            RequestPreview();
        };

        var box = (StackPanel)GraphShell(canvas, "上下拖 = 驱动（曲线越弯越脏）· 滚轮 = 干湿", () => { });

        var driveExtras = drive.Params.Where(p => p.Key is "mode" or "bits" or "out").ToList();
        if (driveExtras.Count > 0) box.Children.Add(BuildParamArea(drive, driveExtras));

        return box;
    }

    private FrameworkElement BuildFilterGraph(LegacyEffects.FilterEffect filter)
    {
        var canvas = new Controls.FilterCanvas();
        canvas.Bind(filter, _detailItem?.SampleRate ?? 48000);
        canvas.Changed += () =>
        {
            SaveFxChainsFor(_detailItem?.FilePath ?? "");
            FxStatus($"滤波：高通 {filter.HighPassHz:0} Hz · 低通 {filter.LowPassHz:0} Hz");
            RequestPreview();
        };

        return GraphShell(canvas, "左右拖两条竖线 = 高通 / 低通截止（右键关掉最近那条）", () => { });
    }
    private FrameworkElement BuildSpaceGraph(SpaceEffect space)
    {
        var canvas = new Controls.SpaceCanvas();
        canvas.Bind(space);
        canvas.Changed += () =>
        {
            SaveFxChainsFor(_detailItem?.FilePath ?? "");
            FxStatus($"空间：{space.Dist:0.#} m · 干声 {Controls.SpaceCanvas.DryGain(space.Dist) * 100:0}%");
            RequestPreview();
        };

        var box = (StackPanel)GraphShell(canvas, "横向拖 = 距离（实线=干声占比，虚线=低通截止）", () => { });

        var spaceExtras = space.Params.Where(p => p.Key is "env" or "mix" or "predelay" or "damp").ToList();
        if (spaceExtras.Count > 0) box.Children.Add(BuildParamArea(space, spaceExtras));

        return box;
    }
    /// <summary>参数区：数值类做成旋钮（WrapPanel 三列），开关/下拉保持整行。</summary>
    private FrameworkElement BuildParamArea(IEffect fx, IEnumerable<EffectParam> ps)
    {
        var box = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };

        var numerics = ps.Where(p => p.Kind is ParamKind.Float or ParamKind.Int).ToList();
        var others = ps.Where(p => p.Kind is ParamKind.Bool or ParamKind.Choice).ToList();

        foreach (var p in others) box.Children.Add(BuildParamRow(fx, p));   // 只剩开关/下拉走整行

        if (numerics.Count > 0)
        {
            var wrap = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            foreach (var p in numerics) wrap.Children.Add(BuildKnobCell(fx, p));
            box.Children.Add(wrap);
        }

        return box;
    }

    /// <summary>一个旋钮 + 它的标签在旋钮内部绘制；这里只负责把值写回效果块。</summary>
    private FrameworkElement BuildKnobCell(IEffect fx, EffectParam p)
    {
        double current = fx.Save().P.TryGetValue(p.Key, out var raw) ? p.Parse(raw) : p.Default;

        var knob = new Controls.Knob
        {
            Minimum = p.Min,
            Maximum = p.Max,
            Step = p.Step,
            Default = p.Default,
            LogScale = p.LogScale,
            Label = Services.Lang.T(p.Label),
            Text = FmtValue(current, p),
            Value = Math.Clamp(current, p.Min, p.Max),
            Margin = new Thickness(0, 0, 6, 6),
            ToolTip = string.IsNullOrEmpty(p.Tooltip) ? null : Services.Lang.T(p.Tooltip),
            // 音高块开了「整半音」时，旋钮只能走整数（拖动中途就吸附）
            IntegerOnly = p.Key == "semitones" && fx is LegacyEffects.PitchEffect pe && pe.IntOnly
        };

        knob.LiveChanged = v =>
        {
            knob.Text = FmtValue(v, p);
            knob.InvalidateVisual();
            SetParam(fx, p, v, quiet: true);
        };

        knob.Committed = v =>
        {
            knob.Text = FmtValue(v, p);
            knob.InvalidateVisual();
            SetParam(fx, p, v);
        };

        return knob;
    }
    private Border TinyButton(string text, string tip, MouseButtonEventHandler onClick)
    {
        var bt = new TextBlock
        {
            Text = text,
            FontSize = Services.Typo.CardMeta,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        bt.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");

        var b = new Border
        {
            Height = 18,
            MinWidth = 18,
            Padding = new Thickness(5, 0, 5, 0),
            Margin = new Thickness(3, 0, 0, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            ToolTip = tip,
            Child = bt
        };
        b.SetResourceReference(Border.BackgroundProperty, "SearchBg");
        b.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");

        b.MouseLeftButtonDown += (s, e) => { e.Handled = true; onClick(s, e); };
        return b;
    }

    private FrameworkElement BuildParamRow(IEffect fx, EffectParam p)
    {
        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = p.Label,
            FontSize = Services.Typo.CardMeta,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = p.Tooltip
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        row.Children.Add(label);

        var value = fx.Save().P.TryGetValue(p.Key, out var raw) ? p.Parse(raw) : p.Default;

        switch (p.Kind)
        {
            case ParamKind.Bool:
            {
                var btxt = new TextBlock
                {
                    Text = value > 0.5 ? "开" : "关", FontSize = Services.Typo.CardMeta,
                    HorizontalAlignment = HorizontalAlignment.Center,   // owner：字要居中
                    VerticalAlignment = VerticalAlignment.Center
                };
                btxt.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");

                var b = new Border
                {
                    Height = 18, MinWidth = 40, Padding = new Thickness(6, 0, 6, 0),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    Cursor = Cursors.Hand,
                    Child = btxt
                };
                b.SetResourceReference(Border.BackgroundProperty, value > 0.5 ? "AccentSoft" : "SearchBg");
                b.SetResourceReference(Border.BorderBrushProperty, value > 0.5 ? "Accent" : "PanelBorder");

                b.MouseLeftButtonDown += (_, e) =>
                {
                    e.Handled = true;
                    SetParam(fx, p, value > 0.5 ? 0 : 1);
                };

                Grid.SetColumn(b, 1);
                row.Children.Add(b);
                break;
            }
            case ParamKind.Choice:
            {
                var cb = new ComboBox { FontSize = Services.Typo.CardMeta, Height = 20, VerticalContentAlignment = VerticalAlignment.Center };
                if (p.Choices is not null) foreach (var c in p.Choices) cb.Items.Add(c);
                cb.SelectedIndex = (int)Math.Clamp(value, 0, Math.Max(0, (p.Choices?.Length ?? 1) - 1));
                cb.SelectionChanged += (_, _) => { if (cb.SelectedIndex >= 0) SetParam(fx, p, cb.SelectedIndex); };
                Grid.SetColumn(cb, 1);
                Grid.SetColumnSpan(cb, 2);
                row.Children.Add(cb);
                break;
            }
            default:
            {
                var slider = new Slider
                {
                    Minimum = p.Min, Maximum = p.Max, Value = Math.Clamp(value, p.Min, p.Max),
                    Height = 16, VerticalAlignment = VerticalAlignment.Center,
                    IsSnapToTickEnabled = p.Step > 0,
                    TickFrequency = p.Step > 0 ? p.Step : 0.0001,
                    SmallChange = p.Step > 0 ? p.Step : (p.Max - p.Min) / 100.0,
                    LargeChange = (p.Max - p.Min) / 10.0
                };

                var txt = new TextBlock
                {
                    Text = FmtValue(value, p),
                    FontSize = Services.Typo.CardMeta,
                    MinWidth = 48,
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                txt.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");

                bool sliderDirty = false;
                slider.ValueChanged += (_, e) =>
                {
                    double v = p.Step > 0 ? Math.Round(e.NewValue / p.Step) * p.Step : e.NewValue;
                    v = Math.Clamp(v, p.Min, p.Max);
                    txt.Text = FmtValue(v, p);
                    sliderDirty = true;
                    SetParam(fx, p, v, quiet: true);
                };

                slider.PreviewMouseLeftButtonUp += (_, _) => { if (sliderDirty) { sliderDirty = false; SetParam(fx, p, slider.Value); } };
                slider.LostMouseCapture += (_, _) => { if (sliderDirty) { sliderDirty = false; SetParam(fx, p, slider.Value); } };

                Grid.SetColumn(slider, 1);
                row.Children.Add(slider);

                Grid.SetColumn(txt, 2);
                row.Children.Add(txt);
                break;
            }
        }

        return row;
    }

    private static string FmtValue(double v, EffectParam p)
    {
        string s = p.Step >= 1 ? v.ToString("0") : v.ToString("0.##");
        return string.IsNullOrEmpty(p.Unit) ? s : s + " " + p.Unit;
    }

    /// <summary>写参数到效果块；quiet=true 时不立刻重渲（拖动中），松手再渲。</summary>
    private void SetParam(IEffect fx, EffectParam p, double value, bool quiet = false)
    {
        var save = fx.Save();
        save.P[p.Key] = p.Kind == ParamKind.Bool
            ? (value > 0.5 ? "1" : "0")
            : (p.Kind == ParamKind.Choice ? ((int)value).ToString() : value.ToString("0.###"));
        fx.Load(save);

        if (!quiet)
        {
            FxStatus($"{fx.DisplayName} · {p.Label} = {FmtValue(value, p)}");
            SaveFxChainsFor(_detailItem?.FilePath ?? "");
            RequestPreview();

            // 下拉/开关改完要重建卡片：旋钮数值、曲线上的文字都是生成时的快照，
            // 不重建的话界面看不出变化（owner 反馈：切"环境"后红框里一点没变）
            Dispatcher.BeginInvoke(new Action(() =>
            {
                RebuildFxPanes();
                UpdateLayout();       // 立刻排一次版：否则曲线上的文字可能还是旧的
            }), System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    // ── A/B ────────────────────────────────────────────────
    private void FxStoreA_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _fxA = _fxExport.Clone();
        FxStatus("已存为 A：" + _fxA.Describe());
        UpdateAbText();
    }

    private void FxStoreB_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _fxB = _fxExport.Clone();
        FxStatus("已存为 B：" + _fxB.Describe());
        UpdateAbText();
    }

    private void FxSwapAB_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        if (_fxA is null && _fxB is null) { FxStatus("先各自存一次 A 和 B"); return; }

        _fxShowingB = !_fxShowingB;
        var target = _fxShowingB ? _fxB : _fxA;

        if (target is null) { FxStatus("这一侧还没存过"); return; }

        _fxExport = target.Clone();
        RebuildFxPanes();
        UpdateAbText();
        FxStatus("当前：" + (_fxShowingB ? "B" : "A") + " → " + _fxExport.Describe());
        RequestPreview();
    }

    /// <summary>右键 A/B 药丸：清除 A / 清除 B / 都清（owner：存了没法删）</summary>
    private void FxSlotsMenu_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;

        var menu = new ContextMenu();

        var clearA = new MenuItem { Header = _fxA is null ? "清除 A（空）" : "清除 A", IsEnabled = _fxA is not null };
        clearA.Click += (_, _) => { _fxA = null; _fxShowingB = false; UpdateAbText(); FxStatus("已清除 A 快照"); SaveFxChainsFor(_detailItem?.FilePath ?? ""); };

        var clearB = new MenuItem { Header = _fxB is null ? "清除 B（空）" : "清除 B", IsEnabled = _fxB is not null };
        clearB.Click += (_, _) => { _fxB = null; _fxShowingB = false; UpdateAbText(); FxStatus("已清除 B 快照"); SaveFxChainsFor(_detailItem?.FilePath ?? ""); };

        var clearAll = new MenuItem { Header = "两个都清除", IsEnabled = _fxA is not null || _fxB is not null };
        clearAll.Click += (_, _) =>
        {
            _fxA = null; _fxB = null; _fxShowingB = false;
            UpdateAbText();
            FxStatus("A / B 快照都清除了（当前链不变）");
            SaveFxChainsFor(_detailItem?.FilePath ?? "");
        };

        menu.Items.Add(clearA);
        menu.Items.Add(clearB);
        menu.Items.Add(new Separator());
        menu.Items.Add(clearAll);

        menu.PlacementTarget = sender as FrameworkElement;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }
    private void UpdateAbText()
    {
        if (FxABText is null) return;

        string a = _fxA?.Describe() is { Length: > 0 } da ? Services.Lang.T(da) : Services.Lang.T("空");
        string b = _fxB?.Describe() is { Length: > 0 } db ? Services.Lang.T(db) : Services.Lang.T("空");
        FxABText.Text = (_fxShowingB ? "B" : "A") + " " + Services.Lang.T("对比");
        FxABText.ToolTip = "A：" + a + "\nB：" + b + "\n" + Services.Lang.T("（右键可以清除 A / B）");

        if (FxStoreAText is not null) FxStoreAText.Text = _fxA is null ? Services.Lang.T("存为 A") : "A ✓";
        if (FxStoreBText is not null) FxStoreBText.Text = _fxB is null ? Services.Lang.T("存为 B") : "B ✓";
        if (FxStoreABtn is not null) FxStoreABtn.Tag = (_fxA is not null && !_fxShowingB) ? "on" : "off";
        if (FxStoreBBtn is not null) FxStoreBBtn.Tag = (_fxB is not null && _fxShowingB) ? "on" : "off";
    }

    // ── 试听 / 导出 ────────────────────────────────────────
    private void FxPreview_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        RequestPreview(force: true);
    }

    private System.Windows.Threading.DispatcherTimer? _fxDebounce;

    private void RequestPreview(bool force = false)
    {
        if (_detailItem is null) return;
        if (!force && _detailTab != "fx") return;

        _fxDebounce ??= new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };

        _fxDebounce.Stop();
        _fxDebounce.Tick -= FxDebounce_Tick;
        _fxDebounce.Tick += FxDebounce_Tick;
        _fxDebounce.Start();
    }

    private void FxDebounce_Tick(object? sender, EventArgs e)
    {
        _fxDebounce?.Stop();
        RenderPreviewNow();
    }

    private void RenderPreviewNow()
    {
        if (_detailItem is null) return;

        var path = _detailItem.FilePath;
        if (!File.Exists(path)) { FxStatus("文件不在了：" + path); return; }

        try
        {
            double seconds = Math.Max(1, _store.FxPreviewSeconds);

            // 导出链先跑，再叠监听链（监听链只影响试听）
            var buf = FxRenderer.Load(path, seconds);
            _fxExport.ResetAll();
            buf = _fxExport.Process(buf);

            _fxMonitor.ResetAll();
            var monitorOnly = _fxMonitor.Items.Where(x => x.Enabled).ToList();
            if (monitorOnly.Count > 0)
            {
                var tmp = new EffectChain();
                tmp.Items.AddRange(monitorOnly);
                buf = tmp.Process(buf);
            }

            // 先停播再写缓存：否则同名文件被播放器占着，写到的是旧内容（历史上踩过这个坑）
            if (_audio.IsPlaying) _audio.Stop(0);

            var cacheDir = Path.Combine(Services.AppPaths.DataDir, "cache", "fx");
            var key = $"{Path.GetFileNameWithoutExtension(path)}_{_fxExport.Signature(buf.SampleRate)}";
            var wav = FxRenderer.WriteCache(buf, cacheDir, SanitizeKey(key));

            var (peak, _) = FxRenderer.Measure(buf);   // 电平表已搬到播放条，这里只留峰值写状态行


            _audio.Play(wav, loop: false);

            Services.Log.Info("效果台", $"试听 {Path.GetFileName(path)}：链={_fxExport.Describe()} · 峰值 {peak:0.0} dBFS · {buf.Frames} 帧");

            FxStatus($"试听：{_fxExport.Describe()}（前 {seconds:0.#}s · 峰值 {peak:0.0} dBFS）");
        }
        catch (Exception ex)
        {
            FxStatus("试听失败：" + ex.Message);
            Services.Log.Warn("效果台", "试听失败", ex);
        }
    }

    private void FxExport_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        if (_detailItem is null) { FxStatus("先选一条音效"); return; }
        if (_fxExport.Items.Count == 0) { FxStatus("导出链是空的，导出的就是原文件"); }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出处理后的文件",
            FileName = Path.GetFileNameWithoutExtension(_detailItem.FilePath) + "_fx.wav",
            Filter = "WAV 音频|*.wav",
            InitialDirectory = Path.GetDirectoryName(_detailItem.FilePath) ?? ""
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            var target = FxRenderer.RenderToFile(_detailItem.FilePath, _fxExport, dlg.FileName);
            FxStatus($"已导出：{Path.GetFileName(dlg.FileName)}（峰值 {target.PeakDb:0.0} dBFS · 用时 {target.Ms:0} ms）");
            ShowToast("已导出：" + Path.GetFileName(dlg.FileName));
            Services.Log.Info("效果台", $"导出 {dlg.FileName}，链={_fxExport.Describe()}，峰值={target.PeakDb:0.0} dBFS，{target.Ms:0} ms");
        }
        catch (Exception ex)
        {
            FxStatus("导出失败：" + ex.Message);
            Services.Log.Warn("效果台", "导出失败", ex);
        }
    }

    // ── 原常駐頻譜與底欄電平表已由底部大波形取代，相關輔助清理為空操作 ──
    private static string SanitizeKey(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Length > 120 ? s[..120] : s;
    }

    private void FxStatus(string text, bool isError = false)
    {
        if (FxStatusText is null) return;
        bool err = isError || text.Contains("失败") || text.Contains("失敗") || text.Contains("不在了") || text.Contains("不存在");
        FxStatusText.Text = Services.Lang.T(text);
        FxStatusText.SetResourceReference(TextBlock.ForegroundProperty, err ? "Danger" : "TextTertiary");
    }

    // ── 每文件链的持久化（store.json 里的字典）────────────────
    private void SaveFxChainsFor(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            if (_fxExport.Items.Count == 0 && _fxMonitor.Items.Count == 0 && _fxA is null && _fxB is null)
            {
                if (_store.FxChains.Remove(path)) _store.SaveDebounced();
                return;
            }

            var payload = new FxChainPayload
            {
                Export = _fxExport.ToRecipe("导出链", "export"),
                Monitor = _fxMonitor.ToRecipe("监听链", "monitor"),
                A = _fxA?.ToRecipe("A", "export"),
                B = _fxB?.ToRecipe("B", "export")
            };

            _store.FxChains[path] = JsonSerializer.Serialize(payload);
            _store.SaveDebounced();
        }
        catch (Exception ex) { Services.Log.Warn("效果台", "保存链失败", ex); }
    }

    private void LoadFxChainsFor(string path)
    {
        _fxCurrentPath = path;

        if (string.IsNullOrWhiteSpace(path) || !_store.FxChains.TryGetValue(path, out var json) ||
            string.IsNullOrWhiteSpace(json))
        {
            _fxExport = new EffectChain { Name = "导出链" };
            _fxMonitor = new EffectChain { Name = "监听链" };
            _fxA = null;
            _fxB = null;
            _fxShowingB = false;
            UpdateAbText();
            RebuildFxPanes();
            return;
        }

        try
        {
            var payload = JsonSerializer.Deserialize<FxChainPayload>(json);
            if (payload is null) return;

            _fxExport = payload.Export is null ? new EffectChain { Name = "导出链" } : EffectChain.FromRecipe(payload.Export);
            _fxMonitor = payload.Monitor is null ? new EffectChain { Name = "监听链" } : EffectChain.FromRecipe(payload.Monitor);
            _fxA = payload.A is null ? null : EffectChain.FromRecipe(payload.A);
            _fxB = payload.B is null ? null : EffectChain.FromRecipe(payload.B);
            UpdateAbText();          // 载入后把「A ✓ / B ✓」也刷成实际状态

            RebuildFxPanes();
            FxStatus("已恢复这条音效的效果链：" + _fxExport.Describe());
        }
        catch (Exception ex) { Services.Log.Warn("效果台", "恢复链失败", ex); }
    }

    private sealed class FxChainPayload
    {
        public EffectRecipe? Export { get; set; }
        public EffectRecipe? Monitor { get; set; }
        public EffectRecipe? A { get; set; }
        public EffectRecipe? B { get; set; }
    }
}
