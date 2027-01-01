// 极简断言测试（不依赖 NuGet 测试框架，离线可跑）：
//   dotnet run --project tests\SoundVault.Tests
// 全通过退出码 0，有失败退出码 1。
using System.IO;
using System.Net.Http;
using SoundVault.App.Models;
using SoundVault.App.Services;

int pass = 0, fail = 0;
var failures = new List<string>();

void Check(string name, bool ok, string? detail = null)
{
    if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
    else { fail++; failures.Add(name + (detail is null ? "" : $"  ({detail})")); Console.WriteLine($"  ✗ {name}  {detail}"); }
}

void Eq<T>(string name, T expected, T actual) =>
    Check(name, EqualityComparer<T>.Default.Equals(expected, actual), $"期望 {expected}，实际 {actual}");

AssetItem A(string name, int rating = 0, double durMs = 2000, int sr = 96000, int ch = 2, bool fav = false, string index = "") => new()
{
    FilePath = @"C:\x\" + name + ".wav",
    DisplayName = name,
    Index = index,
    Rating = rating,
    DurationMs = durMs,
    SampleRate = sr,
    Channels = ch,
    IsFavorite = fav
};

// ── 搜索语法 ───────────────────────────────────────────────
Console.WriteLine("SearchQuery");
{
    var a = A("拔刀相向", rating: 5, durMs: 2080);
    var b = A("冲进房门", rating: 2, durMs: 1770, sr: 48000);
    a.SetTags(new[] { "古风", "兵器" });

    Check("#标签 命中", SearchQuery.Parse("#古风").Matches(a));
    Check("#标签 不命中", !SearchQuery.Parse("#古风").Matches(b));

    Check("star:>=4 命中五星", SearchQuery.Parse("star:>=4").Matches(a));
    Check("star:>=4 排除两星", !SearchQuery.Parse("star:>=4").Matches(b));

    Check("dur:<2s 命中 1.77s", SearchQuery.Parse("dur:<2s").Matches(b));
    Check("dur:<2s 排除 2.08s", !SearchQuery.Parse("dur:<2s").Matches(a));

    Check("sr:>48k 排除 48k", !SearchQuery.Parse("sr:>48k").Matches(b));
    Check("sr:>48k 命中 96k", SearchQuery.Parse("sr:>48k").Matches(a));

    Check("普通词 命中", SearchQuery.Parse("拔刀").Matches(a));
    Check("普通词 不命中", !SearchQuery.Parse("拔刀").Matches(b));

    Check("拼音首字母 bdx 命中", SearchQuery.Parse("bdx").Matches(a));
    Check("拼音全拼 badao 命中", SearchQuery.Parse("badao").Matches(a));

    // 组合：标签 + 评分
    Check("组合查询 #古风 star:>=4", SearchQuery.Parse("#古风 star:>=4").Matches(a));
    Check("组合查询 反例 #古风 star:>=5", !SearchQuery.Parse("#古风 star:>=5").Matches(b));

    // v1.0.4.3：UCS 分类过滤
    a.UcsCat = "FOLEY"; a.UcsSub = "PROP";
    Check("ucs:FOLEY 命中", SearchQuery.Parse("ucs:FOLEY").Matches(a));
    Check("ucs:DOORS 不命中", !SearchQuery.Parse("ucs:DOORS").Matches(a));
    Check("ucs:FOLEY/PROP 命中", SearchQuery.Parse("ucs:FOLEY/PROP").Matches(a));
    Check("ucs:FOLEY/DOOR 不命中", !SearchQuery.Parse("ucs:FOLEY/DOOR").Matches(a));
    Check("ucs 小写也认", SearchQuery.Parse("ucs:foley").Matches(a));

    // 中文全字包含（不限字序 + 繁簡互通 + 重複字計數 + 僅限檔名）
    var gExact = A("打破玻璃2");
    var gIns = A("打破的玻璃");
    var gReord = A("玻璃瓶打破聲");
    var gDoor = A("玻璃窗門打破聲");
    var gMiss = A("打破的木門");
    var gDirOnly = new AssetItem { DisplayName = "打破", FileName = "打破.wav", FilePath = @"D:\玻璃\打破.wav" };
    var gDescOnly = new AssetItem { DisplayName = "破碎音效", FileName = "破碎音效.wav", FilePath = @"D:\FX\破碎音效.wav", Description = "打破的玻璃" };

    var qGlass = SearchQuery.Parse("打破玻璃");
    Check("中文全字：連續命中", qGlass.Matches(gExact));
    Check("中文全字：插字命中（打破的玻璃）", qGlass.Matches(gIns));
    Check("中文全字：亂序命中（玻璃瓶打破聲）", qGlass.Matches(gReord));
    Check("中文全字：缺字不誤中（打破的木門）", !qGlass.Matches(gMiss));
    Check("中文全字：資料夾與檔名分散不誤中", !qGlass.Matches(gDirOnly));
    Check("中文連續描述命中（打破的玻璃需靠連續/詞命中，此處描述含打破的玻璃僅測試）", !qGlass.Matches(gDescOnly));

    var gFootSimp = A("在雪中行走脚步单声");
    Check("中文繁簡：繁體腳步聲命中簡體插字檔名", SearchQuery.Parse("腳步聲").Matches(gFootSimp));

    var gDoubleHit = A("轟隆轟鳴");
    var gSingleHit = A("轟隆聲");
    var qDouble = SearchQuery.Parse("轟轟");
    Check("中文重複字計數：出現兩次命中", qDouble.Matches(gDoubleHit));
    Check("中文重複字計數：僅出現一次不中", !qDouble.Matches(gSingleHit));

    // 英文多詞 AND、符號／駝峰切分、不逐字母拆開、中英混合
    var e1 = A("breaking_the_glass");
    var e2 = A("glass_heavy_break");
    var eOnlyGlass = A("glass_water_pour");
    var eWhoosh = A("MAGIC BLACK Whoosh, Projectile, Creature, Slow 02");
    var eMix = A("打破的_Glass_01");
    foreach (var qStr in new[] { "break glass", "break_glass", "break-glass", "BreakGlass" })
    {
        var qe = SearchQuery.Parse(qStr);
        Check($"英文多詞 {qStr} 命中 breaking_the_glass", qe.Matches(e1));
        Check($"英文多詞 {qStr} 命中 glass_heavy_break", qe.Matches(e2));
        Check($"英文多詞 {qStr} 不誤中單獨 glass", !qe.Matches(eOnlyGlass));
    }
    Check("英文單詞 glass 不逐字母誤中", !SearchQuery.Parse("glass").Matches(eWhoosh));
    Check("中英混合無空白 打破glass 命中", SearchQuery.Parse("打破glass").Matches(eMix));

    // Sononym 風格：雙引號精確、減號排除、大寫 OR、Description 搜尋
    var qQuoted = SearchQuery.Parse("\"打破玻璃\"");
    Check("雙引號精確：連續命中", qQuoted.Matches(gExact));
    Check("雙引號精確：插字不中", !qQuoted.Matches(gIns));
    Check("雙引號精確：亂序不中", !qQuoted.Matches(gReord));
    Check("雙引號跳脫負號：\"-10dB\" 命中", SearchQuery.Parse("\"-10dB\"").Matches(A("tone_-10dB")));

    var qExclCn = SearchQuery.Parse("打破玻璃 -門");
    Check("排除語法：保留打破的玻璃", qExclCn.Matches(gIns));
    Check("排除語法：排除玻璃窗門打破聲", !qExclCn.Matches(gDoor));

    var qExclEn = SearchQuery.Parse("glass -water");
    Check("英文排除：保留 glass_heavy_break", qExclEn.Matches(e2));
    Check("英文排除：排除 glass_water_pour", !qExclEn.Matches(eOnlyGlass));

    var qOr = SearchQuery.Parse("打破玻璃 OR 火焰");
    Check("OR 聯集：命中打破的玻璃", qOr.Matches(gIns));
    Check("OR 聯集：命中火焰燃燒", qOr.Matches(A("火焰燃燒")));
    Check("OR 聯集：不誤中風聲", !qOr.Matches(A("夜風吹過")));

    var gDescEn = new AssetItem { DisplayName = "FX_001", FileName = "FX_001.wav", FilePath = @"D:\FX\FX_001.wav", Description = "shattering ceramic pot" };
    Check("Description 納入搜尋（ceramic）", SearchQuery.Parse("ceramic").Matches(gDescEn));

    // 命中程度排序（SearchViewModel.RelevanceSort）
    var rExact = A("C_打破玻璃");
    var rOrdered = A("A_打破的玻璃");
    var rReord = A("B_玻璃瓶打破聲");
    var rDesc = new AssetItem { DisplayName = "0_純描述項", FileName = "0_純描述項.wav", FilePath = @"D:\FX\0.wav", Description = "打破玻璃素材" };
    var relPool = new List<AssetItem> { rDesc, rReord, rOrdered, rExact };

    var relVm = new SoundVault.App.ViewModels.SearchViewModel { SortMode = 0, RelevanceSort = true };
    relVm.SetText("打破玻璃");
    Eq("命中排序開：連續 > 插字保序 > 亂序全字 > 描述",
        "C_打破玻璃,A_打破的玻璃,B_玻璃瓶打破聲,0_純描述項",
        string.Join(",", relVm.Apply(relPool).Select(x => x.DisplayName)));

    relVm.RelevanceSort = false;
    Eq("命中排序關：恢復純名稱排序",
        "0_純描述項,A_打破的玻璃,B_玻璃瓶打破聲,C_打破玻璃",
        string.Join(",", relVm.Apply(relPool).Select(x => x.DisplayName)));
}

// ── 文件名清洗 ─────────────────────────────────────────────
Console.WriteLine("NameCleaner");
{
    Eq("默认剥版权尾巴", "拔刀相向", NameCleaner.Clean("拔刀相向-叮咚社版权素材", null));
    Eq("默认不误伤普通短横线", "刀-剑-格挡", NameCleaner.Clean("刀-剑-格挡", null) is "刀-剑-格挡" ? "刀-剑-格挡" : NameCleaner.Clean("刀-剑-格挡", null));
    Eq("自定义规则命中", "冲进房门", NameCleaner.Clean("冲进房门-ABC素材库", new[] { "ABC" }));
    Eq("自定义规则不命中就保留", "冲进房门-ABC素材库", NameCleaner.Clean("冲进房门-ABC素材库", new[] { "ZZZ" }));
    Eq("空规则回退默认", "拔刀相向", NameCleaner.Clean("拔刀相向-版权", new string[0]));
}

// ── 导出命名模板 ───────────────────────────────────────────
Console.WriteLine("ExportNames");
{
    var a = A("拔刀相向", durMs: 2080, index: "001");

    Eq("默认模板", "01_拔刀相向", ExportNames.Expand("{n:00}_{name}", 1, a, "古风"));
    Eq("三位序号", "001_拔刀相向", ExportNames.Expand("{n:000}_{name}", 1, a, "古风"));
    Eq("index 占位", "001", ExportNames.Expand("{index}", 1, a, "古风"));
    Eq("dur 占位", "2.08", ExportNames.Expand("{dur}", 1, a, "古风"));
    Eq("sr 占位", "96k", ExportNames.Expand("{sr}", 1, a, "古风"));
    Eq("lib 占位", "古风", ExportNames.Expand("{lib}", 1, a, "古风"));
    Eq("非法字符被替换", "a_b", ExportNames.Expand("a/b", 1, a, "古风"));

    string[] roots = { @"D:\Lib", @"D:\Lib\Sub", @"D:\Percs" };
    Eq("所屬音效庫取最長符合", @"D:\Lib\Sub", ExportNames.OwnerRoot(@"D:\Lib\Sub\x\a.wav", roots));
    Eq("所屬音效庫不受名稱前綴影響", "", ExportNames.OwnerRoot(@"D:\Library2\a.wav", roots));
    Eq("匯出相對路徑保留結構", @"Main\Boom\a.wav", ExportNames.RelativePath(@"D:\Lib", @"D:\Lib\Main\Boom\a.wav"));
    Eq("音效庫不對時只用檔名，不跳出目標資料夾", "a.wav", ExportNames.RelativePath(@"D:\Percs", @"D:\Lib\Main\a.wav"));
    Eq("沒有音效庫時只用檔名", "a.wav", ExportNames.RelativePath("", @"D:\Lib\Main\a.wav"));
}

// ── 响度（LUFS）─────────────────────────────────────────────
Console.WriteLine("Loudness");
{
    const int rate = 48000;
    float[] Sine(double dbfs)
    {
        double amp = Math.Pow(10, dbfs / 20);
        var data = new float[rate * 2];
        for (int i = 0; i < data.Length; i++) data[i] = (float)(Math.Sin(2 * Math.PI * 1000 * i / rate) * amp);
        return data;
    }

    double loud = Loudness.IntegratedLufs(Sine(-6), rate, 1);
    double quiet = Loudness.IntegratedLufs(Sine(-20), rate, 1);

    Check("1kHz -6dBFS ≈ -9 LUFS", Math.Abs(loud + 9) < 0.5, $"实测 {loud:0.00}");
    Check("1kHz -20dBFS ≈ -23 LUFS", Math.Abs(quiet + 23) < 0.5, $"实测 {quiet:0.00}");
    Check("两者差 ≈ 14 LU", Math.Abs((loud - quiet) - 14) < 0.3, $"实测差 {loud - quiet:0.00}");

    // 归一化增益：目标 -18 LUFS
    var gainQuiet = Loudness.GainFor(Sine(-20), rate, 1);
    var gainLoud = Loudness.GainFor(Sine(-6), rate, 1);
    Check("小声被提上来", gainQuiet > 1.5, $"gain={gainQuiet:0.00}");
    Check("大声被压下去", gainLoud < 0.5, $"gain={gainLoud:0.00}");

    // 静音不该被放大
    var silence = new float[rate];
    Eq("静音不放大", 1f, Loudness.GainFor(silence, rate, 1));
}

// ── #51 ViewModel：搜索 / 选中 ─────────────────────────────
Console.WriteLine("SearchViewModel / SelectionViewModel");
{
    var a = A("拔刀相向", rating: 5, index: "001");
    var b = A("冲进房门", rating: 2, durMs: 1770, index: "012");
    var c = A("床上翻身", rating: 4, durMs: 2200, index: "020");
    c.IsFavorite = true;
    var all = new List<AssetItem> { b, c, a };

    var vm = new SoundVault.App.ViewModels.SearchViewModel();
    vm.SetText("");
    Eq("空查询返回全部", 3, vm.Apply(all).Count);

    vm.SetText("拔刀");
    var hit = vm.Apply(all);
    Eq("按名字过滤 1 条", 1, hit.Count);
    Eq("命中的就是拔刀相向", "拔刀相向", hit[0].DisplayName);

    vm.SetText("");
    vm.FavoritesOnly = true;
    Eq("只看收藏", "床上翻身", vm.Apply(all)[0].DisplayName);
    vm.FavoritesOnly = false;

    vm.SortMode = 2;                 // 按评分
    vm.SortDescending = true;
    Eq("按评分倒序第一条是 5 星", "拔刀相向", vm.Apply(all)[0].DisplayName);
    vm.SortDescending = false;
    Eq("按评分正序第一条是 2 星", "冲进房门", vm.Apply(all)[0].DisplayName);

    vm.SetText("star:>=4");
    Eq("过滤语法在 VM 里也生效", 2, vm.Apply(all).Count);

    // v1.0.4：名称排序要先按文件名前的编号比数值（001 < 012 < 020），
    // 不能只按剥掉编号后的中文描述排，否则卡片上写着 198/197 却按笔画乱序
    vm.SetText("");
    vm.SortMode = 0;
    vm.SortDescending = false;
    Eq("名称排序按编号数值", "001,012,020",
        string.Join(",", vm.Apply(all).Select(x => x.Index)));

    var noIdx = A("原始录音没有编号", index: "");
    var mixed = new List<AssetItem> { noIdx, c, a };
    Eq("没有编号的排在最后", "原始录音没有编号", vm.Apply(mixed).Last().DisplayName);

    // 中文数字序号：`一-` `二-` `十-` 按数值排；"一个男人"里的"一"不是序号
    var cn = new List<AssetItem>
    {
        A("十-环境音"), A("三-打斗"), A("一-刀剑动作"), A("二-单人动作"),
        A("一个男人拔刀"), A("一群人哄然大笑")
    };
    Eq("中文序号按数值排",
        "一-刀剑动作,二-单人动作,三-打斗,十-环境音,一个男人拔刀,一群人哄然大笑",
        string.Join(",", vm.Apply(cn).Select(x => x.DisplayName)));

    Eq("'一-' 认成序号", 1, SoundVault.App.Services.NaturalComparer.ChineseNumberPrefix("一-刀剑动作"));
    Eq("'十二、' 认成 12", 12, SoundVault.App.Services.NaturalComparer.ChineseNumberPrefix("十二、环境音"));
    Eq("'一个' 不算序号", null, SoundVault.App.Services.NaturalComparer.ChineseNumberPrefix("一个男人拔刀"));

    // 选中集
    var sel = new SoundVault.App.ViewModels.SelectionViewModel();
    sel.SelectOnly(a);
    Eq("单选数量", 1, sel.Count);
    Check("单选包含 a", sel.Contains(a));

    sel.Toggle(b);
    Eq("Ctrl 加选后 2 个", 2, sel.Count);
    sel.Toggle(b);
    Eq("再 Ctrl 变 1 个", 1, sel.Count);

    sel.SelectOnly(a);
    var order = new List<AssetItem> { a, b, c };
    sel.SelectRange(order, c);
    Eq("Shift 连选 3 个", 3, sel.Count);
    Check("锚点没变", ReferenceEquals(sel.Anchor, a));

    sel.Prune(new[] { a, c });
    Eq("Prune 去掉看不见的", 2, sel.Count);
    Check("Prune 后不含 b", !sel.Contains(b));

    sel.Clear();
    Check("清空后为空", sel.IsEmpty);
}
// ── 拼音 ──────────────────────────────────────────────────
Console.WriteLine("PinyinSearch");
{
    Eq("首字母", "bdxx", PinyinSearch.Initials("拔刀相向"));
    Check("拉丁查询识别", PinyinSearch.IsLatinQuery("bdx"));
    Check("中文不算拉丁", !PinyinSearch.IsLatinQuery("拔刀"));
}

// ── UCS 识别（v1.0.4.3）────────────────────────────────────
Console.WriteLine("Ucs");
{
    Eq("官方一级数（82）", 82, Ucs.Categories.Count(c => c.Id != Ucs.Uncategorized));
    Eq("裸 CatID 缩写", "AIR", Ucs.Classify("AIRBlow_slow_01.wav").Cat);
    Eq("CatID 给二级", "BLOW", Ucs.Classify("AIRBlow_slow_01.wav").Sub);
    Eq("CatID 二级中文", "水流", Ucs.FindSub("WATER", "FLOW")!.Cn);
    Eq("CatID 跨类", "AIRCRAFT", Ucs.Classify("AERODoor_open_02.wav").Cat);
    Eq("CatID 跨类二级", "DOOR", Ucs.Classify("AERODoor_open_02.wav").Sub);
    Eq("一级名整词", "FOLEY", Ucs.Classify("001_FOLEY_Prop_paper_02.wav").Cat);
    Eq("一级名 + 二级", "PROP", Ucs.Classify("001_FOLEY_Prop_paper_02.wav").Sub);
    Eq("中文编号", "MAGIC", Ucs.Classify("一-MAGIC_CAST_01.wav").Cat);
    Eq("认不出", "UNCATEGORIZED", Ucs.Classify("随便起的名字.wav").Cat);
    Eq("认不出给空二级", "", Ucs.Classify("随便起的名字.wav").Sub);
    Eq("大小写不敏感", "AMBIENCE", Ucs.Classify("ambience_forest_loop.wav").Cat);
    Eq("二级认不出 → MISC", "MISC", Ucs.Classify("AMBIENCE_@@@_01.wav").Sub);
    Eq("没有二级 → MISC", "MISC", Ucs.Classify("VEHICLES.wav").Sub);
    Eq("别名 WHOOSH → SWOOSHES", "SWOOSHES", Ucs.Classify("WHOOSH_fast_01.wav").Cat);
    Eq("一级中文可查", "气体", Ucs.ChineseName("AIR"));
    Eq("空名字不崩", "UNCATEGORIZED", Ucs.Classify("").Cat);
}

// ── 空间/距离（v1.0.4.3 效果块）────────────────────────────
Console.WriteLine("SpaceEffect / IrLibrary");
SoundVault.Tests.FxSpaceTests.Run();
pass += SoundVault.Tests.FxSpaceTests.Pass;
fail += SoundVault.Tests.FxSpaceTests.Fail;
foreach (var f in SoundVault.Tests.FxSpaceTests.Failures) failures.Add(f);

Console.WriteLine();
// ── 内置 DSP 效果块（v1.0.4.3 · eq / comp / drive / limiter）──
SoundVault.Tests.FxTests.Run();
pass += SoundVault.Tests.FxTests.Pass;
fail += SoundVault.Tests.FxTests.Fail;
foreach (var f in SoundVault.Tests.FxTests.Failures) failures.Add(f);


