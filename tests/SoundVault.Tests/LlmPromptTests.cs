// LLM 翻译的纯函数（提示词构造 / 回复解析）：不联网也能测。
// 这是需求 4.10 第二层的地基，接上真模型之前先把"拼请求 + 解析回复"钉死。
using SoundVault.App.Services;

namespace SoundVault.Tests;

internal static class LlmPromptTests
{
    public static void Run(Action<string, bool, string?> check)
    {
        // ① 提示词里必须包含全部待译项，且序号/顺序一致
        var terms = new[] { "AK47 BURST 2M STE 01", "Gravel Trainers FullStep", "门 吱呀 打开" };
        var prompt = LlmPrompt.BuildPrompt(terms);

        check("提示词包含第 1 条", prompt.Contains("AK47 BURST 2M STE 01"), null);
        check("提示词包含第 3 条", prompt.Contains("门 吱呀 打开"), null);
        check("提示词声明条数", prompt.Contains("共 3 条"), prompt.Split('\n')[0]);
        check("提示词是 JSON 数组形状", prompt.Contains("[") && prompt.Contains("]"), null);

        // ② 正常 JSON 数组
        var ok = LlmPrompt.ParseTranslations("[\"AK47 点射2米立体声01\",\"砂砾 训练鞋 整步\",\"门 吱呀 打开\"]", 3);
        check("纯数组：第 1 条", ok[0] == "AK47 点射2米立体声01", ok[0]);
        check("纯数组：长度", ok.Length == 3, ok.Length.ToString());

        // ③ 带 ```json 代码块
        var fenced = LlmPrompt.ParseTranslations("```json\n[\"甲\",\"乙\",\"丙\"]\n```", 3);
        check("代码块：能解析", fenced[0] == "甲" && fenced[2] == "丙", string.Join("|", fenced));

        // ④ 前后有多余解释
        var chatty = LlmPrompt.ParseTranslations("好的，结果如下：[\"甲\",\"乙\"]希望有帮助。", 2);
        check("多话：能解析", chatty[0] == "甲" && chatty[1] == "乙", string.Join("|", chatty));

        // ⑤ 项数不足 → 缺的留空（调用方回落词表）
        var shortArr = LlmPrompt.ParseTranslations("[\"甲\"]", 3);
        check("缺项：留空", shortArr[0] == "甲" && shortArr[1] == "" && shortArr[2] == "", string.Join("|", shortArr));

        // ⑥ 完全不是 JSON → 逐行兜底
        var lines = LlmPrompt.ParseTranslations("甲\n乙\n丙", 3);
        check("非 JSON：逐行兜底", lines[0] == "甲" && lines[2] == "丙", string.Join("|", lines));

        // ⑦ 空输入不炸
        var empty = LlmPrompt.ParseTranslations("", 2);
        check("空回复：返回空串数组", empty.Length == 2 && empty[0] == "", string.Join("|", empty));
    }
}
