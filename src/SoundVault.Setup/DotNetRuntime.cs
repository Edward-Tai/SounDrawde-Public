using System.IO;

namespace SoundVault.Setup;

/// <summary>
/// 检测目标机是否装了 .NET 10 **桌面**运行时（WPF 跑起来的前提）。
///
/// 不依赖 PATH、不调外部命令：直接看安装目录
/// `%ProgramFiles%\dotnet\shared\Microsoft.WindowsDesktop.App\&lt;版本&gt;`，
/// 主版本 ≥ 10 就算满足。声渊是 x64 程序，只认 x64 的运行时（32 位的装了也用不上）。
/// </summary>
internal static class DotNetRuntime
{
    private const int RequiredMajor = 10;

    public static bool IsDesktopRuntimeInstalled(out string detail)
    {
        // 測試用：SV_SETUP_DOTNET_ROOT 指到別的資料夾，就能模擬沒有 .NET 的電腦
        var custom = Environment.GetEnvironmentVariable("SV_SETUP_DOTNET_ROOT");
        var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
        if (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64)
            dotnet = Path.Combine(dotnet, "x64");      // ARM 版 Windows 的 x64 執行環境放在這裡

        var roots = new[] { string.IsNullOrWhiteSpace(custom) ? dotnet : custom };

        var seen = new List<string>();

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;

            var shared = Path.Combine(root, "shared", "Microsoft.WindowsDesktop.App");
            if (!Directory.Exists(shared)) continue;

            foreach (var dir in Directory.GetDirectories(shared))
            {
                var name = Path.GetFileName(dir);

                if (name.Length > 0 && Directory.EnumerateFiles(dir).Any())
                {
                    var major = int.TryParse(name.Split('.')[0], out var m) ? m : 0;
                    if (major >= RequiredMajor)
                    {
                        detail = "已安装 " + name;
                        return true;
                    }
                }

                seen.Add(name);
            }
        }

        detail = seen.Count == 0
            ? "未找到 Microsoft.WindowsDesktop.App（没装 .NET 桌面运行时）"
            : "已装的版本：" + string.Join(", ", seen);

        return false;
    }
}
