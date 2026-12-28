using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoundVault.App.Audio;
using SoundVault.App.Audio.Effects;
using SoundVault.App.Dialogs;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>
/// 一鍵直投 DAW（Spotting）：
/// - 快捷鍵 F（無修飾鍵）取代原收藏熱鍵；
/// - 有有效 I/O 波形選區（且單選）時投切片（可選套用匯出效果鏈，不做自動去靜音）；
/// - 無選區時投整檔（支援多選，自動尊重匯出效果鏈與自動去頭尾靜音設定）。
/// </summary>
public partial class MainWindow
{
    private bool _spotting;
    private long _spotPillLastProbeMs;
    private int _spotPillProbing;
    private ReaperBridgeStatus? _cachedReaperStatus;
    private bool _cachedCubaseRunning;
    private string? _cachedCubaseHk;
    private const long SpotPillCacheTtlMs = 2500;

    private ushort[] GetSpotTriggerVirtualKeys()
    {
        var list = new List<ushort>(2);
        var strokes = _shortcuts.GetStrokes(ShortcutActionId.SpotToDaw);
        if (strokes is not null)
        {
            foreach (var st in strokes)
            {
                int vk = KeyInterop.VirtualKeyFromKey(st.Key);
                if (vk > 0 && vk <= ushort.MaxValue && !list.Contains((ushort)vk))
                    list.Add((ushort)vk);
            }
        }
        return list.ToArray();
    }

    private static string BuildFxCacheFileName(string sourcePath, string fxSig)
    {
        long mtimeTicks = 0;
        long sizeBytes = 0;
        try
        {
            var fi = new FileInfo(sourcePath);
            if (fi.Exists)
            {
                mtimeTicks = fi.LastWriteTimeUtc.Ticks;
                sizeBytes = fi.Length;
            }
        }
        catch { }

        string norm = sourcePath.ToLowerInvariant();
        string raw = $"{norm}|{mtimeTicks}|{sizeBytes}|{fxSig}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        string srcHash = Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant();
        return SanitizeKey($"{Path.GetFileNameWithoutExtension(sourcePath)}_{fxSig}_{srcHash}.wav");
    }

    private SpotConfig BuildSpotConfig(bool singleFileIsMono = false) => new(
        Target: string.IsNullOrWhiteSpace(_store.SpotTarget) ? "auto" : _store.SpotTarget,
        ReaperMode: _store.ReaperSpotMode == 1 ? 1 : 0,
        ReaperResourceDir: _store.ReaperResourceDir ?? "",
        BringReaperToFront: _store.SpotBringReaperToFront,
        CubaseImportHotkey: _store.CubaseImportHotkey ?? "",
        CubaseAutoConfirmImportDialog: _store.CubaseAutoConfirmImportDialog,
        CubaseMode: _store.CubaseSpotMode == 1 ? 1 : 0,
        CubaseAddTrackHotkey: _store.CubaseAddTrackHotkey ?? "",
        SingleFileIsMono: singleFileIsMono,
        ReleaseTriggerVks: GetSpotTriggerVirtualKeys());

    private sealed record SpotPrepSnapshot(
        bool IsSlice,
        string? SliceSourcePath,
        string? SliceDisplayName,
        double SliceInMs,
        double SliceOutMs,
        string[] RawPaths,
        bool ApplyExportChain,
        bool AutoTrimSilence,
        double AutoTrimThresholdDb,
        Dictionary<string, string> FxChainJsonByPath);

