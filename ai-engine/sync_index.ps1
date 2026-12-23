<#
.SYNOPSIS
    雙向同步本機的 AI 索引（%LOCALAPPDATA%\SounDrawde\ai\index）與 Dropbox 中轉目錄（避免直接讀寫雲端同步檔造成鎖檔或損壞）。

.EXAMPLE
    .\sync_index.ps1 -Direction push
    .\sync_index.ps1 -Direction pull
    .\sync_index.ps1 -Direction push -DryRun
#>
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('push', 'pull')]
    [string]$Direction,

    [string]$DropboxIndexDir = "D:\Dropbox\SounDrawde-Sync\index_full",

    [switch]$Force,

    [switch]$DryRun
)

$ErrorActionPreference = "Stop"

$localDir = Join-Path $env:LOCALAPPDATA "SounDrawde\ai\index"
if ($Direction -eq 'push') {
    $src = $localDir
    $dst = $DropboxIndexDir
    $label = "推送至 Dropbox"
} else {
    $src = $DropboxIndexDir
    $dst = $localDir
    $label = "從 Dropbox 拉取至本地"
}

Write-Host "==> AI 索引同步：$label" -ForegroundColor Cyan
Write-Host "    來源：$src"
Write-Host "    目標：$dst"
if ($DryRun) {
    Write-Host "    模式：DryRun（僅預覽，不實際寫入）" -ForegroundColor Yellow
}

# ── 防呆 1：行程佔用檢查（絕不強殺） ────────────────────────────────
$pyProcs = Get-CimInstance Win32_Process -Filter "Name='python.exe' OR Name='pythonw.exe'" -ErrorAction SilentlyContinue
if ($Direction -eq 'push') {
    $indexing = $pyProcs | Where-Object { $_.CommandLine -and $_.CommandLine -match 'index\.py' }
    if ($indexing) {
        Write-Host ""
        Write-Host "[中止] 偵測到 index.py 正在執行中，索引檔案可能正在寫入。" -ForegroundColor Red
        Write-Host "       請等 AI 索引更新完成後再推送。" -ForegroundColor Yellow
        exit 1
    }
} else {
    $busyPy = $pyProcs | Where-Object { $_.CommandLine -and ($_.CommandLine -match 'server\.py' -or $_.CommandLine -match 'index\.py') }
    $busyApp = Get-Process -Name "聲淵", "音匣", "SoundVault.App" -ErrorAction SilentlyContinue
    if ($busyPy -or $busyApp) {
        Write-Host ""
        Write-Host "[中止] 偵測到聲淵或 AI 引擎（server.py / index.py）正在執行中。" -ForegroundColor Red
        Write-Host "       為避免覆蓋使用中的索引，請先手動關閉聲淵後再拉取。" -ForegroundColor Yellow
        exit 1
    }
}

# ── 防呆 2：來源完整性與空目錄保護 ────────────────────────────────
$requiredFiles = @(
    "glap\embeddings.npy",
    "clap2\embeddings.npy",
    "dasheng\embeddings.npy",
    "file_stats.json"
)

if (-not (Test-Path -LiteralPath $src -PathType Container)) {
    Write-Host ""
    Write-Host "[中止] 找不到來源資料夾：$src" -ForegroundColor Red
    exit 2
}

$missingOrEmpty = @()
foreach ($rel in $requiredFiles) {
    $full = Join-Path $src $rel
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
        $missingOrEmpty += "$rel（不存在）"
    } else {
        $len = (Get-Item -LiteralPath $full -Force).Length
        if ($len -le 0) {
            $missingOrEmpty += "$rel（檔案為 0 byte）"
        }
    }
}

if ($missingOrEmpty.Count -gt 0) {
    Write-Host ""
    Write-Host "[中止] 來源索引不完整，已攔截鏡像以防覆蓋毀損：" -ForegroundColor Red
    foreach ($m in $missingOrEmpty) {
        Write-Host "       - $m" -ForegroundColor Red
    }
    exit 2
}

