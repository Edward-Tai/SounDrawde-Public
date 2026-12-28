using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoundVault.App.Models;

namespace SoundVault.App.Services;

[Flags]
public enum SyncScope
{
    None = 0,
    Organize = 1,
    Tags = 2,
    Prefs = 4,
    StoreOnly = Organize | Prefs,
    All = Organize | Tags | Prefs
}

public sealed class SyncEnvelope<T>
{
    public int SchemaVersion { get; set; } = 1;
    public long UpdatedAtUtc { get; set; }
    public string Machine { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public T Data { get; set; } = default!;
}

public sealed class SyncOrganizePayload
{
    public List<string> Libraries { get; set; } = new();
    public SortedDictionary<string, string> LibraryNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<Collection> Collections { get; set; } = new();
    public List<FavFolder> FavFolders { get; set; } = new();
    public List<string> FavRootFolders { get; set; } = new();
    public List<string> FavRootPaths { get; set; } = new();
    public string FavSortMode { get; set; } = "custom";
    public bool FavSortDesc { get; set; }
    public SortedDictionary<string, long> FavAddedAt { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public SortedDictionary<string, UserAsset> Assets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public SortedDictionary<string, string> FolderColors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public SortedDictionary<string, string> FxChains { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class SyncTagsPayload
{
    public List<SyncTagDef> Tags { get; set; } = new();
    public SortedDictionary<string, List<string>> AssetTags { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<SyncSavedQuery> SavedQueries { get; set; } = new();
    public List<SyncFileMeta> FileMeta { get; set; } = new();
    public List<string> TagGroups { get; set; } = new();
    public List<string> TagPalette { get; set; } = new();
}

public sealed class SyncPrefsPayload
{
    public SortedDictionary<string, string[]> CustomShortcuts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public SortedDictionary<string, string> FxPresets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> CleanupRules { get; set; } = new();
    public List<string> QuickTerms { get; set; } = new();
    public string ExportTemplate { get; set; } = "{n:00}_{name}";
    public string Theme { get; set; } = "dark";
    public string? Accent { get; set; }
    public List<string> AccentHistory { get; set; } = new();
    public List<string> AccentFavorites { get; set; } = new();
    public double Glass { get; set; } = 0.5;
    public double Radius { get; set; } = 1.0;
    public string PillStyle { get; set; } = SurfaceTheme.DefaultPillStyle;
    public bool Mica { get; set; }
    public string LangCode { get; set; } = "zh-Hant";
    public bool HoverPreview { get; set; } = true;
    public bool ClickAutoPlay { get; set; } = true;
    public bool ShowUcsBadge { get; set; }
    public bool SearchRelevanceSort { get; set; } = true;
    public string LoopMode { get; set; } = "Whole";
    public bool DeepMode { get; set; }
    public bool AutoTrimSilence { get; set; }
    public double AutoTrimThresholdDb { get; set; } = -50.0;
    public bool ShowTransients { get; set; } = true;
    public int TransientSensitivity { get; set; } = 1;
    public bool DragAppliesExportChain { get; set; } = true;
    public bool ListView { get; set; }
    public string UiFontFamily { get; set; } = "";
    public bool BoldFileName { get; set; }
    public bool ScrollAnim { get; set; } = true;
    public int ScrollAnimMs { get; set; } = 140;
    public double KnobSensitivity { get; set; } = 0.0012;
    public double FxPreviewSeconds { get; set; } = 8;
    public string AiTextViewMode { get; set; } = "dual";
    public string AiSimilarMode { get; set; } = "balanced";
    public bool AiExcludeVo { get; set; } = true;
    public bool ProcPitchInteger { get; set; }
    public List<string> SideTabOrder { get; set; } = new();
    public List<string> PlayerPillOrder { get; set; } = new();
}

public sealed class SyncResult
{
    public bool PulledOrganize { get; set; }
    public bool PulledTags { get; set; }
    public bool PulledPrefs { get; set; }
    public bool PushedOrganize { get; set; }
    public bool PushedTags { get; set; }
    public bool PushedPrefs { get; set; }
    public List<string> Conflicts { get; } = new();
    public string? Error { get; set; }

    public bool HasAnyPull => PulledOrganize || PulledTags || PulledPrefs;
    public bool HasAnyPush => PushedOrganize || PushedTags || PushedPrefs;

    public void MergeFrom(SyncResult other)
    {
        PulledOrganize |= other.PulledOrganize;
        PulledTags |= other.PulledTags;
        PulledPrefs |= other.PulledPrefs;
        PushedOrganize |= other.PushedOrganize;
        PushedTags |= other.PushedTags;
        PushedPrefs |= other.PushedPrefs;
        foreach (var c in other.Conflicts)
            if (!Conflicts.Contains(c, StringComparer.OrdinalIgnoreCase))
                Conflicts.Add(c);
        if (!string.IsNullOrEmpty(other.Error))
            Error = other.Error;
    }

    public string FormatPulledFiles()
    {
        var list = new List<string>(3);
        if (PulledOrganize) list.Add(SyncService.OrganizeFile);
        if (PulledTags) list.Add(SyncService.TagsFile);
        if (PulledPrefs) list.Add(SyncService.PrefsFile);
        return string.Join("、", list);
    }

    public string FormatPushedFiles()
    {
        var list = new List<string>(3);
        if (PushedOrganize) list.Add(SyncService.OrganizeFile);
        if (PushedTags) list.Add(SyncService.TagsFile);
        if (PushedPrefs) list.Add(SyncService.PrefsFile);
        return string.Join("、", list);
    }
}

/// <summary>
/// 跨機同步（做法 B）：將輕量使用者資料拆成 3 份獨立 JSON 放在使用者指定的雲端同步夾，
/// 永遠排除 index.db、快取、日誌、單機硬體設定與 LlmApiKey。
/// </summary>
public static class SyncService
{
    public const string OrganizeFile = "organize.json";
    public const string TagsFile = "tags.json";
    public const string PrefsFile = "prefs.json";

    private static readonly object IoGate = new();

    private static readonly JsonSerializerOptions JsonWrite = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions JsonCompact = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions JsonRead = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static bool HasAnySyncFile(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
        return File.Exists(Path.Combine(dir, OrganizeFile))
            || File.Exists(Path.Combine(dir, TagsFile))
            || File.Exists(Path.Combine(dir, PrefsFile));
    }

    public static SyncResult Pull(Store store, IndexDb? db, SyncScope scope, bool force = false, bool saveStore = true)
    {
        var result = new SyncResult();
        string dir = (store.SyncDir ?? "").Trim();
        if (dir.Length == 0 || !Directory.Exists(dir)) return result;

        lock (IoGate)
        {
            bool storeDirty = false;

            if (scope.HasFlag(SyncScope.Organize) && store.SyncOrganize)
            {
                string path = Path.Combine(dir, OrganizeFile);
                if (TryReadEnvelope<SyncOrganizePayload>(path, out var env) && env?.Data is not null)
                {
                    string remoteHash = ComputeHash(env.Data);
                    string localHash = ComputeHash(BuildOrganizePayload(store));
                    bool shouldApply = force || (!string.Equals(remoteHash, localHash, StringComparison.Ordinal)
                                                 && (env.UpdatedAtUtc > store.SyncOrganizeStamp || store.SyncOrganizeStamp == 0));
                    if (shouldApply)
                    {
                        ApplyOrganizePayload(store, env.Data);
                        store.SyncOrganizeStamp = env.UpdatedAtUtc;
                        store.SyncOrganizeHash = remoteHash;
                        result.PulledOrganize = true;
                        storeDirty = true;
                    }
                    else if (string.Equals(remoteHash, localHash, StringComparison.Ordinal) &&
                             (env.UpdatedAtUtc > store.SyncOrganizeStamp || !string.Equals(store.SyncOrganizeHash, remoteHash, StringComparison.Ordinal)))
                    {
                        store.SyncOrganizeStamp = Math.Max(store.SyncOrganizeStamp, env.UpdatedAtUtc);
                        store.SyncOrganizeHash = remoteHash;
                        storeDirty = true;
                    }
                }
            }

            if (scope.HasFlag(SyncScope.Tags) && store.SyncTags && db is not null)
            {
                string path = Path.Combine(dir, TagsFile);
                if (TryReadEnvelope<SyncTagsPayload>(path, out var env) && env?.Data is not null)
                {
                    string remoteHash = ComputeHash(env.Data);
                    string localHash = ComputeHash(BuildTagsPayload(store, db));
                    bool shouldApply = force || (!string.Equals(remoteHash, localHash, StringComparison.Ordinal)
                                                 && (env.UpdatedAtUtc > store.SyncTagsStamp || store.SyncTagsStamp == 0));
                    if (shouldApply)
                    {
                        ApplyTagsPayload(store, db, env.Data);
                        store.SyncTagsStamp = env.UpdatedAtUtc;
                        store.SyncTagsHash = remoteHash;
                        result.PulledTags = true;
                        storeDirty = true;
                    }
                    else if (string.Equals(remoteHash, localHash, StringComparison.Ordinal) &&
                             (env.UpdatedAtUtc > store.SyncTagsStamp || !string.Equals(store.SyncTagsHash, remoteHash, StringComparison.Ordinal)))
                    {
                        store.SyncTagsStamp = Math.Max(store.SyncTagsStamp, env.UpdatedAtUtc);
                        store.SyncTagsHash = remoteHash;
                        storeDirty = true;
                    }
                }
            }

            if (scope.HasFlag(SyncScope.Prefs) && store.SyncPrefs)
            {
                string path = Path.Combine(dir, PrefsFile);
                if (TryReadEnvelope<SyncPrefsPayload>(path, out var env) && env?.Data is not null)
                {
                    string remoteHash = ComputeHash(env.Data);
                    string localHash = ComputeHash(BuildPrefsPayload(store));
                    bool shouldApply = force || (!string.Equals(remoteHash, localHash, StringComparison.Ordinal)
                                                 && (env.UpdatedAtUtc > store.SyncPrefsStamp || store.SyncPrefsStamp == 0));
                    if (shouldApply)
                    {
                        ApplyPrefsPayload(store, env.Data);
                        store.SyncPrefsStamp = env.UpdatedAtUtc;
                        store.SyncPrefsHash = remoteHash;
                        result.PulledPrefs = true;
                        storeDirty = true;
                    }
                    else if (string.Equals(remoteHash, localHash, StringComparison.Ordinal) &&
                             (env.UpdatedAtUtc > store.SyncPrefsStamp || !string.Equals(store.SyncPrefsHash, remoteHash, StringComparison.Ordinal)))
                    {
                        store.SyncPrefsStamp = Math.Max(store.SyncPrefsStamp, env.UpdatedAtUtc);
                        store.SyncPrefsHash = remoteHash;
                        storeDirty = true;
                    }
                }
            }

            if (storeDirty && saveStore)
                store.SaveQuietly();
        }

        return result;
    }

    public static SyncResult Push(Store store, IndexDb? db, SyncScope scope, bool force = false, bool onlyIfChanged = true, bool saveStore = true)
    {
        var result = new SyncResult();
        string dir = (store.SyncDir ?? "").Trim();
        if (dir.Length == 0) return result;

        try { Directory.CreateDirectory(dir); }
        catch (Exception ex)
        {
            result.Error = ex.Message;
            Log.Warn("跨机同步", "無法建立同步資料夾：" + dir, ex);
            return result;
        }

        lock (IoGate)
        {
            bool storeDirty = false;

            if (scope.HasFlag(SyncScope.Organize) && store.SyncOrganize)
            {
                var payload = BuildOrganizePayload(store);
                var (pushed, conflict, newStamp, newHash, metaChanged, err) =
                    PushOne(Path.Combine(dir, OrganizeFile), OrganizeFile, payload,
                            store.SyncOrganizeStamp, store.SyncOrganizeHash, force, onlyIfChanged);
                if (pushed) result.PushedOrganize = true;
                if (conflict) result.Conflicts.Add(OrganizeFile);
                if (err is not null) result.Error ??= err;
                if (metaChanged)
                {
                    store.SyncOrganizeStamp = newStamp;
                    store.SyncOrganizeHash = newHash;
                    storeDirty = true;
                }
            }

            if (scope.HasFlag(SyncScope.Tags) && store.SyncTags && db is not null)
            {
                var payload = BuildTagsPayload(store, db);
                var (pushed, conflict, newStamp, newHash, metaChanged, err) =
                    PushOne(Path.Combine(dir, TagsFile), TagsFile, payload,
                            store.SyncTagsStamp, store.SyncTagsHash, force, onlyIfChanged);
                if (pushed) result.PushedTags = true;
                if (conflict) result.Conflicts.Add(TagsFile);
                if (err is not null) result.Error ??= err;
                if (metaChanged)
                {
                    store.SyncTagsStamp = newStamp;
                    store.SyncTagsHash = newHash;
                    storeDirty = true;
                }
            }

            if (scope.HasFlag(SyncScope.Prefs) && store.SyncPrefs)
            {
                var payload = BuildPrefsPayload(store);
                var (pushed, conflict, newStamp, newHash, metaChanged, err) =
                    PushOne(Path.Combine(dir, PrefsFile), PrefsFile, payload,
                            store.SyncPrefsStamp, store.SyncPrefsHash, force, onlyIfChanged);
                if (pushed) result.PushedPrefs = true;
                if (conflict) result.Conflicts.Add(PrefsFile);
                if (err is not null) result.Error ??= err;
                if (metaChanged)
                {
                    store.SyncPrefsStamp = newStamp;
                    store.SyncPrefsHash = newHash;
                    storeDirty = true;
                }
            }

            if (storeDirty && saveStore)
                store.SaveQuietly();
        }

        return result;
    }

    public static List<string> DetectNewerRemoteFiles(Store store, SyncScope scope)
    {
        var newer = new List<string>();
        string dir = (store.SyncDir ?? "").Trim();
        if (dir.Length == 0 || !Directory.Exists(dir)) return newer;

        void Check<T>(bool enabled, string fileName, long localStamp, string localHash)
        {
            if (!enabled) return;
            string path = Path.Combine(dir, fileName);
            if (!TryReadEnvelope<T>(path, out var env) || env is null) return;
            if (env.UpdatedAtUtc > localStamp &&
                (string.IsNullOrEmpty(localHash) || !string.Equals(env.ContentHash, localHash, StringComparison.Ordinal)))
                newer.Add(fileName);
        }

        Check<SyncOrganizePayload>(scope.HasFlag(SyncScope.Organize) && store.SyncOrganize, OrganizeFile, store.SyncOrganizeStamp, store.SyncOrganizeHash);
        Check<SyncTagsPayload>(scope.HasFlag(SyncScope.Tags) && store.SyncTags, TagsFile, store.SyncTagsStamp, store.SyncTagsHash);
        Check<SyncPrefsPayload>(scope.HasFlag(SyncScope.Prefs) && store.SyncPrefs, PrefsFile, store.SyncPrefsStamp, store.SyncPrefsHash);
        return newer;
    }

    public static string GetStatusSummary(Store store)
    {
        string dir = (store.SyncDir ?? "").Trim();
        if (dir.Length == 0)
            return Lang.T("状态：未设置同步文件夹");
        if (!Directory.Exists(dir))
            return Lang.T("状态：找不到同步文件夹，请确认路径或云盘已挂载");

        string FormatOne(string label, string fileName, bool enabled, long stamp)
        {
            if (!enabled) return $"{fileName}：{Lang.T("未勾选")}";
            bool exists = File.Exists(Path.Combine(dir, fileName));
            if (!exists) return $"{fileName}：{Lang.T("尚未建立")}";
            if (stamp > 0)
            {
                var dt = new DateTime(stamp, DateTimeKind.Utc).ToLocalTime();
                return $"{fileName}：{dt:MM-dd HH:mm}";
            }
            return $"{fileName}：{Lang.T("已存在（待同步）")}";
        }

        var parts = new[]
        {
            FormatOne("organize", OrganizeFile, store.SyncOrganize, store.SyncOrganizeStamp),
            FormatOne("tags", TagsFile, store.SyncTags, store.SyncTagsStamp),
            FormatOne("prefs", PrefsFile, store.SyncPrefs, store.SyncPrefsStamp)
        };
        string mode = store.SyncAuto ? Lang.T("自动同步：开") : Lang.T("自动同步：关");
        return mode + "\n" + string.Join("　·　", parts);
    }

    /// <summary>同步檔被雲端程式短暫占用時的重試間隔。</summary>
    private static readonly int[] BusyRetryMs = { 100, 200, 400 };

    private static bool IsBusy(Exception ex) =>
        ex is UnauthorizedAccessException
        || (ex is IOException and not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException));

    /// <summary>
    /// 推送一份同步檔；被占用時稍等再試。每次重試都重新讀遠端內容再判斷，
    /// 避免蓋掉雲端程式剛下載好的較新版本。
    /// </summary>
    private static (bool Pushed, bool Conflict, long Stamp, string Hash, bool MetaChanged, string? Error)
        PushOne<T>(string path, string fileName, T payload, long storedStamp, string storedHash, bool force, bool onlyIfChanged)
        where T : class
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return PushOnce(path, payload, storedStamp, storedHash, force, onlyIfChanged);
            }
            catch (Exception ex) when (IsBusy(ex) && attempt < BusyRetryMs.Length)
            {
                Thread.Sleep(BusyRetryMs[attempt]);
            }
            catch (Exception ex)
            {
                Log.Warn("跨机同步", "寫入同步檔失敗：" + fileName, ex);
                return (false, false, storedStamp, storedHash, false, ex.Message);
            }
        }
    }

