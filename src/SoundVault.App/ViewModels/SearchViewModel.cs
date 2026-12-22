using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App.ViewModels;

/// <summary>
/// 搜索/筛选的模型层（#51）：纯逻辑、不碰任何 WPF 元素，可以脱离界面单测。
/// 负责：解析查询语法 → 过滤 → 排序。视图只负责把结果塞进列表。
/// </summary>
public sealed class SearchViewModel
{
    public string Text { get; private set; } = "";
    public SearchQuery Query { get; private set; } = SearchQuery.Parse("");
    public bool FavoritesOnly { get; set; }

    /// <summary>0=名称 1=时长 2=评分 3=路径</summary>
    public int SortMode { get; set; }

    /// <summary>多欄清單標題排序鍵（空字串代表使用傳統 SortMode）。</summary>
    public string SortColumn { get; set; } = "";

    public bool SortDescending { get; set; }

    /// <summary>保持輸入順序不重排（AI 找相似／文字搜音預設由相似度高到低）。</summary>
    public bool PreserveOrder { get; set; }

    /// <summary>有文字搜尋條件時是否依命中程度優先排序。</summary>
    public bool RelevanceSort { get; set; }

    /// <summary>查询从有变无、或反之，用来决定要不要切回普通视图。</summary>
    public bool HasQuery => !Query.IsEmpty;

    public void SetText(string? text)
    {
        Text = text ?? "";
        Query = SearchQuery.Parse(Text);
    }

