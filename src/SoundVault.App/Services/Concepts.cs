using System;
using System.Collections.Generic;
using System.Linq;

namespace SoundVault.App.Services;

/// <summary>
/// 需求 4.1 第二层：**中文概念 → 英文关键词组**。
///
/// 和 <see cref="Synonyms"/> 的区别：
/// - Synonyms 是"同一个东西的不同叫法"（转场 = transition = whoosh），双向等价；
/// - Concepts 是"这个概念下常见的一堆声音"（恐怖 → horror / creepy / eerie / zombie / growl / scream），
///   属于**方向性扩展**：搜「恐怖」应该能出 `zombie growl`，但搜 `zombie` 不该反过来命中"恐怖"。
///
/// 结果里这些条目放「可能相关」，不和精确命中混在一起。
/// </summary>
public static class Concepts
{
    private static readonly (string Concept, string[] Keywords)[] Table =
    {
        ("恐怖",   new[] { "horror", "creepy", "eerie", "scary", "terror", "zombie", "ghost", "growl", "scream", "dread" }),
        ("悬念",   new[] { "suspense", "tension", "drone", "riser", "mystery", "unease", "pulse" }),
        ("史诗",   new[] { "epic", "trailer", "cinematic", "orchestral", "choir", "braam", "heroic" }),
        ("喜剧",   new[] { "comedy", "comic", "cartoon", "funny", "boing", "squeak", "kazoo", "slapstick" }),
        ("科幻",   new[] { "sci-fi", "scifi", "space", "laser", "alien", "robot", "hologram", "ufo", "warp" }),
        ("战争",   new[] { "war", "battle", "gunfire", "explosion", "artillery", "military", "tank", "bomb" }),
        ("魔法",   new[] { "magic", "spell", "wizard", "enchant", "arcane", "glitter", "portal", "rune" }),
        ("中世纪", new[] { "medieval", "castle", "knight", "sword", "armor", "catapult", "tavern", "torch" }),
        ("现代都市", new[] { "city", "urban", "traffic", "car", "horn", "subway", "crowd", "street" }),
        ("自然",   new[] { "nature", "forest", "bird", "insect", "wind", "leaves", "river", "meadow" }),
        ("水下",   new[] { "underwater", "bubble", "submerged", "dive", "sonar", "muffled" }),
        ("太空",   new[] { "space", "cosmic", "nebula", "satellite", "vacuum", "orbit" }),
        ("机械",   new[] { "machine", "mechanical", "gear", "servo", "hydraulic", "engine", "motor" }),
        ("电子",   new[] { "electronic", "glitch", "digital", "synth", "beep", "blip", "static", "circuit" }),
        ("工业",   new[] { "industrial", "factory", "hammer", "metal", "clank", "press", "steam" }),
        ("恐怖氛围", new[] { "ambience", "ambient", "atmosphere", "dark", "ominous", "wind", "rumble" }),
        ("紧张追车", new[] { "chase", "car", "engine", "tire", "skid", "siren", "speed" }),
        ("格斗",   new[] { "fight", "punch", "kick", "impact", "whoosh", "body", "martial" }),
        ("射击",   new[] { "gun", "shot", "rifle", "pistol", "reload", "shell", "bullet" }),
        ("爆炸",   new[] { "explosion", "boom", "blast", "debris", "distant", "rumble" }),
        ("脚步",   new[] { "footstep", "step", "walk", "run", "gravel", "concrete", "wood", "mud" }),
        ("衣物",   new[] { "cloth", "fabric", "rustle", "clothing", "leather", "zipper" }),
        ("天气",   new[] { "weather", "rain", "storm", "thunder", "wind", "hail", "snow" }),
        ("火",     new[] { "fire", "flame", "burn", "ember", "torch", "campfire", "crackle" }),
        ("水",     new[] { "water", "splash", "drip", "stream", "wave", "pour", "liquid" }),
        ("动物",   new[] { "animal", "bird", "dog", "cat", "horse", "wolf", "insect", "frog" }),
        ("人声",   new[] { "voice", "vocal", "crowd", "whisper", "shout", "laugh", "cry", "breath" }),
        ("儿童",   new[] { "child", "kid", "baby", "toy", "playground", "giggle" }),
        ("UI 交互", new[] { "ui", "click", "button", "toggle", "notify", "pop", "swipe", "tap" }),
        ("提示音", new[] { "notify", "notification", "alert", "chime", "bell", "success", "error" }),
        ("转场",   new[] { "transition", "whoosh", "swipe", "riser", "swoosh", "passby" }),
        ("上升",   new[] { "riser", "rise", "build", "up", "swell", "crescendo" }),
        ("下坠",   new[] { "fall", "down", "drop", "descend", "plunge" }),
        ("循环",   new[] { "loop", "looping", "seamless", "bed", "sustain" }),
        ("氛围铺底", new[] { "ambience", "ambient", "bed", "drone", "texture", "room" }),
        ("冲击",   new[] { "impact", "hit", "slam", "punch", "thud", "boom" }),
        ("破碎",   new[] { "break", "crash", "shatter", "glass", "smash", "debris" }),
        ("开门关门", new[] { "door", "open", "close", "shut", "gate", "creak", "latch" }),
        ("车辆",   new[] { "car", "vehicle", "engine", "tire", "brake", "horn", "truck" }),
        ("飞机",   new[] { "plane", "aircraft", "jet", "propeller", "flyby", "cockpit" }),
        ("雨声",   new[] { "rain", "drizzle", "downpour", "raindrop", "roof", "storm" }),
        ("风声",   new[] { "wind", "gust", "breeze", "howl", "whistle" }),
        ("雷声",   new[] { "thunder", "lightning", "rumble", "storm" }),
        ("钟声",   new[] { "bell", "chime", "clock", "temple", "gong" }),
        ("音乐",   new[] { "music", "melody", "piano", "guitar", "strings", "drums", "beat" }),
    };

    /// <summary>这个词是不是一个已收录的概念。</summary>
    public static bool Has(string word)
    {
        var w = (word ?? "").Trim();
        if (w.Length == 0) return false;
        return Table.Any(t => string.Equals(t.Concept, w, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>取这个概念对应的英文关键词（没有就返回空数组）。</summary>
    public static string[] KeywordsOf(string word)
    {
        var w = (word ?? "").Trim();
        if (w.Length == 0) return Array.Empty<string>();

        foreach (var (concept, keywords) in Table)
            if (string.Equals(concept, w, StringComparison.OrdinalIgnoreCase))
                return keywords;

        return Array.Empty<string>();
    }

    /// <summary>一个查询里的所有词，把它们的概念关键词合起来。</summary>
    public static List<string> KeywordsFor(IEnumerable<string> words)
    {
        var result = new List<string>();

        foreach (var w in words)
        {
            foreach (var k in KeywordsOf(w))
            {
                if (!result.Contains(k, StringComparer.OrdinalIgnoreCase)) result.Add(k);
            }
        }

        return result;
    }

    /// <summary>全部概念名（给将来做「概念提示」用）。</summary>
    public static IReadOnlyList<string> AllConcepts => Table.Select(t => t.Concept).ToList();
}
