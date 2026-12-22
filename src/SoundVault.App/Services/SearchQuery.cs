using System.Globalization;
using System.Text;
using SoundVault.App.Models;

namespace SoundVault.App.Services;

/// <summary>
/// 搜索框里的「过滤语法」。
/// 支持自由词与 Sononym 风格组合语法：
///   打破玻璃           → 档名含全部关键字（支持插字、乱序、繁简互通）；英文/驼峰/符号多词为 AND
///   "打破玻璃"         → 精确连续短语比对（不拆字、不展开同义词）
///   -门 / -"door open" → 排除含该词（或其同义词）的结果
///   A OR B             → 联集（AND 优先于 OR）
///   #武侠              → 带标签「武侠」
///   star:&gt;=4          → 评分 ≥ 4
///   dur:&lt;2s           → 时长 &lt; 2 秒（也可以写 dur:&lt;2）
///   sr:&gt;48k           → 采样率 &gt; 48kHz（也可以写 sr:96000）
///   ch:2 / type:wav    → 声道数 / 扩展名
///   ucs:AIR / DOORS/GATE → UCS 分类过滤
/// </summary>
public sealed class SearchQuery
{
    private readonly record struct RawToken(string Text, bool IsQuoted, bool IsExcluded);
    private readonly record struct CharReq(char Ch, int Count);

    private sealed class TermGroup
    {
        public string Word { get; init; } = "";
        public string SimpWord { get; init; } = "";
        public bool IsExactPhrase { get; init; }
        public string[] Variants { get; init; } = Array.Empty<string>();
        /// <summary>與 Variants 同序：去分隔符並轉小寫後的比對字串（空字串＝太短，不做此比對）。</summary>
        public string[] CompactVariants { get; init; } = Array.Empty<string>();
        /// <summary>與 Variants 同序：拼音比對用的小寫字串（null＝不是純英數，不比拼音）。</summary>
        public string?[] PinyinVariants { get; init; } = Array.Empty<string?>();
        public CharReq[] CjkReqs { get; init; } = Array.Empty<CharReq>();
        public CharReq[] SimpCjkReqs { get; init; } = Array.Empty<CharReq>();
        public string CjkSeq { get; init; } = "";
        public string SimpCjkSeq { get; init; } = "";
        public string CompactWord { get; init; } = "";
        public bool IsLatinQuery { get; init; }
    }

    private sealed class OrClause
    {
        public TermGroup[] Terms { get; init; } = Array.Empty<TermGroup>();
        public string RawText { get; init; } = "";
        public string RawSimpText { get; init; } = "";
    }

    private sealed class ExcludeClause
    {
        public TermGroup[] Terms { get; init; } = Array.Empty<TermGroup>();
    }

    private readonly List<OrClause> _orClauses = new();
    private readonly List<ExcludeClause> _exclusions = new();

    public string Text { get; private set; } = "";
    public List<string> Words { get; } = new();
    /// <summary>向后相容：每个自由词展开成一组等价写法。</summary>
    public List<string[]> WordGroups { get; } = new();
    public List<string> Tags { get; } = new();

    public int? StarMin { get; private set; }
    public double? DurMaxSec { get; private set; }
    public double? DurMinSec { get; private set; }
    public int? SampleRateMin { get; private set; }
    public int? SampleRateMax { get; private set; }
    public int? Channels { get; private set; }
    public string? Extension { get; private set; }

    /// <summary>ucs:WHOOSH 或 ucs:DOORS/GATE（v1.0.4.3）</summary>
    public string? UcsCat { get; private set; }
    public string? UcsSub { get; private set; }

    /// <summary>進階聲學屬性篩選：lufs / peak / key / width</summary>
    public double? LufsMin { get; private set; }
    public double? LufsMax { get; private set; }
    public double? PeakMin { get; private set; }
    public double? PeakMax { get; private set; }
    public string? EstKeyFilter { get; private set; }
    public double? WidthMin { get; private set; }
    public double? WidthMax { get; private set; }

    public bool HasAcousticFilter =>
        LufsMin is not null || LufsMax is not null || PeakMin is not null || PeakMax is not null
        || EstKeyFilter is not null || WidthMin is not null || WidthMax is not null;

    public bool HasTextTerms => _orClauses.Count > 0;

    public bool IsEmpty =>
        _orClauses.Count == 0 && _exclusions.Count == 0 &&
        Text.Length == 0 && Tags.Count == 0 && StarMin is null && DurMaxSec is null && DurMinSec is null
        && SampleRateMin is null && SampleRateMax is null && Channels is null && Extension is null
        && UcsCat is null && !HasAcousticFilter;

