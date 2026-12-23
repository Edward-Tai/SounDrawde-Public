// 安裝程式的純邏輯：安裝位置檢查、解除安裝只動自己的檔案、.NET 下載清單與雜湊核對。
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using SoundVault.Setup;
using Location = SoundVault.Setup.InstallLayout.Location;

namespace SoundVault.Tests;

internal static class SetupTests
{
    public static void Run(Action<string, bool, string?> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "sv-setup-test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Layout(root, check);
            DotNet(root, check).GetAwaiter().GetResult();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static string Put(string dir, string rel, string text = "x")
    {
        var f = Path.Combine(dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, text);
        return f;
    }

    private static void Manifest(string dir, params string[] files) =>
        Put(dir, "manifest.json", System.Text.Json.JsonSerializer.Serialize(files.Select(f => new { Path = f, Size = 1, Sha = "" })));

    private static void Layout(string root, Action<string, bool, string?> check)
    {
        void Is(string name, Location want, string dir, bool portable, string reg = "")
        {
            var got = InstallLayout.Check(dir, portable, reg);
            check("安裝位置：" + name, got == want, $"期望 {want}，實際 {got}");
        }

        var std = Path.Combine(root, "std");
        Put(std, "聲淵.exe");
        var port = Path.Combine(root, "port");
        Put(port, "聲淵.exe"); Put(port, "portable.txt");
        var other = Path.Combine(root, "other");
        Put(other, "我的檔案.txt");
        var empty = Directory.CreateDirectory(Path.Combine(root, "empty")).FullName;

        Is("不存在的資料夾可以裝", Location.Ok, Path.Combine(root, "none"), true);
        Is("空資料夾可以裝", Location.Ok, empty, false);
        Is("別人的檔案要先問", Location.NotEmpty, other, false);
        Is("標準版原地升級", Location.Ok, std, false, std + "\\");
        Is("可攜版不能蓋標準版", Location.IsStandard, std, true, std);
        Is("沒登記的標準版也不能蓋", Location.IsStandard, std, true);
        Is("可攜版原地升級", Location.Ok, port, true);
        Is("標準版不能蓋可攜版", Location.IsPortable, port, false);
        Directory.CreateDirectory(Path.Combine(std, "data"));
        Is("在設定裡轉成可攜的標準版仍可升級", Location.Ok, std, false, std);

        // 解除安裝：只刪清單裡的，data\、可攜標記、使用者檔案與資料夾外的路徑都不能動
        var app = Path.Combine(root, "app");
        foreach (var f in new[] { "聲淵.exe", @"lib\a.dll", @"lib\old.dll", @"data\store.json", "portable.txt", @"我的音效\a.wav", @"lib\使用者.txt" }) Put(app, f);
        var outside = Put(root, "outside.txt");
        Manifest(app, "聲淵.exe", "lib/a.dll", "lib/old.dll", "data/store.json", "portable.txt", "../outside.txt", outside);

        var del = InstallLayout.ProgramFiles(app).Select(f => Path.GetRelativePath(app, f)).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        check("解除安裝：只列出程式檔案",
            del.SequenceEqual(new[] { @"lib\a.dll", @"lib\old.dll", "manifest.json", "聲淵.exe" }), string.Join(" | ", del));

        var gone = InstallLayout.ObsoleteFiles(app, new[] { "聲淵.exe", @"lib\a.dll" }).Select(f => Path.GetRelativePath(app, f)).ToArray();
        check("升級：只移除上一版多出來的檔案", gone.SequenceEqual(new[] { @"lib\old.dll" }), string.Join(" | ", gone));

        // 從改名前（音匣）的版本升級：舊執行檔要移除，新的留下
        var renamed = Path.Combine(root, "renamed");
        foreach (var f in new[] { "音匣.exe", InstallLayout.OldUninstallerName, "SoundVault.App.dll", @"data\store.json" }) Put(renamed, f);
        Manifest(renamed, "音匣.exe", InstallLayout.OldUninstallerName, "SoundVault.App.dll");
        var oldExe = InstallLayout.ObsoleteFiles(renamed, new[] { InstallLayout.AppExeName, InstallLayout.UninstallerName, "SoundVault.App.dll" })
            .Select(f => Path.GetRelativePath(renamed, f)).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        check("改名升級：只移除舊執行檔與舊解除安裝程式",
            oldExe.SequenceEqual(new[] { InstallLayout.OldUninstallerName, "音匣.exe" }), string.Join(" | ", oldExe));
        Is("改名前的可攜版可原地升級", Location.Ok, renamed, true);

        var files = InstallLayout.ProgramFiles(app);
        foreach (var f in files) File.Delete(f);
        InstallLayout.RemoveEmptyFolders(app, files);
        check("解除安裝：使用者資料還在", File.Exists(Path.Combine(app, @"data\store.json")) && File.Exists(Path.Combine(app, @"我的音效\a.wav"))
            && File.Exists(Path.Combine(app, @"lib\使用者.txt")) && File.Exists(outside), null);

        // 沒有清單的舊版本：退回列出整個資料夾，但仍避開 data\
        var legacy = Path.Combine(root, "legacy");
        Put(legacy, "音匣.exe"); Put(legacy, @"data\index.db"); Put(legacy, @"lib\x\y.dll");
        var lf = InstallLayout.ProgramFiles(legacy);
        check("舊版本沒有清單：避開 data", lf.Count == 2 && !lf.Any(f => f.Contains(@"\data\")), string.Join(" | ", lf));
        foreach (var f in lf) File.Delete(f);
        InstallLayout.RemoveEmptyFolders(legacy, lf);
        check("清掉空的子資料夾、保留安裝資料夾", !Directory.Exists(Path.Combine(legacy, "lib")) && Directory.Exists(legacy), null);

        check("同名前綴的資料夾不算在裡面", InstallLayout.ResolveProgramFile(@"C:\App", @"..\App2\x.dll") is null, null);
        check("data 開頭的程式檔不誤擋", InstallLayout.ResolveProgramFile(@"C:\App", "database.dll") is not null, null);
    }

    private static string Releases(string version, string url, string hash) => $$$"""
        {"releases":[
          {"windowsdesktop":null},
          {"windowsdesktop":{"version":"10.0.99-rc.1","files":[]}},
          {"windowsdesktop":{"version":"{{{version}}}","files":[
            {"name":"windowsdesktop-runtime-win-x86.exe","url":"https://builds.dotnet.microsoft.com/x86.exe","hash":"00"},
            {"name":"windowsdesktop-runtime-win-x64.exe","url":"{{{url}}}","hash":"{{{hash}}}"}]}},
          {"windowsdesktop":{"version":"10.0.1","files":[]}}]}
        """;

    private static async Task DotNet(string root, Action<string, bool, string?> check)
    {
        var body = Encoding.UTF8.GetBytes(new string('n', 300_000));
        var hash = Convert.ToHexString(SHA512.HashData(body)).ToLowerInvariant();
        const string good = "https://builds.dotnet.microsoft.com/dotnet/rt.exe";

        var pkg = DotNetInstaller.Parse(Releases("10.0.16", good, hash));
        check(".NET 清單：略過空項與預覽版，選 x64", pkg.Version == "10.0.16" && pkg.Url.ToString() == good && pkg.Sha512 == hash, pkg.ToString());

        bool Rejects(string url, string h)
        {
            try { DotNetInstaller.Parse(Releases("10.0.16", url, h)); return false; }
            catch (InvalidDataException) { return true; }
        }
        check(".NET 清單：不是微軟網域就拒絕", Rejects("https://builds.dotnet.microsoft.com.evil.example/rt.exe", hash), null);
        check(".NET 清單：不是 https 就拒絕", Rejects("http://builds.dotnet.microsoft.com/rt.exe", hash), null);
        check(".NET 清單：雜湊長度不對就拒絕", Rejects(good, "abc"), null);

        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "rt.exe");
        double last = 0;
        using (var http = new HttpClient(new Fake(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) })))
            await DotNetInstaller.DownloadAsync(http, pkg.Url, file, p => last = p, CancellationToken.None);
        using (var fs = File.OpenRead(file)) check(".NET 下載：內容與雜湊相符", DotNetInstaller.HashMatches(fs, pkg.Sha512) && last == 1, $"進度={last}");

        using (var fs = new FileStream(file, FileMode.Append)) fs.WriteByte(1);
        using (var fs = File.OpenRead(file)) check(".NET 下載：檔案被改過就不通過", !DotNetInstaller.HashMatches(fs, pkg.Sha512), null);

        async Task<Exception?> Fails(HttpStatusCode code, CancellationToken ct)
        {
            using var http = new HttpClient(new Fake(_ => new HttpResponseMessage(code) { Content = new ByteArrayContent(body) }));
            try { await DotNetInstaller.DownloadAsync(http, pkg.Url, file, _ => { }, ct); return null; }
            catch (Exception ex) { return ex; }
        }
        check(".NET 下載：伺服器錯誤會回報", await Fails(HttpStatusCode.NotFound, default) is HttpRequestException, null);
        check(".NET 下載：取消不會變成連線錯誤", await Fails(HttpStatusCode.OK, new CancellationToken(true)) is OperationCanceledException, null);

        check(".NET 安裝：0／1638 成功", DotNetInstaller.IsSuccess(0, out var r1) && !r1 && DotNetInstaller.IsSuccess(1638, out _), null);
        check(".NET 安裝：3010 成功但要重開機", DotNetInstaller.IsSuccess(3010, out var r2) && r2, null);
        check(".NET 安裝：其他代碼算失敗", !DotNetInstaller.IsSuccess(1603, out _), null);
    }

    private sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(reply(request));
        }
    }
}
