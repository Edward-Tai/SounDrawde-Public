using System;
using System.Collections.Generic;
using SoundVault.App.Services;

namespace SoundVault.App.Audio.Effects;

/// <summary>效果块注册表：Id → 实例。新增效果只要在这里加一行。</summary>
public static class EffectFactory
{
    private static readonly Dictionary<string, Func<IEffect>> Registry = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pitch"]   = () => new LegacyEffects.PitchEffect(),
        ["speed"]   = () => new LegacyEffects.SpeedEffect(),
        ["filter"]  = () => new LegacyEffects.FilterEffect(),
        ["mono"]    = () => new LegacyEffects.MonoEffect(),
        ["reverse"] = () => new LegacyEffects.ReverseEffect(),
        ["eq"]      = () => new EqEffect(),
        ["comp"]    = () => new CompEffect(),
        ["drive"]   = () => new DriveEffect(),
        ["limiter"] = () => new LimiterEffect(),
        ["space"]   = () => new SpaceEffect()
    };

    /// <summary>界面上「＋ 添加块…」能选的清单（按这个顺序显示）。</summary>
    public static readonly string[] Order =
    {
        "eq", "comp", "drive", "space", "limiter", "pitch", "speed", "filter", "mono", "reverse"
    };

    public static IEffect? Create(string id)
        => Registry.TryGetValue(id, out var f) ? f() : null;

    public static string DisplayNameOf(string id)
        => Create(id)?.DisplayName ?? id;
}