    public static SearchQuery Parse(string? raw)
    {
        var q = new SearchQuery();
        if (string.IsNullOrWhiteSpace(raw)) return q;

        var rawDisplayParts = new List<string>();
        var currentRawParts = new List<string>();
        var currentTerms = new List<TermGroup>();

        void FlushOrClause()
        {
            if (currentTerms.Count == 0) return;
            var rawText = string.Join(' ', currentRawParts);
            q._orClauses.Add(new OrClause
            {
                Terms = currentTerms.ToArray(),
                RawText = rawText,
                RawSimpText = TradSimp.ToSimp(rawText)
            });
            currentTerms.Clear();
            currentRawParts.Clear();
        }

        foreach (var tok in Tokenize(raw))
        {
            if (!tok.IsQuoted && !tok.IsExcluded)
            {
                if (string.Equals(tok.Text, "OR", StringComparison.Ordinal))
                {
                    FlushOrClause();
                    continue;
                }

                if (tok.Text.StartsWith('#'))
                {
                    var tag = tok.Text[1..].Trim();
                    if (tag.Length > 0) q.Tags.Add(tag);
                    continue;
                }

                int colon = tok.Text.IndexOf(':');
                if (colon > 0)
                {
                    string key = tok.Text[..colon].ToLowerInvariant();
                    string val = tok.Text[(colon + 1)..].Trim();
                    if (val.Length > 0 && q.ApplyField(key, val)) continue;
                }
            }

            if (tok.IsExcluded)
            {
                rawDisplayParts.Add(tok.IsQuoted ? $"-\"{tok.Text}\"" : "-" + tok.Text);
                if (tok.IsQuoted)
                {
                    q._exclusions.Add(new ExcludeClause { Terms = new[] { BuildExactGroup(tok.Text) } });
                }
                else
                {
                    var parts = SplitFreeToken(tok.Text);
                    var exTerms = parts.Select(BuildFreeGroup).ToArray();
                    if (exTerms.Length > 0) q._exclusions.Add(new ExcludeClause { Terms = exTerms });
                }
                continue;
            }

            if (tok.IsQuoted)
            {
                rawDisplayParts.Add($"\"{tok.Text}\"");
                currentRawParts.Add(tok.Text);
                var g = BuildExactGroup(tok.Text);
                currentTerms.Add(g);
                q.Words.Add(tok.Text);
                q.WordGroups.Add(g.Variants);
                continue;
            }

            rawDisplayParts.Add(tok.Text);
            currentRawParts.Add(tok.Text);
            foreach (var sub in SplitFreeToken(tok.Text))
            {
                var g = BuildFreeGroup(sub);
                currentTerms.Add(g);
                q.Words.Add(sub);
                q.WordGroups.Add(g.Variants);
            }
        }

        FlushOrClause();
        q.Text = string.Join(' ', rawDisplayParts);
        return q;
    }

    private static List<RawToken> Tokenize(string raw)
    {
        var list = new List<RawToken>();
        int i = 0, n = raw.Length;
        while (i < n)
        {
            while (i < n && char.IsWhiteSpace(raw[i])) i++;
            if (i >= n) break;

            // 排除雙引號：-"..."
            if (raw[i] == '-' && i + 1 < n && raw[i + 1] == '"')
            {
                i += 2;
                int start = i;
                while (i < n && raw[i] != '"') i++;
                string inner = raw[start..i].Trim();
                if (i < n && raw[i] == '"') i++;
                if (inner.Length > 0) list.Add(new RawToken(inner, IsQuoted: true, IsExcluded: true));
                continue;
            }

            // 雙引號精確短語："..."
            if (raw[i] == '"')
            {
                i++;
                int start = i;
                while (i < n && raw[i] != '"') i++;
                string inner = raw[start..i].Trim();
                if (i < n && raw[i] == '"') i++;
                if (inner.Length > 0) list.Add(new RawToken(inner, IsQuoted: true, IsExcluded: false));
                continue;
            }

            int tokStart = i;
            while (i < n && !char.IsWhiteSpace(raw[i]))
            {
                if (raw[i] == '"') break;
                i++;
            }
            string tok = raw[tokStart..i];
            if (tok.Length == 0) continue;

            if (tok.Length >= 2 && tok[0] == '-')
            {
                string excl = tok[1..].Trim();
                if (excl.Length > 0) list.Add(new RawToken(excl, IsQuoted: false, IsExcluded: true));
            }
            else
            {
                list.Add(new RawToken(tok, IsQuoted: false, IsExcluded: false));
            }
        }
        return list;
    }

