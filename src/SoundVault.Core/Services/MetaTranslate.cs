using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SoundVault.App.Services;

/// <summary>
/// 需求 4.10 第一层：**规则词表翻译**（离线，不接 LLM）。
/// 只做"命名规则明确"的素材：按 _ - 空格 和驼峰拆词，认识的英文词换成中文，认不出的原样留着。
/// </summary>
public static class MetaTranslate
{
    /// <summary>音效命名里最常见的英文词 → 中文。（要加词直接往这里加。）</summary>
    private static readonly Dictionary<string, string> Dict = new(StringComparer.OrdinalIgnoreCase)
    {
        // 转场 / 冲击
        ["whoosh"] = "呼啸", ["swoosh"] = "呼掠", ["swipe"] = "掠过", ["transition"] = "转场",
        ["riser"] = "上升音", ["rise"] = "上升", ["sweep"] = "扫频", ["passby"] = "掠过",
        ["impact"] = "冲击", ["hit"] = "击中", ["slam"] = "重砸", ["punch"] = "拳击",
        ["thud"] = "闷响", ["boom"] = "轰鸣", ["kick"] = "踢击", ["smash"] = "砸碎",

        // 材质
        ["metal"] = "金属", ["steel"] = "钢铁", ["iron"] = "铁", ["wood"] = "木头",
        ["glass"] = "玻璃", ["plastic"] = "塑料", ["paper"] = "纸", ["cloth"] = "布",
        ["fabric"] = "布料", ["leather"] = "皮革", ["stone"] = "石头", ["concrete"] = "水泥",
        ["gravel"] = "砂砾", ["sand"] = "沙子", ["mud"] = "泥", ["water"] = "水",
        ["ice"] = "冰", ["snow"] = "雪", ["ceramic"] = "陶瓷", ["rubber"] = "橡胶",

        // 动作
        ["break"] = "破碎", ["crash"] = "撞击", ["shatter"] = "碎裂", ["drop"] = "掉落",
        ["open"] = "打开", ["close"] = "关闭", ["door"] = "门", ["gate"] = "大门",
        ["creak"] = "吱呀", ["latch"] = "门闩", ["lock"] = "锁", ["knock"] = "敲击",
        ["step"] = "脚步", ["footstep"] = "脚步", ["footsteps"] = "脚步", ["walk"] = "行走",
        ["run"] = "奔跑", ["jump"] = "跳跃", ["land"] = "落地", ["fall"] = "下落",
        ["shake"] = "震动", ["rustle"] = "窸窣", ["roll"] = "滚动", ["slide"] = "滑动",

        // 武器 / 战斗
        ["gun"] = "枪", ["shot"] = "枪声", ["gunshot"] = "枪声", ["rifle"] = "步枪",
        ["pistol"] = "手枪", ["reload"] = "换弹", ["bullet"] = "子弹", ["shell"] = "弹壳",
        ["sword"] = "刀剑", ["blade"] = "刀刃", ["bow"] = "弓", ["arrow"] = "箭",
        ["explosion"] = "爆炸", ["blast"] = "爆破", ["debris"] = "碎片", ["bomb"] = "炸弹",
        ["fire"] = "火力", ["magic"] = "魔法", ["spell"] = "法术", ["shield"] = "盾",

        // 环境 / 天气
        ["medieval"] = "中世纪", ["tavern"] = "酒馆", ["castle"] = "城堡", ["knight"] = "骑士",
        ["armor"] = "盔甲", ["catapult"] = "投石车", ["epic"] = "史诗", ["trailer"] = "预告片",
        ["foley"] = "拟音", ["prop"] = "道具", ["aero"] = "航空", ["mag"] = "魔法", ["spel"] = "法术",
        ["amb"] = "环境", ["veh"] = "车辆", ["rest"] = "休止", ["charge"] = "充能", ["slow"] = "慢速",
        ["ambience"] = "环境声", ["ambient"] = "环境", ["atmosphere"] = "氛围", ["room"] = "房间",
        ["forest"] = "森林", ["river"] = "河流", ["ocean"] = "海洋", ["wave"] = "海浪",
        ["wind"] = "风", ["gust"] = "阵风", ["rain"] = "雨", ["drizzle"] = "细雨",
        ["downpour"] = "暴雨", ["thunder"] = "雷", ["storm"] = "暴风雨", ["hail"] = "冰雹",
        ["fire_crackle"] = "篝火", ["campfire"] = "篝火", ["crackle"] = "噼啪",
        ["bubble"] = "气泡", ["underwater"] = "水下", ["cave"] = "洞穴", ["desert"] = "沙漠",

        // 生物
        ["bird"] = "鸟", ["insect"] = "昆虫", ["bee"] = "蜜蜂", ["fly"] = "苍蝇",
        ["frog"] = "青蛙", ["dog"] = "狗", ["cat"] = "猫", ["horse"] = "马",
        ["wolf"] = "狼", ["cow"] = "牛", ["sheep"] = "羊", ["chicken"] = "鸡",
        ["crowd"] = "人群", ["voice"] = "人声", ["breath"] = "呼吸", ["laugh"] = "笑",
        ["cry"] = "哭", ["scream"] = "尖叫", ["whisper"] = "低语", ["shout"] = "喊叫",
        ["baby"] = "婴儿", ["child"] = "儿童", ["female"] = "女声", ["male"] = "男声",

        // 机械 / 科技
        ["machine"] = "机械", ["engine"] = "引擎", ["motor"] = "马达", ["servo"] = "伺服",
        ["gear"] = "齿轮", ["hydraulic"] = "液压", ["factory"] = "工厂", ["hammer"] = "锤击",
        ["anvil"] = "铁砧", ["press"] = "压力机", ["steam"] = "蒸汽", ["pneumatic"] = "气动",
        ["robot"] = "机器人", ["laser"] = "激光", ["alien"] = "外星", ["space"] = "太空",
        ["computer"] = "电脑", ["keyboard"] = "键盘", ["typing"] = "打字", ["printer"] = "打印机",

        // 电子 / UI
        ["ui"] = "界面", ["click"] = "点击", ["button"] = "按钮", ["toggle"] = "开关",
        ["notify"] = "提示", ["notification"] = "通知", ["alert"] = "警报", ["alarm"] = "警报",
        ["error"] = "错误", ["success"] = "成功", ["coin"] = "金币", ["level"] = "升级",
        ["chime"] = "铃声", ["bell"] = "钟", ["gong"] = "锣", ["clock"] = "钟表",
        ["glitch"] = "故障", ["digital"] = "数字", ["static"] = "电流", ["beep"] = "哔声",
        ["synth"] = "合成器", ["loop"] = "循环", ["looping"] = "循环",

        // 音乐
        ["music"] = "音乐", ["piano"] = "钢琴", ["guitar"] = "吉他", ["bass"] = "贝斯",
        ["drum"] = "鼓", ["drums"] = "鼓组", ["strings"] = "弦乐", ["choir"] = "合唱",
        ["pad"] = "铺底", ["drone"] = "长音", ["note"] = "音符", ["chord"] = "和弦",

        // 交通
        ["car"] = "汽车", ["truck"] = "卡车", ["bus"] = "公交", ["bike"] = "自行车",
        ["plane"] = "飞机", ["jet"] = "喷气机", ["helicopter"] = "直升机", ["train"] = "火车",
        ["subway"] = "地铁", ["horn"] = "喇叭", ["siren"] = "警笛", ["brake"] = "刹车",
        ["tire"] = "轮胎", ["skid"] = "打滑", ["traffic"] = "车流",

        // 恐怖 / 影视套路
        ["horror"] = "恐怖", ["creepy"] = "阴森", ["eerie"] = "诡异", ["scary"] = "惊悚",
        ["zombie"] = "僵尸", ["ghost"] = "鬼魂", ["growl"] = "低吼", ["monster"] = "怪物",
        ["epic"] = "史诗", ["trailer"] = "预告片", ["cinematic"] = "电影感", ["dark"] = "黑暗",
        ["tension"] = "紧张", ["suspense"] = "悬念", ["dread"] = "恐惧",

        // 常用修饰
        ["short"] = "短", ["long"] = "长", ["soft"] = "柔和", ["hard"] = "硬",
        ["heavy"] = "重", ["light"] = "轻", ["deep"] = "低沉", ["high"] = "高频",
        ["low"] = "低频", ["wet"] = "湿", ["dry"] = "干", ["clean"] = "干净",
        ["dirty"] = "脏", ["distorted"] = "失真", ["reverse"] = "倒放", ["processed"] = "处理过",
        ["raw"] = "原始", ["small"] = "小", ["big"] = "大", ["fast"] = "快", ["slow"] = "慢",
    };

