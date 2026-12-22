using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;

namespace SoundVault.App.Services;

/// <summary>全部可自訂快捷鍵的動作 ID 常數。</summary>
public static class ShortcutActionId
{
    public const string GlobalQuickWindow = "__global__";

    // 導覽與視窗（前 6 項為雙槽位：主鍵 + 副鍵）
    public const string NavUp = "nav.up";
    public const string NavDown = "nav.down";
    public const string NavLeft = "nav.left";
    public const string NavRight = "nav.right";
    public const string FocusLeftZone = "nav.focus_left";
    public const string FocusRightZone = "nav.focus_right";
    public const string HistoryBack = "nav.history_back";
    public const string HistoryForward = "nav.history_forward";
    public const string ToggleSidebar = "win.toggle_sidebar";
    public const string ToggleDetail = "win.toggle_detail";
    public const string NewTab = "win.new_tab";
    public const string CloseTab = "win.close_tab";
    public const string ClearOrClose = "win.clear_or_close";

    // 播放與波形切點
    public const string PlayPause = "play.toggle";
    public const string MarkIn = "wave.mark_in";
    public const string MarkOut = "wave.mark_out";
    public const string ClearSelection = "wave.clear_sel";
    public const string PrevTransient = "wave.prev_transient";
    public const string NextTransient = "wave.next_transient";
    public const string SelectPrevTransient = "wave.sel_prev_transient";
    public const string SelectNextTransient = "wave.sel_next_transient";

    // 直投、複製與匯出
    public const string SpotToDaw = "act.spot_daw";
    public const string CopyFiles = "act.copy_files";
    public const string CopyPath = "act.copy_path";
    public const string SelectAll = "act.select_all";
    public const string ExportSelected = "act.export";

    // 評分
    public const string Rate1 = "rate.1";
    public const string Rate2 = "rate.2";
    public const string Rate3 = "rate.3";
    public const string Rate4 = "rate.4";
    public const string Rate5 = "rate.5";
    public const string RateClear = "rate.0";
}

public readonly record struct ShortcutStroke(Key Key, ModifierKeys Modifiers);

public sealed record ShortcutDef(
    string Id,
    string Group,
    string Label,
    string Description,
    string[] DefaultKeys);

public sealed record ShortcutConflict(
    string ActionId,
    string ActionLabel,
    int SlotIndex,
    int TotalSlots,
    string DisplayKey,
    bool IsGlobalHotKey = false);

/// <summary>
/// 快捷鍵註冊表、序列化、衝突偵測與 O(1) 反查快取（純邏輯，可納入單元測試）。
/// 預設值與音匣既定按鍵完全一致（含方向鍵與 WASD / Ctrl+←→ 與 Q/E 雙鍵位共用）。
/// </summary>
public static class ShortcutRegistry
{
    public const string GroupNav = "导航与窗口";
    public const string GroupPlay = "播放与波形切点";
    public const string GroupAction = "直投、复制与导出";
    public const string GroupRating = "评分";