    /// <summary>
    /// 將未加雙引號的自由詞在分隔符、駝峰大小寫與中英／中數交界處切為獨立 AND 子詞；
    /// 若整詞直接屬於內建同義詞表（如 sci-fi）則保持整體不拆。
    /// </summary>
    private static string[] SplitFreeToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return Array.Empty<string>();
        string simp = TradSimp.ToSimp(token);
        if (Synonyms.Others(token).Count > 0 || (!ReferenceEquals(simp, token) && Synonyms.Others(simp).Count > 0))
            return new[] { token };

        var parts = new List<string>();
        var cur = new StringBuilder(token.Length);

        void Flush()
        {
            if (cur.Length == 0) return;
            parts.Add(cur.ToString());
            cur.Clear();
        }

        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            bool isSep = c is '_' or '-' or '/' or '\\'
                || (c == '.' && i > 0 && i + 1 < token.Length && char.IsLetter(token[i - 1]) && char.IsLetter(token[i + 1]));
            if (isSep)
            {
                Flush();
                continue;
            }

            if (cur.Length > 0)
            {
                char prev = cur[^1];
                bool prevCjk = IsCjk(prev);
                bool currCjk = IsCjk(c);
                bool camelBoundary = !prevCjk && !currCjk && char.IsUpper(c) && (char.IsLower(prev) || char.IsDigit(prev));
                bool scriptBoundary = prevCjk != currCjk;
                if (camelBoundary || scriptBoundary) Flush();
            }

