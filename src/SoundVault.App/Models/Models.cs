using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using SoundVault.App.Controls;

namespace SoundVault.App.Models;

public sealed class FolderItem : INotifyPropertyChanged
{
    public string Name { get; set; } = "";
    public string Path { get; init; } = "";
    public bool IsLibrary { get; init; }
    /// <summary>目錄區最頂端的虛擬「全部音檔」項目（非實體資料夾／庫）。</summary>
    public bool IsAllFiles { get; init; }
    private System.Windows.Media.Brush? _thumbBrush;
    /// <summary>左栏圆点与中间文件夹卡片共用的颜色（v1.0.4.2 改成可写，改色时左右一起变）。</summary>
    public System.Windows.Media.Brush? ThumbBrush
    {
        get => _thumbBrush;
        set
        {
            _thumbBrush = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThumbBrush)));
        }
    }

    private System.Windows.Media.Brush _sidebarDotBrush = System.Windows.Media.Brushes.Transparent;
    /// <summary>左欄資料夾名前方的顏色圓點（預設透明＝不標記顏色，僅在手動設色時顯示）。</summary>
    public System.Windows.Media.Brush SidebarDotBrush
    {
        get => _sidebarDotBrush;
        set
        {
            _sidebarDotBrush = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SidebarDotBrush)));
        }
    }

    // ── 树结构（左栏按层级展开/收起，右栏逐层下钻）────────────
    public FolderItem? Parent { get; set; }
    public List<FolderItem> Children { get; } = new();
    public int Depth { get; set; }

    /// <summary>子文件夹是否已经枚举过（懒加载，避免一次把整棵树铺开）。</summary>
    public bool ChildrenLoaded { get; set; }

    /// <summary>有没有子文件夹 —— 决定左栏那一行前面要不要画三角。</summary>
    private bool _hasChildren;
    public bool HasChildren
    {
        get => _hasChildren;
        set
        {
            if (_hasChildren == value) return;
            _hasChildren = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasChildren)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChevronGlyph)));
        }
    }

    private bool _isExpanded;          // 默认收起；库节点和"刚进去的文件夹"由代码展开
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChevronGlyph)));
        }
    }

    /// <summary>Segoe MDL2：▾ 展开 / ▸ 收起。</summary>
    public string ChevronGlyph => HasChildren ? (IsExpanded ? "\uE70D" : "\uE76C") : "";

    /// <summary>將指定根節點及其所有已載入後代節點全部收起，回傳實際收起的節點數。</summary>
    public static int CollapseSubtree(FolderItem? root)
    {
        if (root is null) return 0;
        int collapsed = 0;
        var stack = new Stack<FolderItem>();
        var seen = new HashSet<FolderItem>(ReferenceEqualityComparer.Instance);
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!seen.Add(node)) continue;
            if (node.IsExpanded)
            {
                node.IsExpanded = false;
                collapsed++;
            }
            foreach (var child in node.Children)
                stack.Push(child);
        }
        return collapsed;
    }

    /// <summary>左栏缩进：库节点不缩进，每深一层多 16px（一级 16 / 二级 32 / 三级 48）。</summary>
    public System.Windows.Thickness IndentMargin => new(Depth * 16, 0, 0, 0);

    private int _fileCount;
    /// <summary>索引建完后会在原地更新，所以是可变的。</summary>
    public int FileCount
    {
        get => _fileCount;
        set
        {
            if (_fileCount == value) return;
            _fileCount = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FileCount)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CountText)));
        }
    }

    private bool _hasSearchHit;
    /// <summary>此資料夾（或其子孫資料夾）是否包含目前搜尋結果的音檔。</summary>
    public bool HasSearchHit
    {
        get => _hasSearchHit;
        set
        {
            if (_hasSearchHit == value) return;
            _hasSearchHit = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasSearchHit)));
        }
    }

    public string CountText => FileCount > 0 ? FileCount.ToString("N0") : "";

    /// <summary>文件夹卡片上的第二行文字（空文件夹不能只显示" 个音效"）。</summary>
    public string CardCountText => FileCount > 0 ? $"{FileCount:N0} {Services.Lang.T("个音效")}" : Services.Lang.T("空文件夹");

    // 无障碍 / 自动化验收时 UIA 显示的就是这个名字
    public override string ToString() => Name;

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class AssetItem : INotifyPropertyChanged
{
    private static readonly ConcurrentDictionary<string, string> ShortStringPool = new(StringComparer.Ordinal);
    private const int ShortStringPoolMax = 4096;

    /// <summary>對高重複短字串（副檔名、UCS 分類、估算調性）做有限容量池化，降低 43 萬筆常駐記憶體。</summary>
    public static string InternShort(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (ShortStringPool.TryGetValue(value, out var existing)) return existing;
        if (ShortStringPool.Count >= ShortStringPoolMax) return value;
        return ShortStringPool.GetOrAdd(value, value);
    }

    public string Index { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string FileName { get; init; } = "";
    public string FilePath { get; set; } = "";

    private string? _metaOverride;

    /// <summary>副标题那行字（时长/规格；未覆寫時直接共用 MetaBase，避免雙份字串配置）。</summary>
    public string Meta
    {
        get => _metaOverride ?? MetaBase;
        set
        {
            string next = value ?? "";
            string? stored = string.Equals(next, MetaBase, StringComparison.Ordinal) ? null : next;
            if (_metaOverride == stored) return;
            _metaOverride = stored;
            OnPropertyChanged();
        }
    }

    /// <summary>不含 UCS 标签的原始副标题（v1.0.4.3）。</summary>
    public string MetaBase { get; init; } = "";

    private string _ucsCat = "";
    /// <summary>识别/手填出来的 UCS 一级（没有就是空的）。</summary>
    public string UcsCat { get => _ucsCat; set => _ucsCat = InternShort(value); }

    private string _ucsSub = "";
    /// <summary>识别/手填出来的 UCS 二级。</summary>
    public string UcsSub { get => _ucsSub; set => _ucsSub = InternShort(value); }

    private string _ucsBadgeText = "";

    /// <summary>卡片第二行显示的 UCS 标签（空 = 不显示这一行）。</summary>
    public string UcsBadgeText
    {
        get => _ucsBadgeText;
        set
        {
            if (_ucsBadgeText == value) return;
            _ucsBadgeText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasUcsBadgeText));
        }
    }

    public bool HasUcsBadgeText => _ucsBadgeText.Length > 0;

    /// <summary>列表视图右侧的时长，像声仓那样写成 0:02 / 1:30。</summary>
    public string LengthText
    {
        get
        {
            if (DurationMs <= 0) return "";
            var t = TimeSpan.FromMilliseconds(DurationMs);
            return t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}:{t.Seconds:00}" : $"{t.Seconds}.{t.Milliseconds / 100:0}s";
        }
    }

    /// <summary>列表视图右侧的格式，大写不带点。</summary>
    public string ExtText => string.IsNullOrEmpty(Extension) ? "" : Extension.TrimStart('.').ToUpperInvariant();
    public double DurationMs { get; init; }
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public int Bits { get; init; }
    public long SizeBytes { get; init; }
    public string Extension { get; init; } = "";
    public bool IsMissing { get; init; }               // 磁盘上找不到这个文件

    // ── 多欄列表顯示屬性 ───────────────────────────────────────
    public string FolderPathText => string.IsNullOrEmpty(FilePath)
        ? ""
        : (System.IO.Path.GetDirectoryName(FilePath) ?? "");

    public string DurationTableText
    {
        get
        {
            if (DurationMs <= 0) return "";
            var t = TimeSpan.FromMilliseconds(DurationMs);
            return $"{(int)t.TotalMinutes:00}:{t.Seconds:00}.{t.Milliseconds / 100:0}";
        }
    }

    public string ChannelsText => Channels > 0 ? Channels.ToString() : "";
    public string BitsText => Bits > 0 ? Bits.ToString() : "";
    public string SampleRateText => SampleRate > 0 ? SampleRate.ToString("N0") : "";

    public string UcsDisplayText =>
        string.IsNullOrEmpty(UcsCat) || string.Equals(UcsCat, "UNCATEGORIZED", StringComparison.OrdinalIgnoreCase)
            ? ""
            : (string.IsNullOrEmpty(UcsSub) ? UcsCat : $"{UcsCat}/{UcsSub}");

    public string TagsText => _tags is { Count: > 0 } ? string.Join(" ", _tags.Select(t => "#" + t)) : "";

    public string SizeText
    {
        get
        {
            if (SizeBytes <= 0) return "";
            if (SizeBytes < 1024) return $"{SizeBytes} B";
            if (SizeBytes < 1024 * 1024) return $"{SizeBytes / 1024.0:0.#} KB";
            if (SizeBytes < 1024L * 1024 * 1024) return $"{SizeBytes / (1024.0 * 1024.0):0.#} MB";
            return $"{SizeBytes / (1024.0 * 1024.0 * 1024.0):0.##} GB";
        }
    }

    private string _description = "";
    /// <summary>描述欄文字（優先使用者手填，其次內嵌 Metadata）。</summary>
    public string Description
    {
        get => _description;
        set
        {
            var next = value ?? "";
            if (_description == next) return;
            _description = next;
            _simpDesc = null;
            OnPropertyChanged();
        }
    }

    public bool MetaDescLoaded { get; set; }

    private string _estKey = "";
    public double? Lufs { get; set; }
    public double? PeakDb { get; set; }
    public string EstKey { get => _estKey; set => _estKey = InternShort(value); }
    public double? StereoWidth { get; set; }
    public int AcousticVer { get; set; }
    public bool HasAcoustic => AcousticVer > 0 && Lufs.HasValue;

    public void NotifyUcsChanged() => OnPropertyChanged(nameof(UcsDisplayText));
    private bool _relatedHint;

    /// <summary>这条是「可能相关」（按概念/相似度猜的），不是精确命中。</summary>
    public bool IsRelatedHint
    {
        get => _relatedHint;
        set
        {
            if (_relatedHint == value) return;
            _relatedHint = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CardOpacity));
            OnPropertyChanged(nameof(RelatedBadge));
            OnPropertyChanged(nameof(HasRelatedBadge));
        }
    }

    public string RelatedBadge => _relatedHint ? Services.Lang.T("可能相关") : "";
    public bool HasRelatedBadge => _relatedHint;

    private sealed class AiHitData
    {
        public string TagText = "";
        public double? ClipStartSec;
        public double? ClipEndSec;
        public bool Consensus;
        public string RelPathText = "";
        public string BestClipText = "";
        public string ScoreText = "";
        public string VecScoreText = "";
        public string KwBoostText = "";
    }

    private AiHitData? _ai;

    /// <summary>AI 檢索命中的變體時間點與雙模共識標記（按需配置，一般視圖 0 額外記憶體）。</summary>
    public string AiTagText
    {
        get => _ai?.TagText ?? "";
        set
        {
            string next = value ?? "";
            if (_ai is null && next.Length == 0) return;
            var ai = _ai ??= new AiHitData();
            if (ai.TagText == next) return;
            ai.TagText = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasAiTagText));
        }
    }

    public bool HasAiTagText => (_ai?.TagText.Length ?? 0) > 0;
    public double? AiClipStartSec
    {
        get => _ai?.ClipStartSec;
        set { if (_ai is null && value is null) return; (_ai ??= new AiHitData()).ClipStartSec = value; }
    }
    public double? AiClipEndSec
    {
        get => _ai?.ClipEndSec;
        set { if (_ai is null && value is null) return; (_ai ??= new AiHitData()).ClipEndSec = value; }
    }
    public bool AiConsensus
    {
        get => _ai?.Consensus ?? false;
        set { if (_ai is null && !value) return; (_ai ??= new AiHitData()).Consensus = value; }
    }

    // 雙欄長方形卡片顯示明細
    public string AiRelPathText
    {
        get => _ai?.RelPathText ?? "";
        set { if (_ai is null && string.IsNullOrEmpty(value)) return; (_ai ??= new AiHitData()).RelPathText = value ?? ""; }
    }
    public string AiBestClipText
    {
        get => _ai?.BestClipText ?? "";
        set { if (_ai is null && string.IsNullOrEmpty(value)) return; (_ai ??= new AiHitData()).BestClipText = value ?? ""; }
    }
    public bool HasAiBestClipText => (_ai?.BestClipText.Length ?? 0) > 0;
    public string AiScoreText
    {
        get => _ai?.ScoreText ?? "";
        set { if (_ai is null && string.IsNullOrEmpty(value)) return; (_ai ??= new AiHitData()).ScoreText = value ?? ""; }
    }
    public string AiVecScoreText
    {
        get => _ai?.VecScoreText ?? "";
        set { if (_ai is null && string.IsNullOrEmpty(value)) return; (_ai ??= new AiHitData()).VecScoreText = value ?? ""; }
    }
    public string AiKwBoostText
    {
        get => _ai?.KwBoostText ?? "";
        set { if (_ai is null && string.IsNullOrEmpty(value)) return; (_ai ??= new AiHitData()).KwBoostText = value ?? ""; }
    }
    public bool HasAiKwBoostText => (_ai?.KwBoostText.Length ?? 0) > 0;

    public double CardOpacity => IsMissing ? 0.45 : (_relatedHint ? 0.62 : 1.0);
    public string MissingBadge => IsMissing ? Services.Lang.T("文件丢失") : "";
    public string ToolTipText => FilePath;

    private WaveData? _wave;
    private byte[]? _peaks;

    /// <summary>所屬整庫共用清單的版本標記（0＝獨立建立的卡片）。</summary>
    internal int CacheStamp { get; set; }

    /// <summary>是否已向索引库查询过波形（避免数据库本身尚无波形的条目反复触发按需查询）。</summary>
    internal bool PeaksChecked { get; set; }

    /// <summary>索引库里存的量化峰值（0–255）。</summary>
    public byte[]? PeaksBytes
    {
        get => _peaks;
        set
        {
            _peaks = value;
            if (value is not null) PeaksChecked = true;
            _wave = null;
            OnPropertyChanged(nameof(Wave));
        }
    }

    /// <summary>波形数据。第一次被界面读到时才从量化峰值解码，避免上千个对象一次全建。</summary>
    public WaveData? Wave
    {
        get
        {
            if (_wave is null && _peaks is { Length: > 0 })
                _wave = new WaveData(SoundVault.App.Audio.WavReader.QuantizedToFloats(_peaks));
            return _wave;
        }
        set { if (!ReferenceEquals(_wave, value)) { _wave = value; OnPropertyChanged(); } }
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
    }

    private bool _isPlaying;
    public bool IsPlaying
    {
        get => _isPlaying;
        set { if (_isPlaying != value) { _isPlaying = value; OnPropertyChanged(); } }
    }

    private double _playhead = -1;
    /// <summary>播放头在文件时间轴上的位置（0..1），小于 0 表示不显示。</summary>
    public double Playhead
    {
        get => _playhead;
        set { if (Math.Abs(_playhead - value) > 0.0005) { _playhead = value; OnPropertyChanged(); } }
    }

    private double _cursorPos = -1;
    /// <summary>鼠标在波形上的位置（0..1），用于画 hover 游标线；小于 0 不显示。</summary>
    public double CursorPos
    {
        get => _cursorPos;
        set { if (Math.Abs(_cursorPos - value) > 0.0008) { _cursorPos = value; OnPropertyChanged(); } }
    }

    private bool _isPinned;
    /// <summary>是否被"固定播放"（双击切换），此时鼠标移开也不停。</summary>
    public bool IsPinned
    {
        get => _isPinned;
        set { if (_isPinned != value) { _isPinned = value; OnPropertyChanged(); } }
    }

    private int _rating;
    public int Rating
    {
        get => _rating;
        set
        {
            if (_rating == value) return;
            _rating = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Flags));
            // 卡片上的 5 颗星逐颗判断"亮不亮"
            OnPropertyChanged(nameof(Star1));
            OnPropertyChanged(nameof(Star2));
            OnPropertyChanged(nameof(Star3));
            OnPropertyChanged(nameof(Star4));
            OnPropertyChanged(nameof(Star5));
        }
    }

    public bool Star1 => _rating >= 1;
    public bool Star2 => _rating >= 2;
    public bool Star3 => _rating >= 3;
    public bool Star4 => _rating >= 4;
    public bool Star5 => _rating >= 5;

    private bool _favorite;
    public bool IsFavorite
    {
        get => _favorite;
        set
        {
            if (_favorite == value) return;
            _favorite = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Flags));
            OnPropertyChanged(nameof(HeartGlyph));
        }
    }

    // ── 拼音检索（首次用到才算，算完缓存）──────────────────────
    private string? _pyInitials;
    private string? _pyFull;

    private string? _simpName, _simpFile, _simpDesc;
    /// <summary>名字的简体版本（库里是繁体时，简体查询也能命中）。</summary>
    public string SimpName => _simpName ??= Services.TradSimp.ToSimp(DisplayName);
    public string SimpFile => _simpFile ??= Services.TradSimp.ToSimp(FileName);
    public string SimpDescription => _simpDesc ??= string.IsNullOrEmpty(_description) ? "" : Services.TradSimp.ToSimp(_description);

    public string PinyinInitials => _pyInitials ??= Services.PinyinSearch.Initials(DisplayName);
    public string PinyinFull => _pyFull ??= Services.PinyinSearch.Full(DisplayName);

    /// <summary>卡片右上角的爱心：实心 = 已收藏（Segoe MDL2）。</summary>
    public string HeartGlyph => IsFavorite ? "\uEB52" : "\uEB51";

    /// <summary>卡片上的星星（收藏已经用爱心单独表示了）。</summary>
    public string Flags => Rating > 0 ? new string('★', Rating) : "";

    // ── 标签（存在 index.db，按绝对路径关联；無標籤保持 null 省下數十萬個空 List）──────
    private List<string>? _tags;

    public IReadOnlyList<string> Tags => (IReadOnlyList<string>?)_tags ?? Array.Empty<string>();
    public bool HasTags => _tags is { Count: > 0 };
    public string TagLine => _tags is { Count: > 0 } ? string.Join("  ", _tags.Select(t => "#" + t)) : "";

    /// <summary>卡上那行字：没标签时显示「＋ 标签」提示这里可以直接点。</summary>
    public string TagDisplay => _tags is { Count: > 0 } ? TagLine : Services.Lang.T("＋ 标签");

    public void SetTags(IEnumerable<string> tags)
    {
        var list = tags as List<string> ?? tags.ToList();
        _tags = list.Count > 0 ? list : null;
        OnPropertyChanged(nameof(Tags));
        OnPropertyChanged(nameof(HasTags));
        OnPropertyChanged(nameof(TagLine));
        OnPropertyChanged(nameof(TagDisplay));
        OnPropertyChanged(nameof(TagsText));
    }

    // 无障碍 / 自动化验收时 UIA 显示的就是这个名字
    public override string ToString() => DisplayName;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed record SmartFolder(int Id, string Name, string Query)
{
    public override string ToString() => Name;
}

