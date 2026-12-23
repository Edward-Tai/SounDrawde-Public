using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using SoundVault.App.Audio;

namespace SoundVault.App.Services;
using NAudio.Wave;

public sealed class ScanProgress
{
    public string Phase { get; init; } = "";
    public int Done { get; init; }
    public int Total { get; init; }
    public string Current { get; init; } = "";
    public bool Finished { get; init; }

    /// <summary>全库口径：已经补好波形的文件数 / 库里文件总数（用于"已完成 76%"这类文案）。</summary>
    public int OverallDone { get; init; }
    public int OverallTotal { get; init; }

    public double Fraction => Total <= 0 ? 0 : Math.Clamp(Done / (double)Total, 0, 1);
}

public sealed class ScanResult
{
    public string Lib { get; init; } = "";
    public string ScopeDir { get; init; } = "";
    public int Total { get; init; }
    public int Added { get; init; }
    public int Changed { get; init; }
    public int Renamed { get; init; }
    public int Removed { get; init; }
    /// <summary>先前標記遺失、這次又出現且內容未變的檔案數（不計入「變更」提示，但快取必須失效）。</summary>
    public int Restored { get; init; }
    public bool Cancelled { get; init; }
    public bool AbortedMissingRoot { get; init; }
    public TimeSpan Elapsed { get; init; }
    public IReadOnlyList<RenamePair> RenamePairs { get; init; } = Array.Empty<RenamePair>();
}

/// <summary>
/// 增量扫描：只对"新文件 / 大小或修改时间变了"的文件重算头部与波形，
/// 其余直接沿用索引，所以第二次启动是毫秒级。
/// </summary>
public sealed class Indexer
{
    private readonly IndexDb _db;

    public Indexer(IndexDb db) => _db = db;

    /// <summary>验收钩子：SV_SLOW_SCAN=1 时每个文件额外睡一会儿，方便截"扫描进度"的图。</summary>
    // 验收钩子：SV_SLOW_SCAN=1 时每个文件睡 25ms；给数字则按毫秒睡（便于观察进度条）
    private static readonly int SlowScanMs = ParseSlowScan();

    private static int ParseSlowScan()
    {
        var v = Environment.GetEnvironmentVariable("SV_SLOW_SCAN");
        if (string.IsNullOrWhiteSpace(v)) return 0;
        if (int.TryParse(v, out var ms) && ms > 0) return ms;
        return v == "1" ? 25 : 0;
    }

    public Task<ScanResult> ScanAsync(
        string root,
        IProgress<ScanProgress>? progress,
        CancellationToken ct,
        Func<int, int, bool>? confirmLargeDelete = null)
        => ScanScopeAsync(root, root, progress, ct, confirmLargeDelete);

    /// <summary>
    /// 差異偵測掃描（Look for Changes）：支援整庫或單一子資料夾樹，
    /// 自動識別改名／搬移（保留波形與個人資料）、僅讀新增或內容異動音訊檔頭，並清理已刪除項目。
    /// </summary>
    public Task<ScanResult> ScanScopeAsync(
        string libRoot,
        string scopeDir,
        IProgress<ScanProgress>? progress,
        CancellationToken ct,
        Func<int, int, bool>? confirmLargeDelete = null)
        => Task.Run(() => ScanScope(libRoot, scopeDir, progress, ct, confirmLargeDelete), ct);

