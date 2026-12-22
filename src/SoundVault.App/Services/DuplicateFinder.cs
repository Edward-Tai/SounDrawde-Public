using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

namespace SoundVault.App.Services;

public sealed class DuplicateEntry
{
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public long SizeBytes { get; init; }
    public int SampleRate { get; init; }
    public int Bits { get; init; }
    public int Channels { get; init; }
    public double DurationMs { get; init; }
    public int Rating { get; init; }
    public int TagCount { get; init; }
}

public sealed class DuplicateGroup
{
    public string Kind { get; init; } = "exact"; // "exact" | "acoustic"
    public double Similarity { get; init; } = 1.0;
    public List<DuplicateEntry> Entries { get; init; } = new();

    public long ReclaimableBytes =>
        Entries.Count <= 1
            ? 0
            : Entries.OrderByDescending(e => e.SizeBytes).Skip(1).Sum(e => Math.Max(0L, e.SizeBytes));
}

/// <summary>
/// 重複音檔排查核心：
/// 1. 完全重複（Exact Hash）：大小分組 → 首尾 64 KB 局部雜湊 → 完整 SHA-256 三階段漏斗，避免無謂磁碟讀取。
/// 2. 智慧保留建議：優先保留高採樣率 → 高位深 → 高評分 → 多標籤 → 較短路徑。
/// 3. 安全清理：一律走 Windows 資源回收筒（SHFileOperationW + FOF_ALLOWUNDO），絕不做不可逆永久刪除。
/// </summary>
public static class DuplicateFinder
{
    private const int PartialChunkBytes = 64 * 1024;
    private const int FullHashBufferBytes = 128 * 1024;

