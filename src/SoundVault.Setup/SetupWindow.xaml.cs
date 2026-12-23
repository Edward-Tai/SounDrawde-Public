using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace SoundVault.Setup;

/// <summary>
/// 安装向导：欢迎 → 选择版本 → 选择位置 → 安装中 → 完成。
/// 布局照 NSIS MUI2 那种：左侧品牌竖栏 + 右侧内容 + 底部按钮条。
/// </summary>
public partial class SetupWindow : Window
{
    private const string AppExeName = InstallLayout.AppExeName;
    private const string UninstallerName = InstallLayout.UninstallerName;

    private int _step;                    // 0 欢迎 / 6 版本 / 1 位置 / 2 安装中 / 3 完成 / 4 失败 / 5 询问
    private string _installDir = "";
    private bool _payloadMissing;

    public SetupWindow()
    {
        InitializeComponent();

        SideVersion.Text = "v" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0");
        PathBox.Text = _suggestedDir = DefaultDir(portable: false);

        SetStep(0);

        if (!Installer.HasPayload)
        {
            _payloadMissing = true;
            SetStep(1);
            Notice("這個安裝檔不完整：裡面沒有主程式。請重新下載。");
        }
    }

    private bool Portable => PortableRadio.IsChecked == true;

    /// <summary>上一次自動填入的位置：使用者沒改過，換版本時才跟著換。</summary>
    private string _suggestedDir = "";