# ── 防呆：單庫與多庫的索引路徑寫法不同，不可互相覆蓋（與聲淵的 IsSameLayout 一致） ──
if ((Test-Path -LiteralPath (Join-Path $dst "file_stats.json")) -and
    ((Test-Path -LiteralPath (Join-Path $src "libraries.json")) -ne (Test-Path -LiteralPath (Join-Path $dst "libraries.json")))) {
    Write-Host ""
    Write-Host "[中止] 兩邊的 AI 索引格式不同（單一音效庫與多音效庫），不能互相覆蓋。" -ForegroundColor Red
    exit 2
}

# ── 防呆 3：防舊蓋新保護 ─────────────────────────────────────────
function Get-LatestIndexTimeUtc {
    param([string]$Root)
    $times = @()
    foreach ($rel in $requiredFiles) {
        $full = Join-Path $Root $rel
        if (Test-Path -LiteralPath $full -PathType Leaf) {
            $times += (Get-Item -LiteralPath $full -Force).LastWriteTimeUtc
        }
    }
    if ($times.Count -eq 0) { return $null }
    return ($times | Measure-Object -Maximum).Maximum
}

$dstStats = Join-Path $dst "file_stats.json"
if ((Test-Path -LiteralPath $dstStats -PathType Leaf) -and -not $Force) {
    $srcTime = Get-LatestIndexTimeUtc -Root $src
    $dstTime = Get-LatestIndexTimeUtc -Root $dst
    if ($null -ne $srcTime -and $null -ne $dstTime -and ($dstTime - $srcTime).TotalSeconds -gt 2) {
        Write-Host ""
        Write-Host "[警告] 目標端的索引比來源端更新！" -ForegroundColor Yellow
        Write-Host ("       來源最新時間（本機）：{0}" -f $srcTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))
        Write-Host ("       目標最新時間（本機）：{0}" -f $dstTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))
        if ($DryRun) {
            Write-Host "       （DryRun 模式下僅提示，繼續預覽）" -ForegroundColor Yellow
        } else {
            $ans = Read-Host "若仍要以較舊的來源覆蓋目標，請輸入 YES（其他任意鍵中止）"
            if ($ans -cne "YES") {
                Write-Host "[中止] 已取消同步，未變更任何檔案。" -ForegroundColor Cyan
                exit 3
            }
        }
    }
}

# ── 同步核心：robocopy /MIR ──────────────────────────────────────
if (-not $DryRun -and -not (Test-Path -LiteralPath $dst -PathType Container)) {
    New-Item -ItemType Directory -Path $dst -Force | Out-Null
}

$roboArgs = @(
    $src,
    $dst,
    "/MIR",
    "/R:2",
    "/W:2",
    "/NP",
    "/NDL",
    "/XF", "_update_status.json", "errors.log", "*.tmp"
)
if ($DryRun) {
    $roboArgs += "/L"
}

$sw = [System.Diagnostics.Stopwatch]::StartNew()
& robocopy @roboArgs | Out-Host
$rc = $LASTEXITCODE
$sw.Stop()

if ($rc -ge 8) {
    Write-Host ""
    Write-Host ("[失敗] robocopy 結束碼：{0}（耗時 {1:N1} 秒）" -f $rc, $sw.Elapsed.TotalSeconds) -ForegroundColor Red
    exit $rc
}

Write-Host ""
Write-Host ("[完成] {0}成功（robocopy 結束碼：{1}，耗時 {2:N1} 秒）" -f $label, $rc, $sw.Elapsed.TotalSeconds) -ForegroundColor Green
if ($Direction -eq 'push' -and -not $DryRun) {
    Write-Host "       請等 Dropbox 圖示顯示同步完成（打勾）後，再於另一台電腦執行「從Dropbox拉取AI索引.bat」。" -ForegroundColor Cyan
}
exit 0
