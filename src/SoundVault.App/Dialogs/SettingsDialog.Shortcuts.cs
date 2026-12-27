using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SoundVault.App.Services;

namespace SoundVault.App.Dialogs;

/// <summary>
/// 設定頁「快捷鍵」分頁：列出全部 32 項視窗內快捷鍵（一律主鍵 + 副鍵雙槽位並列），
/// 支援搜尋過濾、即時按鍵錄製、衝突提示與堅持修改覆蓋原鍵、單項與全部重設，以及完整繁體中文化。
/// </summary>
public partial class SettingsDialog
{
    private Dictionary<string, string[]> _shortcutDraft = new(StringComparer.OrdinalIgnoreCase);
    private bool _shortcutRecording;
    private string? _recActionId;
    private int _recSlotIndex;
    private Border? _recBorder;
    private TextBlock? _recText;

    public Dictionary<string, string[]> CustomShortcuts2 => ShortcutRegistry.ExtractCustomDiff(_shortcutDraft);

    private void InitShortcutsPage(Store store)
    {
        _shortcutDraft = ShortcutRegistry.BuildEffectiveMap(store.CustomShortcuts);
    }

    private void ShortcutFilter_Changed(object sender, TextChangedEventArgs e)
    {
        if (_shortcutRecording) CancelShortcutRecording();
        RefreshShortcutsPage();
    }