    private SpotPrepSnapshot? CaptureSpotSnapshot()
    {
        bool applyChain = _store.DragAppliesExportChain;
        bool autoTrim = _store.AutoTrimSilence;
        double trimDb = _store.AutoTrimThresholdDb;

        // 單選且有有效 I/O 波形選區 → 投切片
        if (HasSliceSelection(out var sliceItem, out var inMs, out var outMs) &&
            sliceItem is not null &&
            (_selected.Count <= 1 || (_selected.Count == 1 && ReferenceEquals(_selected.First(), sliceItem))))
        {
            if (string.IsNullOrWhiteSpace(sliceItem.FilePath) || !File.Exists(sliceItem.FilePath))
                return null;

            var fxMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (applyChain && _store.FxChains.TryGetValue(sliceItem.FilePath, out var fxJson) && !string.IsNullOrWhiteSpace(fxJson))
                fxMap[sliceItem.FilePath] = fxJson;

            return new SpotPrepSnapshot(
                IsSlice: true,
                SliceSourcePath: sliceItem.FilePath,
                SliceDisplayName: sliceItem.DisplayName,
                SliceInMs: inMs,
                SliceOutMs: outMs,
                RawPaths: new[] { sliceItem.FilePath },
                ApplyExportChain: applyChain,
                AutoTrimSilence: false,
                AutoTrimThresholdDb: trimDb,
                FxChainJsonByPath: fxMap);
        }

        // 無選區或多選 → 投整檔
        var items = _selected.Count > 0
            ? _selected.ToList()
            : (_detailItem is not null ? new List<AssetItem> { _detailItem } : new List<AssetItem>());
        var paths = items
            .Select(a => a.FilePath)
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (paths.Length == 0) return null;

        var chainMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (applyChain)
        {
            foreach (var p in paths)
            {
                if (_store.FxChains.TryGetValue(p, out var json) && !string.IsNullOrWhiteSpace(json))
                    chainMap[p] = json;
            }
        }

        return new SpotPrepSnapshot(
            IsSlice: false,
            SliceSourcePath: null,
            SliceDisplayName: null,
            SliceInMs: 0,
            SliceOutMs: 0,
            RawPaths: paths,
            ApplyExportChain: applyChain,
            AutoTrimSilence: autoTrim,
            AutoTrimThresholdDb: trimDb,
            FxChainJsonByPath: chainMap);
    }

