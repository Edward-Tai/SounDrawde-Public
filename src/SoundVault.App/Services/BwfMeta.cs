using System;
using System.IO;
using System.Text;

namespace SoundVault.App.Services;

/// <summary>
/// BWF（WAV）的 bext 元数据：**只在已存在 bext 块时原地改 Description**（v1.0.4.3）。
/// 不改文件长度、不重写 RIFF 结构，所以对播放/工程引用零影响；
/// 没有 bext 的文件直接跳过（宁可不写，也不去动人家的文件结构）。
///
/// bext 块里 Description 是固定的 256 字节；写入采用 UTF-8 按字元边界安全截断，
/// 既兼容纯 ASCII，也避免中文被写成 ????。
/// </summary>
public static class BwfMeta
{
    public const int DescriptionLength = 256;

    /// <summary>读 Description；没有 bext 返回 null。</summary>
    public static string? ReadDescription(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs);

            if (fs.Length < 12) return null;
            string riff = ReadFourCC(br);
            if (riff != "RIFF" && riff != "RF64") return null;
            br.ReadUInt32();                       // riff size
            if (ReadFourCC(br) != "WAVE") return null;

            long pos = 12;
            while (pos + 8 <= fs.Length)
            {
                fs.Position = pos;
                string id = ReadFourCC(br);
                uint size = br.ReadUInt32();
                long dataStart = pos + 8;

                if (id == "bext" && size >= DescriptionLength && dataStart + DescriptionLength <= fs.Length)
                {
                    fs.Position = dataStart;
                    var bytes = br.ReadBytes(DescriptionLength);
                    return Encoding.UTF8.GetString(bytes).TrimEnd('\0', ' ');
                }

                long pad = (size & 1u) != 0 ? 1L : 0L;
                long nextPos = dataStart + (long)size + pad;
                if (nextPos <= pos || nextPos > fs.Length) break;
                pos = nextPos;
            }
        }
        catch { }

        return null;
    }

    /// <summary>有没有 bext 块（决定能不能安全原地写）。</summary>
    public static bool HasBext(string path) => ReadDescription(path) is not null;

    /// <summary>把描述写进 bext 的 Description（256 字节定长，原地覆盖，UTF-8 安全截断）。</summary>
    public static bool TryWriteDescription(string path, string description, out string oldValue)
    {
        oldValue = "";

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            using var br = new BinaryReader(fs);
            using var bw = new BinaryWriter(fs);

            if (fs.Length < 12) return false;
            string riff = ReadFourCC(br);
            if (riff != "RIFF" && riff != "RF64") return false;
            br.ReadUInt32();
            if (ReadFourCC(br) != "WAVE") return false;

            long pos = 12;
            while (pos + 8 <= fs.Length)
            {
                fs.Position = pos;
                string id = ReadFourCC(br);
                uint size = br.ReadUInt32();
                long dataStart = pos + 8;

                if (id == "bext")
                {
                    if (size < DescriptionLength || dataStart + DescriptionLength > fs.Length) return false;   // 结构不对，宁可不碰

                    fs.Position = dataStart;
                    oldValue = Encoding.UTF8.GetString(br.ReadBytes(DescriptionLength)).TrimEnd('\0', ' ');

                    var text = (description ?? "").Replace("\r", " ").Replace("\n", " ");
                    var bytes = new byte[DescriptionLength];
                    var src = TruncateUtf8(text, DescriptionLength - 1);
                    Array.Copy(src, bytes, src.Length);           // 余下补 0

                    fs.Position = dataStart;
                    bw.Write(bytes);
                    bw.Flush();
                    return true;
                }

                long pad = (size & 1u) != 0 ? 1L : 0L;
                long nextPos = dataStart + (long)size + pad;
                if (nextPos <= pos || nextPos > fs.Length) break;
                pos = nextPos;
            }
        }
        catch { }

        return false;
    }

    private static string ReadFourCC(BinaryReader br)
    {
        var b = br.ReadBytes(4);
        return b.Length == 4 ? Encoding.ASCII.GetString(b) : "";
    }

    /// <summary>依字元（Rune）邊界將字串截斷至不超過 maxBytes 的 UTF-8 位元組。</summary>
    private static byte[] TruncateUtf8(string text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text) || maxBytes <= 0) return Array.Empty<byte>();
        var full = Encoding.UTF8.GetBytes(text);
        if (full.Length <= maxBytes) return full;

        int used = 0;
        int charLen = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            int n = rune.Utf8SequenceLength;
            if (used + n > maxBytes) break;
            used += n;
            charLen += rune.Utf16SequenceLength;
        }
        return charLen > 0 ? Encoding.UTF8.GetBytes(text[..charLen]) : Array.Empty<byte>();
    }
}