    private static string DefaultDir(bool portable) => portable
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "SounDrawde")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\SounDrawde");

    private string AiDir(string dir) => InstallLayout.AiDir(Portable ? dir : null);

    /// <summary>要安裝 AI：勾選了，而且還沒裝過。</summary>
    private bool WantAi => AiBox.IsChecked == true && AiPanel.Visibility == Visibility.Visible;

    /// <summary>以系統管理員身分重新啟動的安裝程式：可能是另一個帳號，不從這裡啟動 AI 下載，免得裝到別人的使用者資料夾。</summary>
    private bool _elevated;

    /// <summary>選好版本 → 進位置頁：換預設位置；可攜版不建捷徑，選項收起來。</summary>
    private void ShowPathStep()
    {
        if (InstallLayout.SameDir(PathBox.Text, _suggestedDir))
            PathBox.Text = _suggestedDir = DefaultDir(Portable);

        StartMenuBox.Visibility = DesktopBox.Visibility = Portable ? Visibility.Collapsed : Visibility.Visible;
        AiPanel.Visibility = InstallLayout.HasAi(AiDir(PathBox.Text)) ? Visibility.Collapsed : Visibility.Visible;
        bool gpu = InstallLayout.HasNvidia();
        AiHint.Text = $"安裝完成後由聲淵下載約 {InstallLayout.AiDownloadGb(gpu):0.0} GB（"
            + (gpu ? "已偵測到 NVIDIA 顯示卡" : "沒有偵測到 NVIDIA 顯示卡，建立索引會慢很多")
            + $"），過程需要約 {InstallLayout.AiDiskGb(gpu):0} GB 空間，可以隨時停止、續傳。之後也能在「設定 → AI 與語意」安裝。\n"
            + "GLAP 模型內含 Meta 的 SONAR 文字模型，部分版本限非商業使用；商業使用前請先確認授權。";
        Notice("");
        SetStep(1);
        PathBox.Focus();
    }

    /// <summary>提权重启后（只有标准版会走到）：预填安装位置；autoStart=true 就直接开始装。</summary>
    public void PresetTarget(string dir, bool autoStart, bool startMenu = true, bool desktop = true, bool ai = false)
    {
        _elevated = true;
        AiBox.IsChecked = ai;
        StartMenuBox.IsChecked = startMenu;
        DesktopBox.IsChecked = desktop;
        PathBox.Text = dir;
        _installDir = dir;

        if (!autoStart) { SetStep(1); return; }

        Loaded += async (_, _) =>
        {
            SetStep(1);
            await RunInstallAsync();
        };
    }

    /// <summary>更新模式：由聲淵啟動，固定更新這個資料夾，沿用原本的版本與捷徑。</summary>
    private bool _update;

    public void PresetUpdate(string dir, bool portable)
    {
        if (_payloadMissing) return;
        _update = true;
        PortableRadio.IsChecked = portable;
        AiBox.IsChecked = false;
        AiPanel.Visibility = StartMenuBox.Visibility = DesktopBox.Visibility = Visibility.Collapsed;
        StartMenuBox.IsChecked = Installer.HasStartMenuShortcut;
        DesktopBox.IsChecked = Installer.HasDesktopShortcut;
        PathBox.Text = _installDir = dir;
        PathBox.IsEnabled = false;

        Loaded += async (_, _) =>
        {
            SetStep(2);
            LogText.Text = "正在等待聲淵結束…";
            for (int i = 0; i < 40 && InstallLayout.RunningFrom(dir) > 0; i++) await Task.Delay(500);
            await RunInstallAsync();
        };
    }

    // ── 步骤切换 ───────────────────────────────────────────

    private void SetStep(int s)
    {
        _step = s;

        PageWelcome.Visibility = s == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageEdition.Visibility = s == 6 ? Visibility.Visible : Visibility.Collapsed;
        PagePath.Visibility = s == 1 ? Visibility.Visible : Visibility.Collapsed;
        PageInstall.Visibility = s == 2 ? Visibility.Visible : Visibility.Collapsed;
        PageFinish.Visibility = s == 3 ? Visibility.Visible : Visibility.Collapsed;
        PageError.Visibility = s == 4 ? Visibility.Visible : Visibility.Collapsed;
        PagePrompt.Visibility = s == 5 ? Visibility.Visible : Visibility.Collapsed;

        BackBtn.Visibility = (s is 1 or 4 or 6) && !_update ? Visibility.Visible : Visibility.Collapsed;

        NextBtn.Content = s switch
        {
            0 or 6 => "下一步",
            1 => "安裝",
            3 => "完成",
            4 => "重試",
            _ => "請稍候…"
        };
        NextBtn.IsEnabled = s != 2 && s != 5 && !(_payloadMissing && s == 1);
        NextBtn.Visibility = s == 5 ? Visibility.Collapsed : Visibility.Visible;
        CancelBtn.Visibility = s == 5 ? Visibility.Collapsed : Visibility.Visible;

        CancelBtn.Content = s == 3 ? "關閉" : "取消";
        CancelBtn.IsEnabled = s != 2;
        CloseBtn.IsEnabled = s != 2;
    }

    private void Notice(string text, bool warn = true)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            NoticeBar.Visibility = Visibility.Collapsed;
            return;
        }
        NoticeText.Text = text;
        NoticeText.Foreground = warn
            ? System.Windows.Media.Brushes.Goldenrod
            : System.Windows.Media.Brushes.LightGreen;
        NoticeBar.Visibility = Visibility.Visible;
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_payloadMissing) return;
        if (_step == 6) SetStep(0);
        else if (_step == 1) SetStep(6);
        else if (_step == 4) SetStep(1);
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        switch (_step)
        {
            case 0:
                SetStep(6);
                break;
            case 6:
                ShowPathStep();
                break;
            case 1:
                _ = RunInstallAsync();
                break;
            case 3:
                FinishAndClose();
                break;
            case 4:
                _ = RunInstallAsync();       // 重试
                break;
        }
    }

    private string ShortcutSummary()
    {
        if (Portable) return "沒有建立捷徑，請從資料夾裡的「聲淵.exe」啟動。";

        var parts = new List<string>();
        if (StartMenuBox.IsChecked == true) parts.Add(Installer.StartMenuOk ? "開始功能表 ✔" : "開始功能表 ✘ 沒有建立成功");
        if (DesktopBox.IsChecked == true) parts.Add(Installer.DesktopOk ? "桌面 ✔" : "桌面 ✘ 沒有建立成功");
        return parts.Count == 0 ? "" : "捷徑：" + string.Join("  ·  ", parts);
    }

    private void FinishAndClose()
    {
        if (LaunchBox.IsChecked == true && _installDir.Length > 0)
        {
            try
            {
                // 更新時可能是以系統管理員身分執行：經由檔案總管啟動，聲淵才會是一般權限（否則無法拖放到其他軟體）
                if (_update && SetupLog.IsElevated())
                    Process.Start("explorer.exe", "\"" + Path.Combine(_installDir, AppExeName) + "\"");
                else
                    Process.Start(new ProcessStartInfo(Path.Combine(_installDir, AppExeName), WantAi && !_elevated ? "--install-ai" : "") { UseShellExecute = true });
            }
            catch { }
        }
        SetupLog.Info("安装界面", "用户点完成，关闭安装器");
        Close();
    }

    // ── 安装 ───────────────────────────────────────────────

    private async Task RunInstallAsync()
    {
        var dir = _update ? _installDir : Installer.ResolveInstallDir(PathBox.Text.Trim());
        PathBox.Text = dir;
        if (dir.Length == 0)
        {
            Notice("請選擇安裝位置。");
            SetStep(1);
            return;
        }

        void Stop(string notice) { SetStep(1); Notice(notice); }

        var portable = Portable;
        TryGetExisting(out var oldPath, out var oldVersion);

        // 0) 這個位置能不能放這個版本
        switch (InstallLayout.Check(dir, portable, oldPath))
        {
            case InstallLayout.Location.IsStandard:
                Stop("這個資料夾已經有標準版聲淵，可攜版請選別的位置。");
                return;
            case InstallLayout.Location.IsPortable:
                Stop("這個資料夾是可攜版聲淵，或裡面已有 data 資料夾；標準版請選別的位置。");
                return;
            case InstallLayout.Location.NotEmpty:
                if (!await AskAsync("資料夾裡已有其他檔案",
                    $"{dir}\n\n安裝時會把聲淵的檔案放進這裡，同名的檔案會被覆蓋。建議選一個空資料夾。",
                    "仍要安裝", "換位置"))
                {
                    Stop("");
                    return;
                }
                break;
        }

        // 可攜版的設定也寫在這個資料夾裡，需要管理員權限的位置裝了也不能正常使用
        if (portable && !Installer.CanWriteTo(dir))
        {
            Stop("可攜版要放在能直接寫入的位置，例如桌面、文件或其他磁碟，不能放在 Program Files。");
            return;
        }

        if (WantAi)
        {
            double need = InstallLayout.AiDiskGb(InstallLayout.HasNvidia()), free = double.MaxValue;
            try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(AiDir(dir)))!).AvailableFreeSpace / 1e9; } catch { }
            if (free < need)
            {
                Stop($"安裝 AI 需要約 {need:0} GB 空間，目前剩 {free:0.0} GB。請換位置、清出空間，或先取消勾選 AI。");
                return;
            }
        }

        Notice("");
        SetStep(2);
        InstallTargetText.Text = (portable ? "可攜版：" : "標準版：") + dir;
        LogText.Text = "準備中…";
        ProgressFill.Width = 0;
        SetupLog.Info("安装界面", $"点击安装 目标={dir} 可攜={portable}");
        if (!portable) SetupLog.UseDir(null);      // 可攜版等資料夾建好才寫，見 Installer.Install

        await Task.Yield();      // 先把"安装中"这一页画出来，再做检查

        // 1) 有正在运行的实例？请用户自己关，不强制结束（可能有没存的东西）
        if (!await EnsureAppClosedAsync(dir))
        {
            Stop("已取消：請先關閉正在執行的聲淵，再按「安裝」。");
            return;
        }

        // 2) 旧版本装在别的位置？提示先卸载（可攜版与标准版互不影响，不用管）
        if (!_update && !portable && oldPath.Length > 0 && !SameDir(oldPath, dir))
        {
            if (!await EnsureAppClosedAsync(oldPath) || !await RemoveOldInstallAsync(oldPath, oldVersion, dir))
            {
                if (_step != 1) Stop("已取消：舊版本沒有解除安裝。");
                return;
            }
        }

        // 3) 目标目录不可写（Program Files 之类）→ 提权重启自己，回到"位置"这一步
        if (!Installer.CanWriteTo(dir))
        {
            try
            {
                var exe = Environment.ProcessPath ?? "";
                var psi = new ProcessStartInfo(exe, $"--elevated \"{dir}\""
                    + (StartMenuBox.IsChecked == true ? "" : " --no-startmenu")
                    + (DesktopBox.IsChecked == true ? "" : " --no-desktop")
                    + (WantAi ? " --ai" : ""))
                {
                    UseShellExecute = true,
                    Verb = "runas"
                };
                if (_update)
                {
                    psi.Arguments = "";
                    psi.ArgumentList.Add("--update");
                    psi.ArgumentList.Add(dir);
                }
                SetupLog.Info("提权", "目标不可写，重启自身请求管理员 → " + dir);
                Process.Start(psi);
                Application.Current.Shutdown();
                return;
            }
            catch (Exception ex)
            {
                SetupLog.Error("提权", "提权被拒绝（用户取消 UAC？）", ex);
                SetStep(1);
                Notice("安裝到這裡需要系統管理員權限，但沒有取得同意：" + ex.Message);
                return;
            }
        }

        // 4) 缺 .NET 桌面執行環境：先問過，再從微軟下載安裝（標準版與可攜版都裝到系統）
        if (!await EnsureDotNetAsync(dir)) return;

        // 5) 安装（必须在 UI 线程：建快捷方式用 WScript.Shell，COM 需要 STA）
        double trackWidth = ProgressTrack.ActualWidth > 4 ? ProgressTrack.ActualWidth - 2 : 300;
        void Report(double done, string text)
        {
            ProgressFill.Width = Math.Clamp(done, 0, 1) * trackWidth;
            LogText.Text = text;
            Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
            Thread.Sleep(120);
        }

        try
        {
            // 验收钩子：SV_SETUP_FAIL=1 时模拟一次"磁盘满"，用来看失败页与诊断信息
            if (Environment.GetEnvironmentVariable("SV_SETUP_FAIL") == "1")
                throw new IOException("测试：模拟写入失败（磁盘已满）", unchecked((int)0x80070027));

            Installer.Install(dir, portable,
                createStartMenu: StartMenuBox.IsChecked == true,
                createDesktop: DesktopBox.IsChecked == true,
                progress: (d, t) => Report(d, t));

            ProgressFill.Width = trackWidth;
            _installDir = dir;
            FinishPathText.Text = (_update ? "聲淵已更新：" : portable ? "可攜版已放到：" : "聲淵已安裝到：") + dir;
            FinishShortcutText.Text = _update ? "" : ShortcutSummary();
            LaunchBox.Content = WantAi && !_elevated ? "立即啟動 聲淵，並開始下載 AI" : "立即啟動 聲淵";
            FinishDataText.Text = (portable
                    ? "設定、索引、快取和日誌都在這個資料夾的 data 裡，搬移時請先退出聲淵，再整個資料夾一起搬。不用時直接刪除資料夾即可。"
                    : "評分、標籤、收藏與索引會存在 %LocalAppData%\\SounDrawde，解除安裝時會保留。")
                + (WantAi && _elevated ? "\n\nAI 還沒下載：請從捷徑開啟聲淵，到「設定 → AI 與語意」按「下載安裝 AI」。" : "")
                + (_restartNeeded ? "\n\n.NET 要求重新開機；如果聲淵打不開，請先重新開機。" : "");
            SetupLog.Info("安装界面", "安装完成 ✔ " + dir);
            SetStep(3);
        }
        catch (Exception ex)
        {
            SetupLog.Error("安装界面", "安装失败", ex);
            ShowFailure(ex, dir);
        }
    }

    // ── .NET 桌面執行環境 ─────────────────────────────────

    private CancellationTokenSource? _downloadCts;
    private bool _restartNeeded;

    private async Task<bool> EnsureDotNetAsync(string dir)
    {
        if (DotNetRuntime.IsDesktopRuntimeInstalled(out var detail)) return true;
        SetupLog.Warn("安装", "缺少 .NET 桌面运行时：" + detail);

        if (!await AskAsync("需要安裝 .NET 10 桌面執行環境",
            "聲淵需要它才能啟動，這台電腦還沒有。\n\n" +
            "要現在從微軟官方網站下載並安裝嗎？下載約 60 MB，會安裝到系統並需要系統管理員權限；" +
            "下載後會先核對檔案，確認無誤才執行。",
            "下載並安裝", "取消"))
        {
            SetStep(1);
            Notice("已取消：沒有 .NET 10，聲淵無法啟動，所以沒有安裝。");
            return false;
        }

        double track = ProgressTrack.ActualWidth > 4 ? ProgressTrack.ActualWidth - 2 : 300;
        using var cts = _downloadCts = new CancellationTokenSource();
        CancelBtn.IsEnabled = CloseBtn.IsEnabled = true;       // 下載途中可以取消

        try
        {
            _restartNeeded = await DotNetInstaller.RunAsync(
                (p, text) =>
                {
                    ProgressFill.Width = Math.Clamp(p, 0, 1) * track;
                    LogText.Text = text;
                },
                () => { _downloadCts = null; CancelBtn.IsEnabled = CloseBtn.IsEnabled = false; },
                cts.Token);

            if (!DotNetRuntime.IsDesktopRuntimeInstalled(out detail))
                throw new InvalidOperationException(".NET 安裝程式已結束，但仍找不到 .NET 10 桌面執行環境。");

            SetupLog.Info("安装", ".NET 就绪：" + detail);
            return true;
        }
        catch (OperationCanceledException)
        {
            SetupLog.Warn("安装", "使用者取消 .NET 安裝");
            SetStep(1);
            Notice("已取消：.NET 10 沒有安裝，聲淵也沒有安裝。");
            return false;
        }
        catch (Exception ex)
        {
            SetupLog.Error("安装", ".NET 安裝失敗", ex);
            ShowFailure(new InvalidOperationException(
                $"沒有完成 .NET 10 的安裝：{ex.Message}\n也可以自己到 {DotNetInstaller.ManualUrl} 下載「.NET Desktop Runtime x64」，裝好後再按「重試」。", ex), dir);
            return false;
        }
        finally
        {
            _downloadCts = null;
        }
    }

    // ── 失败处理（P7）────────────────────────────────────

    private Exception? _lastError;
    private string _lastDir = "";

    /// <summary>把异常翻译成人话：先看是不是某一步失败，再按错误码/异常类型给建议。</summary>
    private static string Friendly(Exception ex)
    {
        var step = (ex as Installer.InstallStepException)?.Step;
        var inner = ex;
        while (inner.InnerException is not null) inner = inner.InnerException;
        int code = inner.HResult;

        if (ex is InvalidOperationException) return ex.Message;      // 已經是完整說明（.NET 安裝）

        string why = inner switch
        {
            UnauthorizedAccessException => "沒有寫入權限。這個資料夾受系統保護，或被防毒軟體擋下。",
            PathTooLongException => "安裝路徑太長，請換短一點的位置。",
            DirectoryNotFoundException => "目標資料夾不存在，也無法建立，請換一個位置。",
            IOException io when code == unchecked((int)0x80070027) || code == unchecked((int)0x80070070)
                => "磁碟空間不足，安裝需要約 200 MB。",
            IOException io when code == unchecked((int)0x80070020)
                => "檔案正被其他程式使用（可能是還在執行的聲淵，或防毒軟體正在掃描）。關閉後再重試。",
            IOException io when code == unchecked((int)0x80070005)
                => "寫入被拒絕。可能是防毒軟體擋下，或這個資料夾需要系統管理員權限。",
            _ when step == "解壓縮程式檔案" && inner is InvalidOperationException
                => "安裝檔裡沒有主程式，可能下載不完整。請重新下載。",
            IOException io => "讀寫檔案時發生錯誤：" + io.Message,
            _ => inner.Message
        };

        return step is null ? why : $"在「{step}」這一步失敗。\n{why}";
    }

    private void ShowFailure(Exception ex, string dir)
    {
        _lastError = ex;
        _lastDir = dir;

        ErrorReason.Text = Friendly(ex);
        // 详情只给"类型 + 错误码 + 消息"，完整堆栈留在日志和复制出来的诊断信息里
        var inner = ex;
        while (inner.InnerException is not null) inner = inner.InnerException;
        ErrorDetail.Text = $"{inner.GetType().Name}（0x{inner.HResult:X8}）：{inner.Message}";

        try
        {
            var drive = Path.GetPathRoot(Path.GetFullPath(dir));
            if (drive is not null)
            {
                var d = new DriveInfo(drive);
                ErrorDetail.Text += $"\n\n磁碟 {drive} 可用：{d.AvailableFreeSpace / 1024 / 1024} MB";
            }
        }
        catch { }

        CopiedHint.Visibility = Visibility.Collapsed;
        SetStep(4);
    }

    /// <summary>拼一段可以直接粘给作者的诊断信息。</summary>
    private string BuildDiagnostic(string dir, Exception? ex)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("聲淵 安装失败诊断");
        sb.AppendLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("安装器版本：" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "?"));
        sb.AppendLine("系统：" + Environment.OSVersion.VersionString + " / " + (Environment.Is64BitOperatingSystem ? "64 位" : "32 位"));
        sb.AppendLine("管理员：" + (SetupLog.IsElevated() ? "是" : "否"));
        sb.AppendLine("目标目录：" + dir);

        if (ex is not null)
        {
            sb.AppendLine("失败原因：" + Friendly(ex).Replace("\n", " "));
            sb.AppendLine("异常：" + ex.GetType().FullName + " (0x" + ex.HResult.ToString("X8") + ")：" + ex.Message);
            if (ex is Installer.InstallStepException se) sb.AppendLine("失败步骤：" + se.Step);
            sb.AppendLine();
            sb.AppendLine("---- 完整异常 ----");
            sb.AppendLine(ex.ToString());
        }

        sb.AppendLine("日志目录：" + SetupLog.Dir);
        foreach (var f in SetupLog.RecentFiles()) sb.AppendLine("  " + f);
        sb.AppendLine();
        sb.AppendLine("---- 最近日志 ----");
        sb.AppendLine(SetupLog.Tail(40));
        return sb.ToString();
    }

    private void CopyDiag_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = BuildDiagnostic(_lastDir, _lastError);
            Clipboard.SetText(text);
            SetupLog.Info("安装界面", $"已复制诊断信息 长度={text.Length}");
            CopiedHint.Visibility = Visibility.Visible;

            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += (_, _) => { CopiedHint.Visibility = Visibility.Collapsed; timer.Stop(); };
            timer.Start();
        }
        catch (Exception ex)
        {
            SetupLog.Error("安装界面", "复制诊断信息失败", ex);
        }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SetupLog.EnsureFile();
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + SetupLog.Dir + "\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetupLog.Error("安装界面", "打开日志目录失败", ex);
        }
    }

    // ── 向导内的询问（替代系统 MessageBox）───────────────

    private TaskCompletionSource<bool>? _promptTcs;

    /// <summary>在向导里问一句，返回用户点了"继续"还是"取消"。</summary>
    private Task<bool> AskAsync(string title, string text, string yes, string no)
    {
        PromptTitle.Text = title;
        PromptText.Text = text;
        PromptYes.Content = yes;
        PromptNo.Content = no;

        _promptTcs = new TaskCompletionSource<bool>();
        SetStep(5);
        return _promptTcs.Task;
    }

    private void PromptYes_Click(object sender, RoutedEventArgs e)
    {
        SetStep(2);
        _promptTcs?.TrySetResult(true);
    }

    private void PromptNo_Click(object sender, RoutedEventArgs e)
    {
        _promptTcs?.TrySetResult(false);
    }

    // ── 窗口拖动 / 关闭 ─────────────────────────────────────

    private void Window_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        try { DragMove(); } catch { }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadCts is { } cts) cts.Cancel();      // 正在下載 .NET：取消下載，回到位置頁
        else Close();
    }

    /// <summary>安裝到一半不讓 Alt+F4 關掉，免得留下半套檔案。</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_step == 2)
        {
            _downloadCts?.Cancel();
            e.Cancel = true;
        }
        base.OnClosing(e);
    }

    // ── 升级检测（v0.44）────────────────────────────────────

    /// <summary>這個資料夾裡的聲淵還開著就請使用者自己關，關好才繼續；不強制結束。</summary>
    private async Task<bool> EnsureAppClosedAsync(string dir)
    {
        bool again = false;
        while (InstallLayout.RunningFrom(dir) > 0)
        {
            if (!await AskAsync(again ? "聲淵還在執行" : "請先關閉聲淵",
                "聲淵正在執行，檔案使用中無法安裝。\n\n" +
                "請先退出聲淵，再按「已關閉，繼續」。如果關掉視窗後還在系統匣（工作列右下角），請在圖示上按右鍵退出。",
                "已關閉，繼續", "取消安裝")) return false;
            again = true;
            await Task.Delay(500);
        }
        return true;
    }

    private static bool SameDir(string a, string b) => InstallLayout.SameDir(a, b);

    /// <summary>標準版登記的安裝位置；沒有就是空字串。</summary>
    public static string RegisteredDir() => TryGetExisting(out var path, out _) ? path : "";

    /// <summary>从注册表读出已安装的旧版本（路径 + 版本号）。</summary>
    private static bool TryGetExisting(out string path, out string version)
    {
        path = "";
        version = "";
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SoundVault");
            path = key?.GetValue("InstallLocation") as string ?? "";
            version = key?.GetValue("DisplayVersion") as string ?? "";
            if (path.Length > 0 && Directory.Exists(path)) return true;
        }
        catch { }

        path = version = "";
        return false;
    }

    /// <summary>旧版本装在别处：问一句，同意就先把旧版本卸掉。</summary>
    /// <summary>旧版本装在别处：在向导里问一句，同意就先把旧版本卸掉。</summary>
    private async Task<bool> RemoveOldInstallAsync(string oldPath, string oldVersion, string newPath)
    {
        var ok = await AskAsync("這台電腦已有舊版本",
            $"舊版本 {(oldVersion.Length > 0 ? oldVersion : "（版本不明）")} 裝在：\n{oldPath}\n\n" +
            $"要先解除安裝，再安裝到：\n{newPath}\n\n" +
            "評分、標籤、收藏等資料不會被刪除。",
            "解除安裝並繼續", "取消");
        if (!ok) return false;

        var uninstaller = Path.Combine(oldPath, UninstallerName);
        if (!File.Exists(uninstaller) && File.Exists(Path.Combine(oldPath, InstallLayout.OldUninstallerName)))
            uninstaller = Path.Combine(oldPath, InstallLayout.OldUninstallerName);
        if (!File.Exists(uninstaller))
        {
            SetStep(1);
            Notice($"找不到舊版本的解除安裝程式：{uninstaller}。請先自行移除舊版本再試。");
            return false;
        }

        var psi = new ProcessStartInfo(uninstaller, "--uninstall --yes") { UseShellExecute = true };
        if (!Installer.CanWriteTo(oldPath)) psi.Verb = "runas";      // 装在 Program Files 的要提权
        Process? proc;
        try { proc = Process.Start(psi); }
        catch (Exception ex)
        {
            SetStep(1);
            Notice("無法啟動舊版本的解除安裝程式：" + ex.Message);
            return false;
        }

        SetStep(2);
        LogText.Text = "正在解除安裝舊版本…";
        Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
        if (proc is not null)
        {
            using (proc) await proc.WaitForExitAsync();
        }

        // 解除安裝程式自己晚一拍才刪掉；資料夾裡有使用者的檔案時會留著，所以看主程式還在不在
        for (int i = 0; i < 60 && InstallLayout.LooksLikeApp(oldPath); i++) await Task.Delay(400);
        if (!InstallLayout.LooksLikeApp(oldPath)) return true;

        SetStep(1);
        Notice("舊版本沒有移除成功，請先從 Windows「應用程式」解除安裝，再試一次。");
        return false;
    }

    /// <summary>用户改完路径离开输入框时，顺手把 SounDrawde 补上，免得装到某个目录的根上。</summary>
    private void PathBox_LostFocus(object sender, RoutedEventArgs e)
    {
        var fixedDir = Installer.ResolveInstallDir(PathBox.Text.Trim());
        if (fixedDir.Length > 0) PathBox.Text = fixedDir;
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "選擇安裝位置" };
        if (dlg.ShowDialog() == true)
            PathBox.Text = Installer.ResolveInstallDir(dlg.FolderName);   // 选完就补 SounDrawde（v0.43 修）
    }
}