    private static (string[] Paths, int FxRendered, int TrimmedCount, string? Error) PrepareSpotFilesOnWorker(SpotPrepSnapshot snap)
    {
        var cacheDir = Path.Combine(AppPaths.DataDir, "cache", "drag");

        if (snap.IsSlice && !string.IsNullOrEmpty(snap.SliceSourcePath))
        {
            try
            {
                string slicePath = SliceRenderer.Render(
                    snap.SliceSourcePath,
                    snap.SliceInMs,
                    snap.SliceOutMs,
                    targetPath: null,
                    displayName: snap.SliceDisplayName);

                int fxCount = 0;
                if (snap.ApplyExportChain && snap.FxChainJsonByPath.TryGetValue(snap.SliceSourcePath, out var json))
                {
                    try
                    {
                        var payload = JsonSerializer.Deserialize<FxChainPayload>(json);
                        if (payload?.Export is not null)
                        {
                            var chain = EffectChain.FromRecipe(payload.Export);
                            if (chain.Items.Count > 0)
                            {
                                var sig = chain.Signature(48000);
                                var outPath = Path.Combine(cacheDir, BuildFxCacheFileName(slicePath, sig));
                                if (!File.Exists(outPath))
                                {
                                    Directory.CreateDirectory(cacheDir);
                                    FxRenderer.RenderToFile(slicePath, chain, outPath);
                                }
                                slicePath = outPath;
                                fxCount = 1;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Services.Log.Warn("DAW", "切片效果链渲染失败，改用原切片：" + slicePath, ex);
                    }
                }

                return (new[] { slicePath }, fxCount, 0, null);
            }
            catch (Exception ex)
            {
                return (Array.Empty<string>(), 0, 0, SliceRenderer.LastError.Length > 0 ? SliceRenderer.LastError : ex.Message);
            }
        }

        var result = new List<string>(snap.RawPaths.Length);
        int rendered = 0;
        int trimmedCount = 0;

        foreach (var path in snap.RawPaths)
        {
            string workPath = path;

            if (snap.ApplyExportChain && snap.FxChainJsonByPath.TryGetValue(path, out var json))
            {
                try
                {
                    var payload = JsonSerializer.Deserialize<FxChainPayload>(json);
                    if (payload?.Export is not null)
                    {
                        var chain = EffectChain.FromRecipe(payload.Export);
                        if (chain.Items.Count > 0)
                        {
                            var sig = chain.Signature(48000);
                            var outPath = Path.Combine(cacheDir, BuildFxCacheFileName(path, sig));
                            if (!File.Exists(outPath))
                            {
                                Directory.CreateDirectory(cacheDir);
                                FxRenderer.RenderToFile(path, chain, outPath);
                            }
                            workPath = outPath;
                            rendered++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Services.Log.Warn("DAW", "直投效果链渲染失败，改用原文件：" + path, ex);
                }
            }

            if (snap.AutoTrimSilence)
            {
                try
                {
                    var (trimPath, trimmed) = SilenceTrimmer.TrimToCacheIfNeeded(
                        workPath,
                        cacheDir,
                        snap.AutoTrimThresholdDb,
                        displayName: Path.GetFileNameWithoutExtension(path));
                    if (trimmed)
                    {
                        workPath = trimPath;
                        trimmedCount++;
                    }
                }
                catch (Exception ex)
                {
                    Services.Log.Warn("DAW", "直投自动去静音失败，改用未裁切文件：" + workPath, ex);
                }
            }

            result.Add(workPath);
        }

        return (result.ToArray(), rendered, trimmedCount, null);
    }

    private async Task SpotSelectionToDawAsync()
    {
        if (_spotting) return;

        var snap = CaptureSpotSnapshot();
        if (snap is null)
        {
            ShowToast("请先选中要直投的音效");
            return;
        }

        _spotting = true;
        try
        {
            bool singleMono = snap.RawPaths.Length == 1 &&
                              ((_selected.Count == 1 && _selected.First().Channels == 1) ||
                               (_selected.Count == 0 && _detailItem?.Channels == 1));
            var cfg = BuildSpotConfig(singleMono);
            var (files, fxRendered, trimmedCount, prepErr) = await Task.Run(() => PrepareSpotFilesOnWorker(snap));
            if (prepErr is not null || files.Length == 0)
            {
                ShowToast(prepErr ?? "没有可投递的音频文件");
                return;
            }

            if (fxRendered > 0)
                FxStatus($"直投：{fxRendered} 个已套用导出效果链");

            var res = await DawSpotter.SpotAsync(files, cfg);

            if (res.NeedsReaperBridgeInstall)
            {
                PromptInstallReaperBridge();
                return;
            }

            if (res.NeedsCubaseHotkeySetup || res.CubaseInterrupted)
            {
                try
                {
                    var sc = new StringCollection();
                    sc.AddRange(files);
                    Clipboard.SetFileDropList(sc);
                }
                catch { }

                MessageDialog.Show(
                    this,
                    res.CubaseInterrupted ? Services.Lang.T("直投 Cubase 没有完成") : "需要设置 Cubase 快捷键",
                    Services.Lang.T(res.Message) + "\n\n" + Services.Lang.T("（已先将准备好的音频文件复制到剪贴板作为备用。）"));
                return;
            }

            if (res.Ok)
            {
                var targetName = res.Target == DawKind.Reaper
                    ? (cfg.ReaperMode == 1 ? "REAPER（新建轨）" : "REAPER（当前轨）")
                    : (cfg.CubaseMode == 1 && files.Length == 1 ? "Cubase（新建轨）" : "Cubase（当前轨）");
                var tags = new List<string>();
                if (snap.IsSlice) tags.Add("选区切片");
                if (fxRendered > 0) tags.Add("带效果");
                if (trimmedCount > 0) tags.Add("已去静音");
                string suffix = tags.Count > 0 ? $"（{string.Join(" · ", tags)}）" : "";
                string what = files.Length == 1 ? Path.GetFileName(files[0]) : $"{files.Length} 个音档";
                ShowToast($"已直投 {targetName}{suffix}：{what}");
                Services.Log.Action("spot", res.Target.ToString().ToLowerInvariant(), files[0],
                    $"count={files.Length} slice={snap.IsSlice} fx={fxRendered} trim={trimmedCount}");
            }
            else
            {
                ShowToast(res.Message);
            }
        }
        catch (Exception ex)
        {
            CrashLog("一键直投 DAW 失败：" + ex);
            ShowToast("直投失败：" + ex.Message);
        }
        finally
        {
            _spotting = false;
            UpdateSpotDawPillUi(force: true);
        }
    }

    private void PromptInstallReaperBridge()
    {
        var dir = DawSpotter.DetectReaperResourceDir(_store.ReaperResourceDir);
        if (string.IsNullOrEmpty(dir))
        {
            MessageDialog.Show(
                this,
                "未找到 REAPER 目录",
                "请先打开 REAPER（便携版或标准版皆可），或在「设置 → 导出与命名 → 一键直投 DAW」中确认 REAPER 资源目录。");
            return;
        }

        string body =
            $"即将把轻量的 SounDrawde 监听脚本安装到以下 REAPER 目录：\n\n" +
            $"• {Path.Combine(dir, "Scripts", "SoundVault", "sv_spot_listener.lua")}\n" +
            $"• 安全追加标记区块至 {Path.Combine(dir, "Scripts", "__startup.lua")}\n\n" +
            $"不会覆盖或删除你原有的任何 REAPER 脚本，随时可在右键菜单或设置页一键移除。是否继续？";

        if (!MessageDialog.Confirm(this, "安装 REAPER 桥接脚本", body, yesText: "安装", noText: "取消"))
            return;

        var (ok, msg) = DawSpotter.InstallReaperBridge(dir);
        UpdateSpotDawPillUi(force: true);
        MessageDialog.Show(this, ok ? "安装完成" : "安装失败", msg);
    }

    private void PromptUninstallReaperBridge()
    {
        var dir = DawSpotter.DetectReaperResourceDir(_store.ReaperResourceDir);
        if (string.IsNullOrEmpty(dir))
        {
            ShowToast("找不到 REAPER 资源目录");
            return;
        }

        if (!MessageDialog.Confirm(
                this,
                "移除 REAPER 桥接脚本",
                $"确定移除 SounDrawde 在 {dir} 的桥接脚本与 __startup.lua 启动区块吗？（不会影响你原本的其他脚本）",
                yesText: "移除",
                noText: "取消"))
            return;

        var (ok, msg) = DawSpotter.UninstallReaperBridge(dir);
        UpdateSpotDawPillUi(force: true);
        ShowToast(ok ? "已移除 REAPER 桥接脚本" : msg);
    }

    private void UpdateSpotDawPillUi() => UpdateSpotDawPillUi(force: false);

    private void UpdateSpotDawPillUi(bool force)
    {
        if (SpotDawPill is null || SpotDawText is null) return;

        string pref = (_store.SpotTarget ?? "auto").Trim().ToLowerInvariant();
        if (_cachedReaperStatus is { } cachedRs)
        {
            ApplySpotDawPillUi(pref, cachedRs, _cachedCubaseRunning, _cachedCubaseHk);
        }
        else
        {
            string fallbackLabel = pref switch
            {
                "reaper" => "直投 REAPER",
                "cubase" => "直投 Cubase",
                _ => "直投 DAW"
            };
            SpotDawText.Text = Services.Lang.T(fallbackLabel);
        }

        long now = Environment.TickCount64;
        if (!force && _cachedReaperStatus is not null && now - _spotPillLastProbeMs < SpotPillCacheTtlMs)
            return;

        if (Interlocked.CompareExchange(ref _spotPillProbing, 1, 0) != 0)
            return;

        string reaperDir = _store.ReaperResourceDir ?? "";
        string cubaseHkCfg = _store.CubaseImportHotkey ?? "";
        _ = Task.Run(() =>
        {
            try
            {
                var rs = DawSpotter.GetReaperBridgeStatus(reaperDir);
                bool cubaseRunning = false;
                using (var cp = DawSpotter.FindRunningCubaseProcess()) cubaseRunning = cp is not null;
                string? detectedHk = pref == "cubase" && string.IsNullOrWhiteSpace(cubaseHkCfg)
                    ? DawSpotter.DetectCubaseImportHotkey()
                    : null;

                _cachedReaperStatus = rs;
                _cachedCubaseRunning = cubaseRunning;
                _cachedCubaseHk = detectedHk;
                Volatile.Write(ref _spotPillLastProbeMs, Environment.TickCount64);

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (SpotDawPill is null || SpotDawText is null) return;
                    string curPref = (_store.SpotTarget ?? "auto").Trim().ToLowerInvariant();
                    ApplySpotDawPillUi(curPref, rs, cubaseRunning, detectedHk);
                }), System.Windows.Threading.DispatcherPriority.Background);
            }
            catch
            {
                // 背景探測失敗靜默忽略，避免干擾主執行緒
            }
            finally
            {
                Volatile.Write(ref _spotPillProbing, 0);
            }
        });
    }

    private void ApplySpotDawPillUi(string pref, ReaperBridgeStatus rs, bool cubaseRunning, string? detectedCubaseHk)
    {
        if (SpotDawPill is null || SpotDawText is null) return;

        string label;
        bool active;
        string tip;

        if (pref == "reaper")
        {
            label = "直投 REAPER";
            active = rs.Alive;
            tip = rs.Alive
                ? "一键直投 REAPER（已连线；快捷键 F，左键投递，右键切换模式）"
                : rs.Installed
                    ? "一键直投 REAPER（脚本已安装，等待 REAPER 启动监听；快捷键 F）"
                    : "一键直投 REAPER（尚未安装桥接脚本；点击或按 F 安装）";
        }
        else if (pref == "cubase")
        {
            label = "直投 Cubase";
            active = cubaseRunning;
            string hk = string.IsNullOrWhiteSpace(_store.CubaseImportHotkey)
                ? (detectedCubaseHk ?? "未绑定")
                : _store.CubaseImportHotkey;
            tip = cubaseRunning
                ? $"一键直投 Cubase（运行中，导入快捷键：{hk}；快捷键 F）"
                : $"一键直投 Cubase（未检测到运行中，导入快捷键：{hk}；快捷键 F）";
        }
        else
        {
            if (rs.Alive || rs.ReaperRunning)
            {
                label = "直投 REAPER";
                active = rs.Alive;
                tip = rs.Alive
                    ? "自动目标：REAPER（桥接在线；快捷键 F，右键可切换）"
                    : "自动目标：REAPER（运行中，未启动桥接监听；按 F 安装或提示）";
            }
            else if (cubaseRunning)
            {
                label = "直投 Cubase";
                active = true;
                tip = "自动目标：Cubase / Nuendo（运行中；快捷键 F，右键可切换）";
            }
            else
            {
                label = "直投 DAW";
                active = false;
                tip = "一键直投到 DAW（快捷键 F；左键投递，右键切换 REAPER / Cubase 与模式）";
            }
        }

        SpotDawText.Text = Services.Lang.T(label);
        SpotDawPill.Style = (Style)FindResource(active ? "BtnPillOn" : "BtnPill");
        SpotDawText.SetResourceReference(TextBlock.ForegroundProperty, active ? "Accent" : "TextSecondary");
        SpotDawPill.ToolTip = Services.Lang.T(tip);
    }

    private void SpotDawPill_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _ = SpotSelectionToDawAsync();
    }

