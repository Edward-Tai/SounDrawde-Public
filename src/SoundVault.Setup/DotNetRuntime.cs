using System.IO;

namespace SoundVault.Setup;

/// <summary>
/// 检测目标机是否装了 .NET 10 **桌面**运行时（WPF 跑起来的前提）。
///
/// 不依赖 PATH、不调外部命令：直接看安装目录
/// `%ProgramFiles%\dotnet\shared\Microsoft.WindowsDesktop.App\&lt;版本&gt;`，
/// 主版本 ≥ 10 就算满足（也认 32 位 Program Files，照顾少数机器）。
/// </summary>
internal static class DotNetRuntime
{
    private const int RequiredMajor = 10;

    public static bool IsDesktopRuntimeInstalled(out string detail)
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };

        var seen = new List<string>();

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;

            var shared = Path.Combine(root, "dotnet", "shared", "Microsoft.WindowsDesktop.App");
            if (!Directory.Exists(shared)) continue;

            foreach (var dir in Directory.GetDirectories(shared))
            {
                var name = Path.GetFileName(dir);

                if (name.Length > 0 && name[0] != '0' && Directory.Exists(dir))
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