    private static (bool Pushed, bool Conflict, long Stamp, string Hash, bool MetaChanged, string? Error)
        PushOnce<T>(string path, T payload, long storedStamp, string storedHash, bool force, bool onlyIfChanged)
        where T : class
    {
        string localHash = ComputeHash(payload);
        bool exists = File.Exists(path);

        if (onlyIfChanged && !force && exists && string.Equals(localHash, storedHash, StringComparison.Ordinal))
            return (false, false, storedStamp, storedHash, false, null);

        if (!force && exists && TryReadEnvelope<T>(path, out var remote, throwIfBusy: true) && remote is not null && remote.Data is not null)
        {
            string remoteHash = string.IsNullOrEmpty(remote.ContentHash) ? ComputeHash(remote.Data) : remote.ContentHash;
            if (string.Equals(remoteHash, localHash, StringComparison.Ordinal))
            {
                long alignStamp = Math.Max(storedStamp, remote.UpdatedAtUtc);
                bool dirty = alignStamp != storedStamp || !string.Equals(storedHash, localHash, StringComparison.Ordinal);
                return (false, false, alignStamp, localHash, dirty, null);
            }
            if (remote.UpdatedAtUtc > storedStamp)
                return (false, true, storedStamp, storedHash, false, null);
        }

        long stamp = Math.Max(DateTime.UtcNow.Ticks, storedStamp + 1);
        var env = new SyncEnvelope<T>
        {
            SchemaVersion = 1,
            UpdatedAtUtc = stamp,
            Machine = Environment.MachineName,
            ContentHash = localHash,
            Data = payload
        };

        string tmp = path + ".tmp." + Guid.NewGuid().ToString("N")[..6];
        try
        {
            string json = JsonSerializer.Serialize(env, JsonWrite);
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
            return (true, false, stamp, localHash, true, null);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <param name="throwIfBusy">推送前比對用：讀不到遠端時不可當成「沒有遠端」而直接覆蓋。</param>
    private static bool TryReadEnvelope<T>(string path, out SyncEnvelope<T>? env, bool throwIfBusy = false)
    {
        env = null;
        if (!File.Exists(path)) return false;
        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            env = JsonSerializer.Deserialize<SyncEnvelope<T>>(json, JsonRead);
            return env is not null;
        }
        catch (Exception ex) when (!(throwIfBusy && IsBusy(ex)))
        {
            Log.Warn("跨机同步", "讀取同步檔失敗（已安全跳過）：" + Path.GetFileName(path), ex);
            return false;
        }
    }

    private static string ComputeHash<T>(T payload)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonCompact);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static SyncOrganizePayload BuildOrganizePayload(Store store)
    {
        return new SyncOrganizePayload
        {
            Libraries = new List<string>(store.Libraries ?? new()),
            LibraryNames = ToSortedDict(store.LibraryNames),
            Collections = CloneJson(store.Collections ?? new()),
            FavFolders = CloneJson(store.FavFolders ?? new()),
            FavRootFolders = new List<string>(store.FavRootFolders ?? new()),
            FavRootPaths = new List<string>(store.FavRootPaths ?? new()),
            FavSortMode = string.IsNullOrWhiteSpace(store.FavSortMode) ? "custom" : store.FavSortMode,
            FavSortDesc = store.FavSortDesc,
            FavAddedAt = new SortedDictionary<string, long>(store.FavAddedAt ?? new(), StringComparer.OrdinalIgnoreCase),
            Assets = ToSortedDict(store.Assets),
            FolderColors = ToSortedDict(store.FolderColors),
            FxChains = ToSortedDict(store.FxChains)
        };
    }

