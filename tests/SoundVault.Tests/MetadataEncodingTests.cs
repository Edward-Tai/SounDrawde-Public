// 元数据解码：中文 Windows 下的素材多为 GBK 写入的 RIFF INFO，
// 一律按 UTF-8 解会变成一串 U+FFFD（界面上显示成 `����`）。
// 这里直接在内存里造一个 RIFF 头 + LIST/INFO，确认 MetadataReader 走 GBK 回退。
using System.IO;
using System.Text;
using SoundVault.App.Services;

namespace SoundVault.Tests;

internal static class MetadataEncodingTests
{
    public static void Run(Action<string, bool, string?> check)
    {
        // 测试进程本身也要注册代码页，否则拿不到 936
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        // GBK："叮咚社古风音效4.0版"
        var gbk = Encoding.GetEncoding(936);
        var inam = gbk.GetBytes("叮咚社古风音效4.0版");
        var icmt = gbk.GetBytes("版权已登记，严禁侵权");

        var info = new List<byte>();
        info.AddRange(Encoding.ASCII.GetBytes("INFO"));
        AppendChunk(info, "INAM", inam);
        AppendChunk(info, "ICMT", icmt);

        var file = BuildRiff(info);
        var tmp = Path.Combine(Path.GetTempPath(), "sv-meta-gbk.wav");
        File.WriteAllBytes(tmp, file);

        try
        {
            var meta = MetadataReader.Read(tmp);

            check("GBK 的 INAM 能解成中文", meta.InfoName == "叮咚社古风音效4.0版", meta.InfoName);
            check("GBK 的 ICMT 能解成中文", meta.InfoComment == "版权已登记，严禁侵权", meta.InfoComment);
            check("解出来不含替换字符", !meta.InfoName.Contains('\uFFFD'), meta.InfoName);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    private static void AppendChunk(List<byte> target, string id, byte[] body)
    {
        target.AddRange(Encoding.ASCII.GetBytes(id));
        target.AddRange(BitConverter.GetBytes((uint)body.Length));
        target.AddRange(body);

        if (body.Length % 2 == 1) target.Add(0);   // RIFF 要求偶数对齐
    }

    private static byte[] BuildRiff(List<byte> listBody)
    {
        var bytes = new List<byte>();
        bytes.AddRange(Encoding.ASCII.GetBytes("RIFF"));
        bytes.AddRange(BitConverter.GetBytes((uint)(4 + 8 + listBody.Count)));
        bytes.AddRange(Encoding.ASCII.GetBytes("WAVE"));

        bytes.AddRange(Encoding.ASCII.GetBytes("LIST"));
        bytes.AddRange(BitConverter.GetBytes((uint)listBody.Count));
        bytes.AddRange(listBody);

        return bytes.ToArray();
    }
}