            cur.Append(c);
        }
        Flush();

        return parts.Count > 0 ? parts.ToArray() : new[] { token };
    }

    private static TermGroup BuildExactGroup(string phrase)
    {
        string simp = TradSimp.ToSimp(phrase);
        var variants = !string.Equals(simp, phrase, StringComparison.OrdinalIgnoreCase)
            ? new[] { phrase, simp }
            : new[] { phrase };
        return new TermGroup
        {
            Word = phrase,
            SimpWord = simp,
            IsExactPhrase = true,
            Variants = variants
        };
    }

    private static TermGroup BuildFreeGroup(string word)
    {
        var expanded = QueryExpander.Expand(word);
        var variants = expanded.Length > 0 ? expanded : new[] { word };
        string simp = TradSimp.ToSimp(word);
        var (cjkReqs, cjkSeq) = ExtractCjkProfile(word);
        var (simpCjkReqs, simpCjkSeq) = string.Equals(simp, word, StringComparison.Ordinal)
            ? (cjkReqs, cjkSeq)
            : ExtractCjkProfile(simp);

        return new TermGroup
        {
            Word = word,
            SimpWord = simp,
            IsExactPhrase = false,
            Variants = variants,
            CompactVariants = Array.ConvertAll(variants, CompactKey),
            PinyinVariants = Array.ConvertAll(variants, v => PinyinSearch.IsLatinQuery(v) ? v.ToLowerInvariant() : null),
            CjkReqs = cjkReqs,
            SimpCjkReqs = simpCjkReqs,
            CjkSeq = cjkSeq,
            SimpCjkSeq = simpCjkSeq,
            CompactWord = CompactKey(word),
            IsLatinQuery = PinyinSearch.IsLatinQuery(word)
        };
    }

    private static (CharReq[] Reqs, string Seq) ExtractCjkProfile(string word)
    {
        if (string.IsNullOrEmpty(word)) return (Array.Empty<CharReq>(), "");
        var seq = new StringBuilder(word.Length);
        var counts = new List<(char Ch, int Count)>(word.Length);
        foreach (char ch in word)
        {
            if (!IsCjk(ch)) continue;
            seq.Append(ch);
            int idx = counts.FindIndex(x => x.Ch == ch);
            if (idx >= 0) counts[idx] = (ch, counts[idx].Count + 1);
            else counts.Add((ch, 1));
        }
        if (seq.Length < 2) return (Array.Empty<CharReq>(), "");
        var reqs = new CharReq[counts.Count];
        for (int i = 0; i < counts.Count; i++) reqs[i] = new CharReq(counts[i].Ch, counts[i].Count);
        return (reqs, seq.ToString());
    }

    private static bool IsCjk(char ch) =>
        ch is (>= '\u4E00' and <= '\u9FFF')
           or (>= '\u3400' and <= '\u4DBF')
           or (>= '\uF900' and <= '\uFAFF');

    private bool ApplyField(string key, string value)
    {
        switch (key)
        {
            case "star" or "评分":
            {
                // star:>4 是"严格大于 4"，不能和 star:>=4 一个行为
                int? star = ParseInt(value);
                if (star is null) return false;
                StarMin = Strict(value) ? star + 1 : star;
                return true;
            }

            case "dur" or "时长":
            {
                double? sec = ParseDuration(value);
                if (sec is null) return false;
                if (value.StartsWith('<')) DurMaxSec = sec;
                else DurMinSec = Strict(value) ? sec + 0.001 : sec;   // 严格大于：多 1ms
                return true;
            }

            case "sr" or "采样率":
            {
                int? sr = ParseSampleRate(value);
                if (sr is null) return false;
                if (value.StartsWith('<')) SampleRateMax = sr;
                else SampleRateMin = Strict(value) ? sr + 1 : sr;
                return true;
            }

            case "ch" or "声道":
                Channels = ParseInt(value);
                return Channels is not null;

            case "type" or "格式":
                Extension = "." + value.TrimStart('.').ToLowerInvariant();
                return true;

            case "ucs" or "分类":
                {
                    var raw = value.Trim();
                    if (raw.Length == 0) return false;

                    int cut = raw.IndexOfAny(new[] { '/', '_', ':' });
                    if (cut > 0)
                    {
                        UcsCat = raw[..cut].Trim().ToUpperInvariant();
                        UcsSub = raw[(cut + 1)..].Trim().ToUpperInvariant();
                    }
                    else UcsCat = raw.ToUpperInvariant();

                    return true;
                }

            case "lufs" or "响度" or "響度":
                {
                    double? db = ParseSignedDouble(value);
                    if (db is null) return false;
                    if (value.StartsWith('<')) LufsMax = StrictLess(value) ? db - 1e-6 : db;
                    else LufsMin = Strict(value) ? db + 1e-6 : db;
                    return true;
                }

            case "peak" or "峰值":
                {
                    double? db = ParseSignedDouble(value);
                    if (db is null) return false;
                    if (value.StartsWith('<')) PeakMax = StrictLess(value) ? db - 1e-6 : db;
                    else PeakMin = Strict(value) ? db + 1e-6 : db;
                    return true;
                }

            case "key" or "调性" or "調性":
                {
                    var norm = AcousticAnalyzer.NormalizeKeyQuery(value);
                    if (norm.Length == 0) return false;
                    EstKeyFilter = norm;
                    return true;
                }

            case "width" or "宽度" or "寬度":
                {
                    string low = value.Trim().ToLowerInvariant();
                    if (low is "mono" or "单声道" or "單聲道") { WidthMax = 0.15; return true; }
                    if (low is "stereo" or "立体声" or "立體聲") { WidthMin = 0.15; return true; }
                    if (low is "wide" or "宽" or "寬") { WidthMin = 0.65; return true; }
                    if (low is "phase" or "反相") { WidthMin = 1.15; return true; }

                    bool isPct = value.TrimEnd().EndsWith('%');
                    double? w = ParseSignedDouble(value);
                    if (w is null) return false;
                    if (isPct) w /= 100.0;
                    if (value.StartsWith('<')) WidthMax = StrictLess(value) ? w - 1e-6 : w;
                    else WidthMin = Strict(value) ? w + 1e-6 : w;
                    return true;
                }

            default:
                return false;     // 不认识的键就当普通词处理
        }
    }

    /// <summary>`>4` 这种严格大于（`>=4` 不算）。</summary>
    private static bool Strict(string value) =>
        value.StartsWith(">") && !value.StartsWith(">=") && !value.StartsWith("=>");

    private static bool StrictLess(string value) =>
        value.StartsWith("<") && !value.StartsWith("<=") && !value.StartsWith("=<");

    private static bool MatchesTerm(AssetItem a, TermGroup g)
    {
        if (g.IsExactPhrase)
        {
            foreach (var v in g.Variants)
            {
                if (ContainsExactInNames(a, v)) return true;
                if (a.FilePath.Contains(v, StringComparison.OrdinalIgnoreCase)) return true;
                if (!string.IsNullOrEmpty(a.Description))
                {
                    if (a.Description.Contains(v, StringComparison.OrdinalIgnoreCase)) return true;
                    if (!ReferenceEquals(a.SimpDescription, a.Description) && a.SimpDescription.Contains(v, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return false;
        }

        for (int vi = 0; vi < g.Variants.Length; vi++)
        {
            var w = g.Variants[vi];
            if (a.DisplayName.Contains(w, StringComparison.OrdinalIgnoreCase)) return true;
            if (a.FileName.Contains(w, StringComparison.OrdinalIgnoreCase)) return true;
            if (a.FilePath.Contains(w, StringComparison.OrdinalIgnoreCase)) return true;
            if (a.Index.Equals(w, StringComparison.OrdinalIgnoreCase)) return true;

            // 繁体库：拿简体别名再比一次（雨聲 ↔ 雨声）
            if (!ReferenceEquals(a.SimpName, a.DisplayName) && a.SimpName.Contains(w, StringComparison.OrdinalIgnoreCase)) return true;
            if (!ReferenceEquals(a.SimpFile, a.FileName) && a.SimpFile.Contains(w, StringComparison.OrdinalIgnoreCase)) return true;

            // 描述栏（内嵌 Metadata / 使用者备注）
            if (!string.IsNullOrEmpty(a.Description))
            {
                if (a.Description.Contains(w, StringComparison.OrdinalIgnoreCase)) return true;
                if (!ReferenceEquals(a.SimpDescription, a.Description) && a.SimpDescription.Contains(w, StringComparison.OrdinalIgnoreCase)) return true;
            }

            // 去掉空格/下划线/连字符再比一次：dooropen ↔ door_open、scifi ↔ Sci Fi、rainheavy ↔ RainHeavy
            if (CompactHit(a, g.CompactVariants[vi])) return true;

            // 拉丁字母/数字：再加一条拼音匹配（bd → 拔刀相向，badao → 拔刀）
            if (g.PinyinVariants[vi] is { } q)
            {
                if (a.PinyinInitials.Contains(q)) return true;
                if (a.PinyinFull.Contains(q)) return true;
            }
        }

        // 中文全字包含（仅针对档名与繁简版本，不对资料夹路径或描述拆字）
        if (g.CjkSeq.Length >= 2)
        {
            if (ContainsAllChars(a.DisplayName, g.CjkReqs) || ContainsAllChars(a.FileName, g.CjkReqs)) return true;
            if (!ReferenceEquals(a.SimpName, a.DisplayName) && ContainsAllChars(a.SimpName, g.SimpCjkReqs)) return true;
            if (!ReferenceEquals(a.SimpFile, a.FileName) && ContainsAllChars(a.SimpFile, g.SimpCjkReqs)) return true;
            if (!string.Equals(g.Word, g.SimpWord, StringComparison.Ordinal))
            {
                if (ContainsAllChars(a.DisplayName, g.SimpCjkReqs) || ContainsAllChars(a.FileName, g.SimpCjkReqs)) return true;
            }
        }

        return false;
    }

    private static bool ContainsExactInNames(AssetItem a, string text)
    {
        if (a.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
        if (a.FileName.Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
        if (!ReferenceEquals(a.SimpName, a.DisplayName) && a.SimpName.Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
        if (!ReferenceEquals(a.SimpFile, a.FileName) && a.SimpFile.Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool ContainsAllChars(string source, CharReq[] reqs)
    {
        if (source.Length < reqs.Length) return false;
        foreach (var req in reqs)
        {
            int count = 0;
            int idx = 0;
            while (count < req.Count)
            {
                int hit = source.IndexOf(req.Ch, idx);
                if (hit < 0) return false;
                count++;
                idx = hit + 1;
            }
        }
        return true;
    }

    private static bool IsSubsequence(string source, string seq)
    {
        if (seq.Length == 0 || source.Length < seq.Length) return false;
        int pos = 0;
        foreach (char c in seq)
        {
            int hit = source.IndexOf(c, pos);
            if (hit < 0) return false;
            pos = hit + 1;
        }
        return true;
    }

    /// <summary>紧凑比较：两边都去掉空格/下划线/连字符/点，再看包含关系。</summary>
    private static bool CompactHit(AssetItem a, string q)
    {
        if (q.Length < 2) return false;

        // 名字、文件名各比一次
        return CompactContains(a.DisplayName, q) || CompactContains(a.FileName, q);
    }

    /// <summary>查詢端的壓縮鍵：去分隔符＋小寫；不足 2 字元時回傳空字串（不參與比對）。</summary>
    private static string CompactKey(string w)
    {
        if (w.Length < 2) return "";
        string q = QueryExpander.Compact(w).ToLowerInvariant();
        return q.Length < 2 ? "" : q;
    }

    /// <summary>
    /// 等同 <c>QueryExpander.Compact(s).ToLowerInvariant().Contains(q)</c>，但不配置字串
    /// （42 萬筆 × 多個同義詞時，原寫法單次搜尋會配置 GB 級暫存字串）。
    /// 超長或含代理對的名稱退回原寫法，確保結果完全一致。
    /// </summary>
    internal static bool CompactContains(string s, string q)
    {
        const int MaxStack = 512;
        if (s.Length < q.Length) return false;
        if (s.Length > MaxStack) return CompactContainsSlow(s, q);

        Span<char> buf = stackalloc char[MaxStack];
        int n = 0;
        foreach (char ch in s)
        {
            if (char.IsSurrogate(ch)) return CompactContainsSlow(s, q);
            if (char.IsWhiteSpace(ch) || ch is '_' or '-' or '.') continue;
            buf[n++] = char.ToLowerInvariant(ch);
        }
        return buf[..n].IndexOf(q.AsSpan()) >= 0;
    }

    private static bool CompactContainsSlow(string s, string q)
        => QueryExpander.Compact(s).ToLowerInvariant().Contains(q, StringComparison.Ordinal);

    private static bool MatchesOrClause(AssetItem a, OrClause clause)
    {
        foreach (var g in clause.Terms)
            if (!MatchesTerm(a, g)) return false;
        return true;
    }

    private static bool MatchesExcludeClause(AssetItem a, ExcludeClause clause)
    {
        foreach (var g in clause.Terms)
            if (!MatchesTerm(a, g)) return false;
        return clause.Terms.Length > 0;
    }

    /// <summary>
    /// 計算項目對此查詢的命中程度分數（供「命中排序」使用，越高越精確）：
    ///   400 = 檔名連續直接包含查詢原文
    ///   300 = 檔名含全部關鍵字且保持順序（含中文插字順序如「打破玻璃」→「打破的玻璃」）
    ///   200 = 檔名含全部關鍵字（亂序全字或去分隔符命中）
    ///   100 = 透過路徑、描述（Description）、跨語同義詞或拼音命中
    /// </summary>
    public int MatchScore(AssetItem a)
    {
        if (_orClauses.Count == 0) return 0;

        int best = 0;
        foreach (var clause in _orClauses)
        {
            if (!MatchesOrClause(a, clause)) continue;
            int score = ScoreClauseInName(a, clause);
            if (score > best) best = score;
            if (best == 400) break;
        }
        return best;
    }

    private static int ScoreClauseInName(AssetItem a, OrClause clause)
    {
        // ① 檔名直接連續包含該子句原文
        if (clause.RawText.Length > 0 &&
            (ContainsExactInNames(a, clause.RawText) ||
             (!string.Equals(clause.RawSimpText, clause.RawText, StringComparison.Ordinal) && ContainsExactInNames(a, clause.RawSimpText))))
            return 400;

        // 檢查是否每個 TermGroup 都有在檔名字面/拆字上命中（區別於只靠路徑/描述/同義詞/拼音命中）
        bool allLiteralInName = true;
        bool allOrdered = true;

        foreach (var g in clause.Terms)
        {
            int tier = LiteralNameHitTier(a, g);
            if (tier == 0)
            {
                allLiteralInName = false;
                allOrdered = false;
                break;
            }
            if (tier < 2) allOrdered = false;
        }

        if (!allLiteralInName) return 100;
        if (!allOrdered) return 200;

        // 多詞 AND 時額外確認檔名是否依照查詢詞順序出現
        if (clause.Terms.Length > 1 && !TermsInOrderInNames(a, clause.Terms))
            return 200;

        return 300;
    }

    /// <summary>回傳 TermGroup 在檔名（含繁簡）中的字面命中等級：2=連續或Cjk保序、1=Cjk亂序或Compact、0=未字面命中檔名。</summary>
    private static int LiteralNameHitTier(AssetItem a, TermGroup g)
    {
        if (ContainsExactInNames(a, g.Word) ||
            (!string.Equals(g.SimpWord, g.Word, StringComparison.Ordinal) && ContainsExactInNames(a, g.SimpWord)))
            return 2;

        if (!g.IsExactPhrase && g.CjkSeq.Length >= 2)
        {
            bool anyCharHit = ContainsAllChars(a.DisplayName, g.CjkReqs)
                || ContainsAllChars(a.FileName, g.CjkReqs)
                || (!ReferenceEquals(a.SimpName, a.DisplayName) && ContainsAllChars(a.SimpName, g.SimpCjkReqs))
                || (!ReferenceEquals(a.SimpFile, a.FileName) && ContainsAllChars(a.SimpFile, g.SimpCjkReqs))
                || (!string.Equals(g.Word, g.SimpWord, StringComparison.Ordinal) && (ContainsAllChars(a.DisplayName, g.SimpCjkReqs) || ContainsAllChars(a.FileName, g.SimpCjkReqs)));

            if (anyCharHit)
            {
                bool ordered = IsSubsequence(a.DisplayName, g.CjkSeq)
                    || IsSubsequence(a.FileName, g.CjkSeq)
                    || (!ReferenceEquals(a.SimpName, a.DisplayName) && IsSubsequence(a.SimpName, g.SimpCjkSeq))
                    || (!ReferenceEquals(a.SimpFile, a.FileName) && IsSubsequence(a.SimpFile, g.SimpCjkSeq))
                    || (!string.Equals(g.Word, g.SimpWord, StringComparison.Ordinal) && (IsSubsequence(a.DisplayName, g.SimpCjkSeq) || IsSubsequence(a.FileName, g.SimpCjkSeq)));
                return ordered ? 2 : 1;
            }
        }

        if (!g.IsExactPhrase && g.CompactWord.Length >= 2 && CompactHit(a, g.CompactWord))
            return 1;

        return 0;
    }

    private static bool TermsInOrderInNames(AssetItem a, TermGroup[] terms)
    {
        return TermsInOrder(a.DisplayName, terms, useSimp: false)
            || TermsInOrder(a.FileName, terms, useSimp: false)
            || (!ReferenceEquals(a.SimpName, a.DisplayName) && TermsInOrder(a.SimpName, terms, useSimp: true))
            || (!ReferenceEquals(a.SimpFile, a.FileName) && TermsInOrder(a.SimpFile, terms, useSimp: true));
    }

    private static bool TermsInOrder(string target, TermGroup[] terms, bool useSimp)
    {
        int pos = 0;
        foreach (var g in terms)
        {
            string w = useSimp ? g.SimpWord : g.Word;
            int hit = target.IndexOf(w, pos, StringComparison.OrdinalIgnoreCase);
            if (hit < 0 && !useSimp && !string.Equals(g.SimpWord, g.Word, StringComparison.Ordinal))
                hit = target.IndexOf(g.SimpWord, pos, StringComparison.OrdinalIgnoreCase);
            if (hit < 0) return false;
            pos = hit + w.Length;
        }
        return true;
    }

    /// <summary>低於此筆數直接單執行緒處理，省下平行化的啟動成本。</summary>
    private const int ParallelThreshold = 4096;

    /// <summary>
    /// 篩出符合的項目，**保持輸入順序**。大清單以多執行緒比對；
    /// 呼叫端（UI 執行緒）會等到完成才返回，期間不會有人改動項目。
    /// </summary>
    public List<AssetItem> Filter(IReadOnlyList<AssetItem> source)
        => source.Count < ParallelThreshold
            ? source.Where(Matches).ToList()
            : source.AsParallel().AsOrdered().Where(Matches).ToList();

    /// <summary>一次算好整批的命中分數，供排序查表；數量多時以多執行緒計算。</summary>
    public Func<AssetItem, int> ScoreLookup(IReadOnlyList<AssetItem> items)
    {
        if (items.Count < ParallelThreshold) return MatchScore;

        var scores = new int[items.Count];
        Parallel.For(0, items.Count, i => scores[i] = MatchScore(items[i]));

        var map = new Dictionary<AssetItem, int>(items.Count, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < scores.Length; i++) map[items[i]] = scores[i];
        return a => map[a];
    }

    public bool Matches(AssetItem a)
    {
        // UCS 分类过滤（v1.0.4.3）：ucs:WHOOSH / ucs:DOORS/GATE
        if (UcsCat is not null &&
            !string.Equals(a.UcsCat, UcsCat, StringComparison.OrdinalIgnoreCase))
            return false;
        if (UcsSub is not null &&
            !string.Equals(a.UcsSub, UcsSub, StringComparison.OrdinalIgnoreCase))
            return false;

        // 排除条款（命中任一排除组即过滤掉）
        foreach (var ex in _exclusions)
            if (MatchesExcludeClause(a, ex)) return false;

        // 正向条件：多个 OR 子句间任一命中即可（单条子句内所有词组为 AND）
        if (_orClauses.Count > 0)
        {
            bool anyClause = false;
            foreach (var clause in _orClauses)
            {
                if (MatchesOrClause(a, clause)) { anyClause = true; break; }
            }
            if (!anyClause) return false;
        }

        foreach (var tag in Tags)
            if (!a.Tags.Any(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase))) return false;

        if (StarMin is int min && a.Rating < min) return false;
        if (DurMaxSec is double dmax && a.DurationMs >= dmax * 1000) return false;
        if (DurMinSec is double dmin && a.DurationMs < dmin * 1000) return false;
        if (SampleRateMin is int smin && a.SampleRate < smin) return false;
        if (SampleRateMax is int smax && a.SampleRate >= smax) return false;
        if (Channels is int ch && a.Channels != ch) return false;
        if (Extension is not null && !a.Extension.Equals(Extension, StringComparison.OrdinalIgnoreCase)) return false;

        if (HasAcousticFilter)
        {
            if (!a.HasAcoustic) return false;
            if (LufsMin is double lmin && a.Lufs!.Value < lmin) return false;
            if (LufsMax is double lmax && a.Lufs!.Value > lmax) return false;
            if (PeakMin is double pmin && (!a.PeakDb.HasValue || a.PeakDb.Value < pmin)) return false;
            if (PeakMax is double pmax && (!a.PeakDb.HasValue || a.PeakDb.Value > pmax)) return false;
            if (EstKeyFilter is not null)
            {
                if (EstKeyFilter == "NONE")
                {
                    if (!string.IsNullOrEmpty(a.EstKey)) return false;
                }
                else if (!string.Equals(a.EstKey, EstKeyFilter, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            if (WidthMin is double wmin && (!a.StereoWidth.HasValue || a.StereoWidth.Value < wmin)) return false;
            if (WidthMax is double wmax && (!a.StereoWidth.HasValue || a.StereoWidth.Value > wmax)) return false;
        }

        return true;
    }

    /// <summary>给 UI 看的简短说明（智能文件夹用）。</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (Text.Length > 0) parts.Add(Text);
        foreach (var t in Tags) parts.Add("#" + t);
        if (StarMin is int s) parts.Add($"{s} 星以上");
        if (DurMaxSec is double dm) parts.Add($"短于 {dm:0.#}s");
        if (DurMinSec is double dn) parts.Add($"长于 {dn:0.#}s");
        if (SampleRateMin is int sr) parts.Add($"{sr / 1000.0:0.#}k 以上");
        if (Channels is int c) parts.Add($"{c} 声道");
        if (Extension is not null) parts.Add(Extension.TrimStart('.').ToUpperInvariant());
        if (LufsMin is double ln) parts.Add($"≥{ln:0.#} LUFS");
        if (LufsMax is double lx) parts.Add($"≤{lx:0.#} LUFS");
        if (PeakMin is double pn) parts.Add($"峰值≥{pn:0.#} dB");
        if (PeakMax is double px) parts.Add($"峰值≤{px:0.#} dB");
        if (EstKeyFilter is not null) parts.Add(EstKeyFilter == "NONE" ? "无明显音高" : $"调性 {EstKeyFilter}");
        if (WidthMin is double wn) parts.Add($"宽度≥{wn:0.##}");
        if (WidthMax is double wx) parts.Add($"宽度≤{wx:0.##}");
        return parts.Count == 0 ? "全部" : string.Join(" · ", parts);
    }

    // ── 解析辅助 ────────────────────────────────────────────
    private static int? ParseInt(string v)
    {
        v = v.TrimStart('=', '>', '<', ' ');
        return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : null;
    }

    private static double? ParseDuration(string v)
    {
        v = v.TrimStart('=', '>', '<', ' ').TrimEnd('s', 'S');
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && d >= 0 ? d : null;
    }

    private static double? ParseSignedDouble(string v)
    {
        v = v.TrimStart('=', '>', '<', ' ').TrimEnd('d', 'b', 'D', 'B', 'l', 'u', 'f', 's', 'L', 'U', 'F', 'S', '%');
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d) ? d : null;
    }

    private static int? ParseSampleRate(string v)
    {
        v = v.TrimStart('=', '>', '<', ' ').ToLowerInvariant();
        bool kilo = v.EndsWith('k');
        if (kilo) v = v[..^1];
        if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return null;
        return (int)Math.Round(kilo ? d * 1000 : d);
    }
}
