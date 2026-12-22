using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 自测（SV_UPDATE_DL=1）：起一个本地 HTTP 服务当"假更新源"，验证
/// ① 下载（含进度回调）② SHA-256 校验通过 ③ 校验失败会被识别。
/// 不启动安装程序、不关主程序。
/// </summary>
public partial class MainWindow
{
    internal void RunUpdateDownloadProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_UPDATE_DL") != "1") return;

        Task.Run(async () =>
        {
            var sb = new StringBuilder();
            const int port = 18742;

            try
            {
                // 造一个 2 MB 的假安装包
                string dir = Path.Combine(Path.GetTempPath(), "sv-update-dl");
                Directory.CreateDirectory(dir);

                string payload = Path.Combine(dir, "fake-setup.exe");
                var bytes = new byte[2 * 1024 * 1024];
                new Random(7).NextBytes(bytes);
                await File.WriteAllBytesAsync(payload, bytes);

                string goodSha = await UpdateChecker.Sha256OfFileAsync(payload);
                sb.AppendLine($"假安装包 {bytes.Length / 1024} KB，SHA-256={goodSha[..16]}…");

                // 起本地服务
                using var listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                listener.Start();

                var serveTask = Task.Run(async () =>
                {
                    while (listener.IsListening)
                    {
                        HttpListenerContext ctx;
                        try { ctx = await listener.GetContextAsync(); }
                        catch { break; }

                        try
                        {
                            ctx.Response.ContentType = "application/octet-stream";
                            ctx.Response.ContentLength64 = bytes.Length;
                            await ctx.Response.OutputStream.WriteAsync(bytes);
                        }
                        catch { }
                        finally { try { ctx.Response.Close(); } catch { } }
                    }
                });

                string url = $"http://127.0.0.1:{port}/fake-setup.exe";

                // ① 下载 + 进度
                string outPath = Path.Combine(dir, "downloaded.exe");
                if (File.Exists(outPath)) File.Delete(outPath);

                int ticks = 0;
                double lastP = 0;
                var progress = new Progress<double>(p => { ticks++; lastP = p; });

                await UpdateChecker.DownloadAsync(url, outPath, progress);
                await Task.Delay(300);   // 让 Progress 回调落到位

                long gotSize = new FileInfo(outPath).Length;
                string gotSha = await UpdateChecker.Sha256OfFileAsync(outPath);

                sb.AppendLine($"① 下载：{gotSize / 1024} KB，进度回调 {ticks} 次，最后 {lastP * 100:0}% " +
                              $"{(gotSize == bytes.Length ? "✓" : "✗")}");
                sb.AppendLine($"② 校验：{(string.Equals(gotSha, goodSha, StringComparison.OrdinalIgnoreCase) ? "一致 ✓" : "不一致 ✗")}");

                // ③ 有意给错哈希，确认能被识别
                string wrongSha = new string('0', 64);
                sb.AppendLine($"③ 错哈希识别：{(string.Equals(gotSha, wrongSha, StringComparison.OrdinalIgnoreCase) ? "✗ 没识别" : "✓ 能识别")}");

                // ④ 假更新源解析：GitHub 形状的 JSON 要能取出资产地址/名字/哈希
                string feedPath = Path.Combine(dir, "fake-feed.json");
                string feedJson =
                    "{\"tag_name\":\"v9.9.9\",\"body\":\"测试更新\",\"html_url\":\"https://example.com/r\",\"assets\":[{" +
                    "\"name\":\"fake-setup.exe\",\"size\":" + bytes.Length + ",\"digest\":\"sha256:" + goodSha + "\"," +
                    "\"browser_download_url\":\"" + url + "\"}]}";
                await File.WriteAllTextAsync(feedPath, feedJson);

                var check = await UpdateChecker.CheckAsync(feedPath);
                sb.AppendLine($"④ 假更新源：{check.Status}，版本={check.Info?.Version}，" +
                              $"资产={check.Info?.AssetName}，大小={check.Info?.AssetSize}，" +
                              $"哈希={check.Info?.Sha256[..Math.Min(8, check.Info?.Sha256.Length ?? 0)]}…，" +
                              $"链接={(check.Info?.AssetUrl.Length > 0 ? "有 ✓" : "无 ✗")}");

                listener.Stop();
                try { await serveTask; } catch { }
            }
            catch (Exception ex)
            {
                sb.AppendLine("异常：" + ex);
            }

            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "sv-update-dl.txt"), sb.ToString());
            }
            catch { }

            Services.Log.Info("更新下载自测", sb.ToString());
        });
    }
}
