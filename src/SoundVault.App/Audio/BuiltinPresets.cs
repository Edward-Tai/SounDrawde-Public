using System;
using System.Collections.Generic;
using System.Linq;
using SoundVault.App.Audio.Effects;

namespace SoundVault.App.Audio;

/// <summary>
/// 内置场景预设（配方）。目标：开箱即用——选中一个预设就能直接试听/导出。
/// 顺序即处理顺序，注释里写清"为什么这么排"。
/// </summary>
public static class BuiltinPresets
{
    public sealed record Preset(string Group, string Name, string Target, EffectChain Chain);

    private static IEffect E(string id, params (string Key, string Value)[] p)
    {
        var e = EffectFactory.Create(id) ?? throw new InvalidOperationException("未知效果：" + id);
        var item = new EffectRecipeItem { Id = id, Enabled = true };
        foreach (var (k, v) in p) item.P[k] = v;
        e.Load(item);
        return e;
    }

    private static EffectChain C(params IEffect[] items)
    {
        var c = new EffectChain();
        c.Items.AddRange(items);
        return c;
    }

    public static IReadOnlyList<Preset> All() => new List<Preset>
    {
        // ── 距离 ───────────────────────────────────────────
        new("距离", "远处", "export", C(
            E("filter", ("hp", "120"), ("lp", "0")),
            E("space", ("env", "5"), ("mix", "45"), ("dist", "25"), ("predelay", "30"), ("damp", "4000"), ("hp", "120")))),

        new("距离", "街对面", "export", C(
            E("space", ("env", "5"), ("mix", "60"), ("dist", "40"), ("predelay", "55"), ("damp", "3000"), ("hp", "150")),
            E("comp", ("thresh", "-24"), ("ratio", "2"), ("attack", "20"), ("release", "250")))),

        new("距离", "隔壁房间", "export", C(
            E("space", ("env", "1"), ("mix", "50"), ("dist", "12"), ("predelay", "18"), ("damp", "2500"), ("hp", "100")),
            E("filter", ("hp", "100"), ("lp", "5000")))),

        new("距离", "楼上楼下", "export", C(
            E("filter", ("hp", "150"), ("lp", "2500")),
            E("space", ("env", "3"), ("mix", "35"), ("dist", "20"), ("predelay", "40"), ("damp", "2000"), ("hp", "150")))),

        // ── 空间 ───────────────────────────────────────────
        new("空间", "小房间", "export", C(
            E("space", ("env", "1"), ("mix", "25"), ("dist", "2"), ("predelay", "8"), ("damp", "9000"), ("hp", "80")))),

        new("空间", "大厅", "export", C(
            E("space", ("env", "3"), ("mix", "35"), ("dist", "8"), ("predelay", "25"), ("damp", "7000"), ("hp", "80")))),

        new("空间", "教堂", "export", C(
            E("space", ("env", "4"), ("mix", "40"), ("dist", "15"), ("predelay", "45"), ("damp", "6000"), ("hp", "60")))),

        new("空间", "室外空地", "export", C(
            E("space", ("env", "5"), ("mix", "18"), ("dist", "6"), ("predelay", "12"), ("damp", "12000"), ("hp", "100")))),

        new("空间", "隧道", "export", C(
            E("space", ("env", "6"), ("mix", "45"), ("dist", "10"), ("predelay", "20"), ("damp", "6000"), ("hp", "90")))),

        new("空间", "水下", "export", C(
            E("filter", ("hp", "0"), ("lp", "1200")),
            E("space", ("env", "7"), ("mix", "40"), ("dist", "5"), ("predelay", "15"), ("damp", "1500"), ("hp", "0")))),

        // ── 质感 ───────────────────────────────────────────
        new("质感", "电话", "export", C(
            E("filter", ("hp", "400"), ("lp", "3200")),
            E("drive", ("mode", "0"), ("drive", "12"), ("out", "-6"), ("mix", "70")))),

        new("质感", "老广播", "export", C(
            E("filter", ("hp", "300"), ("lp", "4500")),
            E("drive", ("mode", "2"), ("drive", "10"), ("out", "-4")),
            E("comp", ("thresh", "-20"), ("ratio", "4"), ("attack", "3"), ("release", "80")))),

        new("质感", "磁带", "export", C(
            E("drive", ("mode", "0"), ("drive", "6"), ("out", "-3")),
            E("pitch", ("semitones", "-0.15")),
            E("filter", ("hp", "40"), ("lp", "12000")))),

        new("质感", "8bit", "export", C(
            E("drive", ("mode", "3"), ("bits", "6"), ("drive", "8"), ("out", "-4")))),

        new("质感", "机器人", "export", C(
            E("pitch", ("semitones", "0"), ("intOnly", "1")),
            E("drive", ("mode", "1"), ("drive", "16"), ("out", "-6")),
            E("filter", ("hp", "200"), ("lp", "6000")))),

        new("质感", "幽灵", "export", C(
            E("pitch", ("semitones", "-7")),
            E("space", ("env", "4"), ("mix", "55"), ("dist", "20"), ("predelay", "60"), ("damp", "4000"), ("hp", "120")))),

        new("质感", "巨型", "export", C(
            E("pitch", ("semitones", "-12")),
            E("comp", ("thresh", "-22"), ("ratio", "3"), ("attack", "25"), ("release", "300")),
            E("limiter", ("ceiling", "-1"), ("release", "120")))),

        new("质感", "微小", "export", C(
            E("pitch", ("semitones", "7")),
            E("filter", ("hp", "300"), ("lp", "12000")))),

        // ── 修复 ───────────────────────────────────────────
        new("修复", "去低频轰鸣", "export", C(
            E("filter", ("hp", "90"), ("lp", "0")),
            E("eq", ("hp", "60"), ("hpSlope", "1"), ("p1Freq", "180"), ("p1Gain", "-4"), ("p1Q", "0.8")))),

        new("修复", "削齿音", "export", C(
            E("eq", ("p2Freq", "6500"), ("p2Gain", "-5"), ("p2Q", "1.6")))),

        new("修复", "压平（对白）", "export", C(
            E("comp", ("thresh", "-24"), ("ratio", "4"), ("attack", "5"), ("release", "120"), ("makeup", "6")),
            E("limiter", ("ceiling", "-1"), ("release", "80")))),

        new("修复", "提亮", "export", C(
            E("eq", ("highGain", "3"), ("highFreq", "6000"), ("p1Freq", "3000"), ("p1Gain", "1.5")))),

        // ── 创意 ───────────────────────────────────────────
        new("创意", "反向混响", "export", C(
            E("reverse"),
            E("space", ("env", "3"), ("mix", "50"), ("dist", "10"), ("predelay", "20"), ("damp", "7000"), ("hp", "80")),
            E("reverse"))),

        new("创意", "慢速低吼", "export", C(
            E("speed", ("speed", "0.6"), ("keepPitch", "1")),
            E("pitch", ("semitones", "-5")),
            E("drive", ("mode", "2"), ("drive", "8")))),

        new("创意", "加速尖啸", "export", C(
            E("speed", ("speed", "1.8"), ("keepPitch", "1")),
            E("pitch", ("semitones", "5")),
            E("filter", ("hp", "400"))))
    };

    public static IReadOnlyList<string> Groups() => All().Select(p => p.Group).Distinct().ToList();
}
