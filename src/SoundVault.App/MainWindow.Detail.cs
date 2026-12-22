using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SoundVault.App.Audio;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 右侧详情栏：选中单个音效时展开，显示规格、评分、收藏、标签。
/// 剪辑软件投递不在这里，方案见 剪辑软件联动-待做方案.md。
/// </summary>
public partial class MainWindow
{
    private AssetItem? _detailItem;
    private CancellationTokenSource? _stereoWaveCts;
    // 和声仓一致：只标一侧时另一侧留空，取范围时按 0 / 总长补足
    private double? _selInMs, _selOutMs;
    /// <summary>详情栏波形上的播放头位置（点波形 / 播放中都会更新）。I/O 就是按它取点。</summary>
    private double _detailPosMs = -1;
    private bool _detailPosPinnedByCursor;
    private bool _detailOpen;
    private double[] _detailTransients = Array.Empty<double>();
    private int _transientGen;
    private System.Threading.CancellationTokenSource? _transientCts;

    private void CancelDetailTransients()
    {
        var old = _transientCts;
        _transientCts = null;
        try { old?.Cancel(); old?.Dispose(); } catch { }
    }

    private void ShowDetail(AssetItem? item)
    {
        // v1.0.4.3：切到别的音效时，把上一条的效果链存起来（item 可能是 null，先判空）
        if (_detailItem is not null && item is not null &&
            !string.Equals(_detailItem.FilePath, item.FilePath, StringComparison.OrdinalIgnoreCase))
            SaveFxChainsFor(_detailItem.FilePath);

        _detailItem = item;

        if (item is null)
        {
            RefreshDetailTransients(null, null);
            ReapplyDetailPanes();
            ShowDetailEmpty();
            return;
        }

        // 选中之后按当前页签再走一遍完整流程：否则当启动时页签已经是「效果」，
        // 面板只被"显示"出来、没有铺内容（owner 反馈：第一次点音效右栏是空的）
        ShowDetailTab(_detailTab, save: false);
        ReapplyDetailPanes();

        DetailName.Text = item.DisplayName;
        DetailPath.Text = item.FilePath;
        DetailPath.ToolTip = item.FilePath;

        DetailWhere.Text = DescribeWhere(item);

        DetailFormat.Text = string.IsNullOrEmpty(item.Extension)
            ? "—"
            : item.Extension.TrimStart('.').ToUpperInvariant();
        DetailDuration.Text = FormatDuration(item.DurationMs);
        DetailRate.Text = item.SampleRate > 0 ? $"{item.SampleRate / 1000.0:0.#} kHz" : "—";
        DetailBits.Text = item.Bits > 0 ? $"{item.Bits} bit" : "—";
        DetailChannels.Text = item.Channels switch { 1 => "单声道", 2 => "立体声", > 2 => $"{item.Channels} 声道", _ => "—" };
        DetailSize.Text = item.SizeBytes > 0 ? FormatSizeBytes(item.SizeBytes) : FormatSize(item.FilePath);
        UpdateDetailAcousticUi(item);

        // 选区：换条目默认清空；若带有 AI 命中变体区间则自动标出方便试听与拖出
        _selInMs = _selOutMs = null;
        _detailPosMs = -1;
        _detailPosPinnedByCursor = false;
        DetailWave.ResetView();
        UpdateWaveZoomUi(1.0);
        UpdatePlayerHeader(item);
        EnsurePeaksLoaded(item);
        var detailPeaks = item.PeaksBytes is { Length: > 0 } pb ? WavReader.QuantizedToFloats(pb) : Array.Empty<float>();
        DetailWave.SetMonoValues(detailPeaks);
        RequestDetailStereoWaveform(item);
        DetailWave.DurationMs = item.DurationMs;
        DetailWave.InMs = 0;
        DetailWave.OutMs = 0;
        DetailWave.PlayheadMs = ReferenceEquals(_nowPlaying, item) && _audio.IsPlaying ? _audio.PositionMs : -1;
        RefreshDetailTransients(item, detailPeaks);
        if (item.AiClipStartSec is double sSec && item.AiClipEndSec is double eSec && eSec > sSec && item.DurationMs > 0)
        {
            double inMs = Math.Clamp(sSec * 1000.0, 0, item.DurationMs);
            double outMs = Math.Clamp(eSec * 1000.0, inMs + 20, item.DurationMs);
            _selInMs = inMs;
            _selOutMs = outMs;
            DetailWave.InMs = inMs;
            DetailWave.OutMs = outMs;
            DetailWave.PlayheadMs = inMs;
            _detailPosMs = inMs;
        }
        UpdateSelText();

        DetailStars.Value = item.Rating;
        UpdateFavButton(item);
        RefreshDetailTags(item);
        ShowUcsEditor(item);

        DetailWave.InOutChanged -= OnDetailWaveChanged;
        DetailWave.InOutChanged += OnDetailWaveChanged;
        DetailWave.SeekRequested -= OnDetailWaveSeek;
        DetailWave.SeekRequested += OnDetailWaveSeek;

        DetailEmpty.Visibility = Visibility.Collapsed;
        SyncTagsPaneVisibility();
        DetailContent.Visibility = Visibility.Visible;
        UpdateDetailTitleVisibility();                          // 只有「详细信息」页才显示标题

        // v1.0.4：开合统一由右下角按钮（Ctrl+D）控制。用户收起过面板时，选中卡片不再强行弹出来
        if (_detailOpen || _store.DetailVisible) OpenDetail();
    }

