// AI 建议 UCS：提示词构造 + 回复解析（纯函数，不联网也能测）。
// 这两步错了就会把"乱七八糟的分类"写进索引，所以先用单测钉住。
using SoundVault.App.Services;

namespace SoundVault.Tests;

internal static class UcsPromptTests
{
    public static void Run(Action<string, bool, string?> check)
    {
        var names = new[] { "AK47_BURST_2M_STE_01", "footsteps_gravel_run" };
        var cats = new[] { "GUNS", "FOLEY", "AMBIENCE", "WEAPONS" };

        // ① 提示词要带上一级分类清单和每一条素材（编号从 1 起）
        var prompt = UcsPrompt.Build(names, cats);
        check("提示词含分类清单", prompt.Contains("GUNS / FOLEY / AMBIENCE / WEAPONS"), null);
        check("提示词含第 1 条", prompt.Contains("1. AK47_BURST_2M_STE_01"), null);
        check("提示词含第 2 条", prompt.Contains("2. footsteps_gravel_run"), null);
        check("提示词要求 JSON", prompt.Contains("JSON 数组"), null);

        // ② 正常解析
        var ok = UcsPrompt.Parse("[{\"i\":1,\"cat\":\"GUNS\",\"sub\":\"步枪\"},{\"i\":2,\"cat\":\"FOLEY\",\"sub\":\"脚步\"}]", 2);
        check("纯数组：条数", ok.Count == 2, ok.Count.ToString());
        check("纯数组：内容", ok[0].Cat == "GUNS" && ok[0].Sub == "步枪", ok[0].ToString());

        // ③ 代码块 + 夹带解释
        var fenced = UcsPrompt.Parse("好的：```json\n[{\"i\":1,\"cat\":\"WEAPONS\",\"sub\":\"枪\"}]\n``` 完毕", 2);
        check("代码块：能解析", fenced.Count == 1 && fenced[0].Cat == "WEAPONS", fenced.Count.ToString());

        // ④ 越界序号 / 缺 cat 的条目要丢掉，不能污染
        var bad = UcsPrompt.Parse("[{\"i\":9,\"cat\":\"GUNS\",\"sub\":\"x\"},{\"i\":1,\"sub\":\"没分类\"}]", 2);
        check("坏的条目被丢掉", bad.Count == 0, bad.Count.ToString());

        // ⑤ 完全不是 JSON → 返回空（调用方提示"模型没给可用分类"）
        var junk = UcsPrompt.Parse("我觉得这是枪声", 2);
        check("非 JSON → 空", junk.Count == 0, junk.Count.ToString());
    }
}
