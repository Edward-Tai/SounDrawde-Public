using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace SoundVault.App.Services;

/// <summary>
/// 需求 4.12 尾巴：iXML 写回（v1.0.4.3）。
///
/// 做法与 bext 不同：iXML 是个**可变长**块，原地改不了长度，所以：
/// 1. 仅扫描 RIFF chunk header（不将音频 data 块载入内存）；
/// 2. 找有没有 `iXML` 块：有就替换内容，没有就插在 `bext` 后面（没有 bext 就插在 `fmt ` 后面）；
/// 3. 以 64KB 缓冲串流复制到同目录临时文件（音频数据块**原样按字节复制**，不解码不重编码），
///    原文件先备份到 `data/cache/ixml-backup/`，再用临时文件原子替换。
/// </summary>
public static class IxmlMeta
{
    public const string ChunkId = "iXML";
    private const uint MaxReadIxmlBytes = 16u * 1024u * 1024u;
    private const int CopyBufferSize = 64 * 1024;

    public static string BackupDir => Path.Combine(AppPaths.DataDir, "cache", "ixml-backup");

    /// <summary>读现有 iXML 内容；没有返回 null。</summary>
    public static string? ReadIxml(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs);

            if (fs.Length < 12) return null;
            string riff = ReadFourCC(br);
            if (riff != "RIFF" && riff != "RF64") return null;
            br.ReadUInt32();
            if (ReadFourCC(br) != "WAVE") return null;