    /// <summary>單擊波形未拖曳：直接從點擊處開始播放（已框選區內點按則從點擊處播至區間終點）。</summary>
    private void OnDetailWaveSeek(double ms)
    {
        var target = _detailItem ?? _nowPlaying;
        if (target is null) return;

        _detailPosMs = ms;                 // I / O 取的就是這個位置
        _detailPosPinnedByCursor = false;
        DetailWave.PlayheadMs = ms;

        if (ReferenceEquals(_nowPlaying, target) && _audio.IsPlaying)
        {
            _audio.SeekFileMs(ms);
            PlayerTime.Text = $"{Fmt(ms)} / {Fmt(target.DurationMs)}";
            return;
        }

        double a = 0, b = 0;
        bool inSel = ReferenceEquals(_detailItem, target)
            && HasActiveDetailSelection(out a, out b)
            && ms >= a && ms < b - 20;

        bool ok = inSel
            ? _audio.Play(target.FilePath, loop: true, startMs: ms, fadeInMs: 4, endMs: b)
            : _audio.Play(target.FilePath, loop: true, startMs: ms, fadeInMs: 4, endMs: null);

        if (!ok)
        {
            _pinned = null;
            ReportPlayFailure(target);
            UpdatePlayIcon(false);
            SyncPinFlags();
            return;
        }

        _pinned = target;
        SetPlaying(target);
        UpdatePlayIcon(true);
        SyncPinFlags();
        DetailWave.PlayheadMs = ms;
        PlayerTime.Text = $"{Fmt(ms)} / {Fmt(target.DurationMs)}";
    }

    private void UpdatePlayerHeader(AssetItem? item)
    {
        if (PlayerLabel is null || PlayerMeta is null) return;
        if (item is null)
        {
            PlayerLabel.Text = Services.Lang.T("选一个音效即可查看波形并试听");
            PlayerMeta.Text = "";
            if (PlayerSelText is not null) PlayerSelText.Visibility = Visibility.Collapsed;
            return;
        }

        PlayerLabel.Text = item.DisplayName;
        var parts = new List<string>(4);
        if (!string.IsNullOrEmpty(item.Extension)) parts.Add(item.Extension.TrimStart('.').ToUpperInvariant());
        if (item.SampleRate > 0) parts.Add($"{item.SampleRate:N0} Hz");
        if (item.Bits > 0) parts.Add($"{item.Bits} bit");
        if (item.Channels > 0) parts.Add($"{item.Channels} ch");
        PlayerMeta.Text = string.Join(" / ", parts);

        if (!ReferenceEquals(_nowPlaying, item) || !_audio.IsPlaying)
            PlayerTime.Text = $"00:00.00 / {Fmt(item.DurationMs)}";
    }