    public sealed record Translation(string Source, string Result, int Matched, int Tokens);

    /// <summary>把命名翻成中文；一个词都认不出时返回空字符串。</summary>
    public static Translation Translate(string displayName)
    {
        var src = displayName ?? "";
        var tokens = Tokenize(src);

        if (tokens.Count == 0) return new Translation(src, "", 0, 0);

        var parts = new List<string>();
        int matched = 0;

        foreach (var t in tokens)
        {
            if (int.TryParse(t, out _)) { parts.Add(t); continue; }         // 数字原样

            if (Dict.TryGetValue(t, out var zh))
            {
                matched++;
                parts.Add(zh);
            }
            else parts.Add(t);                                              // 认不出就留着
        }

        return new Translation(src, string.Join(" ", parts).Trim(), matched, tokens.Count);
    }

    /// <summary>拆词：下划线 / 短横 / 空格 / 驼峰 / 数字边界。</summary>
    public static List<string> Tokenize(string s)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(s)) return list;

        var sb = new StringBuilder();

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];

            if (c == '_' || c == '-' || c == '.' || c == '/' || char.IsWhiteSpace(c))
            {
                Flush();
                continue;
            }

            if (sb.Length > 0)
            {
                char prev = sb[^1];
                bool camel = char.IsUpper(c) && char.IsLower(prev);

                // 连续大写接一个小写（"AERODoor" → "AERO" + "Door"）
                if (!camel && char.IsUpper(c) && char.IsUpper(prev) && i + 1 < s.Length && char.IsLower(s[i + 1]))
                    camel = sb.Length > 1;
                bool digitBreak = char.IsDigit(c) != char.IsDigit(prev);

                if (camel || digitBreak) Flush();
            }

            sb.Append(c);
        }

        Flush();
        return list;

        void Flush()
        {
            if (sb.Length == 0) return;
            list.Add(sb.ToString());
            sb.Clear();
        }
    }

    /// <summary>词表里有多少条（给"关于词表"的提示用）。</summary>
    public static int DictSize => Dict.Count;
}