    public static IReadOnlyList<ShortcutDef> All { get; } = new[]
    {
        // ── 导航与窗口（全部统一为主键 + 副键双槽位）───────
        new ShortcutDef(ShortcutActionId.NavUp, GroupNav, "向上移动", "左栏 / 清单向上选择", new[] { "Up", "W" }),
        new ShortcutDef(ShortcutActionId.NavDown, GroupNav, "向下移动", "左栏 / 清单向下选择", new[] { "Down", "S" }),
        new ShortcutDef(ShortcutActionId.NavLeft, GroupNav, "向左 / 收起 / 波形退步", "左栏收起或选父层，波形区退步", new[] { "Left", "A" }),
        new ShortcutDef(ShortcutActionId.NavRight, GroupNav, "向右 / 展开 / 重播 / 波形进步", "左栏展开，清单重播，波形区进步", new[] { "Right", "D" }),
        new ShortcutDef(ShortcutActionId.FocusLeftZone, GroupNav, "切换焦点至左侧区域", "详情区 → 清单区 → 左侧栏", new[] { "Ctrl+Left", "Q" }),
        new ShortcutDef(ShortcutActionId.FocusRightZone, GroupNav, "切换焦点至右侧区域", "左侧栏 → 清单区", new[] { "Ctrl+Right", "E" }),
        new ShortcutDef(ShortcutActionId.HistoryBack, GroupNav, "上一页", "回到上一个浏览的文件夹（支持鼠标下侧键）", new[] { "Alt+Left", "" }),
        new ShortcutDef(ShortcutActionId.HistoryForward, GroupNav, "下一页", "前进到下一个浏览的文件夹（支持鼠标上侧键）", new[] { "Alt+Right", "" }),
        new ShortcutDef(ShortcutActionId.ToggleSidebar, GroupNav, "收起 / 展开左侧栏", "切换左栏显示状态", new[] { "Ctrl+B", "" }),
        new ShortcutDef(ShortcutActionId.ToggleDetail, GroupNav, "显示 / 收起右侧详情栏", "切换右栏显示状态", new[] { "Ctrl+D", "" }),
        new ShortcutDef(ShortcutActionId.NewTab, GroupNav, "新标签页", "打开新的「全部音效」标签页", new[] { "Ctrl+T", "" }),
        new ShortcutDef(ShortcutActionId.CloseTab, GroupNav, "关闭当前标签页", "关闭当前浏览标签页", new[] { "Ctrl+W", "" }),
        new ShortcutDef(ShortcutActionId.ClearOrClose, GroupNav, "清除选取 / 关闭搜索 / 收起右栏", "按顺序返回上一层状态", new[] { "Escape", "" }),

        // ── 播放与波形切点 ─────────────────────────────────
        new ShortcutDef(ShortcutActionId.PlayPause, GroupPlay, "播放 / 停止", "试听或停止当前音效", new[] { "Space", "" }),
        new ShortcutDef(ShortcutActionId.MarkIn, GroupPlay, "标记选区入点（In）", "在波形当前播放头标入点", new[] { "I", "" }),
        new ShortcutDef(ShortcutActionId.MarkOut, GroupPlay, "标记选区出点（Out）", "在波形当前播放头标出点", new[] { "O", "" }),
        new ShortcutDef(ShortcutActionId.ClearSelection, GroupPlay, "清除波形选区", "取消当前 I/O 框选", new[] { "X", "" }),
        new ShortcutDef(ShortcutActionId.PrevTransient, GroupPlay, "上一个音头切点", "移动光标至前一个瞬态音头", new[] { "OemOpenBrackets", "" }),
        new ShortcutDef(ShortcutActionId.NextTransient, GroupPlay, "下一个音头切点", "移动光标至后一个瞬态音头", new[] { "OemCloseBrackets", "" }),
        new ShortcutDef(ShortcutActionId.SelectPrevTransient, GroupPlay, "框选上一个瞬态段", "选定前一段音头区间", new[] { "Shift+OemOpenBrackets", "" }),
        new ShortcutDef(ShortcutActionId.SelectNextTransient, GroupPlay, "框选下一个瞬态段", "选定后一段音头区间", new[] { "Shift+OemCloseBrackets", "" }),

        // ── 直投、复制与导出 ───────────────────────────────
        new ShortcutDef(ShortcutActionId.SpotToDaw, GroupAction, "一键直投 DAW", "有选区投切片，无选区投整档", new[] { "F", "" }),
        new ShortcutDef(ShortcutActionId.CopyFiles, GroupAction, "复制文件", "复制选区切片或选中音档文件", new[] { "Ctrl+C", "" }),
        new ShortcutDef(ShortcutActionId.CopyPath, GroupAction, "复制文件路径", "仅复制完整路径文本", new[] { "Ctrl+Shift+C", "" }),
        new ShortcutDef(ShortcutActionId.SelectAll, GroupAction, "全选当前清单", "选中当前列表内所有音效", new[] { "Ctrl+A", "" }),
        new ShortcutDef(ShortcutActionId.ExportSelected, GroupAction, "导出选中音效", "打开导出对话框", new[] { "Ctrl+E", "" }),

        // ── 评分 ───────────────────────────────────────────
        new ShortcutDef(ShortcutActionId.Rate1, GroupRating, "评分 1 星", "设置选中音效为 1 星", new[] { "D1", "" }),
        new ShortcutDef(ShortcutActionId.Rate2, GroupRating, "评分 2 星", "设置选中音效为 2 星", new[] { "D2", "" }),
        new ShortcutDef(ShortcutActionId.Rate3, GroupRating, "评分 3 星", "设置选中音效为 3 星", new[] { "D3", "" }),
        new ShortcutDef(ShortcutActionId.Rate4, GroupRating, "评分 4 星", "设置选中音效为 4 星", new[] { "D4", "" }),
        new ShortcutDef(ShortcutActionId.Rate5, GroupRating, "评分 5 星", "设置选中音效为 5 星", new[] { "D5", "" }),
        new ShortcutDef(ShortcutActionId.RateClear, GroupRating, "清除评分", "将选中音效评分归零", new[] { "D0", "" })
    };

