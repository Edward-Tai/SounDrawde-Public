using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Threading;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 跨機同步生命週期（做法 B：organize.json / tags.json / prefs.json）：
/// - 啟動時依序拉取 Store（DB 開啟前）與 Tags/Meta（DB 開啟後）；
/// - 開啟「自動同步」時，變動後防抖 800ms 背景推送，關窗前補 Flush 一次。
/// </summary>
public partial class MainWindow
{
    private readonly object _syncGate = new();
    private Timer? _syncTimer;
    private SyncScope _pendingSyncScope;
    private bool _syncHooked;
    private volatile bool _applyingSync;
    private bool _syncConflictNotified;

    private void InitAutoSyncBeforeDb()
    {
        if (!_store.SyncAuto || string.IsNullOrWhiteSpace(_store.SyncDir) || !Directory.Exists(_store.SyncDir))
            return;

        _applyingSync = true;
        try
        {
            var r = SyncService.Pull(_store, null, SyncScope.StoreOnly, force: false);
            if (r.PulledPrefs)
            {
                Lang.Set(_store.LangCode);
                Controls.SmoothScroll.Enabled = _store.ScrollAnim;
                Controls.SmoothScroll.DurationMs = _store.ScrollAnimMs > 0 ? _store.ScrollAnimMs : 140;
                RebuildShortcutLookup();
            }
            if (r.HasAnyPull)
                Services.Log.Info("跨机同步", "啟動自動拉取完成：" + r.FormatPulledFiles());
        }
        catch (Exception ex)
        {
            Services.Log.Warn("跨机同步", "啟動拉取 Store 失敗", ex);
        }
        finally
        {
            _applyingSync = false;
        }
    }

    private void InitAutoSyncAfterDb()
    {
        if (_store.SyncAuto && !string.IsNullOrWhiteSpace(_store.SyncDir) && Directory.Exists(_store.SyncDir))
        {
            _applyingSync = true;
            try
            {
                if (_db is not null)
                {
                    var pr = SyncService.Pull(_store, _db, SyncScope.Tags, force: false);
                    if (pr.PulledTags)
                        Services.Log.Info("跨机同步", "啟動自動拉取完成：" + pr.FormatPulledFiles());
                }

                // 若同步夾內尚未建立已勾選的同步檔，先自動補齊一次初始檔
                var initPush = SyncService.Push(_store, _db, SyncScope.All, force: false, onlyIfChanged: true);
                if (initPush.HasAnyPush)
                    Services.Log.Info("跨机同步", "初始同步檔已建立：" + initPush.FormatPushedFiles());
                if (initPush.Conflicts.Count > 0)
                    NotifySyncConflicts(initPush.Conflicts);
            }
            catch (Exception ex)
            {
                Services.Log.Warn("跨机同步", "啟動拉取標籤／建立初始檔失敗", ex);
            }
            finally
            {
                _applyingSync = false;
            }
        }

        if (!_syncHooked)
        {
            _syncHooked = true;
            _store.Saved += OnStoreSavedForSync;
            if (_db is not null)
                _db.UserDataChanged += OnDbUserDataChangedForSync;
        }
    }

    private void OnStoreSavedForSync() => ScheduleAutoSync(SyncScope.StoreOnly);

    private void OnDbUserDataChangedForSync() => ScheduleAutoSync(SyncScope.Tags);

    /// <summary>背景推送失敗後，隔多久再試；用完就等下次變更或關窗時補推。</summary>
    private static readonly int[] SyncRetryDelaysMs = { 3000, 10000, 30000, 60000 };
    private int _syncRetry;

    private void ScheduleAutoSync(SyncScope scope, int delayMs = 800)
    {
        if (_applyingSync || !_store.SyncAuto || string.IsNullOrWhiteSpace(_store.SyncDir))
            return;

        lock (_syncGate)
        {
            _pendingSyncScope |= scope;
            if (_syncTimer is null)
                _syncTimer = new Timer(_ => RunDebouncedSync(), null, delayMs, Timeout.Infinite);
            else
                _syncTimer.Change(delayMs, Timeout.Infinite);
        }
    }

    private void RunDebouncedSync()
    {
        SyncScope scope;
        lock (_syncGate)
        {
            scope = _pendingSyncScope;
            _pendingSyncScope = SyncScope.None;
        }
        if (scope == SyncScope.None || _applyingSync || !_store.SyncAuto || string.IsNullOrWhiteSpace(_store.SyncDir))
            return;

        try
        {
            var r = SyncService.Push(_store, _db, scope, force: false, onlyIfChanged: true);
            if (string.IsNullOrEmpty(r.Error))
                _syncRetry = 0;
            else if (!_loadsClosed && _syncRetry < SyncRetryDelaysMs.Length)
                ScheduleAutoSync(scope, SyncRetryDelaysMs[_syncRetry++]);

            if (r.Conflicts.Count > 0)
                NotifySyncConflicts(r.Conflicts);
            else if (r.HasAnyPush)
                Services.Log.Info("跨机同步", "自動推送：" + r.FormatPushedFiles());
        }
        catch (Exception ex)
        {
            Services.Log.Warn("跨机同步", "背景自動推送失敗", ex);
        }
    }

