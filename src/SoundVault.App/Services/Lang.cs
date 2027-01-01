using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;

namespace SoundVault.App.Services;

/// <summary>介面語言：跟隨系統 / 繁體中文 / 简体中文 / English。以簡體中文原文為 key。</summary>
public static class Lang
{
    public const string Auto = "auto", Hans = "zh-Hans", Hant = "zh-Hant", En = "en";

    public static string Current { get; private set; } = Auto;

    public static string Effective
    {
        get
        {
            if (Current != Auto) return Current;
            var c = System.Globalization.CultureInfo.CurrentUICulture;
            if (c.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase))
                return c.Name.Contains("TW", StringComparison.OrdinalIgnoreCase) || c.Name.Contains("HK", StringComparison.OrdinalIgnoreCase)
                    || c.Name.Contains("Hant", StringComparison.OrdinalIgnoreCase) ? Hant : Hans;
            return En;
        }
    }

    public static void Set(string? lang) => Current = string.IsNullOrWhiteSpace(lang) ? Auto : lang;

    public static string T(string zh)
    {
        if (string.IsNullOrEmpty(zh)) return zh;
        switch (Effective)
        {
            case En: return En_.TryGetValue(zh, out var en) ? en : zh;
            case Hant: return ToHant(zh);
            default: return zh;
        }
    }

    /// <summary>更新動態文字元件的原文字串並立即套用目前語言。</summary>
    public static void SetText(TextBlock? tb, string zh)
    {
        if (tb is null) return;
        OriginText.AddOrUpdate(tb, zh);
        tb.Text = TranslateSmart(zh);
    }

    // ── 跳過標記（如語言選單選項本身）──────────────────────────
    public static readonly DependencyProperty SkipProperty =
        DependencyProperty.RegisterAttached(
            "Skip",
            typeof(bool),
            typeof(Lang),
            new PropertyMetadata(false));

    public static bool GetSkip(DependencyObject obj) => (bool)obj.GetValue(SkipProperty);
    public static void SetSkip(DependencyObject obj, bool value) => obj.SetValue(SkipProperty, value);

    // ── 遍歷介面樹換文字（WeakTable 避免記憶體洩漏）──────────
    private static readonly ConditionalWeakTable<DependencyObject, string> OriginText = new();
    private static readonly ConditionalWeakTable<DependencyObject, string> OriginTitle = new();
    private static readonly ConditionalWeakTable<DependencyObject, string> OriginContent = new();
    private static readonly ConditionalWeakTable<DependencyObject, string> OriginHeader = new();
    private static readonly ConditionalWeakTable<DependencyObject, string> OriginToolTip = new();

    public static void ApplyToAllWindows()
    {
        var app = Application.Current;
        if (app is null) return;
        foreach (Window win in app.Windows)
        {
            ApplyTo(win);
        }
    }

    /// <summary>
    /// 把介面上的中文換成目前語言。
    /// 同時走可視樹、邏輯樹、ContextMenu 與 ItemsControl 子項，跳過資料綁定與 TextBox 等輸入欄位。
    /// </summary>
    public static int ApplyTo(DependencyObject root)
    {
        int n = 0;
        try
        {
            var stack = new Stack<DependencyObject>();
            var seen = new HashSet<DependencyObject>();
            stack.Push(root);

            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (node is null || !seen.Add(node)) continue;
                if (GetSkip(node)) continue;

                // 跳過使用者編輯區（避免改動搜尋關鍵字、範本或自訂路徑），僅翻 ToolTip
                if (node is TextBoxBase or PasswordBox)
                {
                    if (node is FrameworkElement tbFe && TranslateToolTip(tbFe)) n++;
                    continue;
                }

                if (node is Window win && TranslateWindowTitle(win)) n++;
                if (node is TextBlock tb && TranslateTextBlock(tb, stack, seen)) n++;
                if (node is Run run && TranslateRun(run)) n++;
                if (node is ContentControl cc && TranslateContent(cc)) n++;
                if (node is HeaderedItemsControl hic && TranslateHeader(hic, HeaderedItemsControl.HeaderProperty, () => hic.Header, v => hic.Header = v)) n++;
                else if (node is HeaderedContentControl hcc && TranslateHeader(hcc, HeaderedContentControl.HeaderProperty, () => hcc.Header, v => hcc.Header = v)) n++;
                if (node is FrameworkElement fe)
                {
                    if (TranslateToolTip(fe)) n++;
                    if (fe.ContextMenu is { } cm && !seen.Contains(cm))
                        stack.Push(cm);
                }

                // 可視子樹
                if (node is Visual || node is System.Windows.Media.Media3D.Visual3D)
                {
                    int count = 0;
                    try { count = VisualTreeHelper.GetChildrenCount(node); } catch { count = 0; }
                    for (int i = 0; i < count; i++)
                    {
                        try { stack.Push(VisualTreeHelper.GetChild(node, i)); } catch { }
                    }
                }

                // 邏輯子樹（模板內容、ContentPresenter 的 Content 等）
                try
                {
                    foreach (var child in LogicalTreeHelper.GetChildren(node))
                        if (child is DependencyObject d) stack.Push(d);
                }
                catch { }

                // ItemsControl 未展開或邏輯子樹未含括的項目（例如 ComboBoxItem、MenuItem）
                if (node is ItemsControl ic)
                {
                    try
                    {
                        foreach (var item in ic.Items)
                            if (item is DependencyObject d) stack.Push(d);
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("语言", "遍历界面失败", ex);
        }

        if (n > 0 || Environment.GetEnvironmentVariable("SV_LANG_TRACE") == "1")
            Log.Info("语言", $"applied={n} effective={Effective} current={Current}");

        return n;
    }

    private static string TranslateSmart(string zh)
    {
        var direct = T(zh);
        if (Effective == En && !string.Equals(direct, zh, StringComparison.Ordinal)) return direct;

        if (Effective == En && EnNorm.TryGetValue(Norm(zh), out var normHit)) return normHit;
        if (!string.Equals(direct, zh, StringComparison.Ordinal)) return direct;

        foreach (var suffix in new[] { " ↑", " ↓", "…", "...", " " })
        {
            if (!zh.EndsWith(suffix, StringComparison.Ordinal)) continue;
            var core = zh[..^suffix.Length];
            var hit = T(core);
            if (!string.Equals(hit, core, StringComparison.Ordinal)) return hit + suffix;
        }
        return zh;
    }

    private static string Norm(string s)
    {
        var sb = new StringBuilder(s.Length);
        bool space = false;
        foreach (var ch in s)
        {
            if (ch is (char)10 or (char)13 or (char)9 or (char)32)
            {
                if (!space) { sb.Append((char)32); space = true; }
                continue;
            }
            sb.Append(ch);
            space = false;
        }
        return sb.ToString().Trim();
    }

    private static Dictionary<string, string>? _norm;
    private static Dictionary<string, string> EnNorm => _norm ??= BuildNorm();

    private static Dictionary<string, string> BuildNorm()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in En_)
        {
            var k = Norm(kv.Key);
            if (!map.ContainsKey(k)) map[k] = kv.Value;
        }
        return map;
    }

    /// <summary>
    /// 本工具以簡體中文原文為 key，僅含 CJK 漢字的字串才需要由 Lang.ApplyTo 記錄與翻譯；
    /// 避免把 XAML 預設的純數值／圖示（如 "85%"、"100%"、"\uE767"）記為原文並在後續覆寫動態狀態。
    /// </summary>
    internal static bool NeedsTranslation(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char c in text)
        {
            if (c is (>= '\u3400' and <= '\u9FFF') or (>= '\uF900' and <= '\uFAFF'))
                return true;
        }
        return false;
    }

    private static bool TranslateStringProperty(
        DependencyObject obj,
        DependencyProperty dp,
        ConditionalWeakTable<DependencyObject, string> table,
        string? current,
        Action<string> setter)
    {
        try
        {
            if (BindingOperations.IsDataBound(obj, dp)) return false;
            if (string.IsNullOrWhiteSpace(current)) return false;

            if (!table.TryGetValue(obj, out var zh))
            {
                if (!NeedsTranslation(current)) return false;
                zh = current;
                table.Add(obj, zh);
            }

            var to = TranslateSmart(zh);
            if (string.Equals(current, to, StringComparison.Ordinal)) return false;

            setter(to);
            return true;
        }
        catch { return false; }
    }

    private static bool TranslateTextBlock(TextBlock tb, Stack<DependencyObject> stack, HashSet<DependencyObject> seen)
    {
        if (BindingOperations.IsDataBound(tb, TextBlock.TextProperty)) return false;

        // 若包含多個 Inline 或非單純文字（例如 Run / Hyperlink），改為逐一處理子節點，避免覆寫格式
        if (tb.Inlines.Count > 1 || (tb.Inlines.Count == 1 && tb.Inlines.FirstInline is not Run))
        {
            foreach (var inline in tb.Inlines)
                if (!seen.Contains(inline)) stack.Push(inline);
            return false;
        }

        return TranslateStringProperty(tb, TextBlock.TextProperty, OriginText, tb.Text, v => tb.Text = v);
    }

    private static bool TranslateRun(Run run) =>
        TranslateStringProperty(run, Run.TextProperty, OriginText, run.Text, v => run.Text = v);

    private static bool TranslateWindowTitle(Window win) =>
        TranslateStringProperty(win, Window.TitleProperty, OriginTitle, win.Title, v => win.Title = v);

    private static bool TranslateContent(ContentControl cc)
    {
        if (cc.Content is not string s) return false;
        return TranslateStringProperty(cc, ContentControl.ContentProperty, OriginContent, s, v => cc.Content = v);
    }

    private static bool TranslateHeader(DependencyObject obj, DependencyProperty dp, Func<object?> getter, Action<object?> setter)
    {
        if (getter() is not string s) return false;
        return TranslateStringProperty(obj, dp, OriginHeader, s, v => setter(v));
    }

    private static bool TranslateToolTip(FrameworkElement fe)
    {
        if (fe.ToolTip is not string s) return false;
        return TranslateStringProperty(fe, FrameworkElement.ToolTipProperty, OriginToolTip, s, v => fe.ToolTip = v);
    }

    // ── 簡轉繁（Windows LCMapStringEx + 台灣慣用語與歧義校正）────
    private const uint LcmapTraditionalChinese = 0x04000000;
    private static readonly ConcurrentDictionary<string, string> HantCache = new(StringComparer.Ordinal);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int LCMapStringEx(
        string? lpLocaleName,
        uint dwMapFlags,
        string lpSrcStr,
        int cchSrc,
        [Out] char[]? lpDestStr,
        int cchDest,
        IntPtr lpVersionInformation,
        IntPtr lpReserved,
        IntPtr sortHandle);

    // 長詞優先：先處理台灣慣用語與一簡對多繁歧義（簡體與繁體鍵都納入保護，確保一致）
    private static readonly (string From, string To)[] TwPreMap = BuildPreMap();
    private static readonly (string From, string To)[] TwPostMap = BuildPostMap();

    private static (string From, string To)[] BuildPreMap()
    {
        var raw = new (string From, string To)[]
        {
            // 一簡對多繁歧義（優先於字形轉換，避免 LCMapStringEx 錯選字）
            ("干湿", "乾濕"), ("干/湿", "乾/濕"), ("干声", "乾聲"), ("湿声", "濕聲"),
            ("只导出", "只匯出"), ("只建", "只建"), ("只看", "只看"), ("只有", "只有"),
            ("只能", "只能"), ("只要", "只要"), ("只在", "只在"), ("不只", "不只"),
            ("只读", "只讀"), ("只写", "只寫"), ("只留", "只留"), ("只剩", "只剩"),
            ("只是", "只是"), ("只做", "只做"), ("只选", "只選"), ("只按", "只按"),
            ("只管", "只管"), ("只放", "只放"), ("只负责", "只負責"), ("只占", "只佔"),
            ("一只", "一隻"), ("几只", "幾隻"), ("两只", "兩隻"), ("双只", "雙隻"),
            ("恢复", "恢復"), ("复制", "複製"), ("重复", "重複"), ("发现", "發現"),
            ("发送", "傳送"), ("后台", "背景"), ("后面", "後面"), ("之后", "之後"),
            ("以后", "以後"), ("然后", "然後"), ("最后", "最後"), ("里面", "裡面"),
            ("下面", "下面"), ("上面", "上面"), ("界面", "介面"), ("页面", "頁面"),
            ("表面", "表面"), ("桌面", "桌面"), ("画面", "畫面"), ("回放", "回放"),
            ("返回", "返回"), ("系统", "系統"), ("标准", "標準"), ("录制", "錄製"),
            ("控制", "控制"), ("云母", "雲母"), ("其余", "其餘"), ("历史", "歷史"),
            ("联系", "聯絡"), ("支持", "支援"), ("支持作者", "贊助作者"),
            ("皇后", "皇后"), ("后", "後"),
            ("公里", "公里"), ("英里", "英里"), ("里", "裡"),
            ("怎么", "怎麼"), ("什么", "什麼"), ("这么", "這麼"), ("那么", "那麼"),
            ("准备", "準備"), ("校准", "校準"), ("准确", "準確"),
            ("关系", "關係"), ("遍历", "遍歷"), ("合并", "合併"), ("并且", "並且"),
            ("计划", "計畫"), ("范围", "範圍"), ("规范", "規範"),
            ("冲突", "衝突"), ("缓冲", "緩衝"), ("冲击", "衝擊"),
            ("导致", "導致"), ("占用", "佔用"), ("占比", "佔比"), ("独占", "獨佔"),
            ("多余", "多餘"), ("剩余", "剩餘"),
            ("原文件", "原檔案"), ("文件不在了", "檔案已不存在"), ("归档", "封存"),
            ("对比", "對比"), ("存为", "存為"), ("软饱和", "軟飽和"), ("硬削波", "硬削波"),
            ("索引库", "索引庫"), ("素材库", "素材庫"), ("音效库", "音效庫"), ("效果库", "效果庫"),

            // 台灣常用軟體／音訊詞彙
            ("开机自启", "開機自動啟動"),
            ("平滑滚动", "平滑捲動"),
            ("取消勾选", "取消勾選"),
            ("全局快捷键", "全域快捷鍵"),
            ("全部恢复默认", "全部恢復預設"),
            ("恢复此项默认", "恢復此項預設"),
            ("恢复默认快捷键", "恢復預設快捷鍵"),
            ("清除此键位", "清除此鍵位"),
            ("设为 Esc", "設為 Esc"),
            ("坚持修改", "堅持修改"),
            ("快捷键冲突", "快捷鍵衝突"),
            ("未设置", "未設定"),
            ("主键", "主鍵"),
            ("副键", "副鍵"),
            ("键位", "鍵位"),
            ("标签页", "分頁"),
            ("上一页", "上一頁"),
            ("下一页", "下一頁"),
            ("鼠标下侧键", "滑鼠下側鍵"),
            ("鼠标上侧键", "滑鼠上側鍵"),
            ("浏览历史", "瀏覽歷史"),
            ("浏览记录", "瀏覽記錄"),
            ("全部搜索结果", "全部搜尋結果"),
            ("带色块的文件夹", "帶色塊的資料夾"),
            ("中没有匹配", "中沒有符合"),
            ("文件名粗字体", "檔名粗字體"),
            ("文件名", "檔名"),
            ("字段", "欄位"),
            ("标题栏", "標題列"),
            ("钉选", "釘選"),
            ("重设", "重設"),
            ("显示/隐藏与自定义列表字段", "顯示／隱藏與自訂列表欄位"),
            ("至少保留一列显示", "至少保留一欄顯示"),
            ("选取自动播放：开（点击或键盘浏览时立即试听）", "選取自動播放：開（點擊或鍵盤瀏覽時立即試聽）"),
            ("选取自动播放：关（点击或键盘浏览时仅加载波形，按空格键播放）", "選取自動播放：關（點擊或鍵盤瀏覽時僅載入波形，按空白鍵播放）"),
            ("选取自动播放：开", "選取自動播放：開"),
            ("播放速度", "播放速度"),
            ("波形缩放", "波形縮放"),
            ("选区", "選區"),
            ("双击恢复", "雙擊恢復"),
            ("点击恢复 100%", "點擊恢復 100%"),
            ("点选或拖放外部音档搜相似", "點選或拖放外部音檔搜相似"),
            ("选区找相似", "選區找相似"),
            ("参考音源", "參考音源"),
            ("相似度", "相似度"),
            ("请选择音频文件", "請選擇音檔"),
            ("开新分页", "開新分頁"),
            ("选择外部音档以声搜声", "選擇外部音檔以聲搜聲"),
            ("双栏对照", "雙欄對照"),
            ("双模融合", "雙模融合"),
            ("双模共识", "雙模共識"),
            ("最佳段", "最佳段"),
            ("全部音档", "全部音檔"),
            ("正在载入全部音档…", "正在載入全部音檔…"),
            ("载入期间可以先浏览左侧目录、收藏或类别。", "載入期間可以先瀏覽左側目錄、收藏或類別。"),
            ("正在载入…", "正在載入…"),
            ("正在准备搜索…", "正在準備搜尋…"),
            ("目前还没有公开发布的版本", "目前還沒有公開發布的版本"),
            ("首次搜索需要先载入全部音档，完成后会自动列出结果。", "首次搜尋需要先載入全部音檔，完成後會自動列出結果。"),
            ("目前无选取任何库", "目前無選取任何庫"),
            ("点选左侧目录、收藏、类别或 UCS 中的任意项目，即可开启新分页浏览。", "點選左側目錄、收藏、類別或 UCS 中的任意項目，即可開啟新分頁瀏覽。"),
            ("拖动调整播放区高度，双击恢复", "拖動調整播放區高度，雙擊恢復"),
            ("向量", "向量"),
            ("关键字", "關鍵字"),
            ("简中", "簡中"),
            ("定位", "定位"),
            ("尚未建立 CLAP2 索引", "尚未建立 CLAP2 索引"),
            ("快捷键", "快捷鍵"),
            ("热键", "快速鍵"),
            ("文件夹", "資料夾"),
            ("文件", "檔案"),
            ("音频", "音訊"),
            ("视频", "影片"),
            ("设置", "設定"),
            ("常规", "一般"),
            ("默认", "預設"),
            ("预设", "預設"),
            ("窗口", "視窗"),
            ("鼠标", "滑鼠"),
            ("托盘", "系統匣"),
            ("搜索", "搜尋"),
            ("检索", "檢索"),
            ("保存", "儲存"),
            ("清空", "清除"),
            ("加载", "載入"),
            ("导出", "匯出"),
            ("导入", "匯入"),
            ("新建", "新增"),
            ("创建", "建立"),
            ("粘贴", "貼上"),
            ("剪切", "剪下"),
            ("撤销", "復原"),
            ("重命名", "重新命名"),
            ("刷新", "重新整理"),
            ("重启", "重新啟動"),
            ("软件", "軟體"),
            ("硬件", "硬體"),
            ("网络", "網路"),
            ("质量", "品質"),
            ("采样率", "取樣率"),
            ("位深", "位元深度"),
            ("单声道", "單聲道"),
            ("立体声", "立體聲"),
            ("归一化", "正規化"),
            ("悬停", "懸停"),
            ("滚轮", "滾輪"),
            ("主色", "主題色"),
            ("强调色", "強調色"),
            ("点击", "點擊"),
            ("双击", "雙擊"),
            ("右键", "右鍵"),
            ("拖拽", "拖曳"),
            ("拖入", "拖入"),
            ("信息", "資訊"),
            ("元信息", "中繼資料"),
            ("元数据", "中繼資料"),
            ("数据", "資料"),
            ("缓存", "快取"),
            ("日志", "記錄檔"),
            ("路径", "路徑"),
            ("模板", "範本"),
            ("供应商", "供應商"),
            ("语义", "語意"),
            ("智能", "智慧"),
            ("群组", "群組"),
            ("类别", "類別"),
            ("赞赏", "贊助"),
            ("帮助", "說明"),
            ("关于", "關於"),
            ("反馈", "意見回饋"),
            ("自定义", "自訂"),
            ("时间", "時間"),
            ("关掉", "關閉"),
            ("打开", "開啟"),
            ("查看", "檢視"),
            ("显示", "顯示"),
            ("隐藏", "隱藏"),
            ("选中", "選取"),
            ("勾选", "勾選"),
            ("全选", "全選"),
            ("预览", "預覽"),
            ("试听", "試聽"),
            ("播放头", "播放頭"),
            ("静音", "靜音"),
            ("循环", "循環"),
            ("效果台", "效果台"),
            ("混响", "殘響"),
            ("压缩", "壓縮"),
            ("限幅", "限制器"),
            ("失真", "破音"),
            ("旋钮", "旋鈕"),
            ("灵敏度", "靈敏度"),
            ("药丸", "膠囊"),
            ("滚动", "捲動"),
            ("居中", "置中"),
            ("居左", "靠左"),
            ("居右", "靠右"),
            ("推荐", "推薦"),
            ("便携", "可攜"),
            ("安装包", "安裝程式"),
            ("关联", "關聯"),
            ("拷贝", "複製"),
            ("覆盖", "覆蓋"),
            ("跳过", "略過"),
            ("占位符", "預留位置"),
            ("字节", "位元組"),
            ("字符", "字元"),
            ("字符串", "字串"),
            ("命令行", "命令列"),
            ("线程", "執行緒"),
            ("内存", "記憶體"),
            ("硬盘", "硬碟"),
            ("磁盘", "磁碟"),
            ("当前", "目前"),
            ("其它", "其他"),
            ("麦克风", "麥克風"),
            ("扬声器", "喇叭"),
            ("耳机", "耳機"),
            ("声卡", "音效卡"),
            ("插件", "外掛"),
            ("驱动", "驅動程式"),
            ("音量", "音量"),
            ("响度", "響度"),
            ("阈值", "門檻值"),
            ("门限", "門檻"),
            ("声道", "聲道"),
            ("波形", "波形"),
            ("频谱", "頻譜"),
            ("包络", "波封"),
            ("瞬态", "暫態"),
            ("尾音", "尾韻"),
            ("切片", "切片"),
            ("入点", "入點"),
            ("出点", "出點"),
            ("素材", "素材"),
            ("全库", "全庫"),
            ("跨库", "跨庫"),
            ("库名", "庫名"),
            ("新建库", "新增素材庫"),
            ("重命名库", "重新命名素材庫"),
            ("移除这个库", "移除這個素材庫"),
            ("素材库", "素材庫"),
            ("索引库", "索引庫"),
            ("音效库", "音效庫"),
            ("回收站", "資源回收筒"),
            ("哈希", "雜湊"),
            ("资源管理器", "檔案總管"),
            ("云盘", "雲端硬碟"),
            ("同步夹", "同步夾"),
            ("跨机同步", "跨機同步"),
            ("手动元数据", "手動元資料"),
            ("已保存搜索", "已儲存搜尋"),
            ("同步数据", "同步資料"),
            ("同步文件", "同步檔案"),
            ("初始同步文件", "初始同步檔案"),
            ("尚未建立", "尚未建立"),
            ("未勾选", "未勾選"),
            ("已勾选", "已勾選"),
            ("挂载", "掛載"),
            ("变动与关闭", "變動與關閉"),
            ("外接硬盘", "外接硬碟"),
            ("索引", "索引"),
            ("标签", "標籤"),
            ("评分", "評分"),
            ("分类", "分類"),
            ("目录", "目錄"),
            ("弹窗", "彈窗"),
            ("浮窗", "浮動視窗"),
            ("侧栏", "側邊欄"),
            ("顶栏", "頂部欄"),
            ("底栏", "底部欄"),
            ("工具栏", "工具列"),
            ("详情栏", "詳細資訊欄"),
            ("菜单", "選單"),
            ("下拉", "下拉"),
            ("按钮", "按鈕"),
            ("输入框", "輸入框"),
            ("复选框", "核取方塊"),
            ("单选", "單選"),
            ("滑块", "滑桿"),
            ("滑杆", "滑桿"),
            ("页签", "分頁"),
            ("分页", "分頁"),
            ("视图", "檢視"),
            ("卡片", "卡片"),
            ("列表", "清單"),
            ("空态", "空狀態"),
            ("提示", "提示"),
            ("警告", "警告"),
            ("错误", "錯誤"),
            ("失败", "失敗"),
            ("成功", "成功"),
            ("完成", "完成"),
            ("取消", "取消"),
            ("确定", "確定"),
            ("应用", "套用"),
            ("关闭", "關閉"),
            ("退出", "結束"),
            ("下载", "下載"),
            ("上传", "上傳"),
            ("更新", "更新"),
            ("检查", "檢查"),
            ("诊断", "診斷"),
            ("导出范围", "匯出範圍"),
            ("新手引导", "新手引導"),
            ("本地", "本機"),
            ("云端", "雲端"),
            ("在线", "線上"),
            ("离线", "離線"),
            ("版权", "版權"),
            ("清洗", "清理"),
            ("规则", "規則"),
            ("匹配", "符合"),
            ("排序", "排序"),
            ("升序", "遞增"),
            ("降序", "遞減"),
            ("倒序", "遞減"),
            ("正序", "遞增"),
            ("缩放", "縮放"),
            ("圆角", "圓角"),
            ("透明", "透明"),
            ("深度", "深度"),
            ("图标", "圖示"),
            ("字体", "字型"),
            ("字号", "字級"),
            ("行高", "行高"),
            ("间距", "間距"),
            ("比例", "比例"),
            ("账号", "帳號"),
            ("密码", "密碼"),
            ("密钥", "金鑰"),
            ("连接", "連線"),
            ("超时", "逾時"),
            ("重试", "重試"),
            ("禁用", "停用"),
            ("启用", "啟用"),
            ("开启", "開啟"),
            ("只", "只"),
        };

        return raw
            .DistinctBy(x => x.From)
            .OrderByDescending(x => x.From.Length)
            .ToArray();
    }

    private static (string From, string To)[] BuildPostMap()
    {
        var raw = new (string From, string To)[]
        {
            // 避免「只」被 LCMapStringEx 錯轉為「隻」
            ("隻", "只"),
            ("一隻", "一隻"),
            ("幾隻", "幾隻"),
            ("兩隻", "兩隻"),
            ("雙隻", "雙隻"),
            // 常見 LCMapStringEx 一簡多繁後補校正
            ("幹濕", "乾濕"),
            ("幹聲", "乾聲"),
            ("恢複", "恢復"),
            ("複制", "複製"),
            ("重覆", "重複"),
            ("裏", "裡"),
            ("雲", "雲"),
            ("臺", "台"),
            ("後台", "背景"),
            ("後臺", "背景"),
            ("文件夾", "資料夾"),
            ("檔案夾", "資料夾"),
            ("資料庫夾", "資料夾"),
            ("音訊卡", "音效卡"),
            ("快捷鍵", "快捷鍵"),
            ("默認", "預設"),
            ("設置", "設定"),
            ("窗口", "視窗"),
            ("鼠標", "滑鼠"),
            ("托盤", "系統匣"),
            ("導出", "匯出"),
            ("導入", "匯入"),
            ("保存", "儲存"),
            ("檢索", "檢索"),
            ("搜索", "搜尋"),
            ("日誌", "記錄檔"),
            ("緩存", "快取"),
            ("數據", "資料"),
            ("信息", "資訊"),
        };

        return raw
            .DistinctBy(x => x.From)
            .OrderByDescending(x => x.From.Length)
            .ToArray();
    }

    private static string ReplaceAll(string s, (string From, string To)[] map)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var sb = new StringBuilder(s.Length);
        int i = 0;
        while (i < s.Length)
        {
            bool matched = false;
            foreach (var (from, to) in map)
            {
                if (i + from.Length <= s.Length &&
                    string.CompareOrdinal(s, i, from, 0, from.Length) == 0)
                {
                    sb.Append(to);
                    i += from.Length;
                    matched = true;
                    break;
                }
            }
            if (!matched)
            {
                sb.Append(s[i]);
                i++;
            }
        }
        return sb.ToString();
    }

    private static string WinToTraditional(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        try
        {
            int len = LCMapStringEx("zh-TW", LcmapTraditionalChinese, s, s.Length, null, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (len <= 0) return s;
            var buf = new char[len];
            int ok = LCMapStringEx("zh-TW", LcmapTraditionalChinese, s, s.Length, buf, buf.Length, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            return ok > 0 ? new string(buf, 0, ok) : s;
        }
        catch
        {
            return s;
        }
    }

    public static string ToHant(string zh)
    {
        if (string.IsNullOrEmpty(zh)) return zh;
        return HantCache.GetOrAdd(zh, static src =>
        {
            // 保護不被變動的特定詞組（先佔位「只」以免被 LCMapStringEx 轉成「隻」）
            const string OnlySentinel = "\uFFF0";
            var step1 = ReplaceAll(src, TwPreMap);
            step1 = step1.Replace("只", OnlySentinel, StringComparison.Ordinal);
            var step2 = WinToTraditional(step1);
            step2 = step2.Replace(OnlySentinel, "只", StringComparison.Ordinal);
            return ReplaceAll(step2, TwPostMap);
        });
    }

    // ── 英文詞條 ────────────────────────────────────────────
    private static readonly Dictionary<string, string> En_ = new()
    {
        ["声渊"] = "SounDrawde",
        ["声渊 SounDrawde"] = "SounDrawde",
        ["添加到声渊"] = "Add to SounDrawde",
        ["声渊 · 设置"] = "SounDrawde · Settings",
        ["关于"] = "About",
        ["胶囊样式"] = "Pill style",
        ["平面"] = "Flat",
        ["微光斜角"] = "Soft Bevel",
        ["硬件键帽"] = "Keycap",
        ["浮雕玻璃"] = "Glass",
        ["凹凸开关"] = "Tactile",
        ["金属微弧"] = "Studio Metal",
        ["搜索音效、标签、拼音首字母…"] = "Search sounds, tags, pinyin…",
        ["全部音效"] = "All sounds",
        ["全部音档"] = "All files",
        ["正在载入全部音档…"] = "Loading all files…",
        ["载入期间可以先浏览左侧目录、收藏或类别。"] = "You can browse folders, favorites, or categories while this loads.",
        ["正在载入…"] = "Loading…",
        ["正在准备搜索…"] = "Preparing search…",
        ["目前还没有公开发布的版本"] = "No public release is available yet.",
        ["首次搜索需要先载入全部音档，完成后会自动列出结果。"] = "The first search loads all files. Results will appear automatically.",
        ["目前无选取任何库"] = "No library selected",
        ["点选左侧目录、收藏、类别或 UCS 中的任意项目，即可开启新分页浏览。"] = "Select any item from Directory, Favorites, Categories, or UCS to open a new tab.",
        ["拖动调整播放区高度，双击恢复"] = "Drag to resize player area, double-click to reset",
        ["收藏"] = "Favorites",
        ["最近导入"] = "Recently added",
        ["音效库目前无法使用"] = "Library unavailable",
        ["请确认硬盘已连接，再重新启动程序。这个分页会保留原来的位置。"] = "Check that the drive is connected, then restart the app. This tab keeps its original location.",
        ["原本的位置已不存在，已回到上一层"] = "The original location no longer exists. Went up one level.",
        ["白话"] = "Description",
        ["上次的结果"] = "Previous results",
        ["标签"] = "Tags",
        ["最近播放"] = "Recently played",
        ["智能文件夹"] = "Smart folders",
        ["类别"] = "Categories",
        ["＋ 新建类别"] = "+ New category",
        ["还没有类别"] = "No categories yet",
        ["新建类别"] = "New category",
        ["类别：自定义整理，把音效或整个文件夹归成一类"] = "Categories: organize sounds or folders into custom categories",
        ["扫描文件夹失败"] = "Failed to scan folder",
        ["拖入文件夹新建库"] = "Drop folder to add library",
        ["新建收藏夹"] = "New favorite folder",
        ["＋ 新建收藏夹"] = "+ New favorite folder",
        ["评分：点第几颗就是几星，再点同一颗取消"] = "Rating: click a star to rate, click again to clear",
        ["开启深度"] = "Turn on Deep mode",
        ["清空搜索"] = "Clear search",
        ["搜索历史"] = "Search history",
        ["清空搜索历史"] = "Clear search history",
        ["删除这条记录"] = "Remove this entry",
        ["展开更多"] = "Show more",
        ["清除 UCS 过滤"] = "Clear UCS filter",
        ["列表字段设置"] = "List column settings",
        ["库"] = "Libraries",
        ["＋ 拖入文件夹新建库"] = "+ Drop a folder",
        ["只建索引，不复制文件"] = "Index only, files stay put",
        ["全部素材"] = "All assets",
        ["名称"] = "Name",
        ["时长"] = "Duration",
        ["评分"] = "Rating",
        ["导入顺序"] = "Added",
        ["导出"] = "Export",
        ["深度：关"] = "Deep: off",
        ["深度：开"] = "Deep: on",
        ["保存搜索"] = "Save search",
        ["选一个音效"] = "Select a sound",
        ["规格、评分、收藏、标签和片段选区都会显示在这里"] = "Specs, rating, tags and clip range appear here",
        ["片段"] = "Clip",
        ["入点"] = "In",
        ["出点"] = "Out",
        ["试听"] = "Preview",
        ["清空"] = "Clear",
        ["整段"] = "Whole",
        ["播放头"] = "Playhead",
        ["格式"] = "Format",
        ["采样率"] = "Sample rate",
        ["位深"] = "Bit depth",
        ["声道"] = "Channels",
        ["大小"] = "Size",
        ["单声道"] = "Mono",
        ["立体声"] = "Stereo",
        ["收藏到"] = "Add to favorites",
        ["渲染"] = "Render",
        ["设置"] = "Settings",
        ["常规"] = "General",
        ["外观"] = "Appearance",
        ["主题"] = "Theme",
        ["深色"] = "Dark",
        ["浅色"] = "Light",
        ["窗口"] = "Window",
        ["窗口置顶（盖在别的软件上面，方便往 DAW 里拖）"] = "Always on top (for dragging into DAW)",
        ["浏览"] = "Browsing",
        ["滚动"] = "Scrolling",
        ["常驻"] = "Background",
        ["导出与命名"] = "Export & naming",
        ["数据与日志"] = "Data & logs",
        ["选取自动播放：开（点击或键盘浏览时立即试听）"] = "Auto-play on select: on (plays when you click or browse with the keyboard)",
        ["选取自动播放：关（点击或键盘浏览时仅加载波形，按空格键播放）"] = "Auto-play on select: off (loads the waveform only; press Space to play)",
        ["选取自动播放：开"] = "Auto-play on select: on",
        ["鼠标悬停自动试听（关掉后点「试听」才播）"] = "Auto-preview on hover",
        ["托盘常驻（关窗后留在右下角）"] = "Keep in system tray",
        ["开机自启（最小化到托盘）"] = "Start with Windows",
        ["界面语言"] = "Language",
        ["跟随系统"] = "System default",
        ["切换后立刻生效，保存时会记住。"] = "Takes effect immediately; saved when you click OK.",
        ["繁體中文"] = "繁體中文",
        ["简体中文"] = "简体中文",
        ["English"] = "English",
        ["录制"] = "Record",
        ["恢复默认"] = "Reset",
        ["新手引导"] = "Onboarding",
        ["这个文件夹里没有音频"] = "No audio in this folder",
        ["还没有收藏"] = "No favorites yet",
        ["没有找到匹配的音效"] = "No matching sounds",
        ["没有匹配的音效"] = "No matches",
        ["把工具栏的「深度」打开，可以把子文件夹里的音效也列出来。"] = "Turn on Deep to include subfolders.",
        ["打开声渊"] = "Open SounDrawde",
        ["退出"] = "Quit",
        ["循环：整段"] = "Loop: whole",
        ["归一化"] = "Normalize",
        ["正在建立索引…"] = "Indexing…",
        ["正在补齐波形图，您可以继续操作"] = "Building waveforms. You can keep working",
        ["继续补齐波形图（接着上次的进度），您可以继续操作"] = "Resuming waveforms where they left off. You can keep working",
        ["正在枚举文件，请稍候"] = "Listing files, please wait",
        ["正在比对索引…"] = "Comparing with the index…",
        ["正在读取音频头（只读文件头，很快）"] = "Reading audio headers (quick)",
        ["正在写入索引…"] = "Saving the index…",
        ["补齐波形图"] = "Waveforms",
        ["完成"] = "Done",
        ["（库里 {0}% 已完成）"] = " ({0}% of library done)",
        ["剩余"] = "Time left",
        ["秒"] = "s",
        ["分"] = "min",
        ["小时"] = "h",
        ["{0} 个文件"] = "{0} files",
        ["正在取消…"] = "Cancelling…",
        ["设置文件读取失败"] = "Couldn't read the settings file",
        ["这次先用默认设置启动。原来的设置文件已备份到："] = "Started with default settings. Your original settings file was backed up to:",
        ["收藏、类别与评分都在里面，请先保留这个文件。"] = "It contains your favorites, categories and ratings, so please keep it.",
        ["这次先用默认设置启动。原来的设置文件暂时无法备份，备份成功前不会保存任何设置。"] = "Started with default settings. Your original settings file can't be backed up right now, so nothing will be saved until it is.",
        ["直投 Cubase 没有完成"] = "Couldn't send to Cubase",
        ["（已先将准备好的音频文件复制到剪贴板作为备用。）"] = "(The prepared audio files were copied to the clipboard as a fallback.)",
        ["找不到 Cubase 工程窗口，请先打开工程再试一次。"] = "No Cubase project window was found. Open a project and try again.",
        ["无法切换到 Cubase 工程窗口。请关闭 Cubase 中打开的对话框，再试一次。"] = "Couldn't switch to the Cubase project window. Close any open dialogs in Cubase and try again.",
        ["无法将 Cubase 暂时切换到英文键盘，中文输入法会拦截快捷键。请手动切换后再试一次。"] = "Couldn't switch Cubase to an English keyboard, so the input method would intercept shortcuts. Switch manually and try again.",
        ["Cubase「Add Track」对话框没有取得焦点，已停止操作。请检查 Cubase 窗口。"] = "The Cubase Add Track dialog didn't get focus, so the operation was stopped. Check the Cubase window.",
        ["Cubase 没有响应导入快捷键，音频还没有导入。请点一下 Cubase 工程窗口，再试一次。"] = "Cubase didn't respond to the import shortcut, so the audio wasn't imported. Click the Cubase project window and try again.",
        ["Windows 阻止了送往 Cubase 的按键。如果 Cubase 以管理员身份运行，请改用一般方式启动。"] = "Windows blocked the keystrokes sent to Cubase. If Cubase is running as administrator, start it normally instead.",
        ["缩小到底部"] = "Minimize to the bottom",
        ["点击展开进度"] = "Click to show details",
        ["导出范围"] = "Range",
        ["只导出警告和错误（WARN / ERROR）"] = "Warnings and errors only",
        ["取消"] = "Cancel",
        ["移至回收站"] = "Move to Recycle Bin",
        ["确认移至回收站"] = "Move to Recycle Bin?",
        ["将已勾选的 {0} 个音档（约 {1}）移至回收站，每组至少保留一份。\n\n需要时可以从回收站还原。"] = "Move {0} checked files (about {1}) to the Recycle Bin? At least one file in each group is kept.\n\nYou can restore them from the Recycle Bin.",
        ["声学近似的音档内容并不完全相同，请先确认。"] = "Acoustically similar files are not identical. Check them first.",
        ["另有 {0} 组全部勾选，不会处理。"] = "{0} groups have every file checked and will be skipped.",
        ["每组至少要保留一份，请先取消勾选要保留的音档。"] = "Keep at least one file in each group. Uncheck the one to keep first.",
        ["回收站放不下这些音档"] = "These files don't fit in the Recycle Bin",
        ["已勾选 {0} 个音档，约 {1}。"] = "{0} files checked, about {1}.",
        ["{0} 没有可用的回收站。"] = "{0} has no usable Recycle Bin.",
        ["{0} 的回收站上限 {1}，已使用 {2}，这次需要 {3}。"] = "Recycle Bin on {0}: limit {1}, used {2}, needed now {3}.",
        ["移到文件夹：保留原本的文件夹结构，确认没问题后再自行删除。"] = "Move to folder: keeps the original folder structure so you can check the files and delete them later.",
        ["直接删除：永久删除，无法还原。"] = "Delete: removes the files permanently. This can't be undone.",
        ["直接删除"] = "Delete",
        ["移到文件夹…"] = "Move to folder…",
        ["选择要存放这些音档的文件夹"] = "Choose a folder for these files",
        ["这个文件夹在音效库里，移进去会再被扫描成重复音档。请选音效库以外的位置。"] = "This folder is inside a library, so the files would be scanned as duplicates again. Choose a location outside your libraries.",
        ["空间不足：需要 {0}，只剩 {1}。请选其他位置。"] = "Not enough space: {0} needed, {1} free. Choose another location.",
        ["声渊重复音档"] = "SounDrawde duplicates",
        ["无法使用这个文件夹："] = "Can't use this folder: ",
        ["正在移至回收站"] = "Moving to Recycle Bin",
        ["正在移动"] = "Moving",
        ["正在删除"] = "Deleting",
        ["已将 {0} 个音档移至回收站，已同步更新索引。"] = "Moved {0} files to the Recycle Bin and updated the index.",
        ["已将 {0} 个音档移到："] = "Moved {0} files to: ",
        ["，已同步更新索引。"] = ". The index was updated.",
        ["已永久删除 {0} 个音档，已同步更新索引。"] = "Permanently deleted {0} files and updated the index.",
        ["未处理 {0} 个（首个："] = " {0} files not processed (first: ",
        ["同组没有可用的保留档，未处理"] = "No usable copy to keep in this group; not processed",
        ["扫描后文件已变动，未处理"] = "File changed since the scan; not processed",
        ["保留规则…"] = "Keep rules…",
        ["保留规则"] = "Keep rules",
        ["「智能勾选副本」会依这里的规则决定每组保留哪一份：先看文件夹，再由上到下比较其他条件。"] = "Smart select uses these rules to choose which file to keep in each group: folders first, then the other criteria from top to bottom.",
        ["优先保留的文件夹"] = "Keep first",
        ["优先删除的文件夹"] = "Delete first",
        ["选择…"] = "Browse…",
        ["输入名称…"] = "Enter name…",
        ["未设置"] = "None",
        ["上移"] = "Move up",
        ["下移"] = "Move down",
        ["移除"] = "Remove",
        ["越上面越优先。「选择」只比对那个位置；「输入名称」会比对任何位置的同名文件夹。"] = "Higher items take priority. Browse matches that location only; Enter name matches folders with that name anywhere.",
        ["其他条件"] = "Other criteria",
        ["采样率较高"] = "Higher sample rate",
        ["位深较高"] = "Higher bit depth",
        ["评分较高"] = "Higher rating",
        ["标签较多"] = "More tags",
        ["路径较短"] = "Shorter path",
        ["条件都相同时，随机保留一份"] = "If everything is equal, keep a random file",
        ["声学近似的结果也套用文件夹规则（可能删掉音质较好的那份）"] = "Also apply folder rules to acoustically similar files (may delete the better-quality one)",
        ["选择文件夹"] = "Choose a folder",
        ["文件夹名称"] = "Folder name",
        ["任何位置的同名文件夹都会套用，名称须完全相同。"] = "Applies to folders with exactly this name in any location.",
        ["这不是有效的文件夹名称或完整路径。"] = "This isn't a valid folder name or full path.",
        ["这个文件夹已经在清单里。"] = "This folder is already in a list.",
        ["保留规则已保存，请重新点「智能勾选副本」。"] = "Keep rules saved. Click Smart select again to apply them.",
        ["选择模式后点「开始扫描」。副本会移至回收站；回收站放不下时，会先询问处理方式。"] = "Choose a mode and start the scan. Copies go to the Recycle Bin; if they don't fit, you'll be asked what to do.",
        ["发现新版本"] = "Update available",
        ["更新内容"] = "What's new",
        ["立即更新"] = "Update now",
        ["稍后"] = "Later",
        ["略过此版本"] = "Skip this version",
        ["打开下载页"] = "Open download page",
        ["启动时检查更新"] = "Check for updates at startup",
        ["有新版本时会显示更新内容，并询问要不要立即更新。检查时只会连到 GitHub 读取版本资讯。"] = "When a new version is available, its changes are shown and you choose whether to update. Checking only contacts GitHub for version information.",
        ["（这个版本没有附更新说明）"] = "(No release notes for this version)",
        ["更新时会关闭声渊，设置与索引都会保留。"] = "SounDrawde will close to update. Your settings and index are kept.",
        ["这份声渊无法自动更新，请到下载页取得安装档。"] = "This copy can't update itself. Get the installer from the download page.",
        ["正在下载"] = "Downloading",
        ["正在核对安装档"] = "Verifying the installer",
        ["安装档核对不符，已删除，没有安装。"] = "The installer failed verification. It was deleted and not installed.",
        ["已取消下载。"] = "Download cancelled.",
        ["更新失败："] = "Update failed: ",
        ["打不开浏览器："] = "Couldn't open the browser: ",
        ["关闭"] = "Close",
        ["确定"] = "OK",
        ["应用"] = "Apply",
        ["保存"] = "Save",
        ["素材包"] = "Pack",
        ["快捷入口"] = "Quick access",
        ["选中音效或整个文件夹，右键「添加到类别」"] = "Right-click a sound or folder to add to a category",
        ["音效"] = "Sounds",
        ["把素材包文件夹拖到左边"] = "Drop a sound pack folder here",
        ["只建索引：不移动、不复制、不修改你的任何文件。"] = "Index only: nothing is moved, copied or modified.",
        ["选择文件夹…"] = "Choose folder…",
        ["名称 ↑"] = "Name ↑",
        ["名称 ↓"] = "Name ↓",
        ["还没有音效"] = "No sounds yet",
        ["打开文件夹"] = "Open folder",
        ["声渊会递归扫描其中的音频文件，建立波形与索引。 只建索引：不移动、不复制、不修改你的任何文件。"] =
            "SounDrawde scans it recursively and builds waveforms. Index only: nothing is moved or modified.",
        ["声渊会递归扫描其中的音频文件，建立波形与索引。"] = "SounDrawde scans it recursively and builds waveforms.",
        ["只建索引：不移动、不复制、不修改你的任何文件。"] = "Index only: nothing is moved or modified.",
        ["扬声器 · 默认"] = "Speaker · default",
        ["扬声器"] = "Speaker",
        ["显示所在文件夹"] = "Show containing folder",
        ["显示所在文件夹(新签页)"] = "Show containing folder (New tab)",
        ["文件名粗字体"] = "Bold file names",
        ["不标记颜色"] = "No color",
        ["直接收藏（不分类）"] = "Add to favorites (Unfiled)",
        ["从收藏移除"] = "Remove from favorites",
        ["定位并播放"] = "Locate and play",
        ["显示内容"] = "Show contents",
        ["双模共识"] = "Dual consensus",
        ["收起"] = "Collapse",
        ["将目录中所有已展开的文件夹全部收起"] = "Collapse all expanded folders in the directory tree",
        ["AI 白话"] = "AI Search",
        ["配方：均衡"] = "Mix: Balanced",
        ["配方：纯声学"] = "Mix: Acoustic",
        ["配方：同类事件"] = "Mix: Semantic",
        ["排除人声：开"] = "No VO: On",
        ["排除人声：关"] = "No VO: Off",
        ["找相似…"] = "Find similar…",
        ["用选区找相似…"] = "Find similar by selection…",
        ["AI 载入中…"] = "AI loading…",
        ["AI 启动中…"] = "AI starting…",
        ["AI 已停止"] = "AI stopped",
        ["AI 尚未安装"] = "AI not installed",
        ["AI 尚未建立索引"] = "AI index not built",
        ["AI 缺少模型"] = "AI models missing",
        ["这台电脑尚未安装 AI"] = "AI is not installed on this computer",
        ["这台电脑尚未安装 AI，仍可使用一般关键字搜索"] = "AI is not installed on this computer. Keyword search still works",
        ["这台电脑尚未安装 AI，仍可使用一般关键字搜索。"] = "AI is not installed on this computer. Keyword search still works.",
        ["尚未建立 AI 索引，请到「设置 → AI 与语义」建立"] = "No AI index yet. Build it in Settings → AI",
        ["尚未建立 AI 索引。会分析声渊里的所有音效库，可以随时停止、下次继续。"] = "No AI index yet. Building analyzes every library in SounDrawde. You can stop anytime and resume later.",
        ["AI 索引还没建立完成，可以从上次停下的地方继续。"] = "The AI index is unfinished. You can resume where it stopped.",
        ["建立 AI 索引"] = "Build AI index",
        ["继续建立索引"] = "Resume building",
        ["更新 AI 索引"] = "Update AI index",
        ["正在停止…"] = "Stopping…",
        ["停止"] = "Stop",
        ["开始建立"] = "Start",
        ["清除索引"] = "Remove index",
        ["保留索引"] = "Keep index",
        ["移除它们的索引"] = "Remove their index",
        ["音效库未连接（保留原索引）："] = "Libraries not connected (index kept): ",
        ["AI 索引更新失败："] = "AI index update failed: ",
        ["没有侦测到可用的 NVIDIA 显卡，只能用处理器计算，音档多的时候会非常慢。\n可以随时停止，下次从中断处继续。"] = "No usable NVIDIA GPU found. Building on the CPU is very slow for large libraries.\nYou can stop anytime and resume later.",
        ["这些音效库已经从声渊移除，要一并清除它们的 AI 索引吗？\n清除后若再加回来，需要重新计算。"] = "These libraries were removed from SounDrawde. Remove their AI index too?\nIf you add them back later, they must be analyzed again.",
        ["两边的 AI 索引格式不同（单一音效库与多音效库），不能互相覆盖。"] = "The two AI indexes use different formats (single library vs. multiple libraries) and cannot replace each other.",
        ["AI 安装中…"] = "Installing AI…",
        ["安装 AI"] = "Install AI",
        ["下载安装"] = "Download and install",
        ["下载安装 AI"] = "Download and install",
        ["继续安装 AI"] = "Resume install",
        ["这台电脑尚未安装 AI，点一下前往安装；仍可使用一般关键字搜索"] = "AI is not installed on this computer. Click to install. Keyword search still works",
        ["AI 还没安装完成，可以从上次停下的地方继续。"] = "AI setup is unfinished. You can resume where it stopped.",
        ["正在安装 AI，完成后即可使用"] = "AI is being installed. It will be available when setup finishes",
        ["AI 已安装完成，请到「设置 → AI 与语义」建立索引"] = "AI is installed. Build the index in Settings → AI",
        ["AI 安装失败："] = "AI setup failed: ",
        ["已侦测到 NVIDIA 显卡，会安装显卡加速版。"] = "NVIDIA GPU found. The GPU version will be installed.",
        ["没有侦测到 NVIDIA 显卡，会安装处理器版；可以使用，但建立索引会慢很多。"] = "No NVIDIA GPU found. The CPU version will be installed. It works, but building the index is much slower.",
        ["还会安装微软 VC++ 运行组件到系统，Windows 会询问管理员权限。"] = "The Microsoft VC++ runtime will also be installed. Windows will ask for administrator permission.",
        ["授权提醒：GLAP 模型内含 Meta 的 SONAR 文字模型，部分版本限非商业使用。商业使用前请先确认授权。"] = "License note: the GLAP model contains Meta's SONAR text model, some versions of which are for non-commercial use only. Check the license before commercial use.",
        ["AI 异常"] = "AI error",
        ["立即增量更新索引"] = "Incremental update index",
        ["文件名"] = "File name",
        ["波形"] = "Waveform",
        ["时长"] = "Duration",
        ["声道"] = "Channels",
        ["位深"] = "Bit depth",
        ["采样率"] = "Sample rate",
        ["格式"] = "Format",
        ["描述"] = "Description",
        ["评分"] = "Rating",
        ["文件夹"] = "Folder",
        ["标签"] = "Tags",
        ["大小"] = "Size",
        ["显示/隐藏与自定义列表字段"] = "Show/hide & customize list columns",
        ["点击取消钉选此栏"] = "Click to unpin column",
        ["拖动调整列宽，双击恢复默认"] = "Drag to resize column, double-click to reset",
        ["取消钉选「{0}」"] = "Unpin \"{0}\"",
        ["钉选「{0}」保持在最前"] = "Pin \"{0}\" to front",
        ["（已钉选）"] = "(Pinned)",
        ["重设为默认字段"] = "Reset to default columns",
        ["至少保留一列显示"] = "Keep at least one visible column",
        ["拖动调整标题栏高度，双击恢复默认"] = "Drag to resize header height, double-click to reset",
        ["极紧"] = "Compact+",
        ["无法播放："] = "Cannot play: ",
        ["无法解码这个文件"] = "Unable to decode this file",
        ["点击定位｜拖动框选片段｜拉边缘微调｜拖出选区进 DAW｜Ctrl+滚轮缩放｜右键清除选区"] = "Click to seek | Drag to select | Drag edges to trim | Drag out to DAW | Ctrl+Wheel to zoom | Right-click to clear",
        ["最大化"] = "Maximize",
        ["还原"] = "Restore",
        ["最大化窗口"] = "Maximize window",
        ["还原窗口"] = "Restore window",
        ["窗口置顶：开（点一下取消）"] = "Always on top: On (click to turn off)",
        ["窗口置顶：关（点一下让声渊盖在别的软件上面）"] = "Always on top: Off (click to keep SounDrawde above other apps)",
        ["展开左栏（Ctrl+B）"] = "Show sidebar (Ctrl+B)",
        ["收起左栏（Ctrl+B）"] = "Hide sidebar (Ctrl+B)",
        ["展开左侧栏"] = "Show left sidebar",
        ["收起左侧栏"] = "Hide left sidebar",
        ["按名字过滤标签…"] = "Filter tags by name…",
        ["已收藏"] = "Favorited",
        ["确定将所有快捷键恢复为默认值吗？"] = "Reset all shortcuts to defaults?",
        ["（空）试听时不做额外处理"] = "(Empty) No extra processing during preview",
        ["（空）导出时就是原文件"] = "(Empty) Exports original file unchanged",
        ["存为 A"] = "Save A",
        ["存为 B"] = "Save B",
        ["对比"] = "Compare",
        ["拖出带效果：开"] = "Drag with FX: On",
        ["拖出带效果：关"] = "Drag with FX: Off",
        ["（不用预设）"] = "(No preset)",
        ["（未指定）"] = "(Unspecified)",
        ["（按文件名）"] = "(From file name)",
        ["（自定义…）"] = "(Custom…)",
        ["（只设一级，不细分）"] = "(Category only)",
        ["UCS 分类"] = "UCS Categories",
        ["选一个预设、拖动调色盘，或填一个 HEX。强调色、播放头、标签、选中态都会跟着变。"] = "Pick a preset, drag the color palette, or enter a HEX value. Accents, playhead, tags, and selections update live.",
        ["主题色调色盘"] = "Accent color picker",
        ["外部搜相似"] = "Similar by file",
        ["卡片视图"] = "Card view",
        ["列表视图"] = "List view",
        ["卡片"] = "Cards",
        ["列表"] = "List",
        ["拖动上方调整饱和度与明度；拖动或滚轮调整下方色相条"] = "Drag above for saturation & brightness; drag or scroll the hue bar below",
    };
}