    private static readonly Dictionary<string, ShortcutDef> ById =
        All.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);

    public static ShortcutDef? FindDef(string actionId) =>
        ById.TryGetValue(actionId, out var def) ? def : null;

    public static Key NormalizeEffectiveKey(Key key, Key systemKey, Key imeProcessedKey)
    {
        if (key == Key.System) return systemKey;
        if (key == Key.ImeProcessed) return imeProcessedKey;
        return key;
    }

    public static ModifierKeys NormalizeModifiers(ModifierKeys mods) =>
        mods & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift);

    public static bool IsPureModifierKey(Key key) => key is
        Key.None or Key.System or Key.DeadCharProcessed or Key.ImeProcessed or
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftShift or Key.RightShift or
        Key.LeftAlt or Key.RightAlt or
        Key.LWin or Key.RWin;

    public static string SerializeStroke(ShortcutStroke stroke)
    {
        var mods = NormalizeModifiers(stroke.Modifiers);
        var parts = new List<string>(4);
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        parts.Add(stroke.Key.ToString());
        return string.Join("+", parts);
    }

    public static string FormatKeyName(Key key) => key switch
    {
        Key.Up => "↑",
        Key.Down => "↓",
        Key.Left => "←",
        Key.Right => "→",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        Key.OemSemicolon => ";",
        Key.OemQuotes => "'",
        Key.OemTilde => "`",
        Key.OemPipe => "\\",
        Key.D0 => "0",
        Key.D1 => "1",
        Key.D2 => "2",
        Key.D3 => "3",
        Key.D4 => "4",
        Key.D5 => "5",
        Key.D6 => "6",
        Key.D7 => "7",
        Key.D8 => "8",
        Key.D9 => "9",
        Key.NumPad0 => "Num0",
        Key.NumPad1 => "Num1",
        Key.NumPad2 => "Num2",
        Key.NumPad3 => "Num3",
        Key.NumPad4 => "Num4",
        Key.NumPad5 => "Num5",
        Key.NumPad6 => "Num6",
        Key.NumPad7 => "Num7",
        Key.NumPad8 => "Num8",
        Key.NumPad9 => "Num9",
        Key.Escape => "Esc",
        Key.Space => "Space",
        Key.Return => "Enter",
        Key.Back => "Backspace",
        Key.PageUp => "PgUp",
        Key.PageDown => "PgDn",
        _ => key.ToString()
    };

    public static string FormatStrokeDisplay(ShortcutStroke stroke)
    {
        var mods = NormalizeModifiers(stroke.Modifiers);
        var parts = new List<string>(4);
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        parts.Add(FormatKeyName(stroke.Key));
        return string.Join("+", parts);
    }

    public static string FormatSerializedDisplay(string? serialized)
    {
        if (string.IsNullOrWhiteSpace(serialized)) return "未设置";
        return TryParseStroke(serialized, out var stroke) ? FormatStrokeDisplay(stroke) : serialized.Trim();
    }

    public static bool TryParseStroke(string? text, out ShortcutStroke stroke)
    {
        stroke = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var tokens = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return false;

        ModifierKeys mods = ModifierKeys.None;
        string? keyToken = null;

        foreach (var raw in tokens)
        {
            var t = raw.Trim();
            if (t.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("Control", StringComparison.OrdinalIgnoreCase))
                mods |= ModifierKeys.Control;
            else if (t.Equals("Alt", StringComparison.OrdinalIgnoreCase) ||
                     t.Equals("Option", StringComparison.OrdinalIgnoreCase))
                mods |= ModifierKeys.Alt;
            else if (t.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                mods |= ModifierKeys.Shift;
            else if (keyToken is null)
                keyToken = t;
            else
                return false;
        }

        if (string.IsNullOrEmpty(keyToken)) return false;
        if (!TryMapKeyToken(keyToken, out var key) || IsPureModifierKey(key)) return false;

        stroke = new ShortcutStroke(key, mods);
        return true;
    }

    private static bool TryMapKeyToken(string token, out Key key)
    {
        // 先處理友善別名
        switch (token)
        {
            case "↑": key = Key.Up; return true;
            case "↓": key = Key.Down; return true;
            case "←": key = Key.Left; return true;
            case "→": key = Key.Right; return true;
            case "[": key = Key.OemOpenBrackets; return true;
            case "]": key = Key.OemCloseBrackets; return true;
            case "-": key = Key.OemMinus; return true;
            case "=": key = Key.OemPlus; return true;
            case ",": key = Key.OemComma; return true;
            case ".": key = Key.OemPeriod; return true;
            case "/": key = Key.OemQuestion; return true;
            case ";": key = Key.OemSemicolon; return true;
            case "'": key = Key.OemQuotes; return true;
            case "`": key = Key.OemTilde; return true;
            case "\\": key = Key.OemPipe; return true;
            case "0": key = Key.D0; return true;
            case "1": key = Key.D1; return true;
            case "2": key = Key.D2; return true;
            case "3": key = Key.D3; return true;
            case "4": key = Key.D4; return true;
            case "5": key = Key.D5; return true;
            case "6": key = Key.D6; return true;
            case "7": key = Key.D7; return true;
            case "8": key = Key.D8; return true;
            case "9": key = Key.D9; return true;
        }

        switch (token.ToUpperInvariant())
        {
            case "ESC": case "ESCAPE": key = Key.Escape; return true;
            case "ENTER": case "RETURN": key = Key.Return; return true;
            case "SPACE": key = Key.Space; return true;
            case "BACKSPACE": case "BACK": key = Key.Back; return true;
            case "PGUP": case "PAGEUP": key = Key.PageUp; return true;
            case "PGDN": case "PAGEDOWN": key = Key.PageDown; return true;
            case "DEL": case "DELETE": key = Key.Delete; return true;
            case "INS": case "INSERT": key = Key.Insert; return true;
        }

        if (token.Length == 4 && token.StartsWith("Num", StringComparison.OrdinalIgnoreCase) &&
            char.IsDigit(token[3]))
        {
            key = Key.NumPad0 + (token[3] - '0');
            return true;
        }

        return Enum.TryParse(token, ignoreCase: true, out key) && key != Key.None;
    }

    public static Dictionary<string, string[]> BuildEffectiveMap(IReadOnlyDictionary<string, string[]>? custom)
    {
        var map = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        // 轉一份大小寫不敏感檢視，避免 JSON 反序列化還原為預設 Ordinal
        Dictionary<string, string[]>? ciCustom = null;
        if (custom is not null && custom.Count > 0)
        {
            ciCustom = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in custom)
            {
                if (!string.IsNullOrWhiteSpace(k) && v is not null)
                    ciCustom[k] = v;
            }
        }

        foreach (var def in All)
        {
            var slots = new string[def.DefaultKeys.Length];
            if (ciCustom is not null && ciCustom.TryGetValue(def.Id, out var overrideSlots))
            {
                for (int i = 0; i < slots.Length; i++)
                {
                    if (i < overrideSlots.Length)
                    {
                        var raw = overrideSlots[i];
                        if (string.IsNullOrWhiteSpace(raw))
                            slots[i] = "";
                        else if (TryParseStroke(raw, out var st))
                            slots[i] = SerializeStroke(st);
                        else
                            slots[i] = def.DefaultKeys[i];
                    }
                    else
                    {
                        slots[i] = def.DefaultKeys[i];
                    }
                }
            }
            else
            {
                Array.Copy(def.DefaultKeys, slots, slots.Length);
            }
            map[def.Id] = slots;
        }

        return map;
    }

    public static Dictionary<string, string[]> ExtractCustomDiff(IReadOnlyDictionary<string, string[]> effectiveMap)
    {
        var diff = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in All)
        {
            if (!effectiveMap.TryGetValue(def.Id, out var slots) || slots is null) continue;
            bool changed = slots.Length != def.DefaultKeys.Length;
            if (!changed)
            {
                for (int i = 0; i < def.DefaultKeys.Length; i++)
                {
                    string cur = i < slots.Length ? (slots[i] ?? "") : "";
                    if (!string.Equals(cur, def.DefaultKeys[i], StringComparison.OrdinalIgnoreCase))
                    {
                        changed = true;
                        break;
                    }
                }
            }

            if (changed)
            {
                var copy = new string[def.DefaultKeys.Length];
                for (int i = 0; i < copy.Length; i++)
                    copy[i] = i < slots.Length ? (slots[i] ?? "") : "";
                diff[def.Id] = copy;
            }
        }
        return diff;
    }

    public static bool IsActionDefault(IReadOnlyDictionary<string, string[]> effectiveMap, string actionId)
    {
        var def = FindDef(actionId);
        if (def is null) return true;
        if (!effectiveMap.TryGetValue(def.Id, out var slots) || slots is null) return true;

        for (int i = 0; i < def.DefaultKeys.Length; i++)
        {
            string cur = i < slots.Length ? (slots[i] ?? "") : "";
            if (!string.Equals(cur, def.DefaultKeys[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    public static List<ShortcutConflict> FindConflicts(
        IReadOnlyDictionary<string, string[]> effectiveMap,
        string targetActionId,
        int targetSlotIndex,
        ShortcutStroke candidate,
        string? globalHotKeyName = null)
    {
        var conflicts = new List<ShortcutConflict>();

        foreach (var def in All)
        {
            if (!effectiveMap.TryGetValue(def.Id, out var slots) || slots is null) continue;
            for (int i = 0; i < slots.Length; i++)
            {
                if (string.Equals(def.Id, targetActionId, StringComparison.OrdinalIgnoreCase) && i == targetSlotIndex)
                    continue;
                if (string.IsNullOrWhiteSpace(slots[i])) continue;
                if (TryParseStroke(slots[i], out var existing) && existing == candidate)
                {
                    conflicts.Add(new ShortcutConflict(
                        def.Id,
                        def.Label,
                        i,
                        slots.Length,
                        FormatStrokeDisplay(existing),
                        IsGlobalHotKey: false));
                }
            }
        }

        if (!string.Equals(targetActionId, ShortcutActionId.GlobalQuickWindow, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(globalHotKeyName) &&
            TryParseStroke(globalHotKeyName, out var gStroke) &&
            gStroke == candidate)
        {
            conflicts.Add(new ShortcutConflict(
                ShortcutActionId.GlobalQuickWindow,
                "快速唤出搜索浮窗（全局）",
                0,
                1,
                FormatStrokeDisplay(gStroke),
                IsGlobalHotKey: true));
        }

        return conflicts;
    }

    public static void ApplyStroke(
        Dictionary<string, string[]> effectiveMap,
        string targetActionId,
        int targetSlotIndex,
        ShortcutStroke? newStroke,
        bool clearConflicts)
    {
        if (clearConflicts && newStroke is { } st)
        {
            foreach (var def in All)
            {
                if (!effectiveMap.TryGetValue(def.Id, out var otherSlots) || otherSlots is null) continue;
                for (int i = 0; i < otherSlots.Length; i++)
                {
                    if (string.Equals(def.Id, targetActionId, StringComparison.OrdinalIgnoreCase) && i == targetSlotIndex)
                        continue;
                    if (string.IsNullOrWhiteSpace(otherSlots[i])) continue;
                    if (TryParseStroke(otherSlots[i], out var existing) && existing == st)
                        otherSlots[i] = "";
                }
            }
        }

        if (string.Equals(targetActionId, ShortcutActionId.GlobalQuickWindow, StringComparison.OrdinalIgnoreCase))
            return;

        if (effectiveMap.TryGetValue(targetActionId, out var slots) &&
            targetSlotIndex >= 0 && targetSlotIndex < slots.Length)
        {
            slots[targetSlotIndex] = newStroke is { } s ? SerializeStroke(s) : "";
        }
    }

    public static ShortcutLookup BuildLookup(IReadOnlyDictionary<string, string[]>? custom)
        => new(BuildEffectiveMap(custom));

    /// <summary>O(1) 執行期快捷鍵反查快取。</summary>
    public sealed class ShortcutLookup
    {
        private readonly Dictionary<ShortcutStroke, List<string>> _strokeToActions = new();
        private readonly Dictionary<string, string[]> _effectiveMap;

        internal ShortcutLookup(Dictionary<string, string[]> effectiveMap)
        {
            _effectiveMap = effectiveMap;
            foreach (var def in All)
            {
                if (!effectiveMap.TryGetValue(def.Id, out var slots) || slots is null) continue;
                foreach (var raw in slots)
                {
                    if (!TryParseStroke(raw, out var st)) continue;
                    if (!_strokeToActions.TryGetValue(st, out var list))
                    {
                        list = new List<string>(2);
                        _strokeToActions[st] = list;
                    }
                    if (!list.Contains(def.Id, StringComparer.OrdinalIgnoreCase))
                        list.Add(def.Id);
                }
            }
        }

        public IReadOnlyList<string> GetActions(Key key, ModifierKeys modifiers)
        {
            var st = new ShortcutStroke(key, NormalizeModifiers(modifiers));
            return _strokeToActions.TryGetValue(st, out var list) ? list : Array.Empty<string>();
        }

        public bool Matches(string actionId, Key key, ModifierKeys modifiers)
        {
            var st = new ShortcutStroke(key, NormalizeModifiers(modifiers));
            if (!_strokeToActions.TryGetValue(st, out var list)) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i], actionId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public ZoneNavAction ResolveZoneAction(Key key, ModifierKeys modifiers)
        {
            var st = new ShortcutStroke(key, NormalizeModifiers(modifiers));
            if (!_strokeToActions.TryGetValue(st, out var list)) return ZoneNavAction.None;

            for (int i = 0; i < list.Count; i++)
            {
                switch (list[i])
                {
                    case ShortcutActionId.NavUp: return ZoneNavAction.MoveUp;
                    case ShortcutActionId.NavDown: return ZoneNavAction.MoveDown;
                    case ShortcutActionId.NavLeft: return ZoneNavAction.MoveLeft;
                    case ShortcutActionId.NavRight: return ZoneNavAction.MoveRight;
                    case ShortcutActionId.FocusLeftZone: return ZoneNavAction.FocusLeftZone;
                    case ShortcutActionId.FocusRightZone: return ZoneNavAction.FocusRightZone;
                }
            }
            return ZoneNavAction.None;
        }

        public IReadOnlyList<ShortcutStroke> GetStrokes(string actionId)
        {
            if (!_effectiveMap.TryGetValue(actionId, out var slots) || slots is null)
                return Array.Empty<ShortcutStroke>();

            var res = new List<ShortcutStroke>(slots.Length);
            for (int i = 0; i < slots.Length; i++)
            {
                if (TryParseStroke(slots[i], out var st))
                    res.Add(st);
            }
            return res;
        }

        public string FormatActionKeys(string actionId)
        {
            if (!_effectiveMap.TryGetValue(actionId, out var slots) || slots is null) return "未设置";
            var labels = slots.Where(s => !string.IsNullOrWhiteSpace(s))
                              .Select(FormatSerializedDisplay)
                              .ToList();
            return labels.Count == 0 ? "未设置" : string.Join(" / ", labels);
        }
    }
}