    private void SpotDawPill_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var menu = new ContextMenu();

        string curTarget = (_store.SpotTarget ?? "auto").Trim().ToLowerInvariant();
        foreach (var (val, label) in new[]
        {
            ("auto", "目标：自动检测（优先运行中）"),
            ("reaper", "目标：REAPER"),
            ("cubase", "目标：Cubase / Nuendo")
        })
        {
            var mi = new MenuItem { Header = label, IsCheckable = true, IsChecked = curTarget == val };
            string targetVal = val;
            mi.Click += (_, _) =>
            {
                _store.SpotTarget = targetVal;
                _store.SaveDebounced();
                UpdateSpotDawPillUi(force: true);
                ShowToast($"直投目标已设为：{(targetVal == "reaper" ? "REAPER" : targetVal == "cubase" ? "Cubase / Nuendo" : "自动检测")}");
            };
            menu.Items.Add(mi);
        }

        menu.Items.Add(new Separator());

        var modeSeq = new MenuItem
        {
            Header = "REAPER：当前选中轨（横向接续）",
            IsCheckable = true,
            IsChecked = _store.ReaperSpotMode != 1
        };
        modeSeq.Click += (_, _) =>
        {
            _store.ReaperSpotMode = 0;
            _store.SaveDebounced();
            ShowToast("REAPER 模式：当前选中轨（横向接续）");
        };
        menu.Items.Add(modeSeq);