public sealed record TagRow(string Name, int Count)
{
    public string Label => "#" + Name;
    public string CountText => Count.ToString("N0");
    public override string ToString() => Label;
}

public sealed class LibraryItem
{
    public string Name { get; set; } = "";
    public string RootPath { get; init; } = "";
    public List<FolderItem> Folders { get; } = new();
    public int TotalFiles { get; set; }

    /// <summary>左栏树的根节点（就是库本身）。</summary>
    public FolderItem? Root { get; set; }
}
/// <summary>侧栏「群组」里的一行（群組或放入群組的資料夾／子資料夾）。</summary>
public sealed class CollectionItem : INotifyPropertyChanged
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public int Count { get; init; }

    /// <summary>群组里「整文件夹」的个数（v1.0.4）；0 时不显示。</summary>
    public int Folders { get; init; }

    public string CountText => Count > 0 ? Count.ToString("N0") : "";   // v1.0.4：只显示音效总数

    /// <summary>侧栏那一点颜色（v1.0.4：群组可以自己配色；空颜色时用主题主色）。</summary>
    public System.Windows.Media.Brush DotBrush { get; init; } = System.Windows.Media.Brushes.Gray;

    /// <summary>資料夾圖示畫刷（設過顏色時套用標記色，未設色維持 TextTertiary）。</summary>
    public System.Windows.Media.Brush FolderIconBrush { get; init; } = System.Windows.Media.Brushes.Gray;

    private int _dropHint;
    /// <summary>拖曳放置提示：0=無、1=上插入線、2=移入高亮、3=下插入線。</summary>
    public int DropHint
    {
        get => _dropHint;
        set
        {
            if (_dropHint == value) return;
            _dropHint = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DropHint)));
        }
    }

    /// <summary>区分群组与资料夹（子资料夹亦为 true）、完整资料夹路径与展开控制键。</summary>
    public bool IsFolder { get; init; }
    public bool IsSubFolder { get; init; }
    public string FolderPath { get; init; } = "";
    public string ExpandKey { get; init; } = "";
    public string ParentExpandKey { get; init; } = "";
    public bool CanExpand { get; init; }
    public bool IsExpanded { get; set; }

    private bool _hasSearchHit;
    /// <summary>此群組或資料夾是否包含目前搜尋結果的音檔。</summary>
    public bool HasSearchHit
    {
        get => _hasSearchHit;
        set
        {
            if (_hasSearchHit == value) return;
            _hasSearchHit = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasSearchHit)));
        }
    }

    /// <summary>层级缩进、展开三角、层级数（v1.0.4：群组支持子群组，行样式和目录一致）。</summary>
    public System.Windows.Thickness IndentMargin { get; init; }
    public string ChevronGlyph => CanExpand ? (IsExpanded ? "\uE70D" : "\uE76C") : "";
    public int Level { get; init; }

    public override string ToString() => Name;

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// 群組內音檔路徑的純記憶體目錄索引：一次建立「目錄 → 直接成員／直接子目錄／含子樹總數」，
/// 讓群組資料夾展開與右側切換完全免除磁碟列舉 I/O。
/// </summary>
public sealed class CollectionDirIndex
{
    private readonly Dictionary<string, List<string>> _directFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _childDirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _totalCounts = new(StringComparer.OrdinalIgnoreCase);