    /// <summary>库名 · 文件夹链（最多两级），用户一眼知道这东西在哪。</summary>
    private string DescribeWhere(AssetItem item)
    {
        try
        {
            var lib = _libs.Values
                .Where(l => !string.IsNullOrEmpty(l.RootPath))
                .Where(l => item.FilePath.StartsWith(l.RootPath, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(l => l.RootPath.Length)
                .FirstOrDefault();
            var libName = lib?.Name ?? "（不在任何库）";
            var dir = Path.GetDirectoryName(item.FilePath) ?? "";
            if (lib is not null && !string.IsNullOrEmpty(lib.RootPath))
            {
                var rel = dir.StartsWith(lib.RootPath, StringComparison.OrdinalIgnoreCase)
                    ? dir.Substring(lib.RootPath.Length).TrimStart('\\')
                    : dir;
                if (!string.IsNullOrEmpty(rel)) libName += " · " + rel.Replace('\\', '/');
            }
            return libName;
        }
        catch { return ""; }
    }

    private static string FormatDuration(double ms)
    {
        if (ms <= 0) return "—";
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalMinutes >= 1
            ? $"{(int)t.TotalMinutes}:{t.Seconds:00}.{t.Milliseconds / 10:00}"
            : $"{t.Seconds}.{t.Milliseconds / 100:0} s";
    }

    private static string FormatSizeBytes(long len) =>
        len >= 1024 * 1024
            ? $"{len / 1024.0 / 1024.0:0.0} MB"
            : $"{len / 1024.0:0} KB";

    private static string FormatSize(string path)
    {
        try
        {
            return FormatSizeBytes(new FileInfo(path).Length);
        }
        catch { return "—"; }
    }

    private void UpdateFavButton(AssetItem item)
    {
        DetailFavText.Text = item.IsFavorite ? "已收藏" : "收藏";
        DetailFavText.SetResourceReference(TextBlock.ForegroundProperty, item.IsFavorite ? "Accent" : "TextSecondary");
    }

    private void RefreshDetailTags(AssetItem item)
    {
        // v1.0.4.3：标签面板改成 SuperTag 样式；这里只负责把"这条身上有哪些标签"反映到胶囊上
        RefreshTagAppliedStates();
    }

    private void OpenDetail()
    {
        const double w = 320;      // 定宽：拖分隔条会连累波形重排，干脆固定
        bool wasOpen = _detailOpen;

        DetailColumn.MinWidth = 0;                     // 补间期间不能限制，否则从 0 展不开
        DetailSplitColumn.Width = new GridLength(0);       // 不再给分隔条留位置
        DetailSplitter.Visibility = Visibility.Collapsed;
        DetailPanel.Visibility = Visibility.Visible;

        // 展开补间：宽度 0 → 320，内容同步淡入（曲线同规范 §3.5）
        DetailColumn.Width = GridLength.Auto;

        Services.Animation.PanelTween.PinContent(DetailPanel, w);
        Services.Animation.PanelTween.AnimateElementWidth(DetailPanel, w, Motion.Slow, () =>
        {
            Services.Animation.PanelTween.UnpinContent(DetailPanel);
        });

        _detailOpen = true;
        UpdateDetailToggleVisual();

        if (!_store.DetailVisible)
        {
            _store.DetailVisible = true;              // 用户选了音效 = 想看详情
            _store.Save();
        }
    }

    /// <summary>没有选中：面板留着，显示"选一个音效"，避免右边留一块空白。</summary>
    private void ShowDetailEmpty()
    {
        _detailItem = null;
        _selInMs = _selOutMs = null;

        DetailContent.Visibility = Visibility.Collapsed;
        DetailEmpty.Visibility = Visibility.Visible;
        SyncTagsPaneVisibility();
        UpdateDetailTitleVisibility();                          // 空态不留标题位置
        ShowUcsEditor(null);

        if (_nowPlaying is null)
        {
            CancelDetailStereoWaveform();
            UpdatePlayerHeader(null);
            DetailWave.SetMonoValues(Array.Empty<float>());
            DetailWave.DurationMs = 0;
            DetailWave.InMs = 0;
            DetailWave.OutMs = 0;
            DetailWave.PlayheadMs = -1;
            PlayerTime.Text = "00:00.00 / 00:00.00";
        }

        if (!_detailOpen && _store.DetailVisible) OpenDetail();
    }

    private void CloseDetail(bool save = true)
    {
        if (!_detailOpen) return;

        DetailColumn.MinWidth = 0;                    // 关键：不归零就会留 240px 空白带
        DetailSplitColumn.Width = new GridLength(0);
        DetailSplitter.Visibility = Visibility.Collapsed;

        // 收起补间：面板宽度收到 0（期间栅格化缓存），收完再隐藏
        DetailColumn.Width = GridLength.Auto;
        Services.Animation.PanelTween.PinContent(DetailPanel, DetailPanel.ActualWidth);
        Services.Animation.PanelTween.AnimateElementWidth(DetailPanel, 0, Motion.Slow, () =>
        {
            Services.Animation.PanelTween.UnpinContent(DetailPanel);

            if (_detailOpen) return;                  // 期间又被打开了，就别藏
            DetailPanel.Visibility = Visibility.Collapsed;
        });

        _detailOpen = false;
        _detailItem = null;
        UpdateDetailToggleVisual();

        if (save)
        {
            _store.DetailVisible = false;
            _store.Save();
        }

        // 宽度保留在 store 里，下次选中时还是这个宽度
    }

    private void DetailSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (!_detailOpen) return;
        if (DetailColumn.ActualWidth >= 240)
        {
            _store.DetailWidth = DetailColumn.ActualWidth;
            _store.Save();
        }
    }

    private void PlayerSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (PlayerRowDef is null) return;
        double h = Math.Clamp(PlayerRowDef.ActualHeight, 116, 360);
        PlayerRowDef.Height = new GridLength(h);
        _store.PlayerHeight = h;
        _store.Save();
    }