    private void ShortcutResetAll_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_shortcutRecording) CancelShortcutRecording();
        if (!MessageDialog.Confirm(
                this,
                Lang.T("恢复默认快捷键"),
                Lang.T("确定将所有快捷键恢复为默认值吗？"),
                yesText: Lang.T("恢复默认"),
                noText: Lang.T("取消")))
            return;

        _shortcutDraft = ShortcutRegistry.BuildEffectiveMap(null);
        RefreshShortcutsPage();
    }

    private void RefreshShortcutsPage()
    {
        if (ShortcutsHost is null) return;
        ShortcutsHost.Children.Clear();

        string filter = (ShortcutFilterBox?.Text ?? "").Trim();

        // 視窗內分組卡片
        var groups = new[]
        {
            ShortcutRegistry.GroupNav,
            ShortcutRegistry.GroupPlay,
            ShortcutRegistry.GroupAction,
            ShortcutRegistry.GroupRating
        };

        foreach (var groupName in groups)
        {
            var defs = ShortcutRegistry.All
                .Where(d => d.Group == groupName)
                .Where(d =>
                {
                    if (string.IsNullOrEmpty(filter)) return true;
                    var slots = _shortcutDraft.TryGetValue(d.Id, out var s) ? s : d.DefaultKeys;
                    var keyText = string.Join(" ", slots.Select(x => Lang.T(ShortcutRegistry.FormatSerializedDisplay(x))));
                    return MatchesShortcutFilter(filter, groupName, d.Label, d.Description, keyText) ||
                           MatchesShortcutFilter(filter, Lang.T(groupName), Lang.T(d.Label), Lang.T(d.Description), keyText);
                })
                .ToList();

            if (defs.Count == 0) continue;

            var card = CreateShortcutGroupCard(Lang.T(groupName), showSlotHeaders: true);
            var panel = (StackPanel)card.Child;
            for (int i = 0; i < defs.Count; i++)
            {
                if (i > 0) panel.Children.Add(BuildRowDivider());
                panel.Children.Add(BuildShortcutRow(defs[i]));
            }
            ShortcutsHost.Children.Add(card);
        }

        if (ShortcutsHost.Children.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = Lang.T("没有匹配的快捷键。"),
                Foreground = R("TextTertiary"),
                Margin = new Thickness(8, 8, 8, 8)
            };
            empty.SetResourceReference(TextBlock.FontSizeProperty, "FontSide");
            ShortcutsHost.Children.Add(empty);
        }

        Lang.ApplyTo(PageShortcuts);
    }

    private static bool MatchesShortcutFilter(string filter, string group, string label, string desc, string keys)
    {
        if (string.IsNullOrEmpty(filter)) return true;
        return group.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               label.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               desc.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               keys.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private Border CreateShortcutGroupCard(string title, bool showSlotHeaders)
    {
        var panel = new StackPanel();
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleBlock = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center };
        titleBlock.Style = (Style)FindResource("CardTitle");
        Grid.SetColumn(titleBlock, 0);
        head.Children.Add(titleBlock);

        if (showSlotHeaders)
        {
            var hdrRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var h1 = new TextBlock
            {
                Text = Lang.T("主键"),
                Width = 84,
                TextAlignment = TextAlignment.Center,
                Foreground = R("TextTertiary"),
                Margin = new Thickness(0, 0, 8, 0)
            };
            h1.SetResourceReference(TextBlock.FontSizeProperty, "FontCardMeta");

            var h2 = new TextBlock
            {
                Text = Lang.T("副键"),
                Width = 84,
                TextAlignment = TextAlignment.Center,
                Foreground = R("TextTertiary"),
                Margin = new Thickness(0, 0, 8, 0)
            };
            h2.SetResourceReference(TextBlock.FontSizeProperty, "FontCardMeta");

            var hReset = new Border { Width = 28 };
            hdrRight.Children.Add(h1);
            hdrRight.Children.Add(h2);
            hdrRight.Children.Add(hReset);
            Grid.SetColumn(hdrRight, 1);
            head.Children.Add(hdrRight);
        }

        panel.Children.Add(head);

        var card = new Border { Child = panel };
        card.Style = (Style)FindResource("Card");
        return card;
    }

    private Border BuildRowDivider() => new()
    {
        Height = 1,
        Background = R("Divider"),
        Opacity = 0.5,
        Margin = new Thickness(0, 8, 0, 8)
    };

    private Grid BuildShortcutRow(ShortcutDef def)
    {
        var slots = _shortcutDraft.TryGetValue(def.Id, out var s) ? s : def.DefaultKeys;
        bool isDefault = ShortcutRegistry.IsActionDefault(_shortcutDraft, def.Id);

        var grid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        var lbl = new TextBlock { Text = Lang.T(def.Label), Foreground = R("TextPrimary") };
        lbl.SetResourceReference(TextBlock.FontSizeProperty, "FontSide");
        var desc = new TextBlock { Text = Lang.T(def.Description), Foreground = R("TextTertiary"), TextTrimming = TextTrimming.CharacterEllipsis };
        desc.SetResourceReference(TextBlock.FontSizeProperty, "FontCardMeta");
        left.Children.Add(lbl);
        left.Children.Add(desc);
        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < def.DefaultKeys.Length; i++)
        {
            int slotIdx = i;
            string raw = i < slots.Length ? slots[i] : "";
            string disp = string.IsNullOrWhiteSpace(raw) ? Lang.T("未设置") : ShortcutRegistry.FormatSerializedDisplay(raw);
            bool slotModified = !string.Equals(raw, def.DefaultKeys[i], StringComparison.OrdinalIgnoreCase);

            var keyText = new TextBlock
            {
                Text = disp,
                Foreground = string.IsNullOrWhiteSpace(raw) ? R("TextTertiary") : (slotModified ? R("Accent") : R("TextPrimary")),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            keyText.SetResourceReference(TextBlock.FontSizeProperty, "FontDetailSmall");

            var btn = new Border
            {
                Width = 84,
                Height = 28,
                Padding = new Thickness(8, 0, 8, 0),
                Margin = new Thickness(0, 0, 8, 0),
                BorderThickness = new Thickness(1),
                BorderBrush = slotModified ? R("Accent") : R("PanelBorder"),
                Background = slotModified ? R("AccentSoft") : R("SearchBg"),
                Cursor = Cursors.Hand,
                ToolTip = Lang.T(slotIdx == 0
                    ? "主键（左键录制，右键清除/设为 Esc）"
                    : "副键（左键录制，右键清除/设为 Esc）"),
                Child = keyText
            };
            btn.SetResourceReference(Border.CornerRadiusProperty, "R8");

            btn.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                BeginShortcutRecording(def.Id, slotIdx, btn, keyText);
            };
            btn.MouseRightButtonDown += (_, e) =>
            {
                e.Handled = true;
                if (_shortcutRecording) CancelShortcutRecording();
                ShowSlotContextMenu(btn, def, slotIdx);
            };

            right.Children.Add(btn);
        }

        var resetBtn = BuildMiniResetButton(!isDefault, Lang.T("恢复此项默认"), () =>
        {
            if (_shortcutRecording) CancelShortcutRecording();
            ResetActionToDefaultWithConflictCheck(def);
        });
        right.Children.Add(resetBtn);

        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }

    private Border BuildMiniResetButton(bool enabled, string tip, Action onClick)
    {
        var icon = new TextBlock
        {
            Text = "↺",
            Foreground = R("TextSecondary"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(TextBlock.FontSizeProperty, "FontSide");

        var btn = new Border
        {
            Width = 28,
            Height = 28,
            BorderThickness = new Thickness(1),
            BorderBrush = R("PanelBorder"),
            Background = Brushes.Transparent,
            Cursor = enabled ? Cursors.Hand : Cursors.Arrow,
            IsEnabled = enabled,
            Opacity = enabled ? 1.0 : 0.35,
            ToolTip = tip,
            Child = icon
        };
        btn.SetResourceReference(Border.CornerRadiusProperty, "R8");
        btn.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (!enabled) return;
            onClick();
        };
        return btn;
    }

    private void ShowSlotContextMenu(FrameworkElement target, ShortcutDef def, int slotIdx)
    {
        var menu = new ContextMenu();

        var setEsc = new MenuItem { Header = Lang.T("设为 Esc") };
        setEsc.Click += (_, _) => TryCommitShortcut(def.Id, slotIdx, new ShortcutStroke(Key.Escape, ModifierKeys.None));
        menu.Items.Add(setEsc);

        var clear = new MenuItem { Header = Lang.T("清除此键位") };
        clear.Click += (_, _) =>
        {
            ShortcutRegistry.ApplyStroke(_shortcutDraft, def.Id, slotIdx, null, clearConflicts: false);
            RefreshShortcutsPage();
        };
        menu.Items.Add(clear);

        menu.Items.Add(new Separator());

        string defaultDisp = string.IsNullOrWhiteSpace(def.DefaultKeys[slotIdx])
            ? Lang.T("未设置")
            : ShortcutRegistry.FormatSerializedDisplay(def.DefaultKeys[slotIdx]);
        var reset = new MenuItem { Header = $"{Lang.T("恢复此项默认")}（{defaultDisp}）" };
        reset.Click += (_, _) =>
        {
            if (ShortcutRegistry.TryParseStroke(def.DefaultKeys[slotIdx], out var st))
                TryCommitShortcut(def.Id, slotIdx, st);
            else
            {
                ShortcutRegistry.ApplyStroke(_shortcutDraft, def.Id, slotIdx, null, clearConflicts: false);
                RefreshShortcutsPage();
            }
        };
        menu.Items.Add(reset);

        menu.PlacementTarget = target;
        menu.IsOpen = true;
    }

    private void BeginShortcutRecording(string actionId, int slotIndex, Border border, TextBlock text)
    {
        if (_shortcutRecording) CancelShortcutRecording();

        _shortcutRecording = true;
        _recActionId = actionId;
        _recSlotIndex = slotIndex;
        _recBorder = border;
        _recText = text;

        border.BorderBrush = R("Accent");
        border.Background = R("AccentSoft");
        text.Foreground = R("Accent");
        text.Text = Lang.T("按键…(Esc取消)");

        PreviewKeyDown += CaptureShortcutKey;
        Focus();
    }

    private void CancelShortcutRecording()
    {
        if (!_shortcutRecording) return;
        _shortcutRecording = false;
        PreviewKeyDown -= CaptureShortcutKey;
        _recActionId = null;
        _recBorder = null;
        _recText = null;
        RefreshShortcutsPage();
    }

    private void CaptureShortcutKey(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        var key = ShortcutRegistry.NormalizeEffectiveKey(e.Key, e.SystemKey, e.ImeProcessedKey);
        var mods = ShortcutRegistry.NormalizeModifiers(Keyboard.Modifiers);

        if (key == Key.Escape && mods == ModifierKeys.None)
        {
            CancelShortcutRecording();
            return;
        }
        if (ShortcutRegistry.IsPureModifierKey(key)) return;

        var actionId = _recActionId;
        int slotIdx = _recSlotIndex;
        _shortcutRecording = false;
        PreviewKeyDown -= CaptureShortcutKey;
        _recActionId = null;
        _recBorder = null;
        _recText = null;

        if (string.IsNullOrEmpty(actionId))
        {
            RefreshShortcutsPage();
            return;
        }

        TryCommitShortcut(actionId, slotIdx, new ShortcutStroke(key, mods));
    }

    private void ResetActionToDefaultWithConflictCheck(ShortcutDef def)
    {
        var pending = new List<(int SlotIdx, ShortcutStroke Stroke, IReadOnlyList<ShortcutConflict> Conflicts)>();
        var allConflicts = new List<ShortcutConflict>();
        var displayKeys = new List<string>();

        for (int i = 0; i < def.DefaultKeys.Length; i++)
        {
            if (!ShortcutRegistry.TryParseStroke(def.DefaultKeys[i], out var stroke)) continue;
            var conflicts = ShortcutRegistry.FindConflicts(_shortcutDraft, def.Id, i, stroke);
            pending.Add((i, stroke, conflicts));
            if (conflicts.Count > 0)
            {
                displayKeys.Add(ShortcutRegistry.FormatStrokeDisplay(stroke));
                allConflicts.AddRange(conflicts);
            }
        }

        if (allConflicts.Count > 0)
        {
            string label = string.Join(" / ", displayKeys.Distinct(StringComparer.OrdinalIgnoreCase));
            if (!ConfirmOverwriteConflicts(label, allConflicts))
            {
                RefreshShortcutsPage();
                return;
            }
        }

        // 先清除舊有空預設槽位，再逐一寫入預設鍵並清掉衝突對象
        _shortcutDraft[def.Id] = new string[def.DefaultKeys.Length];
        foreach (var (slotIdx, stroke, conflicts) in pending)
        {
            ShortcutRegistry.ApplyStroke(_shortcutDraft, def.Id, slotIdx, stroke, clearConflicts: allConflicts.Count > 0);
        }
        RefreshShortcutsPage();
    }

    private void TryCommitShortcut(string actionId, int slotIdx, ShortcutStroke stroke)
    {
        var conflicts = ShortcutRegistry.FindConflicts(_shortcutDraft, actionId, slotIdx, stroke);
        if (conflicts.Count > 0)
        {
            if (!ConfirmOverwriteConflicts(ShortcutRegistry.FormatStrokeDisplay(stroke), conflicts))
            {
                RefreshShortcutsPage();
                return;
            }

            ShortcutRegistry.ApplyStroke(_shortcutDraft, actionId, slotIdx, stroke, clearConflicts: true);
        }
        else
        {
            ShortcutRegistry.ApplyStroke(_shortcutDraft, actionId, slotIdx, stroke, clearConflicts: false);
        }

        RefreshShortcutsPage();
    }

    private bool ConfirmOverwriteConflicts(string displayKey, IReadOnlyList<ShortcutConflict> conflicts)
    {
        var lines = conflicts.Select(c =>
        {
            string slotDesc = c.TotalSlots > 1 ? Lang.T(c.SlotIndex == 0 ? "（主键）" : "（副键）") : "";
            return $"• {Lang.T(c.ActionLabel)}{slotDesc}";
        });
        string body =
            $"{Lang.T("快捷键")}「{displayKey}」{Lang.T("已被以下功能使用：")}\n\n" +
            string.Join("\n", lines) +
            $"\n\n{Lang.T("是否仍坚持修改？")}\n{Lang.T("（坚持修改将清除原功能的该快捷键，避免操作冲突。）")}";

        return MessageDialog.Confirm(this, Lang.T("快捷键冲突"), body, yesText: Lang.T("坚持修改"), noText: Lang.T("取消"));
    }
}
