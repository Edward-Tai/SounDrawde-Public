using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoundVault.App.Services;

namespace SoundVault.App.Dialogs;

public partial class DuplicateDialog : Window
{
    public sealed class RowVm : INotifyPropertyChanged
    {
        private bool _isChecked;
        public DuplicateEntry Entry { get; }
        public string Path => Entry.Path;
        public string Name => Entry.Name;
        public string SpecText { get; }

        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value) return;
                _isChecked = value;
                OnPropertyChanged();
                CheckedChanged?.Invoke();
            }
        }

        public Action? CheckedChanged { get; set; }

        public RowVm(DuplicateEntry entry)
        {
            Entry = entry;
            var parts = new List<string>(5);
            if (entry.SampleRate > 0) parts.Add($"{entry.SampleRate / 1000.0:0.#} kHz");
            if (entry.Bits > 0) parts.Add($"{entry.Bits} bit");
            if (entry.SizeBytes > 0) parts.Add(FormatBytes(entry.SizeBytes));
            if (entry.Rating > 0) parts.Add($"★{entry.Rating}");
            if (entry.TagCount > 0) parts.Add($"{entry.TagCount} {Lang.T("标签")}");
            SpecText = string.Join(" · ", parts);
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class GroupVm : INotifyPropertyChanged
    {
        private readonly int _index;
        private readonly string _kind;
        private readonly double _similarity;
        private string _header = "";
        private string _summary = "";

        public string Header
        {
            get => _header;
            private set { if (_header == value) return; _header = value; OnPropertyChanged(); }
        }

        public string Summary
        {
            get => _summary;
            private set { if (_summary == value) return; _summary = value; OnPropertyChanged(); }
        }

        public ObservableCollection<RowVm> Rows { get; } = new();

        public GroupVm(int index, DuplicateGroup grp, Action onCheckedChanged)
        {
            _index = index;
            _kind = grp.Kind;
            _similarity = grp.Similarity;
            foreach (var e in grp.Entries)
                Rows.Add(new RowVm(e) { CheckedChanged = onCheckedChanged });
            RefreshHeader();
        }

        public void RefreshHeader()
        {
            Header = _kind == "exact"
                ? Lang.T($"组 #{_index} · 完全重复（{Rows.Count} 份）")
                : Lang.T($"组 #{_index} · 声学近似 {_similarity * 100.0:0.0}%（{Rows.Count} 份）");

            long reclaim = 0;
            if (Rows.Count >= 2)
            {
                long maxBytes = Rows.Max(r => Math.Max(0L, r.Entry.SizeBytes));
                long total = Rows.Sum(r => Math.Max(0L, r.Entry.SizeBytes));
                reclaim = Math.Max(0L, total - maxBytes);
            }
            Summary = reclaim > 0 ? Lang.T($"可释放 {FormatBytes(reclaim)}") : "";
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private readonly IndexDb _db;
    private readonly Store _store;
    private readonly string? _scopeDir;
    private readonly string _scopeLabel;
    private readonly Func<Task<AiSidecarClient?>> _ensureAi;
    private readonly Action<string> _onPlay;
    private readonly Action _onStop;
    private readonly Action<IReadOnlyList<string>> _onPathsRemoved;

    private readonly ObservableCollection<GroupVm> _groups = new();
    private CancellationTokenSource? _cts;
    private bool _scanning;
    private bool _bulkChecking;
    private bool _acousticMode;
    private double _threshold = 0.97;

    public DuplicateDialog(
        IndexDb db,
        Store store,
        string? scopeDir,
        string scopeLabel,
        Func<Task<AiSidecarClient?>> ensureAi,
        Action<string> onPlay,
        Action onStop,
        Action<IReadOnlyList<string>> onPathsRemoved)
    {
        InitializeComponent();

        _db = db;
        _store = store;
        _scopeDir = string.IsNullOrWhiteSpace(scopeDir) ? null : scopeDir;
        _scopeLabel = string.IsNullOrWhiteSpace(scopeLabel) ? "全部音效库" : scopeLabel;
        _ensureAi = ensureAi;
        _onPlay = onPlay;
        _onStop = onStop;
        _onPathsRemoved = onPathsRemoved;

        TitleText.Text = $"重复音档排查 · {_scopeLabel}";
        GroupList.ItemsSource = _groups;
        CrossLibBox.Visibility = _scopeDir is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateModeUi();
        UpdateThreshUi();
        UpdateDeleteButton();

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
        Closed += (_, _) =>
        {
            try { _cts?.Cancel(); } catch { }
            _onStop();
        };
    }

    private void Root_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        try { DragMove(); } catch { }
    }

    private void Close_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Close();
    }

    private void ModeExact_Click(object sender, MouseButtonEventArgs e)
    {
        if (_scanning) return;
        _acousticMode = false;
        UpdateModeUi();
    }

    private void ModeAcoustic_Click(object sender, MouseButtonEventArgs e)
    {
        if (_scanning) return;
        _acousticMode = true;
        UpdateModeUi();
    }

    private void Thresh_Click(object sender, MouseButtonEventArgs e)
    {
        if (_scanning) return;
        if (sender == Thresh98Btn) _threshold = 0.98;
        else if (sender == Thresh97Btn) _threshold = 0.97;
        else _threshold = 0.95;
        UpdateThreshUi();
    }

    private void UpdateModeUi()
    {
        ModeExactBtn.SetResourceReference(Border.BorderBrushProperty, _acousticMode ? "PanelBorder" : "Accent");
        ModeExactBtn.SetResourceReference(Border.BackgroundProperty, _acousticMode ? "SearchBg" : "AccentSoft");
        ModeExactText.SetResourceReference(TextBlock.ForegroundProperty, _acousticMode ? "TextSecondary" : "Accent");

        ModeAcousticBtn.SetResourceReference(Border.BorderBrushProperty, _acousticMode ? "Accent" : "PanelBorder");
        ModeAcousticBtn.SetResourceReference(Border.BackgroundProperty, _acousticMode ? "AccentSoft" : "SearchBg");
        ModeAcousticText.SetResourceReference(TextBlock.ForegroundProperty, _acousticMode ? "Accent" : "TextSecondary");

        AcousticOptsRow.Visibility = _acousticMode ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateThreshUi()
    {
        foreach (var (border, text, val) in new[]
                 {
                     (Thresh98Btn, Thresh98Text, 0.98),
                     (Thresh97Btn, Thresh97Text, 0.97),
                     (Thresh95Btn, Thresh95Text, 0.95)
                 })
        {
            bool on = Math.Abs(_threshold - val) < 0.001;
            border.SetResourceReference(Border.BorderBrushProperty, on ? "Accent" : "PanelBorder");
            border.SetResourceReference(Border.BackgroundProperty, on ? "Accent" : "SearchBg");
            text.SetResourceReference(TextBlock.ForegroundProperty, on ? "OnAccent" : "TextSecondary");
        }
    }

    private async void Scan_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_scanning)
        {
            try { _cts?.Cancel(); } catch { }
            return;
        }

        _scanning = true;
        ScanBtnText.Text = Lang.T("停止");
        _groups.Clear();
        EmptyHint.Text = Lang.T("正在扫描…");
        EmptyHint.Visibility = Visibility.Visible;
        UpdateDeleteButton();

        var cts = new CancellationTokenSource();
        _cts = cts;

        try
        {
            if (!_acousticMode)
                await RunExactScanAsync(cts.Token);
            else
                await RunAcousticScanAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = Lang.T("已取消扫描。");
            if (_groups.Count == 0) EmptyHint.Text = Lang.T("已取消");
        }
        catch (Exception ex)
        {
            StatusText.Text = Lang.T("扫描失败：") + ex.Message;
            EmptyHint.Text = Lang.T("扫描失败");
        }
        finally
        {
            _scanning = false;
            ScanBtnText.Text = Lang.T("开始扫描");
            if (ReferenceEquals(_cts, cts)) _cts = null;
            cts.Dispose();
            UpdateDeleteButton();
        }
    }

    private async Task RunExactScanAsync(CancellationToken ct)
    {
        StatusText.Text = Lang.T("正在读取索引文件清单…");
        var progress = new Progress<(string Phase, int Done, int Total)>(p =>
            StatusText.Text = $"{Lang.T(p.Phase)}：{p.Done:N0} / {p.Total:N0}");

        var ratingsSnap = SnapshotRatings();
        var groups = await Task.Run(() =>
        {
            var rows = _db.FilesForDuplicateCheck(_scopeDir);
            var raw = DuplicateFinder.FindExactDuplicates(rows, progress, ct);
            EnrichMetadata(raw, ratingsSnap);
            return raw;
        }, ct);

        PopulateGroups(groups, "");
    }

    private async Task RunAcousticScanAsync(CancellationToken ct)
    {
        StatusText.Text = Lang.T("正在连接 AI 引擎…");
        var client = await _ensureAi();
        if (client is null)
        {
            StatusText.Text = Lang.T("AI 引擎未启动或未就绪，请先在设置中确认 AI 引擎状态。");
            EmptyHint.Text = Lang.T("AI 引擎未就绪");
            return;
        }

        bool crossLib = _scopeDir is not null && CrossLibBox.IsChecked == true;
        StatusText.Text = Lang.T("正在使用 dasheng 声学向量比对相似度…");
        var resp = await client.FindDuplicatesAsync(_scopeDir, crossLib, _threshold, maxGroups: 200, ct: ct);

        if (!string.IsNullOrWhiteSpace(resp.Error) && resp.Groups.Count == 0)
        {
            StatusText.Text = resp.Error;
            EmptyHint.Text = resp.Error;
            return;
        }

        var ratingsSnap = SnapshotRatings();
        var groups = await Task.Run(() =>
        {
            var allPaths = resp.Groups.SelectMany(g => g.Paths).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var dbRows = _db.FilesByPaths(allPaths).ToDictionary(r => r.Path, StringComparer.OrdinalIgnoreCase);

            var list = new List<DuplicateGroup>();
            foreach (var g in resp.Groups)
            {
                var entries = new List<DuplicateEntry>();
                foreach (var p in g.Paths)
                {
                    dbRows.TryGetValue(p, out var r);
                    entries.Add(new DuplicateEntry
                    {
                        Path = p,
                        Name = r is not null && !string.IsNullOrEmpty(r.Name) ? r.Name : Path.GetFileNameWithoutExtension(p),
                        SizeBytes = r?.Size ?? (File.Exists(p) ? SafeFileLength(p) : 0),
                        SampleRate = r?.SampleRate ?? 0,
                        Bits = r?.Bits ?? 0,
                        Channels = r?.Channels ?? 0,
                        DurationMs = r?.DurationMs ?? 0
                    });
                }
                if (entries.Count >= 2)
                    list.Add(new DuplicateGroup { Kind = "acoustic", Similarity = g.Similarity, Entries = entries });
            }
            EnrichMetadata(list, ratingsSnap);
            return list;
        }, ct);

        string note = resp.Truncated
            ? Lang.T($"（范围较大，已抽样扫描前 {resp.Scanned:N0} / {resp.TotalInScope:N0} 条，耗时 {resp.ElapsedMs} ms）")
            : Lang.T($"（已扫描 {resp.Scanned:N0} 条，耗时 {resp.ElapsedMs} ms）");
        PopulateGroups(groups, note);
    }

    private Dictionary<string, int> SnapshotRatings()
    {
        var map = new Dictionary<string, int>(_store.Assets.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _store.Assets)
        {
            if (kv.Value.Rating > 0) map[kv.Key] = kv.Value.Rating;
        }
        return map;
    }

    private void EnrichMetadata(List<DuplicateGroup> groups, IReadOnlyDictionary<string, int> ratingsSnapshot)
    {
        if (groups.Count == 0) return;
        var allPaths = groups.SelectMany(g => g.Entries.Select(e => e.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var tagsMap = _db.TagsByPath(allPaths);

        foreach (var grp in groups)
        {
            for (int i = 0; i < grp.Entries.Count; i++)
            {
                var e = grp.Entries[i];
                ratingsSnapshot.TryGetValue(e.Path, out var rating);
                tagsMap.TryGetValue(e.Path, out var tags);
                grp.Entries[i] = new DuplicateEntry
                {
                    Path = e.Path,
                    Name = e.Name,
                    SizeBytes = e.SizeBytes,
                    SampleRate = e.SampleRate,
                    Bits = e.Bits,
                    Channels = e.Channels,
                    DurationMs = e.DurationMs,
                    Rating = rating,
                    TagCount = tags?.Count ?? 0
                };
            }
        }
    }

    private void PopulateGroups(List<DuplicateGroup> groups, string suffix)
    {
        _groups.Clear();
        int idx = 1;
        long totalReclaim = 0;
        int totalFiles = 0;

        foreach (var g in groups)
        {
            _groups.Add(new GroupVm(idx++, g, UpdateDeleteButton));
            totalReclaim += g.ReclaimableBytes;
            totalFiles += g.Entries.Count;
        }

        if (_groups.Count == 0)
        {
            EmptyHint.Text = Lang.T("未发现重复音档");
            EmptyHint.Visibility = Visibility.Visible;
            StatusText.Text = Lang.T("扫描完成：未发现重复音档。") + suffix;
        }
        else
        {
            EmptyHint.Visibility = Visibility.Collapsed;
            StatusText.Text = Lang.T($"发现 {_groups.Count} 组共 {totalFiles} 条音档，约可释放 {FormatBytes(totalReclaim)}。") + suffix;
        }
    }

    private void SmartSelect_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        BulkCheck(() =>
        {
            foreach (var g in _groups)
            {
                var entries = g.Rows.Select(r => r.Entry).ToList();
                int keep = DuplicateFinder.PickBestKeepIndex(entries);
                for (int i = 0; i < g.Rows.Count; i++)
                    g.Rows[i].IsChecked = i != keep;
            }
        });
    }

    private void ClearSelect_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        BulkCheck(() =>
        {
            foreach (var g in _groups)
                foreach (var r in g.Rows)
                    r.IsChecked = false;
        });
    }

    /// <summary>批次勾選期間不逐筆重算刪除按鈕（每次都要掃完全部清單），結束後只算一次。</summary>
    private void BulkCheck(Action apply)
    {
        _bulkChecking = true;
        try { apply(); }
        finally { _bulkChecking = false; }
        UpdateDeleteButton();
    }

    private void UpdateDeleteButton()
    {
        if (_bulkChecking) return;
        int count = 0;
        long bytes = 0;
        foreach (var g in _groups)
        {
            foreach (var r in g.Rows)
            {
                if (!r.IsChecked) continue;
                count++;
                bytes += Math.Max(0, r.Entry.SizeBytes);
            }
        }
        DeleteBtnText.Text = count > 0
            ? $"{Lang.T("移至回收站")} ({count} · {FormatBytes(bytes)})"
            : Lang.T("移至回收站");
        DeleteBtn.IsEnabled = count > 0 && !_scanning;
        DeleteBtn.Opacity = DeleteBtn.IsEnabled ? 1.0 : 0.45;
    }

    private async void MoveToTrash_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_scanning) return;

        var checkedRows = _groups.SelectMany(g => g.Rows).Where(r => r.IsChecked).ToList();
        if (checkedRows.Count == 0) return;

        long bytes = checkedRows.Sum(r => Math.Max(0L, r.Entry.SizeBytes));
        bool ok = MessageDialog.Confirm(
            this,
            Lang.T("确认移至回收站"),
            Lang.T($"确定将已勾选的 {checkedRows.Count} 个音档（约 {FormatBytes(bytes)}）移至 Windows 回收站吗？\n\n此操作不会永久删除文件，可随时从回收站还原。"),
            yesText: Lang.T("移至回收站"),
            noText: Lang.T("取消"));
        if (!ok) return;

        _onStop();
        var targets = checkedRows.Select(r => (r.Path, r.Name)).ToList();
        _scanning = true;
        StatusText.Text = Lang.T($"正在将 {targets.Count} 个音档移至回收站…");
        UpdateDeleteButton();

        List<string> removed;
        List<string> failed;
        try
        {
            (removed, failed) = await Task.Run(() =>
            {
                var rem = new List<string>();
                var fail = new List<string>();
                foreach (var (path, name) in targets)
                {
                    if (DuplicateFinder.MoveToRecycleBin(path, out var err))
                        rem.Add(path);
                    else
                        fail.Add($"{name}：{err}");
                }
                return (rem, fail);
            });
        }
        finally
        {
            _scanning = false;
        }

        if (removed.Count > 0)
        {
            var removedSet = new HashSet<string>(removed, StringComparer.OrdinalIgnoreCase);
            _onPathsRemoved(removed);

            for (int gi = _groups.Count - 1; gi >= 0; gi--)
            {
                var g = _groups[gi];
                for (int ri = g.Rows.Count - 1; ri >= 0; ri--)
                    if (removedSet.Contains(g.Rows[ri].Path))
                        g.Rows.RemoveAt(ri);
                if (g.Rows.Count < 2) _groups.RemoveAt(gi);
                else g.RefreshHeader();
            }
            if (_groups.Count == 0)
            {
                EmptyHint.Text = Lang.T("已处理完毕");
                EmptyHint.Visibility = Visibility.Visible;
            }
        }

        UpdateDeleteButton();
        StatusText.Text = failed.Count == 0
            ? Lang.T($"已将 {removed.Count} 个音档移至回收站，并同步更新索引。")
            : Lang.T($"已移至回收站 {removed.Count} 个，失败 {failed.Count} 个（首个：{failed[0]}）。");
    }

    private void PlayRow_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.Tag is string path && File.Exists(path))
            _onPlay(path);
    }

    private void RevealRow_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.Tag is not string path) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private static long SafeFileLength(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }

    private static string FormatBytes(long len)
    {
        if (len < 1024) return $"{len} B";
        if (len < 1024 * 1024) return $"{len / 1024.0:0.#} KB";
        if (len < 1024L * 1024 * 1024) return $"{len / (1024.0 * 1024.0):0.0} MB";
        return $"{len / (1024.0 * 1024.0 * 1024.0):0.00} GB";
    }
}