    private void NotifySyncConflicts(List<string> files)
    {
        if (_syncConflictNotified) return;
        _syncConflictNotified = true;
        string msg = Lang.T("同步资料夹有较新版本，已略过自动覆盖：") + string.Join("、", files) + Lang.T("（请到设置 → 跨机同步确认拉取或推送）");
        _ = Dispatcher.BeginInvoke(new Action(() => ShowToast(msg)), DispatcherPriority.Background);
    }

    private void FlushAutoSync()
    {
        SyncScope pending;
        lock (_syncGate)
        {
            var timer = _syncTimer;
            _syncTimer = null;
            timer?.Dispose();
            pending = _pendingSyncScope;
            _pendingSyncScope = SyncScope.None;
        }

        if (!_store.SyncAuto || string.IsNullOrWhiteSpace(_store.SyncDir))
            return;

        try
        {
            var r = SyncService.Push(_store, _db, pending | SyncScope.All, force: false, onlyIfChanged: true);
            if (r.HasAnyPush)
                Services.Log.Info("跨机同步", "關窗前自動推送：" + r.FormatPushedFiles());
            else if (r.Conflicts.Count > 0)
                Services.Log.Warn("跨机同步", "關窗時偵測到遠端較新版本，已保留遠端未覆蓋：" + string.Join("、", r.Conflicts));
        }
        catch (Exception ex)
        {
            Services.Log.Warn("跨机同步", "關窗自動推送失敗", ex);
        }
    }

    private void ApplySyncedStateToUi(SyncResult r)
    {
        if (!r.HasAnyPull) return;

        _applyingSync = true;
        try
        {
            // 標籤、手填分類／描述、語言與標籤顯示都可能被遠端改掉，共用清單一律重建
            if (r.PulledPrefs || r.PulledTags) BumpDataVersion();

            if (r.PulledPrefs)
            {
                _isDark = !string.Equals(_store.Theme, "light", StringComparison.OrdinalIgnoreCase);
                ApplyTheme(_isDark);
                ApplyAccentFromStore();
                SurfaceTheme.Apply(_store.Glass, _store.Radius, _store.PillStyle);
                ApplyMica(_store.Mica);
                Lang.Set(_store.LangCode);
                Lang.ApplyToAllWindows();
                RefreshLocalizedDynamicUi();
                ApplyUiMetrics();
                ApplyUcsCardMetrics();
                RebuildShortcutLookup();
                Controls.SmoothScroll.Enabled = _store.ScrollAnim;
                Controls.SmoothScroll.DurationMs = _store.ScrollAnimMs > 0 ? _store.ScrollAnimMs : 140;
                RefreshQuickTerms();
                SyncTogglePills();
                ApplyStripOrders();
                RefreshUcsBadges();
            }

            if (r.PulledTags)
            {
                RefreshSmartFolders();
                ReloadMeta();
                InitTagPanel();
            }

            if (r.PulledOrganize)
            {
                var desired = new HashSet<string>(
                    (_store.Libraries ?? new List<string>()).Select(TryFullPath),
                    StringComparer.OrdinalIgnoreCase);

                var toRemove = _libs.Keys.Where(k => !desired.Contains(TryFullPath(k))).ToList();
                foreach (var rem in toRemove)
                {
                    _libs.Remove(rem);
                    if (_lib?.RootPath.Equals(rem, StringComparison.OrdinalIgnoreCase) == true)
                        _lib = null;
                }

                var rootsToScan = new List<string>();
                foreach (var raw in _store.Libraries ?? new List<string>())
                {
                    string root = TryFullPath(raw);
                    if (!Directory.Exists(root)) continue;
                    string norm = Indexer.Normalize(root);
                    if (!_libs.ContainsKey(norm))
                    {
                        AddLibraryNode(norm);
                        rootsToScan.Add(norm);
                    }
                    else
                    {
                        var lib = _libs[norm];
                        lib.Name = _store.NameOf(norm);
                        if (lib.Root is not null) lib.Root.Name = lib.Name;
                        if (lib.TotalFiles == 0) rootsToScan.Add(norm);
                    }
                }

                _perDirCache.Clear();
                BumpDataVersion();
                RefreshCollections();
                RebuildSidebar();

                if (_libs.Count == 0)
                {
                    ClearSearch();
                    ShowEmpty();
                }
                else
                {
                    ReloadCurrentView(_viewLibRoot);
                }

                if (rootsToScan.Count > 0)
                    EnqueueLibraryScan(rootsToScan);
            }
        }
        finally
        {
            _applyingSync = false;
        }
    }
}
