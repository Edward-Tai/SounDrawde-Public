using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SoundVault.App;

public partial class MainWindow
{
    /// <summary>
    /// 自测入口（只在设了环境变量时才动）：
    ///   SV_FX_SHOT=&lt;png&gt;           把主窗口渲染成 PNG（+ 打印关键控件实际尺寸）
    ///   SV_FX_SHOT_TAB=fx|info|tags 截图前切到哪个右栏页，默认 fx
    ///   SV_SETTINGS_TEST=1          自动构造并显示设置窗口（查"点设置卡死"用）
    /// </summary>
    internal void RunFxShotProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_SETTINGS_TEST") == "1") RunSettingsTest();
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SV_FX_SHOT"))) RunWindowShot();
    }

    private void RunSettingsTest()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };

        timer.Tick += (_, _) =>
        {
            timer.Stop();

            try
            {
                Services.Log.Info("自测", "① 准备构造 SettingsDialog");
                var dlg = new SoundVault.App.Dialogs.SettingsDialog(Services.Store.Load(), true, _ => { });
                Services.Log.Info("自测", "② SettingsDialog 构造完成");

                // 逐个元素试着量一遍，找出到底谁的高度值坏了
                foreach (var node in Walk(dlg.Content as DependencyObject).Skip(1))
                {
                    try
                    {
                        if (node is FrameworkElement fe0)
                        {
                            fe0.Measure(new Size(600, 600));
                        }
                    }
                    catch (Exception ex0)
                    {
                        var fe = node as FrameworkElement;
                        var setterText = "";

                        if (fe?.Style is System.Windows.Style st)
                        {
                            foreach (Setter s in st.Setters)
                                setterText += s.Property?.Name + "=" + (s.Value ?? "null") + "; ";
                        }

                        var chain = "";
                        for (var p2 = System.Windows.LogicalTreeHelper.GetParent(node); p2 is not null; p2 = System.Windows.LogicalTreeHelper.GetParent(p2))
                            chain += p2.GetType().Name + (p2 is FrameworkElement f2 && !string.IsNullOrEmpty(f2.Name) ? "#" + f2.Name : "") + " < ";

                        Services.Log.Warn("自测", $"坏元素：{node.GetType().Name} name={fe?.Name} 祖链={chain} " +
                                                  $"styleKey={fe?.Style?.TargetType.Name} setters=[{setterText}] " +
                                                  $"HeightLocal={fe?.ReadLocalValue(FrameworkElement.HeightProperty)} :: {ex0.Message}");
                        continue;
                    }
                }

                dlg.Show();
                Services.Log.Info("自测", "③ SettingsDialog 已显示");
            }
            catch (Exception ex) { Services.Log.Warn("自测", "SettingsDialog 失败：" + ex); }
        };

        timer.Start();
    }

    private static System.Collections.Generic.IEnumerable<DependencyObject> Walk(DependencyObject? root)
    {
        if (root is null) yield break;

        yield return root;

        var n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);

        for (int i = 0; i < n; i++)
            foreach (var c in Walk(System.Windows.Media.VisualTreeHelper.GetChild(root, i))) yield return c;
    }

    private void RunWindowShot()
    {
        var path = Environment.GetEnvironmentVariable("SV_FX_SHOT")!;
        var tab = Environment.GetEnvironmentVariable("SV_FX_SHOT_TAB") ?? "fx";

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };

        timer.Tick += (_, _) =>
        {
            timer.Stop();

            try
            {
                if (_all.Count == 0) { GlobalSearchItems(); InvalidateViewSig(); LoadAllView(); }

                if (_all.Count > 0)
                {
                    _selected.Clear();
                    _selected.Add(_all[0]);
                    SyncSelection();
                    ShowDetail(_all[0]);
                    ShowDetailTab(tab, save: false);
                }

                var again = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };

                again.Tick += (_, _) =>
                {
                    again.Stop();

                    try
                    {
                        UpdateLayout();

                        var w = (int)Math.Max(900, ActualWidth);
                        var h = (int)Math.Max(600, ActualHeight);

                        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                        bmp.Render(this);

                        var enc = new PngBitmapEncoder();
                        enc.Frames.Add(BitmapFrame.Create(bmp));

                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        using var fs = File.Create(path);
                        enc.Save(fs);

                        Services.Log.Info("自测", "界面截图 → " + path);

                        foreach (var name in new[] { "FxDragApplyPill", "FxPreviewLenBtn", "FxPreviewBtn", "SidebarToggleBtn" })
                        {
                            if (FindName(name) is FrameworkElement fe)
                                Services.Log.Info("自测", $"{name}: H={fe.ActualHeight:0.#} W={fe.ActualWidth:0.#}");
                        }
                    }
                    catch (Exception ex) { Services.Log.Warn("自测", "截图失败", ex); }
                };

                again.Start();
            }
            catch (Exception ex) { Services.Log.Warn("自测", "截图准备失败", ex); }
        };

        timer.Start();
    }
}