/// <summary>安装/卸载的实际动作。</summary>
internal static class Installer
{
    /// <summary>这一次安装里两个快捷方式的实际结果，完成页要如实显示。</summary>
    public static bool StartMenuOk { get; private set; }
    public static bool DesktopOk { get; private set; }
    public static string StartMenuPath { get; private set; } = "";

    private static string StartMenuLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "聲淵.lnk");
    private static string DesktopLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "聲淵.lnk");
    public static bool HasStartMenuShortcut => File.Exists(StartMenuLink);
    public static bool HasDesktopShortcut => File.Exists(DesktopLink);
    private const string AppExeName = InstallLayout.AppExeName;
    private const string UninstallerName = InstallLayout.UninstallerName;
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SoundVault";

    private const string PayloadResourceName = "SoundVault.Payload.zip";

    public static bool HasPayload => Assembly.GetExecutingAssembly()
        .GetManifestResourceNames().Contains(PayloadResourceName);

    /// <summary>
    /// 规整安装目录：用户选/输了路径但结尾不是 SounDrawde 时，自动补一层子目录。
    /// 例：D:\Apps → D:\Apps\SounDrawde；已经带 SounDrawde 就不再叠加；盘符根 D:\ → D:\SounDrawde。
    /// </summary>
    public static string ResolveInstallDir(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return "";

        var trimmed = dir.Trim().TrimEnd('\\', '/');
        if (trimmed.Length == 0) return "";

        // 盘符根：C:\ 去尾部分隔符后是 "C:"，要补回来
        if (trimmed.Length == 2 && trimmed[1] == ':') return trimmed + "\\SounDrawde";

        var leaf = Path.GetFileName(trimmed);
        if (leaf.Equals("SounDrawde", StringComparison.OrdinalIgnoreCase)
            || leaf.Equals("SoundVault", StringComparison.OrdinalIgnoreCase)) return trimmed;      // 改名前裝的位置照用
        return Path.Combine(trimmed, "SounDrawde");
    }

    /// <summary>目标目录能不能写（不存在时看最近的已存在父目录）。</summary>
    public static bool CanWriteTo(string dir)
    {
        try
        {
            var d = new DirectoryInfo(dir);
            while (d is not null && !d.Exists) d = d.Parent;
            if (d is null) return false;
            var probe = Path.Combine(d.FullName, ".sv-probe-" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    /// <summary>安装失败时带上"卡在哪一步"，UI 才能说人话。</summary>
    public sealed class InstallStepException : Exception
    {
        public string Step { get; }
        public InstallStepException(string step, Exception inner) : base($"{step}失敗：{inner.Message}", inner)
        {
            Step = step;
        }
    }

    private static void Step(string name, Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            SetupLog.Error("安装", $"步骤失败：{name}", ex);
            throw new InstallStepException(name, ex);
        }
    }

    public static void Install(string dir, bool portable, bool createStartMenu, bool createDesktop, Action<double, string> progress)
    {
        StartMenuOk = DesktopOk = false;
        SetupLog.Info("安装", $"写入目标={dir}");

        Step("準備安裝資料夾", () => Directory.CreateDirectory(dir));

        // 空间不够早点说，别写到一半失败
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(dir));
            if (root is not null)
            {
                var drive = new DriveInfo(root);
                long need = 200L * 1024 * 1024;
                if (drive.AvailableFreeSpace < need)
                    throw new IOException($"磁碟空間不足：{root} 只剩 {drive.AvailableFreeSpace / 1024 / 1024} MB，安裝需要約 200 MB。");
            }
        }
        catch (IOException) { throw; }
        catch { }   // 拿不到磁盘信息就算了，不影响安装

        // 界面那边已经请用户关过；这里再确认一次（静默安装也走这里），还开着就停，不强制结束
        Step("確認聲淵已關閉", () =>
        {
            if (InstallLayout.RunningFrom(dir) > 0)
                throw new InvalidOperationException("聲淵正在執行，請先退出再安裝。");
        });

        // 先放可攜標記再解壓：主程式只要存在，就一定是可攜模式
        if (portable)
            Step("建立可攜資料夾", () =>
            {
                File.WriteAllText(Path.Combine(dir, InstallLayout.PortableMarker),
                    "這是聲淵可攜版的標記檔，請不要刪除。\r\n設定、索引、快取和日誌都在 data 資料夾；整個資料夾可以一起搬到別台電腦。\r\n",
                    new System.Text.UTF8Encoding(true));
                Directory.CreateDirectory(Path.Combine(dir, InstallLayout.DataFolder));
                SetupLog.UseDir(Path.Combine(dir, InstallLayout.DataFolder, "logs"));
            });

        progress(0.15, "正在解壓縮程式檔案…");
        var appPath = Path.Combine(dir, AppExeName);
        SetupLog.Info("安装", "开始解压程序文件夹 → " + dir);

        // v1.0.4.4：安装包内嵌 payload.zip，装出来是文件夹（不再是一个 76MB 的单文件 exe）
        Step("解壓縮程式檔案", () =>
        {
            using var zipStream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResourceName)
                                  ?? throw new InvalidOperationException("安裝檔裡沒有程式檔案");

            using var zip = new System.IO.Compression.ZipArchive(zipStream, System.IO.Compression.ZipArchiveMode.Read);

            // 升級：上一版有、這一版沒有的檔案先移除，免得殘留的舊元件被載入
            var obsolete = InstallLayout.ObsoleteFiles(dir, zip.Entries.Select(e => e.FullName));
            foreach (var f in obsolete) File.Delete(f);
            InstallLayout.RemoveEmptyFolders(dir, obsolete);

            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;      // 纯目录项
                if (portable && entry.Name == UninstallerName) continue;      // 可攜版直接刪資料夾，不附解除安裝程式

                var target = Path.Combine(dir, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                using var es = entry.Open();
                using var fs = File.Create(target);
                es.CopyTo(fs);
            }
        });

        SetupLog.Info("安装", "程序文件解压完成，文件数=" + Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length);
        if (portable)
        {
            SetupLog.Info("安装", "可攜版完成：不建捷徑、不寫登錄檔 dir=" + dir);
            progress(1.0, "完成。");
            return;
        }

        progress(0.35, "正在檢查解除安裝程式…");

        var uninstaller = Path.Combine(dir, UninstallerName);
        Step("放置解除安裝程式", () =>
        {
            // v1.0.4.5：卸载器是独立小程序（~264 KB），随 payload 一起解压出来。
            // 以前的做法是"把 127 MB 的安装包复制一份改名"，光卸载器就比主程序还大。
            if (!File.Exists(uninstaller))
                throw new FileNotFoundException("安裝檔裡缺少解除安裝程式", uninstaller);
        });

        SetupLog.Info("安装", $"卸载程序已放置 开始菜单={createStartMenu} 桌面={createDesktop}");
        progress(0.55, "正在建立捷徑…");

        Step("建立開始功能表捷徑", () =>
        {
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            RemoveOldLink(programs);
            if (!createStartMenu) return;
            // 直接放在「开始菜单\程序」根下：按 Win 打开就是「所有应用」里的一条，不用再点开同名文件夹
            var legacyFolder = Path.Combine(programs, InstallLayout.OldMenuFolder);
            try { if (Directory.Exists(legacyFolder)) Directory.Delete(legacyFolder, recursive: true); } catch { }
            var lnk = StartMenuLink;
            StartMenuOk = CreateShortcut(lnk, appPath, dir);
            StartMenuPath = lnk;
            if (!StartMenuOk) SetupLog.Warn("安装", "开始菜单快捷方式没有建成 → " + lnk);
        });
        Step("建立桌面捷徑", () =>
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            RemoveOldLink(desktop);
            if (!createDesktop) return;
            var lnk2 = DesktopLink;
            DesktopOk = CreateShortcut(lnk2, appPath, dir);
            if (!DesktopOk) SetupLog.Warn("安装", "桌面快捷方式没有建成 → " + lnk2);
        });

        SetupLog.Info("安装", "快捷方式完成，开始写注册表");
        progress(0.85, "正在登記到 Windows「應用程式」…");

        Step("登記到 Windows「應用程式」", () =>
        {
            using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
            key.SetValue("DisplayName", "聲淵");
            var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            key.SetValue("DisplayVersion", $"{ver.Major}.{ver.Minor}.{ver.Build}");
            key.SetValue("Publisher", "聲淵");
            key.SetValue("InstallLocation", dir);
            key.SetValue("DisplayIcon", appPath);
            key.SetValue("UninstallString", $"\"{uninstaller}\" --uninstall");

            // v1.0.4.5：补三样 —— 「应用和功能」里要能静默卸载、要认得主程序、体积要是整目录的
            key.SetValue("QuietUninstallString", $"\"{uninstaller}\" --uninstall --yes");
            key.SetValue("MainBinaryName", Path.GetFileName(appPath));
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);

            try
            {
                long bytes = 0;
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { bytes += new FileInfo(f).Length; } catch { }
                }

                key.SetValue("EstimatedSize", (int)Math.Max(1, bytes / 1024), RegistryValueKind.DWord);
            }
            catch { }

            try { key.SetValue("URLInfoAbout", "https://github.com/", RegistryValueKind.String); } catch { }
        });

        SetupLog.Info("安装", $"全部完成 dir={dir}");
        progress(1.0, "完成。");
    }

    /// <summary>改名前的捷徑指向已不存在的執行檔，升級時一併移除。</summary>
    private static void RemoveOldLink(string folder)
    {
        try { File.Delete(Path.Combine(folder, InstallLayout.OldLinkName)); } catch { }
    }

    /// <summary>
    /// 建 .lnk。以前只用 WScript.Shell（WSH 被系统禁用时它返回 null，于是"什么都没建、也不报错"）。
    /// 现在先用 IShellLink，失败了再退回 WScript，最后校验文件是否真的存在。
    /// </summary>
    private static bool CreateShortcut(string lnkPath, string target, string workDir)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(lnkPath)!);

            var link = (IShellLinkW)new ShellLinkCoClass();
            link.SetPath(target);
            link.SetWorkingDirectory(workDir);
            link.SetDescription("聲淵");
            link.SetIconLocation(target, 0);
            ((IPersistFile)link).Save(lnkPath, true);

            if (File.Exists(lnkPath)) return true;
            SetupLog.Warn("安装", "IShellLink 没有写出文件，改用 WScript 再试 → " + lnkPath);
        }
        catch (Exception ex)
        {
            SetupLog.Warn("安装", "IShellLink 建快捷方式失败，改用 WScript：" + ex.Message);
        }

        try
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            if (t is null)
            {
                SetupLog.Error("安装", "系统里没有 WScript.Shell（WSH 可能被禁用），快捷方式建不出来");
                return false;
            }
            dynamic shell = Activator.CreateInstance(t)!;
            dynamic lnk = shell.CreateShortcut(lnkPath);
            lnk.TargetPath = target;
            lnk.WorkingDirectory = workDir;
            lnk.IconLocation = target;
            lnk.Description = "聲淵";
            lnk.Save();
        }
        catch (Exception ex)
        {
            SetupLog.Error("安装", "WScript 建快捷方式也失败", ex);
            return false;
        }

        return File.Exists(lnkPath);
    }

    // ── IShellLink 互操作（不依赖 WSH）─────────────────────
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkCoClass { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
