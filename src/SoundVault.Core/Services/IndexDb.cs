using System.Data;
using System.IO;
using Microsoft.Data.Sqlite;

namespace SoundVault.App.Services;

/// <summary>音频扩展名白名单（扫描与拖拽共用一份）。</summary>
public static class AudioFormats
{
    public static readonly HashSet<string> Exts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".aif", ".aiff", ".mp3", ".flac", ".m4a", ".ogg", ".opus", ".wma"
    };

    public static bool IsAudio(string path) => Exts.Contains(Path.GetExtension(path));
}

/// <summary>索引里的一行文件记录（不依赖 UI）。</summary>
public sealed class FileRow
{
    public string Path { get; init; } = "";
    public string Dir { get; init; } = "";
    public string Name { get; init; } = "";
    public long Size { get; set; }
    public long Mtime { get; set; }
    public int SampleRate { get; set; }
    public int Channels { get; set; }
    public int Bits { get; set; }
    public double DurationMs { get; set; }
    public byte[]? Peaks { get; set; }
    public bool Ok { get; set; } = true;
    public bool Missing { get; set; }        // 索引里有、磁盘上没了（硬盘没插 / 文件被挪走）

    /// <summary>索引库缓存下来的 UCS 一级（B 批性能：避免每行重算）。</summary>
    public string UcsCat { get; set; } = "";

    /// <summary>索引库缓存下来的 UCS 二级。</summary>
    public string UcsSub { get; set; } = "";

    /// <summary>索引庫快取下來的音檔內嵌 Metadata 描述（null = 尚未讀取、"" = 已讀但無內容）。</summary>
    public string? MetaDesc { get; set; }

    /// <summary>進階聲學屬性（LUFS / 峰值 dBFS / 估算調性 / 立體聲寬度 / 分析版本）。</summary>
    public double? Lufs { get; set; }
    public double? PeakDb { get; set; }
    public string? EstKey { get; set; }
    public double? StereoWidth { get; set; }
    public int AcousticVer { get; set; }
}

/// <summary>批次寫入聲學屬性的資料列。</summary>
public readonly record struct AcousticRow(string Path, double Lufs, double PeakDb, string EstKey, double StereoWidth, int Ver);

/// <summary>跨機同步（tags.json）用的標籤／搜尋／手填元資料快照。</summary>
public sealed record SyncTagDef(string Name, string Color, string Group, int Ord);
public sealed record SyncSavedQuery(string Name, string Query, int Ord);
public sealed record SyncFileMeta(string Path, string Cat, string Sub, string Desc);
public sealed record SyncDbUserData(
    List<SyncTagDef> Tags,
    Dictionary<string, List<string>> AssetTags,
    List<SyncSavedQuery> SavedQueries,
    List<SyncFileMeta> FileMeta);

/// <summary>
/// SQLite 索引库：只存"能从文件本身读出来的事实"（元信息 + 波形峰值），
/// 用户数据（评分/收藏/库列表）仍在 store.json，两者通过绝对路径关联。
/// 位置：%LocalAppData%\SounDrawde\index.db
/// </summary>
/// <summary>索引库被另一个声渊实例占用（不能自愈，也不能重建）。</summary>
public sealed class IndexDbLockedException : Exception
{
    public IndexDbLockedException(string path)
        : base("索引库正被另一个声渊实例使用：" + path) { }
}

public sealed class IndexDb : IDisposable
{
    private const int SchemaVersion = 3;
    private readonly SqliteConnection _cn;
    private readonly object _gate = new();

    /// <summary>標籤、已儲存搜尋或手填元資料變更時觸發（一律於鎖外呼叫；ReplaceSyncUserData 不觸發）。</summary>
    public event Action? UserDataChanged;

    private void NotifyUserDataChanged() => UserDataChanged?.Invoke();

    public string FilePath { get; }

    private IndexDb(SqliteConnection cn, string path)
    {
        _cn = cn;
        FilePath = path;
    }

