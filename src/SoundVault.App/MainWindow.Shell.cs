using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using SoundVault.App.Dialogs;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 外壳：托盘常驻、开机自启、界面语言。
/// </summary>
public partial class MainWindow
{
    private Tray? _tray;
    private bool _quitting;

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        InitShell();
        _ = CheckUpdateOnStartAsync();
    }

    /// <summary>
    /// 后台/无人值守模式（`SV_BACKGROUND=1`）：起窗但不抢焦点、不弹到前台。
    /// 给自动化自测用 —— 我在你电脑上跑验证时不应该把窗口顶到你面前。
    /// </summary>
    private static bool BackgroundMode => Environment.GetEnvironmentVariable("SV_BACKGROUND") == "1";
    private void InitShell()
    {
        try
        {
            if (BackgroundMode)
            {
                ShowActivated = false;
                ShowInTaskbar = false;
                WindowState = WindowState.Minimized;
                Log.Info("外壳", "后台模式：不激活、不进任务栏");
            }

            Lang.Set(_store.LangCode);
            // 可攜版會被帶到別台電腦：以那台電腦實際的登錄狀態為準，啟動時不主動寫登錄檔
            if (AppPaths.Portable) _store.AutostartEnabled = Autostart.IsEnabled();
            else Autostart.Set(_store.AutostartEnabled);
            ApplyShellSettings();
            InitSemantic();

            Closing += (_, e) =>
            {
                if (_quitting || !_store.TrayEnabled) return;
                e.Cancel = true;
                HideToTray();
            };
            Closed += (_, _) => CleanupShellOnClose();

            // SV_PILL_TEST=1：等价于用户点一下 AI 状态胶囊
            if (Environment.GetEnvironmentVariable("SV_PILL_TEST") == "1")
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    Services.Log.Info("自测", "模拟点击 AI 胶囊");
                    try { StartSemantic(); }
                    catch (Exception ex) { Services.Log.Error("自测", "胶囊点击抛异常", ex); }
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            // 自测（SV_TRANSLATE_TEST=1）：把翻译对话框打开，方便截图核对引擎区布局
#if DEBUG
            // SV_SHOT=<目录>：窗口挪到屏幕外，给 README 生成当前版本截图
            if (Environment.GetEnvironmentVariable("SV_SHOT") is { Length: > 0 } shotDir)
                Dispatcher.BeginInvoke(new Action(() => RunShotMode(shotDir)), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (Environment.GetEnvironmentVariable("SV_TRANSLATE_TEST") == "1")
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    var items = _all.Take(3).ToList();
                    if (items.Count > 0) Dialogs.TranslateDialog.Ask(this, items, _store)?.Show();
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (Environment.GetEnvironmentVariable("SV_TABS_TEST") == "1")
                Dispatcher.BeginInvoke(new Action(() => RunTabsProbe()), System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            // 自测（SV_DRAG_PROBE=1）：在窗口正中放一块"影子卡片"，确认 DragLayer 真的能画出来
            if (Environment.GetEnvironmentVariable("SV_DRAG_PROBE") == "1")
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    var dummy = new System.Windows.Controls.Border
                    {
                        Width = 220,
                        Height = 120,
                        CornerRadius = new CornerRadius(10),
                        Background = (System.Windows.Media.Brush)FindResource("AccentSoft"),
                        BorderBrush = (System.Windows.Media.Brush)FindResource("Accent"),
                        BorderThickness = new Thickness(2),
                        Child = new System.Windows.Controls.TextBlock
                        {
                            Text = "影子卡片自测",
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                            FontSize = 16
                        }
                    };

                    dummy.Measure(new Size(220, 120));
                    dummy.Arrange(new Rect(0, 0, 220, 120));

                    var probe = new Controls.CardGhost(dummy, DragLayer);
                    probe.Show(new Point(ActualWidth / 2, ActualHeight / 2));

                    Log.Info("自测", $"影子卡片探针 layervis={DragLayer?.Visibility} 子项={DragLayer?.Children.Count} 尺寸={DragLayer?.ActualWidth:0}x{DragLayer?.ActualHeight:0}");
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
#endif

            Log.Info("外壳", $"托盘={_store.TrayEnabled} 自启={_store.AutostartEnabled} 语言={Lang.Effective}");
        }
        catch (Exception ex)
        {
            Log.Warn("外壳", "初始化失败", ex);
        }
    }

    /// <summary>设置改过之后重新套一遍。</summary>
    private void ApplyShellSettings()
    {
        if (_store.TrayEnabled)
        {
            if (_tray is null)
            {
                _tray = new Tray();
                _tray.Install(this, RestoreFromTray, QuitApp);
            }
        }
        else
        {
            _tray?.Dispose();
            _tray = null;
        }

        Lang.Set(_store.LangCode);
        Lang.ApplyTo(this);

        // 空态、卡片这些是稍后才建出来的，等一拍再补套一次
        Dispatcher.BeginInvoke(new Action(() => Lang.ApplyTo(this)),
            System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private void HideToTray()
    {
        Hide();
        Log.Info("外壳", "收进托盘");
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void CleanupShellOnClose()
    {
        _tray?.Dispose();
        _tray = null;
    }

    private void QuitApp()
    {
        _quitting = true;
        CleanupShellOnClose();
        Application.Current.Shutdown();
    }
}
