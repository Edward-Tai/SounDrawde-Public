using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SoundVault.App.Audio;
using SoundVault.App.Controls;
using SoundVault.App.Dialogs;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>试听与播放控制（拆分出来的，逻辑未改）</summary>
public partial class MainWindow
{
    private void Card_MouseUp(object sender, MouseButtonEventArgs e)
    {
        // 单击只负责选择（含 Ctrl / Shift 多选），不启动固定播放
        _canDrag = false;
    }
    private AssetItem? _lastPinnedItem;
    private AssetItem? _lastPlayingItem;

    private void SyncPinFlags()
    {
        if (_lastPinnedItem is not null && !ReferenceEquals(_lastPinnedItem, _pinned))
            _lastPinnedItem.IsPinned = false;
        if (_pinned is not null)
            _pinned.IsPinned = true;
        _lastPinnedItem = _pinned;
    }
    private void ShowDragGhost(string[] paths)
    {
        HideDragGhost();

        double total = 0;
        foreach (var p in paths)
        {
            var item = _all.FirstOrDefault(x => string.Equals(x.FilePath, p, StringComparison.OrdinalIgnoreCase));
            total += item?.DurationMs ?? 0;
        }

        string text = paths.Length == 1
            ? $"{Path.GetFileName(paths[0])}  ·  {Fmt(total)}"
            : $"{paths.Length} 个音效  ·  共 {Fmt(total)}";

        var box = new Border
        {
            Background = (Brush)FindResource("MenuBg"),
            BorderBrush = (Brush)FindResource("AccentBorder"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6, 10, 6),
            Child = new TextBlock
            {
                Text = text,
                FontSize = Typo.Side,
                Foreground = (Brush)FindResource("TextPrimary")
            }
        };

        var w = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            IsHitTestVisible = false,
            Focusable = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            Content = box
        };
        w.SourceInitialized += (_, _) => ApplyDragGhostWindowStyle(w);
        w.Show();
        _dragGhost = w;

        GetCursorPos(out var pt);
        w.Left = pt.x / VisualDpi - 12;
        w.Top = pt.y / VisualDpi + 18;