    private void PlayerSplitter_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (PlayerRowDef is null) return;
        PlayerRowDef.Height = new GridLength(132);
        _store.PlayerHeight = 132;
        _store.Save();
        e.Handled = true;
    }

    private void CancelDetailStereoWaveform()
    {
        var old = _stereoWaveCts;
        _stereoWaveCts = null;
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }
    }

    /// <summary>若選取音檔為雙聲道（含多聲道降混），背景計算 L/R 峰值並更新下方波形圖（清單預覽保持單聲道不變）。</summary>
    private void RequestDetailStereoWaveform(AssetItem? item)
    {
        CancelDetailStereoWaveform();
        if (item is null || item.Channels == 1 || string.IsNullOrWhiteSpace(item.FilePath))
            return;

        string path = item.FilePath;
        var cts = new CancellationTokenSource();
        _stereoWaveCts = cts;
        var ct = cts.Token;

        _ = Task.Run(() => Audio.StereoPeaks.TryComputeFromFile(path, 1024, ct), ct)
            .ContinueWith(t =>
            {
                if (ct.IsCancellationRequested || t.Status != TaskStatus.RanToCompletion) return;
                var stereo = t.Result;
                if (stereo is null) return;

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (ct.IsCancellationRequested) return;
                    if (!ReferenceEquals(_stereoWaveCts, cts)) return;
                    if (_detailItem is null || !string.Equals(_detailItem.FilePath, path, StringComparison.OrdinalIgnoreCase))
                        return;
                    DetailWave.SetStereoValues(stereo.Left, stereo.Right);
                }));
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void DetailStars_StarClicked(object sender, RoutedPropertyChangedEventArgs<int> e)
    {
        if (_detailItem is null) return;

        // 再点同一颗星 = 取消评分（点几颗是几星，重复点同一颗清零）
        int next = e.NewValue == _detailItem.Rating ? 0 : e.NewValue;
        SetRating(_detailItem, next);
        DetailStars.Value = _detailItem.Rating;
    }

    private void DetailFav_Click(object sender, MouseButtonEventArgs e)
    {
        if (_detailItem is null) return;
        // v1.0.4：详情里的收藏也改成"收藏到某个收藏夹"
        if (_detailItem is null) return;
        var target = (UIElement)sender;

        // 在 MouseLeftButtonDown 里直接开菜单，会被紧接着的 MouseUp / 面板重建立刻关掉（"一闪就没"）。
        // 延后到下一轮再开，并让它保持打开，直到选中某一项或点到别处。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var menu = new ContextMenu { StaysOpen = true };

            var root = new MenuItem { Header = "收藏到" };
            BuildFavMenu(root, _detailItem!);
            menu.Items.Add(root);

            menu.PlacementTarget = target;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;

            // 选中任一项 / 菜单丢失焦点时收起
            menu.AddHandler(MenuItem.ClickEvent, new RoutedEventHandler((_, _) => menu.IsOpen = false));
            menu.Opened += (_, _) => menu.Focus();
            menu.IsOpen = true;

            UpdateFavButton(_detailItem!);
        }), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void DetailPlay_Click(object sender, MouseButtonEventArgs e) => PlayDetailSelection();

    // ── 选区（入点/出点）────────────────────────────────────
    private bool HasActiveDetailSelection(out double inMs, out double outMs)
    {
        if (_detailItem is null || (_selInMs is null && _selOutMs is null))
        {
            inMs = outMs = 0;
            return false;
        }
        (inMs, outMs) = RangeMs(_detailItem.DurationMs);
        if (outMs - inMs > 20) return true;
        inMs = outMs = 0;
        return false;
    }

    private void OnDetailWaveChanged(double? inMs, double? outMs)
    {
        if (inMs is 0 && outMs is 0)
        {
            _selInMs = _selOutMs = null;
            DetailWave.InMs = 0;
            DetailWave.OutMs = 0;
        }
        else
        {
            _selInMs = inMs;
            _selOutMs = outMs;
            DetailWave.InMs = inMs ?? 0;
            DetailWave.OutMs = outMs ?? (_detailItem?.DurationMs ?? 0);
        }
        UpdateSelText();
    }

    private void UpdateSelText()
    {
        bool has = HasActiveDetailSelection(out double a, out double b);

        if (PlayerSelText is not null)
        {
            if (has)
            {
                PlayerSelText.Text = Services.Lang.T($"选区 {Fmt(a)} – {Fmt(b)} ({(b - a) / 1000.0:0.00}s)");
                PlayerSelText.Visibility = Visibility.Visible;
            }
            else
            {
                PlayerSelText.Text = "";
                PlayerSelText.Visibility = Visibility.Collapsed;
            }
        }

        if (PlayerFindSimilarText is not null)
            Services.Lang.SetText(PlayerFindSimilarText, has ? "选区找相似" : "找相似");
        if (PlayerFindSimilarBtn is not null)
            PlayerFindSimilarBtn.ToolTip = Services.Lang.T(has
                ? "以当前波形选区找相似（开新分页）"
                : "以当前整个音档找相似（开新分页）");
    }

    /// <summary>把详情栏播放头挪到一个位置（卡片波形、详情波形都走这里）。</summary>
    private void SyncDetailPos(double ms)
    {
        if (_detailItem is null) return;
        _detailPosMs = Math.Clamp(ms, 0, _detailItem.DurationMs);
        DetailWave.PlayheadMs = _detailPosMs;
    }

    /// <summary>当前选区（未标注的一侧按 0 / 总长补足，和声仓的 range 一致）。</summary>
    private (double In, double Out) RangeMs(double dur)
    {
        double a = _selInMs ?? 0;
        double b = _selOutMs ?? dur;
        if (b < a) (a, b) = (b, a);
        return (a, b);
    }

    private void DetailMarkIn_Click(object sender, MouseButtonEventArgs e)
    {
        if (_detailItem is null) return;

        double pos = CurrentDetailPos();
        _selInMs = pos;
        Log.Action("clip", "in", _detailItem?.FilePath, $"ms={pos}");
        if (_selOutMs is double o && o <= pos) _selOutMs = null;   // 出点跑到了入点前面就丢掉
        OnDetailWaveChanged(_selInMs, _selOutMs);
    }

    /// <summary>I/O 的取点：优先详情栏播放头（点过的位置），再退到播放引擎位置，最后 0。</summary>
    private double CurrentDetailPos()
    {
        if (_detailPosMs >= 0) return Math.Min(_detailPosMs, _detailItem!.DurationMs);
        if (ReferenceEquals(_nowPlaying, _detailItem) && _audio.IsPlaying) return _audio.PositionMs;
        return 0;
    }

    private void DetailMarkOut_Click(object sender, MouseButtonEventArgs e)
    {
        if (_detailItem is null) return;

        double pos = _detailPosMs >= 0 ? Math.Min(_detailPosMs, _detailItem.DurationMs) : _detailItem.DurationMs;
        _selOutMs = pos;
        Log.Action("clip", "out", _detailItem?.FilePath, $"ms={pos}");
        if (_selInMs is double i && i >= pos) _selInMs = null;     // 入点跑到了出点后面就丢掉
        OnDetailWaveChanged(_selInMs, _selOutMs);
    }

    private void DetailClearSel_Click(object sender, MouseButtonEventArgs e)
    {
        _selInMs = _selOutMs = null;
        Log.Action("clip", "clear", _detailItem?.FilePath);
        OnDetailWaveChanged(0, 0);
        if (_detailItem is not null) DetailWave.PlayheadMs = ReferenceEquals(_nowPlaying, _detailItem) ? _audio.PositionMs : -1;
    }

    /// <summary>依自動去靜音偵測結果自動收緊目前音檔的 I/O 框選範圍（不修改原檔）。</summary>
    private async void ApplyTrimBoundsToSelection()
    {
        var item = _detailItem;
        if (item is null || string.IsNullOrWhiteSpace(item.FilePath))
        {
            ShowToast("先选一条音效");
            return;
        }

        string targetPath = item.FilePath;
        double threshDb = SilenceTrimmer.NormalizeThresholdDb(_store.AutoTrimThresholdDb);
        var bounds = await System.Threading.Tasks.Task.Run(() => SilenceTrimmer.DetectBounds(targetPath, threshDb));

        if (!ReferenceEquals(_detailItem, item)) return;
        if (!bounds.HasTrim)
        {
            ShowToast($"此音档无明显头尾静音可裁切（{threshDb:0} dB）");
            return;
        }

        _selInMs = bounds.StartMs;
        _selOutMs = bounds.EndMs;
        _detailPosMs = bounds.StartMs;
        DetailWave.InMs = bounds.StartMs;
        DetailWave.OutMs = bounds.EndMs;
        DetailWave.PlayheadMs = bounds.StartMs;
        OnDetailWaveChanged(_selInMs, _selOutMs);
        ShowToast($"已按去静音框选 {bounds.StartMs / 1000.0:0.00}s – {bounds.EndMs / 1000.0:0.00}s");
    }

    private TransientSensitivity CurrentTransientSensitivity() =>
        TransientDetector.NormalizeSensitivity(_store.TransientSensitivity);

    private void RefreshDetailTransients(AssetItem? item, float[]? peaks)
    {
        int gen = ++_transientGen;
        CancelDetailTransients();
        if (item is null || item.DurationMs <= 0)
        {
            _detailTransients = Array.Empty<double>();
            DetailWave.TransientsMs = null;
            DetailWave.ShowTransients = _store.ShowTransients;
            UpdateTransientPillUi();
            return;
        }

        var sens = CurrentTransientSensitivity();
        _detailTransients = TransientDetector.DetectFromPeaks(peaks, item.DurationMs, sens);
        DetailWave.TransientsMs = _detailTransients;
        DetailWave.ShowTransients = _store.ShowTransients;
        UpdateTransientPillUi();

        if (!_store.ShowTransients || item.DurationMs < 300 || string.IsNullOrEmpty(item.FilePath))
            return;

        var cts = new System.Threading.CancellationTokenSource();
        _transientCts = cts;
        var ct = cts.Token;
        string targetPath = item.FilePath;
        long sizeBytes = item.SizeBytes;
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try { await System.Threading.Tasks.Task.Delay(90, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (ct.IsCancellationRequested) return;

            double[]? refined = null;
            var cached = _audio.TryGetCachedClip(targetPath);
            if (cached is not null)
                refined = TransientDetector.DetectFromSamples(cached.Samples, cached.Channels, cached.SampleRate, sens);
            else if (sizeBytes <= 32L * 1024 * 1024)
                refined = TransientDetector.DetectFromFile(targetPath, sens);

            if (refined is null || ct.IsCancellationRequested) return;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ct.IsCancellationRequested || gen != _transientGen || !ReferenceEquals(_detailItem, item)) return;
                _detailTransients = refined;
                DetailWave.TransientsMs = refined;
                UpdateTransientPillUi();
            }));
        }, ct);
    }

    private void UpdateTransientPillUi()
    {
        if (TransientPill is null || TransientText is null) return;
        bool on = _store.ShowTransients;
        int count = _detailTransients.Length;
        TransientPill.Style = (Style)FindResource(on ? "ClickPillOn" : "ClickPill");
        TransientText.SetResourceReference(TextBlock.ForegroundProperty, on ? "Accent" : "TextSecondary");
        string label = on && count >= 2 ? $"切点 {count}" : "切点";
        Services.Lang.SetText(TransientText, label);
        string sensName = CurrentTransientSensitivity() switch
        {
            TransientSensitivity.Low => "低",
            TransientSensitivity.High => "高",
            _ => "中"
        };
        TransientPill.ToolTip = Services.Lang.T(on
            ? $"波形瞬态切点：开（灵敏度：{sensName}；[ / ] 移动光标至上/下个音头，按空格试听，Shift+[ / ] 框选段，双击波形框选）"
            : $"波形瞬态切点：关（灵敏度：{sensName}；左键开启，右键调整灵敏度）");
    }

    private void StepTransient(int direction, bool selectSegment)
    {
        if (_detailItem is null || _detailItem.DurationMs <= 0) return;

        if (_detailTransients.Length < 2 && DetailWave.Values is { Length: > 0 } vals)
        {
            _detailTransients = TransientDetector.DetectFromPeaks(vals, _detailItem.DurationMs, CurrentTransientSensitivity());
            DetailWave.TransientsMs = _detailTransients;
            UpdateTransientPillUi();
        }

        if (_detailTransients.Length < 2)
        {
            ShowToast("此音档未侦测到多个音头切点");
            return;
        }

        // 先取當前參考位置，再停播定住光標，避免 [ 往回跳時被前進中的播放頭拉回當前切點
        double curMs = (ReferenceEquals(_nowPlaying, _detailItem) && _audio.IsPlaying)
            ? _audio.PositionMs
            : (_detailPosMs >= 0 ? _detailPosMs : 0);

        if (ReferenceEquals(_nowPlaying, _detailItem) && _audio.IsPlaying)
            StopPlayback();

        double targetMs = direction < 0
            ? (TransientDetector.FindPrevious(_detailTransients, curMs, epsilonMs: 15.0) ?? _detailTransients[0])
            : (TransientDetector.FindNext(_detailTransients, curMs, epsilonMs: 15.0) ?? _detailTransients[^1]);

        if (selectSegment)
        {
            var seg = TransientDetector.FindSegmentAround(_detailTransients, targetMs, _detailItem.DurationMs);
            if (seg is { } s)
            {
                _selInMs = s.StartMs;
                _selOutMs = s.EndMs;
                _detailPosMs = s.StartMs;
                _detailPosPinnedByCursor = true;
                DetailWave.InMs = s.StartMs;
                DetailWave.OutMs = s.EndMs;
                DetailWave.PlayheadMs = s.StartMs;
                OnDetailWaveChanged(s.StartMs, s.EndMs);
                PlayerTime.Text = $"{Fmt(s.StartMs)} / {Fmt(_detailItem.DurationMs)}";
                return;
            }
        }

        _detailPosMs = targetMs;
        _detailPosPinnedByCursor = true;
        DetailWave.PlayheadMs = targetMs;
        PlayerTime.Text = $"{Fmt(targetMs)} / {Fmt(_detailItem.DurationMs)}";
    }

    private void OnDetailWaveDoubleClick(double ms)
    {
        if (_detailItem is null || _detailItem.DurationMs <= 0) return;

        if (_detailTransients.Length < 2 && DetailWave.Values is { Length: > 0 } vals)
        {
            _detailTransients = TransientDetector.DetectFromPeaks(vals, _detailItem.DurationMs, CurrentTransientSensitivity());
            DetailWave.TransientsMs = _detailTransients;
            UpdateTransientPillUi();
        }

        var seg = TransientDetector.FindSegmentAround(_detailTransients, ms, _detailItem.DurationMs);
        if (seg is not { } s)
        {
            ShowToast("此音档无多个可框选的瞬态段");
            return;
        }

        _selInMs = s.StartMs;
        _selOutMs = s.EndMs;
        _detailPosMs = s.StartMs;
        DetailWave.InMs = s.StartMs;
        DetailWave.OutMs = s.EndMs;
        DetailWave.PlayheadMs = s.StartMs;
        OnDetailWaveChanged(s.StartMs, s.EndMs);
        PlayDetailSelection();
    }

    /// <summary>播放当前条目：有有效选区就播放这一段，没有就整段。</summary>
    private void PlayDetailSelection()
    {
        if (_detailItem is null) return;

        bool has = HasActiveDetailSelection(out double a, out double b);
        bool ok = has
            ? _audio.Play(_detailItem.FilePath, loop: true, startMs: a, endMs: b)
            : _audio.Play(_detailItem.FilePath, loop: true);

        if (!ok)
        {
            _pinned = null;
            ReportPlayFailure(_detailItem);
            UpdatePlayIcon(false);
            SyncPinFlags();
            return;
        }

        _pinned = _detailItem;
        SyncPinFlags();
        SetPlaying(_detailItem);
        UpdatePlayIcon(true);
        double pos = has ? a : 0;
        _detailPosMs = pos;
        DetailWave.PlayheadMs = pos;
        UpdateSelText();
    }

    /// <summary>条目内跳步：>50 秒每次 5 秒，短的每次 1/10 时长（最小 0.2 秒）。</summary>
    private void SeekDetail(int direction)
    {
        if (_detailItem is null) return;

        double dur = _detailItem.DurationMs;
        if (dur <= 0) return;

        double step = dur > 50_000 ? 5000 : Math.Max(200, dur / 10);
        double cur = ReferenceEquals(_nowPlaying, _detailItem) ? _audio.PositionMs : 0;
        double target = Math.Clamp(cur + direction * step, 0, dur);

        if (ReferenceEquals(_nowPlaying, _detailItem) && _audio.IsPlaying)
        {
            _audio.SeekFileMs(target);
        }
        else
        {
            var ok = _audio.Play(_detailItem.FilePath, loop: true, startMs: target, endMs: dur);
            if (!ok) { ReportPlayFailure(_detailItem); return; }
            SetPlaying(_detailItem);
        }

        DetailWave.PlayheadMs = target;
    }
}

