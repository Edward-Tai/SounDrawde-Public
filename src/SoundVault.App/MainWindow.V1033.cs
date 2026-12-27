using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 列表视图、常用搜索词、排序方向记忆、输入法组字保护。
/// </summary>
public partial class MainWindow
{
    private bool _listMode;

    /// <summary>列表视图名称列的像素宽度（绑定到行模板的列宽）。</summary>
    public static readonly DependencyProperty NameColWidthPxProperty =
        DependencyProperty.Register(nameof(NameColWidthPx), typeof(double), typeof(MainWindow),
            new PropertyMetadata(220.0, OnNameColWidthChanged));

    /// <summary>名称列宽一变就同步给全局绑定源（行模板绑的是 Layout.Current，不绑窗口）。</summary>
    private static void OnNameColWidthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is double w && w > 0) Services.Layout.Current.NameColWidth = w;
    }

    public double NameColWidthPx
    {
        get => (double)GetValue(NameColWidthPxProperty);
        set => SetValue(NameColWidthPxProperty, value);
    }

    // ── 列表视图 ─────────────────────────────────────────────

    private void ApplyViewMode()
    {
        var itemsPanel = (ItemsPanelTemplate)FindResource(_listMode ? "AssetListPanelTpl" : "AssetGridPanelTpl");
        var itemTemplate = (DataTemplate)FindResource(_listMode ? "AssetRowTpl" : "AssetCardTpl");

        AssetList.ItemsPanel = itemsPanel;
        AssetList.ItemTemplate = itemTemplate;

        if (ViewCardBtn is not null) ViewCardBtn.Tag = _listMode ? "off" : "on";
        if (ViewListBtn is not null) ViewListBtn.Tag = _listMode ? "on" : "off";

        SyncListHeaderVisibility();
    }

    private void ViewCard_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!_listMode) return;
        _listMode = false;
        _store.ListView = false;
        _store.Save();
        ApplyViewMode();
    }

    private void ViewList_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_listMode) return;
        _listMode = true;
        _store.ListView = true;
        _store.Save();
        ApplyViewMode();
    }

    /// <summary>名称列宽的上限：要留够波形的位置（播放钮 27 + 时长 44 + 格式 40 + 星星 92 + 心 22 + 边距 24 + 波形最少 160）。</summary>
    private double ClampNameWidth(double w)
    {
        // 用列表实际宽度算（容器可能是回收的旧容器，宽度是旧的，不能信）
        double rowW = Math.Max(0, AssetList.ActualWidth - 30 - 12);

        const double fixedCols = 27 + 44 + 40 + 92 + 22 + 24;   // 播放钮/时长/格式/星星/心/右边距
        const double rowPadding = 12;                            // 行 Border 的 Padding="6,0"
        const double waveMin = 190;                              // 波形保底

        double maxW = Math.Max(120, rowW - fixedCols - rowPadding - waveMin);
        return Math.Clamp(w, 90, Math.Min(620, maxW));
    }

    /// <summary>列表宽度变了：保留給診斷探針呼叫；多欄寬度由標題列自由控制。</summary>
    private void OnAssetListSizeChanged(object sender, SizeChangedEventArgs e)
    {
    }

    
    private static Grid? FindRowGrid(DependencyObject root)
    {
        int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is Grid g && g.ColumnDefinitions.Count >= 7) return g;
            var hit = FindRowGrid(child);
            if (hit is not null) return hit;
        }
        return null;
    }

    // ── 尺寸联动自测（SV_RESIZE_TEST=1）─────────────────────

    /// <summary>
    /// 把左栏从 244 连续拖到 420，同时记录 AssetList 与第一张卡的实际宽度。
    /// 用来证明"改宽度 → 波形跟着重算"是一条连续曲线，而不是跳一下。
    /// </summary>
    private void RunResizeProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_RESIZE_TEST") != "1") return;

        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(40)
        };
        int step = 0;
        timer.Tick += (_, _) =>
        {
            step++;
            double w = 244 + step * 18;
            SidebarColumn.Width = new GridLength(w);

            double listW = AssetList.ActualWidth;
            double cardW = 0;
            if (AssetList.ItemContainerGenerator.ContainerFromIndex(0) is FrameworkElement c)
                cardW = c.ActualWidth;

            Log.Info("测试", $"step={step:00} sidebar={w:0} list={listW:0} card={cardW:0}");

            if (step >= 10) timer.Stop();
        };
        timer.Start();
    }

    /// <summary>把第一行手柄的屏幕坐标写进日志（SV_GRIP_LOG=1）。</summary>
    private void LogGripAnchor()
    {
        if (Environment.GetEnvironmentVariable("SV_GRIP_LOG") != "1") return;

        int tries = 0;
        var retry = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        retry.Tick += (_, _) =>
        {
            if (++tries > 25) { retry.Stop(); Services.Log.Info("拖手柄", "首行一直没出来"); return; }

            var c0 = AssetList.ItemContainerGenerator.ContainerFromIndex(0) as FrameworkElement;
            if (c0 is null || c0.ActualWidth <= 0) return;
            retry.Stop();

            var wv = FindFirstWave(AssetList);

            var origin = c0.PointToScreen(new Point(0, 0));
            Services.Log.Info("拖手柄", $"首行屏幕原点=({origin.X:0},{origin.Y:0}) 宽={c0.ActualWidth:0} 高={c0.ActualHeight:0} 名称宽={_store.NameColWidth:0}");
            if (wv is not null)
            {
                var wo = wv.PointToScreen(new Point(0, 0));
                Services.Log.Info("拖手柄", $"波形屏幕原点=({wo.X:0},{wo.Y:0}) 宽={wv.ActualWidth:0}");
            }

            // v1.0.4：逐行量手柄的纵向位置 —— 「切文件夹后手柄位置不一致」就是靠这几行数字定的
            // 库根只有几个音频时，先钻到文件最多的那个子文件夹里再量，样本才够
            if (AssetList.Items.Count < 6 && _subFolders.Count > 0)
            {
                var big = _subFolders.OrderByDescending(f => f.FileCount).FirstOrDefault();
                if (big is not null)
                {
                    OpenFolder(big);
                    var later = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
                    later.Tick += (_, _) =>
                    {
                        later.Stop();
                        Services.Log.Info("手柄行", $"钻到文件夹「{big.Name}」后行数={AssetList.Items.Count} 列表模式={_listMode}");
                        LogGripRows();
                    };
                    later.Start();
                    return;
                }
            }

            LogGripRows();
        };
        retry.Start();
    }

    /// <summary>把前 6 行里那两根 1px 竖线的 Y/高度记下来（SV_GRIP_LOG=1 时用）。</summary>
    private void LogGripRows()
    {
        int n = Math.Min(6, AssetList.Items.Count);
        for (int i = 0; i < n; i++)
        {
            if (AssetList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement row) continue;

            // 行 Grid 的第 2 列就是「名称列」，它的实际宽度决定手柄的横向位置
            double colW = -1;
            var rg = FindRowGrid(row);
            if (rg is not null && rg.ColumnDefinitions.Count > 1) colW = rg.ColumnDefinitions[1].ActualWidth;

            Services.Log.Info("手柄行",
                $"row{i} 行高={row.ActualHeight:0} 名称列宽={colW:0.0} DP={NameColWidthPx:0} Layout={Services.Layout.Current.NameColWidth:0}");
        }
    }

    private static void CollectThinBars(DependencyObject root, List<FrameworkElement> found)
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualWidth <= 1.6 && fe.ActualHeight > 1)
                found.Add(fe);
            CollectThinBars(child, found);
        }
    }

    /// <summary>找行里承载名称列的那个 Border（Cursor=SizeWE 的父级，宽度绑定 NameColWidthPx）。</summary>
    private static System.Windows.Controls.Border? FindNameColBorder(DependencyObject root)
    {
        int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.Controls.Border bd &&
                bd.ReadLocalValue(FrameworkElement.WidthProperty) != DependencyProperty.UnsetValue &&
                bd.Cursor == System.Windows.Input.Cursors.SizeWE)
                return bd;

            var hit = FindNameColBorder(child);
            if (hit is not null) return hit;
        }
        return null;
    }

    // ── 波形截断自测（SV_WAVE_TEST=1）─────────────────────

    private void RunWaveProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_WAVE_TEST") != "1") return;

        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        int step = 0;
        timer.Tick += (_, _) =>
        {
            step++;
            double w = ClampNameWidth(step <= 5 ? 220 : 420);   // 前半段窄名字，后半段宽名字（走真实夹取）
            _store.NameColWidth = w;
            NameColWidthPx = w;

            var wv = FindFirstWave(AssetList);
            if (wv is not null)
                Services.Log.Info("波形", $"step={step:00} name={w:0} row={(AssetList.ItemContainerGenerator.ContainerFromIndex(0) as FrameworkElement)?.ActualWidth:0} view={wv.ActualWidth:0.0} geo={wv.BarsWidth:0.0} lastBar={wv.LastBarRight:0.0}");

            if (step >= 10) timer.Stop();
        };
        timer.Start();
    }

    /// <summary>在可视化树里找第一个 WaveformView。</summary>
    private static Controls.WaveformView? FindFirstWave(DependencyObject root)
    {
        int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is Controls.WaveformView wv) return wv;
            var hit = FindFirstWave(child);
            if (hit is not null) return hit;
        }
        return null;
    }

    // ── 手柄拖动模拟（SV_GRIP_SIM=1）：不用鼠标，直接走同一条代码路径 ──

    private void RunGripSim()
    {
        if (Environment.GetEnvironmentVariable("SV_GRIP_SIM") != "1") return;

        int step = 0;
        double want = 220;
        int delay = int.TryParse(Environment.GetEnvironmentVariable("SV_GRIP_SIM_DELAY_MS"), out var d) ? d : 0;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) =>
        {
            step++;
            want += 20;

            double w = ClampNameWidth(want);
            _store.NameColWidth = w;
            NameColWidthPx = w;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                var c0 = AssetList.ItemContainerGenerator.ContainerFromIndex(0) as FrameworkElement;
                var wv = FindFirstWave(AssetList);
                if (c0 is null || wv is null) return;

                double rowW = c0.ActualWidth;
                double wave = wv.ActualWidth;
                double lastBar = wv.LastBarRight;
                double total = 12 + 27 + w + wave + 44 + 40 + 92 + 24;

                string verdict = total <= rowW + 0.6 && lastBar >= wave - 8 ? "OK" : "溢出或柱子没铺满";
                Services.Log.Info("模拟拖手柄",
                    $"step={step:00} want={want:0} name={w:0} row={rowW:0} wave={wave:0} lastBar={lastBar:0} total={total:0} -> {verdict}");
            }), System.Windows.Threading.DispatcherPriority.Background);

            if (step >= 20) timer.Stop();
        };

        var start = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(1, delay)) };
        start.Tick += (_, _) => { start.Stop(); timer.Start(); };
        start.Start();
    }

    // ── 常用搜索词 ───────────────────────────────────────────

    private void RefreshQuickTerms()
    {
        QuickTermsBar.ItemsSource = null;
        QuickTermsBar.ItemsSource = _store.QuickTerms;
    }
    // ── 排序方向记忆 ─────────────────────────────────────────

    private static readonly string[] SortKeys = { "name", "dur", "star", "mru" };
    /// <summary>切到某个排序键时，用它自己上次的方向（没记过就用默认：名称升序、其它降序）。</summary>
    private bool RecallSortDir(int mode)
    {
        if (mode < 0 || mode >= SortKeys.Length) return false;
        if (_store.SortDirs.TryGetValue(SortKeys[mode], out var desc)) return desc;
        return mode != 0;      // 名称默认升序，时长/评分/导入默认降序
    }
}