    public static string DefaultPath
    {
        get
        {
            var dir = AppPaths.DataDir;   // 便携模式：exe 旁边的 data\
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "index.db");
        }
    }

    public static IndexDb Open(string? path = null)
    {
        path ??= DefaultPath;

        // ① 正常打开
        try { return OpenCore(path); }
        catch (Exception ex) { Log.Warn("索引库", "首次打开失败，准备自愈", ex); }

        // ② 先判断"是不是被另一个声渊占着"：这种情况绝不能删 WAL / 改名，那是别人的库
        if (IsFileLocked(path))
        {
            Log.Warn("索引库", "索引库被另一个进程占用，放弃自愈（避免破坏对方正在用的库）");
            throw new IndexDbLockedException(path);
        }

        // ③ 自愈第一招：上次进程被强杀会留下 WAL/SHM，清掉再试
        try
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
            return OpenCore(path);
        }
        catch (Exception ex) { Log.Warn("索引库", "清 WAL 后仍打不开，准备重建", ex); }

        // ③ 自愈第二招：把坏库改名留档，重建空库（索引可重建；评分/标签在 store.json 与库表里）
        try
        {
            SqliteConnection.ClearAllPools();
            string bak = path + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            if (File.Exists(path)) File.Move(path, bak, overwrite: false);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
            Log.Warn("索引库", "索引库损坏，旧库已留档为 " + Path.GetFileName(bak) + "，将重建索引");
            return OpenCore(path);
        }
        catch (Exception ex) { Log.Error("索引库", "重建也失败：" + ex.Message); throw; }
    }

    /// <summary>库文件是否正被别的进程独占（多半是另一个声渊实例）。</summary>
    public static bool IsFileLocked(string path)
    {
        if (!File.Exists(path)) return false;

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException) { return true; }
        catch { return false; }
    }
    private static IndexDb OpenCore(string path)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();

        var cn = new SqliteConnection(cs);
        cn.Open();
        var db = new IndexDb(cn, path);
        db.Init();
        return db;
    }

    private static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch { }
    }

    private void Init()
    {
        Exec("PRAGMA journal_mode=WAL;");
        Exec("PRAGMA synchronous=NORMAL;");
        Exec("PRAGMA temp_store=MEMORY;");
        Exec("""
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT);
            CREATE TABLE IF NOT EXISTS files(
                id     INTEGER PRIMARY KEY,
                lib    TEXT NOT NULL,
                dir    TEXT NOT NULL,
                name   TEXT NOT NULL,
                path   TEXT NOT NULL UNIQUE,
                ext    TEXT NOT NULL,
                size   INTEGER NOT NULL,
                mtime  INTEGER NOT NULL,
                sr     INTEGER NOT NULL DEFAULT 0,
                ch     INTEGER NOT NULL DEFAULT 0,
                bits   INTEGER NOT NULL DEFAULT 0,
                dur    REAL    NOT NULL DEFAULT 0,
                peaks  BLOB,
                ok     INTEGER NOT NULL DEFAULT 1,
                missing INTEGER NOT NULL DEFAULT 0,
                ucs_cat TEXT,
                ucs_sub TEXT,
                meta_desc TEXT,
                lufs REAL,
                peak_db REAL,
                est_key TEXT,
                stereo_width REAL,
                acoustic_ver INTEGER NOT NULL DEFAULT 0
            );
            DROP INDEX IF EXISTS ix_files_lib;
            -- 沒有查詢使用（name 不作條件或排序；指紋待補僅測試呼叫），白佔空間並拖慢寫入
            DROP INDEX IF EXISTS ix_files_name;
            DROP INDEX IF EXISTS ix_files_fp_missing;
            CREATE INDEX IF NOT EXISTS ix_files_lib_dir ON files(lib, dir);
            CREATE INDEX IF NOT EXISTS ix_files_dir     ON files(dir COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS ix_files_mtime   ON files(mtime DESC);

            -- v0.6 组织层：标签与保存的查询（智能文件夹）
            CREATE TABLE IF NOT EXISTS tags(
                id    INTEGER PRIMARY KEY,
                name  TEXT NOT NULL UNIQUE COLLATE NOCASE
            );
            CREATE TABLE IF NOT EXISTS asset_tags(
                path    TEXT NOT NULL,
                tag_id  INTEGER NOT NULL,
                PRIMARY KEY(path, tag_id)
            );
            CREATE INDEX IF NOT EXISTS ix_asset_tags_tag  ON asset_tags(tag_id);
            DROP INDEX IF EXISTS ix_asset_tags_path;   -- 與主鍵 (path, tag_id) 的前綴重複

            -- 1.0.4.5 语义向量（int8 量化）：100 万条 ≈ 512 MB
            CREATE TABLE IF NOT EXISTS emb(
                path  TEXT PRIMARY KEY,
                model TEXT NOT NULL,
                ver   INTEGER NOT NULL,
                dim   INTEGER NOT NULL,
                vec   BLOB NOT NULL,
                scale REAL NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_emb_model ON emb(model, ver);

            -- 编码队列：prio 越小越先做（0 = 刚导入 / 收藏）
            CREATE TABLE IF NOT EXISTS emb_queue(
                path  TEXT PRIMARY KEY,
                prio  INTEGER NOT NULL DEFAULT 5,
                added INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS ix_emb_queue_prio ON emb_queue(prio, added);

            -- 杂项：模型版本、IVF 配置、失败计数
            CREATE TABLE IF NOT EXISTS emb_meta(
                k TEXT PRIMARY KEY,
                v TEXT
            );

            CREATE TABLE IF NOT EXISTS saved_queries(
                id     INTEGER PRIMARY KEY,
                name   TEXT NOT NULL UNIQUE COLLATE NOCASE,
                query  TEXT NOT NULL,
                ord    INTEGER NOT NULL DEFAULT 0
            );

            -- v1.0.4.3：用户手填的元数据（UCS 覆盖 + 描述）。只写索引库，不碰音频文件
            CREATE TABLE IF NOT EXISTS file_meta(
                path     TEXT PRIMARY KEY,
                ucs_cat  TEXT NOT NULL DEFAULT '',
                ucs_sub  TEXT NOT NULL DEFAULT '',
                descr    TEXT NOT NULL DEFAULT ''
            );
            """);

        // 老库补列（v3：missing）
        try
        {
            bool hasMissing = false;
            lock (_gate)
            {
                using var cmd = _cn.CreateCommand();
                cmd.CommandText = "PRAGMA table_info(files);";
                using var r = cmd.ExecuteReader();
                while (r.Read()) if (string.Equals(r.GetString(1), "missing", StringComparison.OrdinalIgnoreCase)) hasMissing = true;
            }
            if (!hasMissing) Exec("ALTER TABLE files ADD COLUMN missing INTEGER NOT NULL DEFAULT 0;");
        }
        catch { /* 补列失败不拦启动，读的时候按 0 处理 */ }

        // v1.0.4.3：标签的颜色 / 分组 / 排序（SuperTag 面板用）
        try
        {
            bool hasColor = false, hasGrp = false, hasOrd = false;
            lock (_gate)
            {
                using var cmd = _cn.CreateCommand();
                cmd.CommandText = "PRAGMA table_info(tags);";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string col = r.GetString(1);
                    if (string.Equals(col, "color", StringComparison.OrdinalIgnoreCase)) hasColor = true;
                    if (string.Equals(col, "grp", StringComparison.OrdinalIgnoreCase)) hasGrp = true;
                    if (string.Equals(col, "ord", StringComparison.OrdinalIgnoreCase)) hasOrd = true;
                }
            }
            if (!hasColor) Exec("ALTER TABLE tags ADD COLUMN color TEXT NOT NULL DEFAULT '';");
            if (!hasGrp) Exec("ALTER TABLE tags ADD COLUMN grp TEXT NOT NULL DEFAULT '';");
            if (!hasOrd) Exec("ALTER TABLE tags ADD COLUMN ord INTEGER NOT NULL DEFAULT 0;");
        }
        catch { /* 补列失败不拦启动 */ }

        // 補齊 files 表的 ucs_cat / ucs_sub / meta_desc / 聲學屬性欄位與索引
        lock (_gate)
        {
            EnsureUcsColumns();
            EnsureMetaDescColumn();
            EnsureAcousticColumns();
        }

        var v = ScalarLong("SELECT CAST(value AS INTEGER) FROM meta WHERE key='schema';");
        if (v != SchemaVersion)
            Exec($"INSERT INTO meta(key,value) VALUES('schema','{SchemaVersion}') ON CONFLICT(key) DO UPDATE SET value=excluded.value;");

        // 內建 Ogg Vorbis 解碼支援後，一次性將先前因系統無解碼器被標為 ok=0 的 .ogg 重置 mtime=0，啟動時自動補齊時長、波形與指紋
        try
        {
            if (EmbMetaGet("ogg_rescan_v1") != "1")
            {
                EnsureFingerprintColumns();
                Exec("UPDATE files SET mtime=0, sig=NULL WHERE ext='.ogg' AND (ok=0 OR sig='' OR sig='v2;skip');");
                EmbMetaSet("ogg_rescan_v1", "1");
            }
        }
        catch { }

        // 內建 4-bit ADPCM WAV 解碼支援後，一次性重置先前記成 dur<=0 或 4-bit 缺波形的 .wav，啟動時自動補齊時長、波形與指紋
        try
        {
            if (EmbMetaGet("adpcm_wav_rescan_v1") != "1")
            {
                EnsureFingerprintColumns();
                Exec("UPDATE files SET mtime=0, peaks=NULL, sig=NULL WHERE ext='.wav' AND missing=0 AND ok=1 AND (bits < 8 OR dur <= 0);");
                EmbMetaSet("adpcm_wav_rescan_v1", "1");
            }
        }
        catch { }
    }


    // ── 语义向量（1.0.4.5）─────────────────────────────────
    // 僅保留既有單元測試與 migration flag 使用的 EmbSave / EmbGet / EmbMetaGet / EmbMetaSet；
    // 其餘舊版佇列與全掃死碼（EmbEnqueue/Pending/Count/Take/Missing*/Drop*/All）已移除。

    public void EmbSave(string path, string model, int ver, int dim, byte[] vec, double scale)
    {
        lock (_gate)
        {
            using var tx = _cn.BeginTransaction();
            using var cmd = _cn.CreateCommand();
            cmd.Transaction = tx;

            cmd.CommandText =
                "INSERT INTO emb(path, model, ver, dim, vec, scale) VALUES($p,$m,$v,$d,$b,$s) " +
                "ON CONFLICT(path) DO UPDATE SET model=$m, ver=$v, dim=$d, vec=$b, scale=$s;";

            cmd.Parameters.AddWithValue("$p", path);
            cmd.Parameters.AddWithValue("$m", model);
            cmd.Parameters.AddWithValue("$v", ver);
            cmd.Parameters.AddWithValue("$d", dim);
            cmd.Parameters.AddWithValue("$b", vec);
            cmd.Parameters.AddWithValue("$s", scale);
            cmd.ExecuteNonQuery();

            cmd.Parameters.Clear();
            cmd.CommandText = "DELETE FROM emb_queue WHERE path=$p;";
            cmd.Parameters.AddWithValue("$p", path);
            cmd.ExecuteNonQuery();

            tx.Commit();
        }
    }

    /// <summary>取一个文件已存的向量（int8 反量化回 float）。没有就返回 null。</summary>
    public float[]? EmbGet(string path, string model, int ver)
    {
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT dim, vec, scale FROM emb WHERE path=$p AND model=$m AND ver=$v;";
            cmd.Parameters.AddWithValue("$p", path);
            cmd.Parameters.AddWithValue("$m", model);
            cmd.Parameters.AddWithValue("$v", ver);

            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;

            int dim = r.GetInt32(0);
            var bytes = (byte[])r.GetValue(1);
            double scale = r.GetDouble(2);
            var v = new float[Math.Min(dim, bytes.Length)];

            for (int i = 0; i < v.Length; i++) v[i] = (float)((sbyte)bytes[i] * scale);

            return v;
        }
    }

    /// <summary>emb_meta 的键值（状态机用：semantic_state / 进度等）。</summary>
    public string? EmbMetaGet(string key)
    {
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT v FROM emb_meta WHERE k=$k;";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string;
        }
    }

    public void EmbMetaSet(string key, string value)
    {
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "INSERT INTO emb_meta(k,v) VALUES($k,$v) ON CONFLICT(k) DO UPDATE SET v=$v;";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }
    }

    // ── 底层辅助 ────────────────────────────────────────────
    private void Exec(string sql)
    {
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
    }

    private long ScalarLong(string sql, params (string, object?)[] args)
    {
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
            var r = cmd.ExecuteScalar();
            return r is null or DBNull ? 0 : Convert.ToInt64(r);
        }
    }

    // ── 查询 ────────────────────────────────────────────────
    /// <summary>库里每个子文件夹的文件数（侧栏与文件夹卡片用）。</summary>
    public List<(string Dir, int Count)> FolderCounts(string lib)
    {
        var list = new List<(string, int)>();
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT dir, COUNT(*) FROM files WHERE lib=$lib GROUP BY dir ORDER BY dir;";
            cmd.Parameters.AddWithValue("$lib", lib);
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetString(0), r.GetInt32(1)));
        }
        return list;
    }

    /// <summary>將各目錄的直接音檔數沿父鏈向上累加，建立「目錄 → 含子目錄總音檔數」對照表。</summary>
    public static Dictionary<string, int> BuildFolderCountMap(IEnumerable<(string Dir, int Count)> raw)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (dir, n) in raw)
        {
            if (n <= 0 || string.IsNullOrWhiteSpace(dir)) continue;

            var cur = dir.TrimEnd('\\', '/');
            while (!string.IsNullOrEmpty(cur))
            {
                map.TryGetValue(cur, out int v);
                map[cur] = v + n;

                int cut = cur.LastIndexOf('\\');
                if (cut < 0) break;
                if (cut == 2 && cur.Length > 2 && cur[1] == ':')
                {
                    var drive = cur[..2];
                    map.TryGetValue(drive, out int dv);
                    map[drive] = dv + n;
                    break;
                }
                if (cut <= 2) break;
                cur = cur[..cut];
            }
        }
        return map;
    }

    /// <summary>查詢資料夾（含所有子目錄）的音檔總數；無紀錄回傳 0。</summary>
    public static int CountForFolder(IReadOnlyDictionary<string, int> perDir, string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return 0;
        var norm = folder.TrimEnd('\\', '/');
        return perDir.TryGetValue(norm, out int n) ? n : 0;
    }

    /// <summary>判斷子目錄清單中是否至少有一個內部（含深層子目錄）包含音檔。</summary>
    public static bool HasAudioChildDirectory(IEnumerable<string> childDirs, IReadOnlyDictionary<string, int> perDir) =>
        childDirs.Any(d => CountForFolder(perDir, d) > 0);

    public int CountUnder(string lib) =>
        (int)ScalarLong("SELECT COUNT(*) FROM files WHERE lib=$lib;", ("$lib", lib));

    private static string NormalizeDirArg(string dir)
    {
        if (string.IsNullOrEmpty(dir)) return dir;
        if (dir.Length == 2 && dir[1] == ':' && char.IsLetter(dir[0]))
            return dir + "\\";
        if (dir.Length >= 3 && dir[1] == ':' && (dir[2] == '\\' || dir[2] == '/') && dir[3..].Trim('\\', '/').Length == 0)
            return $"{dir[0]}:\\";
        return dir.TrimEnd('\\', '/');
    }

    private static bool IsDriveRoot(string norm) =>
        norm.Length == 3 && char.IsLetter(norm[0]) && norm[1] == ':' && norm[2] == '\\';

    public int CountInDir(string dir) =>
        (int)ScalarLong("SELECT COUNT(*) FROM files WHERE dir=$dir COLLATE NOCASE;", ("$dir", NormalizeDirArg(dir)));

    private const string FileCols = "path,dir,name,size,mtime,sr,ch,bits,dur,peaks,ok,missing,ucs_cat,ucs_sub,meta_desc,lufs,peak_db,est_key,stereo_width,acoustic_ver";
    private const string FileColsLight = "path,dir,name,size,mtime,sr,ch,bits,dur,NULL,ok,missing,ucs_cat,ucs_sub,meta_desc,lufs,peak_db,est_key,stereo_width,acoustic_ver";

    /// <summary>某一层文件夹里的音频文件。</summary>
    public List<FileRow> FilesInDir(string dir) =>
        Query($"SELECT {FileCols} FROM files WHERE dir=$p COLLATE NOCASE ORDER BY path;",
              ("$p", NormalizeDirArg(dir)));

    /// <summary>
    /// 按路径批量取（v1.0.4：群组里手动收集的路径，可以跨库，不能再依赖"当前库"）。
    /// 一次 IN 最多 400 个，避免 SQLite 参数上限。
    /// </summary>
    public List<FileRow> FilesByPaths(IEnumerable<string> paths)
    {
        var list = paths.Where(p => !string.IsNullOrWhiteSpace(p))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
        var rows = new List<FileRow>();

        for (int i = 0; i < list.Count; i += 400)
        {
            var chunk = list.GetRange(i, Math.Min(400, list.Count - i));
            var marks = string.Join(",", chunk.Select((_, k) => "$p" + k));
            var args = chunk.Select((p, k) => ("$p" + k, (object?)p)).ToArray();
            rows.AddRange(Query(
                $"SELECT {FileCols} FROM files WHERE path IN ({marks}) ORDER BY path;",
                args));
        }

        return rows;
    }

    /// <summary>整个库（递归）的音频文件。</summary>
    public List<FileRow> FilesUnder(string lib) =>
        Query($"SELECT {FileCols} FROM files WHERE lib=$p ORDER BY path;",
              ("$p", lib));

    /// <summary>全部库的音效（快捷入口「全部音效」用）。</summary>
    public List<FileRow> FilesAll() =>
        Query($"SELECT {FileCols} FROM files ORDER BY path;");

    /// <summary>整个库（递归）的轻量列表（不读 peaks 波形 BLOB，供全库搜索与按需补波形用）。</summary>
    public List<FileRow> FilesUnderLight(string lib) =>
        Query($"SELECT {FileColsLight} FROM files WHERE lib=$p ORDER BY path;",
              ("$p", lib));

    /// <summary>全部库的轻量列表（不读 peaks 波形 BLOB，供全库搜索与快捷浮窗用）。</summary>
    public List<FileRow> FilesAllLight() =>
        Query($"SELECT {FileColsLight} FROM files ORDER BY path;");

    /// <summary>
    /// 同 <see cref="FilesAllLight"/> 但分批取（路徑大於 <paramref name="afterPath"/> 的下一批）。
    /// 每批各自持鎖，背景載入全庫時 UI 執行緒的查詢不必等整庫讀完。
    /// </summary>
    public List<FileRow> FilesAllLightPage(string afterPath, int limit) =>
        Query($"SELECT {FileColsLight} FROM files WHERE path > $p ORDER BY path LIMIT $n;",
              ("$p", afterPath), ("$n", limit));

    /// <summary>全部库最近导入。</summary>
    public List<FileRow> FilesRecentAll(int limit) =>
        Query($"SELECT {FileCols} FROM files " +
              "ORDER BY mtime DESC, path LIMIT $n;", ("$n", limit));

    /// <summary>深度模式：某文件夹及其所有子文件夹（UNION ALL 避免 SQLite 3.53+ 對 OR 退化為全掃）。</summary>
    public List<FileRow> FilesUnderDir(string dir)
    {
        var norm = NormalizeDirArg(dir);
        if (IsDriveRoot(norm))
        {
            var hiRoot = norm[..2] + "]";
            return Query($"SELECT {FileCols} FROM files WHERE dir >= $lo COLLATE NOCASE AND dir < $hi COLLATE NOCASE ORDER BY path;",
                         ("$lo", norm), ("$hi", hiRoot));
        }

        var prefix = norm + "\\";
        var hi = norm + "]";
        return Query($"SELECT {FileCols} FROM files WHERE dir=$p COLLATE NOCASE " +
                     $"UNION ALL " +
                     $"SELECT {FileCols} FROM files WHERE dir >= $lo COLLATE NOCASE AND dir < $hi COLLATE NOCASE " +
                     $"ORDER BY path;",
                     ("$p", norm), ("$lo", prefix), ("$hi", hi));
    }

    /// <summary>重複排查用輕量查詢（不含 peaks BLOB，僅取存在且 size > 0 的音檔）。</summary>
    public List<FileRow> FilesForDuplicateCheck(string? scopeDir = null)
    {
        if (string.IsNullOrWhiteSpace(scopeDir))
            return Query($"SELECT {FileColsLight} FROM files WHERE missing=0 AND size>0 ORDER BY path;");

        var norm = NormalizeDirArg(scopeDir);
        if (IsDriveRoot(norm))
        {
            var hiRoot = norm[..2] + "]";
            return Query($"SELECT {FileColsLight} FROM files WHERE dir >= $lo COLLATE NOCASE AND dir < $hi COLLATE NOCASE AND missing=0 AND size>0 ORDER BY path;",
                         ("$lo", norm), ("$hi", hiRoot));
        }

        var prefix = norm + "\\";
        var hi = norm + "]";
        return Query($"SELECT {FileColsLight} FROM files WHERE dir=$p COLLATE NOCASE AND missing=0 AND size>0 " +
                     $"UNION ALL " +
                     $"SELECT {FileColsLight} FROM files WHERE dir >= $lo COLLATE NOCASE AND dir < $hi COLLATE NOCASE AND missing=0 AND size>0 " +
                     $"ORDER BY path;",
                     ("$p", norm), ("$lo", prefix), ("$hi", hi));
    }

    /// <summary>批次從索引庫與附屬資料表移除指定檔案路徑（不刪除磁碟檔案）。</summary>
    /// <param name="keepOf">清理重複副本時的「副本 → 保留檔」對照；有對應者先把標籤併到保留檔再移除。</param>
    public void RemovePaths(IEnumerable<string> paths, IReadOnlyDictionary<string, string>? keepOf = null)
    {
        var list = paths.Where(p => !string.IsNullOrWhiteSpace(p))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
        if (list.Count == 0) return;

        lock (_gate)
        {
            using var tx = _cn.BeginTransaction();
            using var cmd = _cn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT OR IGNORE INTO asset_tags(path, tag_id) SELECT $k, tag_id FROM asset_tags WHERE path=$p AND $k IS NOT NULL; " +
                "DELETE FROM files WHERE path=$p; " +
                "DELETE FROM asset_tags WHERE path=$p; " +
                "DELETE FROM file_meta WHERE path=$p; " +
                "DELETE FROM emb WHERE path=$p; " +
                "DELETE FROM emb_queue WHERE path=$p;";
            var pp = cmd.Parameters.Add("$p", SqliteType.Text);
            var pk = cmd.Parameters.Add("$k", SqliteType.Text);
            foreach (var p in list)
            {
                pp.Value = p;
                pk.Value = keepOf is not null && keepOf.TryGetValue(p, out var keep) ? keep : DBNull.Value;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    private List<FileRow> Query(string sql, params (string, object?)[] args)
    {
        var list = new List<FileRow>();
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new FileRow
                {
                    Path = r.GetString(0),
                    Dir = r.GetString(1),
                    Name = r.GetString(2),
                    Size = r.GetInt64(3),
                    Mtime = r.GetInt64(4),
                    SampleRate = r.GetInt32(5),
                    Channels = r.GetInt32(6),
                    Bits = r.GetInt32(7),
                    DurationMs = r.GetDouble(8),
                    Peaks = r.IsDBNull(9) ? null : (byte[])r[9],
                    Ok = r.GetInt32(10) != 0,
                      Missing = r.FieldCount > 11 && r.GetInt32(11) != 0,
                    UcsCat = r.FieldCount > 12 && !r.IsDBNull(12) ? r.GetString(12) : "",
                    UcsSub = r.FieldCount > 13 && !r.IsDBNull(13) ? r.GetString(13) : "",
                    MetaDesc = r.FieldCount > 14 && !r.IsDBNull(14) ? r.GetString(14) : null,
                    Lufs = r.FieldCount > 15 && !r.IsDBNull(15) ? r.GetDouble(15) : null,
                    PeakDb = r.FieldCount > 16 && !r.IsDBNull(16) ? r.GetDouble(16) : null,
                    EstKey = r.FieldCount > 17 && !r.IsDBNull(17) ? r.GetString(17) : null,
                    StereoWidth = r.FieldCount > 18 && !r.IsDBNull(18) ? r.GetDouble(18) : null,
                    AcousticVer = r.FieldCount > 19 && !r.IsDBNull(19) ? r.GetInt32(19) : 0
                });
            }
        }
        return list;
    }

    /// <summary>差異掃描用：依目標目錄範圍（整庫或單一子資料夾樹）讀取已有索引的時間戳與遺失狀態。</summary>
    public Dictionary<string, (long Size, long Mtime, bool Missing)> StampsInScope(string lib, string scopeDir)
    {
        var map = new Dictionary<string, (long, long, bool)>(StringComparer.OrdinalIgnoreCase);
        string libNorm = NormalizeDirArg(lib);
        string scopeNorm = NormalizeDirArg(scopeDir);

        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            if (string.Equals(libNorm, scopeNorm, StringComparison.OrdinalIgnoreCase))
            {
                cmd.CommandText = "SELECT path,size,mtime,missing FROM files WHERE lib=$lib;";
                cmd.Parameters.AddWithValue("$lib", lib);
            }
            else if (IsDriveRoot(scopeNorm))
            {
                string hiRoot = scopeNorm[..2] + "]";
                cmd.CommandText =
                    "SELECT path,size,mtime,missing FROM files WHERE dir >= $lo COLLATE NOCASE AND dir < $hi COLLATE NOCASE AND lib=$lib;";
                cmd.Parameters.AddWithValue("$lib", lib);
                cmd.Parameters.AddWithValue("$lo", scopeNorm);
                cmd.Parameters.AddWithValue("$hi", hiRoot);
            }
            else
            {
                string prefix = scopeNorm + "\\";
                string hi = scopeNorm + "]";
                cmd.CommandText =
                    "SELECT path,size,mtime,missing FROM files WHERE dir=$d COLLATE NOCASE AND lib=$lib " +
                    "UNION ALL " +
                    "SELECT path,size,mtime,missing FROM files WHERE dir >= $lo COLLATE NOCASE AND dir < $hi COLLATE NOCASE AND lib=$lib;";
                cmd.Parameters.AddWithValue("$lib", lib);
                cmd.Parameters.AddWithValue("$d", scopeNorm);
                cmd.Parameters.AddWithValue("$lo", prefix);
                cmd.Parameters.AddWithValue("$hi", hi);
            }

            using var r = cmd.ExecuteReader();
            while (r.Read())
                map[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2), r.GetInt32(3) != 0);
        }
        return map;
    }

    /// <summary>P2：还有多少文件缺波形（ok 且没丢的文件）。</summary>
    /// <summary>这个库里已经补好波形的文件数（用于"库里已完成 76%"这类进度文案）。</summary>
    public int PeaksDoneCount(string lib)
    {
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM files WHERE lib=$lib AND peaks IS NOT NULL AND ok=1 AND missing=0;";
            cmd.Parameters.AddWithValue("$lib", lib);
            return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
        }
    }
    public int PeaksMissingCount(string lib)
    {
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM files WHERE lib=$lib AND peaks IS NULL AND ok=1 AND missing=0;";
            cmd.Parameters.AddWithValue("$lib", lib);
            return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
        }
    }

    /// <summary>P2：取一批缺波形的路径，交给后台补齐。</summary>
    public List<string> PeaksMissing(string lib, int limit)
    {
        var list = new List<string>(limit);
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT path FROM files WHERE lib=$lib AND peaks IS NULL AND ok=1 AND missing=0 LIMIT $n;";
            cmd.Parameters.AddWithValue("$lib", lib);
            cmd.Parameters.AddWithValue("$n", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
        }
        return list;
    }

    /// <summary>P2：一批波形写回（一个事务）。</summary>
    /// <summary>按路径批量取峰值（补完波形后只刷新看得见的那几张卡，不用整库重建）。</summary>
    public Dictionary<string, byte[]> PeaksFor(IEnumerable<string> paths)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var list = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0) return result;

        lock (_gate)
        {
            for (int start = 0; start < list.Count; start += 800)
            {
                var chunk = list.GetRange(start, Math.Min(800, list.Count - start));
                var sql = "SELECT path, peaks FROM files WHERE peaks IS NOT NULL AND path IN (" +
                          string.Join(",", chunk.Select((_, i) => "$p" + i)) + ")";
                using var cmd = _cn.CreateCommand();
                cmd.CommandText = sql;
                for (int i = 0; i < chunk.Count; i++) cmd.Parameters.AddWithValue("$p" + i, chunk[i]);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (r.IsDBNull(1)) continue;
                    result[r.GetString(0)] = (byte[])r.GetValue(1);
                }
            }
        }
        return result;
    }
    public void SetPeaks(IReadOnlyDictionary<string, byte[]?> peaks)
    {
        if (peaks.Count == 0) return;
        lock (_gate)
        {
            using var tx = _cn.BeginTransaction();
            using var cmd = _cn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE files SET peaks=$p WHERE path=$path;";
            var pp = cmd.Parameters.Add("$p", SqliteType.Blob);
            var pt = cmd.Parameters.Add("$path", SqliteType.Text);
            foreach (var kv in peaks)
            {
                pp.Value = (object?)kv.Value ?? DBNull.Value;
                pt.Value = kv.Key;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    // ── UCS 分类缓存（B 批性能优化）────────────────────────
    private bool _ucsColumnsEnsured;

    /// <summary>files 表补 ucs_cat / ucs_sub 两列（只补一次，快取狀態避免每次重跑 PRAGMA）。</summary>
    private void EnsureUcsColumns()
    {
        if (_ucsColumnsEnsured) return;
        try
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "PRAGMA table_info(files);";

            var has = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var r = cmd.ExecuteReader()) while (r.Read()) has.Add(r.GetString(1));

            if (!has.Contains("ucs_cat"))
            {
                using var a = _cn.CreateCommand();
                a.CommandText = "ALTER TABLE files ADD COLUMN ucs_cat TEXT;";
                a.ExecuteNonQuery();
            }

            if (!has.Contains("ucs_sub"))
            {
                using var b = _cn.CreateCommand();
                b.CommandText = "ALTER TABLE files ADD COLUMN ucs_sub TEXT;";
                b.ExecuteNonQuery();
            }

            using var idx = _cn.CreateCommand();
            idx.CommandText = "CREATE INDEX IF NOT EXISTS ix_files_ucs ON files(ucs_cat, ucs_sub);";
            idx.ExecuteNonQuery();
            _ucsColumnsEnsured = true;
        }
        catch (Exception ex) { Services.Log.Warn("索引", "补 UCS 列失败", ex); }
    }

    /// <summary>批量写 UCS 分类（path → (cat, sub)）。</summary>
    public void SetUcsBatch(IReadOnlyDictionary<string, (string Cat, string Sub)> items)
    {
        if (items.Count == 0) return;

        lock (_gate)
        {
            EnsureUcsColumns();

            using var tx = _cn.BeginTransaction();
            using var cmd = _cn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE files SET ucs_cat=$c, ucs_sub=$s WHERE path=$p;";

            var pc = cmd.Parameters.Add("$c", SqliteType.Text);
            var ps = cmd.Parameters.Add("$s", SqliteType.Text);
            var pp = cmd.Parameters.Add("$p", SqliteType.Text);

            foreach (var kv in items)
            {
                pc.Value = kv.Value.Cat ?? "";
                ps.Value = kv.Value.Sub ?? "";
                pp.Value = kv.Key;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    /// <summary>UCS 一级/二级条数（直接對索引欄分組以走覆蓋索引，並合併 NULL 與空字串）。</summary>
    public List<(string Cat, string Sub, int Count)> UcsCounts()
    {
        var merged = new Dictionary<(string Cat, string Sub), int>();

        lock (_gate)
        {
            EnsureUcsColumns();

            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(ucs_cat,''), COALESCE(ucs_sub,''), COUNT(*) " +
                              "FROM files GROUP BY ucs_cat, ucs_sub;";

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var key = (r.GetString(0), r.GetString(1));
                merged[key] = merged.TryGetValue(key, out int prev) ? prev + r.GetInt32(2) : r.GetInt32(2);
            }
        }

        return merged.Select(kv => (kv.Key.Cat, kv.Key.Sub, kv.Value)).ToList();
    }

    private bool _metaDescColumnEnsured;

    /// <summary>files 表補 meta_desc 欄（快取內嵌音檔 Metadata 描述，快取狀態避免重跑 PRAGMA）。</summary>
    private void EnsureMetaDescColumn()
    {
        if (_metaDescColumnEnsured) return;
        try
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "PRAGMA table_info(files);";
            var has = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var r = cmd.ExecuteReader()) while (r.Read()) has.Add(r.GetString(1));

            if (!has.Contains("meta_desc"))
            {
                using var a = _cn.CreateCommand();
                a.CommandText = "ALTER TABLE files ADD COLUMN meta_desc TEXT;";
                a.ExecuteNonQuery();
            }
            _metaDescColumnEnsured = true;
        }
        catch (Exception ex) { Services.Log.Warn("索引", "補 meta_desc 列失敗", ex); }
    }

    /// <summary>批次快取音檔內嵌 Metadata 描述（path → summary）。</summary>
    public void SetMetaDescBatch(IReadOnlyDictionary<string, string> items)
    {
        if (items.Count == 0) return;

        lock (_gate)
        {
            EnsureMetaDescColumn();

            using var tx = _cn.BeginTransaction();
            using var cmd = _cn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE files SET meta_desc=$d WHERE path=$p;";

            var pd = cmd.Parameters.Add("$d", SqliteType.Text);
            var pp = cmd.Parameters.Add("$p", SqliteType.Text);

            foreach (var kv in items)
            {
                pd.Value = kv.Value ?? "";
                pp.Value = kv.Key;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    private bool _acousticColumnsEnsured;

    /// <summary>files 表補齊進階聲學欄位（lufs, peak_db, est_key, stereo_width, acoustic_ver）。</summary>
    private void EnsureAcousticColumns()
    {
        if (_acousticColumnsEnsured) return;
        try
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "PRAGMA table_info(files);";
            var has = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var r = cmd.ExecuteReader()) while (r.Read()) has.Add(r.GetString(1));

            void AddCol(string col, string def)
            {
                if (has.Contains(col)) return;
                using var a = _cn.CreateCommand();
                a.CommandText = $"ALTER TABLE files ADD COLUMN {col} {def};";
                a.ExecuteNonQuery();
            }

            AddCol("lufs", "REAL");
            AddCol("peak_db", "REAL");
            AddCol("est_key", "TEXT");
            AddCol("stereo_width", "REAL");
            AddCol("acoustic_ver", "INTEGER NOT NULL DEFAULT 0");

            // Partial indexes 加速缺波形與待分析聲學查詢（避免 43 萬列全表掃描）
            using (var idx1 = _cn.CreateCommand())
            {
                idx1.CommandText = "CREATE INDEX IF NOT EXISTS ix_files_peaks_missing ON files(lib) WHERE peaks IS NULL AND ok=1 AND missing=0;";
                idx1.ExecuteNonQuery();
            }
            using (var idx2 = _cn.CreateCommand())
            {
                idx2.CommandText = "CREATE INDEX IF NOT EXISTS ix_files_acoustic_todo ON files(lib, acoustic_ver) WHERE missing=0 AND ok=1 AND (acoustic_ver < 1 OR lufs IS NULL);";
                idx2.ExecuteNonQuery();
            }
            _acousticColumnsEnsured = true;
        }
        catch (Exception ex) { Services.Log.Warn("索引", "補聲學欄位失敗", ex); }
    }

    /// <summary>批次寫入進階聲學屬性分析結果。</summary>
    public void SetAcousticBatch(IReadOnlyList<AcousticRow> items)
    {
        if (items.Count == 0) return;

        lock (_gate)
        {
            EnsureAcousticColumns();
            using var tx = _cn.BeginTransaction();
            using var cmd = _cn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE files SET lufs=$l, peak_db=$pk, est_key=$k, stereo_width=$w, acoustic_ver=$v WHERE path=$p;";

            var pl = cmd.Parameters.Add("$l", SqliteType.Real);
            var ppk = cmd.Parameters.Add("$pk", SqliteType.Real);
            var pk = cmd.Parameters.Add("$k", SqliteType.Text);
            var pw = cmd.Parameters.Add("$w", SqliteType.Real);
            var pv = cmd.Parameters.Add("$v", SqliteType.Integer);
            var pp = cmd.Parameters.Add("$p", SqliteType.Text);

            foreach (var item in items)
            {
                pl.Value = item.Lufs;
                ppk.Value = item.PeakDb;
                pk.Value = item.EstKey ?? "";
                pw.Value = item.StereoWidth;
                pv.Value = item.Ver;
                pp.Value = item.Path;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    /// <summary>查詢尚未分析（或版本過舊）的音檔路徑（可指定目錄範圍，走 UNION ALL 命中 ix_files_dir）。</summary>
    public List<string> PathsMissingAcoustic(string? scopeDir = null, int currentVer = 1, int limit = 200000)
    {
        var list = new List<string>();
        lock (_gate)
        {
            EnsureAcousticColumns();
            using var cmd = _cn.CreateCommand();
            if (string.IsNullOrWhiteSpace(scopeDir))
            {
                cmd.CommandText = "SELECT path FROM files WHERE missing=0 AND ok=1 AND (acoustic_ver < $v OR lufs IS NULL) LIMIT $n;";
                cmd.Parameters.AddWithValue("$v", currentVer);
                cmd.Parameters.AddWithValue("$n", limit);
            }
            else
            {
                var norm = NormalizeDirArg(scopeDir);
                var prefix = norm + "\\";
                var hi = norm + "]";
                cmd.CommandText =
                    "SELECT path FROM files WHERE dir=$p COLLATE NOCASE AND missing=0 AND ok=1 AND (acoustic_ver < $v OR lufs IS NULL) " +
                    "UNION ALL " +
                    "SELECT path FROM files WHERE dir >= $lo COLLATE NOCASE AND dir < $hi COLLATE NOCASE AND missing=0 AND ok=1 AND (acoustic_ver < $v OR lufs IS NULL) " +
                    "LIMIT $n;";
                cmd.Parameters.AddWithValue("$p", norm);
                cmd.Parameters.AddWithValue("$lo", prefix);
                cmd.Parameters.AddWithValue("$hi", hi);
                cmd.Parameters.AddWithValue("$v", currentVer);
                cmd.Parameters.AddWithValue("$n", limit);
            }

            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
        }
        return list;
    }

    /// <summary>統計範圍內已完成與總音檔數（聲學屬性）。</summary>
    public (int Done, int Total) AcousticStats(string? scopeDir = null, int currentVer = 1)
    {
        lock (_gate)
        {
            EnsureAcousticColumns();
            using var cmd = _cn.CreateCommand();
            if (string.IsNullOrWhiteSpace(scopeDir))
            {
                cmd.CommandText = "SELECT SUM(CASE WHEN acoustic_ver >= $v AND lufs IS NOT NULL THEN 1 ELSE 0 END), COUNT(*) FROM files WHERE missing=0 AND ok=1;";
                cmd.Parameters.AddWithValue("$v", currentVer);
            }
            else
            {
                var norm = NormalizeDirArg(scopeDir);
                var prefix = norm + "\\";
                var hi = norm + "]";
                cmd.CommandText =
                    "SELECT SUM(done), SUM(tot) FROM (" +
                    "SELECT SUM(CASE WHEN acoustic_ver >= $v AND lufs IS NOT NULL THEN 1 ELSE 0 END) AS done, COUNT(*) AS tot FROM files WHERE dir=$p COLLATE NOCASE AND missing=0 AND ok=1 " +
                    "UNION ALL " +
                    "SELECT SUM(CASE WHEN acoustic_ver >= $v AND lufs IS NOT NULL THEN 1 ELSE 0 END) AS done, COUNT(*) AS tot FROM files WHERE dir >= $lo COLLATE NOCASE AND dir < $hi COLLATE NOCASE AND missing=0 AND ok=1" +
                    ");";
                cmd.Parameters.AddWithValue("$p", norm);
                cmd.Parameters.AddWithValue("$lo", prefix);
                cmd.Parameters.AddWithValue("$hi", hi);
                cmd.Parameters.AddWithValue("$v", currentVer);
            }

            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                int done = r.IsDBNull(0) ? 0 : r.GetInt32(0);
                int total = r.IsDBNull(1) ? 0 : r.GetInt32(1);
                return (done, total);
            }
        }
        return (0, 0);
    }

    /// <summary>按 UCS 一级/二级取行（直接命中 ix_files_ucs 索引，避免 COALESCE 包裝造成全表掃描）。</summary>
    public List<FileRow> FilesByUcs(string cat, string? sub)
    {
        const string cols = FileCols;

        List<FileRow> list;
        if (string.IsNullOrEmpty(cat))
        {
            list = sub is null
                ? Query("SELECT " + cols + " FROM files WHERE (ucs_cat IS NULL OR ucs_cat='') ORDER BY path;")
                : sub.Length == 0
                    ? Query("SELECT " + cols + " FROM files WHERE (ucs_cat IS NULL OR ucs_cat='') AND (ucs_sub IS NULL OR ucs_sub='') ORDER BY path;")
                    : Query("SELECT " + cols + " FROM files WHERE (ucs_cat IS NULL OR ucs_cat='') AND ucs_sub=$s ORDER BY path;", ("$s", sub));
        }
        else
        {
            list = sub is null
                ? Query("SELECT " + cols + " FROM files WHERE ucs_cat=$c ORDER BY path;", ("$c", cat))
                : sub.Length == 0
                    ? Query("SELECT " + cols + " FROM files WHERE ucs_cat=$c AND (ucs_sub IS NULL OR ucs_sub='') ORDER BY path;", ("$c", cat))
                    : Query("SELECT " + cols + " FROM files WHERE ucs_cat=$c AND ucs_sub=$s ORDER BY path;", ("$c", cat), ("$s", sub));
        }

        Log.Info("UCS", $"FilesByUcs cat=[{cat}] sub=[{sub ?? "(null)"}] → {list.Count} 行");

        return list;
    }
    /// <summary>还没写 UCS 的行数（诊断用）。</summary>
    public int UcsNullCount()
    {
        lock (_gate)
        {
            EnsureUcsColumns();
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM files WHERE ucs_cat IS NULL;";
            return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
        }
    }
    /// <summary>还没算过 UCS 的行（用于后台补齐）。</summary>
    public List<(string Path, string Name)> UcsMissing(int limit)
    {
        var list = new List<(string, string)>();

        lock (_gate)
        {
            EnsureUcsColumns();

            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT path, name FROM files WHERE ucs_cat IS NULL LIMIT $n;";
            cmd.Parameters.AddWithValue("$n", limit);

            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetString(0), r.GetString(1)));
        }

        return list;
    }
    // ── 音频指纹（以声搜声）────────────────────────────────
    /// <summary>把一批指纹写进 files 表（sig/dur 两列，缺列时自动加）。</summary>
    public void SetFingerprints(IReadOnlyDictionary<string, (string Sig, double Dur)> items)
    {
        if (items.Count == 0) return;

        lock (_gate)
        {
            EnsureFingerprintColumns();

            using var tx = _cn.BeginTransaction();
            using var cmd = _cn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE files SET sig=$s, sigdur=$d WHERE path=$path;";

            var ps = cmd.Parameters.Add("$s", SqliteType.Text);
            var pd = cmd.Parameters.Add("$d", SqliteType.Real);
            var pp = cmd.Parameters.Add("$path", SqliteType.Text);

            foreach (var kv in items)
            {
                ps.Value = kv.Value.Sig;
                pd.Value = kv.Value.Dur;
                pp.Value = kv.Key;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    /// <summary>取出所有已算好指纹的行（path / sig / dur）。</summary>
    public List<(string Path, string Sig, double Dur)> AllFingerprints()
    {
        var list = new List<(string, string, double)>();

        lock (_gate)
        {
            EnsureFingerprintColumns();

            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT path, sig, sigdur FROM files WHERE sig LIKE 'v2;%' AND sig <> 'v2;skip';";
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? 0 : r.GetDouble(2)));
        }

        return list;
    }

    /// <summary>还没有指纹的文件路径（庫根走 lib 索引，子目錄查詢自動退回前綴比對）。</summary>
    public List<string> FingerprintsMissing(string root, int limit)
    {
        var list = new List<string>();
        string libNorm = NormalizeDirArg(root);
        string prefix = (IsDriveRoot(libNorm) ? libNorm : libNorm + System.IO.Path.DirectorySeparatorChar) + "%";

        lock (_gate)
        {
            EnsureFingerprintColumns();

            bool isKnownLib = false;
            using (var chk = _cn.CreateCommand())
            {
                chk.CommandText = "SELECT 1 FROM files WHERE lib=$lib LIMIT 1;";
                chk.Parameters.AddWithValue("$lib", libNorm);
                isKnownLib = chk.ExecuteScalar() is not null;
            }

            using var cmd = _cn.CreateCommand();
            if (isKnownLib)
            {
                cmd.CommandText = "SELECT path FROM files WHERE lib=$lib AND (sig IS NULL OR sig = '' OR sig NOT LIKE 'v2;%') LIMIT $n;";
                cmd.Parameters.AddWithValue("$lib", libNorm);
                cmd.Parameters.AddWithValue("$n", limit);
            }
            else
            {
                cmd.CommandText = "SELECT path FROM files WHERE (sig IS NULL OR sig = '' OR sig NOT LIKE 'v2;%') AND path LIKE $root LIMIT $n;";
                cmd.Parameters.AddWithValue("$root", prefix);
                cmd.Parameters.AddWithValue("$n", limit);
            }

            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
        }

        return list;
    }

    private bool _fingerprintColumnsEnsured;

    private void EnsureFingerprintColumns()
    {
        if (_fingerprintColumnsEnsured) return;
        try
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "PRAGMA table_info(files);";
            var has = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var r = cmd.ExecuteReader()) while (r.Read()) has.Add(r.GetString(1));

            if (!has.Contains("sig"))
            {
                using var a = _cn.CreateCommand();
                a.CommandText = "ALTER TABLE files ADD COLUMN sig TEXT;";
                a.ExecuteNonQuery();
            }

            if (!has.Contains("sigdur"))
            {
                using var b = _cn.CreateCommand();
                b.CommandText = "ALTER TABLE files ADD COLUMN sigdur REAL;";
                b.ExecuteNonQuery();
            }
            _fingerprintColumnsEnsured = true;
        }
        catch (Exception ex) { Services.Log.Warn("索引", "补指纹列失败", ex); }
    }
    // ── 写入 ────────────────────────────────────────────────
    /// <summary>
    /// 一个事务里：写入新/变更行、标记本次见到的路径、删掉不再存在的文件。
    /// 全部路径都在 <paramref name="seen"/> 里（包括没变而跳过的）。
    /// </summary>
    public void ApplyScan(string lib, IReadOnlyList<FileRow> changed, IReadOnlyCollection<string> seen)
    {
        lock (_gate)
        {
            using var tx = _cn.BeginTransaction();

            using (var cmd = _cn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO files(lib,dir,name,path,ext,size,mtime,sr,ch,bits,dur,peaks,ok)
                    VALUES($lib,$dir,$name,$path,$ext,$size,$mtime,$sr,$ch,$bits,$dur,$peaks,$ok)
                    ON CONFLICT(path) DO UPDATE SET
                        lib=excluded.lib, dir=excluded.dir, name=excluded.name, ext=excluded.ext,
                        size=excluded.size, mtime=excluded.mtime, sr=excluded.sr, ch=excluded.ch,
                        bits=excluded.bits, dur=excluded.dur, peaks=excluded.peaks, ok=excluded.ok,
                        lufs=NULL, peak_db=NULL, est_key=NULL, stereo_width=NULL, acoustic_ver=0;
                    """;
                var pLib = cmd.Parameters.Add("$lib", SqliteType.Text);
                var pDir = cmd.Parameters.Add("$dir", SqliteType.Text);
                var pName = cmd.Parameters.Add("$name", SqliteType.Text);
                var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
                var pExt = cmd.Parameters.Add("$ext", SqliteType.Text);
                var pSize = cmd.Parameters.Add("$size", SqliteType.Integer);
                var pMtime = cmd.Parameters.Add("$mtime", SqliteType.Integer);
                var pSr = cmd.Parameters.Add("$sr", SqliteType.Integer);
                var pCh = cmd.Parameters.Add("$ch", SqliteType.Integer);
                var pBits = cmd.Parameters.Add("$bits", SqliteType.Integer);
                var pDur = cmd.Parameters.Add("$dur", SqliteType.Real);
                var pPeaks = cmd.Parameters.Add("$peaks", SqliteType.Blob);
                var pOk = cmd.Parameters.Add("$ok", SqliteType.Integer);

                foreach (var f in changed)
                {
                    pLib.Value = lib;
                    pDir.Value = f.Dir;
                    pName.Value = f.Name;
                    pPath.Value = f.Path;
                    pExt.Value = Path.GetExtension(f.Path).ToLowerInvariant();
                    pSize.Value = f.Size;
                    pMtime.Value = f.Mtime;
                    pSr.Value = f.SampleRate;
                    pCh.Value = f.Channels;
                    pBits.Value = f.Bits;
                    pDur.Value = f.DurationMs;
                    pPeaks.Value = (object?)f.Peaks ?? DBNull.Value;
                    pOk.Value = f.Ok ? 1 : 0;
                    cmd.ExecuteNonQuery();
                }
            }

            // 先清空临时表，再批量灌入本次见到的路径，最后删掉不在其中的行
            ExecNoLock(tx, "CREATE TEMP TABLE IF NOT EXISTS seen(path TEXT PRIMARY KEY);");
            ExecNoLock(tx, "DELETE FROM seen;");

            using (var cmd = _cn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR IGNORE INTO seen(path) VALUES($p);";
                var p = cmd.Parameters.Add("$p", SqliteType.Text);
                foreach (var path in seen)
                {
                    p.Value = path;
                    cmd.ExecuteNonQuery();
                }
            }

            using (var cmd = _cn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"UPDATE files SET missing=1 WHERE lib=$lib AND path NOT IN (SELECT path FROM seen);
                                    UPDATE files SET missing=0 WHERE lib=$lib AND path IN (SELECT path FROM seen);";
                cmd.Parameters.AddWithValue("$lib", lib);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    /// <summary>
    /// 差異寫庫（Look for Changes）：僅針對改名／搬移、恢復、新增／內容異動與移除執行單一交易更新；
    /// 沒有異動時零資料庫寫入，改名／搬移會保留既有的音訊特徵與波形峰值，並同步遷移標籤／自填描述／AI 向量。
    /// </summary>
    public void ApplyDiff(
        string lib,
        IReadOnlyList<(string OldPath, string NewPath)> renames,
        IReadOnlyList<FileRow> upserts,
        IReadOnlyList<string> deletes,
        IReadOnlyList<string> restorePresent)
    {
        if (renames.Count == 0 && upserts.Count == 0 && deletes.Count == 0 && restorePresent.Count == 0)
            return;

        bool userDataTouched = false;
        lock (_gate)
        {
            using var tx = _cn.BeginTransaction();

            // ① 改名 / 搬移：採兩階段暫存路徑（old → tmp → new），免疫 A→B, B→C 鏈式與 A↔B 交換改名衝突
            var effectiveRenames = new List<(string OldPath, string NewPath, string TmpPath, bool NameChanged)>(renames.Count);
            foreach (var (oldPath, newPath) in renames)
            {
                if (string.Equals(oldPath, newPath, StringComparison.Ordinal)) continue;
                bool nameChanged = !string.Equals(Path.GetFileName(oldPath), Path.GetFileName(newPath), StringComparison.OrdinalIgnoreCase);
                string tmp = "__sv_tmp_rename__" + Guid.NewGuid().ToString("N") + "__";
                effectiveRenames.Add((oldPath, newPath, tmp, nameChanged));
            }
            userDataTouched = effectiveRenames.Count > 0 || deletes.Count > 0;

            if (effectiveRenames.Count > 0)
            {
                // Phase A：所有來源先移至唯一暫存路徑
                using var p1Keep = _cn.CreateCommand();
                p1Keep.Transaction = tx;
                p1Keep.CommandText = "UPDATE files SET path=$tmp, missing=0 WHERE path=$old;";
                var p1kTmp = p1Keep.Parameters.Add("$tmp", SqliteType.Text);
                var p1kOld = p1Keep.Parameters.Add("$old", SqliteType.Text);

                using var p1Reset = _cn.CreateCommand();
                p1Reset.Transaction = tx;
                p1Reset.CommandText =
                    "UPDATE files SET path=$tmp, missing=0, " +
                    "ucs_cat = CASE WHEN EXISTS (SELECT 1 FROM file_meta WHERE path=$old AND ucs_cat <> '') THEN ucs_cat ELSE NULL END, " +
                    "ucs_sub = CASE WHEN EXISTS (SELECT 1 FROM file_meta WHERE path=$old AND ucs_cat <> '') THEN ucs_sub ELSE NULL END " +
                    "WHERE path=$old;";
                var p1rTmp = p1Reset.Parameters.Add("$tmp", SqliteType.Text);
                var p1rOld = p1Reset.Parameters.Add("$old", SqliteType.Text);

                using var p1Aux = _cn.CreateCommand();
                p1Aux.Transaction = tx;
                p1Aux.CommandText =
                    "UPDATE asset_tags SET path=$tmp WHERE path=$old; " +
                    "UPDATE file_meta SET path=$tmp WHERE path=$old; " +
                    "UPDATE emb SET path=$tmp WHERE path=$old; " +
                    "UPDATE emb_queue SET path=$tmp WHERE path=$old;";
                var p1aTmp = p1Aux.Parameters.Add("$tmp", SqliteType.Text);
                var p1aOld = p1Aux.Parameters.Add("$old", SqliteType.Text);

                foreach (var (oldPath, _, tmpPath, nameChanged) in effectiveRenames)
                {
                    if (nameChanged)
                    {
                        p1rTmp.Value = tmpPath; p1rOld.Value = oldPath;
                        p1Reset.ExecuteNonQuery();
                    }
                    else
                    {
                        p1kTmp.Value = tmpPath; p1kOld.Value = oldPath;
                        p1Keep.ExecuteNonQuery();
                    }
                    p1aTmp.Value = tmpPath; p1aOld.Value = oldPath;
                    p1Aux.ExecuteNonQuery();
                }

                // Phase B：清除目的路徑殘留孤兒記錄，再全部落位至新路徑
                using var delConflict = _cn.CreateCommand();
                delConflict.Transaction = tx;
                delConflict.CommandText =
                    "DELETE FROM files WHERE path=$new; " +
                    "DELETE FROM asset_tags WHERE path=$new; " +
                    "DELETE FROM file_meta WHERE path=$new; " +
                    "DELETE FROM emb WHERE path=$new; " +
                    "DELETE FROM emb_queue WHERE path=$new;";
                var pConfNew = delConflict.Parameters.Add("$new", SqliteType.Text);

                using var p2Files = _cn.CreateCommand();
                p2Files.Transaction = tx;
                p2Files.CommandText = "UPDATE files SET path=$new, dir=$dir, name=$name, ext=$ext, missing=0 WHERE path=$tmp;";
                var p2New = p2Files.Parameters.Add("$new", SqliteType.Text);
                var p2Dir = p2Files.Parameters.Add("$dir", SqliteType.Text);
                var p2Name = p2Files.Parameters.Add("$name", SqliteType.Text);
                var p2Ext = p2Files.Parameters.Add("$ext", SqliteType.Text);
                var p2Tmp = p2Files.Parameters.Add("$tmp", SqliteType.Text);

                using var p2Aux = _cn.CreateCommand();
                p2Aux.Transaction = tx;
                p2Aux.CommandText =
                    "UPDATE asset_tags SET path=$new WHERE path=$tmp; " +
                    "UPDATE file_meta SET path=$new WHERE path=$tmp; " +
                    "UPDATE emb SET path=$new WHERE path=$tmp; " +
                    "UPDATE emb_queue SET path=$new WHERE path=$tmp;";
                var p2aNew = p2Aux.Parameters.Add("$new", SqliteType.Text);
                var p2aTmp = p2Aux.Parameters.Add("$tmp", SqliteType.Text);

                foreach (var (_, newPath, tmpPath, _) in effectiveRenames)
                {
                    string newDir = Path.GetDirectoryName(newPath) ?? "";
                    string newName = Path.GetFileNameWithoutExtension(newPath);
                    string newExt = Path.GetExtension(newPath).ToLowerInvariant();

                    pConfNew.Value = newPath;
                    delConflict.ExecuteNonQuery();

                    p2New.Value = newPath; p2Dir.Value = newDir; p2Name.Value = newName; p2Ext.Value = newExt; p2Tmp.Value = tmpPath;
                    p2Files.ExecuteNonQuery();

                    p2aNew.Value = newPath; p2aTmp.Value = tmpPath;
                    p2Aux.ExecuteNonQuery();
                }
            }

            // ② 恢復曾經標為遺失但現在重新出現且未變動的檔案
            if (restorePresent.Count > 0)
            {
                using var cmd = _cn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE files SET missing=0 WHERE path=$p;";
                var p = cmd.Parameters.Add("$p", SqliteType.Text);
                foreach (var path in restorePresent)
                {
                    p.Value = path;
                    cmd.ExecuteNonQuery();
                }
            }

            // ③ 寫入新增與內容異動檔案
            if (upserts.Count > 0)
            {
                using var cmd = _cn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO files(lib,dir,name,path,ext,size,mtime,sr,ch,bits,dur,peaks,ok,missing)
                    VALUES($lib,$dir,$name,$path,$ext,$size,$mtime,$sr,$ch,$bits,$dur,$peaks,$ok,0)
                    ON CONFLICT(path) DO UPDATE SET
                        lib=excluded.lib, dir=excluded.dir, name=excluded.name, ext=excluded.ext,
                        size=excluded.size, mtime=excluded.mtime, sr=excluded.sr, ch=excluded.ch,
                        bits=excluded.bits, dur=excluded.dur, peaks=excluded.peaks, ok=excluded.ok,
                        missing=0,
                        sig=NULL, sigdur=NULL, meta_desc=NULL,
                        lufs=NULL, peak_db=NULL, est_key=NULL, stereo_width=NULL, acoustic_ver=0;
                    """;
                var pLib = cmd.Parameters.Add("$lib", SqliteType.Text);
                var pDir = cmd.Parameters.Add("$dir", SqliteType.Text);
                var pName = cmd.Parameters.Add("$name", SqliteType.Text);
                var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
                var pExt = cmd.Parameters.Add("$ext", SqliteType.Text);
                var pSize = cmd.Parameters.Add("$size", SqliteType.Integer);
                var pMtime = cmd.Parameters.Add("$mtime", SqliteType.Integer);
                var pSr = cmd.Parameters.Add("$sr", SqliteType.Integer);
                var pCh = cmd.Parameters.Add("$ch", SqliteType.Integer);
                var pBits = cmd.Parameters.Add("$bits", SqliteType.Integer);
                var pDur = cmd.Parameters.Add("$dur", SqliteType.Real);
                var pPeaks = cmd.Parameters.Add("$peaks", SqliteType.Blob);
                var pOk = cmd.Parameters.Add("$ok", SqliteType.Integer);

                foreach (var f in upserts)
                {
                    pLib.Value = lib;
                    pDir.Value = f.Dir;
                    pName.Value = f.Name;
                    pPath.Value = f.Path;
                    pExt.Value = Path.GetExtension(f.Path).ToLowerInvariant();
                    pSize.Value = f.Size;
                    pMtime.Value = f.Mtime;
                    pSr.Value = f.SampleRate;
                    pCh.Value = f.Channels;
                    pBits.Value = f.Bits;
                    pDur.Value = f.DurationMs;
                    pPeaks.Value = (object?)f.Peaks ?? DBNull.Value;
                    pOk.Value = f.Ok ? 1 : 0;
                    cmd.ExecuteNonQuery();
                }
            }

            // ④ 移除真正已刪除的音檔（同步清齊全部 5 張表，不留幽靈標籤與附屬孤兒）
            if (deletes.Count > 0)
            {
                using var cmd = _cn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    "DELETE FROM files WHERE path=$p; " +
                    "DELETE FROM asset_tags WHERE path=$p; " +
                    "DELETE FROM file_meta WHERE path=$p; " +
                    "DELETE FROM emb WHERE path=$p; " +
                    "DELETE FROM emb_queue WHERE path=$p;";
                var p = cmd.Parameters.Add("$p", SqliteType.Text);
                foreach (var path in deletes)
                {
                    p.Value = path;
                    cmd.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }
        if (userDataTouched) NotifyUserDataChanged();
    }

    private void ExecNoLock(SqliteTransaction tx, string sql)
    {
        using var cmd = _cn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 把"lib 记成了某个子文件夹"的行归回它所属的库根（自包含：互相比较表里的 lib）。
    /// 不修的话，那些文件会从"全部音效/搜索"里消失——因为查询都按 lib 过滤。
    /// </summary>
    public int RepairNestedLibraries()
    {
        var libs = new List<string>();
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT lib FROM files;";
            using var r = cmd.ExecuteReader();
            while (r.Read()) libs.Add(r.GetString(0));
        }

        int fixedRows = 0;
        foreach (var child in libs)
        {
            var owner = libs
                .Where(c => !string.Equals(c, child, StringComparison.OrdinalIgnoreCase))
                .Where(c => child.StartsWith(c.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(c => c.Length)
                .FirstOrDefault();
            if (owner is null) continue;

            lock (_gate)
            {
                using var cmd = _cn.CreateCommand();
                cmd.CommandText = "UPDATE files SET lib=$owner WHERE lib=$child;";
                cmd.Parameters.AddWithValue("$owner", owner);
                cmd.Parameters.AddWithValue("$child", child);
                fixedRows += cmd.ExecuteNonQuery();
            }
        }
        return fixedRows;
    }

    public long DiagSchema() => ScalarLong("SELECT CAST(value AS INTEGER) FROM meta WHERE key='schema';");

    /// <summary>文件改名后同步索引里的路径与衍生欄位（评分/标签/meta 是按路径挂的，必须跟着走）。</summary>
    public void RenamePath(string oldPath, string newPath)
    {
        string newDir = Path.GetDirectoryName(newPath) ?? "";
        string newName = Path.GetFileNameWithoutExtension(newPath);
        string newExt = Path.GetExtension(newPath).ToLowerInvariant();

        lock (_gate)
        {
            using var tx = _cn.BeginTransaction();

            using (var c1 = _cn.CreateCommand())
            {
                c1.Transaction = tx;
                c1.CommandText = "UPDATE files SET path=$new, dir=$dir, name=$name, ext=$ext WHERE path=$old;";
                c1.Parameters.AddWithValue("$new", newPath);
                c1.Parameters.AddWithValue("$dir", newDir);
                c1.Parameters.AddWithValue("$name", newName);
                c1.Parameters.AddWithValue("$ext", newExt);
                c1.Parameters.AddWithValue("$old", oldPath);
                c1.ExecuteNonQuery();
            }

            using (var c2 = _cn.CreateCommand())
            {
                c2.Transaction = tx;
                c2.CommandText = "UPDATE OR REPLACE asset_tags SET path=$new WHERE path=$old;";
                c2.Parameters.AddWithValue("$new", newPath);
                c2.Parameters.AddWithValue("$old", oldPath);
                c2.ExecuteNonQuery();
            }

            using (var c3 = _cn.CreateCommand())
            {
                c3.Transaction = tx;
                c3.CommandText = "UPDATE OR REPLACE file_meta SET path=$new WHERE path=$old;";
                c3.Parameters.AddWithValue("$new", newPath);
                c3.Parameters.AddWithValue("$old", oldPath);
                c3.ExecuteNonQuery();
            }

            using (var c4 = _cn.CreateCommand())
            {
                c4.Transaction = tx;
                c4.CommandText =
                    "UPDATE OR REPLACE emb SET path=$new WHERE path=$old; " +
                    "UPDATE OR IGNORE emb_queue SET path=$new WHERE path=$old; " +
                    "DELETE FROM emb_queue WHERE path=$old;";
                c4.Parameters.AddWithValue("$new", newPath);
                c4.Parameters.AddWithValue("$old", oldPath);
                c4.ExecuteNonQuery();
            }

            tx.Commit();
        }
        NotifyUserDataChanged();
    }
    public bool DiagHasMissingColumn()
    {
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "PRAGMA table_info(files);";
            using var r = cmd.ExecuteReader();
            while (r.Read()) if (string.Equals(r.GetString(1), "missing", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public long DiagMissingCount() => ScalarLong("SELECT COUNT(*) FROM files WHERE missing=1;");

    public long DiagTotalRows() => ScalarLong("SELECT COUNT(*) FROM files;");

    public List<string> DiagLibs()
    {
        var list = new List<string>();
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT lib || ' | ' || COUNT(*) FROM files GROUP BY lib;";
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
        }
        return list;
    }
    /// <summary>删库时把这个目录下的标签关联一起删掉，并清理没人用的标签名。</summary>
    public int DropTagsUnder(string dir)
    {
        try
        {
            string prefix = dir.TrimEnd('\\') + "\\";
            string esc = prefix.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

            lock (_gate)
            {
                int n;
                using (var cmd = _cn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM asset_tags WHERE path LIKE $p ESCAPE '\';";
                    cmd.Parameters.AddWithValue("$p", esc + "%");
                    n = cmd.ExecuteNonQuery();
                }
                using (var cmd2 = _cn.CreateCommand())
                {
                    cmd2.CommandText = "DELETE FROM tags WHERE id NOT IN (SELECT DISTINCT tag_id FROM asset_tags);";
                    cmd2.ExecuteNonQuery();
                }
                return n;
            }
        }
        catch { return 0; }
    }

    /// <summary>从库里移除整个素材包（重连 / 移除库时用）。</summary>
    /// <summary>索引里出现过的所有 lib 路径（用于启动时清理"已经删掉的库"残留）。</summary>
    /// <summary>只要一列字符串的简化查询（避免 FileRow 解析）。</summary>
    private List<string> Raw(string sql)
    {
        var list = new List<string>();
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.IsDBNull(0) ? "" : r.GetString(0));
        }
        return list;
    }

    public List<string> LibrariesInIndex()
    {
        var list = new List<string>();

        try
        {
            var rows = Raw("SELECT DISTINCT lib FROM files;");
            foreach (var r in rows) list.Add(r);
        }
        catch { }

        return list;
    }

    /// <summary>把不在 keep 里的库整段清掉（含全部 5 張關聯表與邊界安全的 file_meta 清理）。返回删了多少个孤儿库。</summary>
    public int PruneOrphanLibraries(IEnumerable<string> keep)
    {
        var keepSet = new HashSet<string>(keep, StringComparer.OrdinalIgnoreCase);
        int removed = 0;

        // 一個庫都沒有時不清：設定檔損壞重置後也是這個狀態，清下去會刪掉整個索引與手填分類
        if (keepSet.Count == 0) return 0;

        foreach (var lib in LibrariesInIndex())
        {
            if (keepSet.Contains(lib)) continue;

            try
            {
                DropLibrary(lib);

                // 僅補清屬於該孤兒庫且不在任何保留庫（keepSet）底下的 file_meta，防止根目錄庫誤傷子路徑上的有效庫
                string norm = NormalizeDirArg(lib);
                string prefix = IsDriveRoot(norm) ? norm : norm + "\\";
                string esc = prefix.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
                var keepPrefixes = keepSet
                    .Where(k => !string.IsNullOrWhiteSpace(k))
                    .Select(k =>
                    {
                        var kn = NormalizeDirArg(k);
                        var kp = IsDriveRoot(kn) ? kn : kn + "\\";
                        return kp.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
                    })
                    .ToList();

                lock (_gate)
                {
                    using var cmd = _cn.CreateCommand();
                    var sb = new System.Text.StringBuilder("DELETE FROM file_meta WHERE path LIKE $p ESCAPE '\\'");
                    cmd.Parameters.AddWithValue("$p", esc + "%");
                    for (int i = 0; i < keepPrefixes.Count; i++)
                    {
                        sb.Append(" AND path NOT LIKE $k").Append(i).Append(" ESCAPE '\\'");
                        cmd.Parameters.AddWithValue("$k" + i, keepPrefixes[i]);
                    }
                    sb.Append(';');
                    cmd.CommandText = sb.ToString();
                    cmd.ExecuteNonQuery();
                }

                removed++;
                Log.Info("索引", "清理已删除库的残留索引：" + lib);
            }
            catch (Exception ex) { Log.Warn("索引", "清理失败 " + lib, ex); }
        }

        return removed;
    }

    public void DropLibrary(string lib)
    {
        lock (_gate)
        {
            using var tx = _cn.BeginTransaction();
            foreach (var sql in new[]
            {
                "DELETE FROM asset_tags WHERE path IN (SELECT path FROM files WHERE lib=$lib);",
                "DELETE FROM file_meta WHERE path IN (SELECT path FROM files WHERE lib=$lib);",
                "DELETE FROM emb WHERE path IN (SELECT path FROM files WHERE lib=$lib);",
                "DELETE FROM emb_queue WHERE path IN (SELECT path FROM files WHERE lib=$lib);",
                "DELETE FROM files WHERE lib=$lib;"
            })
            {
                using var cmd = _cn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$lib", lib);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        NotifyUserDataChanged();
    }

    // ── 标签 ────────────────────────────────────────────────
    /// <summary>所有标签 + 各自用了几次（侧栏/右键菜单用）。</summary>
    public List<(string Tag, int Count)> TagCounts()
    {
        var list = new List<(string, int)>();
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = @"SELECT t.name, COUNT(a.path) FROM tags t
                                LEFT JOIN asset_tags a ON a.tag_id = t.id
                                GROUP BY t.id ORDER BY t.name;";
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetString(0), r.GetInt32(1)));
        }
        return list;
    }

    /// <summary>一批文件各自的标签（小批次走索引 IN 查詢，全庫大批次單掃 asset_tags）。</summary>
    public Dictionary<string, List<string>> TagsByPath(IEnumerable<string> paths)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var wanted = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return map;

        lock (_gate)
        {
            if (wanted.Count <= 2000)
            {
                var list = wanted.ToList();
                const int batchSize = 400;
                for (int i = 0; i < list.Count; i += batchSize)
                {
                    int n = Math.Min(batchSize, list.Count - i);
                    using var cmd = _cn.CreateCommand();
                    var ph = new string[n];
                    for (int j = 0; j < n; j++)
                    {
                        ph[j] = "$p" + j;
                        cmd.Parameters.AddWithValue(ph[j], list[i + j]);
                    }
                    cmd.CommandText = $"SELECT a.path, t.name FROM asset_tags a JOIN tags t ON t.id = a.tag_id WHERE a.path IN ({string.Join(",", ph)}) ORDER BY t.name;";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var p = r.GetString(0);
                        if (!map.TryGetValue(p, out var tags)) map[p] = tags = new List<string>();
                        tags.Add(r.GetString(1));
                    }
                }
            }
            else
            {
                using var cmd = _cn.CreateCommand();
                cmd.CommandText = @"SELECT a.path, t.name FROM asset_tags a
                                    JOIN tags t ON t.id = a.tag_id
                                    ORDER BY t.name;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var p = r.GetString(0);
                    if (!wanted.Contains(p)) continue;
                    if (!map.TryGetValue(p, out var tags)) map[p] = tags = new List<string>();
                    tags.Add(r.GetString(1));
                }
            }
        }
        return map;
    }

    /// <summary>僅建立標籤（不貼到任何檔案上，避免產生幽靈 asset_tags）。</summary>
    public void EnsureTag(string tag)
    {
        tag = tag.Trim();
        if (tag.Length == 0) return;

        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "INSERT INTO tags(name) VALUES($n) ON CONFLICT(name) DO NOTHING;";
            cmd.Parameters.AddWithValue("$n", tag);
            cmd.ExecuteNonQuery();
        }
        NotifyUserDataChanged();
    }

    /// <summary>给一个文件加标签（标签不存在就建）。</summary>
    public void AddTag(string path, string tag)
    {
        tag = tag.Trim();
        if (tag.Length == 0) return;

        lock (_gate)
        {
            using var tx = _cn.BeginTransaction();

            long id;
            using (var cmd = _cn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO tags(name) VALUES($n) ON CONFLICT(name) DO NOTHING;";
                cmd.Parameters.AddWithValue("$n", tag);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = _cn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT id FROM tags WHERE name=$n;";
                cmd.Parameters.AddWithValue("$n", tag);
                id = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
            }
            if (id != 0)
            {
                using var cmd = _cn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR IGNORE INTO asset_tags(path, tag_id) VALUES($p, $t);";
                cmd.Parameters.AddWithValue("$p", path);
                cmd.Parameters.AddWithValue("$t", id);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        NotifyUserDataChanged();
    }

    /// <summary>把一个文件的标签整体换成给定的一组（右键菜单里勾选/取消用）。</summary>
    public void SetTags(string path, IEnumerable<string> tags)
    {
        var wanted = tags.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        lock (_gate)
        {
            using var tx = _cn.BeginTransaction();

            using (var cmd = _cn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM asset_tags WHERE path=$p;";
                cmd.Parameters.AddWithValue("$p", path);
                cmd.ExecuteNonQuery();
            }

            foreach (var tag in wanted)
            {
                using (var cmd = _cn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO tags(name) VALUES($n) ON CONFLICT(name) DO NOTHING;";
                    cmd.Parameters.AddWithValue("$n", tag);
                    cmd.ExecuteNonQuery();
                }
                using (var cmd = _cn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = @"INSERT OR IGNORE INTO asset_tags(path, tag_id)
                                        SELECT $p, id FROM tags WHERE name=$n;";
                    cmd.Parameters.AddWithValue("$p", path);
                    cmd.Parameters.AddWithValue("$n", tag);
                    cmd.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }
        NotifyUserDataChanged();
    }

    /// <summary>给标签改名；目标名字已存在时就是"合并"。</summary>
    public void RenameTag(string from, string to)
    {
        from = from.Trim();
        to = to.Trim();
        if (from.Length == 0 || to.Length == 0 || from.Equals(to, StringComparison.OrdinalIgnoreCase)) return;

        lock (_gate)
        {
            using var tx = _cn.BeginTransaction();

            long fromId = 0, toId = 0;
            using (var cmd = _cn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT id FROM tags WHERE name=$n;";
                cmd.Parameters.AddWithValue("$n", from);
                fromId = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
            }
            if (fromId == 0) { tx.Rollback(); return; }

            using (var cmd = _cn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO tags(name) VALUES($n) ON CONFLICT(name) DO NOTHING;";
                cmd.Parameters.AddWithValue("$n", to);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = _cn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT id FROM tags WHERE name=$n;";
                cmd.Parameters.AddWithValue("$n", to);
                toId = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
            }

            // 撞了的（同一个文件已经有两个标签）忽略；再把旧标签摘掉
            using (var cmd = _cn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE OR IGNORE asset_tags SET tag_id=$to WHERE tag_id=$from;";
                cmd.Parameters.AddWithValue("$to", toId);
                cmd.Parameters.AddWithValue("$from", fromId);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = _cn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM asset_tags WHERE tag_id=$from;";
                cmd.Parameters.AddWithValue("$from", fromId);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = _cn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM tags WHERE id=$from;";
                cmd.Parameters.AddWithValue("$from", fromId);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
        NotifyUserDataChanged();
    }

    /// <summary>删掉一个标签，并把它的关联清掉（音效本身不动）。</summary>
    public void DeleteTag(string name)
    {
        lock (_gate)
        {
            using var tx = _cn.BeginTransaction();
            using (var cmd = _cn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM asset_tags WHERE tag_id = (SELECT id FROM tags WHERE name=$n);";
                cmd.Parameters.AddWithValue("$n", name);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = _cn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM tags WHERE name=$n;";
                cmd.Parameters.AddWithValue("$n", name);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        NotifyUserDataChanged();
    }
    /// <summary>某个标签下的所有文件路径（过滤语法 #tag 用）。</summary>
    // ── 标签的颜色 / 分组（v1.0.4.3）────────────────────────
    /// <summary>所有标签 + 颜色 + 分组 + 序号。</summary>
    public List<(string Name, string Color, string Group, int Ord)> TagMetaAll()
    {
        var list = new List<(string, string, string, int)>();

        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT name, color, grp, ord FROM tags ORDER BY ord, name;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add((r.GetString(0),
                          r.IsDBNull(1) ? "" : r.GetString(1),
                          r.IsDBNull(2) ? "" : r.GetString(2),
                          r.IsDBNull(3) ? 0 : r.GetInt32(3)));
        }

        return list;
    }

    /// <summary>改一个标签的颜色 / 分组 / 排序（只传要改的）。</summary>
    public void SetTagMeta(string name, string? color = null, string? group = null, int? ord = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return;

        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "UPDATE tags SET color=COALESCE($c, color), grp=COALESCE($g, grp), ord=COALESCE($o, ord) WHERE name=$n;";
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$c", (object?)color ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$g", (object?)group ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$o", (object?)ord ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        NotifyUserDataChanged();
    }
    public HashSet<string> PathsWithTag(string tag)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT a.path FROM asset_tags a JOIN tags t ON t.id=a.tag_id WHERE t.name=$n;";
            cmd.Parameters.AddWithValue("$n", tag);
            using var r = cmd.ExecuteReader();
            while (r.Read()) set.Add(r.GetString(0));
        }
        return set;
    }

    // ── 保存的查询（智能文件夹）────────────────────────────
    public List<(int Id, string Name, string Query)> SavedQueries()
    {
        var list = new List<(int, string, string)>();
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT id, name, query FROM saved_queries ORDER BY ord, name;";
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetInt32(0), r.GetString(1), r.GetString(2)));
        }
        return list;
    }

    public void SaveQuery(string name, string query)
    {
        name = name.Trim();
        query = query.Trim();
        if (name.Length == 0 || query.Length == 0) return;

        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText =
                "INSERT INTO saved_queries(name, query) VALUES($name, $query) " +
                "ON CONFLICT(name) DO UPDATE SET query=excluded.query;";
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$query", query);
            cmd.ExecuteNonQuery();
        }
        NotifyUserDataChanged();
    }

    public void DeleteQuery(string name)
    {
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "DELETE FROM saved_queries WHERE name=$name;";
            cmd.Parameters.AddWithValue("$name", name);
            cmd.ExecuteNonQuery();
        }
        NotifyUserDataChanged();
    }

    // ── 用户手填元数据（v1.0.4.3）─────────────────────────────
    /// <summary>整张表读出来（启动/刷新时一次，路径 → (CatID, SubCategory, 描述)）。</summary>
    public Dictionary<string, (string Cat, string Sub, string Desc)> MetaAll()
    {
        var map = new Dictionary<string, (string, string, string)>(StringComparer.OrdinalIgnoreCase);

        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT path, ucs_cat, ucs_sub, descr FROM file_meta;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string path = r.GetString(0);
                map[path] = (r.IsDBNull(1) ? "" : r.GetString(1),
                             r.IsDBNull(2) ? "" : r.GetString(2),
                             r.IsDBNull(3) ? "" : r.GetString(3));
            }
        }

        return map;
    }

    public (string Cat, string Sub, string Desc) GetMeta(string path)
    {
        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText = "SELECT ucs_cat, ucs_sub, descr FROM file_meta WHERE path=$p;";
            cmd.Parameters.AddWithValue("$p", path);
            using var r = cmd.ExecuteReader();
            if (r.Read())
                return (r.IsDBNull(0) ? "" : r.GetString(0),
                        r.IsDBNull(1) ? "" : r.GetString(1),
                        r.IsDBNull(2) ? "" : r.GetString(2));
        }
        return ("", "", "");
    }

    /// <summary>写一条记录的三个字段（空串 = 清除）。只动索引库。</summary>
    public void SetMeta(string path, string cat, string sub, string desc)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        cat = (cat ?? "").Trim().ToUpperInvariant();
        sub = (sub ?? "").Trim().ToUpperInvariant();

        if (cat.Length == 0 && sub.Length == 0 && string.IsNullOrEmpty(desc))
        {
            lock (_gate)
            {
                using var del = _cn.CreateCommand();
                del.CommandText = "DELETE FROM file_meta WHERE path=$p;";
                del.Parameters.AddWithValue("$p", path);
                del.ExecuteNonQuery();
            }
            NotifyUserDataChanged();
            return;
        }

        lock (_gate)
        {
            using var cmd = _cn.CreateCommand();
            cmd.CommandText =
                "INSERT INTO file_meta(path, ucs_cat, ucs_sub, descr) VALUES($p,$c,$s,$d) " +
                "ON CONFLICT(path) DO UPDATE SET ucs_cat=excluded.ucs_cat, ucs_sub=excluded.ucs_sub, descr=excluded.descr;";
            cmd.Parameters.AddWithValue("$p", path);
            cmd.Parameters.AddWithValue("$c", cat);
            cmd.Parameters.AddWithValue("$s", sub);
            cmd.Parameters.AddWithValue("$d", desc ?? "");
            cmd.ExecuteNonQuery();
        }
        NotifyUserDataChanged();
    }

    /// <summary>批次寫入 file_meta（單一交易，空欄位自動刪除），避免大量修改 UCS 時逐筆 autocommit 凍結 UI。</summary>
    public void SetMetaBatch(IEnumerable<(string Path, string Cat, string Sub, string Desc)> items)
    {
        var list = items as ICollection<(string Path, string Cat, string Sub, string Desc)> ?? items.ToList();
        if (list.Count == 0) return;

        lock (_gate)
        {
            using var tx = _cn.BeginTransaction();
            using var delCmd = _cn.CreateCommand();
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM file_meta WHERE path=$p;";
            var delP = delCmd.Parameters.Add("$p", SqliteType.Text);

            using var upCmd = _cn.CreateCommand();
            upCmd.Transaction = tx;
            upCmd.CommandText =
                "INSERT INTO file_meta(path, ucs_cat, ucs_sub, descr) VALUES($p,$c,$s,$d) " +
                "ON CONFLICT(path) DO UPDATE SET ucs_cat=excluded.ucs_cat, ucs_sub=excluded.ucs_sub, descr=excluded.descr;";
            var upP = upCmd.Parameters.Add("$p", SqliteType.Text);
            var upC = upCmd.Parameters.Add("$c", SqliteType.Text);
            var upS = upCmd.Parameters.Add("$s", SqliteType.Text);
            var upD = upCmd.Parameters.Add("$d", SqliteType.Text);

            foreach (var (rawPath, rawCat, rawSub, rawDesc) in list)
            {
                if (string.IsNullOrWhiteSpace(rawPath)) continue;
                string cat = (rawCat ?? "").Trim().ToUpperInvariant();
                string sub = (rawSub ?? "").Trim().ToUpperInvariant();
                string desc = rawDesc ?? "";

                if (cat.Length == 0 && sub.Length == 0 && desc.Length == 0)
                {
                    delP.Value = rawPath;
                    delCmd.ExecuteNonQuery();
                }
                else
                {
                    upP.Value = rawPath;
                    upC.Value = cat;
                    upS.Value = sub;
                    upD.Value = desc;
                    upCmd.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
        NotifyUserDataChanged();
    }

    // ── 跨機同步鏡像（tags / asset_tags / saved_queries / file_meta）──
    /// <summary>匯出跨機同步所需的全部使用者標註資料（單次一致性讀取）。</summary>
    public SyncDbUserData ExportSyncUserData()
    {
        var tags = new List<SyncTagDef>();
        var assetTags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var queries = new List<SyncSavedQuery>();
        var fileMeta = new List<SyncFileMeta>();

        lock (_gate)
        {
            using (var cmd = _cn.CreateCommand())
            {
                cmd.CommandText = "SELECT name, COALESCE(color,''), COALESCE(grp,''), COALESCE(ord,0) FROM tags ORDER BY ord, name COLLATE NOCASE;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    tags.Add(new SyncTagDef(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3)));
            }

            using (var cmd = _cn.CreateCommand())
            {
                cmd.CommandText = @"SELECT a.path, t.name FROM asset_tags a
                                    JOIN tags t ON t.id = a.tag_id
                                    ORDER BY a.path COLLATE NOCASE, t.name COLLATE NOCASE;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string path = r.GetString(0);
                    string tag = r.GetString(1);
                    if (!assetTags.TryGetValue(path, out var list))
                        assetTags[path] = list = new List<string>();
                    list.Add(tag);
                }
            }

            using (var cmd = _cn.CreateCommand())
            {
                cmd.CommandText = "SELECT name, query, COALESCE(ord,0) FROM saved_queries ORDER BY ord, name COLLATE NOCASE;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    queries.Add(new SyncSavedQuery(r.GetString(0), r.GetString(1), r.GetInt32(2)));
            }

            using (var cmd = _cn.CreateCommand())
            {
                cmd.CommandText = "SELECT path, COALESCE(ucs_cat,''), COALESCE(ucs_sub,''), COALESCE(descr,'') FROM file_meta ORDER BY path COLLATE NOCASE;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    fileMeta.Add(new SyncFileMeta(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)));
            }
        }

        return new SyncDbUserData(tags, assetTags, queries, fileMeta);
    }

    /// <summary>單交易覆寫跨機同步的使用者標註資料（不觸發 UserDataChanged，避免反向自動推送）。</summary>
    public void ReplaceSyncUserData(SyncDbUserData data)
    {
        if (data is null) return;

        lock (_gate)
        {
            using var tx = _cn.BeginTransaction();
            ExecNoLock(tx, "DELETE FROM asset_tags;");
            ExecNoLock(tx, "DELETE FROM tags;");
            ExecNoLock(tx, "DELETE FROM saved_queries;");
            ExecNoLock(tx, "DELETE FROM file_meta;");

            var tagIds = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            using (var insTag = _cn.CreateCommand())
            {
                insTag.Transaction = tx;
                insTag.CommandText = "INSERT INTO tags(name, color, grp, ord) VALUES($n, $c, $g, $o) ON CONFLICT(name) DO NOTHING;";
                var pN = insTag.Parameters.Add("$n", SqliteType.Text);
                var pC = insTag.Parameters.Add("$c", SqliteType.Text);
                var pG = insTag.Parameters.Add("$g", SqliteType.Text);
                var pO = insTag.Parameters.Add("$o", SqliteType.Integer);

                using var getId = _cn.CreateCommand();
                getId.Transaction = tx;
                getId.CommandText = "SELECT id FROM tags WHERE name=$n;";
                var gN = getId.Parameters.Add("$n", SqliteType.Text);

                foreach (var t in data.Tags ?? new List<SyncTagDef>())
                {
                    string name = (t.Name ?? "").Trim();
                    if (name.Length == 0 || tagIds.ContainsKey(name)) continue;

                    pN.Value = name;
                    pC.Value = t.Color ?? "";
                    pG.Value = t.Group ?? "";
                    pO.Value = t.Ord;
                    insTag.ExecuteNonQuery();

                    gN.Value = name;
                    var obj = getId.ExecuteScalar();
                    if (obj is not null && obj != DBNull.Value)
                        tagIds[name] = Convert.ToInt64(obj);
                }

                if (data.AssetTags is not null && data.AssetTags.Count > 0)
                {
                    using var insAt = _cn.CreateCommand();
                    insAt.Transaction = tx;
                    insAt.CommandText = "INSERT OR IGNORE INTO asset_tags(path, tag_id) VALUES($p, $t);";
                    var atP = insAt.Parameters.Add("$p", SqliteType.Text);
                    var atT = insAt.Parameters.Add("$t", SqliteType.Integer);

                    foreach (var kv in data.AssetTags)
                    {
                        if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value is null) continue;
                        atP.Value = kv.Key;
                        foreach (var rawTag in kv.Value)
                        {
                            string tn = (rawTag ?? "").Trim();
                            if (tn.Length == 0) continue;
                            if (!tagIds.TryGetValue(tn, out long id))
                            {
                                pN.Value = tn;
                                pC.Value = "";
                                pG.Value = "";
                                pO.Value = 0;
                                insTag.ExecuteNonQuery();

                                gN.Value = tn;
                                var obj = getId.ExecuteScalar();
                                if (obj is null || obj == DBNull.Value) continue;
                                id = Convert.ToInt64(obj);
                                tagIds[tn] = id;
                            }
                            atT.Value = id;
                            insAt.ExecuteNonQuery();
                        }
                    }
                }
            }

            if (data.SavedQueries is not null && data.SavedQueries.Count > 0)
            {
                using var insQ = _cn.CreateCommand();
                insQ.Transaction = tx;
                insQ.CommandText = "INSERT INTO saved_queries(name, query, ord) VALUES($n, $q, $o) ON CONFLICT(name) DO UPDATE SET query=excluded.query, ord=excluded.ord;";
                var qN = insQ.Parameters.Add("$n", SqliteType.Text);
                var qQ = insQ.Parameters.Add("$q", SqliteType.Text);
                var qO = insQ.Parameters.Add("$o", SqliteType.Integer);
                foreach (var q in data.SavedQueries)
                {
                    string name = (q.Name ?? "").Trim();
                    string query = (q.Query ?? "").Trim();
                    if (name.Length == 0 || query.Length == 0) continue;
                    qN.Value = name;
                    qQ.Value = query;
                    qO.Value = q.Ord;
                    insQ.ExecuteNonQuery();
                }
            }

            if (data.FileMeta is not null && data.FileMeta.Count > 0)
            {
                using var insM = _cn.CreateCommand();
                insM.Transaction = tx;
                insM.CommandText = "INSERT INTO file_meta(path, ucs_cat, ucs_sub, descr) VALUES($p, $c, $s, $d) ON CONFLICT(path) DO UPDATE SET ucs_cat=excluded.ucs_cat, ucs_sub=excluded.ucs_sub, descr=excluded.descr;";
                var mP = insM.Parameters.Add("$p", SqliteType.Text);
                var mC = insM.Parameters.Add("$c", SqliteType.Text);
                var mS = insM.Parameters.Add("$s", SqliteType.Text);
                var mD = insM.Parameters.Add("$d", SqliteType.Text);
                foreach (var m in data.FileMeta)
                {
                    if (string.IsNullOrWhiteSpace(m.Path)) continue;
                    string cat = (m.Cat ?? "").Trim().ToUpperInvariant();
                    string sub = (m.Sub ?? "").Trim().ToUpperInvariant();
                    string desc = m.Desc ?? "";
                    if (cat.Length == 0 && sub.Length == 0 && desc.Length == 0) continue;
                    mP.Value = m.Path;
                    mC.Value = cat;
                    mS.Value = sub;
                    mD.Value = desc;
                    insM.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }
    }

    public void Dispose()
    {
        lock (_gate) { try { _cn.Close(); } catch { } _cn.Dispose(); }
    }
}