    private static void ApplyOrganizePayload(Store store, SyncOrganizePayload data)
    {
        store.Libraries = new List<string>(data.Libraries ?? new());
        store.LibraryNames = new Dictionary<string, string>(data.LibraryNames ?? new(), StringComparer.OrdinalIgnoreCase);
        store.Collections = CloneJson(data.Collections ?? new());
        store.FavFolders = CloneJson(data.FavFolders ?? new());
        store.FavRootFolders = new List<string>(data.FavRootFolders ?? new());
        store.FavRootPaths = new List<string>(data.FavRootPaths ?? new());
        store.FavSortMode = string.IsNullOrWhiteSpace(data.FavSortMode) ? "custom" : data.FavSortMode;
        store.FavSortDesc = data.FavSortDesc;
        store.FavAddedAt = new Dictionary<string, long>(data.FavAddedAt ?? new(), StringComparer.OrdinalIgnoreCase);
        store.Assets = new Dictionary<string, UserAsset>(data.Assets ?? new(), StringComparer.OrdinalIgnoreCase);
        store.FolderColors = new Dictionary<string, string>(data.FolderColors ?? new(), StringComparer.OrdinalIgnoreCase);
        store.FxChains = new Dictionary<string, string>(data.FxChains ?? new(), StringComparer.OrdinalIgnoreCase);
    }

