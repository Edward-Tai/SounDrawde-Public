using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SoundVault.App.Services;

/// <summary>
/// UCS（Universal Category System）分类：**官方 v8.2.1 全表**，只读识别，绝不改文件名。
///
/// 官方表：82 个一级 Category、753 个二级 SubCategory，每个二级带一个 CatID 缩写
/// （`AIRBlow`、`AERODoor`、`WATRFlow`…）。数据在 `UcsData.cs`（自动生成，别手改）。
///
/// 认法（命中即停）：
///   ① CatID 缩写整词相等：`AIRBlow_slow_01.wav` → AIR / BLOW
///   ② 一级名整词相等：`WATER_flow_01.wav` → WATER / FLOW
///   ③ 一级缩写（CatShort）：`AERO_door_01.wav` → AIRCRAFT / DOOR
///   ④ 认不出 → UNCATEGORIZED
/// 开头的编号（001 / 一 / 十二）先剥掉再认。
///
/// 想加自己的二级：`data/ucs-categories.csv`，每行 `CATID,SUB,中文`。
/// </summary>
public static class Ucs
{
    public const string Uncategorized = "UNCATEGORIZED";

    public sealed record Cat(string Id, string Short, string Cn);
    public sealed record Sub(string Cat, string Name, string Cn, string CatId);

    private static readonly List<Cat> _cats = new();
    private static readonly Dictionary<string, Cat> _catByName = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Cat> _catByShort = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Sub> _subByCatId = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, List<Sub>> _subsByCat = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Sub> _subByCatAndName = new(StringComparer.OrdinalIgnoreCase);