        var modeStack = new MenuItem
        {
            Header = "REAPER：每档新建音轨（垂直叠层）",
            IsCheckable = true,
            IsChecked = _store.ReaperSpotMode == 1
        };
        modeStack.Click += (_, _) =>
        {
            _store.ReaperSpotMode = 1;
            _store.SaveDebounced();
            ShowToast("REAPER 模式：每档新建音轨（垂直叠层）");
        };
        menu.Items.Add(modeStack);

        var bringFront = new MenuItem
        {
            Header = "REAPER 投递后切到前景",
            IsCheckable = true,
            IsChecked = _store.SpotBringReaperToFront
        };
        bringFront.Click += (_, _) =>
        {
            _store.SpotBringReaperToFront = !_store.SpotBringReaperToFront;
            _store.SaveDebounced();
        };
        menu.Items.Add(bringFront);

        var rs = DawSpotter.GetReaperBridgeStatus(_store.ReaperResourceDir);
        var installBridge = new MenuItem
        {
            Header = rs.Installed
                ? (rs.Alive ? "更新 REAPER 桥接脚本（当前在线）…" : "更新 REAPER 桥接脚本…")
                : "安装 REAPER 桥接脚本…"
        };
        installBridge.Click += (_, _) => PromptInstallReaperBridge();
        menu.Items.Add(installBridge);

