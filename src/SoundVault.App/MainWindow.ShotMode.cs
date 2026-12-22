using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 截图模式（`SV_SHOT=输出目录`）：为 README / 商店页生成当前版本的界面截图。
///
/// 关键做法：窗口**放到屏幕外**（Left = -6000）再正常显示 ——
/// 这样布局和渲染都是真实的（不像最小化那样画不出内容），但不会出现在屏幕上打扰人。
/// 渲染用 RenderTargetBitmap，按 1.5 倍缩放输出，文字清晰。
/// </summary>
public partial class MainWindow
{
    private async void RunShotMode(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);

            // ① 挪到屏幕外，正常显示（不走最小化，否则渲染是空的）
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -6000;
            Top = 60;
            Width = 1440;
            Height = 900;
            WindowState = WindowState.Normal;
            ShowActivated = false;
            ShowInTaskbar = false;
            Show();

            await Task.Delay(1200);
            UpdateLayout();

            // ② 选一条素材、打开右栏详细信息
            if (_all.Count == 0) { GlobalSearchItems(); InvalidateViewSig(); LoadAllView(); }

            await Task.Delay(600);

            if (_all.Count > 0)
            {
                _selection.SelectOnly(_all[0]);
                ApplySelection();
            }

            if (!_detailOpen) OpenDetail();
            ShowDetailTab("info");
            UpdateLayout();
            await Task.Delay(800);

            Shot(dir, "01-库视图.png");
            Shot(dir, "09-详情栏.png");

            // ③ 列表视图
            try { _listMode = true; ApplyViewMode(); } catch { }
            UpdateLayout();
            await Task.Delay(700);
            Shot(dir, "10-列表视图.png");

            // ④ 效果台
            try { _listMode = false; ApplyViewMode(); } catch { }
            ShowDetailTab("fx");
            UpdateLayout();
            await Task.Delay(900);
            Shot(dir, "13-效果台.png");

            // ⑤ UCS 分类
            ShowDetailTab("info");
            ShowSidePane("ucs");
            UpdateLayout();
            await Task.Delay(800);
            Shot(dir, "14-UCS分类.png");

            // ⑥ 设置 → AI 与语义
            try
            {
                var dlg = new Dialogs.SettingsDialog(_store, _isDark, _ => { }) { Owner = this };
                dlg.WindowStartupLocation = WindowStartupLocation.Manual;
                dlg.Left = -6000;
                dlg.Top = 60;
                dlg.Show();
                await Task.Delay(700);

                // 直接跳到第 6 页（AI 与语义）
                var nav = dlg.FindName("Nav6") as FrameworkElement;
                nav?.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                    System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount,
                    System.Windows.Input.MouseButton.Left)
                { RoutedEvent = System.Windows.Input.Mouse.MouseDownEvent });

                await Task.Delay(900);
                ShotWindow(dlg, Path.Combine(dir, "15-AI与语义.png"));
                dlg.Close();
            }
            catch (Exception ex) { Log.Warn("截图", "设置页截图失败", ex); }

            Log.Info("截图", "完成 → " + dir);
        }
        catch (Exception ex)
        {
            Log.Warn("截图", "失败", ex);
        }
        finally
        {
            try { File.WriteAllText(Path.Combine(dir, "done.txt"), DateTime.Now.ToString("s")); } catch { }
        }
    }

    private void Shot(string dir, string name) => ShotWindow(this, Path.Combine(dir, name));

    /// <summary>把窗口渲染成 PNG（1.5 倍），不依赖屏幕截图。</summary>
    private static void ShotWindow(Window w, string path)
    {
        try
        {
            w.UpdateLayout();

            double scale = 1.5;
            int pw = Math.Max(1, (int)Math.Round(w.ActualWidth * scale));
            int ph = Math.Max(1, (int)Math.Round(w.ActualHeight * scale));

            var rtb = new RenderTargetBitmap(pw, ph, 96 * scale, 96 * scale, PixelFormats.Pbgra32);

            // 先铺一层底色，避免透明背景在 README 里发黑
            var dv = new DrawingVisual();

            using (var dc = dv.RenderOpen())
            {
                var bg = (Brush)(w.TryFindResource("WindowBg") ?? Brushes.Black);
                dc.DrawRectangle(bg, null, new Rect(0, 0, w.ActualWidth, w.ActualHeight));
            }

            rtb.Render(dv);
            rtb.Render(w);

            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));

            using var fs = File.Create(path);
            enc.Save(fs);
        }
        catch (Exception ex)
        {
            Log.Warn("截图", "渲染失败 " + Path.GetFileName(path) + "：" + ex.Message);
        }
    }
}