    // 常见别写（素材库里这么写得多），统一归到官方 CatID 的一级
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WHOOSH"] = "SWOOSHES",
        ["WHOOSHES"] = "SWOOSHES",
        ["SWOOSH"] = "SWOOSHES",
        ["FOLY"] = "FOLEY",
        ["SCIFI"] = "SCIFI",
        ["SCI-FI"] = "SCIFI",
        ["SCI_FI"] = "SCIFI",
        ["UI"] = "USER INTERFACE",
        ["AMBIENCES"] = "AMBIENCE",
        ["WEAPON"] = "WEAPONS",
        ["ANIMAL"] = "ANIMALS",
        ["FOOTSTEP"] = "FOOTSTEPS",
        ["MECH"] = "MECHANICAL",
        ["VEHICLE"] = "VEHICLES",
        ["IMPACT"] = "DESTRUCTION",
        ["DOOR"] = "DOORS",
        ["METALS"] = "METAL",
        ["TOOL"] = "TOOLS",
        ["WATERS"] = "WATER"
    };

    /// <summary>一级分类（官方顺序，最后追加 UNCATEGORIZED）。</summary>
    public static IReadOnlyList<Cat> Categories
    {
        get
        {
            EnsureLoaded();
            return _cats;
        }
    }

    private static bool _loaded;
    private static readonly object _gate = new();

    private static void EnsureLoaded()
    {
        lock (_gate)
        {
            if (_loaded) return;
            _loaded = true;

            foreach (var line in UcsData.Categories)
            {
                var parts = line.Split('|');
                if (parts.Length < 3) continue;

                var cat = new Cat(parts[0], parts[1], parts[2]);
                _cats.Add(cat);
                _catByName[cat.Id] = cat;
                if (!_catByShort.ContainsKey(cat.Short)) _catByShort[cat.Short] = cat;
            }

            foreach (var line in UcsData.Subs)
            {
                var parts = line.Split('|');
                if (parts.Length < 4) continue;

                var sub = new Sub(parts[0], parts[1], parts[2], parts[3]);
                if (!_subsByCat.TryGetValue(sub.Cat, out var list))
                    _subsByCat[sub.Cat] = list = new List<Sub>();
                list.Add(sub);
                _subByCatId[sub.CatId] = sub;
                _subByCatAndName[sub.Cat + "|" + sub.Name] = sub;
            }

            // 自己的补充词表
            LoadCsvAdditions();

            _cats.Add(new Cat(Uncategorized, Uncategorized, "未分类"));
            _catByName[Uncategorized] = _cats[^1];
        }
    }

    private static void LoadCsvAdditions()
    {
        try
        {
            string path = Path.Combine(AppPaths.DataDir, "ucs-categories.csv");
            if (!File.Exists(path)) return;

            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;

                var parts = line.Split(',');
                if (parts.Length < 2) continue;

                string catId = parts[0].Trim().ToUpperInvariant();
                string subName = parts[1].Trim().ToUpperInvariant();
                string subCn = parts.Length > 2 ? parts[2].Trim() : subName;

                if (catId.Length == 0 || subName.Length == 0) continue;
                if (!_catByName.TryGetValue(catId, out var cat)) continue;

                string key = cat.Id + "|" + subName;
                if (_subByCatAndName.ContainsKey(key)) continue;

                var sub = new Sub(cat.Id, subName, subCn, cat.Short + subName);
                if (!_subsByCat.TryGetValue(cat.Id, out var list))
                    _subsByCat[cat.Id] = list = new List<Sub>();
                list.Add(sub);
                _subByCatAndName[key] = sub;
            }
        }
        catch { /* 补不上不影响识别 */ }
    }

    public static string ChineseName(string cat)
    {
        EnsureLoaded();
        return _catByName.TryGetValue(cat, out var c) ? c.Cn : cat;
    }

    /// <summary>这个一级下的二级（官方顺序；给下拉框和树用）。</summary>
    public static IReadOnlyList<Sub> SubsOf(string cat)
    {
        EnsureLoaded();
        return _subsByCat.TryGetValue(cat, out var list) ? list : (IReadOnlyList<Sub>)Array.Empty<Sub>();
    }

    public static Sub? FindSub(string cat, string sub)
    {
        EnsureLoaded();
        return _subByCatAndName.TryGetValue(cat + "|" + sub, out var s) ? s : null;
    }

    /// <summary>
    /// 从文件名认出 (CatID, SubCategory)。认不出 → (UNCATEGORIZED, "")。
    /// 只看文件名，不碰磁盘。
    /// </summary>
    public static (string Cat, string Sub) Classify(string? fileName)
    {
        EnsureLoaded();
        if (string.IsNullOrWhiteSpace(fileName)) return (Uncategorized, "");

        var tokens = Tokenize(Path.GetFileNameWithoutExtension(fileName));

        for (int i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];

            // ① CatID 缩写：AIRBlow / AERODoor / WATRFlow
            if (_subByCatId.TryGetValue(tok, out var byId))
                return (byId.Cat, byId.Name);

            // ② 一级名：WATER / FOLEY / AMBIENCE
            if (_catByName.TryGetValue(tok, out var byName))
            {
                string sub = PickSub(byName, i + 1 < tokens.Count ? tokens[i + 1] : null);
                return (byName.Id, sub);
            }

            // ③ 一级缩写：AERO / AMB / WATR
            if (_catByShort.TryGetValue(tok, out var byShort))
            {
                string sub = PickSub(byShort, i + 1 < tokens.Count ? tokens[i + 1] : null);
                return (byShort.Id, sub);
            }

            // ④ 别名
            if (Aliases.TryGetValue(tok, out var alias) && _catByName.TryGetValue(alias, out var byAlias))
            {
                string sub = PickSub(byAlias, i + 1 < tokens.Count ? tokens[i + 1] : null);
                return (byAlias.Id, sub);
            }
        }

        return (Uncategorized, "");
    }

    private static string PickSub(Cat cat, string? next)
    {
        if (string.IsNullOrEmpty(next)) return "MISC";

        if (_subByCatAndName.TryGetValue(cat.Id + "|" + next, out var hit)) return hit.Name;

        // 官方二级里有带空格的（ROOM TONE / PUBLIC PLACE），文件名里会被拆开，按"去掉分隔符"再比一次
        string norm = Norm(next);
        foreach (var s in SubsOf(cat.Id))
            if (Norm(s.Name) == norm) return s.Name;

        // 二级写出 CatID 也认：FOLEY_DoorClose
        if (_subByCatId.TryGetValue(next, out var byId) &&
            string.Equals(byId.Cat, cat.Id, StringComparison.OrdinalIgnoreCase))
            return byId.Name;

        return "MISC";
    }

    private static string Norm(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var ch in s)
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToUpperInvariant(ch));
        return sb.ToString();
    }

    /// <summary>拆词：`_`、`-`、空格都当分隔符；丢掉开头的纯数字/中文编号。</summary>
    private static List<string> Tokenize(string name)
    {
        var list = new List<string>();
        var buf = new System.Text.StringBuilder();

        void Flush()
        {
            if (buf.Length == 0) return;
            var w = buf.ToString().Trim();
            buf.Clear();
            if (w.Length > 0) list.Add(w);
        }

        foreach (var ch in name)
        {
            if (ch == '_' || ch == '-' || char.IsWhiteSpace(ch) || ch == '—' || ch == '－') Flush();
            else buf.Append(ch);
        }
        Flush();

        int cut = 0;
        while (cut < list.Count && IsOrdinalToken(list[cut])) cut++;
        return cut == 0 ? list : list.Skip(cut).ToList();
    }

    private static bool IsOrdinalToken(string w)
    {
        if (w.Length == 0) return false;
        if (w.All(char.IsDigit)) return true;
        return w.All(ch => "一二三四五六七八九十零百".Contains(ch));
    }
}