    /// <summary>对一个群组做"收藏 → 筛选 → 排序"，返回新列表。</summary>
    public List<AssetItem> Apply(IEnumerable<AssetItem> source)
    {
        IEnumerable<AssetItem> src = source;

        if (FavoritesOnly) src = src.Where(a => a.IsFavorite);
        if (!Query.IsEmpty) src = Query.Filter(src as IReadOnlyList<AssetItem> ?? src.ToList());

        if (PreserveOrder) return src.ToList();

        bool useRel = RelevanceSort && Query.HasTextTerms;
        Func<AssetItem, int> scoreOf = useRel
            ? Query.ScoreLookup(src as IReadOnlyList<AssetItem> ?? src.ToList())
            : static _ => 0;

        if (!string.IsNullOrEmpty(SortColumn))
        {
            if (useRel)
            {
                var rel = src.OrderByDescending(scoreOf);
                src = SortColumn.ToLowerInvariant() switch
                {
                    "name" => SortDescending ? rel.ThenByDescending(a => a, NameOrder.Instance) : rel.ThenBy(a => a, NameOrder.Instance),
                    "folder" => (SortDescending ? rel.ThenByDescending(a => a.FolderPathText, StringComparer.OrdinalIgnoreCase) : rel.ThenBy(a => a.FolderPathText, StringComparer.OrdinalIgnoreCase)).ThenBy(a => a, NameOrder.Instance),
                    "duration" => (SortDescending ? rel.ThenByDescending(a => a.DurationMs) : rel.ThenBy(a => a.DurationMs)).ThenBy(a => a, NameOrder.Instance),
                    "channels" => (SortDescending ? rel.ThenByDescending(a => a.Channels) : rel.ThenBy(a => a.Channels)).ThenBy(a => a, NameOrder.Instance),
                    "bits" => (SortDescending ? rel.ThenByDescending(a => a.Bits) : rel.ThenBy(a => a.Bits)).ThenBy(a => a, NameOrder.Instance),
                    "samplerate" => (SortDescending ? rel.ThenByDescending(a => a.SampleRate) : rel.ThenBy(a => a.SampleRate)).ThenBy(a => a, NameOrder.Instance),
                    "format" => (SortDescending ? rel.ThenByDescending(a => a.ExtText, StringComparer.OrdinalIgnoreCase) : rel.ThenBy(a => a.ExtText, StringComparer.OrdinalIgnoreCase)).ThenBy(a => a, NameOrder.Instance),
                    "ucs" => (SortDescending ? rel.ThenByDescending(a => a.UcsDisplayText, StringComparer.OrdinalIgnoreCase) : rel.ThenBy(a => a.UcsDisplayText, StringComparer.OrdinalIgnoreCase)).ThenBy(a => a, NameOrder.Instance),
                    "description" => (SortDescending ? rel.ThenByDescending(a => a.Description, StringComparer.CurrentCultureIgnoreCase) : rel.ThenBy(a => a.Description, StringComparer.CurrentCultureIgnoreCase)).ThenBy(a => a, NameOrder.Instance),
                    "rating" => (SortDescending ? rel.ThenByDescending(a => a.Rating) : rel.ThenBy(a => a.Rating)).ThenBy(a => a, NameOrder.Instance),
                    "size" => (SortDescending ? rel.ThenByDescending(a => a.SizeBytes) : rel.ThenBy(a => a.SizeBytes)).ThenBy(a => a, NameOrder.Instance),
                    _ => SortDescending ? rel.ThenByDescending(a => a, NameOrder.Instance) : rel.ThenBy(a => a, NameOrder.Instance),
                };
                return src.ToList();
            }

            src = SortColumn.ToLowerInvariant() switch
            {
                "name" => SortDescending
                    ? src.OrderByDescending(a => a, NameOrder.Instance)
                    : src.OrderBy(a => a, NameOrder.Instance),
                "folder" => (SortDescending
                    ? src.OrderByDescending(a => a.FolderPathText, StringComparer.OrdinalIgnoreCase)
                    : src.OrderBy(a => a.FolderPathText, StringComparer.OrdinalIgnoreCase))
                    .ThenBy(a => a, NameOrder.Instance),
                "duration" => (SortDescending
                    ? src.OrderByDescending(a => a.DurationMs)
                    : src.OrderBy(a => a.DurationMs))
                    .ThenBy(a => a, NameOrder.Instance),
                "channels" => (SortDescending
                    ? src.OrderByDescending(a => a.Channels)
                    : src.OrderBy(a => a.Channels))
                    .ThenBy(a => a, NameOrder.Instance),
                "bits" => (SortDescending
                    ? src.OrderByDescending(a => a.Bits)
                    : src.OrderBy(a => a.Bits))
                    .ThenBy(a => a, NameOrder.Instance),
                "samplerate" => (SortDescending
                    ? src.OrderByDescending(a => a.SampleRate)
                    : src.OrderBy(a => a.SampleRate))
                    .ThenBy(a => a, NameOrder.Instance),
                "format" => (SortDescending
                    ? src.OrderByDescending(a => a.ExtText, StringComparer.OrdinalIgnoreCase)
                    : src.OrderBy(a => a.ExtText, StringComparer.OrdinalIgnoreCase))
                    .ThenBy(a => a, NameOrder.Instance),
                "ucs" => (SortDescending
                    ? src.OrderByDescending(a => a.UcsDisplayText, StringComparer.OrdinalIgnoreCase)
                    : src.OrderBy(a => a.UcsDisplayText, StringComparer.OrdinalIgnoreCase))
                    .ThenBy(a => a, NameOrder.Instance),
                "description" => (SortDescending
                    ? src.OrderByDescending(a => a.Description, StringComparer.CurrentCultureIgnoreCase)
                    : src.OrderBy(a => a.Description, StringComparer.CurrentCultureIgnoreCase))
                    .ThenBy(a => a, NameOrder.Instance),
                "rating" => (SortDescending
                    ? src.OrderByDescending(a => a.Rating)
                    : src.OrderBy(a => a.Rating))
                    .ThenBy(a => a, NameOrder.Instance),
                "size" => (SortDescending
                    ? src.OrderByDescending(a => a.SizeBytes)
                    : src.OrderBy(a => a.SizeBytes))
                    .ThenBy(a => a, NameOrder.Instance),
                _ => SortDescending
                    ? src.OrderByDescending(a => a, NameOrder.Instance)
                    : src.OrderBy(a => a, NameOrder.Instance),
            };
            return src.ToList();
        }

        if (useRel)
        {
            var rel = src.OrderByDescending(scoreOf);
            src = SortMode switch
            {
                0 => SortDescending
                    ? rel.ThenByDescending(a => a, NameOrder.Instance)
                    : rel.ThenBy(a => a, NameOrder.Instance),
                1 => SortDescending
                    ? rel.ThenByDescending(a => a.DurationMs)
                    : rel.ThenBy(a => a.DurationMs),
                2 => SortDescending
                    ? rel.ThenByDescending(a => a.Rating)
                    : rel.ThenBy(a => a.Rating),
                _ => SortDescending
                    ? rel.ThenByDescending(a => a.FilePath, StringComparer.OrdinalIgnoreCase)
                    : rel.ThenBy(a => a.FilePath, StringComparer.OrdinalIgnoreCase)
            };
            return src.ToList();
        }

        src = SortMode switch
        {
            0 => SortDescending
                ? src.OrderByDescending(a => a, NameOrder.Instance)
                : src.OrderBy(a => a, NameOrder.Instance),
            1 => SortDescending
                ? src.OrderByDescending(a => a.DurationMs)
                : src.OrderBy(a => a.DurationMs),
            2 => SortDescending
                ? src.OrderByDescending(a => a.Rating)
                : src.OrderBy(a => a.Rating),
            _ => SortDescending
                ? src.OrderByDescending(a => a.FilePath, StringComparer.OrdinalIgnoreCase)
                : src.OrderBy(a => a.FilePath, StringComparer.OrdinalIgnoreCase)
        };

        return src.ToList();
    }