        if (rs.Installed)
        {
            var uninstallBridge = new MenuItem { Header = "移除 REAPER 桥接脚本…" };
            uninstallBridge.Click += (_, _) => PromptUninstallReaperBridge();
            menu.Items.Add(uninstallBridge);
        }

        menu.Items.Add(new Separator());

        var cubaseModeCur = new MenuItem
        {
            Header = "Cubase：当前选中轨",
            IsCheckable = true,
            IsChecked = _store.CubaseSpotMode != 1
        };
        cubaseModeCur.Click += (_, _) =>
        {
            _store.CubaseSpotMode = 0;
            _store.SaveDebounced();
            ShowToast("Cubase 模式：当前选中轨");
        };
        menu.Items.Add(cubaseModeCur);

        var cubaseModeNew = new MenuItem
        {
            Header = "Cubase：每档新建音轨（单档自动 Add Track）",
            IsCheckable = true,
            IsChecked = _store.CubaseSpotMode == 1
        };
        cubaseModeNew.Click += (_, _) =>
        {
            _store.CubaseSpotMode = 1;
            _store.SaveDebounced();
            ShowToast("Cubase 模式：每档新建音轨");
        };
        menu.Items.Add(cubaseModeNew);

        string curHk = string.IsNullOrWhiteSpace(_store.CubaseImportHotkey)
            ? (DawSpotter.DetectCubaseImportHotkey() ?? "未绑定")
            : _store.CubaseImportHotkey;
        string curAddHk = string.IsNullOrWhiteSpace(_store.CubaseAddTrackHotkey)
            ? (DawSpotter.DetectCubaseAddAudioTrackHotkey() ?? "未绑定")
            : _store.CubaseAddTrackHotkey;
        var detectCubase = new MenuItem { Header = $"自动检测 Cubase 快捷键（导入：{curHk} / 新轨：{curAddHk}）" };
        detectCubase.Click += (_, _) =>
        {
            var foundImport = DawSpotter.DetectCubaseImportHotkey();
            var foundAdd = DawSpotter.DetectCubaseAddAudioTrackHotkey();
            if (!string.IsNullOrEmpty(foundImport)) _store.CubaseImportHotkey = foundImport;
            if (!string.IsNullOrEmpty(foundAdd)) _store.CubaseAddTrackHotkey = foundAdd;
            _store.SaveDebounced();
            UpdateSpotDawPillUi();

            if (!string.IsNullOrEmpty(foundImport) || !string.IsNullOrEmpty(foundAdd))
            {
                ShowToast($"已检测：导入={foundImport ?? "未绑定"}，新轨={foundAdd ?? "未绑定"}");
            }
            else
            {
                MessageDialog.Show(this, "未检测到 Cubase 快捷键",
                    "请在 Cubase 的 Edit → Key Commands 绑定：\n• File → Import Audio File（如 Ctrl+Shift+I）\n• AddTrack → Audio（如 Ctrl+Shift+T，单档新建轨时用）\n然后再重新检测或于设置页手动填写。");
            }
        };
        menu.Items.Add(detectCubase);

        var autoConfirm = new MenuItem
        {
            Header = "Cubase 自动确认 Import Options 弹窗",
            IsCheckable = true,
            IsChecked = _store.CubaseAutoConfirmImportDialog
        };
        autoConfirm.Click += (_, _) =>
        {
            _store.CubaseAutoConfirmImportDialog = !_store.CubaseAutoConfirmImportDialog;
            _store.SaveDebounced();
        };
        menu.Items.Add(autoConfirm);

        OpenMenu(menu, SpotDawPill, System.Windows.Controls.Primitives.PlacementMode.Top);
    }
}