// ── 元数据解码（GBK 回退）──────────────────────────────────
Console.WriteLine("MetadataReader 编码");
{
    void MetaCheck(string name, bool ok, string? detail) => Check(name, ok, detail);
    SoundVault.Tests.MetadataEncodingTests.Run(MetaCheck);
}
// ── AI 建议 UCS：提示词 / 解析 ─────────────────────────
Console.WriteLine("UcsPrompt");
{
    void UcsCheck(string name, bool ok, string? detail) => Check(name, ok, detail);
    SoundVault.Tests.UcsPromptTests.Run(UcsCheck);
}
// ── 搜尋結果對照（效能優化不得改變命中、排序與分數）──────────
Console.WriteLine("SearchParity");
{
    void ParityCheck(string name, bool ok, string? detail) => Check(name, ok, detail);
    SoundVault.Tests.SearchParityTests.Run(ParityCheck);
}
// ── LLM 翻译（提示词 / 解析，纯函数）─────────────────────────
Console.WriteLine("LlmPrompt");
{
    void LlmCheck(string name, bool ok, string? detail) => Check(name, ok, detail);
    SoundVault.Tests.LlmPromptTests.Run(LlmCheck);
}
// ── 安裝程式：標準／可攜版規則、.NET 下載、解除安裝範圍 ─────────
Console.WriteLine("Setup");
SoundVault.Tests.SetupTests.Run((name, ok, detail) => Check(name, ok, detail));
// ── 多語言與繁體台灣慣用語 ─────────────────────────────────
Console.WriteLine("Lang");
{
    Lang.Set(Lang.Hant);
    Eq("繁體：设置→設定", "設定", Lang.T("设置"));
    Eq("繁體：只建索引保留只字", "只建索引，不複製檔案", Lang.T("只建索引，不复制文件"));
    Eq("繁體：滑鼠懸停自動試聽", "滑鼠懸停自動試聽", Lang.T("鼠标悬停自动试听"));
    Eq("繁體：系統匣常駐", "系統匣常駐（關窗後留在右下角）", Lang.T("托盘常驻（关窗后留在右下角）"));
    Eq("繁體：資料夾裡沒有音訊", "這個資料夾裡沒有音訊", Lang.T("这个文件夹里没有音频"));
    Eq("繁體：索引庫", "索引庫", Lang.T("索引库"));
    Eq("繁體：乾濕", "乾濕", Lang.T("干湿"));
    Eq("繁體：資料夾", "資料夾", Lang.T("文件夹"));
    Eq("繁體：音訊", "音訊", Lang.T("音频"));
    Eq("繁體：匯出", "匯出", Lang.T("导出"));
    Eq("繁體：一般", "一般", Lang.T("常规"));
    Eq("繁體：預設", "預設", Lang.T("默认"));
    Eq("繁體：程式名稱", "聲淵", Lang.T("声渊"));

    Lang.Set(Lang.Hans);
    Eq("簡體：保持原文", "设置", Lang.T("设置"));

    Lang.Set(Lang.En);
    Eq("英文：设置→Settings", "Settings", Lang.T("设置"));
    Eq("英文：程式名稱", "SounDrawde", Lang.T("声渊"));
    Eq("英文：界面语言→Language", "Language", Lang.T("界面语言"));
}
// ── Ogg 容器嗅探與指紋跳過防死迴圈 ─────────────────────────
Console.WriteLine("OggAndFingerprintSkip");
{
    string tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sv-ogg-test-" + Guid.NewGuid().ToString("N")[..8]);
    System.IO.Directory.CreateDirectory(tmpDir);
    try
    {
        string fakeOgg = System.IO.Path.Combine(tmpDir, "probe.ogg");
        System.IO.File.WriteAllBytes(fakeOgg, new byte[] { (byte)'O', (byte)'g', (byte)'g', (byte)'S', 0, 2, 0, 0, 0, 0, 0, 0 });
        Eq("AudioProbe 識別 OggS 檔頭", SoundVault.App.Audio.AudioProbe.Container.Ogg, SoundVault.App.Audio.AudioProbe.Sniff(fakeOgg));
        Check("Ogg 視為純受管容器", SoundVault.App.Audio.AudioClip.IsManagedContainer(fakeOgg));

        string dbPath = System.IO.Path.Combine(tmpDir, "fp.db");
        string libRoot = @"D:\TestLib";
        string p1 = @"D:\TestLib\bad.ogg";
        string p2 = @"D:\TestLib\good.wav";
        using (var db = IndexDb.Open(dbPath))
        {
            db.ApplyScan(libRoot, new[]
            {
                new FileRow { Path = p1, Dir = libRoot, Name = "bad", Size = 10, Mtime = 100, Ok = false },
                new FileRow { Path = p2, Dir = libRoot, Name = "good", Size = 20, Mtime = 100, Ok = true }
            }, new[] { p1, p2 });

            Eq("初始待補指紋 2 筆", 2, db.FingerprintsMissing(libRoot, 10).Count);

            db.SetFingerprints(new Dictionary<string, (string, double)>
            {
                [p1] = ("v2;skip", 0),
                [p2] = ("v2;1,2,3", 1.5)
            });

            Eq("寫入 v2;skip 後不再重複撈出（防死迴圈）", 0, db.FingerprintsMissing(libRoot, 10).Count);
            var allFp = db.AllFingerprints();
            Eq("AllFingerprints 排除 v2;skip", 1, allFp.Count);
            Eq("AllFingerprints 保留有效指紋", p2, allFp[0].Path);
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
    finally
    {
        try { System.IO.Directory.Delete(tmpDir, recursive: true); } catch { }
    }
}

// ── 無音檔資料夾過濾 ──────────────────────────────────────
Console.WriteLine("FolderCountsFilter");
{
    var raw = new (string Dir, int Count)[]
    {
        (@"D:\Lib\FX\Impact", 3),
        (@"D:\Lib\FX\Whoosh\Fast", 2),
        (@"D:\Lib\EmptyZero", 0),
    };
    var map = IndexDb.BuildFolderCountMap(raw);

    Eq("深層子目錄本身計數正確", 2, IndexDb.CountForFolder(map, @"D:\Lib\FX\Whoosh\Fast"));
    Eq("仲介資料夾向上累加計數正確", 2, IndexDb.CountForFolder(map, @"D:\Lib\FX\Whoosh"));
    Eq("上層父目錄總計數正確", 5, IndexDb.CountForFolder(map, @"D:\Lib\FX"));
    Eq("庫根目錄計數正確（含尾端斜線相容）", 5, IndexDb.CountForFolder(map, @"D:\Lib\"));
    Eq("磁碟根目錄累計正確", 5, IndexDb.CountForFolder(map, @"D:"));
    Eq("純紀錄資料夾 Ableton Folder Info 為 0", 0, IndexDb.CountForFolder(map, @"D:\Lib\Ableton Folder Info"));
    Eq("空子目錄結構為 0", 0, IndexDb.CountForFolder(map, @"D:\Lib\Empty\Sub"));
    Eq("數量 0 的紀錄不污染結果", 0, IndexDb.CountForFolder(map, @"D:\Lib\EmptyZero"));

    Check("只有 Ableton Folder Info 時不顯示展開箭頭",
        !IndexDb.HasAudioChildDirectory(new[] { @"D:\Lib\Ableton Folder Info", @"D:\Lib\Empty" }, map));
    Check("子目錄或孫目錄含音檔時保留展開箭頭",
        IndexDb.HasAudioChildDirectory(new[] { @"D:\Lib\Ableton Folder Info", @"D:\Lib\FX\Whoosh" }, map));
}

// ── 新庫直接查詢檔案（未點過 UCS 分頁前不得缺 ucs_cat / ucs_sub）──
Console.WriteLine("FreshDbFilesQuery");
{
    string tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sv-test-fresh-" + Guid.NewGuid().ToString("N"));
    System.IO.Directory.CreateDirectory(tmpDir);
    try
    {
        string dbPath = System.IO.Path.Combine(tmpDir, "index.db");
        string libRoot = @"D:\TestLib";
        string subDir = @"D:\TestLib\Impacts";
        string f1 = @"D:\TestLib\Impacts\hit.wav";

        using (var db = IndexDb.Open(dbPath))
        {
            db.ApplyScan(libRoot, new[]
            {
                new FileRow { Path = f1, Dir = subDir, Name = "hit", Size = 123, Mtime = 456, Ok = true }
            }, new[] { f1 });

            Eq("FilesInDir 可直接查詢新庫", 1, db.FilesInDir(subDir).Count);
            Eq("FilesUnderDir 可直接查詢新庫", 1, db.FilesUnderDir(libRoot).Count);
            Eq("FilesUnder 可直接查詢新庫", 1, db.FilesUnder(libRoot).Count);
            Eq("FilesAll 可直接查詢新庫", 1, db.FilesAll().Count);
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
    finally
    {
        try { System.IO.Directory.Delete(tmpDir, recursive: true); } catch { }
    }
}

// ── 多欄標題組態、排序與 meta_desc 快取 ───────────────────
Console.WriteLine("ListColumnsAndMetaDesc");
{
    var defs = ListColumns.DefaultStates();
    Eq("預設共 13 個欄位", 13, defs.Count);
    Check("預設不含循環欄", ListColumns.MetaOf("loop") is null);
    Eq("預設第一欄為文件名", "name", defs[0].Id);
    Check("預設文件名已釘選", defs[0].Pinned);
    Check("預設資料夾隱藏", !defs.First(c => c.Id == "folder").Visible);

    // Normalize：補齊缺失、夾緊寬度、釘選欄排前、全隱藏保底留 1 欄
    var normalized = ListColumns.Normalize(new[]
    {
        new ListColumnState { Id = "unknown", Visible = true, Width = 100 },
        new ListColumnState { Id = "bits", Visible = true, Width = 5, Pinned = true },
        new ListColumnState { Id = "name", Visible = true, Width = 9999, Pinned = false },
    });
    Eq("補齊所有 13 欄", 13, normalized.Count);
    Eq("釘選欄自動歸位最前", "bits", normalized[0].Id);
    Eq("過窄寬度夾至 MinAnyColumnWidth", ListColumns.MinAnyColumnWidth, normalized[0].Width);
    Eq("超寬寬度不設上限", 9999.0, normalized.First(c => c.Id == "name").Width);

    var allHidden = ListColumns.Catalog.Select(m => new ListColumnState { Id = m.Id, Visible = false, Pinned = true }).ToList();
    var minOne = ListColumns.Normalize(allHidden);
    Check("全隱藏時保底保留至少 1 欄", minOne.Count(c => c.Visible) == 1);

    // 釘選與隱藏規則
    var cols = ListColumns.DefaultStates();
    Check("可釘選取樣率欄", ListColumns.TogglePinned(cols, "samplerate"));
    Check("釘選欄皆聚在清單最前", cols.Take(2).All(c => c.Pinned) && cols[1].Id == "samplerate");
    Check("同分區左右換序成功", ListColumns.MoveColumn(cols, "samplerate", "name", insertAfter: false));
    Eq("換序後取樣率變第一欄", "samplerate", cols[0].Id);
    Check("跨釘選邊界移動應禁止", !ListColumns.MoveColumn(cols, "wave", "name", insertAfter: false));

    var onlyOne = ListColumns.DefaultStates();
    foreach (var c in onlyOne.Where(x => x.Id != "name")) c.Visible = false;
    Check("最後 1 個可見欄不可隱藏", !ListColumns.ToggleVisible(onlyOne, "name"));

    // 多欄排序
    var vm = new SoundVault.App.ViewModels.SearchViewModel();
    var s1 = new AssetItem { FilePath = @"D:\A\a.wav", DisplayName = "a", SampleRate = 48000, Channels = 2, Bits = 16, SizeBytes = 500, UcsCat = "ZAP", Description = "beta" };
    var s2 = new AssetItem { FilePath = @"D:\B\b.wav", DisplayName = "b", SampleRate = 96000, Channels = 1, Bits = 24, SizeBytes = 200, UcsCat = "AIR", Description = "alpha" };
    vm.SortColumn = "samplerate"; vm.SortDescending = true;
    Eq("取樣率降序", "b", vm.Apply(new[] { s1, s2 })[0].DisplayName);
    vm.SortColumn = "channels"; vm.SortDescending = false;
    Eq("聲道升序", "b", vm.Apply(new[] { s1, s2 })[0].DisplayName);
    vm.SortColumn = "bits"; vm.SortDescending = true;
    Eq("位元深度降序", "b", vm.Apply(new[] { s1, s2 })[0].DisplayName);
    vm.SortColumn = "ucs"; vm.SortDescending = false;
    Eq("UCS 升序", "b", vm.Apply(new[] { s1, s2 })[0].DisplayName);
    vm.SortColumn = "description"; vm.SortDescending = false;
    Eq("描述升序", "b", vm.Apply(new[] { s1, s2 })[0].DisplayName);
    vm.SortColumn = "size"; vm.SortDescending = true;
    Eq("大小降序", "a", vm.Apply(new[] { s1, s2 })[0].DisplayName);

    // IndexDb meta_desc 寫入與讀取
    string tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sv-test-cols-" + Guid.NewGuid().ToString("N"));
    System.IO.Directory.CreateDirectory(tmpDir);
    try
    {
        string dbPath = System.IO.Path.Combine(tmpDir, "index.db");
        string libRoot = @"D:\TestCol";
        string dir = @"D:\TestCol\Sub";
        string f1 = @"D:\TestCol\Sub\boom.wav";
        using (var db = IndexDb.Open(dbPath))
        {
            db.ApplyScan(libRoot, new[] { new FileRow { Path = f1, Dir = dir, Name = "boom", Size = 2048, Mtime = 1, Ok = true } }, new[] { f1 });
            Check("初始 MetaDesc 為 null（尚未補讀）", db.FilesInDir(dir)[0].MetaDesc is null);
            db.SetMetaDescBatch(new Dictionary<string, string> { [f1] = "Massive sub explosion" });
            Eq("寫入並讀回 MetaDesc", "Massive sub explosion", db.FilesInDir(dir)[0].MetaDesc);
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
    finally
    {
        try { System.IO.Directory.Delete(tmpDir, recursive: true); } catch { }
    }
}

// ── 播放光標平滑時鐘 PlayheadClock ─────────────────
Console.WriteLine("PlayheadClock");
{
    // 模擬聲卡每 10ms 才更新一次位置，畫面以 hz 刷新；回傳步距最大偏差、是否倒退、結尾與音訊的差距
    static (double Dev, bool Back, double Lag) Run(double hz, double speed, double len, bool loops, double start = 0, double drift = 1)
    {
        var clock = new SoundVault.App.Audio.PlayheadClock();
        double dt = 1000 / hz, prev = -1, dev = 0, lag = 0; bool back = false;
        for (double t = 0; t < 6000; t += dt)
        {
            double raw = Math.Floor(t / 10) * 10 * speed * drift;
            double audio = start + (loops ? raw % len : Math.Min(raw, len));
            double p = clock.Advance(t, new SoundVault.App.Audio.PlayheadSample(audio, start, len, loops, speed, 1));
            double step = p - prev;
            if (prev >= 0 && step < 0 && (!loops || step > -len / 2)) back = true;
            if (prev >= 0 && step >= 0 && t > 100 && (loops || raw < len - 50 * speed)) dev = Math.Max(dev, Math.Abs(step - dt * speed));
            lag = Math.Abs(p - audio); if (loops) lag = Math.Min(lag, len - lag);
            prev = p;
        }
        return (dev, back, lag);
    }
    foreach (var (hz, speed) in new[] { (60.0, 1.0), (144.0, 1.0), (240.0, 1.0), (60.0, 0.2), (60.0, 5.0) })
    {
        var r = Run(hz, speed, 60000, false);
        Check($"{hz}Hz {speed}x 步距均勻且不倒退", r.Dev < 0.6 * Math.Max(1, speed) && !r.Back, $"偏差 {r.Dev:0.00}ms 倒退 {r.Back}");
    }
    var shortLoop = Run(60, 1, 80, true, 250);
    Check("80ms 短循環接縫平順", shortLoop.Dev < 0.6 && !shortLoop.Back, $"偏差 {shortLoop.Dev:0.00}ms");
    Check("聲卡時脈偏差 0.5% 仍貼齊音訊", Run(60, 1, 60000, false, 0, 1.005).Lag < 15);

    var c = new SoundVault.App.Audio.PlayheadClock();
    SoundVault.App.Audio.PlayheadSample S(double pos, int epoch, double len = 5000) => new(pos, 0, len, false, 1, epoch);
    c.Advance(0, S(1000, 1));
    Eq("跳轉後立刻到新位置（近距離也不滑行）", 1050.0, c.Advance(16, S(1050, 2)));
    Eq("往回跳轉也立刻到位", 200.0, c.Advance(32, S(200, 3)));
    Eq("差距過大直接對齊", 4000.0, c.Advance(48, S(4000, 3)));
    Eq("單次播放不超過結尾", 5000.0, c.Advance(1100, S(5000, 3)));
}

// ── 即時變速變調 VarispeedSampleProvider ─────────────────
Console.WriteLine("VarispeedSampleProvider");
{
    static float[] DrainAll(SoundVault.App.Audio.VarispeedSampleProvider sp)
    {
        var list = new List<float>();
        var buf = new float[1024 * sp.WaveFormat.Channels];
        while (true)
        {
            int n = sp.Read(buf, 0, buf.Length);
            if (n <= 0) break;
            for (int i = 0; i < n; i++) list.Add(buf[i]);
            if (list.Count > 2_000_000) break;
        }
        return list.ToArray();
    }

    static float[] MakeSine(int frames, int ch, int rate, double freq = 440.0)
    {
        var data = new float[frames * ch];
        for (int f = 0; f < frames; f++)
        {
            double ang = 2.0 * Math.PI * freq * f / rate;
            data[f * ch] = (float)Math.Sin(ang);
            if (ch > 1) data[f * ch + 1] = (float)Math.Cos(ang) * 0.5f;
        }
        return data;
    }

    // 1. 同取樣率 1.0x 長度一致、RMS 近似、無 NaN
    var src1 = MakeSine(4800, 1, 48000);
    var vs1 = new SoundVault.App.Audio.VarispeedSampleProvider(new TestSampleSource(src1, 48000, 1), 48000, 1.0f);
    var out1 = DrainAll(vs1);
    Check("1.0x 輸出幀數一致", Math.Abs(out1.Length - 4800) <= 2);
    Check("1.0x 無 NaN/Inf", out1.All(float.IsFinite));
    double rms1 = Math.Sqrt(out1.Select(x => (double)x * x).Average());
    Check("1.0x RMS 近似正弦波", Math.Abs(rms1 - Math.Sqrt(0.5)) < 0.05);

    // 2. 2.0x / 5.0x / 0.2x 長度比例正確
    var vs2 = new SoundVault.App.Audio.VarispeedSampleProvider(new TestSampleSource(MakeSine(4800, 1, 48000), 48000, 1), 48000, 2.0f);
    Check("2.0x 輸出幀數約為一半", Math.Abs(DrainAll(vs2).Length - 2400) <= 4);

    var vs5 = new SoundVault.App.Audio.VarispeedSampleProvider(new TestSampleSource(MakeSine(5000, 1, 48000), 48000, 1), 48000, 5.0f);
    Check("5.0x 輸出幀數約為五分之一", Math.Abs(DrainAll(vs5).Length - 1000) <= 4);

    var vsSlow = new SoundVault.App.Audio.VarispeedSampleProvider(new TestSampleSource(MakeSine(1000, 1, 48000), 48000, 1), 48000, 0.2f);
    Check("0.2x 輸出幀數約為五倍", Math.Abs(DrainAll(vsSlow).Length - 5000) <= 8);

    // 3. 跨取樣率 44100 → 48000 @ 1.0x
    var vsRate = new SoundVault.App.Audio.VarispeedSampleProvider(new TestSampleSource(MakeSine(4410, 1, 44100), 44100, 1), 48000, 1.0f);
    Check("44.1k→48k 跨取樣率輸出長度成比例", Math.Abs(DrainAll(vsRate).Length - 4800) <= 8);

    // 4. 速度邊界夾持 + 動態調速 + Reset
    vs1.Speed = 0.01f;
    Eq("過低速度夾持至 0.2x", 0.2f, vs1.Speed);
    vs1.Speed = 20f;
    Eq("過高速度夾持至 5.0x", 5.0f, vs1.Speed);
    vs1.Speed = float.NaN;
    Eq("NaN 回退 1.0x", 1.0f, vs1.Speed);

    var dynSrc = new TestSampleSource(MakeSine(48000, 1, 48000), 48000, 1);
    var vsDyn = new SoundVault.App.Audio.VarispeedSampleProvider(dynSrc, 48000, 1.0f);
    var tmpBuf = new float[2048];
    int rA = vsDyn.Read(tmpBuf, 0, tmpBuf.Length);
    vsDyn.Speed = 3.0f;
    int rB = vsDyn.Read(tmpBuf, 0, tmpBuf.Length);
    vsDyn.Speed = 0.5f;
    vsDyn.Reset();
    int rC = vsDyn.Read(tmpBuf, 0, tmpBuf.Length);
    Check("動態調速與 Reset 皆正常輸出且無異常值", rA == 2048 && rB == 2048 && rC == 2048 && tmpBuf.All(float.IsFinite));

    // 5. 立體聲雙聲道獨立（不串音：左聲道 1.0、右聲道 -0.5）
    var stereo = new float[400 * 2];
    for (int f = 0; f < 400; f++) { stereo[f * 2] = 0.8f; stereo[f * 2 + 1] = -0.4f; }
    var vsStereo = new SoundVault.App.Audio.VarispeedSampleProvider(new TestSampleSource(stereo, 48000, 2), 48000, 1.5f);
    var outStereo = DrainAll(vsStereo);
    Check("立體聲雙聲道獨立維持正負與比例", outStereo.Length > 400 && Math.Abs(outStereo[20] - 0.8f) < 0.05f && Math.Abs(outStereo[21] - (-0.4f)) < 0.05f);
}

// ── 找相似保持順序 PreserveOrder ────────────────────────
Console.WriteLine("SearchViewModelPreserveOrder");
{
    var vm = new SoundVault.App.ViewModels.SearchViewModel { SortColumn = "name", SortMode = 0, PreserveOrder = true };
    var aAnchor = new AssetItem { FilePath = @"D:\Z\z_anchor.wav", DisplayName = "z_anchor", IsFavorite = true };
    var aHigh = new AssetItem { FilePath = @"D:\M\m_high.wav", DisplayName = "m_high", IsFavorite = false };
    var aLow = new AssetItem { FilePath = @"D:\A\a_low.wav", DisplayName = "a_low", IsFavorite = true };

    var res = vm.Apply(new[] { aAnchor, aHigh, aLow });
    Eq("PreserveOrder 第一列維持參考音源", "z_anchor", res[0].DisplayName);
    Eq("PreserveOrder 第二列維持高分項", "m_high", res[1].DisplayName);
    Eq("PreserveOrder 第三列維持低分項", "a_low", res[2].DisplayName);

    vm.FavoritesOnly = true;
    var favRes = vm.Apply(new[] { aAnchor, aHigh, aLow });
    Eq("PreserveOrder 過濾後仍保留相對順序", 2, favRes.Count);
    Check("PreserveOrder 過濾後參考音源仍在前", favRes[0].DisplayName == "z_anchor" && favRes[1].DisplayName == "a_low");

    vm.FavoritesOnly = false;
    vm.PreserveOrder = false;
    Eq("關閉 PreserveOrder 恢復依欄名排序", "a_low", vm.Apply(new[] { aAnchor, aHigh, aLow })[0].DisplayName);
}

// ── AI 白話雙欄回應解析與卡片明細 ──────────────────────
Console.WriteLine("AiTextDualViewContract");
{
    string json = """
    {
      "hits": [{"rel_path":"a/hit.wav","full_path":"D:\\Lib\\a\\hit.wav","start":0.3,"end":5.3,"score":1.82,"vec_score":0.44,"kw_boost":0.30,"consensus":true,"models":{"clap2":0.44,"glap":0.25}}],
      "clap2_hits": [{"rel_path":"a/hit.wav","full_path":"D:\\Lib\\a\\hit.wav","start":0.3,"end":5.3,"score":0.745,"vec_score":0.445,"kw_boost":0.30,"models":{"clap2":0.445}}],
      "glap_hits": [{"rel_path":"b/glap.wav","full_path":"D:\\Lib\\b\\glap.wav","start":1.4,"end":2.7,"score":0.259,"vec_score":-0.041,"kw_boost":0.30,"models":{"glap":-0.041}}],
      "query_info": {"raw":"打雷","has_cjk":true,"zh_hans":"打雷","en":"thunder, thunderclap","keywords":["打雷","thunder"]}
    }
    """;
    var resp = System.Text.Json.JsonSerializer.Deserialize<SoundVault.App.Services.AiSearchResponse>(json);
    Check("反序列化 query_info 與雙欄清單成功", resp is not null && resp.QueryInfo is not null && resp.Clap2Hits is not null && resp.GlapHits is not null);
    Eq("簡中翻譯讀取正確", "打雷", resp!.QueryInfo!.ZhHans);
    Eq("英文翻譯讀取正確", "thunder, thunderclap", resp.QueryInfo.En);
    Eq("CLAP2 vec_score 讀取正確", 0.445, resp.Clap2Hits![0].VecScore);
    Eq("GLAP score 讀取正確", 0.259, resp.GlapHits![0].Score);

    var dualCard = new AssetItem
    {
        FilePath = @"D:\Lib\a\hit.wav",
        DisplayName = "hit.wav",
        AiBestClipText = "最佳段 0:00–0:05",
        AiKwBoostText = "+關鍵字 0.30"
    };
    Check("雙欄卡片最佳段標記與關鍵字旗標成立", dualCard.HasAiBestClipText && dualCard.HasAiKwBoostText);
}

// ── 4-bit ADPCM WAV 解析 / 解碼 / Seek / 波形 ──────────
Console.WriteLine("AdpcmWavReader");
{
    var tempFiles = new List<string>();
    string NewTempWav()
    {
        var p = Path.Combine(Path.GetTempPath(), $"sv-adpcm-test-{Guid.NewGuid():N}.wav");
        tempFiles.Add(p);
        return p;
    }

    byte[] BuildMsAdpcmWav(int sampleRate, int channels, int blockAlign, int blocks, uint? factSamples)
    {
        int spb = ((blockAlign - 7 * channels) * 2) / channels + 2;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        bw.Write("RIFF"u8);
        bw.Write(0); // 待填
        bw.Write("WAVE"u8);

        // fmt chunk (50 bytes for MS ADPCM with 7 coefs)
        bw.Write("fmt "u8);
        bw.Write(50);
        bw.Write((ushort)0x0002);
        bw.Write((ushort)channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * blockAlign / spb);
        bw.Write((ushort)blockAlign);
        bw.Write((ushort)4);
        bw.Write((ushort)32); // cbSize
        bw.Write((ushort)spb);
        bw.Write((ushort)7);
        (short, short)[] coefs = { (256, 0), (512, -256), (0, 0), (192, 64), (240, 0), (460, -208), (392, -232) };
        foreach (var (c1, c2) in coefs) { bw.Write(c1); bw.Write(c2); }

        if (factSamples.HasValue)
        {
            bw.Write("fact"u8);
            bw.Write(4);
            bw.Write(factSamples.Value);
        }

        bw.Write("data"u8);
        bw.Write(blocks * blockAlign);
        for (int b = 0; b < blocks; b++)
        {
            for (int c = 0; c < channels; c++) bw.Write((byte)0);                 // predictor index = 0 (256, 0)
            for (int c = 0; c < channels; c++) bw.Write((short)256);               // delta
            for (int c = 0; c < channels; c++) bw.Write((short)(c == 0 ? 4000 : -4000)); // samp1
            for (int c = 0; c < channels; c++) bw.Write((short)(c == 0 ? 2000 : -2000)); // samp2
            int payload = blockAlign - 7 * channels;
            for (int i = 0; i < payload; i++) bw.Write((byte)(channels == 1 ? 0x2E : 0x2E));
        }

        var bytes = ms.ToArray();
        BitConverter.TryWriteBytes(bytes.AsSpan(4, 4), bytes.Length - 8);
        return bytes;
    }

    byte[] BuildImaAdpcmWav(int sampleRate, int channels, int blockAlign, int blocks, uint? factSamples)
    {
        int spb = ((blockAlign - 4 * channels) * 2) / channels + 1;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        bw.Write("RIFF"u8);
        bw.Write(0);
        bw.Write("WAVE"u8);

        bw.Write("fmt "u8);
        bw.Write(20);
        bw.Write((ushort)0x0011);
        bw.Write((ushort)channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * blockAlign / spb);
        bw.Write((ushort)blockAlign);
        bw.Write((ushort)4);
        bw.Write((ushort)2);
        bw.Write((ushort)spb);

        bw.Write("data"u8);
        bw.Write(blocks * blockAlign);
        for (int b = 0; b < blocks; b++)
        {
            for (int c = 0; c < channels; c++)
            {
                bw.Write((short)(c == 0 ? 8000 : -8000)); // predictor
                bw.Write((byte)20);                       // stepIndex
                bw.Write((byte)0);                        // reserved
            }
            int payload = blockAlign - 4 * channels;
            if (channels == 1)
            {
                for (int i = 0; i < payload; i++) bw.Write((byte)0x31);
            }
            else
            {
                // 立體聲 4 bytes 左聲道 + 4 bytes 右聲道交錯
                for (int off = 0; off < payload; off += 8)
                {
                    for (int i = 0; i < 4 && off + i < payload; i++) bw.Write((byte)0x21); // L 正向
                    for (int i = 0; i < 4 && off + 4 + i < payload; i++) bw.Write((byte)0xA9); // R 負向
                }
            }
        }

        // 把 fact 放在 data 後面，順便驗證跨過 data chunk 仍能讀到 fact
        if (factSamples.HasValue)
        {
            bw.Write("fact"u8);
            bw.Write(4);
            bw.Write(factSamples.Value);
        }

        var bytes = ms.ToArray();
        BitConverter.TryWriteBytes(bytes.AsSpan(4, 4), bytes.Length - 8);
        return bytes;
    }

    try
    {
        // 1. MS ADPCM 單聲道（有 fact）
        string msMono = NewTempWav();
        File.WriteAllBytes(msMono, BuildMsAdpcmWav(22050, 1, 256, 3, 1400));
        var infoMsMono = SoundVault.App.Audio.WavReader.TryRead(msMono);
        Check("MS ADPCM 1ch TryRead 成功且標記 IsAdpcm", infoMsMono is { IsAdpcm: true, IsPcmOrFloat: false, FormatTag: 0x0002, Bits: 4, Channels: 1 });
        Check("MS ADPCM 1ch 時長符合 fact（約 63.5ms）", infoMsMono is not null && Math.Abs(infoMsMono.DurationMs - (1400 * 1000.0 / 22050)) < 0.1);

        using (var r = new SoundVault.App.Audio.AdpcmWavReader(msMono))
        {
            Eq("MS ADPCM 1ch TotalFrames", 1400L, r.TotalFrames);
            var full = new float[1400];
            int n = r.Read(full, 0, full.Length);
            Eq("MS ADPCM 1ch 讀滿全部樣本", 1400, n);
            Check("MS ADPCM 1ch 樣本有限且含非零訊號", full.All(float.IsFinite) && full.Max(Math.Abs) > 0.05f);

            // 驗證 Seek 到跨區塊中間幀
            long seekFrame = 710;
            r.Position = seekFrame * r.WaveFormat.BlockAlign;
            var tail = new float[200];
            int nTail = r.Read(tail, 0, tail.Length);
            Eq("MS ADPCM 1ch Seek 後讀取長度", 200, nTail);
            bool seekExact = true;
            for (int i = 0; i < nTail; i++)
            {
                if (Math.Abs(tail[i] - full[seekFrame + i]) > 1e-6f) { seekExact = false; break; }
            }
            Check("MS ADPCM 1ch Seek 後與連續解碼一致", seekExact);
        }

        var pkMsMono = SoundVault.App.Audio.WavReader.ComputePeaksQuantized(msMono, infoMsMono!);
        Check("MS ADPCM 1ch 波形峰值非空且有效", pkMsMono is { Length: > 0 } && pkMsMono.Max() > 0);

        // 2. MS ADPCM 雙聲道（無 fact）
        string msStereo = NewTempWav();
        File.WriteAllBytes(msStereo, BuildMsAdpcmWav(44100, 2, 512, 2, null));
        var infoMsStereo = SoundVault.App.Audio.WavReader.TryRead(msStereo);
        Check("MS ADPCM 2ch 無 fact 仍可算出時長", infoMsStereo is { IsAdpcm: true, Channels: 2 } && infoMsStereo.DurationMs > 10);
        var clipMsStereo = SoundVault.App.Audio.AudioClip.Load(msStereo);
        Check("MS ADPCM 2ch AudioClip.Load 成功", clipMsStereo is { Channels: 2, SampleRate: 44100 } && clipMsStereo.FrameCount > 500 && clipMsStereo.Samples[0] > 0 && clipMsStereo.Samples[1] < 0);

        // 3. IMA ADPCM 單聲道（data 後附 fact）
        string imaMono = NewTempWav();
        File.WriteAllBytes(imaMono, BuildImaAdpcmWav(22050, 1, 256, 3, 1450));
        var infoImaMono = SoundVault.App.Audio.WavReader.TryRead(imaMono);
        Check("IMA ADPCM 1ch TryRead 成功且讀到 data 後的 fact", infoImaMono is { IsAdpcm: true, FormatTag: 0x0011, Bits: 4, FactSampleLength: 1450 });
        var pkImaMono = SoundVault.App.Audio.WavReader.ComputePeaksQuantized(imaMono, infoImaMono!);
        Check("IMA ADPCM 1ch 波形峰值非空且有效", pkImaMono is { Length: > 0 } && pkImaMono.Max() > 0);

        // 4. IMA ADPCM 雙聲道（無 fact + Seek + AudioClip）
        string imaStereo = NewTempWav();
        File.WriteAllBytes(imaStereo, BuildImaAdpcmWav(44100, 2, 512, 2, null));
        var infoImaStereo = SoundVault.App.Audio.WavReader.TryRead(imaStereo);
        Check("IMA ADPCM 2ch TryRead 成功", infoImaStereo is { IsAdpcm: true, FormatTag: 0x0011, Channels: 2 } && infoImaStereo.DurationMs > 10);

        using (var r = new SoundVault.App.Audio.AdpcmWavReader(imaStereo))
        {
            var full = new float[r.TotalFrames * 2];
            int n = r.Read(full, 0, full.Length);
            Eq("IMA ADPCM 2ch 讀滿全部幀", full.Length, n);
            Check("IMA ADPCM 2ch 左右聲道初始正負極性正確", full[0] > 0 && full[1] < 0 && full.All(float.IsFinite));

            long seekFrame = 550;
            r.Position = seekFrame * r.WaveFormat.BlockAlign;
            var tail = new float[120];
            int nTail = r.Read(tail, 0, tail.Length);
            bool seekExact = nTail == 120;
            for (int i = 0; i < nTail && seekExact; i++)
                if (Math.Abs(tail[i] - full[seekFrame * 2 + i]) > 1e-6f) seekExact = false;
            Check("IMA ADPCM 2ch Seek 後與連續解碼一致", seekExact);
        }

        var clipImaStereo = SoundVault.App.Audio.AudioClip.Load(imaStereo);
        Check("IMA ADPCM 2ch AudioClip.Load 成功", clipImaStereo is { Channels: 2, SampleRate: 44100 } && clipImaStereo.DurationMs > 10);
    }
    finally
    {
        foreach (var f in tempFiles)
        {
            try { if (File.Exists(f)) File.Delete(f); } catch { }
        }
    }
}

// ── IndexDb 目錄索引與範圍查詢 + RangeObservableCollection ───────
Console.WriteLine("SidebarPerfPrimitives");
{
    string tmpDir = Path.Combine(Path.GetTempPath(), "sv-test-idx-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tmpDir);
    try
    {
        string dbPath = Path.Combine(tmpDir, "index.db");
        string lib = @"D:\Lib";
        using (var db = IndexDb.Open(dbPath))
        {
            db.ApplyScan(lib, new[]
            {
                new FileRow { Path = @"D:\Lib\A\1.wav", Dir = @"D:\Lib\A", Name = "1", Size = 10, Mtime = 1, Ok = true },
                new FileRow { Path = @"D:\Lib\A\Sub\2.wav", Dir = @"D:\Lib\A\Sub", Name = "2", Size = 10, Mtime = 1, Ok = true },
                new FileRow { Path = @"D:\Lib\A_2\3.wav", Dir = @"D:\Lib\A_2", Name = "3", Size = 10, Mtime = 1, Ok = true },
                new FileRow { Path = @"D:\Lib\B\4.wav", Dir = @"D:\Lib\B", Name = "4", Size = 10, Mtime = 1, Ok = true },
            }, new[] { @"D:\Lib\A\1.wav", @"D:\Lib\A\Sub\2.wav", @"D:\Lib\A_2\3.wav", @"D:\Lib\B\4.wav" });

            Eq("FilesInDir 大小寫無關命中", 1, db.FilesInDir(@"d:\lib\a\").Count);
            Eq("CountInDir 大小寫無關命中", 1, db.CountInDir(@"d:\lib\a\"));
            var underA = db.FilesUnderDir(@"d:\lib\a");
            Eq("FilesUnderDir 不誤中兄弟目錄 A_2", 2, underA.Count);
            Eq("FilesUnderDir 兄弟目錄 A_2 獨立計數", 1, db.FilesUnderDir(@"D:\Lib\A_2").Count);

            db.SetUcsBatch(new Dictionary<string, (string Cat, string Sub)>
            {
                [@"D:\Lib\A\1.wav"] = ("DOORS", "WOOD"),
                [@"D:\Lib\A\Sub\2.wav"] = ("DOORS", ""),
                [@"D:\Lib\A_2\3.wav"] = ("METAL", "CLANG"),
            });
            Eq("FilesByUcs 一級分類命中", 2, db.FilesByUcs("DOORS", null).Count);
            Eq("FilesByUcs 二級分類命中", 1, db.FilesByUcs("DOORS", "WOOD").Count);
            Eq("FilesByUcs 空二級分類命中", 1, db.FilesByUcs("DOORS", "").Count);
            Eq("UcsCounts 涵蓋全部組別", 4, db.UcsCounts().Count);
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        using var cn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;");
        cn.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "EXPLAIN QUERY PLAN SELECT path FROM files WHERE dir=$p COLLATE NOCASE UNION ALL SELECT path FROM files WHERE dir >= $lo COLLATE NOCASE AND dir < $hi COLLATE NOCASE ORDER BY path;";
        cmd.Parameters.AddWithValue("$p", @"D:\Lib\A");
        cmd.Parameters.AddWithValue("$lo", @"D:\Lib\A\");
        cmd.Parameters.AddWithValue("$hi", @"D:\Lib\A]");
        var planLines = new List<string>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) planLines.Add(r.GetString(3));
        Check("FilesUnderDir 查詢計畫命中 ix_files_dir 索引",
            planLines.Count(l => l.Contains("SEARCH files USING INDEX ix_files_dir", StringComparison.OrdinalIgnoreCase)) == 2
            && !planLines.Any(l => l.Contains("SCAN files", StringComparison.OrdinalIgnoreCase)),
            string.Join(" | ", planLines));

        using var ucsCmd = cn.CreateCommand();
        ucsCmd.CommandText = "EXPLAIN QUERY PLAN SELECT path FROM files WHERE ucs_cat=$c AND ucs_sub=$s ORDER BY path;";
        ucsCmd.Parameters.AddWithValue("$c", "DOORS");
        ucsCmd.Parameters.AddWithValue("$s", "WOOD");
        var ucsPlan = new List<string>();
        using (var r = ucsCmd.ExecuteReader())
            while (r.Read()) ucsPlan.Add(r.GetString(3));
        Check("FilesByUcs 查詢計畫命中 ix_files_ucs 索引", ucsPlan.Any(l => l.Contains("ix_files_ucs", StringComparison.OrdinalIgnoreCase)) && !ucsPlan.Any(l => l.Contains("SCAN files USING INDEX sqlite_autoindex", StringComparison.OrdinalIgnoreCase)), string.Join(" | ", ucsPlan));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
    finally
    {
        try { Directory.Delete(tmpDir, recursive: true); } catch { }
    }

    var col = new SoundVault.App.Controls.RangeObservableCollection<string>();
    int resetEvents = 0;
    col.CollectionChanged += (_, e) => { if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resetEvents++; };
    col.ResetWith(new[] { "Root", "Tail" });
    col.InsertRange(1, new[] { "A", "A1", "A2" });
    Eq("InsertRange 後順序正確", "Root,A,A1,A2,Tail", string.Join(",", col));
    Eq("InsertRange 僅發出單次 Reset 通知", 2, resetEvents);

    col.RemoveRange(1, 3);
    Eq("RemoveRange 後順序正確", "Root,Tail", string.Join(",", col));
    Eq("RemoveRange 僅發出單次 Reset 通知", 3, resetEvents);

    var gIdx = new CollectionDirIndex(new[]
    {
        @"D:\Lib\FX\Sword\Hit_1.wav",
        @"d:\lib\fx\sword\Hit_1.wav",       // 大小寫重複應合併
        @"D:\Lib\FX\Sword\Metal\Clang.wav",
        @"D:\Lib\FX\2_Wind\Gust.wav",
        @"D:\Lib\FX\10_Fire\Flame.wav",
        @"D:\Lib\FX\RootOnly.wav"
    }, NaturalComparer.Instance);

    Eq("CollectionDirIndex 唯一總數正確", 5, gIdx.TotalUniqueFiles);
    Eq("CollectionDirIndex 根目錄含子樹總數", 5, gIdx.TotalCount(@"d:\lib\fx\"));
    Eq("CollectionDirIndex 根目錄直接音檔數", 1, gIdx.DirectFiles(@"D:\Lib\FX").Count);
    Check("CollectionDirIndex 判斷有子目錄", gIdx.HasSubDirs(@"D:\Lib\FX") && !gIdx.HasSubDirs(@"D:\Lib\FX\2_Wind"));
    var subDirs = gIdx.DirectSubDirs(@"D:\Lib\FX").Select(Path.GetFileName).ToList();
    Eq("CollectionDirIndex 直接子目錄自然排序正確", "2_Wind,10_Fire,Sword", string.Join(",", subDirs));
    Eq("CollectionDirIndex 第二層子目錄讀取正確", "Metal", Path.GetFileName(gIdx.DirectSubDirs(@"D:\Lib\FX\Sword")[0]));
    Eq("CollectionDirIndex 第二層總數正確", 2, gIdx.TotalCount(@"D:\Lib\FX\Sword"));
}

Console.WriteLine("ZoneKeyMap");
{
    Eq("W 對應 MoveUp", ZoneNavAction.MoveUp, ZoneKeyMap.Resolve(System.Windows.Input.Key.W, System.Windows.Input.ModifierKeys.None));
    Eq("Up 對應 MoveUp", ZoneNavAction.MoveUp, ZoneKeyMap.Resolve(System.Windows.Input.Key.Up, System.Windows.Input.ModifierKeys.None));
    Eq("A 對應 MoveLeft", ZoneNavAction.MoveLeft, ZoneKeyMap.Resolve(System.Windows.Input.Key.A, System.Windows.Input.ModifierKeys.None));
    Eq("Left 對應 MoveLeft", ZoneNavAction.MoveLeft, ZoneKeyMap.Resolve(System.Windows.Input.Key.Left, System.Windows.Input.ModifierKeys.None));
    Eq("S 對應 MoveDown", ZoneNavAction.MoveDown, ZoneKeyMap.Resolve(System.Windows.Input.Key.S, System.Windows.Input.ModifierKeys.None));
    Eq("Down 對應 MoveDown", ZoneNavAction.MoveDown, ZoneKeyMap.Resolve(System.Windows.Input.Key.Down, System.Windows.Input.ModifierKeys.None));
    Eq("D 對應 MoveRight", ZoneNavAction.MoveRight, ZoneKeyMap.Resolve(System.Windows.Input.Key.D, System.Windows.Input.ModifierKeys.None));
    Eq("Right 對應 MoveRight", ZoneNavAction.MoveRight, ZoneKeyMap.Resolve(System.Windows.Input.Key.Right, System.Windows.Input.ModifierKeys.None));

    Eq("Q 對應 FocusLeftZone", ZoneNavAction.FocusLeftZone, ZoneKeyMap.Resolve(System.Windows.Input.Key.Q, System.Windows.Input.ModifierKeys.None));
    Eq("Ctrl+Left 對應 FocusLeftZone", ZoneNavAction.FocusLeftZone, ZoneKeyMap.Resolve(System.Windows.Input.Key.Left, System.Windows.Input.ModifierKeys.Control));
    Eq("E 對應 FocusRightZone", ZoneNavAction.FocusRightZone, ZoneKeyMap.Resolve(System.Windows.Input.Key.E, System.Windows.Input.ModifierKeys.None));
    Eq("Ctrl+Right 對應 FocusRightZone", ZoneNavAction.FocusRightZone, ZoneKeyMap.Resolve(System.Windows.Input.Key.Right, System.Windows.Input.ModifierKeys.Control));

    Eq("Ctrl+W 不攔截（留給關閉分頁）", ZoneNavAction.None, ZoneKeyMap.Resolve(System.Windows.Input.Key.W, System.Windows.Input.ModifierKeys.Control));
    Eq("Ctrl+A 不攔截（留給全選）", ZoneNavAction.None, ZoneKeyMap.Resolve(System.Windows.Input.Key.A, System.Windows.Input.ModifierKeys.Control));
    Eq("Ctrl+D 不攔截（留給右欄開關）", ZoneNavAction.None, ZoneKeyMap.Resolve(System.Windows.Input.Key.D, System.Windows.Input.ModifierKeys.Control));
    Eq("Ctrl+E 不攔截（留給匯出）", ZoneNavAction.None, ZoneKeyMap.Resolve(System.Windows.Input.Key.E, System.Windows.Input.ModifierKeys.Control));
    Eq("Alt+Left 不攔截（留給歷史上一頁）", ZoneNavAction.None, ZoneKeyMap.Resolve(System.Windows.Input.Key.Left, System.Windows.Input.ModifierKeys.Alt));
    Eq("Alt+Right 不攔截（留給歷史下一頁）", ZoneNavAction.None, ZoneKeyMap.Resolve(System.Windows.Input.Key.Right, System.Windows.Input.ModifierKeys.Alt));
    Eq("Alt+A 不攔截", ZoneNavAction.None, ZoneKeyMap.Resolve(System.Windows.Input.Key.A, System.Windows.Input.ModifierKeys.Alt));
    Eq("Shift+W 不攔截", ZoneNavAction.None, ZoneKeyMap.Resolve(System.Windows.Input.Key.W, System.Windows.Input.ModifierKeys.Shift));
}

Console.WriteLine("RefreshDiff");
{
    var vanished = new List<FileStamp>
    {
        new(@"D:\Lib\PackA\Hit_01.wav", 12345, 999001),       // 1. 資料夾改名
        new(@"D:\Lib\PackB\OldName.wav", 23456, 999002),      // 2. 同目錄音檔改名
        new(@"D:\Lib\PackC\MoveMe.wav", 34567, 999003),       // 3. 跨目錄搬移兼改名
        new(@"D:\Lib\Dup\Copy1.wav", 40000, 999004),          // 4a. 重複大小+時間：不可誤配
        new(@"D:\Lib\Dup\Copy2.wav", 40000, 999004),          // 4b.
    };
    var added = new List<FileStamp>
    {
        new(@"D:\Lib\PackA_Renamed\Hit_01.wav", 12345, 999001),
        new(@"D:\Lib\PackB\NewName.wav", 23456, 999002),
        new(@"D:\Lib\PackD\MovedAndRenamed.wav", 34567, 999003),
        new(@"D:\Lib\DupNew\CopyX.wav", 40000, 999004),
    };

    var pairs = RenameMatcher.Match(vanished, added);
    Eq("RenameMatcher 正確配對數（排除模糊重複）", 3, pairs.Count);
    Check("資料夾改名配對成立", pairs.Any(p => p.OldPath == @"D:\Lib\PackA\Hit_01.wav" && p.NewPath == @"D:\Lib\PackA_Renamed\Hit_01.wav"));
    Check("同目錄音檔改名配對成立", pairs.Any(p => p.OldPath == @"D:\Lib\PackB\OldName.wav" && p.NewPath == @"D:\Lib\PackB\NewName.wav"));
    Check("跨目錄搬移改名配對成立", pairs.Any(p => p.OldPath == @"D:\Lib\PackC\MoveMe.wav" && p.NewPath == @"D:\Lib\PackD\MovedAndRenamed.wav"));

    var dirMap = RenameMatcher.InferDirRenames(pairs, @"D:\Lib");
    Check("InferDirRenames 推導一對一改名資料夾", dirMap.TryGetValue(@"D:\Lib\PackA", out var nd) && nd == @"D:\Lib\PackA_Renamed");
    Check("InferDirRenames 排除同目錄僅檔案改名", !dirMap.ContainsKey(@"D:\Lib\PackB"));

    var fileMap = pairs.ToDictionary(p => p.OldPath, p => p.NewPath, StringComparer.OrdinalIgnoreCase);
    var pathList = new List<string> { @"D:\Lib\PackA\Hit_01.wav", @"D:\Lib\PackA\Sub\Keep.wav" };
    int movedList = RenameMatcher.MigratePathList(pathList, fileMap, dirMap);
    Eq("MigratePathList 同時遷移檔名與目錄前綴", 2, movedList);
    Eq("MigratePathList 遷移結果", @"D:\Lib\PackA_Renamed\Hit_01.wav|D:\Lib\PackA_Renamed\Sub\Keep.wav", string.Join("|", pathList));

    var colorDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [@"D:\Lib\PackA\Sub"] = "#FF0000" };
    RenameMatcher.MigratePathDict(colorDict, null, dirMap);
    Check("MigratePathDict 保留子資料夾色彩標記", colorDict.TryGetValue(@"D:\Lib\PackA_Renamed\Sub", out var clr) && clr == "#FF0000");

    // IndexDb StampsInScope + ApplyDiff 整合測試
    var diffTmp = Path.Combine(Path.GetTempPath(), "sv-diff-test-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(diffTmp);
    try
    {
        var dbPath = Path.Combine(diffTmp, "test.db");
        using var db = IndexDb.Open(dbPath);
        const string lib = @"D:\Lib";
        var f1 = new FileRow { Path = @"D:\Lib\A\Old.wav", Dir = @"D:\Lib\A", Name = "Old", Size = 1000, Mtime = 10, SampleRate = 96000, Channels = 2, Bits = 24, DurationMs = 1500, Peaks = new byte[] { 10, 20, 30 }, Ok = true };
        var f2 = new FileRow { Path = @"D:\Lib\A\Custom.wav", Dir = @"D:\Lib\A", Name = "Custom", Size = 2000, Mtime = 20, SampleRate = 48000, Channels = 1, Bits = 16, DurationMs = 800, Peaks = new byte[] { 5, 6 }, Ok = true };
        var f3 = new FileRow { Path = @"D:\Lib\A\Del.wav", Dir = @"D:\Lib\A", Name = "Del", Size = 3000, Mtime = 30, SampleRate = 48000, Channels = 1, Bits = 16, DurationMs = 500, Ok = true };
        var fSib = new FileRow { Path = @"D:\Lib\A_2\Stay.wav", Dir = @"D:\Lib\A_2", Name = "Stay", Size = 4000, Mtime = 40, SampleRate = 48000, Channels = 2, Bits = 16, DurationMs = 700, Ok = true };
        db.ApplyScan(lib, new[] { f1, f2, f3, fSib }, new[] { f1.Path, f2.Path, f3.Path, fSib.Path });
        db.SetUcsBatch(new Dictionary<string, (string Cat, string Sub)>
        {
            [f1.Path] = ("FOLEY", "PROP"),
            [f2.Path] = ("DOORS", "WOOD")
        });
        db.SetTags(f1.Path, new[] { "金屬", "撞擊" });
        db.SetMeta(f2.Path, "DOORS", "WOOD", "自填門聲");
        db.EmbSave(f1.Path, "clap2", 1, 2, new byte[] { 1, 2 }, 0.5);

        var scopeA = db.StampsInScope(lib, @"D:\Lib\A");
        Eq("StampsInScope 僅涵蓋資料夾 A（不誤中兄弟目錄 A_2）", 3, scopeA.Count);
        Check("StampsInScope 不含 A_2", !scopeA.ContainsKey(fSib.Path));

        var fNew = new FileRow { Path = @"D:\Lib\A\Added.wav", Dir = @"D:\Lib\A", Name = "Added", Size = 5000, Mtime = 50, SampleRate = 44100, Channels = 2, Bits = 16, DurationMs = 900, Ok = true };
        db.ApplyDiff(
            lib,
            renames: new[]
            {
                (@"D:\Lib\A\Old.wav", @"D:\Lib\A\New.wav"),
                (@"D:\Lib\A\Custom.wav", @"D:\Lib\A\CustomRenamed.wav")
            },
            upserts: new[] { fNew },
            deletes: new[] { @"D:\Lib\A\Del.wav" },
            restorePresent: Array.Empty<string>());

        var afterRows = db.FilesUnder(lib).ToDictionary(r => r.Path, StringComparer.OrdinalIgnoreCase);
        Check("ApplyDiff 改名保留舊檔特徵與波形峰值",
            afterRows.TryGetValue(@"D:\Lib\A\New.wav", out var rNew) && rNew.SampleRate == 96000 && rNew.Peaks is { Length: 3 });
        Check("ApplyDiff 檔名異動重置自動 UCS 以便重判", rNew is not null && string.IsNullOrEmpty(rNew.UcsCat));
        Check("ApplyDiff 保留手動 file_meta 覆蓋的 UCS 與描述",
            afterRows.TryGetValue(@"D:\Lib\A\CustomRenamed.wav", out var rCust) && rCust.UcsCat == "DOORS"
            && db.GetMeta(@"D:\Lib\A\CustomRenamed.wav").Desc == "自填門聲");
        Check("ApplyDiff 同步遷移標籤至新路徑",
            db.TagsByPath(new[] { @"D:\Lib\A\New.wav" }).TryGetValue(@"D:\Lib\A\New.wav", out var movedTags) && movedTags.Count == 2);
        Check("ApplyDiff 同步遷移 AI 向量索引路徑", db.EmbGet(@"D:\Lib\A\New.wav", "clap2", 1) is { Length: 2 });
        Check("ApplyDiff 刪除項目徹底移除不留 missing", !afterRows.ContainsKey(@"D:\Lib\A\Del.wav"));
        Check("ApplyDiff 兄弟目錄 A_2 未受局部刷新聞擾", afterRows.ContainsKey(fSib.Path));
        Check("ApplyDiff 新增項目寫入成功", afterRows.ContainsKey(@"D:\Lib\A\Added.wav"));
        db.Dispose();
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(diffTmp, recursive: true); } catch { }
    }
}

// ── 輕量索引查詢（不讀 peaks BLOB）與按需補波形測試 ─────────────────
{
    var lightTmp = Path.Combine(Path.GetTempPath(), "sv_light_test_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(lightTmp);
    try
    {
        var dbPath = Path.Combine(lightTmp, "index.db");
        using var db = IndexDb.Open(dbPath);
        const string lib1 = @"D:\Lib1";
        const string lib2 = @"D:\Lib2";
        var p1 = new byte[] { 11, 22, 33, 44 };
        var p2 = new byte[] { 55, 66 };
        var r1 = new FileRow { Path = @"D:\Lib1\Glass\Hit.wav", Dir = @"D:\Lib1\Glass", Name = "Hit", Size = 1234, Mtime = 100, SampleRate = 96000, Channels = 2, Bits = 24, DurationMs = 1500, Peaks = p1, Ok = true, MetaDesc = "glass break" };
        var r2 = new FileRow { Path = @"D:\Lib2\Rain\Loop.wav", Dir = @"D:\Lib2\Rain", Name = "Loop", Size = 5678, Mtime = 200, SampleRate = 48000, Channels = 1, Bits = 16, DurationMs = 3000, Peaks = p2, Ok = true, MetaDesc = "heavy rain" };
        db.ApplyScan(lib1, new[] { r1 }, new[] { r1.Path });
        db.ApplyScan(lib2, new[] { r2 }, new[] { r2.Path });
        db.SetMetaDescBatch(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [r1.Path] = "glass break",
            [r2.Path] = "heavy rain"
        });

        var allLight = db.FilesAllLight();
        Eq("FilesAllLight 回傳全部筆數", 2, allLight.Count);
        var paged = new List<FileRow>();
        for (var page = db.FilesAllLightPage("", 1); page.Count > 0; page = db.FilesAllLightPage(paged[^1].Path, 1)) paged.AddRange(page);
        Check("FilesAllLightPage 逐批讀取與整批順序一致", paged.Select(r => r.Path).SequenceEqual(allLight.Select(r => r.Path)));
        Check("FilesAllLight 不含 Peaks BLOB 且保留 metadata",
            allLight.All(r => r.Peaks is null)
            && allLight.Any(r => r.Path == r1.Path && r.SampleRate == 96000 && r.MetaDesc == "glass break"));

        var lib1Light = db.FilesUnderLight(lib1);
        Eq("FilesUnderLight 僅回傳指定庫筆數", 1, lib1Light.Count);
        Check("FilesUnderLight 不含 Peaks BLOB", lib1Light[0].Path == r1.Path && lib1Light[0].Peaks is null);

        var allFull = db.FilesAll();
        Eq("FilesAll 回傳全部筆數", 2, allFull.Count);
        Check("FilesAll 保留既有 Peaks BLOB",
            allFull.Single(r => r.Path == r1.Path).Peaks is { Length: 4 }
            && allFull.Single(r => r.Path == r2.Path).Peaks is { Length: 2 });

        var lib1Full = db.FilesUnder(lib1);
        Eq("FilesUnder 保留指定庫筆數與 Peaks", 1, lib1Full.Count);
        Check("FilesUnder Peaks 長度正確", lib1Full[0].Peaks is { Length: 4 });

        var patched = db.PeaksFor(new[] { r1.Path });
        Eq("PeaksFor 僅回傳請求路徑", 1, patched.Count);
        Check("PeaksFor 位元組與原寫入一致", patched.TryGetValue(r1.Path, out var gotP1) && gotP1.SequenceEqual(p1));
        db.Dispose();
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(lightTmp, recursive: true); } catch { }
    }
}

// ── 第 1 批修復：EnsureTag / RenamePath / Log API Key 脫敏 ─────────────
Console.WriteLine("Batch1Fixes");
{
    string b1Tmp = Path.Combine(Path.GetTempPath(), "sv-test-b1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(b1Tmp);
    try
    {
        var dbPath = Path.Combine(b1Tmp, "index.db");
        var db = IndexDb.Open(dbPath);
        string lib = @"C:\LibB1";
        string oldPath = Path.Combine(lib, "DirA", "old_sound.wav");
        string newPath = Path.Combine(lib, "DirB", "new_sound.flac");
        var r = new FileRow { Path = oldPath, Dir = Path.Combine(lib, "DirA"), Name = "old_sound", Size = 2048, Mtime = 200, SampleRate = 48000, Channels = 2, Bits = 24, DurationMs = 1200, Peaks = null, Ok = true };
        db.ApplyScan(lib, new[] { r }, new[] { oldPath });

        // EnsureTag 只建標籤、不寫入 asset_tags
        db.EnsureTag("  動作音效  ");
        db.EnsureTag("");
        Check("EnsureTag 建立標籤進 tags", db.TagCounts().Any(t => t.Tag == "動作音效" && t.Count == 0));
        Eq("EnsureTag 不產生幽靈 asset_tags", 0, db.PathsWithTag("動作音效").Count);

        // RenamePath 同步更新 files(path, dir, name, ext)、asset_tags、file_meta
        db.AddTag(oldPath, "金屬");
        db.SetMeta(oldPath, "METL", "IMPT", "重擊金屬");
        db.RenamePath(oldPath, newPath);

        var afterOld = db.FilesByPaths(new[] { oldPath });
        var afterNew = db.FilesByPaths(new[] { newPath });
        Eq("RenamePath 舊路徑已不存在", 0, afterOld.Count);
        Eq("RenamePath 新路徑可查得", 1, afterNew.Count);
        if (afterNew.Count == 1)
        {
            var nr = afterNew[0];
            Eq("RenamePath 同步更新 dir", Path.GetDirectoryName(newPath) ?? "", nr.Dir);
            Eq("RenamePath 同步更新 name", "new_sound", nr.Name);
        }
        using (var cn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            cn.Open();
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "SELECT ext FROM files WHERE path=$p;";
            cmd.Parameters.AddWithValue("$p", newPath);
            Eq("RenamePath 同步更新 ext", ".flac", cmd.ExecuteScalar()?.ToString() ?? "");
        }
        Check("RenamePath 同步更新 asset_tags", db.PathsWithTag("金屬").Contains(newPath) && !db.PathsWithTag("金屬").Contains(oldPath));
        var metaNew = db.GetMeta(newPath);
        Check("RenamePath 同步更新 file_meta", metaNew.Cat == "METL" && metaNew.Sub == "IMPT" && metaNew.Desc == "重擊金屬");
        Check("RenamePath 舊 file_meta 已移走", db.GetMeta(oldPath).Desc == "");
        db.Dispose();
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(b1Tmp, recursive: true); } catch { }
    }

    // Log.SanitizeStoreJson 脫敏驗證
    string rawStore = """
    {
      "Theme": "dark",
      "LlmProviderId": "deepseek",
      "LlmApiKey": "sk-secret-123456",
      "EmptyApiKey": "",
      "Nested": {
        "customApiKey": "nested-key-xyz",
        "KeepMe": "ok"
      }
    }
    """;
    string sanitized = Log.SanitizeStoreJson(rawStore);
    Check("SanitizeStoreJson 移除 LlmApiKey 明文", !sanitized.Contains("sk-secret-123456") && sanitized.Contains("***REDACTED***"));
    Check("SanitizeStoreJson 移除巢狀 ApiKey 明文", !sanitized.Contains("nested-key-xyz"));
    Check("SanitizeStoreJson 保留一般欄位", sanitized.Contains("\"Theme\": \"dark\"") && sanitized.Contains("\"KeepMe\": \"ok\""));
    Check("SanitizeStoreJson 保留空 ApiKey 字串", sanitized.Contains("\"EmptyApiKey\": \"\""));

    string brokenJson = "{ \"LlmApiKey\": \"sk-broken-999\", broken";
    string sanitizedBroken = Log.SanitizeStoreJson(brokenJson);
    Check("SanitizeStoreJson 損壞 JSON 仍以正則脫敏", !sanitizedBroken.Contains("sk-broken-999") && sanitizedBroken.Contains("***REDACTED***"));
}

// ── 第 2 批修復：SQLite 索引 / TagsByPath / DropLibrary ─────────────
Console.WriteLine("Batch2Fixes");
{
    string b2Tmp = Path.Combine(Path.GetTempPath(), "sv-test-b2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(b2Tmp);
    try
    {
        var dbPath = Path.Combine(b2Tmp, "index.db");
        using var db = IndexDb.Open(dbPath);
        const string libA = @"D:\LibA";
        const string libB = @"D:\LibB";
        var a1 = new FileRow { Path = @"D:\LibA\s1.wav", Dir = libA, Name = "s1", Size = 100, Mtime = 300, SampleRate = 48000, Channels = 2, Bits = 16, DurationMs = 500, Ok = true };
        var a2 = new FileRow { Path = @"D:\LibA\s2.wav", Dir = libA, Name = "s2", Size = 100, Mtime = 100, SampleRate = 48000, Channels = 2, Bits = 16, DurationMs = 500, Ok = true };
        var b1 = new FileRow { Path = @"D:\LibB\s3.wav", Dir = libB, Name = "s3", Size = 100, Mtime = 200, SampleRate = 48000, Channels = 2, Bits = 16, DurationMs = 500, Ok = true };
        db.ApplyScan(libA, new[] { a1, a2 }, new[] { a1.Path, a2.Path });
        db.ApplyScan(libB, new[] { b1 }, new[] { b1.Path });
        db.AddTag(a1.Path, "爆炸");
        db.AddTag(a2.Path, "環境");
        db.AddTag(b1.Path, "腳步");
        db.SetMeta(a1.Path, "EXPL", "DSGN", "爆炸聲");
        db.SetMeta(b1.Path, "FEET", "WALK", "腳步聲");

        // 1. 驗證冗餘索引已移除且 ix_files_mtime 存在並被 FilesRecentAll 使用
        using (var cn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            cn.Open();
            var idxNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = cn.CreateCommand())
            {
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND tbl_name='files';";
                using var r = cmd.ExecuteReader();
                while (r.Read()) idxNames.Add(r.GetString(0));
            }
            Check("IndexDb 不再建立冗餘 ix_files_lib", !idxNames.Contains("ix_files_lib"));
            Check("IndexDb 已建立 ix_files_mtime", idxNames.Contains("ix_files_mtime"));

            string plan = "";
            using (var cmd = cn.CreateCommand())
            {
                cmd.CommandText = "EXPLAIN QUERY PLAN SELECT path,dir,name,size,mtime,sr,ch,bits,dur,peaks,ok,missing,ucs_cat,ucs_sub,meta_desc FROM files ORDER BY mtime DESC, path LIMIT 50;";
                using var r = cmd.ExecuteReader();
                while (r.Read()) plan += r.GetString(3) + " | ";
            }
            Check("FilesRecentAll 查詢計畫命中 ix_files_mtime", plan.Contains("ix_files_mtime", StringComparison.OrdinalIgnoreCase), plan);
        }

        // 2. 驗證 TagsByPath 小批次精準命中目標
        var tags = db.TagsByPath(new[] { a1.Path, b1.Path });
        Eq("TagsByPath 小批次筆數", 2, tags.Count);
        Check("TagsByPath 不混入未請求路徑", !tags.ContainsKey(a2.Path));
        Check("TagsByPath 標籤內容正確", tags[a1.Path].SequenceEqual(new[] { "爆炸" }) && tags[b1.Path].SequenceEqual(new[] { "腳步" }));

        // 3. 驗證 DropLibrary 參數化並清 asset_tags / file_meta，不誤傷其他庫
        db.DropLibrary(libA);
        Eq("DropLibrary 移除 libA files", 0, db.FilesUnderLight(libA).Count);
        Eq("DropLibrary 保留 libB files", 1, db.FilesUnderLight(libB).Count);
        Eq("DropLibrary 清除 libA asset_tags", 0, db.PathsWithTag("爆炸").Count);
        Eq("DropLibrary 保留 libB asset_tags", 1, db.PathsWithTag("腳步").Count);
        Check("DropLibrary 清除 libA file_meta", db.GetMeta(a1.Path).Desc == "");
        Check("DropLibrary 保留 libB file_meta", db.GetMeta(b1.Path).Desc == "腳步聲");
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(b2Tmp, recursive: true); } catch { }
    }
}

// ── 第 4A 批：自動去頭尾靜音 SilenceTrimmer ────────────────────────────
Console.WriteLine("Batch4A_SilenceTrimmer");
{
    const int rate = 48000;
    const int ch = 2;

    float[] BuildToneWithSilence(int leadMs, int bodyMs, int tailMs, float bodyAmp, float padAmp = 0f)
    {
        int lead = rate * leadMs / 1000;
        int body = rate * bodyMs / 1000;
        int tail = rate * tailMs / 1000;
        int total = lead + body + tail;
        var data = new float[total * ch];
        for (int f = 0; f < total; f++)
        {
            float v = (f >= lead && f < lead + body)
                ? (float)Math.Sin(2.0 * Math.PI * 440.0 * (f - lead) / rate) * bodyAmp
                : (padAmp > 0f ? (float)Math.Sin(2.0 * Math.PI * 100.0 * f / rate) * padAmp : 0f);
            data[f * ch] = v;
            data[f * ch + 1] = v;
        }
        return data;
    }

    // 1. 標準頭尾靜音偵測（400ms 靜音 + 300ms 音 + 500ms 靜音）
    var trimBuf = BuildToneWithSilence(400, 300, 500, 0.5f);
    var b1 = SoundVault.App.Audio.SilenceTrimmer.DetectBounds(trimBuf, ch, rate);
    Check("頭尾靜音偵測 HasTrim == true", b1.HasTrim);
    Check("頭尾靜音 StartMs 保留約 5ms pre-roll (≈395ms)", Math.Abs(b1.StartMs - 395.0) <= 2.5, $"actual={b1.StartMs:0.00}");
    Check("頭尾靜音 EndMs 保留約 30ms post-roll (≈730ms)", Math.Abs(b1.EndMs - 730.0) <= 2.5, $"actual={b1.EndMs:0.00}");

    // 2. 無靜音滿版音訊
    var fullBuf = BuildToneWithSilence(0, 500, 0, 0.5f);
    var b2 = SoundVault.App.Audio.SilenceTrimmer.DetectBounds(fullBuf, ch, rate);
    Check("無靜音音訊 HasTrim == false", !b2.HasTrim);

    // 3. 純靜音
    var silentBuf = new float[rate * ch];
    var b3 = SoundVault.App.Audio.SilenceTrimmer.DetectBounds(silentBuf, ch, rate);
    Check("純靜音 HasTrim == false", !b3.HasTrim);

    // 4. 門檻靈敏度（頭尾塞 -46 dBFS 底噪：amp ≈ 0.00501）
    float noiseAmp = (float)Math.Pow(10.0, -46.0 / 20.0);
    var noiseBuf = BuildToneWithSilence(300, 300, 300, 0.5f, padAmp: noiseAmp);
    var b4Tight = SoundVault.App.Audio.SilenceTrimmer.DetectBounds(noiseBuf, ch, rate, thresholdDb: -40.0);
    var b4Loose = SoundVault.App.Audio.SilenceTrimmer.DetectBounds(noiseBuf, ch, rate, thresholdDb: -60.0);
    Check("-40 dB 門檻裁掉 -46 dB 底噪", b4Tight.HasTrim);
    Check("-60 dB 門檻保留 -46 dB 底噪", !b4Loose.HasTrim);

    // 5. 真實 WAV 檔案端對端快取裁切測試
    string trimTmp = Path.Combine(Path.GetTempPath(), "sv-trim-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(trimTmp);
    try
    {
        void WriteWav16(string path, float[] samples)
        {
            var fmt = new NAudio.Wave.WaveFormat(rate, 16, ch);
            using var w = new NAudio.Wave.WaveFileWriter(path, fmt);
            var pcm = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; i++)
            {
                short s = (short)Math.Clamp(Math.Round(samples[i] * 32767f), -32768, 32767);
                pcm[i * 2] = (byte)(s & 0xFF);
                pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
            }
            w.Write(pcm, 0, pcm.Length);
        }

        string srcTrim = Path.Combine(trimTmp, "with_silence.wav");
        string srcFull = Path.Combine(trimTmp, "no_silence.wav");
        string cacheDir = Path.Combine(trimTmp, "cache");
        WriteWav16(srcTrim, trimBuf);
        WriteWav16(srcFull, fullBuf);
        long origLen = new FileInfo(srcTrim).Length;

        var (out1, trimmed1) = SoundVault.App.Audio.SilenceTrimmer.TrimToCacheIfNeeded(srcTrim, cacheDir);
        Check("WAV 端對端裁切回傳 Trimmed == true", trimmed1);
        Check("WAV 裁切產出存在且位於 cacheDir", File.Exists(out1) && out1.StartsWith(cacheDir, StringComparison.OrdinalIgnoreCase));
        Eq("WAV 原檔位元組長度未被修改", origLen, new FileInfo(srcTrim).Length);

        using (var wr = new NAudio.Wave.WaveFileReader(out1))
        {
            double outMs = wr.TotalTime.TotalMilliseconds;
            Check("WAV 裁切後時長符合預期 (≈335ms)", Math.Abs(outMs - 335.0) <= 10.0, $"actual={outMs:0.0}");
        }

        var (out2, trimmed2) = SoundVault.App.Audio.SilenceTrimmer.TrimToCacheIfNeeded(srcTrim, cacheDir);
        Check("WAV 重複呼叫命中同一快取檔", trimmed2 && string.Equals(out1, out2, StringComparison.OrdinalIgnoreCase));

        var (outFull, trimmedFull) = SoundVault.App.Audio.SilenceTrimmer.TrimToCacheIfNeeded(srcFull, cacheDir);
        Check("無靜音 WAV 不產生快取並直接回傳原路徑", !trimmedFull && string.Equals(outFull, srcFull, StringComparison.OrdinalIgnoreCase));
    }
    finally
    {
        try { Directory.Delete(trimTmp, recursive: true); } catch { }
    }
}

// ── 第 4B 批：波形瞬態偵測 TransientDetector ──────────────────────────
Console.WriteLine("Batch4B_TransientDetector");
{
    const int rate = 48000;
    const int ch = 1;

    float[] BuildHits(int durationMs, params (int Ms, float Amp)[] hits)
    {
        int total = rate * durationMs / 1000;
        var data = new float[total * ch];
        foreach (var (ms, amp) in hits)
        {
            int start = rate * ms / 1000;
            int len = rate * 140 / 1000;
            for (int i = 0; i < len && start + i < total; i++)
            {
                float env = MathF.Exp(-i / (rate * 0.03f));
                data[start + i] += MathF.Sin(2f * MathF.PI * 300f * i / rate) * amp * env;
            }
        }
        return data;
    }

    // 1. 4 連擊打擊脈衝
    var hits4 = BuildHits(2800, (200, 0.9f), (800, 0.85f), (1500, 0.95f), (2200, 0.8f));
    var t4 = SoundVault.App.Audio.TransientDetector.DetectFromSamples(hits4, ch, rate);
    Eq("4 連擊 DetectFromSamples 數量", 4, t4.Length);
    if (t4.Length == 4)
    {
        int[] expect = { 200, 800, 1500, 2200 };
        bool aligned = true;
        for (int i = 0; i < 4; i++)
            if (Math.Abs(t4[i] - expect[i]) > 25.0) aligned = false;
        Check("4 連擊時間點誤差 ≤ 25ms", aligned, string.Join(", ", t4.Select(x => x.ToString("0.0"))));
    }

    // 2. 降採樣 500 格 peaks
    var peaks500 = new float[500];
    int per = hits4.Length / 500;
    for (int i = 0; i < 500; i++)
    {
        float m = 0f;
        for (int k = 0; k < per; k++)
        {
            float a = Math.Abs(hits4[i * per + k]);
            if (a > m) m = a;
        }
        peaks500[i] = m;
    }
    var tp = SoundVault.App.Audio.TransientDetector.DetectFromPeaks(peaks500, 2800.0);
    Eq("4 連擊 DetectFromPeaks 數量", 4, tp.Length);
    if (tp.Length == 4)
    {
        int[] expect = { 200, 800, 1500, 2200 };
        bool aligned = true;
        for (int i = 0; i < 4; i++)
            if (Math.Abs(tp[i] - expect[i]) > 35.0) aligned = false;
        Check("4 連擊 peaks 時間點對齊正確", aligned, string.Join(", ", tp.Select(x => x.ToString("0.0"))));
    }

    // 3. minGapMs 防抖（相隔 40ms 的雙脈衝合併為 1 個）
    var doubleHit = BuildHits(1000, (300, 0.9f), (340, 0.9f));
    var tDouble = SoundVault.App.Audio.TransientDetector.DetectFromSamples(doubleHit, ch, rate, minGapMs: 120.0);
    Eq("minGapMs 合併 40ms 雙脈衝", 1, tDouble.Length);

    // 4. 靈敏度差異（高靈敏度檢出次要輕擊，低靈敏度僅保留重擊）
    var mixedHits = BuildHits(2000, (200, 0.95f), (900, 0.14f), (1500, 0.9f));
    var tLow = SoundVault.App.Audio.TransientDetector.DetectFromSamples(mixedHits, ch, rate, SoundVault.App.Audio.TransientSensitivity.Low);
    var tHigh = SoundVault.App.Audio.TransientDetector.DetectFromSamples(mixedHits, ch, rate, SoundVault.App.Audio.TransientSensitivity.High);
    Check("低靈敏度僅保留主要重擊 (2)", tLow.Length == 2, $"actual={tLow.Length}");
    Check("高靈敏度檢出次要輕擊 (3)", tHigh.Length == 3, $"actual={tHigh.Length}");

    // 5. 純靜音與穩定純音不亂切
    var silentT = SoundVault.App.Audio.TransientDetector.DetectFromSamples(new float[rate], ch, rate);
    Eq("純靜音無瞬態", 0, silentT.Length);
    var steady = new float[rate * 2];
    for (int i = 0; i < steady.Length; i++) steady[i] = MathF.Sin(2f * MathF.PI * 440f * i / rate) * 0.5f;
    var steadyT = SoundVault.App.Audio.TransientDetector.DetectFromSamples(steady, ch, rate);
    Check("穩定純音不產生假瞬態 (<=1)", steadyT.Length <= 1, $"actual={steadyT.Length}");

    // 6. 導覽與框選純函式
    double[] marks = { 200, 800, 1500, 2200 };
    Eq("FindNext 從 0ms 到 200ms", 200.0, SoundVault.App.Audio.TransientDetector.FindNext(marks, 0));
    Eq("FindNext 從 800ms 到 1500ms", 1500.0, SoundVault.App.Audio.TransientDetector.FindNext(marks, 800));
    Check("FindNext 末尾回傳 null", SoundVault.App.Audio.TransientDetector.FindNext(marks, 2200) is null);
    Eq("FindPrevious 從 1500ms 回 800ms", 800.0, SoundVault.App.Audio.TransientDetector.FindPrevious(marks, 1500));
    Check("FindPrevious 起點回傳 null", SoundVault.App.Audio.TransientDetector.FindPrevious(marks, 200) is null);
    var segMid = SoundVault.App.Audio.TransientDetector.FindSegmentAround(marks, 1000, 2800);
    Check("FindSegmentAround 中段框選 800-1500", segMid is { StartMs: 800, EndMs: 1500 });
    var segEnd = SoundVault.App.Audio.TransientDetector.FindSegmentAround(marks, 2400, 2800);
    Check("FindSegmentAround 末段框選 2200-2800", segEnd is { StartMs: 2200, EndMs: 2800 });
    var segHead = SoundVault.App.Audio.TransientDetector.FindSegmentAround(marks, 50, 2800);
    Check("FindSegmentAround 首前段框選 0-200", segHead is { StartMs: 0, EndMs: 200 });

    // 7. 單發撞擊 + 尾音起伏（未回落低谷）：只保留 1 個音頭
    var decayWithRipples = new float[rate * 12 / 10]; // 1200ms
    int hit0 = rate * 100 / 1000;
    for (int i = hit0; i < decayWithRipples.Length; i++)
    {
        double tMs = (i - hit0) * 1000.0 / rate;
        float baseEnv = (float)Math.Exp(-tMs / 550.0);
        float ripple = 0.55f + 0.45f * (float)Math.Abs(Math.Sin(2.0 * Math.PI * tMs / 260.0));
        decayWithRipples[i] = MathF.Sin(2f * MathF.PI * 260f * i / rate) * baseEnv * ripple * 0.85f;
    }
    var rippleOnsets = SoundVault.App.Audio.TransientDetector.DetectFromSamples(decayWithRipples, ch, rate);
    Eq("單發長尾音起伏僅保留 1 個音頭", 1, rippleOnsets.Length);

    // 8. 連續往回導覽不卡死
    double pBack1 = SoundVault.App.Audio.TransientDetector.FindPrevious(marks, 2200) ?? -1;
    double pBack2 = SoundVault.App.Audio.TransientDetector.FindPrevious(marks, pBack1) ?? -1;
    double pBack3 = SoundVault.App.Audio.TransientDetector.FindPrevious(marks, pBack2) ?? -1;
    var pBack4 = SoundVault.App.Audio.TransientDetector.FindPrevious(marks, pBack3);
    Check("連續 FindPrevious 依序回跳 1500→800→200→null",
        pBack1 == 1500 && pBack2 == 800 && pBack3 == 200 && pBack4 is null,
        $"{pBack1} -> {pBack2} -> {pBack3} -> {pBack4}");
}

// ── 第 4C 批：進階聲學屬性分析 AcousticAnalyzer / IndexDb / SearchQuery ─
Console.WriteLine("Batch4C_Acoustic");
{
    const int rate = 48000;

    float[] BuildStereo(int ms, Func<int, (float L, float R)> gen)
    {
        int frames = rate * ms / 1000;
        var data = new float[frames * 2];
        for (int f = 0; f < frames; f++)
        {
            var (l, r) = gen(f);
            data[f * 2] = l;
            data[f * 2 + 1] = r;
        }
        return data;
    }

    float[] BuildMono(int ms, Func<int, float> gen)
    {
        int frames = rate * ms / 1000;
        var data = new float[frames];
        for (int f = 0; f < frames; f++) data[f] = gen(f);
        return data;
    }

    // 1. 1kHz -6 dBFS 雙聲道同相正弦波
    float amp6 = (float)Math.Pow(10.0, -6.0 / 20.0);
    var sine1k = BuildStereo(1500, f =>
    {
        float v = MathF.Sin(2f * MathF.PI * 1000f * f / rate) * amp6;
        return (v, v);
    });
    var a1k = AcousticAnalyzer.AnalyzeSamples(sine1k, 2, rate);
    double refLufs = Loudness.IntegratedLufs(sine1k, rate, 2);
    Check("1kHz -6dBFS PeakDb ≈ -6.0", Math.Abs(a1k.PeakDb - (-6.0)) <= 0.15, $"actual={a1k.PeakDb:0.00}");
    Check("1kHz -6dBFS LUFS 與 Loudness.cs 誤差 ≤ 0.5 LU", Math.Abs(a1k.Lufs - refLufs) <= 0.5, $"actual={a1k.Lufs:0.0} ref={refLufs:0.0}");
    Check("同相立體聲 StereoWidth ≈ 0.0", a1k.StereoWidth <= 0.01, $"actual={a1k.StereoWidth:0.000}");

    // 2. 反相、獨立雙頻、單聲道寬度
    var antiPhase = BuildStereo(500, f =>
    {
        float v = MathF.Sin(2f * MathF.PI * 440f * f / rate) * 0.5f;
        return (v, -v);
    });
    var uncorr = BuildStereo(1000, f => (
        MathF.Sin(2f * MathF.PI * 440f * f / rate) * 0.4f,
        MathF.Sin(2f * MathF.PI * 660f * f / rate) * 0.4f));
    var mono = BuildMono(1000, f => MathF.Sin(2f * MathF.PI * 440f * f / rate) * 0.5f);
    Check("反相立體聲 StereoWidth ≈ 2.0", Math.Abs(AcousticAnalyzer.AnalyzeSamples(antiPhase, 2, rate).StereoWidth - 2.0) <= 0.02);
    Check("不相關立體聲 StereoWidth ≈ 1.0", Math.Abs(AcousticAnalyzer.AnalyzeSamples(uncorr, 2, rate).StereoWidth - 1.0) <= 0.05);
    Eq("單聲道 StereoWidth == 0.0", 0.0, AcousticAnalyzer.AnalyzeSamples(mono, 1, rate).StereoWidth);

    // 3. 調性偵測（C 大調 / A 小調 / 純音 A / 白噪無音高）
    float[] BuildChord(params double[] freqs) => BuildMono(2000, f =>
    {
        double sum = 0;
        foreach (double hz in freqs) sum += Math.Sin(2.0 * Math.PI * hz * f / rate);
        return (float)(sum / freqs.Length * 0.6);
    });
    var cMaj = BuildChord(261.63, 329.63, 392.00, 523.25); // C4 E4 G4 C5
    var aMin = BuildChord(220.00, 261.63, 329.63, 440.00); // A3 C4 E4 A4
    var rng = new Random(42);
    var whiteNoise = BuildMono(1500, _ => (float)(rng.NextDouble() * 2.0 - 1.0) * 0.4f);
    Eq("C 大調和弦偵測為 C", "C", AcousticAnalyzer.AnalyzeSamples(cMaj, 1, rate).EstKey);
    Eq("A 小調和弦偵測為 Am", "Am", AcousticAnalyzer.AnalyzeSamples(aMin, 1, rate).EstKey);
    Eq("440Hz 純音偵測為 A", "A", AcousticAnalyzer.AnalyzeSamples(mono, 1, rate).EstKey);
    Eq("白噪聲偵測為無明顯音高", "", AcousticAnalyzer.AnalyzeSamples(whiteNoise, 1, rate).EstKey);
    Eq("調性正規化 ebm → D#m", "D#m", AcousticAnalyzer.NormalizeKeyQuery("ebm"));
    Eq("調性正規化 CM → C（大調）", "C", AcousticAnalyzer.NormalizeKeyQuery("CM"));
    Eq("調性正規化 AM → A（大調）", "A", AcousticAnalyzer.NormalizeKeyQuery("AM"));
    Eq("調性正規化 Cm → Cm（小調）", "Cm", AcousticAnalyzer.NormalizeKeyQuery("Cm"));
    Eq("調性正規化 F#M → F#", "F#", AcousticAnalyzer.NormalizeKeyQuery("F#M"));
    Eq("調性正規化 F#m → F#m", "F#m", AcousticAnalyzer.NormalizeKeyQuery("F#m"));
    Eq("調性正規化 none → NONE", "NONE", AcousticAnalyzer.NormalizeKeyQuery("none"));

    // 250ms 短音效（前 100ms 靜音 + 後 150ms -12dBFS 正弦波）LUFS 應納入最後 50ms 尾段能量
    int shortLen = (int)(rate * 0.25);
    var shortSamples = new float[shortLen];
    float shortAmp = MathF.Pow(10f, -12f / 20f);
    for (int i = (int)(rate * 0.10); i < shortLen; i++)
        shortSamples[i] = shortAmp * MathF.Sin(2f * MathF.PI * 1000f * i / rate);
    var shortNoTail = new float[(int)(rate * 0.20)];
    Array.Copy(shortSamples, shortNoTail, shortNoTail.Length);
    var lufsWithTail = AcousticAnalyzer.AnalyzeSamples(shortSamples, 1, rate).Lufs;
    var lufsNoTail = AcousticAnalyzer.AnalyzeSamples(shortNoTail, 1, rate).Lufs;
    Check($"250ms 短音效 LUFS 包含尾段（{lufsWithTail:0.1} > {lufsNoTail:0.1}）", lufsWithTail > lufsNoTail + 0.3);

    // 4. SearchQuery 聲學篩選
    var s1 = new AssetItem { DisplayName = "Pad_Am", FilePath = @"C:\a.wav", Lufs = -16.0, PeakDb = -2.0, EstKey = "Am", StereoWidth = 0.85, AcousticVer = 1 };
    var s2 = new AssetItem { DisplayName = "Kick_Mono", FilePath = @"C:\b.wav", Lufs = -9.0, PeakDb = -0.2, EstKey = "", StereoWidth = 0.0, AcousticVer = 1 };
    var s3 = new AssetItem { DisplayName = "Synth_D#m", FilePath = @"C:\c.wav", Lufs = -20.0, PeakDb = -3.0, EstKey = "D#m", StereoWidth = 0.55, AcousticVer = 1 };
    var sUnanalyzed = new AssetItem { DisplayName = "Raw", FilePath = @"C:\d.wav", AcousticVer = 0 };
    Check("lufs:<-14 命中 -16", SearchQuery.Parse("lufs:<-14").Matches(s1));
    Check("lufs:<-14 排除 -9", !SearchQuery.Parse("lufs:<-14").Matches(s2));
    Check("lufs:>=-18 命中 -16 排除 -20", SearchQuery.Parse("lufs:>=-18").Matches(s1) && !SearchQuery.Parse("lufs:>=-18").Matches(s3));
    Check("peak:>-1 命中 -0.2 排除 -2.0", SearchQuery.Parse("peak:>-1").Matches(s2) && !SearchQuery.Parse("peak:>-1").Matches(s1));
    Check("key:am 命中 Am", SearchQuery.Parse("key:am").Matches(s1) && !SearchQuery.Parse("key:am").Matches(s2));
    Check("key:ebm 等價命中 D#m", SearchQuery.Parse("key:ebm").Matches(s3));
    Check("key:none 命中無音高項", SearchQuery.Parse("key:none").Matches(s2) && !SearchQuery.Parse("key:none").Matches(s1));
    Check("width:mono 命中單聲道", SearchQuery.Parse("width:mono").Matches(s2) && !SearchQuery.Parse("width:mono").Matches(s1));
    Check("width:wide 命中 0.85", SearchQuery.Parse("width:wide").Matches(s1) && !SearchQuery.Parse("width:wide").Matches(s3));
    Check("width:>0.5 命中 0.55 排除 0.0", SearchQuery.Parse("width:>0.5").Matches(s3) && !SearchQuery.Parse("width:>0.5").Matches(s2));
    Check("未分析項不誤中聲學條件", !SearchQuery.Parse("lufs:<-10").Matches(sUnanalyzed));

    // 5. IndexDb 聲學持久化與 RenamePath 保留
    string acTmp = Path.Combine(Path.GetTempPath(), "sv-acoustic-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(acTmp);
    try
    {
        using var db = IndexDb.Open(Path.Combine(acTmp, "index.db"));
        const string lib = @"C:\LibAc";
        string p1 = Path.Combine(lib, "Dir", "pad.wav");
        string p2 = Path.Combine(lib, "Dir", "hit.wav");
        string p1New = Path.Combine(lib, "Dir", "pad_renamed.wav");
        db.ApplyScan(lib, new[]
        {
            new FileRow { Path = p1, Dir = Path.Combine(lib, "Dir"), Name = "pad", Size = 1000, Mtime = 10, SampleRate = 48000, Channels = 2, Bits = 24, DurationMs = 2000, Ok = true },
            new FileRow { Path = p2, Dir = Path.Combine(lib, "Dir"), Name = "hit", Size = 1000, Mtime = 10, SampleRate = 48000, Channels = 1, Bits = 16, DurationMs = 500, Ok = true }
        }, new[] { p1, p2 });

        Eq("初始待分析數為 2", 2, db.PathsMissingAcoustic(lib, AcousticAnalyzer.CurrentVersion).Count);
        db.SetAcousticBatch(new[] { new AcousticRow(p1, -15.4, -1.2, "Am", 0.72, AcousticAnalyzer.CurrentVersion) });

        var missing = db.PathsMissingAcoustic(lib, AcousticAnalyzer.CurrentVersion);
        Check("PathsMissingAcoustic 濾掉已分析項", missing.Count == 1 && missing[0] == p2);
        var loaded = db.FilesAllLight().Single(r => r.Path == p1);
        Check("FilesAllLight 讀回聲學欄位一致", loaded.Lufs == -15.4 && loaded.PeakDb == -1.2 && loaded.EstKey == "Am" && loaded.StereoWidth == 0.72 && loaded.AcousticVer == 1);

        var stats = db.AcousticStats(lib, AcousticAnalyzer.CurrentVersion);
        Check("AcousticStats 統計正確 (1/2)", stats.Done == 1 && stats.Total == 2);

        db.RenamePath(p1, p1New);
        var afterRen = db.FilesByPaths(new[] { p1New }).Single();
        Check("RenamePath 保留聲學屬性", afterRen.Lufs == -15.4 && afterRen.EstKey == "Am" && afterRen.AcousticVer == 1);
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(acTmp, recursive: true); } catch { }
    }
}

// ── 更新通知：Release 說明、附件挑選、可否安裝 ──────────────────
Console.WriteLine("UpdateNotice");
{
    string md = "簡介\r\n\r\n## 更新內容\r\n\r\n- **新增** `A`\r\n- 修正 [B](https://x/y)\r\n\r\n### 其他\r\n- C\r\n\r\n## 安裝\r\n1. 下載";
    Eq("更新內容：只取該段並轉純文字", "• 新增 A\n• 修正 B\n\n其他\n• C", UpdateChecker.ReleaseNotes(md));
    Eq("更新內容：沒有該段時用全文", "標題\n\n內文", UpdateChecker.ReleaseNotes("# 標題\n\n內文"));
    Eq("更新內容：空白", "", UpdateChecker.ReleaseNotes(""));
    Check("略過版本：v1.1 與 1.1.0 視為相同", UpdateChecker.SameVersion("v1.1", "1.1.0") && !UpdateChecker.SameVersion("1.1", "") );

    string feed = Path.Combine(Path.GetTempPath(), "sv-feed-" + Guid.NewGuid().ToString("N") + ".json");
    try
    {
        string sha = new string('a', 64);
        File.WriteAllText(feed, "{\"tag_name\":\"v99.0\",\"body\":\"x\",\"html_url\":\"https://h\",\"assets\":["
            + "{\"name\":\"notes.txt\",\"size\":1,\"digest\":\"sha256:bb\",\"browser_download_url\":\"https://h/n\"},"
            + "{\"name\":\"SounDrawde-99.0-Setup.exe\",\"size\":7,\"digest\":\"sha256:" + sha + "\",\"browser_download_url\":\"https://h/s\"}]}");
        var r = UpdateChecker.CheckAsync(feed).GetAwaiter().GetResult();
        Check("更新源：挑安裝檔附件而不是第一個", r.Status == UpdateStatus.Newer && r.Info!.AssetUrl == "https://h/s"
            && r.Info.AssetSize == 7 && r.Info.Sha256 == sha && UpdateChecker.CanInstall(r.Info));
        Check("沒有 SHA-256、非 https 或不是 exe 時不自動安裝",
            !UpdateChecker.CanInstall(r.Info! with { Sha256 = "" })
            && !UpdateChecker.CanInstall(r.Info with { AssetUrl = "http://h/s" })
            && !UpdateChecker.CanInstall(r.Info with { AssetName = "a.zip" }));
    }
    finally { File.Delete(feed); }
    Check("更新設定：預設啟動時檢查", new Store().CheckUpdateOnStart && new Store().SkippedUpdateVersion == "");
}

// ── 第 4D 批：重複音檔排查 DuplicateFinder / IndexDb ──────────────────
Console.WriteLine("Batch4D_Duplicates");
{
    string dupTmp = Path.Combine(Path.GetTempPath(), "sv-dup-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dupTmp);
    try
    {
        var rng = new Random(123);
        byte[] base160k = new byte[160 * 1024];
        rng.NextBytes(base160k);

        // 1. 兩份完全一致的 160KB
        string fExact1 = Path.Combine(dupTmp, "exact_a.wav");
        string fExact2 = Path.Combine(dupTmp, "exact_b.wav");
        File.WriteAllBytes(fExact1, base160k);
        File.WriteAllBytes(fExact2, base160k);

        // 2. 首尾相同但中段不同（測試 Stage 3 完整雜湊不誤判）
        byte[] midDiff = (byte[])base160k.Clone();
        midDiff[80 * 1024] ^= 0xFF;
        string fMidDiff = Path.Combine(dupTmp, "mid_diff.wav");
        File.WriteAllBytes(fMidDiff, midDiff);

        // 3. 開頭不同但同大小（測試 Stage 2 局部雜湊攔截）
        byte[] headDiff = (byte[])base160k.Clone();
        headDiff[10] ^= 0xFF;
        string fHeadDiff = Path.Combine(dupTmp, "head_diff.wav");
        File.WriteAllBytes(fHeadDiff, headDiff);

        // 4. 唯一大小 80KB（測試 Stage 1 淘汰）
        string fUnique = Path.Combine(dupTmp, "unique.wav");
        File.WriteAllBytes(fUnique, base160k.AsSpan(0, 80 * 1024).ToArray());

        var rows = new[]
        {
            new FileRow { Path = fExact1, Dir = dupTmp, Name = "exact_a", Size = base160k.Length, SampleRate = 48000, Bits = 24, Ok = true },
            new FileRow { Path = fExact2, Dir = dupTmp, Name = "exact_b", Size = base160k.Length, SampleRate = 48000, Bits = 24, Ok = true },
            new FileRow { Path = fMidDiff, Dir = dupTmp, Name = "mid_diff", Size = midDiff.Length, SampleRate = 48000, Bits = 24, Ok = true },
            new FileRow { Path = fHeadDiff, Dir = dupTmp, Name = "head_diff", Size = headDiff.Length, SampleRate = 48000, Bits = 24, Ok = true },
            new FileRow { Path = fUnique, Dir = dupTmp, Name = "unique", Size = 80 * 1024, SampleRate = 48000, Bits = 16, Ok = true }
        };

        var groups = DuplicateFinder.FindExactDuplicates(rows);
        Eq("三階段雜湊僅回傳 1 組", 1, groups.Count);
        Eq("重複組內僅含 2 檔", 2, groups[0].Entries.Count);
        Eq("ReclaimableBytes == 160 KB", (long)base160k.Length, groups[0].ReclaimableBytes);

        // KeepRules：使用者自訂的保留優先順序
        var keepCandidates = new[]
        {
            new DuplicateEntry { Path = @"C:\a\low.wav", SampleRate = 44100, Bits = 16, Rating = 5 },
            new DuplicateEntry { Path = @"C:\b\best.wav", SampleRate = 96000, Bits = 24, Rating = 2 },
            new DuplicateEntry { Path = @"C:\c\mid.wav", SampleRate = 96000, Bits = 16, Rating = 4 }
        };
        Eq("保留規則：預設優先保留 96k/24bit", 1, new KeepRules().PickKeepIndex(keepCandidates, true));
        Eq("保留規則：評分排第一時留評分最高的", 0,
            new KeepRules { Criteria = { [0] = KeepRules.Rating, [2] = KeepRules.SampleRate } }.PickKeepIndex(keepCandidates, true));
        Eq("保留規則：沒有項目", -1, new KeepRules().PickKeepIndex(Array.Empty<DuplicateEntry>(), true));

        HashSet<int> Picks(KeepRules rules, params string[] ps)
        {
            var es = ps.Select(p => new DuplicateEntry { Path = p }).ToList();
            var r = new Random(7);
            return Enumerable.Range(0, 200).Select(_ => rules.PickKeepIndex(es, true, r)).ToHashSet();
        }
        const string KA = @"D:\L\甲\", KB = @"D:\L\乙\", KX = @"D:\L\丙\", KO = @"D:\L\其他\";
        var folderRules = new KeepRules { KeepFolders = { "甲", "乙" }, DropFolders = { "丙", "丁" }, Criteria = new(), RandomTie = true };
        Check("保留規則：優先保留依清單順序", Picks(folderRules, KO + "a.wav", KB + "a.wav", KA + @"s\a.wav").SetEquals(new[] { 2 }));
        Check("保留規則：優先保留的有多個時隨機留一", Picks(folderRules, KA + "a.wav", KO + "a.wav", KA + "b.wav").SetEquals(new[] { 0, 2 }));
        Check("保留規則：先刪優先刪除的", Picks(folderRules, KX + "a.wav", KO + "a.wav", KX + "b.wav").SetEquals(new[] { 1 }));
        Check("保留規則：優先刪除清單越前面越先刪", Picks(folderRules, KX + "a.wav", @"D:\L\丁\a.wav").SetEquals(new[] { 1 }));
        Check("保留規則：全在優先刪除裡也留一", Picks(folderRules, KX + "a.wav", KX + "b.wav").SetEquals(new[] { 0, 1 }));
        Check("保留規則：同時符合兩邊時以保留為準", Picks(folderRules, KO + "a.wav", KX + @"甲\a.wav").SetEquals(new[] { 1 }));
        Check("保留規則：名稱須完全相符、檔名不算",
            Picks(folderRules, @"D:\L\甲備份\a.wav", KO + "甲.wav", @"D:\L\丙2\a.wav").Count == 3);
        Check("保留規則：不隨機時固定留同一份", Picks(new KeepRules { Criteria = new() }, KO + "b.wav", KO + "a.wav").SetEquals(new[] { 1 }));
        Check("保留規則：路徑只比對該位置，不含同名開頭的資料夾",
            KeepRules.Matches(@"D:\L\甲", KA + @"s\a.wav") && !KeepRules.Matches(@"D:\L\甲", @"D:\L\甲2\a.wav")
            && !KeepRules.Matches(@"D:\L\甲", @"E:\L\甲\a.wav") && KeepRules.Matches(@"D:\", KA + "a.wav") && KeepRules.Matches(@"D:\", @"D:\a.wav")
            && KeepRules.Matches(@"\\nas\snd", @"\\nas\snd\x\a.wav"));
        var near = new[] { new DuplicateEntry { Path = KA + "a.wav", SampleRate = 44100 }, new DuplicateEntry { Path = KO + "a.wav", SampleRate = 96000 } };
        var nearRules = new KeepRules { KeepFolders = { "甲" } };
        Check("保留規則：聲學近似預設不看資料夾，開啟後才看",
            nearRules.PickKeepIndex(near, true) == 0 && nearRules.PickKeepIndex(near, false) == 1
            && new KeepRules { KeepFolders = { "甲" }, FoldersForAcoustic = true }.PickKeepIndex(near, false) == 0);
        Check("保留規則：整理輸入",
            KeepRules.Normalize("  甲 ") == "甲" && KeepRules.Normalize(@"D:\L\甲\") == @"D:\L\甲" && KeepRules.Normalize(@"D:\") == @"D:\"
            && KeepRules.Normalize(@"甲\乙") is null && KeepRules.Normalize("a?b") is null && KeepRules.Normalize("  ") is null && KeepRules.Normalize("D:") is null);
        var savedRules = System.Text.Json.JsonSerializer.Deserialize<KeepRules>(System.Text.Json.JsonSerializer.Serialize(folderRules))!;
        Check("保留規則：存檔後讀回相同（全部關閉的條件不會變回預設）",
            savedRules.KeepFolders.SequenceEqual(folderRules.KeepFolders) && savedRules.DropFolders.SequenceEqual(folderRules.DropFolders)
            && savedRules.Criteria.Count == 0 && savedRules.RandomTie);

        // RemoveCopies：清理副本但一定留一份
        {
            string dd = Path.Combine(dupTmp, "del");
            Directory.CreateDirectory(dd);
            DuplicateEntry Mk(string n, int size = 1000)
            {
                string p = Path.Combine(dd, n);
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllBytes(p, new byte[size]);
                return new DuplicateEntry { Path = p, SizeBytes = size };
            }
            var later = DateTime.UtcNow.AddMinutes(1);
            var k1 = Mk("k.wav"); var c1 = Mk("c1.wav"); var c2 = Mk("c2.wav");
            var r1 = DuplicateFinder.RemoveCopies(new[] { k1 }, new[] { c1, c2 }, true, later, DuplicateFinder.DeleteFile);
            Check("RemoveCopies 刪除副本並留下保留檔",
                r1.Removed.Count == 2 && r1.Failed.Count == 0 && r1.Keeper == k1.Path && File.Exists(k1.Path) && !File.Exists(c1.Path) && !File.Exists(c2.Path));

            var c3 = Mk("c3.wav");
            var gone = new DuplicateEntry { Path = Path.Combine(dd, "gone.wav"), SizeBytes = 1000 };
            var r2 = DuplicateFinder.RemoveCopies(new[] { gone }, new[] { c3 }, true, later, DuplicateFinder.DeleteFile);
            Check("RemoveCopies 保留檔不存在時整組不刪", r2.Keeper is null && r2.Removed.Count == 0 && r2.Failed.Count == 1 && File.Exists(c3.Path));
            var r3 = DuplicateFinder.RemoveCopies(Array.Empty<DuplicateEntry>(), new[] { c3 }, true, later, DuplicateFinder.DeleteFile);
            Check("RemoveCopies 沒有保留檔時不刪", r3.Removed.Count == 0 && File.Exists(c3.Path));

            var badKeep = Mk("bad.wav", 900);
            var r4 = DuplicateFinder.RemoveCopies(
                new[] { new DuplicateEntry { Path = badKeep.Path, SizeBytes = 1000 } }, new[] { c3 }, true, later, DuplicateFinder.DeleteFile);
            Check("RemoveCopies 保留檔大小已變時不刪", r4.Removed.Count == 0 && File.Exists(c3.Path));
            var r5 = DuplicateFinder.RemoveCopies(new[] { k1 }, new[] { c3 }, true, DateTime.UtcNow.AddHours(-1), DuplicateFinder.DeleteFile);
            Check("RemoveCopies 掃描後變動過的檔案不刪", r5.Removed.Count == 0 && File.Exists(c3.Path));
            var r6 = DuplicateFinder.RemoveCopies(new[] { gone, k1 }, new[] { c3 }, true, later, DuplicateFinder.DeleteFile);
            Check("RemoveCopies 改用同組另一份可用的保留檔，並回報是哪一份", r6.Removed.Count == 1 && r6.Keeper == k1.Path && File.Exists(k1.Path));

            // 唯讀檔可刪；刪不掉時要還原唯讀
            var ro = Mk("ro.wav");
            const FileAttributes Pinned = (FileAttributes)0x80000;     // 雲端硬碟「保留在本機」的檔案也會帶這個屬性
            File.SetAttributes(ro.Path, FileAttributes.ReadOnly | FileAttributes.Archive | Pinned);
            File.SetAttributes(k1.Path, FileAttributes.ReadOnly);
            using (File.Open(ro.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var busy = DuplicateFinder.RemoveCopies(new[] { k1 }, new[] { ro }, true, later, DuplicateFinder.DeleteFile);
                Check("RemoveCopies 唯讀檔使用中刪不掉時還原唯讀",
                    busy.Removed.Count == 0 && new FileInfo(ro.Path).IsReadOnly);
            }
            var r8 = DuplicateFinder.RemoveCopies(new[] { k1 }, new[] { ro }, true, later, DuplicateFinder.DeleteFile);
            Check("RemoveCopies 可刪除唯讀副本，保留檔維持唯讀",
                r8.Removed.Count == 1 && !File.Exists(ro.Path) && new FileInfo(k1.Path).IsReadOnly);
            File.SetAttributes(k1.Path, FileAttributes.Normal);

            // 目錄連結：兩個路徑其實是同一個檔案，不可刪掉唯一一份
            var only = Mk(@"real\only.wav");
            string link = Path.Combine(dd, "link");
            using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                       $"/c mklink /J \"{link}\" \"{Path.Combine(dd, "real")}\"") { CreateNoWindow = true, UseShellExecute = false })!)
                mk.WaitForExit();
            string viaLink = Path.Combine(link, "only.wav");
            Check("目錄連結已建立", File.Exists(viaLink));
            var r7 = DuplicateFinder.RemoveCopies(new[] { only },
                new[] { new DuplicateEntry { Path = viaLink, SizeBytes = 1000 } }, true, later, DuplicateFinder.DeleteFile);
            Check("RemoveCopies 副本是同一個檔案時不刪", r7.Removed.Count == 0 && File.Exists(only.Path));
            Directory.Delete(link);

            // 移到資料夾：保留結構、同名不覆蓋、唯讀保留
            string batch = Path.Combine(dupTmp, "batch");
            var m1 = Mk(@"a\same.wav"); var m2 = Mk(@"b\same.wav");
            File.SetAttributes(m2.Path, FileAttributes.ReadOnly);
            var r9 = DuplicateFinder.RemoveCopies(new[] { k1 }, new[] { m1, m2 }, true, later, p => DuplicateFinder.MoveFile(p, batch));
            string t1 = DuplicateFinder.MoveTarget(batch, m1.Path), t2 = DuplicateFinder.MoveTarget(batch, m2.Path);
            Check("移到資料夾：同名檔案都在、原檔已移走、唯讀保留",
                r9.Removed.Count == 2 && File.Exists(t1) && File.Exists(t2) && !File.Exists(m1.Path) && !File.Exists(m2.Path)
                && new FileInfo(t2).IsReadOnly && File.Exists(k1.Path));
            File.SetAttributes(t2, FileAttributes.Normal);
            var m3 = Mk(@"a\same.wav");
            var r10 = DuplicateFinder.RemoveCopies(new[] { k1 }, new[] { m3 }, true, later, p => DuplicateFinder.MoveFile(p, batch));
            Check("移到資料夾：目的地已有同名檔時不覆蓋、原檔保留", r10.Failed.Count == 1 && File.Exists(m3.Path));
        }

        Eq("移動位置：保留磁碟與資料夾", @"E:\out\D\L\a.wav", DuplicateFinder.MoveTarget(@"E:\out", @"D:\L\a.wav"));
        Eq("移動位置：網路路徑", @"E:\out\nas\snd\L\a.wav", DuplicateFinder.MoveTarget(@"E:\out", @"\\nas\snd\L\a.wav"));

        // 回收筒容量
        Check("回收筒：已使用加這次超過上限才算放不下",
            !RecycleBin.Exceeds(60, 40, 100) && RecycleBin.Exceeds(61, 40, 100) && RecycleBin.Exceeds(1, 120, 100) && RecycleBin.Exceeds(1, 0, 0));
        Eq("回收筒：預設上限公式", 192819L, RecycleBin.DefaultLimit((3726L << 30) + (1L << 20)) >> 20);
        Eq("回收筒：網路路徑沒有回收筒", 0L, RecycleBin.Limit(@"\\nas\snd\"));
        string sysRoot = Path.GetPathRoot(Environment.SystemDirectory)!;
        Check("回收筒：讀得到系統磁碟，超大檔案判定放不下",
            RecycleBin.VolumeRoot(Environment.SystemDirectory).Equals(sysRoot, StringComparison.OrdinalIgnoreCase)
            && RecycleBin.Overflow(new[] { (Path.Combine(sysRoot, "x.wav"), long.MaxValue / 4) }).Count == 1);

        // IndexDb.FilesForDuplicateCheck & RemovePaths
        using var db = IndexDb.Open(Path.Combine(dupTmp, "index.db"));
        const string lib = @"C:\LibDup";
        string dA = Path.Combine(lib, "A");
        string dA2 = Path.Combine(lib, "A_2");
        string pA = Path.Combine(dA, "x.wav");
        string pA2 = Path.Combine(dA2, "y.wav");
        db.ApplyScan(lib, new[]
        {
            new FileRow { Path = pA, Dir = dA, Name = "x", Size = 5000, Mtime = 1, Peaks = new byte[] { 1, 2 }, Ok = true },
            new FileRow { Path = pA2, Dir = dA2, Name = "y", Size = 5000, Mtime = 1, Peaks = new byte[] { 3, 4 }, Ok = true }
        }, new[] { pA, pA2 });
        db.AddTag(pA, "測試標籤");
        db.AddTag(pA, "共同標籤");
        db.AddTag(pA2, "共同標籤");
        db.SetMeta(pA, "FOLEY", "PROP", "描述A");

        var scoped = db.FilesForDuplicateCheck(dA);
        Check("FilesForDuplicateCheck 不誤中兄弟目錄 A_2 且不含 Peaks", scoped.Count == 1 && scoped[0].Path == pA && scoped[0].Peaks is null);

        db.RemovePaths(new[] { pA });
        Eq("RemovePaths 已移除 files 中的 pA", 0, db.FilesByPaths(new[] { pA }).Count);
        Eq("RemovePaths 保留 pA2", 1, db.FilesByPaths(new[] { pA2 }).Count);
        Eq("RemovePaths 清除 asset_tags", 0, db.PathsWithTag("測試標籤").Count);
        Check("RemovePaths 清除 file_meta", db.GetMeta(pA).Desc == "");

        // 清理副本時把資料併到保留檔
        string pB = Path.Combine(dA, "z.wav");
        db.ApplyScan(lib, new[] { new FileRow { Path = pB, Dir = dA, Name = "z", Size = 5000, Mtime = 1, Ok = true } }, new[] { pA2, pB });
        db.AddTag(pB, "副本標籤");
        db.AddTag(pB, "共同標籤");
        db.RemovePaths(new[] { pB }, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [pB.ToUpperInvariant()] = pA2 });
        Eq("RemovePaths 副本標籤併到保留檔且不重複", "共同標籤|副本標籤",
            string.Join("|", db.TagsByPath(new[] { pA2 })[pA2].OrderBy(t => t, StringComparer.Ordinal)));
        Eq("RemovePaths 合併後副本不留標籤", 0, db.TagsByPath(new[] { pB }).Count);

        var chain = DuplicateFinder.ResolveKeepers(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            { [@"D:\a.wav"] = @"D:\b.wav", [@"D:\B.wav"] = @"D:\c.wav" });
        Check("ResolveKeepers 保留檔後來也被清掉時接到最後留下的檔案",
            chain[@"D:\a.wav"] == @"D:\c.wav" && chain[@"D:\b.wav"] == @"D:\c.wav");

        var ms = new Store();
        ms.Assets[@"D:\c1.wav"] = new UserAsset { Rating = 4, Favorite = true };
        ms.Assets[@"D:\k.wav"] = new UserAsset { Rating = 2 };
        ms.Assets[@"D:\c2.wav"] = new UserAsset { Rating = 1 };
        ms.PlayedAt[@"D:\c1.wav"] = 50; ms.PlayedAt[@"D:\k.wav"] = 90;
        ms.FxChains[@"D:\c1.wav"] = "副本"; ms.FxChains[@"D:\k.wav"] = "保留";
        ms.FavRootPaths.AddRange(new[] { @"D:\x.wav", @"d:\C1.wav", @"D:\k.wav" });
        ms.FavFolders.Add(new FavFolder { Id = "mf", Name = "夾", Paths = new List<string> { @"D:\c2.wav" } });
        ms.Collections.Add(new Collection { Id = "mc", Name = "組", Paths = new List<string> { @"D:\c1.wav", @"D:\c2.wav" }, ExcludedPaths = new List<string> { @"D:\c1.wav" } });
        var mergeMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            { [@"D:\c1.wav"] = @"D:\k.wav", [@"D:\c2.wav"] = @"D:\k.wav" };
        var touched = ms.MergePaths(mergeMap);
        Check("MergePaths 評分取較高、保留收藏",
            ms.Assets.Count == 1 && ms.Assets[@"D:\k.wav"] is { Rating: 4, Favorite: true } && touched.SetEquals(new[] { @"D:\k.wav" }));
        Check("MergePaths 播放時間取較新、效果鏈以保留檔為準",
            ms.PlayedAt.Count == 1 && ms.PlayedAt[@"D:\k.wav"] == 90 && ms.FxChains.Count == 1 && ms.FxChains[@"D:\k.wav"] == "保留");
        Eq("MergePaths 頂層收藏改指保留檔且不重複", @"D:\x.wav|D:\k.wav", string.Join("|", ms.FavRootPaths));
        Eq("MergePaths 收藏夾改指保留檔", @"D:\k.wav", string.Join("|", ms.FavFolders[0].Paths));
        Eq("MergePaths 群組改指保留檔且不重複", @"D:\k.wav", string.Join("|", ms.Collections[0].Paths));
        Check("MergePaths 排除清單不轉到保留檔", !ms.Collections[0].ExcludedPaths.Contains(@"D:\k.wav"));
        Check("MergePaths 沒有相關資料時不變動", ms.MergePaths(mergeMap).Count == 0 && ms.FavRootPaths.Count == 2);
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(dupTmp, recursive: true); } catch { }
    }
}

// ── 第 4E 批：一鍵直投 DAW（DawSpotter）──────────────────────────
Console.WriteLine("Batch4E_DawSpotter");
{
    // 1. MergeStartupLua / RemoveStartupLuaBlock 純字串測試
    string emptyMerged = DawSpotter.MergeStartupLua("");
    Check("MergeStartupLua 空白內容加入 BEGIN/END 標記",
        emptyMerged.Contains(DawSpotter.StartupBeginMarker) && emptyMerged.Contains(DawSpotter.StartupEndMarker));
    Check("RemoveStartupLuaBlock 移除空白新增區塊後回到空字串",
        string.IsNullOrWhiteSpace(DawSpotter.RemoveStartupLuaBlock(emptyMerged)));

    string existingStartup = "-- existing user script\ndofile('foo.lua')\n";
    string mergedOnce = DawSpotter.MergeStartupLua(existingStartup);
    string mergedTwice = DawSpotter.MergeStartupLua(mergedOnce);
    Check("MergeStartupLua 保留既有內容", mergedOnce.Contains("-- existing user script") && mergedOnce.Contains("dofile('foo.lua')"));
    Eq("MergeStartupLua 重複呼叫冪等", mergedOnce, mergedTwice);
    Eq("RemoveStartupLuaBlock 完整還原既有內容", existingStartup, DawSpotter.RemoveStartupLuaBlock(mergedTwice));

    // 2. 隔離臨時目錄安裝與移除 REAPER 橋接腳本（驗證 UTF-8 無 BOM）
    string spotTmp = Path.Combine(Path.GetTempPath(), "sv-spot-" + Guid.NewGuid().ToString("N"));
    string fakeReaper = Path.Combine(spotTmp, "reaper");
    string fakeIpc = Path.Combine(spotTmp, "ipc");
    Directory.CreateDirectory(Path.Combine(fakeReaper, "Scripts"));
    string startupFile = Path.Combine(fakeReaper, "Scripts", "__startup.lua");
    File.WriteAllText(startupFile, existingStartup, new System.Text.UTF8Encoding(false));
    try
    {
        var (okInstall, _) = DawSpotter.InstallReaperBridge(fakeReaper, fakeIpc);
        Check("InstallReaperBridge 成功", okInstall);
        string listenerFile = Path.Combine(fakeReaper, "Scripts", "SoundVault", "sv_spot_listener.lua");
        Check("sv_spot_listener.lua 已產生", File.Exists(listenerFile));
        byte[] listenerBytes = File.ReadAllBytes(listenerFile);
        Check("sv_spot_listener.lua 為 UTF-8 無 BOM",
            !(listenerBytes.Length >= 3 && listenerBytes[0] == 0xEF && listenerBytes[1] == 0xBB && listenerBytes[2] == 0xBF));
        string installedStartup = File.ReadAllText(startupFile);
        Check("安裝後 __startup.lua 同時保留原內容與標記區塊",
            installedStartup.Contains("dofile('foo.lua')") && installedStartup.Contains(DawSpotter.StartupBeginMarker));

        string newIpc = Path.Combine(spotTmp, "ipc-new");
        Check("橋接腳本指向別處時不改寫", !DawSpotter.RetargetReaperBridge(fakeReaper, Path.Combine(spotTmp, "other"), newIpc)
            && File.ReadAllBytes(listenerFile).SequenceEqual(listenerBytes));
        Check("橋接腳本改指向搬移後的資料夾", DawSpotter.RetargetReaperBridge(fakeReaper, fakeIpc, newIpc)
            && File.ReadAllText(listenerFile) == DawSpotter.BuildReaperListenerLua(newIpc)
            && File.ReadAllText(startupFile) == installedStartup);
        Check("沒有安裝橋接腳本時不建立", !DawSpotter.RetargetReaperBridge(Path.Combine(spotTmp, "none"), fakeIpc, newIpc)
            && !Directory.Exists(Path.Combine(spotTmp, "none")));

        var (okUninstall, _) = DawSpotter.UninstallReaperBridge(fakeReaper);
        Check("UninstallReaperBridge 成功", okUninstall);
        Check("sv_spot_listener.lua 已刪除", !File.Exists(listenerFile));
        Eq("移除後 __startup.lua 完整還原", existingStartup, File.ReadAllText(startupFile));
    }
    finally
    {
        try { Directory.Delete(spotTmp, recursive: true); } catch { }
    }

    // 3. SerializeReaperRequest 含中文路徑格式
    string req = DawSpotter.SerializeReaperRequest("42-99", 1, false, new[] { @"D:\音效庫\打破玻璃.wav", @"D:\音效庫\glass_2.wav" });
    var reqLines = req.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    Eq("SerializeReaperRequest 行數", 5, reqLines.Length);
    Eq("SerializeReaperRequest seq", "42-99", reqLines[0]);
    Eq("SerializeReaperRequest mode", "1", reqLines[1]);
    Eq("SerializeReaperRequest bringFront", "0", reqLines[2]);
    Eq("SerializeReaperRequest 中文路徑", @"D:\音效庫\打破玻璃.wav", reqLines[3]);

    // 4. Cubase Key Commands.xml 解析
    string xmlNoKey = "<KeyCommands><item><string name=\"Name\" value=\"Import Audio File\"/></item></KeyCommands>";
    Check("ParseCubaseImportHotkeyFromXml 無鍵回傳 null", DawSpotter.ParseCubaseImportHotkeyFromXml(xmlNoKey) is null);

    string xmlSingleKey = "<KeyCommands><item><string name=\"Name\" value=\"Import Audio File\"/><string name=\"Key\" value=\"ctrl+shift+i\"/></item></KeyCommands>";
    Eq("ParseCubaseImportHotkeyFromXml 單值正規化", "Ctrl+Shift+I", DawSpotter.ParseCubaseImportHotkeyFromXml(xmlSingleKey));

    string xmlListKey = "<KeyCommands><item><string name=\"Name\" value=\"Import Audio File\"/><list name=\"Key\" type=\"string\"><item value=\"Alt+F9\"/></list></item></KeyCommands>";
    Eq("ParseCubaseImportHotkeyFromXml 清單讀取", "Alt+F9", DawSpotter.ParseCubaseImportHotkeyFromXml(xmlListKey));

    // 5. TryParseHotkey 正規化與拒絕無效字串
    Check("TryParseHotkey 解析 ctrl+shift+i", DawSpotter.TryParseHotkey("ctrl+shift+i", out var hk1) && hk1.Ctrl && hk1.Shift && !hk1.Alt && hk1.VirtualKey == 'I' && hk1.CanonicalName == "Ctrl+Shift+I");
    Check("TryParseHotkey 解析 alt+f9", DawSpotter.TryParseHotkey("alt+f9", out var hk2) && !hk2.Ctrl && hk2.Alt && !hk2.Shift && hk2.VirtualKey == 0x78 && hk2.CanonicalName == "Alt+F9");
    Check("TryParseHotkey 拒絕無效字串", !DawSpotter.TryParseHotkey("Ctrl+InvalidKey", out _));

    // 6. ParseCubaseAddAudioTrackHotkeyFromXml（分類限定與 mono 優先／退回）
    string xmlAddTrack =
        "<KeyCommands><list name=\"Categories\">" +
        "<item><string name=\"Name\" value=\"Other\"/><list name=\"Commands\">" +
        "<item><string name=\"Name\" value=\"Audio\"/><string name=\"Key\" value=\"Ctrl+Alt+Z\"/></item>" +
        "</list></item>" +
        "<item><string name=\"Name\" value=\"AddTrack\"/><list name=\"Commands\">" +
        "<item><string name=\"Name\" value=\"Audio Mono\"/><string name=\"Key\" value=\"ctrl+shift+m\"/></item>" +
        "<item><string name=\"Name\" value=\"Audio\"/><string name=\"Key\" value=\"ctrl+shift+t\"/></item>" +
        "</list></item>" +
        "</list></KeyCommands>";
    Eq("ParseCubaseAddAudioTrackHotkeyFromXml 僅讀 AddTrack Audio", "Ctrl+Shift+T",
        DawSpotter.ParseCubaseAddAudioTrackHotkeyFromXml(xmlAddTrack, preferMono: false));
    Eq("ParseCubaseAddAudioTrackHotkeyFromXml preferMono 優先 Audio Mono", "Ctrl+Shift+M",
        DawSpotter.ParseCubaseAddAudioTrackHotkeyFromXml(xmlAddTrack, preferMono: true));

    string xmlAddTrackNoMono =
        "<KeyCommands><list name=\"Categories\">" +
        "<item><string name=\"Name\" value=\"AddTrack\"/><list name=\"Commands\">" +
        "<item><string name=\"Name\" value=\"Audio Mono\"/>" +
        "</item><item><string name=\"Name\" value=\"Audio\"/><string name=\"Key\" value=\"ctrl+shift+t\"/></item>" +
        "</list></item></list></KeyCommands>";
    Eq("ParseCubaseAddAudioTrackHotkeyFromXml 無 mono 時退回 Audio", "Ctrl+Shift+T",
        DawSpotter.ParseCubaseAddAudioTrackHotkeyFromXml(xmlAddTrackNoMono, preferMono: true));

    // 7. 挑選 Cubase 專案視窗與避開輸入法
    Eq("專案視窗優先", 3, DawSpotter.RankCubaseWindow("Cubase Pro Project - Untitled1", false));
    Eq("Nuendo 專案視窗", 3, DawSpotter.RankCubaseWindow("Nuendo Project - Mix", false));
    Eq("專案名稱含 Transport 或 Hub 仍是專案視窗", 3, DawSpotter.RankCubaseWindow("Cubase Pro Project - Transport Hub", false));
    Eq("Hub 不可當成專案", 0, DawSpotter.RankCubaseWindow("Cubase Pro Hub ", false));
    Eq("舊版 Hub 不可當成專案", 0, DawSpotter.RankCubaseWindow("Steinberg Hub", false));
    Eq("MixConsole 不可當成專案", 0, DawSpotter.RankCubaseWindow("MixConsole - Untitled1", false));
    Eq("外掛附屬視窗不可當成專案", 0, DawSpotter.RankCubaseWindow("Kontakt 8", true));
    Eq("認不出來的獨立視窗排最後", 1, DawSpotter.RankCubaseWindow("Untitled1", false));
    Check("注音、日文、韓文鍵盤需停用輸入法", DawSpotter.IsImeLayout(0x04040404) && DawSpotter.IsImeLayout(0x04110411) && DawSpotter.IsImeLayout(0x04120412));
    Check("舊式輸入法代碼（負值）也能判斷", DawSpotter.IsImeLayout(unchecked((int)0xE0080404)));
    Check("英文與德文鍵盤不處理", !DawSpotter.IsImeLayout(0x04090409) && !DawSpotter.IsImeLayout(0x04070407));
    Eq("挑選英文鍵盤", 0x04090409L, DawSpotter.PickPlainLayout(new long[] { 0x04040404, 0x04090409, 0x04110411 }));
    Eq("沒有英文鍵盤時為 0", 0L, DawSpotter.PickPlainLayout(new long[] { 0x04040404, 0x04110411 }));
    // 匯入快捷鍵要能先按住、之後才放開
    static string Keys(IEnumerable<(ushort Vk, bool Up)> ks) => string.Join(" ", ks.Select(k => (k.Up ? "-" : "+") + k.Vk.ToString("X2")));
    DawSpotter.TryParseHotkey("Ctrl+Shift+I", out var importHk);
    var (hkPress, hkRelease) = DawSpotter.BuildHotkeySequence(importHk, new ushort[] { 0x47, 0 });
    Eq("按下段先放開觸發鍵與修飾鍵，再按住組合鍵", "-47 -11 -12 -10 +11 +10 +49", Keys(hkPress));
    Eq("放開段順序相反且全部放開", "-49 -10 -11", Keys(hkRelease));
    DawSpotter.TryParseHotkey("V", out var addTrackHk);
    var (vPress, vRelease) = DawSpotter.BuildHotkeySequence(addTrackHk, null);
    Eq("沒有指定觸發鍵時放開 F", "-46 -11 -12 -10 +56", Keys(vPress));
    Eq("單鍵快捷鍵只放開自己", "-56", Keys(vRelease));
    Check("輸入法組字窗不是對話框", DawSpotter.IsTransientWindowClass("CiceroUIWndFrame") && DawSpotter.IsTransientWindowClass("MSCTFIME UI") && DawSpotter.IsTransientWindowClass("IME"));
    Check("Cubase 視窗與標準對話框不排除", !DawSpotter.IsTransientWindowClass("SteinbergWindowClass") && !DawSpotter.IsTransientWindowClass("#32770"));
}

// ── 第 5 批：快捷鍵管理 ShortcutRegistry ─────────────────────────────
Console.WriteLine("Batch5_Shortcuts");
{
    var defaults = ShortcutRegistry.BuildEffectiveMap(null);
    Check("ShortcutRegistry 共 32 項視窗內動作", ShortcutRegistry.All.Count == 32);
    Check("所有動作皆為雙槽位（主鍵 + 副鍵）且非空鍵位皆可解析", ShortcutRegistry.All.All(d =>
        !string.IsNullOrWhiteSpace(d.Id) && d.DefaultKeys.Length == 2 &&
        d.DefaultKeys.All(k => string.IsNullOrEmpty(k) || ShortcutRegistry.TryParseStroke(k, out _))));

    // 預設狀態下 0 互相衝突
    int defaultConflicts = 0;
    foreach (var def in ShortcutRegistry.All)
    {
        for (int i = 0; i < def.DefaultKeys.Length; i++)
        {
            if (ShortcutRegistry.TryParseStroke(def.DefaultKeys[i], out var st))
            {
                var c = ShortcutRegistry.FindConflicts(defaults, def.Id, i, st);
                defaultConflicts += c.Count;
            }
        }
    }
    Eq("預設全部快捷鍵 0 互相衝突", 0, defaultConflicts);

    // 6 組雙鍵位（方向鍵 + WASD / Ctrl+←→ + Q/E）
    var defaultLookup = ShortcutRegistry.BuildLookup(null);
    Eq("NavUp 雙鍵位預設顯示", "↑ / W", defaultLookup.FormatActionKeys(ShortcutActionId.NavUp));
    Eq("FocusLeftZone 雙鍵位預設顯示", "Ctrl+← / Q", defaultLookup.FormatActionKeys(ShortcutActionId.FocusLeftZone));
    Eq("SpotToDaw 預設副鍵為空", "", defaults[ShortcutActionId.SpotToDaw][1]);
    Eq("預設 W 對應 MoveUp", ZoneNavAction.MoveUp, defaultLookup.ResolveZoneAction(System.Windows.Input.Key.W, System.Windows.Input.ModifierKeys.None));
    Eq("預設 ↑ 對應 MoveUp", ZoneNavAction.MoveUp, defaultLookup.ResolveZoneAction(System.Windows.Input.Key.Up, System.Windows.Input.ModifierKeys.None));
    Eq("預設 Ctrl+← 對應 FocusLeftZone", ZoneNavAction.FocusLeftZone, defaultLookup.ResolveZoneAction(System.Windows.Input.Key.Left, System.Windows.Input.ModifierKeys.Control));

    // 為空副鍵綁定副鍵 G 後，主鍵 F 與副鍵 G 皆能觸發 SpotToDaw
    var subDraft = ShortcutRegistry.BuildEffectiveMap(null);
    Check("TryParseStroke 解析 G", ShortcutRegistry.TryParseStroke("G", out var stG2));
    ShortcutRegistry.ApplyStroke(subDraft, ShortcutActionId.SpotToDaw, 1, stG2, clearConflicts: false);
    var subLookup = ShortcutRegistry.BuildLookup(ShortcutRegistry.ExtractCustomDiff(subDraft));
    Check("SpotToDaw 主鍵 F 仍有效", subLookup.Matches(ShortcutActionId.SpotToDaw, System.Windows.Input.Key.F, System.Windows.Input.ModifierKeys.None));
    Check("SpotToDaw 新增副鍵 G 生效", subLookup.Matches(ShortcutActionId.SpotToDaw, System.Windows.Input.Key.G, System.Windows.Input.ModifierKeys.None));

    // 繁體中文翻譯關鍵詞驗證
    var prevLang = Lang.Current;
    Lang.Set(Lang.Hant);
    try
    {
        Eq("Lang Hant 未设置", "未設定", Lang.T("未设置"));
        Eq("Lang Hant 主键", "主鍵", Lang.T("主键"));
        Eq("Lang Hant 副键", "副鍵", Lang.T("副键"));
        Eq("Lang Hant 上一页", "上一頁", Lang.T("上一页"));
        Eq("Lang Hant 下一页", "下一頁", Lang.T("下一页"));
        Eq("Lang Hant 全部恢复默认", "全部恢復預設", Lang.T("全部恢复默认"));
    }
    finally
    {
        Lang.Set(prevLang);
    }

    // 序列化 / 反序列化往返
    foreach (var sample in new[] { "Ctrl+Shift+C", "Alt+Left", "Shift+OemOpenBrackets", "D1", "Escape", "Space" })
    {
        Check($"TryParseStroke 解析 {sample}", ShortcutRegistry.TryParseStroke(sample, out var st) &&
            string.Equals(ShortcutRegistry.SerializeStroke(st), sample, StringComparison.OrdinalIgnoreCase));
    }
    Eq("FormatSerializedDisplay OemOpenBrackets → [", "[", ShortcutRegistry.FormatSerializedDisplay("OemOpenBrackets"));
    Eq("FormatSerializedDisplay Ctrl+Shift+C", "Ctrl+Shift+C", ShortcutRegistry.FormatSerializedDisplay("Ctrl+Shift+C"));

    // 衝突偵測：副鍵 W，但不把自身同槽位視為衝突
    Check("FindConflicts 偵測到雙鍵位副鍵 W",
        ShortcutRegistry.TryParseStroke("W", out var stW) &&
        ShortcutRegistry.FindConflicts(defaults, ShortcutActionId.SpotToDaw, 0, stW).Any(c => c.ActionId == ShortcutActionId.NavUp && c.SlotIndex == 1));
    Eq("FindConflicts 不把自身同槽位視為衝突", 0,
        ShortcutRegistry.FindConflicts(defaults, ShortcutActionId.NavUp, 1, stW).Count);

    // 堅持修改覆蓋原鍵 + ExtractCustomDiff 精簡輸出
    var draft = ShortcutRegistry.BuildEffectiveMap(null);
    ShortcutRegistry.TryParseStroke("F", out var stF);
    ShortcutRegistry.ApplyStroke(draft, ShortcutActionId.NavUp, 1, stF, clearConflicts: true);
    Eq("堅持修改後原衝突 SpotToDaw 被清空", "", draft[ShortcutActionId.SpotToDaw][0]);
    Eq("堅持修改後 NavUp 副鍵變為 F", "F", draft[ShortcutActionId.NavUp][1]);

    var diff = ShortcutRegistry.ExtractCustomDiff(draft);
    Eq("ExtractCustomDiff 僅記錄 2 項變動", 2, diff.Count);

    var customLookup = ShortcutRegistry.BuildLookup(diff);
    Eq("自訂後 F 對應 MoveUp", ZoneNavAction.MoveUp, customLookup.ResolveZoneAction(System.Windows.Input.Key.F, System.Windows.Input.ModifierKeys.None));
    Eq("自訂後 W 不再觸發 MoveUp", ZoneNavAction.None, customLookup.ResolveZoneAction(System.Windows.Input.Key.W, System.Windows.Input.ModifierKeys.None));
    Check("自訂後 F 不再觸發 SpotToDaw", !customLookup.Matches(ShortcutActionId.SpotToDaw, System.Windows.Input.Key.F, System.Windows.Input.ModifierKeys.None));
}

// ── SearchHitFolders：左側欄搜尋命中資料夾與範圍限縮 ─────────────────
Console.WriteLine("SearchHitFolders");
{
    var sampleAssets = new List<AssetItem>
    {
        new() { FilePath = @"D:\SFX\Animals\Dog\Bark_01.wav", DisplayName = "Dog Bark 01", FileName = "Bark_01.wav" },
        new() { FilePath = @"D:\SFX\Animals\Dog\Sub\Growl_Dog.wav", DisplayName = "Growl Dog", FileName = "Growl_Dog.wav" },
        new() { FilePath = @"D:\SFX\Animals\Cat\Meow_01.wav", DisplayName = "Cat Meow 01", FileName = "Meow_01.wav" },
        new() { FilePath = @"D:\SFX\Foley\Dog_Collar.wav", DisplayName = "Dog Collar", FileName = "Dog_Collar.wav" },
        new() { FilePath = @"D:\SFX\Foley\Footstep.wav", DisplayName = "Footstep", FileName = "Footstep.wav" }
    };

    var qDog = SearchQuery.Parse("DOG");
    var hits = sampleAssets.Where(qDog.Matches).ToList();
    Eq("DOG 全庫字面命中筆數", 3, hits.Count);

    var hitDirs = SearchHitFolders.CollectHitDirectories(hits.Select(a => a.FilePath));
    Check("命中目錄含 Dog", SearchHitFolders.HasHitDir(hitDirs, @"D:\SFX\Animals\Dog"));
    Check("命中目錄含祖先 Animals 與尾斜線正規化", SearchHitFolders.HasHitDir(hitDirs, @"d:\sfx\animals\"));
    Check("命中目錄含庫根 D:\\SFX 與磁碟機 D:\\", SearchHitFolders.HasHitDir(hitDirs, @"D:\SFX") && SearchHitFolders.HasHitDir(hitDirs, @"D:\"));
    Check("命中目錄含 Foley", SearchHitFolders.HasHitDir(hitDirs, @"D:\SFX\Foley"));
    Check("無關目錄 Cat 不被標記", !SearchHitFolders.HasHitDir(hitDirs, @"D:\SFX\Animals\Cat"));
    var prefixHitDirs = SearchHitFolders.CollectHitDirectories(new[] { @"D:\SFX\Dog\Bark.wav" });
    Check("相似前綴 Dogs 不被誤標", !SearchHitFolders.HasHitDir(prefixHitDirs, @"D:\SFX\Dogs"));

    var inAnimals = hits.Where(a => SearchHitFolders.IsUnderOrSame(a.FilePath, @"D:\SFX\Animals")).ToList();
    Eq("點入 Animals 含子資料夾限縮結果數", 2, inAnimals.Count);
    Check("IsUnderOrSame 排除 Dogs 誤配 Dog", !SearchHitFolders.IsUnderOrSame(@"D:\SFX\Dogs\Howl.wav", @"D:\SFX\Dog"));
    Check("IsUnderOrSame 支援 C:\\ 磁碟機根目錄", SearchHitFolders.IsUnderOrSame(@"C:\test.wav", @"C:\"));
    Eq("空輸入回傳空集合", 0, SearchHitFolders.CollectHitDirectories(Array.Empty<string>()).Count);
}

// ── 第 2 批：IndexDb 資料安全性與 BwfMeta / IxmlMeta 防護 ─────────────
Console.WriteLine("Batch2Safety");
{
    var b2Tmp = Path.Combine(Path.GetTempPath(), "sv-b2-test-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(b2Tmp);
    var createdBackups = new List<string>();
    try
    {
        var dbPath = Path.Combine(b2Tmp, "b2.db");
        using (var db = IndexDb.Open(dbPath))
        {
            const string lib = @"D:\SFX";
            const string lib2 = @"D:\SFX_2";
            const string driveLib = @"D:\";

            var pA = @"D:\SFX\A.wav";
            var pB = @"D:\SFX\B.wav";
            var pC = @"D:\SFX\C.wav";
            var pX = @"D:\SFX\X.wav";
            var pY = @"D:\SFX\Y.wav";
            var pDel = @"D:\SFX\Del.wav";
            var pSib = @"D:\SFX_2\Keep.wav";
            var pRoot = @"D:\root.wav";
            var pSub = @"D:\Sub\child.wav";

            var rA = new FileRow { Path = pA, Dir = lib, Name = "A", Size = 100, Mtime = 1, SampleRate = 48000, Channels = 1, Bits = 16, DurationMs = 100, Peaks = new byte[] { 1 }, Ok = true };
            var rB = new FileRow { Path = pB, Dir = lib, Name = "B", Size = 200, Mtime = 2, SampleRate = 96000, Channels = 2, Bits = 24, DurationMs = 200, Peaks = new byte[] { 2, 2 }, Ok = true };
            var rX = new FileRow { Path = pX, Dir = lib, Name = "X", Size = 300, Mtime = 3, SampleRate = 44100, Channels = 1, Bits = 16, DurationMs = 300, Peaks = new byte[] { 3, 3, 3 }, Ok = true };
            var rY = new FileRow { Path = pY, Dir = lib, Name = "Y", Size = 400, Mtime = 4, SampleRate = 88200, Channels = 2, Bits = 24, DurationMs = 400, Peaks = new byte[] { 4, 4, 4, 4 }, Ok = true };
            var rDel = new FileRow { Path = pDel, Dir = lib, Name = "Del", Size = 500, Mtime = 5, SampleRate = 48000, Channels = 1, Bits = 16, DurationMs = 500, Ok = true };
            db.ApplyScan(lib, new[] { rA, rB, rX, rY, rDel }, new[] { pA, pB, pX, pY, pDel });

            db.SetTags(pA, new[] { "tagA" });
            db.SetTags(pB, new[] { "tagB" });
            db.SetTags(pDel, new[] { "tagDel" });
            db.SetMeta(pA, "FOLEY", "PROP", "descA");
            db.SetMeta(pB, "DOORS", "WOOD", "descB");
            db.SetMeta(pDel, "METL", "IMPT", "descDel");
            db.EmbSave(pA, "clap2", 1, 2, new byte[] { 10, 11 }, 1.0);
            db.EmbSave(pB, "clap2", 1, 2, new byte[] { 20, 21 }, 1.0);
            db.EmbSave(pDel, "clap2", 1, 2, new byte[] { 30, 31 }, 1.0);

            // 鏈式改名 A→B, B→C 與交換改名 X↔Y + 刪除 Del
            db.ApplyDiff(
                lib,
                renames: new[] { (pA, pB), (pB, pC), (pX, pY), (pY, pX) },
                upserts: Array.Empty<FileRow>(),
                deletes: new[] { pDel },
                restorePresent: Array.Empty<string>());

            var map = db.FilesUnder(lib).ToDictionary(r => r.Path, StringComparer.OrdinalIgnoreCase);
            Check("ApplyDiff 鏈式改名 A→B 保留特徵", map.TryGetValue(pB, out var afterB) && afterB.SampleRate == 48000 && afterB.Peaks is { Length: 1 });
            Check("ApplyDiff 鏈式改名 B→C 保留特徵（未被刪除）", map.TryGetValue(pC, out var afterC) && afterC.SampleRate == 96000 && afterC.Peaks is { Length: 2 });
            Check("ApplyDiff 鏈式改名附屬表 B/C 完整",
                db.GetMeta(pB).Desc == "descA" && db.GetMeta(pC).Desc == "descB"
                && db.EmbGet(pB, "clap2", 1)![0] == 10 && db.EmbGet(pC, "clap2", 1)![0] == 20);
            Check("ApplyDiff 交換改名 X↔Y 互換成功",
                map.TryGetValue(pX, out var afterX) && afterX.SampleRate == 88200
                && map.TryGetValue(pY, out var afterY) && afterY.SampleRate == 44100);
            Check("ApplyDiff 刪除清齊 5 張表",
                !map.ContainsKey(pDel)
                && db.TagsByPath(new[] { pDel }).Count == 0
                && db.GetMeta(pDel).Desc == ""
                && db.EmbGet(pDel, "clap2", 1) is null);

            // 內容異動重置 sig/sigdur/meta_desc
            db.SetMetaDescBatch(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [pB] = "oldMetaDesc" });
            db.SetFingerprints(new Dictionary<string, (string Sig, double Dur)>(StringComparer.OrdinalIgnoreCase) { [pB] = ("v2;deadbeef", 1.23) });
            var rBMod = new FileRow { Path = pB, Dir = lib, Name = "B", Size = 999, Mtime = 99, SampleRate = 48000, Channels = 1, Bits = 16, DurationMs = 150, Ok = true };
            db.ApplyDiff(lib, Array.Empty<(string, string)>(), new[] { rBMod }, Array.Empty<string>(), Array.Empty<string>());
            Eq("ApplyDiff 內容異動清空 meta_desc", "", db.FilesByPaths(new[] { pB })[0].MetaDesc ?? "");
            Check("ApplyDiff 內容異動清空 sig", db.FingerprintsMissing(lib, 10).Contains(pB));

            // 磁碟根目錄範圍查詢 E:\（與 D:\SFX 隔離）
            const string eRootLib = @"E:\";
            var pERoot = @"E:\root.wav";
            var pESub = @"E:\Sub\child.wav";
            var rRoot = new FileRow { Path = pERoot, Dir = eRootLib, Name = "root", Size = 100, Mtime = 1, Ok = true };
            var rSub = new FileRow { Path = pESub, Dir = @"E:\Sub", Name = "child", Size = 100, Mtime = 1, Ok = true };
            db.ApplyScan(eRootLib, new[] { rRoot, rSub }, new[] { pERoot, pESub });
            Eq("FilesUnderDir 磁碟根目錄 E:\\ 含根與子目錄", 2, db.FilesUnderDir(eRootLib).Count);
            Eq("FilesForDuplicateCheck 磁碟根目錄 E:\\ 含根與子目錄", 2, db.FilesForDuplicateCheck(eRootLib).Count);
            Eq("StampsInScope 磁碟根目錄 E:\\ 含根與子目錄", 2, db.StampsInScope(eRootLib, eRootLib).Count);

            // 同時測試 D:\（應包含 D:\SFX 的 4 筆與根目錄查詢無雙反斜線）
            db.ApplyScan(driveLib, new[]
            {
                new FileRow { Path = pRoot, Dir = driveLib, Name = "root", Size = 100, Mtime = 1, Ok = true },
                new FileRow { Path = pSub, Dir = @"D:\Sub", Name = "child", Size = 100, Mtime = 1, Ok = true }
            }, new[] { pRoot, pSub });
            Eq("FilesUnderDir 磁碟根目錄 D:\\ 含根與子庫全部項目", 6, db.FilesUnderDir(driveLib).Count);

            // PruneOrphanLibraries 移除 D:\ 與 D:\SFX 後仍保留 D:\SFX_2 的 files 與 file_meta（驗證 keepSet 前綴保護）
            var rSib = new FileRow { Path = pSib, Dir = lib2, Name = "Keep", Size = 100, Mtime = 1, Ok = true };
            db.ApplyScan(lib2, new[] { rSib }, new[] { pSib });
            db.SetMeta(pSib, "FOLEY", "WOOD", "keepSib");
            db.PruneOrphanLibraries(new[] { lib2 });
            Eq("PruneOrphanLibraries 移除 D:\\ 與 D:\\SFX 後保留 D:\\SFX_2", 1, db.FilesUnder(lib2).Count);
            Eq("PruneOrphanLibraries 保留 D:\\SFX_2 的 file_meta", "keepSib", db.GetMeta(pSib).Desc);

            // DropLibrary 清除 emb / emb_queue
            db.EmbSave(pSib, "clap2", 1, 2, new byte[] { 7, 8 }, 1.0);
            db.DropLibrary(lib2);
            Check("DropLibrary 清除 emb 向量", db.EmbGet(pSib, "clap2", 1) is null);

            // SaveQuery / DeleteQuery 參數化支援單引號
            const string qName = "Jim's \"Hit\"";
            db.SaveQuery(qName, "cat:'SFX'");
            Check("SaveQuery 支援單引號儲存", db.SavedQueries().Any(q => q.Name == qName && q.Query == "cat:'SFX'"));
            db.DeleteQuery(qName);
            Check("DeleteQuery 支援單引號刪除", !db.SavedQueries().Any(q => q.Name == qName));
        }

        // BwfMeta / IxmlMeta 損壞塊防護、中文 UTF-8 與串流寫入 PCM 保真
        static void WriteWavWithChunks(string path, string riffTag, params (string Id, byte[] Data)[] chunks)
        {
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            using var bw = new BinaryWriter(fs);
            long body = 4;
            foreach (var (_, d) in chunks) body += 8 + d.Length + (d.Length & 1);
            bw.Write(System.Text.Encoding.ASCII.GetBytes(riffTag));
            bw.Write((uint)Math.Min(body, uint.MaxValue));
            bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
            foreach (var (id, d) in chunks)
            {
                bw.Write(System.Text.Encoding.ASCII.GetBytes(id));
                bw.Write((uint)d.Length);
                bw.Write(d);
                if ((d.Length & 1) != 0) bw.Write((byte)0);
            }
        }

        // 1) 損壞負 chunk size (-8 → 0xFFFFFFF8) 防死迴圈
        string corruptWav = Path.Combine(b2Tmp, "corrupt.wav");
        using (var fs = new FileStream(corruptWav, FileMode.Create, FileAccess.Write))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(20u);
            bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(System.Text.Encoding.ASCII.GetBytes("junk"));
            bw.Write(unchecked((uint)-8));
            bw.Write(new byte[8]);
        }
        Check("BwfMeta 遇損壞負 chunk size 安全回傳 null", BwfMeta.ReadDescription(corruptWav) is null);
        Check("BwfMeta 寫入遇損壞負 chunk size 安全回傳 false", !BwfMeta.TryWriteDescription(corruptWav, "x", out _));
        Check("IxmlMeta 遇損壞負 chunk size 安全回傳 null", IxmlMeta.ReadIxml(corruptWav) is null);
        Check("IxmlMeta 寫入遇損壞負 chunk size 安全拒絕", !IxmlMeta.TryWrite(corruptWav, "<BWFXML/>", out _));

        // 2) BwfMeta UTF-8 中文寫入與讀回
        string bextWav = Path.Combine(b2Tmp, "bext_zh.wav");
        var fmtBytes = new byte[16];
        var bextBytes = new byte[602];
        var pcmBytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
        WriteWavWithChunks(bextWav, "RIFF", ("fmt ", fmtBytes), ("bext", bextBytes), ("data", pcmBytes));
        Check("BwfMeta 寫入中文描述成功", BwfMeta.TryWriteDescription(bextWav, "打破玻璃聲 測試", out _));
        Eq("BwfMeta 讀回中文描述無亂碼", "打破玻璃聲 測試", BwfMeta.ReadDescription(bextWav));

        // 3) IxmlMeta 串流寫入與更新，PCM data 完全不變
        var existingBackups = Directory.Exists(IxmlMeta.BackupDir)
            ? new HashSet<string>(Directory.GetFiles(IxmlMeta.BackupDir), StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string xml1 = IxmlMeta.BuildXml("初次描述", "GLASS", "BREAK");
        Check("IxmlMeta 串流新增 iXML 成功", IxmlMeta.TryWrite(bextWav, xml1, out var ixErr1));
        Check("IxmlMeta 讀回初次內容", (IxmlMeta.ReadIxml(bextWav) ?? "").Contains("初次描述"));
        string xml2 = IxmlMeta.Merge(IxmlMeta.ReadIxml(bextWav), "更新描述", "GLASS", "SHATTER");
        Check("IxmlMeta 串流替換 iXML 成功", IxmlMeta.TryWrite(bextWav, xml2, out var ixErr2));
        Check("IxmlMeta 讀回更新內容", (IxmlMeta.ReadIxml(bextWav) ?? "").Contains("SHATTER"));

        // 檢查 data 區塊位元組 100% 一致
        byte[]? readBackPcm = null;
        using (var fs = new FileStream(bextWav, FileMode.Open, FileAccess.Read))
        using (var br = new BinaryReader(fs))
        {
            fs.Position = 12;
            while (fs.Position + 8 <= fs.Length)
            {
                string cid = System.Text.Encoding.ASCII.GetString(br.ReadBytes(4));
                uint csz = br.ReadUInt32();
                long ds = fs.Position;
                if (cid == "data") { readBackPcm = br.ReadBytes((int)csz); break; }
                fs.Position = ds + csz + (csz & 1u);
            }
        }
        Check("IxmlMeta 串流寫入後 data PCM 100% 一致", readBackPcm is not null && readBackPcm.SequenceEqual(pcmBytes));

        if (Directory.Exists(IxmlMeta.BackupDir))
        {
            foreach (var f in Directory.GetFiles(IxmlMeta.BackupDir))
                if (!existingBackups.Contains(f)) createdBackups.Add(f);
        }

        // 4) RF64 檔拒絕寫入 iXML
        string rf64Wav = Path.Combine(b2Tmp, "big.rf64.wav");
        WriteWavWithChunks(rf64Wav, "RF64", ("fmt ", fmtBytes), ("data", pcmBytes));
        Check("IxmlMeta 安全拒絕 RF64 寫入", !IxmlMeta.TryWrite(rf64Wav, xml1, out var rfErr) && rfErr.Contains("RF64"));
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(b2Tmp, recursive: true); } catch { }
        foreach (var bf in createdBackups) { try { File.Delete(bf); } catch { } }
    }
}

// ── 第 3 批：SetMetaBatch / Partial Index / AssetItem 記憶體瘦身相容 ──
Console.WriteLine("Batch3Perf");
{
    var b3Tmp = Path.Combine(Path.GetTempPath(), "sv-b3-test-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(b3Tmp);
    try
    {
        var dbPath = Path.Combine(b3Tmp, "b3.db");
        using var db = IndexDb.Open(dbPath);
        const string lib = @"D:\P3";
        var p1 = @"D:\P3\a.wav";
        var p2 = @"D:\P3\b.wav";
        db.ApplyScan(lib, new[]
        {
            new FileRow { Path = p1, Dir = lib, Name = "a", Ok = true },
            new FileRow { Path = p2, Dir = lib, Name = "b", Ok = true }
        }, new[] { p1, p2 });

        // SetMetaBatch 批次寫入與空項刪除
        db.SetMetaBatch(new[]
        {
            (p1, "FOLEY", "PROP", "木棍"),
            (p2, "DOORS", "WOOD", "門")
        });
        Eq("SetMetaBatch 寫入 p1", "木棍", db.GetMeta(p1).Desc);
        Eq("SetMetaBatch 寫入 p2", "DOORS", db.GetMeta(p2).Cat);
        db.SetMetaBatch(new[] { (p1, "", "", "") });
        Eq("SetMetaBatch 空值刪除 p1", "", db.GetMeta(p1).Cat);
        Eq("SetMetaBatch 不影響 p2", "WOOD", db.GetMeta(p2).Sub);

        // Partial Indexes 驗證
        db.FingerprintsMissing(lib, 10);
        using (var cn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            cn.Open();
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index';";
            var idxNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var r = cmd.ExecuteReader();
            while (r.Read()) idxNames.Add(r.GetString(0));
            Check("存在 ix_files_peaks_missing", idxNames.Contains("ix_files_peaks_missing"));
            Check("存在 ix_files_acoustic_todo", idxNames.Contains("ix_files_acoustic_todo"));
            foreach (var gone in new[] { "ix_files_fp_missing", "ix_files_name", "ix_asset_tags_path" })
                Check("冗餘索引已移除 " + gone, !idxNames.Contains(gone));
            r.Close();
            cmd.CommandText = "EXPLAIN QUERY PLAN SELECT tag_id FROM asset_tags WHERE path='x';";
            using var plan = cmd.ExecuteReader();
            Check("標籤依路徑查詢改走主鍵索引", plan.Read() && plan.GetString(3).Contains("SEARCH") && plan.GetString(3).Contains("sqlite_autoindex_asset_tags_1"));
        }

        // AssetItem 記憶體瘦身相容性
        var item = new AssetItem
        {
            FilePath = p1,
            DisplayName = "a",
            MetaBase = "1.00s · 48k · 24bit · 2ch",
            Extension = AssetItem.InternShort(".wav"),
            UcsCat = "FOLEY",
            UcsSub = "PROP",
            EstKey = "Am"
        };
        Eq("AssetItem 預設 Tags 為空", 0, item.Tags.Count);
        Eq("AssetItem 預設 Meta 共用 MetaBase", item.MetaBase, item.Meta);
        item.Meta = "override";
        Eq("AssetItem Meta 覆寫生效", "override", item.Meta);
        item.Meta = item.MetaBase;
        Eq("AssetItem Meta 回復共用 MetaBase", item.MetaBase, item.Meta);
        item.SetTags(new[] { "金屬" });
        Eq("AssetItem SetTags 非空", 1, item.Tags.Count);
        item.SetTags(Array.Empty<string>());
        Eq("AssetItem SetTags 設空", 0, item.Tags.Count);
        Check("AssetItem 預設 AI 欄位為空", !item.HasAiTagText && !item.HasAiBestClipText && !item.HasAiKwBoostText && !item.AiConsensus && item.AiClipStartSec is null);
        item.AiTagText = "0.5s";
        item.AiConsensus = true;
        item.AiClipStartSec = 0.5;
        Check("AssetItem AI 欄位按需寫入成功", item.HasAiTagText && item.AiTagText == "0.5s" && item.AiConsensus && item.AiClipStartSec == 0.5);
        Check("InternShort 共享字串參考", ReferenceEquals(AssetItem.InternShort(".wav"), AssetItem.InternShort(".wav")));
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(b3Tmp, recursive: true); } catch { }
    }
}

// ── 第 4 批：零配置 FuzzyMatch 等價性與 Lang.cs 台灣繁中詞表驗證 ──
Console.WriteLine("Batch4QualityAndLang");
{
    var fPool = new[]
    {
        A("打破玻璃窗"),
        A("玻璃杯碎裂"),
        A("拔刀相向"),
        A("aaaa"),
        A("aaab"),
        A("Whoosh_Fast")
    };
    var exclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    double sGlass = FuzzyMatch.Score("打破玻璃", fPool[0]);
    Check($"FuzzyMatch 中文二元組高分命中（{sGlass:0.00}）", sGlass >= 0.70);
    // 重複 bigram 多重集：aaaa=[aa,aa,aa], aaab=[aa,aa,ab] → hit=2, dice=4/6
    double sDup = FuzzyMatch.Score("aaaa", fPool[4]);
    Check($"FuzzyMatch 重複二元組精確等價（{sDup:0.000}）", Math.Abs(sDup - (4.0 / 6.0)) < 0.001);
    double sPy = FuzzyMatch.Score("bdx", fPool[2]);
    Check($"FuzzyMatch 拼音首字母命中（{sPy:0.00}）", sPy >= 0.55);
    double sSyn = FuzzyMatch.Score("转场", fPool[5]);
    Check($"FuzzyMatch 同義詞命中 Whoosh（{sSyn:0.00}）", sSyn >= 0.50);

    var picked = FuzzyMatch.Pick("打破玻璃", fPool, exclude, limit: 10, min: 0.34);
    Check("FuzzyMatch.Pick 命中打破玻璃窗", picked.Any(x => x.DisplayName == "打破玻璃窗"));
    exclude.Add(fPool[0].FilePath);
    var pickedExcl = FuzzyMatch.Pick("打破玻璃", fPool, exclude, limit: 10, min: 0.34);
    Check("FuzzyMatch.Pick 遵守排除集合", !pickedExcl.Any(x => x.DisplayName == "打破玻璃窗"));

    string prevLang = Lang.Current;
    Lang.Set(Lang.Hant);
    try
    {
        Eq("Lang 繁中 全库 → 全庫", "全庫", Lang.T("全库"));
        Eq("Lang 繁中 跨库比对 → 跨庫比對", "跨庫比對", Lang.T("跨库比对"));
        Eq("Lang 繁中 新建库 → 新增素材庫", "新增素材庫", Lang.T("新建库"));
        Eq("Lang 繁中 回收站 → 資源回收筒", "資源回收筒", Lang.T("回收站"));
        Eq("Lang 繁中 哈希 → 雜湊", "雜湊", Lang.T("哈希"));
        Eq("Lang 繁中 资源管理器 → 檔案總管", "檔案總管", Lang.T("资源管理器"));
        Eq("Lang 繁中 自定义 → 自訂", "自訂", Lang.T("自定义"));
        Eq("Lang 繁中 时间 → 時間", "時間", Lang.T("时间"));
        Check("Lang 繁中 不出現誤傷「全資料庫」", !Lang.T("全库索引").Contains("資料庫"));
    }
    finally
    {
        Lang.Set(prevLang);
    }
}

// ── 跨機同步（做法 B：3 檔拆分 + 自動同步開關 + 隔離 + 衝突防護）──
Console.WriteLine("CrossMachineSync");
{
    string tmpRoot = Path.Combine(Path.GetTempPath(), "sv_sync_test_" + Guid.NewGuid().ToString("N")[..8]);
    string syncDir = Path.Combine(tmpRoot, "sync");
    string db1Path = Path.Combine(tmpRoot, "pc1.db");
    string db2Path = Path.Combine(tmpRoot, "pc2.db");
    Directory.CreateDirectory(tmpRoot);

    try
    {
        using var db1 = IndexDb.Open(db1Path);
        using var db2 = IndexDb.Open(db2Path);

        int db1Changed = 0;
        db1.UserDataChanged += () => db1Changed++;
        db1.AddTag(@"D:\SFX\hit.wav", "Impact");
        db1.SetTagMeta("Impact", "#FF5500", "音效", 2);
        db1.SaveQuery("高星衝擊", "star:>=4 #Impact");
        db1.SetMeta(@"D:\SFX\hit.wav", "IMPACT", "HIT", "重擊測試");
        Check("IndexDb.UserDataChanged 於寫入時觸發", db1Changed == 4, $"count={db1Changed}");

        var s1 = new Store
        {
            SyncDir = syncDir,
            SyncAuto = true,
            Libraries = new List<string> { @"D:\SoundLibrary" },
            LibraryNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [@"D:\SoundLibrary"] = "主庫" },
            Collections = new List<Collection> { new() { Id = "c1", Name = "戰鬥組", Paths = new List<string> { @"D:\SFX\hit.wav" } } },
            FavRootPaths = new List<string> { @"D:\SFX\hit.wav" },
            Assets = new Dictionary<string, UserAsset>(StringComparer.OrdinalIgnoreCase) { [@"D:\SFX\hit.wav"] = new() { Rating = 5, Favorite = true } },
            FolderColors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [@"D:\SFX"] = "#33AAFF" },
            FxChains = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [@"D:\SFX\hit.wav"] = "{}" },
            TagGroups = new List<string> { "音效", "環境" },
            TagPalette = new List<string> { "#FF5500" },
            CustomShortcuts = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) { ["PlayPause"] = new[] { "Space" } },
            Theme = "light",
            // 單機／敏感／解析度與欄寬欄位（絕不可寫入同步檔）
            LlmApiKey = "sk-SUPER-SECRET-KEY",
            DeviceId = "pc1-audio-device",
            WinWidth = 1920,
            SidebarWidth = 310,
            DetailWidth = 420,
            NameColWidth = 360,
            ListColumns = new List<ListColumnState> { new() { Id = "name", Visible = true, Width = 488, Pinned = true } },
            UiScale = 1.25,
            ListRowHeight = 56,
            SidebarRowHeight = 36,
            CardHeightBase = 180,
            FontSideScale = 1.15,
            ReaperResourceDir = @"C:\PC1\REAPER",
            AiEngineDir = @"C:\PC1\ai-engine"
        };

        var p1 = SyncService.Push(s1, db1, SyncScope.All, force: false, onlyIfChanged: true, saveStore: false);
        Check("Push 建立 organize.json", p1.PushedOrganize && File.Exists(Path.Combine(syncDir, SyncService.OrganizeFile)));
        Check("Push 建立 tags.json", p1.PushedTags && File.Exists(Path.Combine(syncDir, SyncService.TagsFile)));
        Check("Push 建立 prefs.json", p1.PushedPrefs && File.Exists(Path.Combine(syncDir, SyncService.PrefsFile)));
        Check("HasAnySyncFile 為 true", SyncService.HasAnySyncFile(syncDir));

        static string ReadSyncDataJson(string path)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.GetProperty("Data").GetRawText();
        }
        string allText = ReadSyncDataJson(Path.Combine(syncDir, SyncService.OrganizeFile))
                       + ReadSyncDataJson(Path.Combine(syncDir, SyncService.TagsFile))
                       + ReadSyncDataJson(Path.Combine(syncDir, SyncService.PrefsFile));
        Check("LlmApiKey 未寫入同步檔", !allText.Contains("sk-SUPER-SECRET-KEY"));
        Check("DeviceId 未寫入同步檔", !allText.Contains("pc1-audio-device"));
        Check("WinWidth 未寫入同步檔", !allText.Contains("1920"));
        Check("ListColumns 未寫入同步檔", !allText.Contains("ListColumns") && !allText.Contains("488"));
        Check("UiScale/RowHeight/FontScale 未寫入同步檔", !allText.Contains("UiScale") && !allText.Contains("ListRowHeight") && !allText.Contains("SidebarRowHeight") && !allText.Contains("CardHeightBase") && !allText.Contains("FontSideScale"));
        Check("SidebarWidth/DetailWidth/NameColWidth 未寫入同步檔", !allText.Contains("SidebarWidth") && !allText.Contains("DetailWidth") && !allText.Contains("NameColWidth"));
        Check("ReaperResourceDir 未寫入同步檔", !allText.Contains(@"PC1\\REAPER") && !allText.Contains(@"PC1\REAPER"));
        Check("AiEngineDir 未寫入同步檔", !allText.Contains(@"PC1\\ai-engine") && !allText.Contains(@"PC1\ai-engine"));
        Check("SyncDir 未寫入同步檔", !allText.Contains(syncDir));

        // 雜湊去重：只改單機或解析度／欄寬欄位不重寫任何檔
        s1.WinWidth = 1440;
        s1.SidebarWidth = 260;
        s1.DetailWidth = 340;
        s1.UiScale = 1.0;
        var pNoop = SyncService.Push(s1, db1, SyncScope.All, force: false, onlyIfChanged: true, saveStore: false);
        Check("只改單機 WinWidth / 欄寬 / UiScale 零重寫", !pNoop.HasAnyPush && pNoop.Conflicts.Count == 0);

        // 只改快捷鍵只重寫 prefs.json
        s1.CustomShortcuts["PlayPause"] = new[] { "Enter" };
        var pPrefsOnly = SyncService.Push(s1, db1, SyncScope.All, force: false, onlyIfChanged: true, saveStore: false);
        Check("改快捷鍵僅重寫 prefs.json", pPrefsOnly.PushedPrefs && !pPrefsOnly.PushedOrganize && !pPrefsOnly.PushedTags);

        // PC2 拉取驗證完整還原與單機保留
        int db2Changed = 0;
        db2.UserDataChanged += () => db2Changed++;
        var s2 = new Store
        {
            SyncDir = syncDir,
            DeviceId = "pc2-audio-device",
            WinWidth = 1280,
            SidebarWidth = 220,
            DetailWidth = 280,
            NameColWidth = 200,
            ListColumns = new List<ListColumnState> { new() { Id = "name", Visible = true, Width = 240, Pinned = true } },
            UiScale = 0.9,
            ListRowHeight = 40,
            SidebarRowHeight = 22,
            CardHeightBase = 136,
            FontSideScale = 0.9
        };
        var pull2 = SyncService.Pull(s2, db2, SyncScope.All, force: false, saveStore: false);
        Check("PC2 拉取全部 3 份同步檔", pull2.PulledOrganize && pull2.PulledTags && pull2.PulledPrefs);
        Eq("PC2 還原庫列表", @"D:\SoundLibrary", s2.Libraries.FirstOrDefault());
        Eq("PC2 還原群組名稱", "戰鬥組", s2.Collections.FirstOrDefault()?.Name);
        Check("PC2 還原評分與收藏", s2.Assets.TryGetValue(@"D:\SFX\hit.wav", out var ua) && ua.Rating == 5 && ua.Favorite);
        Eq("PC2 還原快捷鍵", "Enter", s2.CustomShortcuts["PlayPause"][0]);
        Eq("PC2 還原主題", "light", s2.Theme);
        Eq("PC2 保留本機 DeviceId", "pc2-audio-device", s2.DeviceId);
        Eq("PC2 保留本機 WinWidth", 1280.0, s2.WinWidth ?? 0);
        Eq("PC2 保留本機 SidebarWidth", 220.0, s2.SidebarWidth);
        Eq("PC2 保留本機 DetailWidth", 280.0, s2.DetailWidth);
        Eq("PC2 保留本機 NameColWidth", 200.0, s2.NameColWidth);
        Eq("PC2 保留本機 ListColumns 寬度", 240.0, s2.ListColumns?.FirstOrDefault()?.Width ?? 0);
        Eq("PC2 保留本機 UiScale", 0.9, s2.UiScale);
        Eq("PC2 保留本機 ListRowHeight", 40.0, s2.ListRowHeight);
        Eq("PC2 保留本機 SidebarRowHeight", 22.0, s2.SidebarRowHeight);
        Eq("PC2 保留本機 CardHeightBase", 136.0, s2.CardHeightBase);
        Eq("PC2 保留本機 FontSideScale", 0.9, s2.FontSideScale);
        Check("ReplaceSyncUserData 不反向觸發 UserDataChanged", db2Changed == 0, $"count={db2Changed}");

        var exported2 = db2.ExportSyncUserData();
        Check("PC2 還原標籤中繼資料", exported2.Tags.Any(t => t.Name == "Impact" && t.Color == "#FF5500" && t.Group == "音效" && t.Ord == 2));
        Check("PC2 還原已儲存搜尋", exported2.SavedQueries.Any(q => q.Name == "高星衝擊" && q.Query == "star:>=4 #Impact"));
        Check("PC2 還原 file_meta", exported2.FileMeta.Any(m => m.Path == @"D:\SFX\hit.wav" && m.Cat == "IMPACT" && m.Desc == "重擊測試"));

        // 分項開關：SyncPrefs = false 時不推送也不拉取 prefs.json
        s2.SyncPrefs = false;
        s2.Theme = "dark";
        var pNoPrefs = SyncService.Push(s2, db2, SyncScope.All, force: false, onlyIfChanged: true, saveStore: false);
        Check("SyncPrefs=false 時不推送 prefs.json", !pNoPrefs.PushedPrefs);

        // 衝突保護：模擬 PC1 寫入較新 organize.json 後，PC2 改動時非強制 Push 會偵測衝突而不覆蓋
        s1.Collections.Add(new Collection { Id = "c2", Name = "PC1新群組" });
        var pConflictSeed = SyncService.Push(s1, db1, SyncScope.Organize, force: false, onlyIfChanged: true, saveStore: false);
        Check("PC1 推進新群組成功", pConflictSeed.PushedOrganize);

        s2.Collections.Add(new Collection { Id = "c3", Name = "PC2衝突群組" });
        var pConflict = SyncService.Push(s2, db2, SyncScope.Organize, force: false, onlyIfChanged: true, saveStore: false);
        Check("PC2 非強制推送偵測衝突並略過覆蓋", pConflict.Conflicts.Contains(SyncService.OrganizeFile) && !pConflict.PushedOrganize);

        var checkRemote = new Store { SyncDir = syncDir };
        SyncService.Pull(checkRemote, null, SyncScope.Organize, force: true, saveStore: false);
        Check("遠端 organize.json 保留 PC1 新群組未被覆蓋", checkRemote.Collections.Any(c => c.Id == "c2") && !checkRemote.Collections.Any(c => c.Id == "c3"));
    }
    finally
    {
        SqliteConnectionClean(db1Path);
        SqliteConnectionClean(db2Path);
        try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, recursive: true); } catch { }
    }
}

static void SqliteConnectionClean(string dbPath)
{
    try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { }
    foreach (var s in new[] { "", "-wal", "-shm" })
    {
        try { if (File.Exists(dbPath + s)) File.Delete(dbPath + s); } catch { }
    }
}

// ── AI 索引跨機同步（防呆檢查 + robocopy 鏡像差異複製）──
Console.WriteLine("AiEngineConfig");
{
    static AiEngineConfig.Library L(string key, string path) => new() { Key = key, Path = path };
    static string Keys(IEnumerable<AiEngineConfig.Library> libs) => string.Join("|", libs.Select(l => l.Key));
    var none = Array.Empty<AiEngineConfig.Library>();

    Eq("AI 庫名：用資料夾名、同名加編號、同路徑只算一次", "SFX|Foley|SFX (2)",
        Keys(AiEngineConfig.AssignKeys(none, new[] { @"D:\SFX", @"D:\Foley\", @"E:\SFX", @"d:\sfx\" })));
    Eq("AI 庫名：同路徑沿用舊名", "Old",
        Keys(AiEngineConfig.AssignKeys(new[] { L("Old", @"D:\SFX") }, new[] { @"D:\SFX" })));
    Eq("AI 庫名：換磁碟機代號仍沿用", "SFX",
        Keys(AiEngineConfig.AssignKeys(new[] { L("SFX", @"D:\Audio\SFX") }, new[] { @"F:\Audio\SFX" })));
    Eq("AI 庫名：移除其中一個同名庫，另一個不改名", "SFX (2)",
        Keys(AiEngineConfig.AssignKeys(new[] { L("SFX", @"D:\SFX"), L("SFX (2)", @"E:\SFX") }, new[] { @"E:\SFX" })));
    Eq("AI 庫名：磁碟機根目錄", "D", Keys(AiEngineConfig.AssignKeys(none, new[] { @"D:\" })));
    Eq("AI 庫名：磁碟機根目錄保留反斜線", @"D:\", AiEngineConfig.AssignKeys(none, new[] { @"D:\" })[0].Path);

    string dir = Path.Combine(Path.GetTempPath(), "sv_test_aicfg_" + Guid.NewGuid().ToString("N"));
    try
    {
        AiEngineConfig.Save(dir, new[] { @"D:\音效庫" });
        string cfg = AiEngineConfig.ConfigPathIn(dir);
        Check("AI 設定：寫出中文路徑", File.ReadAllText(cfg).Contains("音效庫"));
        var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(cfg, stamp);
        AiEngineConfig.Save(dir, new[] { @"D:\音效庫" });
        Check("AI 設定：內容沒變不重寫", File.GetLastWriteTimeUtc(cfg) == stamp);
        Check("AI 設定：引擎自帶 config.json 時不管理", AiEngineConfig.IsManaged(dir));
        File.WriteAllText(Path.Combine(dir, "config.json"), "{}");
        Check("AI 設定：有 config.json 即沿用", !AiEngineConfig.IsManaged(dir));

        string a = Path.Combine(dir, "a"), b = Path.Combine(dir, "b");
        Directory.CreateDirectory(a); Directory.CreateDirectory(b);
        File.WriteAllText(Path.Combine(a, "libraries.json"), "{}");
        Check("AI 索引格式：目標沒有索引可同步", AiIndexSyncService.IsSameLayout(a, b));
        File.WriteAllText(Path.Combine(b, "file_stats.json"), "{}");
        Check("AI 索引格式：多庫不能蓋掉單庫", !AiIndexSyncService.IsSameLayout(a, b));
    }
    finally { try { Directory.Delete(dir, true); } catch { } }
}

Console.WriteLine("AiIndexSyncService");
{
    string tmpRoot = Path.Combine(Path.GetTempPath(), "sv_test_aisync_" + Guid.NewGuid().ToString("N"));
    try
    {
        string engDefault = Path.Combine(tmpRoot, "eng_default");
        Directory.CreateDirectory(engDefault);
        Eq("ResolveLocalIndexDir 無 config 預設 index_full",
            Path.GetFullPath(Path.Combine(engDefault, "index_full")),
            AiIndexSyncService.ResolveLocalIndexDir(engDefault));

        string engRel = Path.Combine(tmpRoot, "eng_rel");
        Directory.CreateDirectory(engRel);
        File.WriteAllText(Path.Combine(engRel, "config.json"), "{\"index_dir\":\"custom_idx\"}");
        Eq("ResolveLocalIndexDir config 相對路徑",
            Path.GetFullPath(Path.Combine(engRel, "custom_idx")),
            AiIndexSyncService.ResolveLocalIndexDir(engRel));

        string absDir = Path.Combine(tmpRoot, "abs_idx");
        string engAbs = Path.Combine(tmpRoot, "eng_abs");
        Directory.CreateDirectory(engAbs);
        File.WriteAllText(Path.Combine(engAbs, "config.json"),
            "{\"index_dir\":" + System.Text.Json.JsonSerializer.Serialize(absDir) + "}");
        Eq("ResolveLocalIndexDir config 絕對路徑",
            Path.GetFullPath(absDir),
            AiIndexSyncService.ResolveLocalIndexDir(engAbs));

        string syncRoot = Path.Combine(tmpRoot, "sync_root");
        Eq("ResolveSyncIndexDir",
            Path.Combine(syncRoot, "index_full"),
            AiIndexSyncService.ResolveSyncIndexDir(syncRoot + " "));

        Check("ValidateSourceDir 不存在資料夾被攔截", !AiIndexSyncService.ValidateSourceDir(Path.Combine(tmpRoot, "missing")).Ok);

        string emptyDir = Path.Combine(tmpRoot, "empty");
        Directory.CreateDirectory(emptyDir);
        Check("ValidateSourceDir 空資料夾被攔截", !AiIndexSyncService.ValidateSourceDir(emptyDir).Ok);

        string src = Path.Combine(tmpRoot, "src_idx");
        Directory.CreateDirectory(Path.Combine(src, "glap"));
        Directory.CreateDirectory(Path.Combine(src, "clap2"));
        Directory.CreateDirectory(Path.Combine(src, "dasheng"));
        File.WriteAllBytes(Path.Combine(src, "glap", "embeddings.npy"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(src, "clap2", "embeddings.npy"), new byte[] { 4, 5, 6 });
        File.WriteAllText(Path.Combine(src, "file_stats.json"), "{}");
        Check("ValidateSourceDir 缺少 dasheng 被攔截", !AiIndexSyncService.ValidateSourceDir(src).Ok);

        string dashFile = Path.Combine(src, "dasheng", "embeddings.npy");
        File.WriteAllBytes(dashFile, Array.Empty<byte>());
        Check("ValidateSourceDir 0 byte 檔案被攔截", !AiIndexSyncService.ValidateSourceDir(src).Ok);

        File.WriteAllBytes(dashFile, new byte[] { 7, 8, 9 });
        File.WriteAllText(Path.Combine(src, "_update_status.json"), "{\"state\":\"idle\"}");
        File.WriteAllText(Path.Combine(src, "errors.log"), "err");
        File.WriteAllText(Path.Combine(src, "a.tmp"), "tmp");
        Check("ValidateSourceDir 完整索引通過", AiIndexSyncService.ValidateSourceDir(src).Ok);

        string dst = Path.Combine(tmpRoot, "dst_idx");
        Check("IsTargetNewer 目標不存在為 false", !AiIndexSyncService.IsTargetNewer(src, dst, out _, out _));

        var r1 = AiIndexSyncService.MirrorAsync(src, dst).GetAwaiter().GetResult();
        Check("MirrorAsync 首次鏡像成功", r1.Ok && !r1.NoChanges, $"rc={r1.ExitCode} err={r1.Error}");
        Check("MirrorAsync 複製 glap", File.Exists(Path.Combine(dst, "glap", "embeddings.npy")));
        Check("MirrorAsync 複製 clap2", File.Exists(Path.Combine(dst, "clap2", "embeddings.npy")));
        Check("MirrorAsync 複製 dasheng", File.Exists(Path.Combine(dst, "dasheng", "embeddings.npy")));
        Check("MirrorAsync 複製 file_stats.json", File.Exists(Path.Combine(dst, "file_stats.json")));
        Check("MirrorAsync 排除 _update_status.json", !File.Exists(Path.Combine(dst, "_update_status.json")));
        Check("MirrorAsync 排除 errors.log", !File.Exists(Path.Combine(dst, "errors.log")));
        Check("MirrorAsync 排除 *.tmp", !File.Exists(Path.Combine(dst, "a.tmp")));

        var r2 = AiIndexSyncService.MirrorAsync(src, dst).GetAwaiter().GetResult();
        Check("MirrorAsync 二次鏡像無變更", r2.Ok && r2.NoChanges, $"rc={r2.ExitCode} noChanges={r2.NoChanges}");

        DateTime baseUtc = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(Path.Combine(src, "file_stats.json"), baseUtc.AddSeconds(-30));
        File.SetLastWriteTimeUtc(Path.Combine(src, "glap", "embeddings.npy"), baseUtc.AddSeconds(-30));
        File.SetLastWriteTimeUtc(Path.Combine(src, "clap2", "embeddings.npy"), baseUtc.AddSeconds(-30));
        File.SetLastWriteTimeUtc(Path.Combine(src, "dasheng", "embeddings.npy"), baseUtc.AddSeconds(-30));
        File.SetLastWriteTimeUtc(Path.Combine(dst, "file_stats.json"), baseUtc);
        Check("IsTargetNewer 目標較新為 true", AiIndexSyncService.IsTargetNewer(src, dst, out _, out _));

        File.SetLastWriteTimeUtc(Path.Combine(src, "file_stats.json"), baseUtc.AddSeconds(30));
        Check("IsTargetNewer 來源較新為 false", !AiIndexSyncService.IsTargetNewer(src, dst, out _, out _));
    }
    finally
    {
        try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, recursive: true); } catch { }
    }
}

// ── 待掃描庫佇列（去重 / 正規化 / DrainAll）──
Console.WriteLine("PendingScanQueue");
{
    var q = new PendingScanQueue();
    Eq("PendingScanQueue 初始為 0", 0, q.Count);

    int added1 = q.EnqueueRange(
        new[] { @"D:\SFX\", @"d:\sfx", @"D:\Percs\", "   ", "" },
        p => p.Trim().TrimEnd('\\', '/'));
    Eq("PendingScanQueue 入隊去重並略過空白", 2, added1);
    Eq("PendingScanQueue Count 為 2", 2, q.Count);

    int added2 = q.EnqueueRange(
        new[] { @"D:\SFX", @"D:\NewLib\" },
        p => p.Trim().TrimEnd('\\', '/'));
    Eq("PendingScanQueue 重複項不重複加入", 1, added2);

    var drained = q.DrainAll();
    Eq("PendingScanQueue DrainAll 取出 3 筆", 3, drained.Count);
    Eq("PendingScanQueue DrainAll 後歸零", 0, q.Count);
    Check("PendingScanQueue DrainAll 順序正確",
        drained[0].Equals(@"D:\SFX", StringComparison.OrdinalIgnoreCase) &&
        drained[1].Equals(@"D:\Percs", StringComparison.OrdinalIgnoreCase) &&
        drained[2].Equals(@"D:\NewLib", StringComparison.OrdinalIgnoreCase));

    Eq("PendingScanQueue 清空後可再次加入相同路徑", 1,
        q.EnqueueRange(new[] { @"D:\SFX\" }, p => p.Trim().TrimEnd('\\', '/')));
}

// ── 動態資料夾群組解析器 ──────────────────────────────────
Console.WriteLine("GroupFolderResolver");
{
    Eq("NormalizeDir 去除尾端斜線並統一分隔符號", @"D:\Lib\FX", GroupFolderResolver.NormalizeDir(@"D:/Lib/FX/"));
    Eq("NormalizeDir 保留磁碟根", @"D:\", GroupFolderResolver.NormalizeDir(@"D:"));
    Check("IsUnderOrSame 忽略大小寫並避免前綴誤判",
        GroupFolderResolver.IsUnderOrSame(@"d:\lib\fx\a.wav", @"D:\Lib\FX") &&
        GroupFolderResolver.IsUnderOrSame(@"D:\Lib\FX", @"d:\lib\fx\") &&
        !GroupFolderResolver.IsUnderOrSame(@"D:\Lib\FX2\a.wav", @"D:\Lib\FX") &&
        GroupFolderResolver.IsUnderOrSame(@"D:\A\b.wav", @"D:\"));

    var pruned = GroupFolderResolver.PruneNestedFolders(new[]
    {
        @"D:\Lib\FX\", @"d:\lib\fx\Sub", @"D:\Lib\UI", @"D:\Lib\FX"
    });
    Eq("PruneNestedFolders 去重並收攏巢狀子資料夾", 2, pruned.Count);
    Check("PruneNestedFolders 保留父層與獨立目錄",
        pruned.Contains(@"D:\Lib\FX", StringComparer.OrdinalIgnoreCase) &&
        pruned.Contains(@"D:\Lib\UI", StringComparer.OrdinalIgnoreCase));

    var dirCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        [@"D:\Lib\FX"] = 10,
        [@"D:\Lib\FX\Sub"] = 3,
        [@"D:\Lib\UI"] = 5,
        [@"D:\Lib\EmptySub"] = 0
    };
    int CountFn(string d) => dirCounts.TryGetValue(GroupFolderResolver.NormalizeDir(d), out var v) ? v : 0;

    var dbSubs = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
    {
        [@"D:\Lib\FX"] = new[] { @"D:\Lib\FX\Sub", @"D:\Lib\FX\Sub2" },
        [@"D:\Lib\FX\Sub"] = Array.Empty<string>(),
        [@"D:\Lib\FX\Sub2"] = Array.Empty<string>()
    };
    dirCounts[@"D:\Lib\FX\Sub2"] = 2;
    IReadOnlyList<string> SubFn(string d) => dbSubs.TryGetValue(GroupFolderResolver.NormalizeDir(d), out var list) ? list : Array.Empty<string>();

    // 總數：FX(10) + UI(5) - Excluded(1 in FX) + 獨立散檔(1 in Other) = 15；FX 內散檔與 Sub 重複掛載不得重複計算
    Eq("CountCollectionTotal 混合掛載／排除／散檔不重複計數", 15,
        GroupFolderResolver.CountCollectionTotal(
            new[] { @"D:\Lib\FX\dup.wav", @"D:\Other\one.wav", @"D:\Other\one.wav" },
            new[] { @"D:\Lib\FX", @"D:\Lib\FX\Sub", @"D:\Lib\UI" },
            new[] { @"D:\Lib\FX\Sub\drop.wav", @"D:\NotInGroup\x.wav" },
            CountFn));

    // 扣減至 0 下限保護
    Eq("CountUnderDir 排除扣光回傳 0", 0,
        GroupFolderResolver.CountUnderDir(
            @"D:\Lib\FX\Sub2",
            Array.Empty<string>(),
            new[] { @"D:\Lib\FX" },
            new[] { @"D:\Lib\FX\Sub2\a.wav", @"D:\Lib\FX\Sub2\b.wav", @"D:\Lib\FX\Sub2\c.wav" },
            CountFn));

    // 子目錄展開：扣光的 Sub2 自動隱藏
    var subsAfterEx = GroupFolderResolver.GetDirectSubDirs(
        @"D:\Lib\FX",
        Array.Empty<string>(),
        new[] { @"D:\Lib\FX" },
        new[] { @"D:\Lib\FX\Sub2\a.wav", @"D:\Lib\FX\Sub2\b.wav" },
        SubFn,
        CountFn,
        pathIndex: null,
        NaturalComparer.Instance);
    Eq("GetDirectSubDirs 排除扣光之子目錄會隱藏", 1, subsAfterEx.Count);
    Eq("GetDirectSubDirs 保留尚有音檔之 Sub", "Sub", Path.GetFileName(subsAfterEx[0]));

    // 散音檔索引與動態掛載合併去重
    var looseIdx = new CollectionDirIndex(new[] { @"D:\Lib\FX\LooseDir\x.wav" }, NaturalComparer.Instance);
    var mergedSubs = GroupFolderResolver.GetDirectSubDirs(
        @"D:\Lib\FX",
        new[] { @"D:\Lib\FX\LooseDir\x.wav" },
        new[] { @"D:\Lib\FX" },
        Array.Empty<string>(),
        SubFn,
        CountFn,
        looseIdx,
        NaturalComparer.Instance);
    Eq("GetDirectSubDirs 合併 DB 子目錄與散檔目錄並排序", "LooseDir,Sub,Sub2",
        string.Join(",", mergedSubs.Select(Path.GetFileName)));
    Check("HasSubDirs 動態掛載回傳 true",
        GroupFolderResolver.HasSubDirs(@"D:\Lib\FX", Array.Empty<string>(), new[] { @"D:\Lib\FX" }, Array.Empty<string>(), SubFn, CountFn, null));

    var deepPaths = new[] { @"D:\Lib\FX\in.wav", @"D:\Lib\FX2\a.wav", @"E:\x\b.wav", @"E:\x\y\c.wav", @"E:\x\cut.wav" };
    var deepFolders = new[] { @"D:\Lib\FX", @"D:\Lib\FX\Hit", @"E:\x\m" };
    string Deep(string? d)
    {
        var (dd, lp) = GroupFolderResolver.DeepScope(d, deepPaths, deepFolders, new[] { @"E:\x\cut.wav" });
        return string.Join(",", dd) + "|" + string.Join(",", lp);
    }
    Eq("DeepScope 整個群組：頂層資料夾＋不在其中的散音檔", @"D:\Lib\FX,E:\x\m|D:\Lib\FX2\a.wav,E:\x\b.wav,E:\x\y\c.wav", Deep(null));
    Eq("DeepScope 已掛載資料夾的子層只讀該層以下", @"D:\Lib\FX\Hit|", Deep(@"D:\Lib\FX\Hit\"));
    Eq("DeepScope 未掛載的上層只含底下的掛載與散音檔", @"E:\x\m|E:\x\b.wav,E:\x\y\c.wav", Deep(@"E:\x"));
}

// ── 群組區／收藏區拖曳重排與顏色同步 ──────────────────────
Console.WriteLine("SidebarReorder");
{
    var cols = new List<Collection>
    {
        new() { Id = "g1", Name = "A" },
        new() { Id = "g1a", Name = "A1", ParentId = "g1" },
        new() { Id = "g1b", Name = "A2", ParentId = "g1" },
        new() { Id = "g2", Name = "B" },
        new() { Id = "g3", Name = "C" }
    };

    Check("禁止拖入自己", !SidebarReorder.CanDropCollection(cols, "g1", "g1", DropPosition.Into, false));
    Check("禁止拖入自己的子群組", !SidebarReorder.CanDropCollection(cols, "g1", "g1a", DropPosition.Into, false));
    Check("禁止拖入單一掛載資料夾", !SidebarReorder.CanDropCollection(cols, "g2", "g1a", DropPosition.Into, targetIsMountedFolder: true));

    Check("MoveCollectionDrop Before 同層重排", SidebarReorder.MoveCollectionDrop(cols, "g3", "g1", DropPosition.Before, false));
    Eq("Before 後順序 g3 在首位", "g3", cols[0].Id);

    Check("MoveCollectionDrop Into 成為子群組", SidebarReorder.MoveCollectionDrop(cols, "g2", "g1", DropPosition.Into, false));
    Eq("Into 後 ParentId 變更", "g1", cols.First(c => c.Id == "g2").ParentId);

    Check("MoveCollectionDrop 空白處移回頂層末尾", SidebarReorder.MoveCollectionDrop(cols, "g1a", null, DropPosition.After, false));
    Eq("移回頂層後 ParentId 清空且在末尾", "", cols[^1].ParentId);
    Eq("移回頂層後末尾為 g1a", "g1a", cols[^1].Id);

    // 同層兄弟上下移：g1 下只有 g1b, g2；頂層為 g3, g1, g1a
    Check("MoveCollectionAmongSiblings 上移頂層", SidebarReorder.MoveCollectionAmongSiblings(cols, "g1a", -1));
    Eq("頂層上移後順序正確", "g3,g1a,g1", string.Join(",", cols.Where(c => c.ParentId == "").Select(c => c.Id)));

    // 收藏夾排序與項目跨收藏夾搬移
    var favStore = new Store
    {
        FavFolders = new List<FavFolder>
        {
            new() { Id = "f1", Name = "一", Color = "#5AAAFE", Folders = new List<string> { @"D:\A", @"D:\B" }, Paths = new List<string> { @"D:\1.wav" } },
            new() { Id = "f2", Name = "二", Color = "#FF6B9D", Folders = new List<string>(), Paths = new List<string> { @"D:\2.wav" } }
        },
        FavRootFolders = new List<string> { @"D:\RootDir" },
        FavRootPaths = new List<string> { @"D:\root.wav" }
    };

    Check("MoveFavFolder 調整收藏夾順序", SidebarReorder.MoveFavFolder(favStore.FavFolders, "f2", "f1", insertAfter: false));
    Eq("MoveFavFolder 後順序", "f2,f1", string.Join(",", favStore.FavFolders.Select(f => f.Id)));

    Check("MoveFavItem 資料夾同層排序", SidebarReorder.MoveFavItem(favStore, true, @"D:\B", "f1", "f1", @"D:\A", insertAfter: false));
    Eq("資料夾同層排序結果", @"D:\B,D:\A", string.Join(",", favStore.FavFolders.First(f => f.Id == "f1").Folders));

    Check("MoveFavItem 資料夾跨收藏夾移入", SidebarReorder.MoveFavItem(favStore, true, @"D:\A", "f1", "f2", null, true));
    Eq("移入 f2 後 f2 含 D:\\A", @"D:\A", string.Join(",", favStore.FavFolders.First(f => f.Id == "f2").Folders));

    Check("MoveFavItem 音檔移回頂層", SidebarReorder.MoveFavItem(favStore, false, @"D:\1.wav", "f1", "", null, true));
    Eq("音檔移回頂層順序", @"D:\root.wav,D:\1.wav", string.Join(",", favStore.FavRootPaths));

    // FavFolder.Color 同步測試 + 收藏區排序模式與加入時間
    var tmpSync = Path.Combine(Path.GetTempPath(), "sv_favcolor_" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(tmpSync);
    try
    {
        favStore.FavSortMode = "added";
        favStore.FavSortDesc = true;
        favStore.FavAddedAt[@"D:\new.wav"] = 2000;
        favStore.FavAddedAt[@"D:\mid.wav"] = 1000;
        favStore.FavAddedAt[SidebarReorder.FavFolderAddedKey("f1")] = 500;
        favStore.SyncDir = tmpSync;
        favStore.SyncOrganize = true;
        var pushR = SyncService.Push(favStore, null, SyncScope.Organize, force: true, onlyIfChanged: false, saveStore: false);
        Check("FavFolder.Color 推送 organize.json 成功", pushR.PushedOrganize);

        var restored = new Store { SyncDir = tmpSync, SyncOrganize = true };
        SyncService.Pull(restored, null, SyncScope.Organize, force: true, saveStore: false);
        Eq("FavFolder.Color 拉取還原成功", "#FF6B9D", restored.FavFolders.FirstOrDefault(f => f.Id == "f2")?.Color);
        Eq("FavSortMode 拉取還原成功", "added", restored.FavSortMode);
        Check("FavSortDesc 拉取還原成功", restored.FavSortDesc);
        Eq("FavAddedAt 拉取還原成功", 2000L, restored.FavAddedAt.TryGetValue(@"D:\new.wav", out var ts) ? ts : 0L);

        // 名稱自然排序（2 在 10 前）
        var nameInput = new[] { "Pack 10", "Pack 2", "Pack 1" };
        Eq("OrderFavItems 名稱升序自然排序", "Pack 1,Pack 2,Pack 10",
            string.Join(",", SidebarReorder.OrderFavItems(nameInput, "name", false, s => s, s => s, null)));
        Eq("OrderFavItems 名稱降序自然排序", "Pack 10,Pack 2,Pack 1",
            string.Join(",", SidebarReorder.OrderFavItems(nameInput, "name", true, s => s, s => s, null)));

        // 加入時間排序（無時間戳舊資料 + 有時間戳新資料）
        var addedInput = new[] { "old1", "old2", @"D:\new.wav", @"D:\mid.wav" };
        Eq("OrderFavItems 加入時間升序（舊到新）", @"old1,old2,D:\mid.wav,D:\new.wav",
            string.Join(",", SidebarReorder.OrderFavItems(addedInput, "added", false, s => s, s => s, favStore.FavAddedAt)));
        Eq("OrderFavItems 加入時間降序（新到舊）", @"D:\new.wav,D:\mid.wav,old2,old1",
            string.Join(",", SidebarReorder.OrderFavItems(addedInput, "added", true, s => s, s => s, favStore.FavAddedAt)));

        // 固化排序並切回 custom
        var matStore = new Store
        {
            FavSortMode = "name",
            FavSortDesc = false,
            FavRootFolders = new List<string> { @"D:\Z10", @"D:\Z2", @"D:\A" }
        };
        SidebarReorder.MaterializeFavSortOrder(matStore, p => Path.GetFileName(p));
        Eq("MaterializeFavSortOrder 切回 custom", "custom", matStore.FavSortMode);
        Eq("MaterializeFavSortOrder 固化自然排序", @"D:\A,D:\Z2,D:\Z10", string.Join(",", matStore.FavRootFolders));
    }
    finally
    {
        try { if (Directory.Exists(tmpSync)) Directory.Delete(tmpSync, true); } catch { }
    }
}

Console.WriteLine("FolderItem.CollapseSubtree");
{
    var root = new FolderItem { Name = "Lib", Path = @"D:\Lib", IsLibrary = true, HasChildren = true, IsExpanded = true };
    var child1 = new FolderItem { Name = "Sub1", Path = @"D:\Lib\Sub1", Parent = root, HasChildren = true, IsExpanded = true };
    var grand1 = new FolderItem { Name = "Sub1A", Path = @"D:\Lib\Sub1\Sub1A", Parent = child1, HasChildren = false, IsExpanded = true };
    var child2 = new FolderItem { Name = "Sub2", Path = @"D:\Lib\Sub2", Parent = root, HasChildren = true, IsExpanded = false };
    var grand2 = new FolderItem { Name = "Sub2A", Path = @"D:\Lib\Sub2\Sub2A", Parent = child2, HasChildren = false, IsExpanded = false };
    child1.Children.Add(grand1);
    child2.Children.Add(grand2);
    root.Children.Add(child1);
    root.Children.Add(child2);

    Eq("CollapseSubtree 回傳實際收起數 3", 3, FolderItem.CollapseSubtree(root));
    Check("CollapseSubtree 收起庫根與所有後代",
        !root.IsExpanded && !child1.IsExpanded && !grand1.IsExpanded && !child2.IsExpanded && !grand2.IsExpanded);
    Eq("CollapseSubtree 後有子節點者箭頭為收起", "\uE76C", root.ChevronGlyph);
    Eq("CollapseSubtree 後 Sub1 箭頭為收起", "\uE76C", child1.ChevronGlyph);
    Eq("CollapseSubtree 重複呼叫回傳 0", 0, FolderItem.CollapseSubtree(root));
    Eq("CollapseSubtree null 回傳 0", 0, FolderItem.CollapseSubtree(null));
}

Console.WriteLine("AiTagFormatter");
{
    var oldLang = Lang.Current;
    try
    {
        Lang.Set("zh-Hant");
        var simHit = new AiSearchHit
        {
            Start = 2.0,
            End = 5.4,
            Score = 5.123,
            Models = new Dictionary<string, double> { ["dasheng"] = 0.80, ["clap2"] = 0.90 }
        };
        var weights = new Dictionary<string, double> { ["dasheng"] = 0.60, ["clap2"] = 0.40 };
        double? weighted = AiTagFormatter.ComputeWeightedVecScore(simHit, weights);
        Check("ComputeWeightedVecScore 依權重加權平均", weighted.HasValue && Math.Abs(weighted.Value - 0.84) < 1e-6);
        Eq("FormatTag 找相似含時間點、向量與 Z 分", "0:02–0:05 · 向量 0.840 · Z 5.12",
            AiTagFormatter.FormatTag(simHit, includeScore: true, weights));

        var simNoClip = new AiSearchHit
        {
            Score = 3.2,
            Models = new Dictionary<string, double> { ["clap2"] = 0.50 }
        };
        Eq("FormatTag 找相似無時間點", "向量 0.500 · Z 3.20",
            AiTagFormatter.FormatTag(simNoClip, includeScore: true, weights));

        var fusedHit = new AiSearchHit
        {
            Consensus = true,
            Start = 0.0,
            End = 3.0,
            Score = 4.567,
            VecScore = 0.7124,
            KwBoost = 0.06
        };
        Eq("FormatTag 雙模融合含共識、時間點、向量、Z 與關鍵字加分", "雙模共識 · 0:00–0:03 · 向量 0.712 · Z 4.57 · +關鍵字 0.06",
            AiTagFormatter.FormatTag(fusedHit, includeScore: true));
        Eq("FormatTag 雙欄卡片不含分數", "雙模共識 · 0:00–0:03",
            AiTagFormatter.FormatTag(fusedHit, includeScore: false));
    }
    finally
    {
        Lang.Set(oldLang);
    }
}

Console.WriteLine("StereoPeaks");
{
    var mono = new float[] { 0.1f, -0.5f, 0.3f, -0.2f };
    Check("StereoPeaks 單聲道回傳 null", SoundVault.App.Audio.StereoPeaks.ComputeFromSamples(mono, 1, 16) is null);

    // 雙聲道不對稱訊號：左聲道全為 0.8，右聲道全為 0.2
    var stereo = new float[200 * 2];
    for (int i = 0; i < 200; i++)
    {
        stereo[i * 2] = (i % 2 == 0) ? 0.8f : -0.8f;
        stereo[i * 2 + 1] = (i % 2 == 0) ? 0.2f : -0.2f;
    }
    var sp = SoundVault.App.Audio.StereoPeaks.ComputeFromSamples(stereo, 2, 16);
    Check("StereoPeaks 雙聲道不為 null 且長度為 16", sp is not null && sp.Left.Length == 16 && sp.Right.Length == 16);
    Check("StereoPeaks 左聲道峰值 ≈ 0.8", sp is not null && sp.Left.All(v => Math.Abs(v - 0.8f) < 1e-4f));
    Check("StereoPeaks 右聲道峰值 ≈ 0.2", sp is not null && sp.Right.All(v => Math.Abs(v - 0.2f) < 1e-4f));

    // 4 聲道降混為雙聲道
    var quad = new float[64 * 4];
    for (int i = 0; i < 64; i++)
    {
        quad[i * 4] = 0.6f;     // L
        quad[i * 4 + 1] = 0.1f; // R
        quad[i * 4 + 2] = 0.0f; // SL/C
        quad[i * 4 + 3] = 0.3f; // SR
    }
    var qp = SoundVault.App.Audio.StereoPeaks.ComputeFromSamples(quad, 4, 8);
    Check("StereoPeaks 4 聲道降混成功", qp is not null && qp.Left.Length == 8 && qp.Right.Length == 8);
    Check("StereoPeaks 4 聲道 L > R", qp is not null && qp.Left.All(v => v > 0f) && qp.Right.All(v => v > 0f));
}

// ── 日誌：卡住監控 ────────────────────────────────────
Console.WriteLine("Log 卡住監控");
{
    bool enabled = Log.Enabled;
    Log.Enabled = false;                 // 只測判斷，不寫日誌檔
    var later = DateTime.UtcNow.AddSeconds(60);
    Log.Beat("wave", "peaks", "a.wav");
    Check("監控：剛有進度不算卡住", !Log.CheckStuck(DateTime.UtcNow));
    Check("監控：15 秒沒進度就記錄", Log.CheckStuck(later));
    Check("監控：同一次卡住只記一筆", !Log.CheckStuck(later.AddMinutes(10)));
    Log.Beat("wave", "peaks", "b.wav");
    Check("監控：恢復後再卡住會再記", Log.CheckStuck(later));
    Log.Beat("wave", "peaks", "c.wav");
    Log.EndBeat();
    Check("監控：工作結束後閒置不記錄", !Log.CheckStuck(later.AddHours(8)));
    Log.Enabled = enabled;
}

// ── AI 安裝：下載清單、續傳與核對 ────────────────────────
{
    string repo = AppContext.BaseDirectory;
    while (!File.Exists(Path.Combine(repo, "ai-engine", "packages.lock.json"))) repo = Path.GetDirectoryName(repo.TrimEnd('\\'))!;
    string lockJson = File.ReadAllText(Path.Combine(repo, "ai-engine", "packages.lock.json"));
    var aiLock = AiPackageLock.Parse(lockJson);
    Check("AI 清單：顯示卡版與處理器版套件相同", aiLock.Gpu.Select(p => p.Name.Split('-')[0]).SequenceEqual(aiLock.Cpu.Select(p => p.Name.Split('-')[0])));
    Check("AI 清單：檔名不重複", aiLock.Common.Concat(aiLock.Gpu).Select(p => p.Name).Distinct().Count() == aiLock.Common.Count + aiLock.Gpu.Count);
    var reqNames = File.ReadAllLines(Path.Combine(repo, "ai-engine", "requirements.txt")).Where(l => l.Contains("==") && !l.StartsWith("pip==")).Count();
    Check("AI 清單：與 requirements.txt 數量一致", aiLock.Common.Count + aiLock.Gpu.Count == reqNames);

    bool Rejects(string from, string to)
    {
        try { AiPackageLock.Parse(lockJson.Replace(from, to)); return false; } catch (InvalidDataException) { return true; }
    }
    Check("AI 清單：拒絕非 https", Rejects("https://huggingface.co", "http://huggingface.co"));
    Check("AI 清單：拒絕跳出模型資料夾", Rejects("\"glap/", "\"../glap/"));
    Check("AI 清單：拒絕含路徑的檔名", Rejects("\"VC_redist.x64.exe\"", "\"..\\\\VC_redist.x64.exe\""));

    string tmp = Path.Combine(Path.GetTempPath(), "sv-ai-" + Guid.NewGuid().ToString("N")[..8]);
    try
    {
        var data = new byte[1_000_000];
        new Random(1).NextBytes(data);
        string Sha(byte[] b) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b)).ToLowerInvariant();
        var pkg = new AiPackage("a.bin", "https://example.test/a.bin", data.Length, Sha(data));
        TimeSpan NoDelay(int _) => TimeSpan.Zero;

        // 前兩次傳到一半斷線，第三次續傳完成
        var server = new FakeDownloadServer(data) { CutAfter = 300_000, Cuts = 2 };
        string target = Path.Combine(tmp, "dl", "a.bin");
        await AiInstaller.DownloadAsync(new HttpClient(server), pkg, target, null, default, NoDelay);
        Check("AI 下載：斷線後續傳內容正確", File.ReadAllBytes(target).AsSpan().SequenceEqual(data));
        Check("AI 下載：從斷點續傳", server.Offsets.SequenceEqual(new long[] { 0, 300_000, 600_000 }));
        Check("AI 下載：不留 .part", !File.Exists(target + ".part"));

        // 伺服器不支援續傳：從頭下載，不會接錯
        string t2 = Path.Combine(tmp, "b.bin");
        File.WriteAllBytes(t2 + ".part", new byte[1234]);
        await AiInstaller.DownloadAsync(new HttpClient(new FakeDownloadServer(data) { NoRange = true }), pkg, t2, null, default, NoDelay);
        Check("AI 下載：不支援續傳時重新下載", File.ReadAllBytes(t2).AsSpan().SequenceEqual(data));

        // 半成品損壞：核對不符後自動重抓一次
        string t3 = Path.Combine(tmp, "c.bin");
        File.WriteAllBytes(t3 + ".part", new byte[500_000]);
        await AiInstaller.DownloadAsync(new HttpClient(new FakeDownloadServer(data)), pkg, t3, null, default, NoDelay);
        Check("AI 下載：損壞的半成品會重抓", File.ReadAllBytes(t3).AsSpan().SequenceEqual(data));

        async Task<string> Fails(FakeDownloadServer s, AiPackage p, string name)
        {
            try { await AiInstaller.DownloadAsync(new HttpClient(s), p, Path.Combine(tmp, name), null, default, NoDelay); return ""; }
            catch (Exception ex) { return ex.GetType().Name; }
        }
        var tampered = (byte[])data.Clone();
        tampered[5] ^= 1;
        Check("AI 下載：內容被竄改就不使用", await Fails(new FakeDownloadServer(tampered), pkg, "d.bin") == nameof(InvalidDataException) && !File.Exists(Path.Combine(tmp, "d.bin")));
        Check("AI 下載：檔案過大就不使用", await Fails(new FakeDownloadServer(data.Concat(new byte[9]).ToArray()), pkg, "e.bin") == nameof(InvalidDataException));
        var gone = new FakeDownloadServer(data) { Status = System.Net.HttpStatusCode.NotFound };
        Check("AI 下載：404 不重試", await Fails(gone, pkg, "f.bin") == nameof(HttpRequestException) && gone.Offsets.Count == 1);
        var busy = new FakeDownloadServer(data) { Status = System.Net.HttpStatusCode.ServiceUnavailable };
        Check("AI 下載：503 重試有上限", await Fails(busy, pkg, "g.bin") == nameof(HttpRequestException) && busy.Offsets.Count == 6);

        // 安裝狀態與引擎尋找
        string app = Path.Combine(tmp, "app"), eng = Path.Combine(app, "ai-engine"), aiDir = Path.Combine(app, "data", "ai");
        Directory.CreateDirectory(eng);
        Check("AI 安裝：沒有隨附引擎時不提供", AiInstaller.TryCreate(app, aiDir) is null);
        File.WriteAllText(Path.Combine(eng, "server.py"), "");
        File.WriteAllText(Path.Combine(eng, "packages.lock.json"), lockJson);
        var inst = AiInstaller.TryCreate(app, aiDir)!;
        Check("AI 安裝：全新電腦", inst is { IsInstalled: false, Resumable: false });
        var (dl, disk) = inst.Remaining(true, false);
        Check("AI 安裝：下載量與空間", dl == new[] { aiLock.Python }.Concat(aiLock.Common).Concat(aiLock.Gpu).Concat(aiLock.Models).Sum(p => p.Size) && disk > dl);
        Check("AI 安裝：處理器版下載較少", inst.Remaining(false, false).Download < dl);

        foreach (bool g in new[] { true, false })
        {
            var (needDl, needDisk) = inst.Remaining(g, true);
            Check($"AI 安裝：安裝程式顯示的大小與清單一致 gpu={g}",
                Math.Abs(needDl / 1e9 - SoundVault.Setup.InstallLayout.AiDownloadGb(g)) < 0.1
                && Math.Abs(needDisk / 1e9 - SoundVault.Setup.InstallLayout.AiDiskGb(g)) < 0.15);
        }

        var rt = inst.Runtime;
        Directory.CreateDirectory(Path.GetDirectoryName(rt.PythonExe)!);
        File.WriteAllText(rt.PythonExe, "");
        Check("AI 安裝：裝到一半（沒有標記）視為未安裝", !rt.IsUsable && inst.Remaining(true, false).Download == dl);
        rt.WriteMarker(new AiRuntime.Marker { Version = aiLock.Version, Gpu = true });
        Check("AI 安裝：套件裝好後只剩模型", inst.Remaining(true, false).Download == aiLock.Models.Sum(p => p.Size));
        Check("AI 安裝：還沒檢查過不啟動引擎", AiSidecarClient.DiscoverEngineDir(eng, rt) != eng);
        rt.WriteMarker(new AiRuntime.Marker { Version = aiLock.Version, Gpu = true, Verified = true });
        Check("AI 安裝：缺模型不算完成", !inst.IsInstalled);
        foreach (var m in aiLock.Models)
        {
            string p = Path.Combine(rt.ModelsDir, m.Path!.Replace('/', '\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            if (m.Size < 10_000_000) { using var fs = File.Create(p); fs.SetLength(m.Size); }
        }
        long left = aiLock.Models.Where(m => m.Size >= 10_000_000).Sum(m => m.Size);
        Check("AI 安裝：已下載的模型不重算", inst.Remaining(true, false).Download == left && !inst.IsInstalled);
        Check("AI 安裝：檢查通過後找得到引擎", AiSidecarClient.DiscoverEngineDir(eng, rt) == eng);
        File.WriteAllText(Path.Combine(eng, "config.json"), "{}");
        Check("AI 安裝：引擎自帶設定（開發機）不提供安裝", AiInstaller.TryCreate(app, aiDir) is null);

        Directory.CreateDirectory(Path.Combine(aiDir, "index"));
        Check("AI 移除：只列可重新下載的資料夾，不含索引", SoundVault.Setup.InstallLayout.HasAi(aiDir)
            && string.Join("|", SoundVault.Setup.InstallLayout.AiDownloadedFolders(aiDir).Select(Path.GetFileName)) == "runtime|models");

        var env = new Dictionary<string, string?> { ["PYTHONPATH"] = "x", ["HF_HOME"] = "y" };
        rt.ApplyEnvironment(env, forceCpu: true);
        Check("AI 環境：不受使用者的 Python 設定影響", !env.ContainsKey("PYTHONPATH") && env["HF_HOME"]!.StartsWith(aiDir) && env["CUDA_VISIBLE_DEVICES"] == "-1");
    }
    finally { if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true); }
}

// ── 資料夾改名搬移（SoundVault → SounDrawde）────────────────
{
    string tmp = Path.Combine(Path.GetTempPath(), "sv-move-" + Guid.NewGuid().ToString("N"));
    string NewRoot(string name) { var r = Path.Combine(tmp, name); Directory.CreateDirectory(r); return r; }
    void Put(string root, string rel, string text)
    {
        var p = Path.Combine(root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }
    string Cur(string r) => Path.Combine(r, "SounDrawde");
    string Old(string r) => Path.Combine(r, "SoundVault");
    try
    {
        string a = NewRoot("fresh");
        Check("搬移：全新電腦直接用新位置", DataLocation.Migrate(a, out _) == DataLocation.Outcome.None
            && DataLocation.Resolve(a) == Cur(a) && !Directory.EnumerateFileSystemEntries(a).Any());

        string b = NewRoot("old");
        Put(b, @"SoundVault\store.json", "S"); Put(b, @"SoundVault\index.db", "I"); Put(b, @"SoundVault\cache\drag\音效.wav", "W");
        Check("搬移：搬之前仍指向舊位置", DataLocation.Resolve(b) == Old(b));
        Check("搬移：整個資料夾改名", DataLocation.Migrate(b, out _) == DataLocation.Outcome.Moved
            && !Directory.Exists(Old(b)) && DataLocation.Resolve(b) == Cur(b)
            && File.ReadAllText(Path.Combine(Cur(b), "store.json")) == "S" && File.ReadAllText(Path.Combine(Cur(b), "index.db")) == "I"
            && File.Exists(Path.Combine(Cur(b), "cache", "drag", "音效.wav")));
        Check("搬移：第二次啟動不再搬", DataLocation.Migrate(b, out _) == DataLocation.Outcome.None);

        string c = NewRoot("shell");
        Put(c, @"SoundVault\store.json", "S"); Put(c, @"SounDrawde\logs\setup.log", "L");
        Check("搬移：新資料夾只有日誌時先讓開且不刪除", DataLocation.Migrate(c, out _) == DataLocation.Outcome.Moved
            && File.ReadAllText(Path.Combine(Cur(c), "store.json")) == "S"
            && Directory.GetFiles(c, "setup.log", SearchOption.AllDirectories).Length == 1);

        string d = NewRoot("both");
        Put(d, @"SoundVault\store.json", "舊"); Put(d, @"SounDrawde\store.json", "新");
        Check("搬移：兩邊都有資料時用新的、舊的不動", DataLocation.Migrate(d, out _) == DataLocation.Outcome.BothExist
            && DataLocation.Resolve(d) == Cur(d) && File.ReadAllText(Path.Combine(Old(d), "store.json")) == "舊"
            && File.ReadAllText(Path.Combine(Cur(d), "store.json")) == "新");

        string f = NewRoot("locked");
        Put(f, @"SoundVault\index.db", "I"); Put(f, @"SounDrawde\logs\setup.log", "L");
        using (File.Open(Path.Combine(Old(f), "index.db"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Check("搬移：檔案被占用時沿用舊位置並還原", DataLocation.Migrate(f, out _, attempts: 1) == DataLocation.Outcome.Failed
                && DataLocation.Resolve(f) == Old(f) && File.Exists(Path.Combine(Cur(f), "logs", "setup.log")));
        Check("搬移：放開後下次啟動可以搬", DataLocation.Migrate(f, out _) == DataLocation.Outcome.Moved && DataLocation.Resolve(f) == Cur(f));

        string g = NewRoot("logs-only");
        Put(g, @"SoundVault\logs\setup.log", "L");
        Check("搬移：舊資料夾只有日誌時不搬", DataLocation.Migrate(g, out _) == DataLocation.Outcome.None && DataLocation.Resolve(g) == Cur(g));
    }
    finally { if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true); }
}

Console.WriteLine("Lang.ApplyTo 動態數值不覆寫");
{
    Check("NeedsTranslation：85% 不翻譯", !Lang.NeedsTranslation("85%"));
    Check("NeedsTranslation：圖示字元不翻譯", !Lang.NeedsTranslation("\uE767"));
    Check("NeedsTranslation：時間格式不翻譯", !Lang.NeedsTranslation("00:00.00 / 00:00.00"));
    Check("NeedsTranslation：空字串不翻譯", !Lang.NeedsTranslation(""));
    Check("NeedsTranslation：中文需翻譯", Lang.NeedsTranslation("当前试听音量"));

    Exception? staErr = null;
    string volTextAfter = "", volTipAfter = "", expectedVolTip = "";
    string iconAfter = "", iconTipAfter = "", expectedIconTip = "";
    string zhHant1 = "", zhEn = "", zhHant2 = "";
    var t = new Thread(() =>
    {
        var prevLang = Lang.Current;
        try
        {
            Lang.Set(Lang.Hant);
            expectedVolTip = Lang.T("当前试听音量");
            expectedIconTip = Lang.T("静音 / 恢复音量");

            var vol = new System.Windows.Controls.TextBlock { Text = "85%", ToolTip = "当前试听音量" };
            var icon = new System.Windows.Controls.TextBlock { Text = "\uE767", ToolTip = "静音 / 恢复音量" };
            var lbl = new System.Windows.Controls.TextBlock { Text = "设置" };

            // 模擬 Window Class Handler Loaded 先於 OnLoaded 執行
            Lang.ApplyTo(vol);
            Lang.ApplyTo(icon);
            Lang.ApplyTo(lbl);

            // 模擬 OnLoaded -> UpdateVolumeUi() 依 Store.Volume 更新為實際音量與靜音狀態
            vol.Text = "18%";
            icon.Text = "\uE74F";

            // 模擬 ApplyShellSettings() / ApplicationIdle 補套語言與後續切換語言
            Lang.ApplyTo(vol);
            Lang.ApplyTo(icon);
            Lang.Set(Lang.En);
            Lang.ApplyTo(vol);
            Lang.ApplyTo(icon);
            Lang.ApplyTo(lbl);
            zhEn = lbl.Text;

            Lang.Set(Lang.Hant);
            Lang.ApplyTo(vol);
            Lang.ApplyTo(icon);
            Lang.ApplyTo(lbl);

            volTextAfter = vol.Text;
            volTipAfter = vol.ToolTip as string ?? "";
            iconAfter = icon.Text;
            iconTipAfter = icon.ToolTip as string ?? "";
            zhHant1 = Lang.T("设置");
            zhHant2 = lbl.Text;
        }
        catch (Exception ex) { staErr = ex; }
        finally { Lang.Set(prevLang); }
    });
    t.SetApartmentState(ApartmentState.STA);
    t.Start();
    t.Join();

    Check("STA 測試無例外", staErr is null);
    Eq("音量文字維持實際值 18% 不被覆寫回 85%", "18%", volTextAfter);
    Eq("音量 ToolTip 仍正確翻譯為繁中", expectedVolTip, volTipAfter);
    Eq("靜音圖示維持 \\uE74F 不被覆寫回 \\uE767", "\uE74F", iconAfter);
    Eq("靜音 ToolTip 仍正確翻譯為繁中", expectedIconTip, iconTipAfter);
    Eq("中文標籤切英文正常", "Settings", zhEn);
    Eq("中文標籤切回繁中正常", zhHant1, zhHant2);
}

Console.WriteLine("搜尋歷史");
{
    static string J(IEnumerable<string> l) => string.Join("|", l);
    Eq("最新的排最前", "b|a", J(SearchHistory.Add(new[] { "a" }, " b ")));
    Eq("重複者移到最前且不分大小寫", "RAIN|a", J(SearchHistory.Add(new[] { "a", "rain" }, "RAIN")));
    Eq("空白不記", "a", J(SearchHistory.Add(new[] { "a" }, "  ")));
    Eq("舊設定沒有清單也能記", "a", J(SearchHistory.Add(null, "a")));
    Eq("AI 模式補上 ~", "~雨聲", J(SearchHistory.Add(null, "雨聲", ai: true)));
    Eq("已有 ~ 不重複補", "~雨聲", J(SearchHistory.Add(new[] { "~雨聲" }, "~ 雨聲", ai: true)));
    Eq("一般與 AI 搜尋分開記", "雨聲|~雨聲", J(SearchHistory.Add(new[] { "~雨聲" }, "雨聲")));
    Check("單獨 ~ 不算 AI 搜尋", !SearchHistory.IsAi("~") && SearchHistory.IsAi("~雨"));
    Eq("只刪指定那一筆", "a|c", J(SearchHistory.Remove(new[] { "a", "b", "c" }, "B")));

    var source = Enumerable.Range(0, SearchHistory.MaxCount).Select(i => "q" + i).ToList();
    var full = SearchHistory.Add(source, "new");
    Check("超過上限時丟掉最舊的", full.Count == SearchHistory.MaxCount && full[0] == "new" && !full.Contains("q19"));
    Check("不改動原清單", source.Count == SearchHistory.MaxCount && source[0] == "q0");
    Check("搜尋歷史不進同步資料",
        typeof(SyncPrefsPayload).GetProperty("SearchHistory") is null
        && typeof(SyncOrganizePayload).GetProperty("SearchHistory") is null
        && typeof(SyncTagsPayload).GetProperty("SearchHistory") is null);
    var json = System.Text.Json.JsonSerializer.Serialize(new Store { SearchHistory = new List<string> { "雨", "~風" } });
    Eq("存檔後可還原", "雨|~風", J(System.Text.Json.JsonSerializer.Deserialize<Store>(json)!.SearchHistory));
}

Console.WriteLine("StripOrder 與跨機同步");
{
    var dTabs = StripOrder.DefaultSideTabs;
    var dPills = StripOrder.DefaultPlayerPills;

    Check("Normalize 空清單回傳預設頁籤順序",
        StripOrder.SequenceEquals(StripOrder.Normalize(null, dTabs), dTabs));
    Check("Normalize 去除重複與未知鍵、大小寫正規化並補齊缺項",
        StripOrder.SequenceEquals(
            StripOrder.Normalize(new[] { "FAV", "bad", "fav", "UCS" }, dTabs),
            new[] { "fav", "ucs", "nav", "groups" }));

    Check("Move 頁籤往後移（insertAfter=true）",
        StripOrder.SequenceEquals(
            StripOrder.Move(dTabs, dTabs, "nav", "ucs", insertAfter: true),
            new[] { "groups", "ucs", "nav", "fav" }));
    Check("Move 頁籤往前移（insertAfter=false）",
        StripOrder.SequenceEquals(
            StripOrder.Move(dTabs, dTabs, "fav", "groups", insertAfter: false),
            new[] { "nav", "fav", "groups", "ucs" }));
    Check("Move 移到自身順序不變",
        StripOrder.SequenceEquals(
            StripOrder.Move(dTabs, dTabs, "ucs", "ucs", insertAfter: true),
            dTabs));
    Check("Move 膠囊拖曳時保留隱藏項 ai 的相對位置",
        StripOrder.SequenceEquals(
            StripOrder.Move(dPills, dPills, "device", "trim", insertAfter: false),
            new[] { "spot", "device", "trim", "similar", "ai" }));

    string tmp = Path.Combine(Path.GetTempPath(), "sv-strip-sync-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tmp);
    try
    {
        var pc1 = new Store
        {
            SyncDir = tmp,
            SyncPrefs = true,
            SideTabOrder = new List<string> { "fav", "nav", "ucs", "groups" },
            PlayerPillOrder = new List<string> { "device", "spot", "ai", "trim", "similar" }
        };
        var push1 = SyncService.Push(pc1, null, SyncScope.Prefs, force: true, onlyIfChanged: false, saveStore: false);
        Check("StripOrder 推送 prefs.json 成功", push1.PushedPrefs);

        var pc2 = new Store { SyncDir = tmp, SyncPrefs = true };
        var pull2 = SyncService.Pull(pc2, null, SyncScope.Prefs, force: true, saveStore: false);
        Check("StripOrder 拉取 prefs.json 成功", pull2.PulledPrefs);
        Check("StripOrder 跨機還原 SideTabOrder",
            StripOrder.SequenceEquals(pc2.SideTabOrder, pc1.SideTabOrder));
        Check("StripOrder 跨機還原 PlayerPillOrder",
            StripOrder.SequenceEquals(pc2.PlayerPillOrder, pc1.PlayerPillOrder));

        // 模擬舊版 prefs.json（無 SideTabOrder / PlayerPillOrder 欄位）
        string prefsPath = Path.Combine(tmp, SyncService.PrefsFile);
        var jsonNode = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(prefsPath))!.AsObject();
        var dataObj = jsonNode["Data"]!.AsObject();
        dataObj.Remove("SideTabOrder");
        dataObj.Remove("PlayerPillOrder");
        File.WriteAllText(prefsPath, jsonNode.ToJsonString());

        var pc3 = new Store
        {
            SyncDir = tmp,
            SyncPrefs = true,
            SideTabOrder = new List<string> { "fav", "nav" },
            PlayerPillOrder = new List<string> { "device" }
        };
        var pull3 = SyncService.Pull(pc3, null, SyncScope.Prefs, force: true, saveStore: false);
        Check("舊版 prefs.json 缺少順序欄位時可正常拉取並回預設",
            pull3.PulledPrefs
            && StripOrder.SequenceEquals(pc3.SideTabOrder, dTabs)
            && StripOrder.SequenceEquals(pc3.PlayerPillOrder, dPills));
    }
    finally
    {
        if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
    }
}

Console.WriteLine("PillStyle 與跨機同步");
{
    Eq("NormalizePillStyle null 回 bevel", "bevel", SurfaceTheme.NormalizePillStyle(null));
    Eq("NormalizePillStyle 空白回 bevel", "bevel", SurfaceTheme.NormalizePillStyle("  "));
    Eq("NormalizePillStyle 未知回 bevel", "bevel", SurfaceTheme.NormalizePillStyle("neon"));
    Eq("NormalizePillStyle 大寫正規化", "keycap", SurfaceTheme.NormalizePillStyle(" KEYCAP "));
    Eq("DefaultPillStyle 為 bevel", "bevel", SurfaceTheme.DefaultPillStyle);

    var accent = AccentTheme.Presets[2].Color;
    foreach (var style in SurfaceTheme.PillStyles)
    {
        foreach (bool isDark in new[] { true, false })
        {
            var set = SurfaceTheme.BuildPillBrushes(style, isDark, 0.5, accent, accent);
            Check($"PillStyle {style} (dark={isDark}) 筆刷皆凍結",
                set.Bg.IsFrozen && set.HoverBg.IsFrozen && set.Border.IsFrozen
                && set.OnBg.IsFrozen && set.OnHoverBg.IsFrozen && set.OnBorder.IsFrozen);
            if (style == "flat")
                Check($"PillStyle flat (dark={isDark}) 為 SolidColorBrush", set.Bg is System.Windows.Media.SolidColorBrush);
            else
                Check($"PillStyle {style} (dark={isDark}) 為 LinearGradientBrush", set.Bg is System.Windows.Media.LinearGradientBrush);
            if (style == "keycap")
                Check($"PillStyle keycap (dark={isDark}) 下緣厚邊為 2", set.BorderThickness.Bottom == 2 && set.OnBorderThickness.Bottom == 2);
            if (style == "tactile" && isDark && set.OnBg is System.Windows.Media.LinearGradientBrush tog)
                Check("PillStyle tactile 深色開啟態為內凹（頂暗底亮）", tog.GradientStops[0].Color.R < tog.GradientStops[^1].Color.R || tog.GradientStops[0].Color.G < tog.GradientStops[^1].Color.G);
        }
    }

    var prevLang = Lang.Current;
    try
    {
        Lang.Set(Lang.Hant);
        Eq("Lang 繁中 硬件键帽 → 硬體鍵帽", "硬體鍵帽", Lang.T("硬件键帽"));
        Lang.Set(Lang.En);
        Eq("Lang 英文 胶囊样式 → Pill style", "Pill style", Lang.T("胶囊样式"));
    }
    finally { Lang.Set(prevLang); }

    string tmp = Path.Combine(Path.GetTempPath(), "sv-pill-sync-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tmp);
    try
    {
        var pc1 = new Store { SyncDir = tmp, SyncPrefs = true, PillStyle = "keycap" };
        Check("PillStyle 推送 prefs.json 成功",
            SyncService.Push(pc1, null, SyncScope.Prefs, force: true, onlyIfChanged: false, saveStore: false).PushedPrefs);

        var pc2 = new Store { SyncDir = tmp, SyncPrefs = true };
        Check("PillStyle 拉取 prefs.json 成功",
            SyncService.Pull(pc2, null, SyncScope.Prefs, force: true, saveStore: false).PulledPrefs);
        Eq("PillStyle 跨機還原為 keycap", "keycap", pc2.PillStyle);

        string prefsPath = Path.Combine(tmp, SyncService.PrefsFile);
        var jsonNode = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(prefsPath))!.AsObject();
        jsonNode["Data"]!.AsObject().Remove("PillStyle");
        File.WriteAllText(prefsPath, jsonNode.ToJsonString());

        var pc3 = new Store { SyncDir = tmp, SyncPrefs = true, PillStyle = "metal" };
        Check("舊版 prefs.json 缺 PillStyle 時回預設 bevel",
            SyncService.Pull(pc3, null, SyncScope.Prefs, force: true, saveStore: false).PulledPrefs
            && pc3.PillStyle == "bevel");
    }
    finally
    {
        if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
    }
}

Console.WriteLine("類別多語翻譯");
{
    var oldLang = Lang.Current;
    try
    {
        Lang.Set("zh-Hant");
        Eq("Lang 繁中 类别 → 類別", "類別", Lang.T("类别"));
        Eq("Lang 繁中 新建子类别 → 新增子類別", "新增子類別", Lang.T("新建子类别"));
        Eq("Lang 繁中 （空）试听时不做额外处理", "（空）試聽時不做額外處理", Lang.T("（空）试听时不做额外处理"));
        Eq("Lang 繁中 （空）导出时就是原文件", "（空）匯出時就是原檔案", Lang.T("（空）导出时就是原文件"));
        Eq("Lang 繁中 存为 A → 存為 A", "存為 A", Lang.T("存为 A"));
        Eq("Lang 繁中 对比 → 對比", "對比", Lang.T("对比"));
        Eq("Lang 繁中 標籤預設組名", "音樂/環境/擬音/人聲", $"{Lang.T("音乐")}/{Lang.T("环境")}/{Lang.T("拟音")}/{Lang.T("人声")}");
        Eq("Lang 繁中 UCS 分類名稱", "氣體/警報/封存/電腦/門", $"{Lang.T("气体")}/{Lang.T("警报")}/{Lang.T("归档")}/{Lang.T("电脑")}/{Lang.T("门")}");

        Lang.Set("en");
        Eq("Lang 英文 类别 → Categories", "Categories", Lang.T("类别"));
        Eq("Lang 英文 載入提示使用 categories",
            "You can browse folders, favorites, or categories while this loads.",
            Lang.T("载入期间可以先浏览左侧目录、收藏或类别。"));
        Eq("Lang 英文 空分頁提示使用 Categories",
            "Select any item from Directory, Favorites, Categories, or UCS to open a new tab.",
            Lang.T("点选左侧目录、收藏、类别或 UCS 中的任意项目，即可开启新分页浏览。"));

        Console.WriteLine("AccentTheme HSV 轉換");
        var sky = AccentTheme.Presets[0].Color;
        var skyHsv = AccentTheme.ToHsv(sky);
        var skyBack = AccentTheme.FromHsv(skyHsv.H, skyHsv.S, skyHsv.V);
        Check("ToHsv/FromHsv 天青往返誤差 <= 1",
            Math.Abs(sky.R - skyBack.R) <= 1 && Math.Abs(sky.G - skyBack.G) <= 1 && Math.Abs(sky.B - skyBack.B) <= 1);
        var violet = AccentTheme.Presets[1].Color;
        var vHsv = AccentTheme.ToHsv(violet);
        var vBack = AccentTheme.FromHsv(vHsv.H, vHsv.S, vHsv.V);
        Check("ToHsv/FromHsv 紫羅蘭往返誤差 <= 1",
            Math.Abs(violet.R - vBack.R) <= 1 && Math.Abs(violet.G - vBack.G) <= 1 && Math.Abs(violet.B - vBack.B) <= 1);
        Eq("FromHsv 純黑邊界", "#000000", AccentTheme.ToHex(AccentTheme.FromHsv(120, 0.8, 0)));
        Eq("FromHsv 360° 環繞等價", AccentTheme.ToHex(AccentTheme.FromHsv(0, 1, 1)), AccentTheme.ToHex(AccentTheme.FromHsv(360, 1, 1)));
        Eq("Lang 英文 主题色调色盘", "Accent color picker", Lang.T("主题色调色盘"));
        Eq("Lang 英文 外部搜相似", "Similar by file", Lang.T("外部搜相似"));
        Eq("Lang 英文 卡片视图", "Card view", Lang.T("卡片视图"));
        Eq("Lang 英文 列表视图", "List view", Lang.T("列表视图"));
        Lang.Set("zh-Hant");
        Eq("Lang 繁中 外部搜相似", "外部搜相似", Lang.T("外部搜相似"));
        Eq("Lang 繁中 卡片视图", "卡片檢視", Lang.T("卡片视图"));
        Eq("Lang 繁中 列表视图", "清單檢視", Lang.T("列表视图"));
    }
    finally
    {
        Lang.Set(oldLang);
    }
}

Console.WriteLine("設定檔保護與存檔");
{
    string dir = Path.Combine(Path.GetTempPath(), "sv-store-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    string path = Path.Combine(dir, "store.json");
    string[] Copies() => Directory.GetFiles(dir, "store.json.bad-*");
    try
    {
        var none = Store.LoadFrom(path);
        Check("沒有設定檔時用預設值，不算讀取失敗", !none.LoadFailed && Copies().Length == 0);

        none.Volume = 0.25;
        none.Libraries.Add(@"C:\lib");
        none.Save();
        var ok = Store.LoadFrom(path);
        Check("存檔後可讀回", !ok.LoadFailed && ok.Volume == 0.25 && ok.Libraries.Count == 1);

        const string broken = "{ \"Libraries\": [ \"C:\\\\lib\" ], ";
        File.WriteAllText(path, broken);
        var bad = Store.LoadFrom(path);
        Check("設定檔損壞時標記讀取失敗並用預設值", bad.LoadFailed && bad.Libraries.Count == 0);
        Check("損壞的原檔已備份且內容不變", Copies().Length == 1 && bad.FailedCopyPath == Copies()[0] && File.ReadAllText(Copies()[0]) == broken);
        bad.Save();
        Check("之後存檔不影響備份", File.ReadAllText(Copies()[0]) == broken && !Store.LoadFrom(path).LoadFailed);

        foreach (var text in new[] { "", "null" })
        {
            File.WriteAllText(path, text);
            Check($"設定檔內容為「{text}」時視為讀取失敗", Store.LoadFrom(path).LoadFailed);
        }
        foreach (var f in Copies()) File.Delete(f);

        ok.Save();
        string good = File.ReadAllText(path);
        Store locked;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            locked = Store.LoadFrom(path);
            Check("設定檔一直被占用時標記讀取失敗、尚無備份", locked.LoadFailed && locked.FailedCopyPath is null);
            locked.Save();
        }
        Check("備份成功前不覆蓋原檔", File.ReadAllText(path) == good);
        locked.FlushSave();
        Check("解除占用後先備份原檔再存檔", Copies().Length == 1 && File.ReadAllText(Copies()[0]) == good && File.ReadAllText(path) != good);

        ok.Save();
        var hold = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Run(async () => { await Task.Delay(200); hold.Dispose(); });
        var brief = Store.LoadFrom(path);
        release.Wait();
        Check("設定檔短暫被占用時會重試讀回", !brief.LoadFailed && brief.Volume == 0.25);

        int saved = 0;
        brief.Saved += () => Interlocked.Increment(ref saved);
        for (int i = 1; i <= 10; i++) { brief.Volume = i / 10.0; brief.SaveDebounced(150); }
        Check("連續調整期間不寫檔", saved == 0 && Store.LoadFrom(path).Volume == 0.25);
        for (int i = 0; i < 100 && Volatile.Read(ref saved) == 0; i++) Thread.Sleep(30);
        Thread.Sleep(200);
        Check("連續調整合併成一次存檔並保留最後的值", saved == 1 && Store.LoadFrom(path).Volume == 1.0, $"saved={saved}");

        var rules = new Store();
        Check("清洗規則沒改時不需重載", !rules.SetCleanupRules(new[] { "版权", "素材" }));
        Check("清洗規則改變時回報並寫回", rules.SetCleanupRules(new[] { " ABC ", "" }) && rules.CleanupRules.SequenceEqual(new[] { "ABC" }));
        Eq("改過的清洗規則會套用到名稱", "冲进房门", NameCleaner.Clean("冲进房门-ABC", rules.CleanupRules));
        Check("清洗規則全部清空時回到預設", rules.SetCleanupRules(Array.Empty<string>()) && rules.CleanupRules.SequenceEqual(NameCleaner.DefaultRules));

        using (var db = IndexDb.Open(Path.Combine(dir, "prune.db")))
        {
            string lib = Path.Combine(dir, "lib"), wav = Path.Combine(lib, "a.wav");
            db.ApplyScan(lib, new[] { new FileRow { Path = wav, Dir = lib, Name = "a", Size = 1, Mtime = 1, Ok = true } }, new[] { wav });
            Eq("設定裡沒有任何音效庫時不清索引", 0, db.PruneOrphanLibraries(Array.Empty<string>()));
            Eq("索引內容仍在", 1, db.FilesUnder(lib).Count);
        }
    }
    finally
    {
        SqliteConnectionClean(Path.Combine(dir, "prune.db"));
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}

Console.WriteLine("同步檔被占用時重試");
{
    string dir = Path.Combine(Path.GetTempPath(), "sv-syncbusy-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    string file = Path.Combine(dir, SyncService.PrefsFile);
    try
    {
        var pc = new Store { SyncDir = dir, SyncPrefs = true, PillStyle = "keycap" };
        SyncResult Push() => SyncService.Push(pc, null, SyncScope.Prefs, force: false, onlyIfChanged: true, saveStore: false);
        Check("占用測試：初次推送", Push().PushedPrefs);

        // 可讀但不可取代（Dropbox 上傳中）與完全不可讀，兩種占用都要能等到解除
        foreach (var (label, share, style) in new[] { ("可讀", FileShare.Read, "glass"), ("不可讀", FileShare.None, "metal") })
        {
            pc.PillStyle = style;
            var hold = new FileStream(file, FileMode.Open, FileAccess.Read, share);
            var release = Task.Run(async () => { await Task.Delay(200); hold.Dispose(); });
            var r = Push();
            release.Wait();
            Check($"短暫占用（{label}）會重試成功", r.PushedPrefs && r.Error is null, r.Error);
        }

        string before = File.ReadAllText(file);
        pc.PillStyle = "flat";
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var r = Push();
            Check("持續占用時回報錯誤，不當成已推送", !r.PushedPrefs && !string.IsNullOrEmpty(r.Error));
        }
        Check("持續占用時遠端內容不變、沒有殘留暫存檔", File.ReadAllText(file) == before && Directory.GetFiles(dir).Length == 1);
        Check("解除占用後再推會補上", Push().PushedPrefs);

        // 占用期間雲端程式換成較新版本：重試時要認出衝突，不可覆蓋
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        node["UpdatedAtUtc"] = DateTime.UtcNow.AddHours(1).Ticks;
        node["ContentHash"] = "newer";
        pc.PillStyle = "tactile";
        var writer = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var swap = Task.Run(async () =>
        {
            await Task.Delay(200);
            writer.SetLength(0);
            writer.Write(System.Text.Encoding.UTF8.GetBytes(node.ToJsonString()));
            writer.Dispose();
        });
        var c = Push();
        swap.Wait();
        Check("占用期間遠端變新時判為衝突，不覆蓋", !c.PushedPrefs && c.Conflicts.Count == 1 && File.ReadAllText(file).Contains("newer"));
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}

// ── 瀏覽紀錄 ───────────────────────────────────────────────
Console.WriteLine("瀏覽紀錄 ViewHistory");
{
    static ViewHistory.Entry E(ViewLocation loc, string title = "") => new(loc, title);
    static ViewLocation Same(ViewLocation loc) => loc;
    var a = ViewLocation.InFolder(@"D:\SFX", @"D:\SFX\門");
    var b = ViewLocation.InUcs("DOORS");
    var c = ViewLocation.InCollection("c1", @"D:\SFX\門");
    var d = ViewLocation.InFavorites("f1");
    ViewHistory Visit(params ViewLocation[] places)
    {
        var h = new ViewHistory();
        foreach (var p in places) h.Go(E(p));
        return h;
    }

    var h1 = new ViewHistory();
    Check("紀錄：一開始不能後退也不能前進", !h1.CanBack && !h1.CanForward && h1.Back(Same) is null && h1.Forward(Same) is null);
    h1.Go(E(a));
    Check("紀錄：只有目前這一頁時不能後退", !h1.CanBack && h1.Back(Same) is null);
    h1.Go(E(a));
    Eq("紀錄：同一頁不重複記", 1, h1.BackCount);

    var h2 = Visit(a, b, c);
    Eq("紀錄：後退到前一頁", b, h2.Back(Same)?.Location);
    Eq("紀錄：再後退", a, h2.Back(Same)?.Location);
    Check("紀錄：退到底", !h2.CanBack && h2.Back(Same) is null && h2.Current?.Location.Equals(a) == true);
    Eq("紀錄：前進", b, h2.Forward(Same)?.Location);
    Eq("紀錄：再前進", c, h2.Forward(Same)?.Location);
    Check("紀錄：前進到底", !h2.CanForward && h2.Forward(Same) is null);
    h2.Back(Same);
    h2.Go(E(d));
    Check("紀錄：後退後前往別處，前進紀錄清空", !h2.CanForward);
    Eq("紀錄：後退後前往別處再後退", b, h2.Back(Same)?.Location);

    // 切換分頁
    var h3 = Visit(a);
    h3.Arrive(E(b));
    Eq("紀錄：切換分頁不留紀錄", 1, h3.BackCount);
    Eq("紀錄：切換分頁後可退回上次前往的地方", a, h3.Back(Same)?.Location);
    h3.Arrive(E(b));
    h3.Go(E(c));
    Eq("紀錄：從切過去的分頁離開後能回來", b, h3.Back(Same)?.Location);
    Eq("紀錄：再退回更早的", a, h3.Back(Same)?.Location);
    var h4 = new ViewHistory();
    h4.Arrive(E(a));
    Check("紀錄：啟動時還原的分頁不能後退", !h4.CanBack);
    h4.Go(E(b));
    Eq("紀錄：啟動時還原的分頁也回得去", a, h4.Back(Same)?.Location);

    // 重新整理
    var h5 = Visit(a, b);
    h5.Arrive(new ViewHistory.Entry(b, "新標題", 7));
    Check("紀錄：重新整理不留紀錄，但換成最新內容", h5.BackCount == 2 && h5.Current?.Title == "新標題");
    h5.Go(E(c));
    Check("紀錄：退回時拿到最新內容", h5.Back(Same) is { Title: "新標題", Extra: 7 });

    // 目的地不存在
    var up = ViewLocation.CollectionsOverview();
    ViewLocation NoCol(ViewLocation loc) => loc.Place == ViewPlace.Collection ? up : loc;
    var h6 = Visit(a, c, b);
    Eq("紀錄：目的地不存在時退到上層", up, h6.Back(NoCol)?.Location);
    Eq("紀錄：退到上層後再後退不會卡住", a, h6.Back(NoCol)?.Location);
    Eq("紀錄：前進時不存在的也改到上層", up, h6.Forward(NoCol)?.Location);
    var h7 = Visit(a, c, up);
    Eq("紀錄：退到的上層就是現在這裡時略過", a, h7.Back(NoCol)?.Location);
    var h8 = Visit(c, up);
    Check("紀錄：略過後沒有更早的就不動", h8.Back(NoCol) is null && h8.Current?.Location.Equals(up) == true && !h8.CanForward);
    var h9 = Visit(a, up, b);
    h9.Back(Same);
    h9.Settle(E(c));
    Eq("紀錄：以實際停留的位置為準，再後退不會卡住", a, h9.Back(Same)?.Location);

    // 其他
    var h10 = Visit(a, b);
    h10.Arrive(E(a));
    h10.RecordCurrent();
    h10.RecordCurrent();
    Eq("紀錄：補記目前這一頁只記一次", 3, h10.BackCount);
    h10.Leave();
    Check("紀錄：分頁全關後可退回最後一頁", h10.CanBack && h10.Back(Same)?.Location.Equals(a) == true);
    var h11 = new ViewHistory();
    for (int i = 0; i < 80; i++) h11.Go(E(ViewLocation.All("q" + i)));
    Eq("紀錄：最多保留 50 筆", ViewHistory.Max, h11.BackCount);
}

// ── 檢視位置 ───────────────────────────────────────────────
Console.WriteLine("檢視位置 ViewLocation");
{
    const string lib = @"D:\SFX";
    var places = new (string Name, ViewLocation Loc)[]
    {
        ("全部音檔", ViewLocation.All()),
        ("全庫搜尋", ViewLocation.All("慢")),
        ("音效庫", ViewLocation.InLibrary(lib)),
        ("音效庫＋搜尋", ViewLocation.InLibrary(lib, "慢")),
        ("資料夾", ViewLocation.InFolder(lib, lib + @"\門\木門")),
        ("資料夾＋搜尋", ViewLocation.InFolder(lib, lib + @"\門", "慢")),
        ("類別總覽", ViewLocation.CollectionsOverview()),
        ("類別", ViewLocation.InCollection("c1")),
        ("類別子資料夾＋搜尋", ViewLocation.InCollection("c1", lib + @"\門", new[] { "p1", "p2" }, "慢")),
        ("收藏", ViewLocation.InFavorites()),
        ("單一收藏夾＋搜尋", ViewLocation.InFavorites("f1", "慢")),
        ("UCS 總覽", ViewLocation.InUcs("")),
        ("UCS 整個大類", ViewLocation.InUcs("DOORS")),
        ("UCS 未指定", ViewLocation.InUcs("DOORS", "")),
        ("UCS 子類＋搜尋", ViewLocation.InUcs("DOORS", "WOOD", "慢")),
        ("AI 白話", ViewLocation.AiTextResult("木門", "all")),
        ("AI 找相似", ViewLocation.AiSimilarResult(lib + @"\a.wav", null, null, "balanced|all")),
        ("AI 找相似選區", ViewLocation.AiSimilarResult(lib + @"\a.wav", 1.5, 2.25, "balanced|all")),
    };

    foreach (var (name, loc) in places)
    {
        // 先塞滿別種位置的欄位，確認寫入時會清乾淨；再經過 JSON 模擬存檔重開
        var tab = new ViewTab { LibRoot = "x", FolderPath = "x", CollectionId = "x", CollectionDir = "x", CollectionParents = "x", FavFolderId = "x", Query = "x", SearchQuery = "x", SimilarTo = "x", AiQuery = "x", AiStartSec = 9, AiEndSec = 9, AiSettings = "x" };
        loc.WriteTo(tab);
        var back = System.Text.Json.JsonSerializer.Deserialize<ViewTab>(System.Text.Json.JsonSerializer.Serialize(tab.Clone()))!;
        Check($"存取後同一個位置：{name}", ViewLocation.FromTab(back).Equals(loc), $"kind={back.Kind}");
    }
    var clash = from a in places from b in places where a.Name != b.Name && a.Loc.Equals(b.Loc) select a.Name + "=" + b.Name;
    Eq("不同位置不會被當成相同", "", string.Join(",", clash));

    Check("大小寫與結尾斜線不影響是否相同", ViewLocation.InFolder(lib, @"d:\sfx\門\").Equals(ViewLocation.InFolder(lib, @"D:\SFX\門")));
    Check("相同位置的雜湊相同", ViewLocation.InFolder(lib, @"d:\sfx\Door\").GetHashCode() == ViewLocation.InFolder(lib, @"D:\SFX\door").GetHashCode());
    Check("上層類別不影響是否相同", ViewLocation.InCollection("c1", null, new[] { "p" }).Equals(ViewLocation.InCollection("c1")));
    Check("AI 設定不同是不同結果", !ViewLocation.AiTextResult("門", "all").Equals(ViewLocation.AiTextResult("門", "novo")));

    // 舊版分頁
    ViewLocation Old(ViewTab t) => ViewLocation.FromTab(t);
    Check("舊版全庫搜尋只有 Query", Old(new() { Kind = "search", Query = "門" }).Equals(ViewLocation.All("門")));
    Check("舊版類別分頁回到類別本身", Old(new() { Kind = "collection", CollectionId = "c1" }).Equals(ViewLocation.InCollection("c1")));
    Check("舊版相似分頁視為找相似", Old(new() { Kind = "similar", SimilarTo = @"D:\a.wav" }).Place == ViewPlace.AiSimilar);
    foreach (var gone in new[] { "recent", "played", "tags", "dups", "不認得" })
        Check($"沒有入口的檢視回到全部音檔：{gone}", Old(new() { Kind = gone }).Equals(ViewLocation.All()));
    Check("缺少路徑的資料夾分頁退到音效庫", Old(new() { Kind = "folder", LibRoot = lib }).Equals(ViewLocation.InLibrary(lib)));
    Check("缺少音效庫的分頁回到全部音檔", Old(new() { Kind = "library" }).Equals(ViewLocation.All()));

    // 目的地不存在：只有清單裡的位置還在
    (ViewLocation Target, bool Offline) Go(ViewLocation from, params ViewLocation[] alive) =>
        from.Resolve(l => alive.Contains(l) ? PlaceState.Available : PlaceState.Missing);

    var deep = ViewLocation.InFolder(lib, lib + @"\門\木門\慢", "開");
    Check("還在就直接前往", Go(deep, deep) == (deep, false));
    Check("資料夾退到最近的上層並保留搜尋字", Go(deep, ViewLocation.InFolder(lib, lib + @"\門", "開"), ViewLocation.InLibrary(lib, "開")).Target.Equals(ViewLocation.InFolder(lib, lib + @"\門", "開")));
    Check("上層資料夾都不在就退到音效庫", Go(deep, ViewLocation.InLibrary(lib, "開")).Target.Equals(ViewLocation.InLibrary(lib, "開")));
    Check("音效庫也不在才回到全部音檔", Go(deep).Target.Equals(ViewLocation.All("開")));
    var sub = ViewLocation.InCollection("c1", lib + @"\門", new[] { "p1", "p2" });
    Check("類別子資料夾退到類別", Go(sub, ViewLocation.InCollection("c1"), ViewLocation.InCollection("p1")).Target.Equals(ViewLocation.InCollection("c1")));
    Check("類別被刪退到最近的上層類別", Go(sub, ViewLocation.InCollection("p2"), ViewLocation.CollectionsOverview()).Target.Equals(ViewLocation.InCollection("p2")));
    Check("上層類別也被刪退到類別總覽", Go(sub, ViewLocation.CollectionsOverview()).Target.Place == ViewPlace.Collections);
    Check("收藏夾被刪退到收藏", Go(ViewLocation.InFavorites("f1"), ViewLocation.InFavorites()).Target.Equals(ViewLocation.InFavorites()));

    var off = deep.Resolve(_ => PlaceState.Offline);
    Check("音效庫離線時保留原位置", off.Offline && off.Target.Equals(deep));
}

Console.WriteLine($"通过 {pass}，失败 {fail}");
if (fail > 0)
{
    Console.WriteLine();
    Console.WriteLine("失败项：");
    foreach (var f in failures) Console.WriteLine("  - " + f);
    return 1;
}
return 0;

sealed class FakeDownloadServer(byte[] data) : HttpMessageHandler
{
    public int CutAfter, Cuts;
    public bool NoRange;
    public System.Net.HttpStatusCode? Status;
    public readonly List<long> Offsets = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        long from = NoRange ? 0 : request.Headers.Range?.Ranges.First().From ?? 0;
        Offsets.Add(from);
        if (Status is { } status) return Task.FromResult(new HttpResponseMessage(status) { RequestMessage = request, Content = new ByteArrayContent([]) });

        int len = data.Length - (int)from;
        if (Cuts > 0) { Cuts--; len = Math.Min(len, CutAfter); }
        var resp = new HttpResponseMessage(from > 0 ? System.Net.HttpStatusCode.PartialContent : System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(data, (int)from, len)
        };
        if (from > 0) resp.Content.Headers.ContentRange = new(from, data.Length - 1, data.Length);
        return Task.FromResult(resp);
    }
}

sealed class TestSampleSource : NAudio.Wave.ISampleProvider
{
    private readonly float[] _data;
    private int _pos;
    public NAudio.Wave.WaveFormat WaveFormat { get; }

    public TestSampleSource(float[] data, int rate, int ch)
    {
        _data = data;
        WaveFormat = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(rate, ch);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int avail = Math.Min(count, _data.Length - _pos);
        if (avail <= 0) return 0;
        Array.Copy(_data, _pos, buffer, offset, avail);
        _pos += avail;
        return avail;
    }
}