    private static SyncTagsPayload BuildTagsPayload(Store store, IndexDb db)
    {
        var dbData = db.ExportSyncUserData();
        var sortedAssetTags = new SortedDictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in dbData.AssetTags)
        {
            var list = kv.Value.Where(t => !string.IsNullOrWhiteSpace(t))
                               .Select(t => t.Trim())
                               .Distinct(StringComparer.OrdinalIgnoreCase)
                               .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                               .ToList();
            if (list.Count > 0)
                sortedAssetTags[kv.Key] = list;
        }

        return new SyncTagsPayload
        {
            Tags = dbData.Tags
                .OrderBy(t => t.Ord)
                .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            AssetTags = sortedAssetTags,
            SavedQueries = dbData.SavedQueries
                .OrderBy(q => q.Ord)
                .ThenBy(q => q.Name, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            FileMeta = dbData.FileMeta
                .OrderBy(m => m.Path, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            TagGroups = new List<string>(store.TagGroups ?? new()),
            TagPalette = new List<string>(store.TagPalette ?? new())
        };
    }

    private static void ApplyTagsPayload(Store store, IndexDb db, SyncTagsPayload data)
    {
        var assetTags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (data.AssetTags is not null)
        {
            foreach (var kv in data.AssetTags)
                assetTags[kv.Key] = kv.Value is null ? new List<string>() : new List<string>(kv.Value);
        }

        db.ReplaceSyncUserData(new SyncDbUserData(
            data.Tags ?? new List<SyncTagDef>(),
            assetTags,
            data.SavedQueries ?? new List<SyncSavedQuery>(),
            data.FileMeta ?? new List<SyncFileMeta>()));

        store.TagGroups = new List<string>(data.TagGroups ?? new());
        store.TagPalette = new List<string>(data.TagPalette ?? new());
    }

    private static SyncPrefsPayload BuildPrefsPayload(Store store)
    {
        return new SyncPrefsPayload
        {
            CustomShortcuts = ToSortedDict(store.CustomShortcuts),
            FxPresets = ToSortedDict(store.FxPresets),
            CleanupRules = new List<string>(store.CleanupRules ?? new()),
            QuickTerms = new List<string>(store.QuickTerms ?? new()),
            ExportTemplate = store.ExportTemplate ?? "{n:00}_{name}",
            Theme = store.Theme ?? "dark",
            Accent = store.Accent,
            AccentHistory = new List<string>(store.AccentHistory ?? new()),
            AccentFavorites = new List<string>(store.AccentFavorites ?? new()),
            Glass = store.Glass,
            Radius = store.Radius,
            PillStyle = SurfaceTheme.NormalizePillStyle(store.PillStyle),
            Mica = store.Mica,
            LangCode = store.LangCode ?? "zh-Hant",
            HoverPreview = store.HoverPreview,
            ClickAutoPlay = store.ClickAutoPlay,
            ShowUcsBadge = store.ShowUcsBadge,
            SearchRelevanceSort = store.SearchRelevanceSort,
            LoopMode = store.LoopMode ?? "Whole",
            DeepMode = store.DeepMode,
            AutoTrimSilence = store.AutoTrimSilence,
            AutoTrimThresholdDb = store.AutoTrimThresholdDb,
            ShowTransients = store.ShowTransients,
            TransientSensitivity = store.TransientSensitivity,
            DragAppliesExportChain = store.DragAppliesExportChain,
            ListView = store.ListView,
            UiFontFamily = store.UiFontFamily ?? "",
            BoldFileName = store.BoldFileName,
            ScrollAnim = store.ScrollAnim,
            ScrollAnimMs = store.ScrollAnimMs,
            KnobSensitivity = store.KnobSensitivity,
            FxPreviewSeconds = store.FxPreviewSeconds,
            AiTextViewMode = store.AiTextViewMode ?? "dual",
            AiSimilarMode = store.AiSimilarMode ?? "balanced",
            AiExcludeVo = store.AiExcludeVo,
            ProcPitchInteger = store.ProcPitchInteger,
            SideTabOrder = StripOrder.Normalize(store.SideTabOrder, StripOrder.DefaultSideTabs),
            PlayerPillOrder = StripOrder.Normalize(store.PlayerPillOrder, StripOrder.DefaultPlayerPills)
        };
    }

    private static void ApplyPrefsPayload(Store store, SyncPrefsPayload data)
    {
        store.CustomShortcuts = new Dictionary<string, string[]>(data.CustomShortcuts ?? new(), StringComparer.OrdinalIgnoreCase);
        store.FxPresets = new Dictionary<string, string>(data.FxPresets ?? new(), StringComparer.OrdinalIgnoreCase);
        store.CleanupRules = new List<string>(data.CleanupRules ?? new());
        store.QuickTerms = new List<string>(data.QuickTerms ?? new());
        store.ExportTemplate = string.IsNullOrWhiteSpace(data.ExportTemplate) ? "{n:00}_{name}" : data.ExportTemplate;
        store.Theme = string.IsNullOrWhiteSpace(data.Theme) ? "dark" : data.Theme;
        store.Accent = data.Accent;
        store.AccentHistory = new List<string>(data.AccentHistory ?? new());
        store.AccentFavorites = new List<string>(data.AccentFavorites ?? new());
        store.Glass = data.Glass;
        store.Radius = data.Radius;
        store.PillStyle = SurfaceTheme.NormalizePillStyle(data.PillStyle);
        store.Mica = data.Mica;
        store.LangCode = string.IsNullOrWhiteSpace(data.LangCode) ? "zh-Hant" : data.LangCode;
        store.HoverPreview = data.HoverPreview;
        store.ClickAutoPlay = data.ClickAutoPlay;
        store.ShowUcsBadge = data.ShowUcsBadge;
        store.SearchRelevanceSort = data.SearchRelevanceSort;
        store.LoopMode = string.IsNullOrWhiteSpace(data.LoopMode) ? "Whole" : data.LoopMode;
        store.DeepMode = data.DeepMode;
        store.AutoTrimSilence = data.AutoTrimSilence;
        store.AutoTrimThresholdDb = data.AutoTrimThresholdDb;
        store.ShowTransients = data.ShowTransients;
        store.TransientSensitivity = data.TransientSensitivity;
        store.DragAppliesExportChain = data.DragAppliesExportChain;
        store.ListView = data.ListView;
        store.UiFontFamily = data.UiFontFamily ?? "";
        store.BoldFileName = data.BoldFileName;
        store.ScrollAnim = data.ScrollAnim;
        store.ScrollAnimMs = data.ScrollAnimMs;
        store.KnobSensitivity = data.KnobSensitivity;
        store.FxPreviewSeconds = data.FxPreviewSeconds;
        store.AiTextViewMode = string.IsNullOrWhiteSpace(data.AiTextViewMode) ? "dual" : data.AiTextViewMode;
        store.AiSimilarMode = string.IsNullOrWhiteSpace(data.AiSimilarMode) ? "balanced" : data.AiSimilarMode;
        store.AiExcludeVo = data.AiExcludeVo;
        store.ProcPitchInteger = data.ProcPitchInteger;
        store.SideTabOrder = StripOrder.Normalize(data.SideTabOrder, StripOrder.DefaultSideTabs);
        store.PlayerPillOrder = StripOrder.Normalize(data.PlayerPillOrder, StripOrder.DefaultPlayerPills);
    }

    private static SortedDictionary<string, TValue> ToSortedDict<TValue>(Dictionary<string, TValue>? src)
    {
        var dst = new SortedDictionary<string, TValue>(StringComparer.OrdinalIgnoreCase);
        if (src is null) return dst;
        foreach (var kv in src)
            if (kv.Key is not null)
                dst[kv.Key] = kv.Value;
        return dst;
    }

    private static T CloneJson<T>(T value)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonCompact);
        return JsonSerializer.Deserialize<T>(bytes, JsonRead)!;
    }
}