    /// <summary>状态栏文案：`12 个结果 · "拔刀" · 4 星以上`。</summary>
    public string Describe(int count)
    {
        var tail = Query.Describe();
        var star = FavoritesOnly ? "只看收藏" : "";
        var extra = string.Join(" · ", new[] { star }.Where(s => s.Length > 0));
        return $"{count} 个结果" + (tail.Length > 0 ? $" · “{tail}”" : "") + (extra.Length > 0 ? " · " + extra : "");
    }

    /// <summary>
    /// 「名称」排序的比较器（v1.0.4 修）：
    /// 名字开头**真表示顺序**的序号先按数值排（`007` &lt; `198`、`一-` &lt; `二-`、`十二-` 在 `二-` 之后），
    /// 不是序号的（`一个男人拔刀`、`一群人哄然大笑`）按普通文字排；没有序号的排在有序号的后面。
    /// 以前只比剥掉编号后的描述文字，所以卡片上写着 198、197、194 却按中文笔画排。
    /// </summary>
    private sealed class NameOrder : IComparer<AssetItem>
    {
        public static readonly NameOrder Instance = new();

        public int Compare(AssetItem? x, AssetItem? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;

            int? sx = SequenceOf(x), sy = SequenceOf(y);
            if (sx.HasValue && sy.HasValue)
            {
                int c = sx.Value.CompareTo(sy.Value);
                if (c != 0) return c;
            }
            else if (sx.HasValue != sy.HasValue)
            {
                return sx.HasValue ? -1 : 1;      // 带序号的排前面
            }

            int d = SoundVault.App.Services.NaturalComparer.Instance.Compare(x.DisplayName, y.DisplayName);
            if (d != 0) return d;

            return string.Compare(x.FilePath, y.FilePath, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 取这一条的序号：
        /// ① 文件名是 `198_xxx` 这种（编号 + 分隔符，正则已经卡死要求分隔符）→ 用文件编号；
        /// ② 否则看名字开头的**中文数字 + 分隔符**（`一-刀剑动作`）；
        /// ③ 都没有 → 不是序号，按文字排。
        /// </summary>
        private static int? SequenceOf(AssetItem a)
        {
            if (a.Index.Length > 0 && int.TryParse(a.Index, out var n)) return n;
            return SoundVault.App.Services.NaturalComparer.ChineseNumberPrefix(a.DisplayName);
        }
    }
}
