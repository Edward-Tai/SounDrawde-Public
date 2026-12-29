using System.IO;
using System.Text.Json;
using SoundVault.App.Models;

namespace SoundVault.App.Services;

public sealed class UserAsset
{
    public int Rating { get; set; }
    public bool Favorite { get; set; }
}

/// <summary>用户数据：导入过的素材包、评分/收藏、主题。存 %LocalAppData%\SounDrawde\store.json</summary>
/// <summary>群组：手动把几个音效攒成一组（存绝对路径，跨文件夹/跨库都行）。</summary>
public sealed class Collection
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "新群组";
    public List<string> Paths { get; set; } = new();

    /// <summary>父群组 Id；空 = 顶层（v1.0.4：群组可以建子群组，像文件夹一样）。</summary>
    public string ParentId { get; set; } = "";

    /// <summary>侧栏上的标记色（#RRGGBB）；空 = 用主题主色（v1.0.4）。</summary>
    public string Color { get; set; } = "";

    /// <summary>整文件夹加入群组：存目录（含子文件夹）（v1.0.4）。</summary>
    public List<string> Folders { get; set; } = new();

    /// <summary>
    /// 被单独排除的音效（v1.0.4.2）：即使落在群组挂的文件夹里，也不在这个群组显示。
    /// 用于「整个文件夹进来，但其中某几条不想要」。
    /// </summary>
    public List<string> ExcludedPaths { get; set; } = new();
}

public sealed class Store
{
    public List<string> Libraries { get; set; } = new();
    public Dictionary<string, UserAsset> Assets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>库的显示名（路径 → 自定义名字）；没设就用文件夹名。</summary>
    public Dictionary<string, string> LibraryNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string Theme { get; set; } = "dark";
    public double Volume { get; set; } = 0.85;
    public bool Normalize { get; set; }
    public string? DeviceId { get; set; }
    /// <summary>主色（#RRGGBB）；空 = 用主题默认色。</summary>
    public string? Accent { get; set; }

