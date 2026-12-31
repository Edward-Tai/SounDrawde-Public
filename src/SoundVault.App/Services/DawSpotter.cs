using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace SoundVault.App.Services;

public enum DawKind
{
    None = 0,
    Reaper = 1,
    Cubase = 2
}

public sealed record SpotConfig(
    string Target,
    int ReaperMode,
    string ReaperResourceDir,
    bool BringReaperToFront,
    string CubaseImportHotkey,
    bool CubaseAutoConfirmImportDialog,
    int CubaseMode = 0,
    string CubaseAddTrackHotkey = "",
    bool SingleFileIsMono = false,
    ushort[]? ReleaseTriggerVks = null);

public sealed record SpotResult(
    bool Ok,
    DawKind Target,
    string Message,
    bool NeedsReaperBridgeInstall = false,
    bool NeedsCubaseHotkeySetup = false,
    int InsertedCount = 0,
    bool CubaseInterrupted = false);

public sealed record HotkeySpec(
    bool Ctrl,
    bool Alt,
    bool Shift,
    ushort VirtualKey,
    string CanonicalName);

public sealed record ReaperBridgeStatus(
    bool Installed,
    bool Alive,
    string? ResourceDir,
    string? ScriptPath,
    bool ReaperRunning);

/// <summary>
/// 一鍵直投 DAW（Spotting）核心服務：
/// - REAPER：透過零外部依賴 Lua 橋接腳本直接背景插入編輯游標位置（支援可攜版與標準版），
///   單一 Undo 區塊、支援目前軌橫向接續（mode 0）與每檔新建軌垂直疊層（mode 1）。
/// - Cubase / Nuendo：自動從 Key Commands.xml 偵測「Import Audio File」快捷鍵，
///   透過 SendInput 觸發對話框並以 Win32 API 填入路徑送出（支援同資料夾批次匯入）。
/// </summary>
public static class DawSpotter
{
    public const string StartupBeginMarker = "-- === SoundVault Spot Bridge BEGIN ===";
    public const string StartupEndMarker = "-- === SoundVault Spot Bridge END ===";
    public const string RelativeListenerScript = "Scripts/SoundVault/sv_spot_listener.lua";

    private const string RequestFileName = "daw_spot_reaper.txt";
    private const string AckFileName = "daw_spot_reaper.ack";
    private const string AliveFileName = "daw_spot_reaper.alive";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    // ── 目錄與行程偵測 ─────────────────────────────────────

    public static string? DetectReaperResourceDir(string? customDir = null)
    {
        if (!string.IsNullOrWhiteSpace(customDir))
        {
            var trimmed = customDir.Trim();
            if (Directory.Exists(trimmed)) return trimmed;
        }

        string? runningDirWithoutIni = null;
        try
        {
            foreach (var p in Process.GetProcessesByName("reaper"))
            {
                using (p)
                {
                    try
                    {
                        var exe = p.MainModule?.FileName;
                        if (string.IsNullOrEmpty(exe)) continue;
                        var dir = Path.GetDirectoryName(exe);
                        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                        if (File.Exists(Path.Combine(dir, "reaper.ini")))
                            return dir;
                        runningDirWithoutIni ??= dir;
                    }
                    catch { }
                }
            }
        }
        catch { }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(appData))
        {
            var standard = Path.Combine(appData, "REAPER");
            if (Directory.Exists(standard)) return standard;
        }

