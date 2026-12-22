// 搜尋結果對照測試：固定語料 × 固定查詢，把「命中清單＋排序＋分數」整體雜湊後與基準比對。
// 基準由 2026-12-22 效能優化前的舊實作產生；純效能改動不得讓任何一項改變。
// 若是「有意」調整同義詞／繁簡／拼音／排序規則而失敗，請先人工確認結果差異，再以失敗訊息中的新值更新基準。
using System.Security.Cryptography;
using System.Text;
using SoundVault.App.Models;
using SoundVault.App.Services;
using SoundVault.App.ViewModels;

namespace SoundVault.Tests;

internal static class SearchParityTests
{
    /// <summary>查詢 → 基準（命中數:雜湊前 16 碼）。</summary>
    private static readonly (string Query, string Expected)[] Baseline =
    {
        ("门", "1884:456B537A6CAFF0D0"),
        ("door", "1500:D84E982490044BDB"),
        ("打破玻璃", "27:C12B63353AF857A8"),
        ("whoosh", "390:251CCBDB6DFE51DD"),
        ("rain heavy", "1084:A2CC32BF7141D4AF"),
        ("腳步聲", "169:4FFA429DBE8E0336"),
        ("爆炸 -音樂", "641:43CD230524B97B1A"),
        ("sci-fi OR laser", "3384:DB38835A853B8C61"),
        ("\"door open\"", "1191:93D739C6CBE2164C"),
        ("door_open", "1213:6851D942D8717B68"),
        ("badao", "402:E4CC2080909460BA"),
        ("bdx", "6:A96717E63EDA41EE"),
        ("#武俠 star:>=3", "588:D8259580CF8A2AD0"),
    };

    public static void Run(Action<string, bool, string?> check)
    {
        var corpus = BuildCorpus();

        foreach (var (query, expected) in Baseline)
        {
            var actual = Snapshot(corpus, query);
            check($"搜尋對照：{query}", actual == expected, $"基準 {expected}，實際 {actual}");
        }

        CheckCompact(check, corpus);
    }

    /// <summary>零配置版與「壓縮成字串再比」的原始寫法必須逐一相同（含超長、代理對與特殊大小寫字元）。</summary>
    private static void CheckCompact(Action<string, bool, string?> check, List<AssetItem> corpus)
    {
        string[] queries = { "door", "dooropen", "scifi", "打破玻璃", "istanbul", "i\u0307stanbul", "ßtraße", "𠮷野", "🔊", "wav", "k\u212a" };
        string? bad = null;
        foreach (var raw in queries)
        {
            var q = QueryExpander.Compact(raw).ToLowerInvariant();
            foreach (var a in corpus)
            {
                bool expected = QueryExpander.Compact(a.FileName).ToLowerInvariant().Contains(q, StringComparison.Ordinal);
                if (SearchQuery.CompactContains(a.FileName, q) != expected) { bad = $"{raw} / {a.FileName}"; break; }
            }
        }
        check("去分隔符比對：與原始寫法逐筆一致", bad is null, bad);
    }

    private static string Snapshot(List<AssetItem> corpus, string query)
    {
        var sb = new StringBuilder();
        int hits = 0;

        // 命中優先＋名稱排序，以及多欄排序，兩條排序路徑都要一致
        foreach (var (rel, col) in new[] { (true, ""), (true, "duration"), (false, "folder") })
        {
            var vm = new SearchViewModel { RelevanceSort = rel, SortColumn = col };
            vm.SetText(query);
            var list = vm.Apply(corpus);
            hits = list.Count;
            foreach (var a in list) sb.Append(a.FilePath).Append('|').Append(vm.Query.MatchScore(a)).Append('\n');
            sb.Append("--\n");
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return $"{hits}:{Convert.ToHexString(hash)[..16]}";
    }

    /// <summary>以固定亂數種子組出 6,000 筆檔名（自寫 LCG，避免 Random 實作差異影響基準）。</summary>
    private static List<AssetItem> BuildCorpus()
    {
        string[] words =
        {
            "Door", "Open", "Close", "Whoosh", "Rain", "Heavy", "Sci", "Fi", "SciFi", "Laser", "Glass", "Break",
            "Explosion", "Music", "Footstep", "Wood", "Metal", "Impact", "Ambience", "Wind", "UI", "Click",
            "門", "门", "打破", "玻璃", "的", "腳步", "脚步", "聲", "声", "爆炸", "音樂", "音乐", "拔刀", "相向",
            "雨聲", "大雨", "木門", "雷射", "劍", "風聲", "İstanbul", "ẞtraße", "𠮷野", "🔊"
        };
        string[] seps = { "_", " ", "-", ".", "" };
        string[] dirs = { @"D:\音效\門窗", @"D:\SFX\Weather", @"D:\SFX\Door Open", @"D:\音效\武俠", @"D:\Lib\Misc" };
        string[] descs = { "", "", "", "heavy rain on roof", "木門打開的聲音", "sci-fi laser shot" };

        uint seed = 20261222;
        int Next(int max)
        {
            seed = unchecked(seed * 1664525u + 1013904223u);
            return (int)((seed >> 8) % (uint)max);
        }

        var list = new List<AssetItem>(6000);
        for (int i = 0; i < 6000; i++)
        {
            int n = 1 + Next(5);
            // 每 500 筆放一個超長檔名，涵蓋緩衝區以外的退回路徑
            if (i % 500 == 0) n = 160;
            var sb = new StringBuilder();
            for (int k = 0; k < n; k++)
            {
                if (k > 0) sb.Append(seps[Next(seps.Length)]);
                sb.Append(words[Next(words.Length)]);
            }
            string name = sb.ToString();
            string index = Next(4) == 0 ? Next(300).ToString("000") : "";
            string file = (index.Length > 0 ? index + "_" : "") + name + ".wav";
            var item = new AssetItem
            {
                Index = index,
                DisplayName = name,
                FileName = file,
                FilePath = $@"{dirs[Next(dirs.Length)]}\{i:0000}\{file}",
                Extension = ".wav",
                DurationMs = Next(9000),
                Description = descs[Next(descs.Length)],
                Rating = Next(6)
            };
            if (Next(5) == 0) item.SetTags(new List<string> { "武俠" });
            list.Add(item);
        }
        return list;
    }
}