    private ScanResult ScanScope(
        string libRoot,
        string scopeDir,
        IProgress<ScanProgress>? progress,
        CancellationToken ct,
        Func<int, int, bool>? confirmLargeDelete)
    {
        var sw = Stopwatch.StartNew();
        libRoot = Normalize(libRoot);
        scopeDir = Normalize(scopeDir);

        if (!Directory.Exists(scopeDir))
        {
            Log.Warn("扫描", $"目標目錄不存在，已略過掃描（保護既有索引）：{scopeDir}");
            return new ScanResult { Lib = libRoot, ScopeDir = scopeDir, AbortedMissingRoot = true, Elapsed = sw.Elapsed };
        }

        Log.Info("扫描", $"开始 root={libRoot} scope={scopeDir}");

        // ① 枚举（一次目录遍历，拿到全部路径 + 大小 + 修改时间）
        progress?.Report(new ScanProgress { Phase = "正在枚举文件", Total = 0 });
        var files = new List<(string Path, long Size, long Mtime)>(1024);
        var enumTick = Stopwatch.StartNew();
        foreach (var f in EnumerateAudio(scopeDir))
        {
            if (ct.IsCancellationRequested)
            {
                Log.Info("扫描", $"枚举阶段取消，已找到 {files.Count} 个文件");
                return new ScanResult { Lib = libRoot, ScopeDir = scopeDir, Cancelled = true };
            }
            files.Add(f);

            // P1：枚举也报数，几万个文件时用户能看到数字在涨，而不是"卡死"
            if (enumTick.ElapsedMilliseconds >= 180)
            {
                enumTick.Restart();
                progress?.Report(new ScanProgress
                {
                    Phase = "正在枚举文件",
                    Done = files.Count,
                    Total = 0,
                    Current = Path.GetFileName(f.Item1)
                });
            }
        }
        Log.Info("扫描", $"枚举完成 files={files.Count} 用时={sw.ElapsedMilliseconds}ms");
        progress?.Report(new ScanProgress { Phase = "已找到文件", Done = files.Count, Total = files.Count });

        // ② 跟索引范围比对（新增 / 内容异动 / 消失 / 回归）
        var stamps = _db.StampsInScope(libRoot, scopeDir);
        var seen = new HashSet<string>(files.Count, StringComparer.OrdinalIgnoreCase);
        var addedStamps = new List<FileStamp>();
        var changedWork = new List<(string Path, long Size, long Mtime)>();
        var restorePresent = new List<string>();

        foreach (var f in files)
        {
            seen.Add(f.Path);
            if (!stamps.TryGetValue(f.Path, out var old))
            {
                addedStamps.Add(new FileStamp(f.Path, f.Size, f.Mtime));
            }
            else if (old.Size != f.Size || old.Mtime != f.Mtime)
            {
                changedWork.Add(f);
            }
            else if (old.Missing)
            {
                restorePresent.Add(f.Path);
            }
        }

        var vanishedStamps = new List<FileStamp>();
        foreach (var kv in stamps)
        {
            if (!seen.Contains(kv.Key))
                vanishedStamps.Add(new FileStamp(kv.Key, kv.Value.Size, kv.Value.Mtime));
        }

        // ③ 改名 / 搬移三层唯一配对（保留波形、评分、标签与群组）
        var renamePairs = RenameMatcher.Match(vanishedStamps, addedStamps);
        var renamedOld = new HashSet<string>(renamePairs.Select(p => p.OldPath), StringComparer.OrdinalIgnoreCase);
        var renamedNew = new HashSet<string>(renamePairs.Select(p => p.NewPath), StringComparer.OrdinalIgnoreCase);

        var work = new List<(string Path, long Size, long Mtime)>(addedStamps.Count - renamedNew.Count + changedWork.Count);
        int addedCount = 0;
        foreach (var a in addedStamps)
        {
            if (renamedNew.Contains(a.Path)) continue;
            work.Add((a.Path, a.Size, a.Mtime));
            addedCount++;
        }
        foreach (var c in changedWork) work.Add(c);

        var deletes = new List<string>(vanishedStamps.Count - renamedOld.Count);
        foreach (var v in vanishedStamps)
        {
            if (!renamedOld.Contains(v.Path)) deletes.Add(v.Path);
        }

        progress?.Report(new ScanProgress { Phase = "正在比对索引", Done = files.Count, Total = files.Count });
        Log.Info("扫描", $"差异比对 new={addedCount} renamed={renamePairs.Count} changed={changedWork.Count} deleted={deletes.Count} skip={files.Count - addedStamps.Count - changedWork.Count}");

        // ④ 安全防呆：扣除改名后，若仍有 >90% 且 >=500 个原本存在音档一次性消失，需经确认才清理
        int prevLive = stamps.Values.Count(v => !v.Missing);
        int liveDeletes = deletes.Count(p => stamps.TryGetValue(p, out var st) && !st.Missing);
        if (prevLive >= 500 && liveDeletes >= prevLive * 0.9 && confirmLargeDelete is not null && !confirmLargeDelete(liveDeletes, prevLive))
        {
            Log.Info("扫描", $"大量移除防护触发并由使用者取消：prevLive={prevLive} deletes={liveDeletes}");
            return new ScanResult { Lib = libRoot, ScopeDir = scopeDir, Cancelled = true, Elapsed = sw.Elapsed };
        }

        if (work.Count > 0)
            progress?.Report(new ScanProgress { Phase = "正在读取音频头", Total = work.Count });

        // ⑤ 并行解析真正新增/内容异动的文件（纯计算，不碰数据库）
        var rows = new ConcurrentBag<FileRow>();
        int done = 0;
        var lastReport = Stopwatch.StartNew();

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(2, Math.Min(8, Environment.ProcessorCount)),
            CancellationToken = ct
        };

