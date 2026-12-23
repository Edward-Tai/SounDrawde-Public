using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace SoundVault.App.Services;

/// <summary>某個磁碟的回收筒放不下這次的檔案；Limit 為 0 表示那個磁碟沒有可用的回收筒。</summary>
public sealed record RecycleOverflow(string Root, long Need, long Used, long Limit);

/// <summary>
/// 查各磁碟資源回收筒的上限與用量。回收筒放不下時，Windows 會永久刪除過大的檔案，或擠掉裡面最舊的檔案，
/// 所以「已使用＋這次」超過上限就算放不下。
/// </summary>
public static class RecycleBin
{
    private const string BitBucket = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\";

    public static List<RecycleOverflow> Overflow(IEnumerable<(string Path, long Size)> files)
    {
        var rootOfDir = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var need = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, size) in files)
        {
            string dir = Path.GetDirectoryName(path) ?? path;
            if (!rootOfDir.TryGetValue(dir, out var root)) rootOfDir[dir] = root = VolumeRoot(dir);
            need[root] = need.GetValueOrDefault(root) + size;
        }
        return need.Select(kv =>
            {
                long limit = Limit(kv.Key);
                return new RecycleOverflow(kv.Key, kv.Value, limit > 0 ? Used(kv.Key) : 0, limit);
            })
            .Where(v => Exceeds(v.Need, v.Used, v.Limit)).ToList();
    }

    public static bool Exceeds(long need, long used, long limit) => limit <= 0 || need > limit - used;

    /// <summary>Windows 的預設上限：前 40 GB 取 10%，其餘取 5%。</summary>
    public static long DefaultLimit(long capacity)
    {
        const long First = 40L << 30;
        return Math.Min(capacity, First) / 10 + Math.Max(0, capacity - First) / 20;
    }

    public static string VolumeRoot(string path)
    {
        var sb = new StringBuilder(1024);
        if (GetVolumePathNameW(path, sb, sb.Capacity)
            && GetVolumeNameForVolumeMountPointW(sb.ToString(), new StringBuilder(64), 64))
            return sb.ToString();
        // 網路路徑、subst 磁碟代號不是磁碟區，直接用路徑的根，避免每個資料夾各算一個
        string root = Path.GetPathRoot(path) is { Length: > 0 } r ? r : path;
        return root.EndsWith('\\') ? root : root + "\\";
    }

    /// <summary>上限（位元組）。網路、卸除式磁碟，或設定成「不要移到回收筒」時為 0。</summary>
    public static long Limit(string root)
    {
        try
        {
            if (GetDriveTypeW(root) != 3) return 0;      // 3 = 固定磁碟
            var sb = new StringBuilder(64);
            if (!GetVolumeNameForVolumeMountPointW(root, sb, sb.Capacity)) return 0;

            using (var policy = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer"))
                if (policy?.GetValue("NoRecycleFiles") is int and not 0) return 0;

            string volume = sb.ToString();
            string guid = volume[volume.IndexOf('{')..(volume.IndexOf('}') + 1)];
            using var key = Registry.CurrentUser.OpenSubKey(BitBucket + guid);
            if (key?.GetValue("NukeOnDelete") is int and not 0) return 0;
            if (key?.GetValue("MaxCapacity") is int mb) return (long)(uint)mb << 20;

            return GetDiskFreeSpaceExW(root, out _, out ulong total, out _) ? DefaultLimit((long)total) : 0;
        }
        catch { return 0; }
    }

    /// <summary>資料夾所在磁碟的可用空間；查不到回傳 null。</summary>
    public static long? FreeSpace(string folder) =>
        GetDiskFreeSpaceExW(folder, out ulong available, out _, out _) ? (long)available : null;

    public static long Used(string root)
    {
        var info = new QueryInfo { Size = Marshal.SizeOf<QueryInfo>() };
        return SHQueryRecycleBinW(root, ref info) == 0 ? info.Bytes : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryInfo
    {
        public int Size;
        public long Bytes;
        public long Items;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string root, ref QueryInfo info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNameW(string path, StringBuilder root, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string root, StringBuilder name, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string root);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string root, out ulong available, out ulong total, out ulong free);
}