    public int TotalUniqueFiles { get; }

    public CollectionDirIndex(IEnumerable<string> paths, IComparer<string>? nameComparer = null)
    {
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenChild = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw) || !unique.Add(raw)) continue;

            var dir = NormalizeDir(System.IO.Path.GetDirectoryName(raw));
            if (string.IsNullOrEmpty(dir)) continue;

            if (!_directFiles.TryGetValue(dir, out var files))
                _directFiles[dir] = files = new List<string>();
            files.Add(raw);

            var cur = dir;
            while (!string.IsNullOrEmpty(cur))
            {
                _totalCounts[cur] = _totalCounts.TryGetValue(cur, out int c) ? c + 1 : 1;

                int cut = cur.LastIndexOf('\\');
                if (cut < 0 || (cut == 2 && cur.Length == 3 && cur[1] == ':')) break;

                var parent = (cut == 2 && cur.Length > 3 && cur[1] == ':') ? cur[..3] : cur[..cut];
                if (!seenChild.TryGetValue(parent, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    seenChild[parent] = set;
                    _childDirs[parent] = new List<string>();
                }
                if (set.Add(cur)) _childDirs[parent].Add(cur);

                cur = parent;
            }
        }

        TotalUniqueFiles = unique.Count;
        var cmp = nameComparer ?? StringComparer.OrdinalIgnoreCase;
        foreach (var list in _childDirs.Values)
        {
            if (list.Count > 1)
                list.Sort((a, b) => cmp.Compare(System.IO.Path.GetFileName(a), System.IO.Path.GetFileName(b)));
        }
    }

    public static string NormalizeDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return "";
        return dir.Length > 3 ? dir.TrimEnd('\\', '/') : dir;
    }

    public int TotalCount(string? dir)
    {
        var norm = NormalizeDir(dir);
        return norm.Length > 0 && _totalCounts.TryGetValue(norm, out int c) ? c : 0;
    }

    public bool HasSubDirs(string? dir)
    {
        var norm = NormalizeDir(dir);
        return norm.Length > 0 && _childDirs.TryGetValue(norm, out var list) && list.Count > 0;
    }

    public IReadOnlyList<string> DirectSubDirs(string? dir)
    {
        var norm = NormalizeDir(dir);
        return norm.Length > 0 && _childDirs.TryGetValue(norm, out var list) ? list : Array.Empty<string>();
    }

    public IReadOnlyList<string> DirectFiles(string? dir)
    {
        var norm = NormalizeDir(dir);
        return norm.Length > 0 && _directFiles.TryGetValue(norm, out var list) ? list : Array.Empty<string>();
    }
}
/// <summary>用户自建的收藏夹（v1.0.4）：一个名字 + 收藏的资料夹与音效路径，可以建很多个。</summary>
public sealed class FavFolder
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string Color { get; set; } = "";
    public List<string> Folders { get; set; } = new();
    public List<string> Paths { get; set; } = new();
}