        try
        {
            Parallel.ForEach(work, options, item =>
            {
                long t0 = Stopwatch.GetTimestamp();
                var row = ReadHeader(item.Path, item.Size, item.Mtime);
                double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                rows.Add(row);

                // 慢文件单独记一行，方便抓性能瓶颈（不逐文件写日志，避免日志爆炸）
                if (ms > 2000) Log.Warn("扫描", $"慢文件 {item.Path} 用时={ms:0}ms 大小={item.Size / 1024}KB");

                if (SlowScanMs > 0) Thread.Sleep(SlowScanMs);

                int n = Interlocked.Increment(ref done);
                if (lastReport.ElapsedMilliseconds >= 120 || n == work.Count)
                {
                    lastReport.Restart();
                    progress?.Report(new ScanProgress
                    {
                        Phase = "正在读取音频头",
                        Done = n,
                        Total = work.Count,
                        Current = Path.GetFileName(item.Path)
                    });
                }
            });
        }
        catch (OperationCanceledException)
        {
            Log.Info("扫描", $"解析阶段取消，已完成 {done}/{work.Count}");
            return new ScanResult { Lib = libRoot, ScopeDir = scopeDir, Cancelled = true, Elapsed = sw.Elapsed };
        }

        if (ct.IsCancellationRequested)
        {
            Log.Info("扫描", $"解析阶段取消，已完成 {done}/{work.Count}");
            return new ScanResult { Lib = libRoot, ScopeDir = scopeDir, Cancelled = true, Elapsed = sw.Elapsed };
        }

        // ⑥ 一次交易差异写库（无变动时 0 DB 写入）
        var renameTuples = renamePairs.Select(p => (p.OldPath, p.NewPath)).ToList();
        if (renameTuples.Count > 0 || !rows.IsEmpty || deletes.Count > 0 || restorePresent.Count > 0)
        {
            progress?.Report(new ScanProgress { Phase = "正在写入索引", Total = 0 });
            _db.ApplyDiff(libRoot, renameTuples, rows.ToList(), deletes, restorePresent);
        }

        int total = _db.CountUnder(libRoot);
        var result = new ScanResult
        {
            Lib = libRoot,
            ScopeDir = scopeDir,
            Total = total,
            Added = addedCount,
            Changed = changedWork.Count,
            Renamed = renamePairs.Count,
            Removed = deletes.Count,
            Restored = restorePresent.Count,
            Elapsed = sw.Elapsed,
            RenamePairs = renamePairs
        };
        progress?.Report(new ScanProgress { Phase = "完成", Finished = true, Done = result.Total, Total = result.Total });