    /// <summary>主色历史（最近用过的，最新在前）与手动收藏的颜色，外观页里点一下就能换回来。</summary>
    public List<string> AccentHistory { get; set; } = new();
    public List<string> AccentFavorites { get; set; } = new();
    /// <summary>面板玻璃强度 0–1（0.5 = 设计原值）。</summary>
    public double Glass { get; set; } = 0.5;
    /// <summary>手动群组。</summary>
    public List<Collection> Collections { get; set; } = new();
    /// <summary>每个文件最后一次播放的时间（UTC ticks），用于"最近播放"。</summary>
    public Dictionary<string, long> PlayedAt { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>每个文件最后一次被拖出去用掉的时间（UTC ticks）。</summary>
    /// <summary>显示名清洗规则（一行一条，匹配就剥掉最后一个短横线之后的那段）。</summary>
    public List<string> CleanupRules { get; set; } = new() { "版权", "素材" };
    /// <summary>是否已经看过新手引导。</summary>
    public bool Onboarded { get; set; }
    /// <summary>左栏宽度（像素）。</summary>


    public double SidebarWidth { get; set; } = 244;

    /// <summary>左栏是否收起（v1.0.4：Ctrl+B 或标题栏按钮切换，收起后记住）。</summary>
    public bool SidebarCollapsed { get; set; }

    /// <summary>主視窗寬度、高度、座標與最大化狀態。</summary>
    public double? WinWidth { get; set; }
    public double? WinHeight { get; set; }
    public double? WinLeft { get; set; }
    public double? WinTop { get; set; }
    public bool WinMaximized { get; set; }

    /// <summary>播放循環模式：Whole / Smart / Once。</summary>
    public string LoopMode { get; set; } = "Whole";

    /// <summary>工具列「深度」開關。</summary>
    public bool DeepMode { get; set; }

    /// <summary>工具列排序欄位（0 名稱 / 1 時長 / 2 評分 / 3 匯入順序）。</summary>
    public int SortMode { get; set; }

    /// <summary>搜尋結果是否依命中程度優先排序（預設開啟）。</summary>
    public bool SearchRelevanceSort { get; set; } = true;

    /// <summary>左栏停在哪一页：nav = 目录，groups = 群组（v1.0.4）。</summary>
    public string SidePane { get; set; } = "nav";

    /// <summary>左側欄頂部頁籤自訂順序（鍵：nav / groups / ucs / fav；跨機同步）。</summary>
    public List<string> SideTabOrder { get; set; } = new();

    /// <summary>右下角播放列膠囊自訂順序（鍵：spot / trim / similar / ai / device，不含最右「側欄」；跨機同步）。</summary>
    public List<string> PlayerPillOrder { get; set; } = new();

    /// <summary>文件夹（目录页里的子文件夹）各自的标记色，键=完整路径，值=#RRGGBB（v1.0.4.2）。</summary>
    public Dictionary<string, string> FolderColors { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>v1.0.4：用户自建的收藏夹列表。</summary>
    public List<FavFolder> FavFolders { get; set; } = new();

    /// <summary>直接放在收藏區頂層的磁碟資料夾路徑（不歸類於任何自建收藏夾）。</summary>
    public List<string> FavRootFolders { get; set; } = new();

    /// <summary>直接放在收藏區頂層的音檔路徑（不歸類於任何自建收藏夾）。</summary>
    public List<string> FavRootPaths { get; set; } = new();

    /// <summary>收藏區排序模式：custom = 自訂拖曳 / name = 名稱自然排序 / added = 加入時間。</summary>
    public string FavSortMode { get; set; } = "custom";

    /// <summary>收藏區排序是否為遞減。</summary>
    public bool FavSortDesc { get; set; }

    /// <summary>收藏項目加入時間（鍵：檔案／資料夾路徑，或自建收藏夾鍵 "folder:" + Id；值：UTC ticks）。</summary>
    public Dictionary<string, long> FavAddedAt { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>旧的"群组+文件夹条目"是否已经迁成子群组（只迁一次，防止层层套娃）。</summary>
    public bool GroupMigrated { get; set; }

    /// <summary>旧的"爱心收藏"是否已经迁到「我的收藏」（只迁一次）。</summary>
    public bool FavMigrated { get; set; }

    /// <summary>
    /// 群组里"文件夹挂进来"的成员是否已经展开成逐条文件（v1.0.4.3，只做一次）。
    /// 做一次就够：之后每条都是散件，用户删掉的那条不能再被扫描补回来。
    /// </summary>
    public bool FolderMembersExpanded { get; set; }

    /// <summary>标签分组的顺序（SuperTag 面板用；组里有没有标签都记着）。</summary>
    public List<string> TagGroups { get; set; } = new();

    /// <summary>标签面板顶部那排颜色（可加可删，重启后还在）。</summary>
    public List<string> TagPalette { get; set; } = new();

    /// <summary>中间顶部的浏览器式页签（v1.0.4）。</summary>
    public List<ViewTab> Tabs { get; set; } = new();

    /// <summary>当前页签下标（v1.0.4）。</summary>
    public int ActiveTab { get; set; }

    /// <summary>窗口置顶。</summary>

    public bool Topmost { get; set; }
    /// <summary>导出文件命名模板（占位符见 ExportNames）。</summary>

    public string ExportTemplate { get; set; } = "{n:00}_{name}";
    /// <summary>圆角倍率（1 = 设计原值，0 = 直角）。</summary>
    public double Radius { get; set; } = 1.0;
    /// <summary>膠囊立體樣式：flat / bevel / keycap / glass / tactile / metal（預設 bevel；跨機同步）。</summary>
    public string PillStyle { get; set; } = SurfaceTheme.DefaultPillStyle;
    /// <summary>Windows 11 云母（Mica）底板；系统不支持会自动退回。</summary>
    public bool Mica { get; set; }

    /// <summary>滚轮是否走平滑动画（关掉就是一步到位）。</summary>
    public bool ScrollAnim { get; set; } = true;

    /// <summary>滚动动画时长（毫秒）。100 = 快，140 = 标准，220 = 缓。</summary>
    public int ScrollAnimMs { get; set; } = 140;

    /// <summary>右侧详情栏的宽度（选中卡片时展开到这么宽）。</summary>
    public double DetailWidth { get; set; } = 320;
    /// <summary>下方播放區面板高度（像素，單機設定，不參與跨機同步）。</summary>
    public double PlayerHeight { get; set; } = 132;
    /// <summary>掃描／補波形的進度面板縮小到清單底部（單機設定，不參與跨機同步）。</summary>
    public bool ScanPillCompact { get; set; }

    /// <summary>右侧详情栏是否展开（用户点 × 收起后记住，下次不再自动弹）。</summary>
    public bool DetailVisible { get; set; } = true;

    /// <summary>右栏「详细信息」面板是否显示（v1.0.4）。</summary>
    public bool DetailShowInfo { get; set; } = true;

    /// <summary>右栏「标签」面板是否显示（v1.0.4）。</summary>
    public bool DetailShowTags { get; set; } = true;

    /// <summary>右栏当前停在哪一页：info / tags（v1.0.4）。</summary>
    public string DetailTab { get; set; } = "info";

    /// <summary>列表视图（true）还是卡片网格（false）。</summary>
    public bool ListView { get; set; }

    /// <summary>关窗后留在托盘。</summary>
    public bool TrayEnabled { get; set; }

    /// <summary>开机自启。</summary>
    public bool AutostartEnabled { get; set; }

    /// <summary>界面语言：auto / zh-Hans / zh-Hant / en。</summary>
    public string LangCode { get; set; } = "zh-Hant";

    /// <summary>列表视图里名称列的宽度（可拖动）。</summary>
    public double NameColWidth { get; set; } = 220;

    /// <summary>列表模式自訂欄位組態（順序／顯示／寬度／釘選）。</summary>
    public List<Models.ListColumnState>? ListColumns { get; set; }

    /// <summary>列表模式多欄標題列高度（20–56，預設 28）。</summary>
    public double ListHeaderHeight { get; set; } = 28;

    /// <summary>搜索框下面的常用词，最多 12 个。</summary>
    public List<string> QuickTerms { get; set; } = new() { "转场", "冲击", "脚步", "雨", "氛围", "钢琴", "中国风" };

    /// <summary>搜尋歷史（最新在前；單機狀態，不跨機同步）。</summary>
    public List<string> SearchHistory { get; set; } = new();

    /// <summary>每个排序键各自的升降方向（键在，值 true = 降序）。</summary>
    public Dictionary<string, bool> SortDirs { get; set; } = new();

    /// <summary>鼠标悬停是否自动试听（设置里可关）。</summary>
    public bool HoverPreview { get; set; } = true;

    /// <summary>選取音檔時（點擊或鍵盤瀏覽）是否自動播放（預設開啟）。</summary>
    public bool ClickAutoPlay { get; set; } = true;

    /// <summary>卡片/列表的副标题里挂一个 UCS 分类标签（v1.0.4.3，默认关）。</summary>
    public bool ShowUcsBadge { get; set; }

    /// <summary>界面整体缩放（0.9 / 1.0 / 1.1 / 1.25）。需求 4.16 第一步。</summary>
    public double UiScale { get; set; } = 1.0;

    /// <summary>中间列表视图的行高（紧凑 40 / 标准 46 / 宽松 56）。</summary>
    public double ListRowHeight { get; set; } = 46;

    /// <summary>左側欄行高（極緊 22 / 緊湊 26 / 標準 32 / 寬鬆 36）。</summary>
    public double SidebarRowHeight { get; set; } = 26;

    /// <summary>卡片高度基数（小 136 / 标准 156 / 大 180）；开了 UCS 标签会再加高。</summary>
    public double CardHeightBase { get; set; } = 156;

    /// <summary>界面字体族（需求 4.16 第三步）；空 = 用默认的微软雅黑 UI。</summary>
    public string UiFontFamily { get; set; } = "";

    /// <summary>清單／卡片檔名是否使用粗字體（預設不粗體）。</summary>
    public bool BoldFileName { get; set; } = false;

    /// <summary>变调是否锁定整半音（右栏音频处理的那个开关）。</summary>
    public bool ProcPitchInteger { get; set; }

    /// <summary>v1.0.4.3：自定义效果预设（名字 → EffectRecipe JSON）。</summary>
    public Dictionary<string, string> FxPresets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>v1.0.4.3：每条音效自己的效果链（路径 → {export,monitor} JSON）。</summary>
    public Dictionary<string, string> FxChains { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>旋钮拖动灵敏度（每像素占满量程的比例）。默认 0.0012。</summary>
    public double KnobSensitivity { get; set; } = 0.0012;

    /// <summary>试听时先渲染多少秒（效果台）。</summary>
    public double FxPreviewSeconds { get; set; } = 8;


    /// <summary>拖出到 DAW/剪辑软件时，是否把这条音效的导出链一起渲染进去。</summary>
    public bool DragAppliesExportChain { get; set; } = true;

    /// <summary>拖出或複製整檔時是否自動去除頭尾靜音（不修改原檔）。</summary>
    public bool AutoTrimSilence { get; set; }

    /// <summary>自動去頭尾靜音的偵測門檻（dBFS，預設 -50）。</summary>
    public double AutoTrimThresholdDb { get; set; } = -50.0;

    /// <summary>波形上是否顯示瞬態自動切點標記（偵測到 ≥2 個瞬態時顯示）。</summary>
    public bool ShowTransients { get; set; } = true;

    /// <summary>波形瞬態偵測靈敏度：0 = 低，1 = 中（預設），2 = 高。</summary>
    public int TransientSensitivity { get; set; } = 1;

    /// <summary>一鍵直投 DAW 目標："auto"（預設自動偵測）/ "reaper" / "cubase"。</summary>
    public string SpotTarget { get; set; } = "auto";

    /// <summary>REAPER 直投模式：0 = 插入目前選中軌（橫向接續），1 = 每檔新建音軌（垂直疊層）。</summary>
    public int ReaperSpotMode { get; set; } = 0;

    /// <summary>自訂 REAPER 資源目錄（留空自動偵測可攜版或 %APPDATA%\REAPER）。</summary>
    public string ReaperResourceDir { get; set; } = "";

    /// <summary>REAPER 直投完成後是否將 REAPER 視窗帶到前景（預設不搶焦點）。</summary>
    public bool SpotBringReaperToFront { get; set; } = false;

    /// <summary>Cubase / Nuendo「Import Audio File」快捷鍵（留空自動從 Key Commands.xml 偵測）。</summary>
    public string CubaseImportHotkey { get; set; } = "";

    /// <summary>是否自動按 Enter 確認 Cubase Import Options 彈窗（預設關）。</summary>
    public bool CubaseAutoConfirmImportDialog { get; set; } = false;

    /// <summary>Cubase 直投模式：0 = 插入目前選中軌，1 = 每檔新建音軌（單檔自動 Add Track → Audio）。</summary>
    public int CubaseSpotMode { get; set; } = 0;

    /// <summary>Cubase / Nuendo「AddTrack → Audio」快捷鍵（留空自動從 Key Commands.xml 偵測）。</summary>
    public string CubaseAddTrackHotkey { get; set; } = "";

    /// <summary>使用者自訂快捷鍵（僅記錄與預設不同的動作，大小寫不敏感）。</summary>
    public Dictionary<string, string[]> CustomShortcuts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>更新源地址（需求 4.7）：http(s) 的 JSON 地址，或本地文件路径。</summary>
    public string UpdateFeedUrl { get; set; } = "";

    /// <summary>啟動時檢查更新（僅本機，不同步）。</summary>
    public bool CheckUpdateOnStart { get; set; } = true;

    /// <summary>使用者略過的版本：啟動時不再提醒，手動檢查仍會顯示（僅本機，不同步）。</summary>
    public string SkippedUpdateVersion { get; set; } = "";

    /// <summary>重複音檔「智慧勾選」的保留規則（僅本機，不同步）。</summary>
    public KeepRules DuplicateKeepRules { get; set; } = new();

    /// <summary>LLM 翻译（需求 4.10 第二层）：供应商 + BaseURL + Key + 模型。</summary>
    public string LlmProviderId { get; set; } = "deepseek";
    public string LlmBaseUrl { get; set; } = "";
    public string LlmApiKey { get; set; } = "";
    public string LlmModel { get; set; } = "";
    public double LlmTemperature { get; set; } = 0.2;

    /// <summary>AI 檢索設定：隨聲淵自啟 / 預設找相似配方 / 預設排除人聲 / 埠號 / 引擎路徑。</summary>
    public bool AiAutoStart { get; set; } = true;
    public string AiSimilarMode { get; set; } = "balanced";
    public bool AiExcludeVo { get; set; } = true;
    /// <summary>AI 白話搜尋呈現模式："dual"（預設雙欄對照 CLAP2/GLAP）或 "fused"（雙模融合）。</summary>
    public string AiTextViewMode { get; set; } = "dual";
    public int AiPort { get; set; } = 17860;
    public string AiEngineDir { get; set; } = "";

    /// <summary>保留舊欄位以相容既有 settings.json。</summary>
    public string SemanticMode { get; set; } = "new";
    public string SemanticSpeed { get; set; } = "eco";

    /// <summary>跨機同步設定（純本機保存，絕不寫入同步檔）。</summary>
    public string SyncDir { get; set; } = "";
    public bool SyncAuto { get; set; } = true;
    public bool SyncOrganize { get; set; } = true;
    public bool SyncTags { get; set; } = true;
    public bool SyncPrefs { get; set; } = true;
    public long SyncOrganizeStamp { get; set; }
    public long SyncTagsStamp { get; set; }
    public long SyncPrefsStamp { get; set; }
    public string SyncOrganizeHash { get; set; } = "";
    public string SyncTagsHash { get; set; } = "";
    public string SyncPrefsHash { get; set; } = "";

    /// <summary>把 Store 里的 LLM 设置打包成服务用的小对象。</summary>
    public Services.LlmSettings ToLlmSettings() => new()
    {
        ProviderId = LlmProviderId,
        BaseUrl = LlmBaseUrl,
        ApiKey = LlmApiKey,
        Model = LlmModel,
        Temperature = LlmTemperature
    };

    /// <summary>分区字号倍率（需求 4.16 第二步）：左栏 / 卡片 / 列表 / 右栏。</summary>
    public double FontSideScale { get; set; } = 1.0;
    public double FontCardScale { get; set; } = 1.0;
    public double FontListScale { get; set; } = 1.0;
    public double FontDetailScale { get; set; } = 1.0;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string FilePath => AppPaths.StorePath;

    /// <summary>文件改名后把评分/收藏的键也跟着挪（不然用户数据就丢了）。</summary>
    public void RenameAsset(string oldPath, string newPath)
    {
        if (Assets.TryGetValue(oldPath, out var v))
        {
            Assets.Remove(oldPath);
            Assets[newPath] = v;
        }
        if (LibraryNames.Count > 0)
        {
            var keys = LibraryNames.Keys.Where(k => k.StartsWith(oldPath + "\\", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var k in keys)
            {
                var v2 = LibraryNames[k];
                LibraryNames.Remove(k);
                LibraryNames[newPath + k[oldPath.Length..]] = v2;
            }
        }
    }

    /// <summary>批次遷移評分、收藏、播放紀錄、效果鏈、群組、收藏夾與資料夾標記色（檔案／資料夾改名後呼叫）。</summary>
    public int MigratePaths(IReadOnlyDictionary<string, string>? fileMap, IReadOnlyDictionary<string, string>? dirMap = null)
    {
        if ((fileMap is null || fileMap.Count == 0) && (dirMap is null || dirMap.Count == 0))
            return 0;

        int changed = 0;
        changed += RenameMatcher.MigratePathDict(Assets, fileMap, dirMap);
        changed += RenameMatcher.MigratePathDict(PlayedAt, fileMap, dirMap);
        changed += RenameMatcher.MigratePathDict(FxChains, fileMap, dirMap);
        changed += RenameMatcher.MigratePathDict(FolderColors, null, dirMap);

        foreach (var c in Collections)
        {
            changed += RenameMatcher.MigratePathList(c.Paths, fileMap, dirMap);
            changed += RenameMatcher.MigratePathList(c.ExcludedPaths, fileMap, dirMap);
            changed += RenameMatcher.MigratePathList(c.Folders, null, dirMap);
        }

        foreach (var f in FavFolders)
        {
            changed += RenameMatcher.MigratePathList(f.Paths, fileMap, dirMap);
            changed += RenameMatcher.MigratePathList(f.Folders, null, dirMap);
        }

        changed += RenameMatcher.MigratePathList(FavRootPaths, fileMap, dirMap);
        changed += RenameMatcher.MigratePathList(FavRootFolders, null, dirMap);
        changed += RenameMatcher.MigratePathDict(FavAddedAt, fileMap, dirMap);

        if (changed > 0) Save();
        return changed;
    }

    /// <summary>
    /// 清理重複副本後，把副本名下的資料併到保留檔（副本路徑 → 保留檔路徑），不覆蓋保留檔原有的資料：
    /// 收藏與群組改指到保留檔、評分取較高、播放時間取較新、效果鏈以保留檔為準。
    /// 群組的排除清單不轉移，否則保留檔會從群組消失。不會自行存檔，由呼叫端決定。
    /// </summary>
    /// <returns>實際收到資料的保留檔。</returns>
    public HashSet<string> MergePaths(IReadOnlyDictionary<string, string> keepOf)
    {
        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (keepOf.Count == 0) return touched;

        void MergeDict<T>(Dictionary<string, T> dict, Func<T, T, T> pick)
        {
            foreach (var old in dict.Keys.Where(keepOf.ContainsKey).ToList())
            {
                string keep = keepOf[old];
                T val = dict[old];
                dict.Remove(old);
                dict[keep] = dict.TryGetValue(keep, out var cur) ? pick(cur, val) : val;
                touched.Add(keep);
            }
        }

        void MergeList(List<string> list)
        {
            var hits = list.Where(keepOf.ContainsKey).Select(p => keepOf[p]).ToList();
            if (hits.Count == 0) return;
            RenameMatcher.MigratePathList(list, keepOf, null);
            touched.UnionWith(hits);
        }

        MergeDict(Assets, (cur, old) => new UserAsset
        {
            Rating = Math.Max(cur.Rating, old.Rating),
            Favorite = cur.Favorite || old.Favorite
        });
        MergeDict(PlayedAt, Math.Max);
        MergeDict(FxChains, (cur, _) => cur);
        MergeDict(FavAddedAt, (cur, _) => cur);

        foreach (var c in Collections) MergeList(c.Paths);
        foreach (var f in FavFolders) MergeList(f.Paths);
        MergeList(FavRootPaths);
        MergeList(AccentFavorites);
        return touched;
    }

    /// <summary>记一笔播放/使用时间，并把表裁到 2000 条以内。</summary>
    public void Touch(string path)
    {
        var map = PlayedAt;
        map[path] = DateTime.UtcNow.Ticks;
        if (map.Count > 2000)
        {
            var keep = map.OrderByDescending(kv => kv.Value).Take(1500).ToList();
            map.Clear();
            foreach (var kv in keep) map[kv.Key] = kv.Value;
        }
    }

    /// <summary>讀取時檔案被占用（防毒、備份軟體）的重試間隔。</summary>
    private static readonly int[] LoadRetryMs = { 100, 200, 400 };

    /// <summary>這份設定存到哪裡；null = 預設位置（測試會指定暫存路徑）。</summary>
    private string? _path;
    private string TargetPath => _path ?? FilePath;

    /// <summary>原設定檔讀不出來、且尚未備份；備份成功前一律不寫檔，避免用空白設定蓋掉原檔。</summary>
    private bool _originalUnsaved;

    /// <summary>設定檔存在但讀取失敗，這次改用預設值。</summary>
    internal bool LoadFailed { get; private set; }

    /// <summary>讀取失敗時，原設定檔的備份位置；null = 尚未備份成功。</summary>
    internal string? FailedCopyPath { get; private set; }

    public static Store Load() => LoadFrom(FilePath);

    internal static Store LoadFrom(string path)
    {
        Exception? problem = null;
        for (int attempt = 0; File.Exists(path); attempt++)
        {
            try
            {
                var s = Parse(File.ReadAllText(path));
                s._path = path;
                s.UpgradeLegacyNames();
                return s;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < LoadRetryMs.Length)
            {
                Thread.Sleep(LoadRetryMs[attempt]);
            }
            catch (Exception ex)
            {
                problem = ex;       // 設定壞了不能攔住啟動，但原檔要先留下來
                break;
            }
        }

        var fresh = new Store { _path = path };
        if (problem is not null)
        {
            Log.Error("設定", "設定檔讀取失敗，這次改用預設值：" + path, problem);
            fresh.LoadFailed = true;
            fresh._originalUnsaved = true;
            fresh.KeepOriginalFile(path);
        }
        return fresh;
    }

    /// <summary>把讀不出來的原設定檔複製一份留存；已備份或不需要備份時回傳 true。</summary>
    private bool KeepOriginalFile(string path)
    {
        if (!_originalUnsaved) return true;
        try
        {
            if (File.Exists(path))
            {
                string copy = $"{path}.bad-{DateTime.Now:yyyyMMdd-HHmmss-fff}";
                File.Copy(path, copy, overwrite: false);
                FailedCopyPath = copy;
                Log.Warn("設定", "原設定檔已備份到：" + copy);
            }
            _originalUnsaved = false;
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("設定", "原設定檔備份失敗，備份成功前不會存檔", ex);
            return false;
        }
    }

    private static Store Parse(string json)
    {
        var s = JsonSerializer.Deserialize<Store>(json, Json) ?? throw new JsonException("設定檔內容是空的");
        s.Assets = new Dictionary<string, UserAsset>(s.Assets ?? new(), StringComparer.OrdinalIgnoreCase);
        s.LibraryNames = new Dictionary<string, string>(s.LibraryNames ?? new(), StringComparer.OrdinalIgnoreCase);
        s.PlayedAt = new Dictionary<string, long>(s.PlayedAt ?? new(), StringComparer.OrdinalIgnoreCase);
        s.FolderColors = new Dictionary<string, string>(s.FolderColors ?? new(), StringComparer.OrdinalIgnoreCase);
        s.FxPresets = new Dictionary<string, string>(s.FxPresets ?? new(), StringComparer.OrdinalIgnoreCase);
        s.FxChains = new Dictionary<string, string>(s.FxChains ?? new(), StringComparer.OrdinalIgnoreCase);
        s.SortDirs = new Dictionary<string, bool>(s.SortDirs ?? new(), StringComparer.OrdinalIgnoreCase);
        s.CustomShortcuts = new Dictionary<string, string[]>(s.CustomShortcuts ?? new(), StringComparer.OrdinalIgnoreCase);
        s.SyncDir ??= "";
        s.SyncOrganizeHash ??= "";
        s.SyncTagsHash ??= "";
        s.SyncPrefsHash ??= "";
        return s;
    }

    /// <summary>旧版本的默认群组叫"我的集合"，v1.0.4.4 起术语统一成"我的群组"。</summary>
    private void UpgradeLegacyNames()
    {
        bool renamed = false;
        foreach (var c in Collections)
        {
            if (string.Equals(c.Name, "我的集合", StringComparison.Ordinal))
            {
                c.Name = "我的群组";
                renamed = true;
            }
        }
        if (renamed) Save();
    }

    /// <summary>
    /// 删库时把这个库名下的用户数据一起清掉：评分/收藏、播放记录、以及群组里的引用。
    /// 不清的话，重新导入同一个文件夹会"记得"上次的评分 —— 用户看到的是脏数据。
    /// </summary>
    public (int Assets, int Played, int CollectionItems) PurgeLibrary(string root)
        => PurgeLibrary(root, save: true);

    internal (int Assets, int Played, int CollectionItems) PurgeLibrary(string root, bool save)
    {
        string normalized;
        try { normalized = Path.GetFullPath(root).TrimEnd('\\'); }
        catch { normalized = root.TrimEnd('\\'); }
        string prefix = normalized + "\\";

        bool Under(string p) => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        bool UnderOrEqual(string p) =>
            string.Equals(p.TrimEnd('\\'), normalized, StringComparison.OrdinalIgnoreCase) || Under(p);

        int assets = 0, played = 0, colItems = 0;

        foreach (var k in Assets.Keys.Where(Under).ToList()) { Assets.Remove(k); assets++; }
        foreach (var k in PlayedAt.Keys.Where(Under).ToList()) { PlayedAt.Remove(k); played++; }
        foreach (var k in FxChains.Keys.Where(Under).ToList()) { FxChains.Remove(k); }
        foreach (var k in FolderColors.Keys.Where(UnderOrEqual).ToList()) { FolderColors.Remove(k); }
        foreach (var k in LibraryNames.Keys.Where(UnderOrEqual).ToList()) { LibraryNames.Remove(k); }

        foreach (var c in Collections)
        {
            colItems += c.Paths.RemoveAll(Under);
            c.ExcludedPaths.RemoveAll(Under);
            c.Folders.RemoveAll(UnderOrEqual);
        }

        foreach (var f in FavFolders)
        {
            f.Paths.RemoveAll(Under);
            f.Folders.RemoveAll(UnderOrEqual);
        }

        FavRootPaths.RemoveAll(Under);
        FavRootFolders.RemoveAll(UnderOrEqual);
        foreach (var k in FavAddedAt.Keys.Where(k => !k.StartsWith("folder:", StringComparison.OrdinalIgnoreCase) && UnderOrEqual(k)).ToList())
            FavAddedAt.Remove(k);

        if (save) Save();
        return (assets, played, colItems);
    }

    private readonly object _saveGate = new();
    private Timer? _saveTimer;
    private volatile bool _saveDirty;

    /// <summary>本機 store.json 寫入成功後觸發（一律於鎖外呼叫；SaveQuietly 不觸發）。</summary>
    public event Action? Saved;

    public void Save()
    {
        bool ok;
        lock (_saveGate)
        {
            _saveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            ok = SaveCore(TargetPath);
            _saveDirty = !ok;       // 沒寫成功就留著，關窗時會再試一次
        }
        if (ok) Saved?.Invoke();
    }

    /// <summary>靜默存檔（不觸發 Saved 事件，供同步回寫時間戳或拉取後落盤，防止遞迴）。</summary>
    internal void SaveQuietly()
    {
        lock (_saveGate)
        {
            _saveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _saveDirty = !SaveCore(TargetPath);
        }
    }

    /// <summary>防抖存檔：高頻調整（如效果台滾輪／拉桿）合併為單次原子寫入。</summary>
    public void SaveDebounced(int delayMs = 400)
    {
        lock (_saveGate)
        {
            _saveDirty = true;
            if (_saveTimer is null)
                _saveTimer = new Timer(_ => FlushSave(), null, delayMs, Timeout.Infinite);
            else
                _saveTimer.Change(delayMs, Timeout.Infinite);
        }
    }

    /// <summary>立即落盤尚未寫出的防抖變更並釋放計時器（關窗時呼叫）。</summary>
    public void FlushSave()
    {
        bool ok = false;
        lock (_saveGate)
        {
            var timer = _saveTimer;
            _saveTimer = null;
            timer?.Dispose();
            if (!_saveDirty) return;
            ok = SaveCore(TargetPath);
            _saveDirty = !ok;
        }
        if (ok) Saved?.Invoke();
    }

    private bool SaveCore(string targetPath)
    {
        if (!KeepOriginalFile(targetPath)) return false;

        string tmp = targetPath + ".tmp";
        try
        {
            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(this, Json);
            File.WriteAllText(tmp, json);
            File.Move(tmp, targetPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("設定", "設定檔存檔失敗：" + targetPath, ex);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    /// <summary>更新「文件名清洗」規則；回傳實際效果有沒有改變（全部清空視同預設規則）。</summary>
    public bool SetCleanupRules(IEnumerable<string>? rules)
    {
        var next = NameCleaner.Normalize(rules);
        bool changed = !next.SequenceEqual(NameCleaner.Normalize(CleanupRules), StringComparer.Ordinal);
        CleanupRules = next;
        return changed;
    }

    /// <summary>库的显示名：有自定义就用自定义，否则用文件夹名。</summary>
    public string NameOf(string root) =>
        LibraryNames.TryGetValue(root, out var alias) && !string.IsNullOrWhiteSpace(alias)
            ? alias
            : Path.GetFileName(root);

    public UserAsset For(string path)
    {
        if (!Assets.TryGetValue(path, out var ua))
        {
            ua = new UserAsset();
            Assets[path] = ua;
        }
        return ua;
    }
}