    public static List<DuplicateGroup> FindExactDuplicates(
        IReadOnlyList<FileRow> rows,
        IProgress<(string Phase, int Done, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        // Stage 1: 純記憶體依檔案大小分組（淘汰絕大部分唯一大小檔）
        var bySize = new Dictionary<long, List<FileRow>>();
        foreach (var r in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (r.Missing || r.Size <= 0 || string.IsNullOrWhiteSpace(r.Path)) continue;
            if (!bySize.TryGetValue(r.Size, out var bucket))
                bySize[r.Size] = bucket = new List<FileRow>();
            bucket.Add(r);
        }

        var sizeCandidates = bySize.Values.Where(g => g.Count >= 2).SelectMany(g => g).ToList();
        if (sizeCandidates.Count < 2)
            return new List<DuplicateGroup>();

        // Stage 2: 首尾各 64 KB 局部 SHA-256
        var partialBuckets = new Dictionary<string, List<FileRow>>(StringComparer.Ordinal);
        int done = 0;
        foreach (var r in sizeCandidates)
        {
            ct.ThrowIfCancellationRequested();
            string? sig = ComputePartialHash(r.Path, r.Size);
            if (sig is not null)
            {
                string key = $"{r.Size}:{sig}";
                if (!partialBuckets.TryGetValue(key, out var bucket))
                    partialBuckets[key] = bucket = new List<FileRow>();
                bucket.Add(r);
            }
            done++;
            if (done == 1 || done % 20 == 0 || done == sizeCandidates.Count)
                progress?.Report(("快速比对首尾指纹", done, sizeCandidates.Count));
        }

        var partialCandidates = partialBuckets.Values.Where(g => g.Count >= 2).SelectMany(g => g).ToList();
        if (partialCandidates.Count < 2)
            return new List<DuplicateGroup>();

        // Stage 3: 完整串流 SHA-256
        var fullBuckets = new Dictionary<string, List<FileRow>>(StringComparer.Ordinal);
        done = 0;
        foreach (var r in partialCandidates)
        {
            ct.ThrowIfCancellationRequested();
            string? full = ComputeFullHash(r.Path);
            if (full is not null)
            {
                if (!fullBuckets.TryGetValue(full, out var bucket))
                    fullBuckets[full] = bucket = new List<FileRow>();
                bucket.Add(r);
            }
            done++;
            if (done == 1 || done % 10 == 0 || done == partialCandidates.Count)
                progress?.Report(("计算完整 SHA-256", done, partialCandidates.Count));
        }

        var groups = new List<DuplicateGroup>();
        foreach (var bucket in fullBuckets.Values)
        {
            if (bucket.Count < 2) continue;
            var entries = bucket
                .OrderBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
                .Select(r => new DuplicateEntry
                {
                    Path = r.Path,
                    Name = string.IsNullOrEmpty(r.Name) ? System.IO.Path.GetFileNameWithoutExtension(r.Path) : r.Name,
                    SizeBytes = r.Size,
                    SampleRate = r.SampleRate,
                    Bits = r.Bits,
                    Channels = r.Channels,
                    DurationMs = r.DurationMs
                })
                .ToList();

            groups.Add(new DuplicateGroup
            {
                Kind = "exact",
                Similarity = 1.0,
                Entries = entries
            });
        }

        return groups.OrderByDescending(g => g.ReclaimableBytes).ThenByDescending(g => g.Entries.Count).ToList();
    }

    /// <summary>建議保留的項目索引：最高採樣率 → 最高位深 → 最高評分 → 最多標籤 → 較短路徑。</summary>
    public static int PickBestKeepIndex(IReadOnlyList<DuplicateEntry> entries)
    {
        if (entries.Count == 0) return -1;
        int bestIdx = 0;
        for (int i = 1; i < entries.Count; i++)
        {
            if (CompareKeepPriority(entries[i], entries[bestIdx]) > 0)
                bestIdx = i;
        }
        return bestIdx;
    }

    private static int CompareKeepPriority(DuplicateEntry a, DuplicateEntry b)
    {
        int cmp = a.SampleRate.CompareTo(b.SampleRate);
        if (cmp != 0) return cmp;
        cmp = a.Bits.CompareTo(b.Bits);
        if (cmp != 0) return cmp;
        cmp = a.Rating.CompareTo(b.Rating);
        if (cmp != 0) return cmp;
        cmp = a.TagCount.CompareTo(b.TagCount);
        if (cmp != 0) return cmp;
        cmp = b.Path.Length.CompareTo(a.Path.Length); // 較短路徑優先
        if (cmp != 0) return cmp;
        return string.Compare(b.Path, a.Path, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ComputePartialHash(string path, long size)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, PartialChunkBytes);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buf = new byte[PartialChunkBytes];

            if (size <= PartialChunkBytes * 2L)
            {
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                    sha.AppendData(buf, 0, n);
            }
            else
            {
                int headRead = ReadUpTo(fs, buf, PartialChunkBytes);
                sha.AppendData(buf, 0, headRead);
                fs.Seek(-PartialChunkBytes, SeekOrigin.End);
                int tailRead = ReadUpTo(fs, buf, PartialChunkBytes);
                sha.AppendData(buf, 0, tailRead);
            }

            return Convert.ToHexString(sha.GetHashAndReset());
        }
        catch
        {
            return null;
        }
    }

    private static string? ComputeFullHash(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, FullHashBufferBytes);
            byte[] hash = SHA256.HashData(fs);
            return Convert.ToHexString(hash);
        }
        catch
        {
            return null;
        }
    }

    private static int ReadUpTo(Stream s, byte[] buf, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = s.Read(buf, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    // ── Windows 資源回收筒（絕不做永久刪除） ─────────────────────────
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

    public static bool MoveToRecycleBin(string filePath, out string error)
    {
        error = "";
        try
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                error = "路径为空";
                return false;
            }
            string full = Path.GetFullPath(filePath);
            if (!File.Exists(full))
            {
                error = "文件已不存在";
                return false;
            }

            var op = new SHFILEOPSTRUCTW
            {
                wFunc = FO_DELETE,
                pFrom = full + "\0\0",
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
            };
            int rc = SHFileOperationW(ref op);
            if (rc != 0)
            {
                error = $"回收站操作失败 (code {rc})";
                return false;
            }
            if (op.fAnyOperationsAborted)
            {
                error = "操作已取消";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