        int failed = rows.Count(r => !r.Ok);
        Log.Info("扫描", $"完成 total={total} 新增={addedCount} 改名={renamePairs.Count} 变更={changedWork.Count} 移除={deletes.Count} 失败={failed} 用时={sw.ElapsedMilliseconds}ms");
        return result;
    }

    /// <summary>
    /// P2 第二阶段：把索引里"还没有波形"的行补上。
    /// 单独跑在后台（低并发），扫描阶段因此可以只读文件头 —— 3000 个文件从分钟级降到秒级。
    /// </summary>
    public Task<int> FillPeaksAsync(string root, IProgress<ScanProgress>? progress,
        Action<IReadOnlyDictionary<string, byte[]?>>? onBatch, CancellationToken ct)
        => Task.Run(() => FillPeaks(root, progress, onBatch, ct), ct);

    private int FillPeaks(string root, IProgress<ScanProgress>? progress,
        Action<IReadOnlyDictionary<string, byte[]?>>? onBatch, CancellationToken ct)
    {
        root = Normalize(root);

        int alreadyDone = _db.PeaksDoneCount(root);   // 之前已经补好的
        int pending = _db.PeaksMissingCount(root);
        int overallTotal = alreadyDone + pending;
        if (pending == 0) return 0;

        Log.Info("波形", $"开始补齐 root={root} 待补={pending}");
        var sw = Stopwatch.StartNew();

        int done = 0, ok = 0, failed = 0;
        var lastReport = Stopwatch.StartNew();

        // 防死循环：同一路径只尝试一次；轮数也有上限
        var attempted = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        int rounds = 0;
        int maxRounds = Math.Max(8, pending / 50 + 4);

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Math.Min(3, Environment.ProcessorCount / 2)),
            CancellationToken = ct
        };

        try
        {
            while (true)
            {
                var batch = _db.PeaksMissing(root, 200);
                if (batch.Count == 0) break;

                // 这一批全是"已经尝试过"的 → 说明写库没生效，再跑也是原地打转
                int fresh = batch.Count(p => !attempted.ContainsKey(p));
                if (fresh == 0)
                {
                    Log.Warn("波形", $"这一批 {batch.Count} 个都尝试过了，写库没生效，停止重试（检查数据目录写权限）");
                    break;
                }

                if (++rounds > maxRounds)
                {
                    Log.Warn("波形", $"轮数超过上限（{rounds} > {maxRounds}），停止补齐，避免界面卡死");
                    break;
                }

                var map = new ConcurrentDictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);

                // 每批开始时记一次内存：以后查"吃几个 G"直接翻日志
                long ws = Environment.WorkingSet;
                long gcHeap = GC.GetTotalMemory(false);
                Log.Info("内存", $"波形批次前 工作集={ws / 1024 / 1024} MB GC堆={gcHeap / 1024 / 1024} MB");

                Parallel.ForEach(batch, options, path =>
                {
                    ct.ThrowIfCancellationRequested();

                    bool firstTry = attempted.TryAdd(path, 0);
                    byte[]? peaks = null;
                    var swOne = Stopwatch.StartNew();

                    // 开始就算一次"心跳"：否则单文件慢的时候，看门狗会误报"卡在上一个文件"
                    Log.Beat("wave", "peaks-start", path);

                    if (firstTry) peaks = ComputePeaks(path);
                    else Log.Warn("波形", $"重复取到同一个文件，跳过：{System.IO.Path.GetFileName(path)}");

                    swOne.Stop();
                    long msOne = swOne.ElapsedMilliseconds;

                    Log.Trace("wave", $"file=\"{path}\" stage=peaks result={(peaks is null ? "fail" : "ok")} ms={msOne}");
                    Log.Beat("wave", "peaks", path);
                    if (peaks is not null && msOne > 1000) Log.Slow("wave", path, "peaks", msOne);

                    if (peaks is null)
                    {
                        peaks = Array.Empty<byte>();     // 失败也落库，否则下次又被当成"待补"
                        Log.Fail("wave", path, "peaks", "计算失败", msOne);
                        Interlocked.Increment(ref failed);
                    }
                    else
                    {
                        Interlocked.Increment(ref ok);
                    }

                    map[path] = peaks;

                    int n = Interlocked.Increment(ref done);
                    if (lastReport.ElapsedMilliseconds >= 200 || n == pending)
                    {
                        lastReport.Restart();
                        progress?.Report(new ScanProgress
                        {
                            Phase = alreadyDone > 0 ? "正在继续补齐波形" : "正在补齐波形",
                            Done = n,
                            Total = pending,
                            OverallDone = alreadyDone + n,
                            OverallTotal = overallTotal,
                            Current = System.IO.Path.GetFileName(path)
                        });
                    }
                });

                // 一批写一次库，别一条一个事务
                _db.SetPeaks(map);

                // 立刻把这批峰值交给界面贴到卡片上（不用等整库补完）
                onBatch?.Invoke(map);
            }
        }
        catch (OperationCanceledException)
        {
            Log.Info("波形", $"补齐取消，已完成 {done}/{pending}");
            return done;
        }
        finally
        {
            Log.EndBeat();
        }

        Log.Info("波形", $"补齐完成 共={pending} 成功={ok} 失败={failed} 用时={sw.ElapsedMilliseconds}ms");
        return done;
    }

    /// <summary>只算波形，不解其它元信息；失败返回 null（卡片上画平线，不影响使用）。</summary>
    private static byte[]? ComputePeaks(string path)
    {
        try
        {
            // 长 WAV 先试概略（跳帧）波形；它自己会判断时长，短文件返回 null
            try
            {
                if (CoarsePeaks.Compute(path) is { } coarse) return coarse;
            }
            catch { /* 不是 WAV 就会抛，忽略，继续往下按内容判断 */ }

            // 按文件内容判断容器，不看扩展名：
            // 实测有人把 MP3 改名成 .wav，按扩展名走会抛 Not a WAVE file，波形就没了
            var kind = AudioProbe.Sniff(path);
            if (Environment.GetEnvironmentVariable("SV_WAVE_TRACE") == "1")
                Log.Info("波形", $"trace {System.IO.Path.GetFileName(path)} kind={kind}");

            if (kind == AudioProbe.Container.Riff || kind == AudioProbe.Container.Rf64)
            {
                var info = WavReader.TryRead(path);
                if (info is { IsPcmOrFloat: true })
                    return WavReader.ComputePeaksQuantized(path, info);
                if (info is { IsAdpcm: true })
                {
                    using var adpcm = new AdpcmWavReader(path);
                    return WavReader.ComputePeaksFromSamples(adpcm, adpcm.TotalFrames);
                }
            }

            if (kind == AudioProbe.Container.Aiff || kind == AudioProbe.Container.Aifc)
            {
                using var aiff = new AiffReader(path);
                return WavReader.ComputePeaksFromReader(aiff);
            }

            if (kind == AudioProbe.Container.Ogg || Path.GetExtension(path).Equals(".ogg", StringComparison.OrdinalIgnoreCase))
            {
                using var ogg = new OggReader(path);
                long oggFrames = (long)(ogg.TotalTime.TotalSeconds * ogg.WaveFormat.SampleRate);
                return WavReader.ComputePeaksFromSamples(ogg, oggFrames);
            }

            // 其它容器（mp3 / flac / m4a…）：整段解码（走系統解碼器，受 DecodeGate 保護）
            lock (Audio.AudioClip.DecodeGate)
            {
                using var decoded = OpenDecoder(path, background: true);
                var samples = decoded is NAudio.Wave.ISampleProvider direct ? direct : decoded.ToSampleProvider();
                long totalFrames = (long)(decoded.TotalTime.TotalSeconds * samples.WaveFormat.SampleRate);
                return WavReader.ComputePeaksFromSamples(samples, totalFrames);
            }
        }
        catch (Exception ex)
        {
            // 只记文件名和一句话原因，别把整段堆栈刷进日志
            Log.Warn("波形", $"计算失败 {System.IO.Path.GetFileName(path)}：{ex.GetType().Name} {ex.Message}");
        }
        return null;
    }

    private static NAudio.Wave.WaveStream OpenDecoder(string path, bool background = false)
    {
        // 統一複用按內容嗅探容器的 AudioClip.OpenReader：
        // 背景執行緒絕不呼叫 NAudio Mp3FileReader / AudioFileReader（其內部 Win32 ACM 非執行緒安全且 GC Finalizer 會觸發 0xc0000005 閃退）
        return Audio.AudioClip.OpenReader(path, background)
            ?? throw new InvalidDataException("沒有可用的解碼器：" + path);
    }

    private static FileRow ReadHeader(string path, long size, long mtime)
    {
        var row = new FileRow
        {
            Path = path,
            Dir = Path.GetDirectoryName(path) ?? "",
            Name = Path.GetFileNameWithoutExtension(path),
            Size = size,
            Mtime = mtime
        };

        var info = WavReader.TryRead(path);
        if (info is null || info.DurationMs <= 0)
        {
            // 不是 RIFF/WAVE（AIFF、RF64、老式封装…）→ 用系统解码器读元信息，至少让卡片有时长
            var kind = AudioProbe.Sniff(path);
            if (Environment.GetEnvironmentVariable("SV_WAVE_TRACE") == "1")
                Log.Info("波形", $"trace {System.IO.Path.GetFileName(path)} kind={kind}");

            // AIFF 自己算（系统解码器不可靠），Ogg 走內建純受管解碼，其余容器才交给 MediaFoundation
            if ((kind == AudioProbe.Container.Aiff || kind == AudioProbe.Container.Aifc) &&
                AiffReader.TryReadInfo(path, out var ac, out var ar, out var abits, out var ams))
            {
                row.Channels = ac;
                row.SampleRate = ar;
                row.Bits = abits;
                row.DurationMs = ams;
                row.Ok = true;
                Log.Trace("解码", $"AIFF 已解析 {path} 时长={ams:0}ms（波形放到后台补）");
                return row;
            }

            if ((kind == AudioProbe.Container.Ogg || Path.GetExtension(path).Equals(".ogg", StringComparison.OrdinalIgnoreCase)) &&
                OggReader.TryReadInfo(path, out var oc, out var orate, out var obits, out var oms))
            {
                row.Channels = oc;
                row.SampleRate = orate;
                row.Bits = obits;
                row.DurationMs = oms;
                row.Ok = true;
                Log.Trace("解码", $"Ogg 已解析 {path} 时长={oms:0}ms（波形放到后台补）");
                return row;
            }

            if (AudioProbe.TryReadInfo(path, out var sr2, out var ch2, out var bits2, out var ms2))
            {
                row.SampleRate = sr2;
                row.Channels = ch2;
                row.Bits = bits2;
                row.DurationMs = ms2;
                row.Ok = true;
                Log.Trace("解码", $"非 WAV 用系统解码器解析 container={AudioProbe.Describe(kind)} {path}");
                return row;
            }

            row.Ok = false;
            Log.Warn("解码", $"解析失败（{AudioProbe.Describe(kind)}）{path}");
            return row;
        }

        row.SampleRate = info.SampleRate;
        row.Channels = info.Channels;
        row.Bits = info.Bits;
        row.DurationMs = info.DurationMs;
        // P2：波形不在扫描阶段算，交给后台 FillPeaksAsync（大库从"分钟级"降到"秒级"）
        return row;
    }

    /// <summary>递归枚举音频文件；某个子目录没权限就跳过，不整棵树失败。</summary>
    private static IEnumerable<(string, long, long)> EnumerateAudio(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();

            FileInfo[] files;
            try { files = new DirectoryInfo(dir).GetFiles(); }
            catch { continue; }

            foreach (var f in files)
            {
                if (!AudioFormats.IsAudio(f.Name)) continue;
                long size, mtime;
                try { size = f.Length; mtime = f.LastWriteTimeUtc.Ticks; }
                catch { continue; }
                yield return (f.FullName, size, mtime);
            }

            DirectoryInfo[] subs;
            try { subs = new DirectoryInfo(dir).GetDirectories(); }
            catch { continue; }

            foreach (var s in subs)
            {
                try
                {
                    if ((s.Attributes & FileAttributes.ReparsePoint) != 0) continue;  // 别跟符号链接绕圈
                }
                catch { continue; }
                stack.Push(s.FullName);
            }
        }
    }

    public static string Normalize(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            return full.Length > 3 ? full.TrimEnd('\\', '/') : full;
        }
        catch { return path; }
    }
}