        _ghostTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _ghostTimer.Tick += (_, _) =>
        {
            if (_dragGhost is null) return;
            if (!GetCursorPos(out var p2)) return;
            _dragGhost.Left = p2.x / VisualDpi - 12;
            _dragGhost.Top = p2.y / VisualDpi + 18;
        };
        _ghostTimer.Start();
    }
    private void HideDragGhost()
    {
        _ghostTimer?.Stop();
        _ghostTimer = null;
        try { _dragGhost?.Close(); } catch { }
        _dragGhost = null;
    }

    private const int GhostGwlExStyle = -20;
    private const int GhostWsExTransparent = 0x00000020;
    private const int GhostWsExToolWindow = 0x00000080;
    private const int GhostWsExAppWindow = 0x00040000;
    private const int GhostWsExNoActivate = 0x08000000;

    /// <summary>為拖曳氣泡加上 WS_EX_TOOLWINDOW 與 WS_EX_NOACTIVATE，避免出現在 Alt+Tab 清單並防止搶焦點。</summary>
    private static void ApplyDragGhostWindowStyle(Window w)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            int style = GetGhostWindowLong(hwnd, GhostGwlExStyle);
            int next = (style | GhostWsExToolWindow | GhostWsExNoActivate | GhostWsExTransparent) & ~GhostWsExAppWindow;
            if (next != style) SetGhostWindowLong(hwnd, GhostGwlExStyle, next);
        }
        catch { }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetGhostWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetGhostWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    private void Card_MouseMove(object sender, MouseEventArgs e)
    {
        if (_hoverHoldAt is not null && !HoverHeld(e)) _hoverTimer.Start();      // 在同一張卡片上重新移動滑鼠
        if (!_canDrag || e.LeftButton != MouseButtonState.Pressed) return;

        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _pressPoint.X) < 4 && Math.Abs(p.Y - _pressPoint.Y) < 4) return;

        _canDrag = false;
        var paths = _selected.Count > 0
            ? _selected.Select(x => x.FilePath).ToArray()
            : _dragItem is null ? Array.Empty<string>() : new[] { _dragItem.FilePath };
        if (paths.Length == 0) return;

        _pinned = null;
        SyncPinFlags();
        _audio.Stop(30);
        SetPlaying(null);

        // 「已用」角标已去掉（用户不需要），拖出去只保留原本的拖拽行为

        // v1.0.4.3：拖出去时把这条音效的导出链烘进临时文件（可在效果页关掉）
        paths = PrepareDragPaths(paths);

        var data = new DataObject(DataFormats.FileDrop, paths);
        Log.Action("drag", $"out paths={paths.Length}", paths.Length == 1 ? paths[0] : null);
        ShowDragGhost(paths);
        try
        {
            DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Copy);
        }
        finally
        {
            HideDragGhost();
        }
    }
    /// <summary>鍵盤瀏覽當下的滑鼠位置；滑鼠沒真的移動前，捲到游標底下的卡片不算懸停。</summary>
    private Point? _hoverHoldAt;

    private void HoldHoverPreview()
    {
        _hoverTimer.Stop();
        _hoverHoldAt = Mouse.GetPosition(this);
    }

    /// <summary>滑鼠真的移動過就解除暫停。</summary>
    private bool HoverHeld(MouseEventArgs e)
    {
        if (_hoverHoldAt is not { } at) return false;
        if ((e.GetPosition(this) - at).Length < 1) return true;
        _hoverHoldAt = null;
        return false;
    }

    private void Card_MouseEnter(object sender, MouseEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AssetItem a) return;
        _hoverItem = a;
        _hoverTimer.Stop();
        if (HoverHeld(e)) return;
        _hoverTimer.Start();
    }
    private void HoverTick(object? sender, EventArgs e)
    {
        _hoverTimer.Stop();
        if (!_store.HoverPreview) return;      // 设置里关掉悬停试听
        if (_hoverItem is null || _pinned is not null) return;
        if (!_audio.Play(_hoverItem.FilePath, loop: true))
        {
            ReportPlayFailure(_hoverItem);
            return;
        }
        SetPlaying(_hoverItem);
    }

    /// <summary>播放失败时把原因说出来，别静默没反应。</summary>
    private void ReportPlayFailure(AssetItem? item)
    {
        string reason = _audio.LastError ?? Services.Lang.T("无法解码这个文件");
        string name = item?.DisplayName ?? "";
        SoundVault.App.Services.Log.Warn("播放", $"播放失败 {name} 原因={reason}");
        string msg = Services.Lang.T("无法播放：") + reason;
        PlayerLabel.Text = msg;
        PlayerLabel.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
        ShowToast(msg);
    }
    private void Card_MouseLeave(object sender, MouseEventArgs e)
    {
        _hoverTimer.Stop();
        if (_hoverItem is not null) _hoverItem.CursorPos = -1;
        _hoverItem = null;
        if (_pinned is not null) return;
        if (_scrubbing is not null) return;      // 正在拖动定位，别停
        _audio.Stop(70);
        SetPlaying(null);
        UpdatePlayIcon(false);
    }
    private void PlayPause_Click(object sender, RoutedEventArgs? e)
    {
        if (ReferenceEquals(sender, PlayBtn)) FocusKeyboard(true);
        var selected = _anchor ?? _selected.LastOrDefault();
        if (selected is null)
        {
            if (_pinned is not null && _audio.IsPlaying)
            {
                StopPlayback();
                return;
            }
            selected = _detailItem ?? _view.FirstOrDefault();
        }
        if (selected is null) return;

        if (ReferenceEquals(_pinned, selected) && _audio.IsPlaying)
        {
            StopPlayback();
            return;
        }

        if (ReferenceEquals(_detailItem, selected) && HasActiveDetailSelection(out _, out _))
        {
            PlayDetailSelection();
            return;
        }

        if (ReferenceEquals(_detailItem, selected) && _detailPosPinnedByCursor && _detailPosMs >= 0 && _detailPosMs < selected.DurationMs - 20)
        {
            _detailPosPinnedByCursor = false;
            OnDetailWaveSeek(_detailPosMs);
            return;
        }

        PlayAssetFromStart(selected);
    }

    private void ReplaySelected()
    {
        var target = _anchor ?? _selected.LastOrDefault() ?? _pinned ?? _view.FirstOrDefault();
        if (target is null) return;
        PlayAssetFromStart(target);
    }

    private void PlayAssetFromStart(AssetItem target)
    {
        _pinned = target;
        if (!_audio.Play(target.FilePath, loop: true))
        {
            _pinned = null;
            ReportPlayFailure(target);
            UpdatePlayIcon(false);
            SyncPinFlags();
            return;
        }
        if (target.AiClipStartSec is double startSec && startSec > 0.05)
        {
            double ms = startSec * 1000.0;
            _audio.SeekFileMs(ms);
            if (ReferenceEquals(_detailItem, target))
            {
                _detailPosMs = ms;
                DetailWave.PlayheadMs = ms;
            }
        }
        SetPlaying(target);
        UpdatePlayIcon(true);
        SyncPinFlags();
        PlayerLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        if (ReferenceEquals(_detailItem, target))
            PlayerLabel.Text = target.DisplayName;
    }

    private void StopPlayback()
    {
        _pinned = null;
        _detailPosPinnedByCursor = false;
        _audio.Stop(60);
        SetPlaying(null);
        UpdatePlayIcon(false);
        SyncPinFlags();
    }
    private void SetPlaying(AssetItem? a)
    {
        if (a is not null)                            // #23：记一笔播放历史
        {
            _store.Touch(a.FilePath);
        }

        if (_lastPlayingItem is not null && !ReferenceEquals(_lastPlayingItem, a))
            _lastPlayingItem.IsPlaying = false;
        if (a is not null)
            a.IsPlaying = true;
        _lastPlayingItem = a;

        if (!ReferenceEquals(_nowPlaying, a) && _nowPlaying is not null) _nowPlaying.Playhead = -1;
        _nowPlaying = a;

        if (a is null)
        {
            if (_detailItem is not null)
            {
                UpdatePlayerHeader(_detailItem);
                DetailWave.PlayheadMs = -1;
                PlayerTime.Text = $"00:00.00 / {Fmt(_detailItem.DurationMs)}";
            }
            else
            {
                UpdatePlayerHeader(null);
                DetailWave.PlayheadMs = -1;
                PlayerTime.Text = "00:00.00 / 00:00.00";
            }
            _lastTime = "";
            StopFrames();
        }
        else
        {
            UpdatePlayerHeader(a);
            if (!ReferenceEquals(_detailItem, a))
            {
                _detailItem = a;
                EnsurePeaksLoaded(a);
                DetailWave.SetMonoValues(a.PeaksBytes is { Length: > 0 } pb ? WavReader.QuantizedToFloats(pb) : Array.Empty<float>());
                RequestDetailStereoWaveform(a);
                DetailWave.DurationMs = a.DurationMs;
                DetailWave.InMs = 0;
                DetailWave.OutMs = 0;
            }
            _lastTime = "";
            StartFrames();
        }
    }
    internal void Wave_MouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not AssetItem a) return;
        double w = fe.ActualWidth;
        if (w <= 0) return;

        double frac = Math.Clamp(e.GetPosition(fe).X / w, 0, 1);
        a.CursorPos = frac;

        // 按住左键拖动 = 连续定位（限到 ~30fps，别把解码器打爆）
        if (_scrubbing is null || !ReferenceEquals(_scrubbing, a)) return;
        if (e.LeftButton != MouseButtonState.Pressed) return;

        double now = _glowClock.Elapsed.TotalMilliseconds;
        if (now - _lastScrubMs < 33) return;
        _lastScrubMs = now;

        SeekTo(a, fe, e.GetPosition(fe).X);
    }
    internal void Wave_MouseLeave(object sender, MouseEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is AssetItem a) a.CursorPos = -1;
        // 注意：这里不清 _scrubbing —— 拖动时指针常常会短暂离开元素，
        // 清早了会被"鼠标离开卡片就停播"的逻辑打断。松手时 Wave_MouseUp 会清。
    }
    internal void Wave_LostCapture(object sender, MouseEventArgs e)
    {
        _scrubbing = null;
        _scrubTarget = null;
    }
    internal void Wave_Seek(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not AssetItem a) return;
        e.Handled = true;
        _canDrag = false;
        if (a.IsMissing) return;

        _scrubbing = a;
        _scrubTarget = fe;
        _lastScrubMs = -1000;
        try { fe.CaptureMouse(); } catch { }

        SeekTo(a, fe, e.GetPosition(fe).X);
    }
    internal void Wave_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_scrubTarget is not null)
        {
            try { _scrubTarget.ReleaseMouseCapture(); } catch { }
        }
        _scrubbing = null;
        _scrubTarget = null;
    }
    private void SeekTo(AssetItem a, FrameworkElement fe, double x)
    {
        double w = fe.ActualWidth;
        if (w <= 0) return;

        double frac = Math.Clamp(x / w, 0, 0.999);
        double dur = a.DurationMs > 0 ? a.DurationMs : _audio.LengthMs;
        if (dur <= 0) return;
        double ms = dur * frac;

        if (ReferenceEquals(_nowPlaying, a) && _audio.IsPlaying)
        {
            _audio.SeekFileMs(ms);
        }
        else
        {
            _pinned = null;
            SyncPinFlags();
            if (!_audio.Play(a.FilePath, loop: true, startMs: ms, endMs: dur)) return;
            SetPlaying(a);
        }

        a.Playhead = frac;
        a.CursorPos = frac;

        // 卡片波形上点的位置也同步给底部大波形，I/O 才能取到
        if (ReferenceEquals(a, _detailItem)) SyncDetailPos(ms);
        _lastTime = "";
        PlayerTime.Text = $"{Fmt(ms)} / {Fmt(dur)}";
    }
    private void UpdatePlayIcon(bool playing) =>
        PlayIcon.Text = playing ? "\uE769" : "\uE768";
}