        return runningDirWithoutIni;
    }

    private static bool HasVisibleTopWindow(uint targetPid)
    {
        bool found = false;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != targetPid) return true;
            found = true;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// 視窗有多像 Cubase / Nuendo 的專案視窗：3 = 標題就是專案視窗，2 = 主程式的其他文件視窗，
    /// 1 = 認不出來的獨立視窗，0 = 不可以對它送快捷鍵（Hub、MixConsole、Transport、外掛等附屬視窗）。
    /// </summary>
    internal static int RankCubaseWindow(string? title, bool owned)
    {
        string t = (title ?? "").Trim();
        if (t.Length == 0) return 0;
        if (Regex.IsMatch(t, @"^(Cubase|Nuendo)\b[^-]*\bProject\s+-\s", RegexOptions.IgnoreCase)) return 3;
        if (Regex.IsMatch(t, @"^(Steinberg|Cubase|Nuendo)\b.*\bHub$", RegexOptions.IgnoreCase) ||
            t.Contains("MixConsole", StringComparison.OrdinalIgnoreCase) ||
            t.Contains("Transport", StringComparison.OrdinalIgnoreCase))
            return 0;
        if (Regex.IsMatch(t, @"^(Cubase|Nuendo)\b.*\s-\s", RegexOptions.IgnoreCase)) return 2;
        return owned ? 0 : 1;
    }

    private static IntPtr FindCubaseProjectWindow(uint targetPid, out int rank)
    {
        IntPtr best = IntPtr.Zero;
        int bestRank = 0;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != targetPid) return true;
            int r = RankCubaseWindow(WindowTitle(hwnd), GetWindow(hwnd, GwOwner) != IntPtr.Zero);
            if (r > bestRank) { best = hwnd; bestRank = r; }     // 同分時取最上層（最近使用）的那個
            return bestRank < 3;
        }, IntPtr.Zero);
        rank = bestRank;
        return best;
    }

    public static Process? FindRunningReaperProcess()
    {
        try
        {
            var list = Process.GetProcessesByName("reaper");
            Process? chosen = null;
            foreach (var p in list)
            {
                bool visible = false;
                try
                {
                    var main = p.MainWindowHandle;
                    visible = (main != IntPtr.Zero && IsWindowVisible(main)) || HasVisibleTopWindow((uint)p.Id);
                }
                catch { }

                if (!visible)
                {
                    p.Dispose();
                    continue;
                }

                if (chosen is null)
                    chosen = p;
                else
                    p.Dispose();
            }
            return chosen;
        }
        catch
        {
            return null;
        }
    }

    public static Process? FindRunningCubaseProcess()
    {
        try
        {
            Process? chosen = null;
            foreach (var p in Process.GetProcesses())
            {
                string name;
                try { name = p.ProcessName; }
                catch { p.Dispose(); continue; }

                bool isCubaseOrNuendo =
                    (name.StartsWith("Cubase", StringComparison.OrdinalIgnoreCase) &&
                     !name.Contains("Manager", StringComparison.OrdinalIgnoreCase) &&
                     !name.Contains("Crash", StringComparison.OrdinalIgnoreCase) &&
                     !name.Contains("Install", StringComparison.OrdinalIgnoreCase) &&
                     !name.Contains("Hub", StringComparison.OrdinalIgnoreCase)) ||
                    (name.StartsWith("Nuendo", StringComparison.OrdinalIgnoreCase) &&
                     !name.Contains("Manager", StringComparison.OrdinalIgnoreCase) &&
                     !name.Contains("Crash", StringComparison.OrdinalIgnoreCase));

                if (!isCubaseOrNuendo) { p.Dispose(); continue; }

                bool visible = false;
                try
                {
                    var main = p.MainWindowHandle;
                    visible = (main != IntPtr.Zero && IsWindowVisible(main)) ||
                              HasVisibleTopWindow((uint)p.Id);
                }
                catch { }

                if (!visible) { p.Dispose(); continue; }

                if (chosen is null)
                    chosen = p;
                else
                    p.Dispose();
            }
            return chosen;
        }
        catch
        {
            return null;
        }
    }

    public static ReaperBridgeStatus GetReaperBridgeStatus(string? customResourceDir = null, string? ipcDir = null)
    {
        var dir = DetectReaperResourceDir(customResourceDir);
        string? scriptPath = null;
        bool installed = false;
        if (!string.IsNullOrEmpty(dir))
        {
            scriptPath = Path.Combine(dir, RelativeListenerScript.Replace('/', Path.DirectorySeparatorChar));
            installed = File.Exists(scriptPath);
        }

        bool running;
        using (var rp = FindRunningReaperProcess())
        {
            running = rp is not null;
        }

        bool alive = false;
        try
        {
            var alivePath = Path.Combine(ipcDir ?? AppPaths.DataDir, AliveFileName);
            if (running && File.Exists(alivePath))
            {
                var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(alivePath);
                alive = age >= TimeSpan.FromSeconds(-5) && age <= TimeSpan.FromSeconds(10);
            }
        }
        catch { }

        return new ReaperBridgeStatus(installed, alive, dir, scriptPath, running);
    }

    public static DawKind ResolveTarget(string? targetPref, string? customReaperDir = null, string? ipcDir = null)
    {
        var pref = (targetPref ?? "auto").Trim().ToLowerInvariant();
        if (pref == "reaper") return DawKind.Reaper;
        if (pref == "cubase") return DawKind.Cubase;

        using var rp = FindRunningReaperProcess();
        using var cp = FindRunningCubaseProcess();

        if (rp is not null && cp is null) return DawKind.Reaper;
        if (cp is not null && rp is null) return DawKind.Cubase;
        if (rp is null && cp is null) return DawKind.None;

        // 兩套都開著時，依桌面視窗 Z-order（最近操作的那一套在前面）自動決定
        uint reaperPid = (uint)rp!.Id;
        uint cubasePid = (uint)cp!.Id;
        DawKind topMost = DawKind.None;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == reaperPid)
            {
                topMost = DawKind.Reaper;
                return false;
            }
            if (pid == cubasePid)
            {
                topMost = DawKind.Cubase;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        if (topMost != DawKind.None) return topMost;
        var rs = GetReaperBridgeStatus(customReaperDir, ipcDir);
        return rs.Alive ? DawKind.Reaper : DawKind.Cubase;
    }

    // ── REAPER Lua 橋接腳本生成與安全安裝／移除 ─────────────

    private static string IpcDirLine(string ipcDir) =>
        $"local IPC_DIR = \"{ipcDir.Replace('\\', '/').TrimEnd('/').Replace("\"", "\\\"")}\"";

    /// <summary>資料夾搬移後，已安裝的橋接腳本還指向舊位置時改寫成新的。指向別處（例如可攜版）的不動。</summary>
    public static bool RetargetReaperBridge(string? resourceDir, string oldIpcDir, string newIpcDir)
    {
        if (string.IsNullOrWhiteSpace(resourceDir)) return false;
        try
        {
            string listenerPath = Path.Combine(resourceDir, RelativeListenerScript.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(listenerPath)) return false;
            if (!File.ReadAllText(listenerPath, Utf8NoBom).Contains(IpcDirLine(oldIpcDir), StringComparison.OrdinalIgnoreCase)) return false;

            File.WriteAllText(listenerPath, BuildReaperListenerLua(newIpcDir), Utf8NoBom);
            Log.Info("DAW", $"REAPER 橋接腳本已改用新的資料夾（REAPER 開著時需重新啟動）：{newIpcDir}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("DAW", "更新 REAPER 橋接腳本失敗", ex);
            return false;
        }
    }

    public static string BuildReaperListenerLua(string ipcDir)
    {
        var sb = new StringBuilder();
        sb.AppendLine("-- @description SounDrawde (聲淵) 一鍵直投游標軌背景監聽腳本");
        sb.AppendLine("-- 由 SounDrawde 自動產生；無請求時每 80ms 輕量檢查一次，幾乎不占 CPU。");
        sb.AppendLine();
        sb.AppendLine(IpcDirLine(ipcDir));
        sb.AppendLine($"local REQ_PATH = IPC_DIR .. \"/{RequestFileName}\"");
        sb.AppendLine($"local ACK_PATH = IPC_DIR .. \"/{AckFileName}\"");
        sb.AppendLine($"local ALIVE_PATH = IPC_DIR .. \"/{AliveFileName}\"");
        sb.AppendLine("local POLL_SEC = 0.08");
        sb.AppendLine("local HEARTBEAT_SEC = 2.0");
        sb.AppendLine();
        sb.AppendLine("local instance_id = tostring(reaper.time_precise())");
        sb.AppendLine("reaper.SetExtState(\"SOUNDVAULT_SPOT\", \"instance\", instance_id, false)");
        sb.AppendLine();
        sb.AppendLine("local last_poll = 0");
        sb.AppendLine("local last_hb = 0");
        sb.AppendLine();
        sb.AppendLine("local function write_file_atomic(target, content)");
        sb.AppendLine("  local tmp = target .. \".tmp\"");
        sb.AppendLine("  local f = io.open(tmp, \"wb\")");
        sb.AppendLine("  if not f then return false end");
        sb.AppendLine("  f:write(content)");
        sb.AppendLine("  f:close()");
        sb.AppendLine("  os.remove(target)");
        sb.AppendLine("  local ok = os.rename(tmp, target)");
        sb.AppendLine("  if not ok then");
        sb.AppendLine("    local f2 = io.open(target, \"wb\")");
        sb.AppendLine("    if f2 then f2:write(content); f2:close(); os.remove(tmp); return true end");
        sb.AppendLine("    return false");
        sb.AppendLine("  end");
        sb.AppendLine("  return true");
        sb.AppendLine("end");
        sb.AppendLine();
        sb.AppendLine("local function write_heartbeat()");
        sb.AppendLine("  write_file_atomic(ALIVE_PATH, tostring(os.time()) .. \"\\n\" .. reaper.GetResourcePath())");
        sb.AppendLine("end");
        sb.AppendLine();
        sb.AppendLine("local function process_request()");
        sb.AppendLine("  local f = io.open(REQ_PATH, \"rb\")");
        sb.AppendLine("  if not f then return end");
        sb.AppendLine("  local raw = f:read(\"*a\") or \"\"");
        sb.AppendLine("  f:close()");
        sb.AppendLine("  os.remove(REQ_PATH)");
        sb.AppendLine();
        sb.AppendLine("  raw = raw:gsub(\"\\r\\n\", \"\\n\"):gsub(\"\\r\", \"\\n\")");
        sb.AppendLine("  local lines = {}");
        sb.AppendLine("  for line in (raw .. \"\\n\"):gmatch(\"([^\\n]*)\\n\") do");
        sb.AppendLine("    lines[#lines + 1] = line");
        sb.AppendLine("  end");
        sb.AppendLine("  if #lines < 4 then return end");
        sb.AppendLine();
        sb.AppendLine("  local seq = lines[1] or \"\"");
        sb.AppendLine("  local mode = tonumber(lines[2] or \"0\") or 0");
        sb.AppendLine("  if mode ~= 0 and mode ~= 1 then mode = 0 end");
        sb.AppendLine();
        sb.AppendLine("  local paths = {}");
        sb.AppendLine("  for i = 4, #lines do");
        sb.AppendLine("    local p = lines[i]");
        sb.AppendLine("    if p and p ~= \"\" then paths[#paths + 1] = p end");
        sb.AppendLine("  end");
        sb.AppendLine("  if #paths == 0 then");
        sb.AppendLine("    write_file_atomic(ACK_PATH, seq .. \"|0|empty\")");
        sb.AppendLine("    return");
        sb.AppendLine("  end");
        sb.AppendLine();
        sb.AppendLine("  local inserted = 0");
        sb.AppendLine("  reaper.Undo_BeginBlock()");
        sb.AppendLine("  local start_pos = reaper.GetCursorPosition()");
        sb.AppendLine("  for i = 1, #paths do");
        sb.AppendLine("    if mode == 1 then");
        sb.AppendLine("      reaper.SetEditCurPos(start_pos, false, false)");
        sb.AppendLine("    end");
        sb.AppendLine("    local ret = reaper.InsertMedia(paths[i], mode)");
        sb.AppendLine("    if ret and ret > 0 then inserted = inserted + 1 end");
        sb.AppendLine("  end");
        sb.AppendLine("  reaper.Undo_EndBlock(\"SounDrawde Spot\", -1)");
        sb.AppendLine("  reaper.UpdateArrange()");
        sb.AppendLine("  write_file_atomic(ACK_PATH, seq .. \"|\" .. tostring(inserted) .. \"|ok\")");
        sb.AppendLine("end");
        sb.AppendLine();
        sb.AppendLine("local function loop()");
        sb.AppendLine("  if reaper.GetExtState(\"SOUNDVAULT_SPOT\", \"instance\") ~= instance_id then return end");
        sb.AppendLine("  if reaper.GetExtState(\"SOUNDVAULT_SPOT\", \"disabled\") == \"1\" then return end");
        sb.AppendLine("  local now = reaper.time_precise()");
        sb.AppendLine("  if now - last_hb >= HEARTBEAT_SEC then");
        sb.AppendLine("    last_hb = now");
        sb.AppendLine("    pcall(write_heartbeat)");
        sb.AppendLine("  end");
        sb.AppendLine("  if now - last_poll >= POLL_SEC then");
        sb.AppendLine("    last_poll = now");
        sb.AppendLine("    pcall(process_request)");
        sb.AppendLine("  end");
        sb.AppendLine("  reaper.defer(loop)");
        sb.AppendLine("end");
        sb.AppendLine();
        sb.AppendLine("pcall(write_heartbeat)");
        sb.AppendLine("reaper.defer(loop)");
        return sb.ToString();
    }

    private static string BuildStartupBlock(string relativeScriptPath)
    {
        string normalized = relativeScriptPath.Replace('\\', '/').TrimStart('/');
        var sb = new StringBuilder();
        sb.AppendLine(StartupBeginMarker);
        sb.AppendLine("if reaper.GetExtState(\"SOUNDVAULT_SPOT\", \"disabled\") ~= \"1\" then");
        sb.AppendLine("  reaper.defer(function()");
        sb.AppendLine($"    local sv_script = reaper.GetResourcePath():gsub(\"\\\\\", \"/\") .. \"/{normalized}\"");
        sb.AppendLine("    local sv_f = io.open(sv_script, \"rb\")");
        sb.AppendLine("    if sv_f then");
        sb.AppendLine("      sv_f:close()");
        sb.AppendLine("      local ok, err = pcall(dofile, sv_script)");
        sb.AppendLine("      if not ok then reaper.ShowConsoleMsg(\"[SounDrawde] Spot bridge load error: \" .. tostring(err) .. \"\\n\") end");
        sb.AppendLine("    end");
        sb.AppendLine("  end)");
        sb.AppendLine("end");
        sb.Append(StartupEndMarker);
        return sb.ToString();
    }

    public static string MergeStartupLua(string existingContent, string relativeScriptPath = RelativeListenerScript)
    {
        string normalizedExisting = (existingContent ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
        string block = BuildStartupBlock(relativeScriptPath);

        int beginIdx = normalizedExisting.IndexOf(StartupBeginMarker, StringComparison.Ordinal);
        int endIdx = beginIdx >= 0 ? normalizedExisting.IndexOf(StartupEndMarker, beginIdx, StringComparison.Ordinal) : -1;

        if (beginIdx >= 0 && endIdx >= 0)
        {
            int afterEnd = endIdx + StartupEndMarker.Length;
            return normalizedExisting[..beginIdx] + block + normalizedExisting[afterEnd..];
        }

        string trimmedEnd = normalizedExisting.TrimEnd('\n');
        if (string.IsNullOrEmpty(trimmedEnd))
            return block + "\n";
        return trimmedEnd + "\n\n" + block + "\n";
    }

    public static string RemoveStartupLuaBlock(string existingContent)
    {
        string normalized = (existingContent ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
        int beginIdx = normalized.IndexOf(StartupBeginMarker, StringComparison.Ordinal);
        if (beginIdx < 0) return normalized;

        int endIdx = normalized.IndexOf(StartupEndMarker, beginIdx, StringComparison.Ordinal);
        if (endIdx < 0) return normalized;

        int afterEnd = endIdx + StartupEndMarker.Length;
        string before = normalized[..beginIdx].TrimEnd('\n');
        string after = normalized[afterEnd..].TrimStart('\n');

        if (string.IsNullOrEmpty(before)) return after;
        if (string.IsNullOrEmpty(after)) return before + "\n";
        return before + "\n\n" + after;
    }

    public static (bool Ok, string Message) InstallReaperBridge(string resourceDir, string? ipcDir = null)
    {
        if (string.IsNullOrWhiteSpace(resourceDir))
            return (false, "找不到 REAPER 资源目录，请先开启 REAPER 或于设置页手动指定。");

        try
        {
            string scriptsDir = Path.Combine(resourceDir, "Scripts");
            string svDir = Path.Combine(scriptsDir, "SoundVault");
            Directory.CreateDirectory(svDir);

            string targetIpcDir = ipcDir ?? AppPaths.DataDir;
            Directory.CreateDirectory(targetIpcDir);

            string listenerPath = Path.Combine(svDir, "sv_spot_listener.lua");
            string listenerLua = BuildReaperListenerLua(targetIpcDir);
            File.WriteAllText(listenerPath, listenerLua, Utf8NoBom);

            string startupPath = Path.Combine(scriptsDir, "__startup.lua");
            string existing = File.Exists(startupPath) ? File.ReadAllText(startupPath, Utf8NoBom) : "";
            string merged = MergeStartupLua(existing, RelativeListenerScript);
            File.WriteAllText(startupPath, merged, Utf8NoBom);

            Log.Info("DAW", $"已安装 REAPER 桥接脚本：{listenerPath}");
            return (true, $"已安装 REAPER 桥接脚本至 {listenerPath}，并安全挂载至 __startup.lua。请在 REAPER 重启一次，或在 Actions 执行 sv_spot_listener.lua 即可启用。");
        }
        catch (Exception ex)
        {
            Log.Warn("DAW", "安装 REAPER 桥接脚本失败", ex);
            return (false, "安装 REAPER 桥接脚本失败：" + ex.Message);
        }
    }

    public static (bool Ok, string Message) UninstallReaperBridge(string resourceDir)
    {
        if (string.IsNullOrWhiteSpace(resourceDir))
            return (false, "找不到 REAPER 资源目录。");

        try
        {
            string scriptsDir = Path.Combine(resourceDir, "Scripts");
            string listenerPath = Path.Combine(scriptsDir, "SoundVault", "sv_spot_listener.lua");
            if (File.Exists(listenerPath)) File.Delete(listenerPath);

            string startupPath = Path.Combine(scriptsDir, "__startup.lua");
            if (File.Exists(startupPath))
            {
                string existing = File.ReadAllText(startupPath, Utf8NoBom);
                string cleaned = RemoveStartupLuaBlock(existing);
                File.WriteAllText(startupPath, cleaned, Utf8NoBom);
            }

            Log.Info("DAW", $"已移除 REAPER 桥接脚本：{listenerPath}");
            return (true, "已移除 SounDrawde 的 REAPER 桥接脚本与 __startup.lua 启动区块（未影响你原本的其他脚本）。");
        }
        catch (Exception ex)
        {
            Log.Warn("DAW", "移除 REAPER 桥接脚本失败", ex);
            return (false, "移除 REAPER 桥接脚本失败：" + ex.Message);
        }
    }

    public static string SerializeReaperRequest(string seq, int mode, bool bringFront, IReadOnlyList<string> paths)
    {
        var sb = new StringBuilder();
        sb.Append(seq).Append('\n');
        sb.Append(mode == 1 ? '1' : '0').Append('\n');
        sb.Append(bringFront ? '1' : '0').Append('\n');
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            sb.Append(p.Replace('\r', ' ').Replace('\n', ' ')).Append('\n');
        }
        return sb.ToString();
    }

    public static async Task<SpotResult> SpotToReaperAsync(
        IReadOnlyList<string> paths,
        SpotConfig cfg,
        string? ipcDir = null,
        CancellationToken ct = default)
    {
        if (paths.Count == 0)
            return new SpotResult(false, DawKind.Reaper, "没有可投递的音频文件");

        string dir = ipcDir ?? AppPaths.DataDir;
        var status = GetReaperBridgeStatus(cfg.ReaperResourceDir, dir);

        if (!status.Installed)
            return new SpotResult(false, DawKind.Reaper, "尚未安装 REAPER 桥接脚本", NeedsReaperBridgeInstall: true);

        if (!status.ReaperRunning)
            return new SpotResult(false, DawKind.Reaper, "REAPER 尚未运行，请先打开 REAPER");

        if (!status.Alive)
            return new SpotResult(false, DawKind.Reaper,
                "REAPER 桥接脚本尚未启动：请在 REAPER 重启一次，或在 Actions 执行 Scripts/SoundVault/sv_spot_listener.lua");

        Directory.CreateDirectory(dir);
        string seq = $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Environment.TickCount64}";
        string reqPath = Path.Combine(dir, RequestFileName);
        string tmpPath = reqPath + ".tmp";
        string ackPath = Path.Combine(dir, AckFileName);

        try
        {
            File.WriteAllText(tmpPath, SerializeReaperRequest(seq, cfg.ReaperMode, cfg.BringReaperToFront, paths), Utf8NoBom);
            File.Move(tmpPath, reqPath, overwrite: true);
        }
        catch (Exception ex)
        {
            return new SpotResult(false, DawKind.Reaper, "写入 REAPER 直投请求失败：" + ex.Message);
        }

        // 輪詢回執（最長 1800ms）
        var deadline = DateTime.UtcNow.AddMilliseconds(1800);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            try
            {
                if (File.Exists(ackPath))
                {
                    string raw = File.ReadAllText(ackPath, Utf8NoBom).Trim();
                    var parts = raw.Split('|');
                    if (parts.Length >= 3 && string.Equals(parts[0], seq, StringComparison.Ordinal))
                    {
                        int inserted = int.TryParse(parts[1], out var n) ? n : 0;
                        if (cfg.BringReaperToFront)
                        {
                            using var rp = FindRunningReaperProcess();
                            if (rp is not null && rp.MainWindowHandle != IntPtr.Zero)
                                BringWindowToFront(rp.MainWindowHandle);
                        }
                        if (inserted > 0)
                            return new SpotResult(true, DawKind.Reaper, $"已直投 REAPER（{inserted} 个）", InsertedCount: inserted);
                        return new SpotResult(false, DawKind.Reaper, "REAPER 已收到请求，但未成功插入任何媒体（请确认格式或路径）");
                    }
                }
            }
            catch { }

            await Task.Delay(40, ct).ConfigureAwait(false);
        }

        return new SpotResult(false, DawKind.Reaper,
            "REAPER 桥接脚本未及时回应（可能 REAPER 正卡在对话框中，或需重启一次 REAPER）");
    }

    // ── Cubase / Nuendo Key Commands.xml 解析與熱鍵標準化 ───

    public static string? ParseCubaseCommandHotkeyFromXml(string xmlContent, string commandName, string? categoryName = null)
    {
        if (string.IsNullOrWhiteSpace(xmlContent) || string.IsNullOrWhiteSpace(commandName)) return null;
        try
        {
            var doc = XDocument.Parse(xmlContent);
            IEnumerable<XElement> scopeItems;

            if (!string.IsNullOrWhiteSpace(categoryName))
            {
                var catList = new List<XElement>();
                foreach (var cat in doc.Descendants("item"))
                {
                    var catName = cat.Elements("string")
                        .FirstOrDefault(el => string.Equals((string?)el.Attribute("name"), "Name", StringComparison.OrdinalIgnoreCase))
                        ?.Attribute("value")?.Value;
                    if (!string.Equals(catName, categoryName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var cmdList = cat.Elements("list")
                        .FirstOrDefault(el => string.Equals((string?)el.Attribute("name"), "Commands", StringComparison.OrdinalIgnoreCase));
                    if (cmdList is not null)
                        catList.AddRange(cmdList.Elements("item"));
                }
                scopeItems = catList;
            }
            else
            {
                scopeItems = doc.Descendants("item");
            }

            foreach (var item in scopeItems)
            {
                var nameAttr = item.Elements("string")
                    .FirstOrDefault(el => string.Equals((string?)el.Attribute("name"), "Name", StringComparison.OrdinalIgnoreCase))
                    ?.Attribute("value")?.Value;

                if (!string.Equals(nameAttr, commandName, StringComparison.OrdinalIgnoreCase))
                    continue;

                var singleKey = item.Elements("string")
                    .FirstOrDefault(el => string.Equals((string?)el.Attribute("name"), "Key", StringComparison.OrdinalIgnoreCase))
                    ?.Attribute("value")?.Value;

                if (!string.IsNullOrWhiteSpace(singleKey) && TryParseHotkey(singleKey, out var specSingle))
                    return specSingle.CanonicalName;

                var keyList = item.Elements("list")
                    .FirstOrDefault(el => string.Equals((string?)el.Attribute("name"), "Key", StringComparison.OrdinalIgnoreCase));
                if (keyList is not null)
                {
                    foreach (var kItem in keyList.Elements("item"))
                    {
                        var val = (string?)kItem.Attribute("value");
                        if (!string.IsNullOrWhiteSpace(val) && TryParseHotkey(val, out var specList))
                            return specList.CanonicalName;
                    }
                }

                return null;
            }
        }
        catch { }

        return null;
    }

    public static string? ParseCubaseImportHotkeyFromXml(string xmlContent) =>
        ParseCubaseCommandHotkeyFromXml(xmlContent, "Import Audio File");

    public static string? ParseCubaseAddAudioTrackHotkeyFromXml(string xmlContent, bool preferMono = false)
    {
        if (preferMono)
        {
            var mono = ParseCubaseCommandHotkeyFromXml(xmlContent, "Audio Mono", "AddTrack");
            if (!string.IsNullOrEmpty(mono)) return mono;
        }
        return ParseCubaseCommandHotkeyFromXml(xmlContent, "Audio", "AddTrack");
    }

    private static List<string> EnumerateSteinbergConfigDirs(string? steinbergAppDataRoot = null)
    {
        string root = steinbergAppDataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Steinberg");

        var candidates = new List<string>();
        if (!Directory.Exists(root)) return candidates;

        try
        {
            using var running = FindRunningCubaseProcess();
            if (running is not null)
            {
                var m = Regex.Match(running.ProcessName, @"^(Cubase|Nuendo)\s*(\d+)", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    string exactDir = Path.Combine(root, $"{m.Groups[1].Value} {m.Groups[2].Value}_64");
                    if (Directory.Exists(exactDir)) candidates.Add(exactDir);
                }
            }
        }
        catch { }

        try
        {
            var dirs = Directory.GetDirectories(root)
                .Where(d =>
                {
                    var name = Path.GetFileName(d);
                    return name.StartsWith("Cubase", StringComparison.OrdinalIgnoreCase) ||
                           name.StartsWith("Nuendo", StringComparison.OrdinalIgnoreCase);
                })
                .OrderByDescending(ExtractVersionNumber)
                .ThenByDescending(d => d, StringComparer.OrdinalIgnoreCase);

            foreach (var d in dirs)
            {
                if (!candidates.Contains(d, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(d);
            }
        }
        catch { }

        return candidates;
    }

    public static string? DetectCubaseImportHotkey(string? steinbergAppDataRoot = null)
    {
        foreach (var dir in EnumerateSteinbergConfigDirs(steinbergAppDataRoot))
        {
            var xmlPath = Path.Combine(dir, "Key Commands.xml");
            if (!File.Exists(xmlPath)) continue;
            try
            {
                var hk = ParseCubaseImportHotkeyFromXml(File.ReadAllText(xmlPath));
                if (!string.IsNullOrEmpty(hk)) return hk;
            }
            catch { }
        }
        return null;
    }

    public static string? DetectCubaseAddAudioTrackHotkey(bool preferMono = false, string? steinbergAppDataRoot = null)
    {
        foreach (var dir in EnumerateSteinbergConfigDirs(steinbergAppDataRoot))
        {
            var xmlPath = Path.Combine(dir, "Key Commands.xml");
            if (!File.Exists(xmlPath)) continue;
            try
            {
                var hk = ParseCubaseAddAudioTrackHotkeyFromXml(File.ReadAllText(xmlPath), preferMono);
                if (!string.IsNullOrEmpty(hk)) return hk;
            }
            catch { }
        }
        return null;
    }

    private static int ExtractVersionNumber(string path)
    {
        var m = Regex.Match(Path.GetFileName(path), @"(\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var v) ? v : 0;
    }

    public static bool TryParseHotkey(string? text, out HotkeySpec spec)
    {
        spec = new HotkeySpec(false, false, false, 0, "");
        if (string.IsNullOrWhiteSpace(text)) return false;

        var tokens = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return false;

        bool ctrl = false, alt = false, shift = false;
        string? keyToken = null;

        foreach (var raw in tokens)
        {
            var t = raw.Trim();
            if (t.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("Control", StringComparison.OrdinalIgnoreCase))
                ctrl = true;
            else if (t.Equals("Alt", StringComparison.OrdinalIgnoreCase) ||
                     t.Equals("Option", StringComparison.OrdinalIgnoreCase))
                alt = true;
            else if (t.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                shift = true;
            else if (keyToken is null)
                keyToken = t;
            else
                return false;
        }

        if (string.IsNullOrEmpty(keyToken)) return false;
        if (!TryMapVirtualKey(keyToken, out ushort vk, out string canonicalKey))
            return false;

        var parts = new List<string>(4);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        parts.Add(canonicalKey);

        spec = new HotkeySpec(ctrl, alt, shift, vk, string.Join("+", parts));
        return true;
    }

    private static bool TryMapVirtualKey(string token, out ushort vk, out string canonical)
    {
        vk = 0;
        canonical = "";

        if (token.Length == 1)
        {
            char c = char.ToUpperInvariant(token[0]);
            if (c is >= 'A' and <= 'Z')
            {
                vk = c;
                canonical = c.ToString();
                return true;
            }
            if (c is >= '0' and <= '9')
            {
                vk = c;
                canonical = c.ToString();
                return true;
            }
        }

        if (token.Length >= 2 && (token[0] == 'F' || token[0] == 'f') &&
            int.TryParse(token[1..], out int fn) && fn >= 1 && fn <= 24)
        {
            vk = (ushort)(0x70 + fn - 1);
            canonical = $"F{fn}";
            return true;
        }

        switch (token.ToUpperInvariant())
        {
            case "INSERT": case "INS": vk = 0x2D; canonical = "Insert"; return true;
            case "DELETE": case "DEL": vk = 0x2E; canonical = "Delete"; return true;
            case "HOME": vk = 0x24; canonical = "Home"; return true;
            case "END": vk = 0x23; canonical = "End"; return true;
            case "PAGEUP": case "PGUP": vk = 0x21; canonical = "PageUp"; return true;
            case "PAGEDOWN": case "PGDN": vk = 0x22; canonical = "PageDown"; return true;
            case "SPACE": vk = 0x20; canonical = "Space"; return true;
            case "ENTER": case "RETURN": vk = 0x0D; canonical = "Enter"; return true;
            case "TAB": vk = 0x09; canonical = "Tab"; return true;
            default: return false;
        }
    }

    // ── Cubase / Nuendo Win32 對話框自動化直投 ──────────────

    public static async Task<SpotResult> SpotToCubaseAsync(
        IReadOnlyList<string> paths,
        SpotConfig cfg,
        CancellationToken ct = default)
    {
        if (paths.Count == 0)
            return new SpotResult(false, DawKind.Cubase, "没有可投递的音频文件");

        using var proc = FindRunningCubaseProcess();
        if (proc is null)
            return new SpotResult(false, DawKind.Cubase, "Cubase / Nuendo 尚未运行，请先打开工程");

        string? hotkeyStr = !string.IsNullOrWhiteSpace(cfg.CubaseImportHotkey)
            ? cfg.CubaseImportHotkey.Trim()
            : DetectCubaseImportHotkey();

        if (!TryParseHotkey(hotkeyStr, out var hk))
        {
            return new SpotResult(false, DawKind.Cubase,
                "尚未检测到 Cubase「Import Audio File」快捷键，请在 Cubase 的 Edit → Key Commands → File → Import Audio File 绑定一组快捷键（如 Ctrl+Shift+I），再到声渊设置页填写或点击「自动检测」。",
                NeedsCubaseHotkeySetup: true);
        }

        uint targetPid = (uint)proc.Id;
        var existingFiles = paths.Where(File.Exists).ToList();
        if (existingFiles.Count == 0)
            return new SpotResult(false, DawKind.Cubase, "找不到要投递的音频文件");

        IntPtr cubaseMainHwnd = FindCubaseProjectWindow(targetPid, out int rank);
        if (cubaseMainHwnd == IntPtr.Zero)
            return CubaseStopped("找不到專案視窗", "找不到 Cubase 工程窗口，请先打开工程再试一次。");
        if (!await WaitCubaseReadyAsync(cubaseMainHwnd, targetPid, 1000, ct).ConfigureAwait(false))
            return CubaseStopped($"專案視窗無法就緒 rank={rank}", CubaseNotReadyText);

        var (imeOff, restoreInput) = await SuspendImeAsync(cubaseMainHwnd).ConfigureAwait(false);
        try
        {
            if (!imeOff)
                return CubaseStopped("無法切到英文鍵盤", "无法将 Cubase 暂时切换到英文键盘，中文输入法会拦截快捷键。请手动切换后再试一次。");
            return await DriveCubaseAsync(targetPid, cubaseMainHwnd, hk, existingFiles, cfg, ct).ConfigureAwait(false);
        }
        finally
        {
            if (restoreInput is not null)
            {
                // 切換請求會比還在佇列裡的按鍵先處理，稍等讓最後一個按鍵先被收走
                await Task.Delay(150, CancellationToken.None).ConfigureAwait(false);
                await restoreInput().ConfigureAwait(false);
            }
        }
    }

    private const string CubaseNotReadyText = "无法切换到 Cubase 工程窗口。请关闭 Cubase 中打开的对话框，再试一次。";

    private static SpotResult CubaseStopped(string stage, string message, int inserted = 0)
    {
        Log.Warn("DAW", "直投 Cubase 中止：" + stage);
        return new SpotResult(false, DawKind.Cubase, message, InsertedCount: inserted, CubaseInterrupted: true);
    }

    /// <summary>實際操作 Cubase：呼叫前專案視窗須已在前景、輸入法已停用。</summary>
    private static async Task<SpotResult> DriveCubaseAsync(
        uint targetPid, IntPtr cubaseMainHwnd, HotkeySpec hk, List<string> existingFiles, SpotConfig cfg, CancellationToken ct)
    {
        // 單檔且選擇「每檔新建音軌」：先自動觸發 AddTrack → Audio（或 Audio Mono），再匯入
        if (cfg.CubaseMode == 1 && existingFiles.Count == 1)
        {
            string? addHkStr = !string.IsNullOrWhiteSpace(cfg.CubaseAddTrackHotkey)
                ? cfg.CubaseAddTrackHotkey.Trim()
                : DetectCubaseAddAudioTrackHotkey(preferMono: cfg.SingleFileIsMono);

            if (!TryParseHotkey(addHkStr, out var addHk))
            {
                return new SpotResult(false, DawKind.Cubase,
                    "Cubase「每档新建音轨」模式需要先在 Cubase 的 Edit → Key Commands → AddTrack → Audio 绑定快捷键（如 Ctrl+Shift+T），再到声渊设置页填写或点「自动检测」（也可在右键菜单切回「当前选中轨」）。",
                    NeedsCubaseHotkeySetup: true);
            }

            // 切到前景後才記錄視窗，切換時才浮出來的視窗不會被當成新對話框
            await Task.Delay(120, ct).ConfigureAwait(false);
            var beforeWins = SnapshotVisibleTopWindows(targetPid);
            if (!SendHotkey(addHk, cfg.ReleaseTriggerVks))
                return CubaseStopped("新增音軌快捷鍵未送出", CubaseKeysBlockedText);

            IntPtr addDlg = await WaitForNewVisibleWindowAsync(targetPid, beforeWins, 1500, ct).ConfigureAwait(false);
            if (addDlg == IntPtr.Zero)
            {
                LogCubaseWindows("未出現新增音軌對話框", cubaseMainHwnd, targetPid);
                return new SpotResult(false, DawKind.Cubase,
                    $"已发送快捷键 {addHk.CanonicalName}，但未检测到 Cubase「Add Track」弹窗。请确认该快捷键在 Cubase 中绑定为「AddTrack → Audio」。",
                    NeedsCubaseHotkeySetup: true);
            }

            await Task.Delay(80, ct).ConfigureAwait(false);
            if (GetForegroundWindow() != addDlg)
                return CubaseStopped("新增音軌對話框失去焦點", "Cubase「Add Track」对话框没有取得焦点，已停止操作。请检查 Cubase 窗口。");
            SendSingleKey(0x0D); // Enter 確認新增音軌
            bool addClosed = await WaitForDialogCloseAsync(addDlg, 2000, ct).ConfigureAwait(false);
            if (!addClosed)
            {
                return new SpotResult(false, DawKind.Cubase,
                    "Cubase「Add Track」对话框超时未关闭，请检查 Cubase 窗口。");
            }
        }

        var groups = existingFiles
            .GroupBy(p => Path.GetDirectoryName(p) ?? "", StringComparer.OrdinalIgnoreCase)
            .ToList();

        int totalInserted = 0;
        foreach (var grp in groups)
        {
            ct.ThrowIfCancellationRequested();
            string dir = grp.Key;
            var fileNames = grp.Select(Path.GetFileName).OfType<string>().Where(n => n.Length > 0).ToList();
            if (fileNames.Count == 0) continue;

            // 同資料夾多檔若字串太長（> 2000），拆成多批送出
            var batches = new List<List<string>>();
            var cur = new List<string>();
            int curLen = 0;
            foreach (var fn in fileNames)
            {
                int addLen = fn.Length + 3;
                if (cur.Count > 0 && curLen + addLen > 2000)
                {
                    batches.Add(cur);
                    cur = new List<string>();
                    curLen = 0;
                }
                cur.Add(fn);
                curLen += addLen;
            }
            if (cur.Count > 0) batches.Add(cur);

            foreach (var batch in batches)
            {
                var (dlgHwnd, stopped) = await OpenImportDialogAsync(targetPid, cubaseMainHwnd, hk, cfg, totalInserted, ct).ConfigureAwait(false);
                if (stopped is not null) return stopped;
                if (dlgHwnd == IntPtr.Zero)
                {
                    LogCubaseWindows("未出現匯入對話框", cubaseMainHwnd, targetPid);
                    // 快捷鍵和 Cubase 的設定一致時，不要誤導使用者去改設定
                    if (string.Equals(DetectCubaseImportHotkey(), hk.CanonicalName, StringComparison.OrdinalIgnoreCase))
                        return CubaseStopped("匯入快捷鍵沒有反應", CubaseImportIgnoredText, totalInserted);
                    return new SpotResult(false, DawKind.Cubase,
                        $"已发送快捷键 {hk.CanonicalName}，但未检测到 Cubase 导入文件对话框。请确认该快捷键在 Cubase 中绑定为「File → Import Audio File」。",
                        NeedsCubaseHotkeySetup: true,
                        InsertedCount: totalInserted);
                }

                IntPtr editHwnd = FindFileNameEdit(dlgHwnd);
                if (editHwnd == IntPtr.Zero)
                    return new SpotResult(false, DawKind.Cubase, "找到了文件对话框，但无法定位文件名输入框。", InsertedCount: totalInserted);

                if (batch.Count == 1)
                {
                    string full = Path.Combine(dir, batch[0]);
                    SendMessageText(editHwnd, WmSetText, IntPtr.Zero, full);
                    await Task.Delay(50, ct).ConfigureAwait(false);
                    PostMessage(dlgHwnd, WmCommand, (IntPtr)IdOk, IntPtr.Zero);
                }
                else
                {
                    // 先切到目標目錄，再填入多檔引號列表
                    SendMessageText(editHwnd, WmSetText, IntPtr.Zero, dir);
                    await Task.Delay(40, ct).ConfigureAwait(false);
                    PostMessage(dlgHwnd, WmCommand, (IntPtr)IdOk, IntPtr.Zero);
                    await Task.Delay(180, ct).ConfigureAwait(false);

                    editHwnd = FindFileNameEdit(dlgHwnd);
                    if (editHwnd == IntPtr.Zero)
                        return new SpotResult(false, DawKind.Cubase, "切换目录后无法重新定位文件名输入框。", InsertedCount: totalInserted);

                    string quoted = string.Join(" ", batch.Select(n => $"\"{n}\""));
                    SendMessageText(editHwnd, WmSetText, IntPtr.Zero, quoted);
                    await Task.Delay(50, ct).ConfigureAwait(false);
                    PostMessage(dlgHwnd, WmCommand, (IntPtr)IdOk, IntPtr.Zero);
                }

                bool closed = await WaitForDialogCloseAsync(dlgHwnd, 2500, ct).ConfigureAwait(false);
                if (!closed)
                {
                    return new SpotResult(false, DawKind.Cubase,
                        "Cubase 文件选择对话框超时未关闭，请检查 Cubase 窗口。",
                        InsertedCount: totalInserted);
                }
                totalInserted += batch.Count;

                if (cfg.CubaseAutoConfirmImportDialog)
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    IntPtr optHwnd = FindImportOptionsWindow(targetPid);
                    if (optHwnd != IntPtr.Zero)
                    {
                        BringWindowToFront(optHwnd);
                        await Task.Delay(60, ct).ConfigureAwait(false);
                        SendSingleKey(0x0D); // Enter
                    }
                }
            }
        }

        return new SpotResult(true, DawKind.Cubase, $"已直投 Cubase（{totalInserted} 个）", InsertedCount: totalInserted);
    }

    // ── 統一分派入口 ───────────────────────────────────────

    public static Task<SpotResult> SpotAsync(
        IReadOnlyList<string> paths,
        SpotConfig cfg,
        string? ipcDir = null,
        CancellationToken ct = default)
    {
        var target = ResolveTarget(cfg.Target, cfg.ReaperResourceDir, ipcDir);
        return target switch
        {
            DawKind.Reaper => SpotToReaperAsync(paths, cfg, ipcDir, ct),
            DawKind.Cubase => SpotToCubaseAsync(paths, cfg, ct),
            _ => Task.FromResult(new SpotResult(false, DawKind.None, "未检测到正在运行的 REAPER 或 Cubase / Nuendo"))
        };
    }

    // ── Win32 P/Invoke ─────────────────────────────────────

    private const int SwRestore = 9;
    private const uint GwOwner = 4;
    private const uint WmInputLangChangeRequest = 0x0050;
    private const string UsEnglishLayout = "00000409";
    private const uint KlfNoTellShell = 0x0080;
    private const uint WmSetText = 0x000C;
    private const uint WmCommand = 0x0111;
    private const int IdOk = 1;
    private const int DlgFileNameEditId = 1148;

    private const uint InputKeyboard = 1;
    private const uint KeyEventFKeyUp = 0x0002;
    private const ushort VkControl = 0x11;
    private const ushort VkMenu = 0x12;
    private const ushort VkShift = 0x10;
    private const ushort VkF = 0x46;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint threadId);

    [DllImport("user32.dll")]
    private static extern int GetKeyboardLayoutList(int count, IntPtr[]? list);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadKeyboardLayout(string id, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnloadKeyboardLayout(IntPtr hkl);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDlgItem(IntPtr hDlg, int nIDDlgItem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessageText(IntPtr hWnd, uint msg, IntPtr wParam, string lParam);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint threadId, ref GUITHREADINFO info);

    private const uint SmtoAbortIfHung = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public int left, top, right, bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    /// <summary>
    /// 送出匯入快捷鍵並等檔案對話框出現。剛新增音軌時 Cubase 還在忙，按鍵可能沒被處理，
    /// 所以先等它閒下來、按住組合鍵直到有反應，仍沒反應就重試。
    /// </summary>
    private static async Task<(IntPtr Dialog, SpotResult? Stopped)> OpenImportDialogAsync(
        uint targetPid, IntPtr mainHwnd, HotkeySpec hk, SpotConfig cfg, int inserted, CancellationToken ct)
    {
        const int attempts = 3;
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            long busyMs = await WaitCubaseIdleAsync(mainHwnd, 5000, ct).ConfigureAwait(false);
            if (attempt > 1)
            {
                // 上一次的按鍵可能只是比較晚生效，已經開啟就不可再按
                IntPtr late = await WaitForOpenFileDialogAsync(targetPid, 100, ct).ConfigureAwait(false);
                if (late != IntPtr.Zero) return (late, null);
            }
            if (!await WaitCubaseReadyAsync(mainHwnd, targetPid, 2000, ct).ConfigureAwait(false))
                return (IntPtr.Zero, CubaseStopped("匯入前專案視窗無法就緒", CubaseNotReadyText, inserted));
            await Task.Delay(160, ct).ConfigureAwait(false);

            var (press, release) = BuildHotkeySequence(hk, cfg.ReleaseTriggerVks);
            IntPtr dlg;
            try
            {
                if (!SendKeys(press))
                    return (IntPtr.Zero, CubaseStopped("匯入快捷鍵未送出", CubaseKeysBlockedText, inserted));
                dlg = await WaitForOpenFileDialogAsync(targetPid, 600, ct).ConfigureAwait(false);
            }
            finally
            {
                SendKeys(release); // 無論如何都要放開，避免 Ctrl／Shift 卡住
            }
            if (dlg == IntPtr.Zero)
                dlg = await WaitForOpenFileDialogAsync(targetPid, attempt < attempts ? 1200 : 2900, ct).ConfigureAwait(false);

            if (attempt > 1 || busyMs > 500 || dlg == IntPtr.Zero)
                Log.Info("DAW", $"直投 Cubase：匯入快捷鍵第 {attempt} 次 成功={dlg != IntPtr.Zero} 等待閒置={busyMs}ms 焦點={FocusClass(mainHwnd)}");
            if (dlg != IntPtr.Zero) return (dlg, null);
        }
        return (IntPtr.Zero, null);
    }

    /// <summary>等 Cubase 連續幾次都立刻回應（不再忙著建軌），回傳等了多久；逾時也會返回。</summary>
    private static async Task<long> WaitCubaseIdleAsync(IntPtr hwnd, int timeoutMs, CancellationToken ct)
    {
        var total = Stopwatch.StartNew();
        int quick = 0;
        while (quick < 4 && total.ElapsedMilliseconds < timeoutMs)
        {
            bool ok = await Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                return SendMessageTimeout(hwnd, 0, IntPtr.Zero, IntPtr.Zero, SmtoAbortIfHung, 300, out _) != IntPtr.Zero &&
                       sw.ElapsedMilliseconds < 60;
            }, ct).ConfigureAwait(false);
            quick = ok ? quick + 1 : 0;
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        return total.ElapsedMilliseconds;
    }

    private static string FocusClass(IntPtr hwnd)
    {
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        uint tid = GetWindowThreadProcessId(hwnd, out _);
        return GetGUIThreadInfo(tid, ref info) && info.hwndFocus != IntPtr.Zero ? WindowClass(info.hwndFocus) : "無";
    }

    private static INPUT MakeKeyInput(ushort vk, bool keyUp) => new()
    {
        type = InputKeyboard,
        u = new INPUTUNION
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                dwFlags = keyUp ? KeyEventFKeyUp : 0
            }
        }
    };

    /// <summary>
    /// 把快捷鍵拆成「按下」與「放開」兩段。按下前先放開觸發直投時可能還按著的實際快捷鍵
    /// （未指定時退回 F）與修飾鍵；放開的順序與按下相反。
    /// </summary>
    internal static (List<(ushort Vk, bool Up)> Press, List<(ushort Vk, bool Up)> Release) BuildHotkeySequence(
        HotkeySpec hk, ushort[]? releaseVks)
    {
        var press = new List<(ushort Vk, bool Up)>(16);
        if (releaseVks is { Length: > 0 }) press.AddRange(releaseVks.Where(vk => vk != 0).Select(vk => (vk, true)));
        else press.Add((VkF, true));
        press.Add((VkControl, true));
        press.Add((VkMenu, true));
        press.Add((VkShift, true));

        var held = new List<ushort>(4);
        if (hk.Ctrl) held.Add(VkControl);
        if (hk.Alt) held.Add(VkMenu);
        if (hk.Shift) held.Add(VkShift);
        held.Add(hk.VirtualKey);
        press.AddRange(held.Select(vk => (vk, false)));
        return (press, held.AsEnumerable().Reverse().Select(vk => (vk, true)).ToList());
    }

    private static bool SendKeys(List<(ushort Vk, bool Up)> keys)
    {
        var inputs = keys.Select(k => MakeKeyInput(k.Vk, k.Up)).ToArray();
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) == inputs.Length;
    }

    private static bool SendHotkey(HotkeySpec hk, ushort[]? releaseVks = null)
    {
        var (press, release) = BuildHotkeySequence(hk, releaseVks);
        press.AddRange(release);
        return SendKeys(press);
    }

    private static void SendSingleKey(ushort vk)
    {
        var inputs = new[] { MakeKeyInput(vk, false), MakeKeyInput(vk, true) };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void BringWindowToFront(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
            SetForegroundWindow(hwnd);
        }
        catch { }
    }

    private const string CubaseImportIgnoredText = "Cubase 没有响应导入快捷键，音频还没有导入。请点一下 Cubase 工程窗口，再试一次。";
    private const string CubaseKeysBlockedText = "Windows 阻止了送往 Cubase 的按键。如果 Cubase 以管理员身份运行，请改用一般方式启动。";

    private static string WindowTitle(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string WindowClass(IntPtr hwnd)
    {
        var sb = new StringBuilder(64);
        GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    /// <summary>等 Cubase 能接收快捷鍵：專案視窗在前景且沒有被對話框擋住。</summary>
    private static async Task<bool> WaitCubaseReadyAsync(IntPtr hwnd, uint targetPid, int timeoutMs, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            bool enabled = IsWindowEnabled(hwnd);
            if (enabled && GetForegroundWindow() == hwnd) return true;
            if (DateTime.UtcNow >= deadline)
            {
                // 對話框關閉後焦點可能回到 MixConsole，Cubase 在那裡也接受快捷鍵
                IntPtr fg = GetForegroundWindow();
                GetWindowThreadProcessId(fg, out uint pid);
                bool mixer = enabled && pid == targetPid && IsWindowEnabled(fg) &&
                             WindowTitle(fg).Contains("MixConsole", StringComparison.OrdinalIgnoreCase);
                if (!mixer) LogCubaseWindows("等待就緒逾時", hwnd, targetPid);
                return mixer;
            }
            if (enabled) BringWindowToFront(hwnd);
            await Task.Delay(60, ct).ConfigureAwait(false);
        }
    }

    /// <summary>只記錄視窗類別與狀態，不記錄標題（標題含專案名稱）。</summary>
    private static void LogCubaseWindows(string stage, IntPtr mainHwnd, uint targetPid)
    {
        IntPtr fg = GetForegroundWindow();
        uint mainThread = GetWindowThreadProcessId(mainHwnd, out _);
        GetWindowThreadProcessId(fg, out uint fgPid);
        string front = fg == mainHwnd ? "專案" : fgPid == targetPid ? WindowClass(fg) : "其他程式";
        Log.Warn("DAW", $"直投 Cubase：{stage} 前景={front} 專案可操作={IsWindowEnabled(mainHwnd)} 鍵盤={GetKeyboardLayout(mainThread).ToInt64() & 0xFFFFFFFF:X8}");
    }

    /// <summary>中、日、韓鍵盤帶輸入法，會攔截單一字母快捷鍵。</summary>
    internal static bool IsImeLayout(long hkl) => (hkl & 0x3FF) is 0x04 or 0x11 or 0x12;

    /// <summary>從已安裝的鍵盤裡挑英文鍵盤；沒有時為 0。</summary>
    internal static long PickPlainLayout(IEnumerable<long> layouts) =>
        layouts.FirstOrDefault(l => (l & 0x3FF) == 0x09);

    /// <summary>
    /// 暫時把目標視窗切到英文鍵盤；沒有安裝時臨時載入一個，還原後卸載。
    /// 只關閉輸入法不夠：鍵盤仍是注音時，Cubase 新增音軌後會不理會匯入快捷鍵。
    /// 回傳是否已停用，以及還原動作（不需還原時為 null）。
    /// </summary>
    private static async Task<(bool Ok, Func<Task>? Restore)> SuspendImeAsync(IntPtr hwnd)
    {
        uint tid = GetWindowThreadProcessId(hwnd, out _);
        IntPtr original = GetKeyboardLayout(tid);
        if (!IsImeLayout(original.ToInt64())) return (true, null);

        var list = new IntPtr[Math.Max(GetKeyboardLayoutList(0, null), 1)];
        int n = GetKeyboardLayoutList(list.Length, list);
        IntPtr plain = (IntPtr)PickPlainLayout(list.Take(n).Select(h => h.ToInt64()));
        bool temporary = plain == IntPtr.Zero;
        if (temporary) plain = LoadKeyboardLayout(UsEnglishLayout, KlfNoTellShell);
        if (plain == IntPtr.Zero) return (false, null);

        async Task Restore()
        {
            bool restored = await SwitchLayoutAsync(hwnd, tid, original).ConfigureAwait(false);
            if (temporary) UnloadKeyboardLayout(plain);
            if (!restored) Log.Warn("DAW", "直投 Cubase：輸入法未能還原");
        }

        if (await SwitchLayoutAsync(hwnd, tid, plain).ConfigureAwait(false))
        {
            Log.Info("DAW", $"直投 Cubase：已暫時切到英文鍵盤 臨時載入={temporary}");
            return (true, Restore);
        }
        await Restore().ConfigureAwait(false);
        return (false, null);
    }

    private static async Task<bool> SwitchLayoutAsync(IntPtr hwnd, uint threadId, IntPtr layout)
    {
        PostMessage(hwnd, WmInputLangChangeRequest, IntPtr.Zero, layout);
        for (int i = 0; i < 25; i++)
        {
            if (GetKeyboardLayout(threadId) == layout) return true;
            await Task.Delay(40).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>輸入法組字窗與工具提示會短暫出現在 Cubase 程序裡，不可當成對話框。</summary>
    internal static bool IsTransientWindowClass(string cls) =>
        cls.Equals("IME", StringComparison.OrdinalIgnoreCase) ||
        cls.StartsWith("MSCTF", StringComparison.OrdinalIgnoreCase) ||
        cls.StartsWith("Cicero", StringComparison.OrdinalIgnoreCase) ||
        cls.StartsWith("tooltips_class", StringComparison.OrdinalIgnoreCase) ||
        cls.Equals("SysShadow", StringComparison.OrdinalIgnoreCase);

    private static async Task<IntPtr> WaitForOpenFileDialogAsync(uint targetPid, int timeoutMs, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid != targetPid) return true;

                var cls = new StringBuilder(64);
                GetClassName(hwnd, cls, cls.Capacity);
                if (cls.ToString() != "#32770") return true;

                if (FindFileNameEdit(hwnd) != IntPtr.Zero)
                {
                    found = hwnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (found != IntPtr.Zero) return found;
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        return IntPtr.Zero;
    }

    private static IntPtr FindFileNameEdit(IntPtr dlgHwnd)
    {
        IntPtr comboEx = FindWindowEx(dlgHwnd, IntPtr.Zero, "ComboBoxEx32", null);
        if (comboEx != IntPtr.Zero)
        {
            IntPtr combo = FindWindowEx(comboEx, IntPtr.Zero, "ComboBox", null);
            if (combo != IntPtr.Zero)
            {
                IntPtr edit = FindWindowEx(combo, IntPtr.Zero, "Edit", null);
                if (edit != IntPtr.Zero) return edit;
            }
        }

        IntPtr byId = GetDlgItem(dlgHwnd, DlgFileNameEditId);
        if (byId != IntPtr.Zero)
        {
            IntPtr innerCombo = FindWindowEx(byId, IntPtr.Zero, "ComboBox", null);
            if (innerCombo != IntPtr.Zero)
            {
                IntPtr edit = FindWindowEx(innerCombo, IntPtr.Zero, "Edit", null);
                if (edit != IntPtr.Zero) return edit;
            }
            IntPtr directEdit = FindWindowEx(byId, IntPtr.Zero, "Edit", null);
            if (directEdit != IntPtr.Zero) return directEdit;
            return byId;
        }

        return IntPtr.Zero;
    }

    private static IntPtr FindImportOptionsWindow(uint targetPid)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != targetPid) return true;

            var sb = new StringBuilder(128);
            GetWindowText(hwnd, sb, sb.Capacity);
            string title = sb.ToString();
            if (title.Contains("Import Options", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("导入选项", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("匯入選項", StringComparison.OrdinalIgnoreCase))
            {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static HashSet<IntPtr> SnapshotVisibleTopWindows(uint targetPid)
    {
        var set = new HashSet<IntPtr>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == targetPid) set.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return set;
    }

    private static async Task<IntPtr> WaitForNewVisibleWindowAsync(uint targetPid, HashSet<IntPtr> beforeWins, int timeoutMs, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid != targetPid) return true;
                if (!beforeWins.Contains(hwnd) && !IsTransientWindowClass(WindowClass(hwnd)))
                {
                    found = hwnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            // 對話框要真的取得焦點才算數，之後才會對它按 Enter
            if (found != IntPtr.Zero)
            {
                if (GetForegroundWindow() == found) return found;
                BringWindowToFront(found);
            }
            await Task.Delay(40, ct).ConfigureAwait(false);
        }
        return IntPtr.Zero;
    }

    private static async Task<bool> WaitForDialogCloseAsync(IntPtr dlgHwnd, int timeoutMs, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (!IsWindow(dlgHwnd) || !IsWindowVisible(dlgHwnd)) return true;
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        return !IsWindow(dlgHwnd) || !IsWindowVisible(dlgHwnd);
    }
}