            long pos = 12;
            while (pos + 8 <= fs.Length)
            {
                fs.Position = pos;
                string id = ReadFourCC(br);
                uint size = br.ReadUInt32();
                long dataStart = pos + 8;
                long pad = (size & 1u) != 0 ? 1L : 0L;
                long nextPos = dataStart + (long)size + pad;

                if (id == ChunkId && size > 0 && size <= MaxReadIxmlBytes && dataStart + size <= fs.Length)
                {
                    fs.Position = dataStart;
                    var bytes = br.ReadBytes((int)size);
                    return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
                }

                if (nextPos <= pos || nextPos > fs.Length) break;
                pos = nextPos;
            }
        }
        catch { }

        return null;
    }

    /// <summary>
    /// 合并写入：文件里已有 iXML 时，**只改这几个字段，其它原样保留**（原厂/别的软件写的字段不能冲掉）。
    /// </summary>
    public static string Merge(string? existingXml, string note, string? category, string? subCategory)
    {
        if (string.IsNullOrWhiteSpace(existingXml))
            return BuildXml(note, category, subCategory);

        try
        {
            var doc = System.Xml.Linq.XDocument.Parse(existingXml);
            var root = doc.Root;

            if (root is null || !string.Equals(root.Name.LocalName, "BWFXML", StringComparison.OrdinalIgnoreCase))
                return BuildXml(note, category, subCategory);

            void Put(string name, string? value)
            {
                if (string.IsNullOrWhiteSpace(value)) return;

                var el = root.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));

                if (el is null) root.Add(new System.Xml.Linq.XElement(name, value));
                else el.Value = value!;
            }

            Put("IXML_VERSION", root.Elements().Any(e => string.Equals(e.Name.LocalName, "IXML_VERSION", StringComparison.OrdinalIgnoreCase)) ? null : "1.5");
            Put("NOTE", note);
            Put("CATEGORY", category);
            Put("SUBCATEGORY", subCategory);

            return doc.Declaration is null
                ? "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" + doc.ToString()
                : doc.ToString();
        }
        catch
        {
            return BuildXml(note, category, subCategory);   // 原内容不是合法 XML 就退回最小结构
        }
    }

    /// <summary>生成一段最小可用的 iXML。</summary>
    public static string BuildXml(string note, string? category, string? subCategory)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<BWFXML>\n");
        sb.Append("  <IXML_VERSION>1.5</IXML_VERSION>\n");

        if (!string.IsNullOrWhiteSpace(note))
            sb.Append("  <NOTE>").Append(Escape(note)).Append("</NOTE>\n");

        if (!string.IsNullOrWhiteSpace(category))
            sb.Append("  <CATEGORY>").Append(Escape(category!)).Append("</CATEGORY>\n");

        if (!string.IsNullOrWhiteSpace(subCategory))
            sb.Append("  <SUBCATEGORY>").Append(Escape(subCategory!)).Append("</SUBCATEGORY>\n");

        sb.Append("</BWFXML>\n");
        return sb.ToString();
    }

    private static string Escape(string s)
        => (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>
    /// 写入 iXML（串流分段复制，不把整个 WAV 载入内存）。成功返回 true；失败给 <paramref name="error"/>。
    /// 原文件会先备份（备份文件名带时间戳），再被替换。
    /// </summary>
    public static bool TryWrite(string path, string xml, out string error)
    {
        error = "";
        string? tmp = null;

        try
        {
            var payload = Encoding.UTF8.GetBytes(xml ?? "");
            if (payload.Length == 0) { error = "内容为空"; return false; }

            var chunks = ReadChunkRefs(path, out string? readErr);
            if (chunks is null) { error = readErr ?? "不是标准 WAV（RIFF/WAVE 头不对）"; return false; }

            // 换掉已有的 iXML，没有就按顺序插
            int replaced = chunks.RemoveAll(c => c.Id == ChunkId);

            int insertAt = chunks.FindIndex(c => c.Id == "bext");
            if (insertAt < 0) insertAt = chunks.FindIndex(c => c.Id == "fmt ");
            if (insertAt < 0) insertAt = 0;
            else insertAt += 1;

            chunks.Insert(insertAt, new ChunkRef(ChunkId, 0, (uint)payload.Length, payload));

            long totalBody = 0;
            foreach (var c in chunks)
                totalBody += 8L + c.DataSize + (c.DataSize & 1u);

            if (totalBody + 4L > uint.MaxValue)
            {
                error = "文件超过 4GB（RIFF 上限），已跳过写入以保护原文件";
                return false;
            }

            Directory.CreateDirectory(BackupDir);
            string backup = Path.Combine(BackupDir,
                Path.GetFileName(path) + "." + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".bak");
            File.Copy(path, backup, overwrite: true);

            tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp-ixml";
            WriteWavStreaming(path, tmp, chunks, (uint)(totalBody + 4L));

            File.Move(tmp, path, overwrite: true);
            tmp = null;
            Log.Info("iXML", $"写入 {Path.GetFileName(path)}（{(replaced > 0 ? "替换" : "新增")}，{payload.Length} 字节）；备份={Path.GetFileName(backup)}");
            return true;
        }
        catch (Exception ex)
        {
            if (tmp is not null)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
            error = ex.Message;
            Log.Warn("iXML", "写失败 " + path, ex);
            return false;
        }
    }

    private sealed record ChunkRef(string Id, long DataOffset, uint DataSize, byte[]? InlineData = null);

    private static string ReadFourCC(BinaryReader br)
    {
        var b = br.ReadBytes(4);
        return b.Length == 4 ? Encoding.ASCII.GetString(b) : "";
    }

    private static List<ChunkRef>? ReadChunkRefs(string path, out string? error)
    {
        error = null;

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var br = new BinaryReader(fs);

        if (fs.Length < 12) { error = "不是标准 WAV（文件过短）"; return null; }

        string riff = ReadFourCC(br);
        br.ReadUInt32();
        string wave = ReadFourCC(br);

        if (riff == "RF64" && wave == "WAVE")
        {
            error = "暂不支持向 RF64 超大 WAV 写入 iXML";
            return null;
        }
        if (riff != "RIFF" || wave != "WAVE")
        {
            error = "不是标准 WAV（RIFF/WAVE 头不对）";
            return null;
        }

        var list = new List<ChunkRef>();
        long pos = 12;

        while (pos + 8 <= fs.Length)
        {
            fs.Position = pos;
            string id = ReadFourCC(br);
            uint size = br.ReadUInt32();
            if (id.Length != 4)
            {
                error = "WAV 块头损坏，已跳过写入以保护原文件";
                return null;
            }

            long dataStart = pos + 8;
            if (dataStart + (long)size > fs.Length)
            {
                error = "WAV 块长度异常（超出文件大小），已跳过写入以保护原文件";
                return null;
            }

            list.Add(new ChunkRef(id, dataStart, size));

            long pad = (size & 1u) != 0 ? 1L : 0L;
            long nextPos = dataStart + (long)size + pad;
            if (nextPos <= pos)
            {
                error = "WAV 块结构异常，已跳过写入以保护原文件";
                return null;
            }
            pos = nextPos > fs.Length ? fs.Length : nextPos;
        }

        return list;
    }

    private static void WriteWavStreaming(string source, string target, List<ChunkRef> chunks, uint riffSize)
    {
        using var srcFs = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var dstFs = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(dstFs);

        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(riffSize);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));

        var buf = new byte[CopyBufferSize];
        foreach (var c in chunks)
        {
            bw.Write(Encoding.ASCII.GetBytes(c.Id));
            bw.Write(c.DataSize);

            if (c.InlineData is not null)
            {
                bw.Write(c.InlineData);
            }
            else if (c.DataSize > 0)
            {
                srcFs.Position = c.DataOffset;
                long remaining = c.DataSize;
                while (remaining > 0)
                {
                    int want = (int)Math.Min(remaining, buf.Length);
                    int n = srcFs.Read(buf, 0, want);
                    if (n <= 0) throw new EndOfStreamException($"读取 WAV 块 '{c.Id}' 时提前结束");
                    bw.Write(buf, 0, n);
                    remaining -= n;
                }
            }

            if ((c.DataSize & 1u) != 0) bw.Write((byte)0);
        }
        bw.Flush();
    }
}
