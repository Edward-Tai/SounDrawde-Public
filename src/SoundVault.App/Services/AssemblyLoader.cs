using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace SoundVault.App.Services;

/// <summary>
/// 让发布目录"分门别类"：依赖放进 <c>lib\</c>、原生放进 <c>runtime\</c>、
/// 语言卫星程序集放进 <c>lib\&lt;culture&gt;\</c>，根目录只留 4 个启动必需文件。
///
/// 为什么需要这个类：.NET 默认只在 exe 同级目录找 dll。
/// 移动之后必须自己挂解析器，否则一启动就 "Could not load file or assembly"。
///
/// 规则：
///  - 受管（.NET）依赖：<c>AssemblyLoadContext.Default.Resolving</c> 时按名字去 lib\ 找；
///  - 语言卫星（xxx.resources.dll）：先找 <c>lib\&lt;culture&gt;\</c>；
///  - 原生（e_sqlite3.dll 等）：开机就把 <c>runtime\</c> 加进 DLL 搜索路径，另挂 DllImport 解析器兜底。
/// </summary>
public static class AssemblyLoader
{
    private static bool _installed;

    public static void Install()
    {
        if (_installed) return;

        _installed = true;

        string root = AppContext.BaseDirectory;
        string libDir = Path.Combine(root, "lib");
        string nativeDir = Path.Combine(root, "runtime");

        // 原生库：把 runtime\ 放进默认搜索路径（SetDefaultDllDirectories + AddDllDirectory）
        try
        {
            if (Directory.Exists(nativeDir))
            {
                SetDefaultDllDirectories(0x00001000 /* LOAD_LIBRARY_SEARCH_DEFAULT_DIRS */);
                AddDllDirectory(nativeDir);
            }
        }
        catch
        {
            // 老系统没有这些 API，还有下面 DllImport 解析器兜底
        }

        NativeLibrary.SetDllImportResolver(typeof(AssemblyLoader).Assembly, (name, asm, path) =>
        {
            try
            {
                string candidate = Path.Combine(nativeDir, name + ".dll");

                if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle)) return handle;
            }
            catch
            {
                // 落到默认解析
            }

            return IntPtr.Zero;
        });

        // 受管依赖：按名字在 lib\ 与 lib\<culture>\ 里找
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            try
            {
                string[] probes =
                {
                    Path.Combine(libDir, name.Name + ".dll"),
                    Path.Combine(libDir, name.CultureName ?? "", name.Name + ".dll")
                };

                foreach (var p in probes)
                {
                    if (File.Exists(p)) return ctx.LoadFromAssemblyPath(p);
                }
            }
            catch
            {
                // 找不到就让运行时自己报错
            }

            return null;
        };
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDefaultDllDirectories(uint directoryFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AddDllDirectory(string newDirectory);
}
