# 一键构建：主程序文件夹 + 安装包，产物在 _local\dist\
# v1.0.4.4：主程序从"单文件 exe"改成"文件夹"；安装包内嵌 payload.zip，装出来也是文件夹
# 用法：  .\build.ps1 -Version 1.0.4.4
#         .\build.ps1 -Version 1.0.4.4 -SkipInstaller
param(
    [string]$Version = "1.2.1",
    [switch]$SkipInstaller,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$root  = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist  = Join-Path $root "_local\dist"
$build = Join-Path $root "_local\build"
$appDir = Join-Path $dist "app"
$zip   = Join-Path $build "payload.zip"
$setupDir = Join-Path $build "setup"

# ── ⓪a 紅線防呆閘門（不依賴人工記憶）────────────────────────
Write-Host "==> 紅線防呆檢查" -ForegroundColor Cyan
$aiCfg = Join-Path $root "ai-engine\config.json"
if (Test-Path $aiCfg) {
    throw "紅線攔截：發現 ai-engine\config.json（會導致 AI 退回單庫模式）。請先移除後再建置。"
}
if (-not $PSBoundParameters.ContainsKey('Version')) {
    $verChecks = @(
        @{ Path = "src\SoundVault.App\SoundVault.App.csproj";           Pattern = '<Version>([^<]+)</Version>' },
        @{ Path = "src\SoundVault.Setup\SoundVault.Setup.csproj";       Pattern = '<Version>([^<]+)</Version>' },
        @{ Path = "src\SoundVault.Uninstall\SoundVault.Uninstall.csproj"; Pattern = '<Version>([^<]+)</Version>' },
        @{ Path = "src\SoundVault.Setup\SetupWindow.xaml";              Pattern = 'x:Name="SideVersion"\s+Text="v([^"]+)"' }
    )
    $verMismatch = @()
    foreach ($vc in $verChecks) {
        $fullPath = Join-Path $root $vc.Path
        if (-not (Test-Path $fullPath)) {
            $verMismatch += "$($vc.Path) (檔案不存在)"
            continue
        }
        $content = [System.IO.File]::ReadAllText($fullPath, [System.Text.Encoding]::UTF8)
        $m = [regex]::Match($content, $vc.Pattern)
        if (-not $m.Success) {
            $verMismatch += "$($vc.Path) (找不到版本欄位)"
        } elseif ($m.Groups[1].Value -ne $Version) {
            $verMismatch += "$($vc.Path) = $($m.Groups[1].Value)（預期 $Version）"
        }
    }
    if ($verMismatch.Count -gt 0) {
        throw ("紅線攔截：版本號與 build.ps1 ($Version) 不一致：`n  - " + ($verMismatch -join "`n  - "))
    }
}
Write-Host "    紅線防呆檢查通過 (v$Version)" -ForegroundColor Green

# ── ⓪ UI 规范检查（硬门槛不为 0 就停，别把"草台"打进安装包）───
Write-Host "==> UI 规范检查" -ForegroundColor Cyan
$audit = Join-Path $root "tools\ui-audit\ui-audit.py"
if (Test-Path $audit) {
    $py = Get-Command python -ErrorAction SilentlyContinue
    if ($py) {
        & python $audit
        if ($LASTEXITCODE -ne 0) {
            $report = Join-Path $root "tools\ui-audit\out\ui-audit.txt"
            throw "UI 规范检查未通过（硬门槛不为 0）。报告：$report"
        }
        Write-Host "    UI 检查通过" -ForegroundColor Green
    }
    else { Write-Host "    没装 python，跳过 UI 检查" -ForegroundColor Yellow }
}
if (-not $SkipTests) {
    Write-Host "==> 单元测试闸门" -ForegroundColor Cyan
    $testProj = Join-Path $root "tests\SoundVault.Tests\SoundVault.Tests.csproj"
    if (Test-Path $testProj) {
        dotnet run --project $testProj -c Release --nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "unit tests failed" }
        Write-Host "    单元测试通过" -ForegroundColor Green
    }
}
Write-Host "==> 清理输出" -ForegroundColor Cyan
if (Test-Path $build) { Remove-Item $build -Recurse -Force }
if (Test-Path $appDir) { Remove-Item $appDir -Recurse -Force }
if (Test-Path $dist) {
    Get-ChildItem $dist -File | Where-Object { $_.Name -like "patch-*.zip" -or $_.Name -like "SoundVault-*-Setup.exe" -or $_.Name -like "SounDrawde-*-Setup.exe" } | Remove-Item -Force
}
New-Item -ItemType Directory -Path $build -Force | Out-Null

# ── ① 主程序：文件夹形式（不再单文件）─────────────────────
# 框架依赖发布（1.0.4.5）：运行时由系统提供，安装目录只剩我们自己的文件
$common = @(
    "-c", "Release",
    "-p:SelfContained=false",
    "-p:RollForward=LatestMajor",
    "-p:PublishSingleFile=false",
    "-p:Version=$Version"
)

Write-Host "==> 构建主程序 (v$Version)" -ForegroundColor Cyan
dotnet publish (Join-Path $root "src\SoundVault.App") @common -o $appDir | Out-Host
if ($LASTEXITCODE -ne 0) { throw "main app build failed" }

Move-Item (Join-Path $appDir "SoundVault.App.exe") (Join-Path $appDir "聲淵.exe") -Force

# ── ①b 整理发布目录（1.0.4.5）：依赖进 lib\、原生进 runtime\、符号进 symbols\、文档进 docs\ ──
Write-Host "==> 整理发布目录" -ForegroundColor Cyan

$libDir = Join-Path $appDir "lib"
$rtDir  = Join-Path $appDir "runtime"
$symDir = Join-Path $appDir "symbols"
$docDir = Join-Path $appDir "docs"

foreach ($d in @($libDir, $rtDir, $symDir, $docDir)) {
    New-Item -ItemType Directory -Force -Path $d | Out-Null
}

# 我们自己的受管依赖（运行时自带的 System.* / Presentation* 等必须留在根目录，挪走起不来）
foreach ($pat in @('NAudio*.dll', 'NVorbis*.dll', 'Microsoft.Data.Sqlite.dll', 'SQLitePCLRaw*.dll', 'TinyPinyin.dll')) {
    Get-ChildItem $appDir -File -Filter $pat | Move-Item -Destination $libDir -Force
}

# ── AI 引擎程式（不含 config.json、.venv、索引與開發用工具；Python 與模型由使用者在聲淵裡下載）──
$aiSrc = Join-Path $root "ai-engine"
$aiDst = Join-Path $appDir "ai-engine"
New-Item -ItemType Directory -Force -Path $aiDst | Out-Null
foreach ($f in @('engine_core.py', 'index.py', 'server.py', 'verify_install.py', 'packages.lock.json')) {
    Copy-Item (Join-Path $aiSrc $f) $aiDst -Force
}

# 调试符号
Get-ChildItem $appDir -File | Where-Object { $_.Extension -in '.pdb', '.xml' } | Move-Item -Destination $symDir -Force

# 文档（v1.0.4\ 下的 md 拷进安装目录，卸载时一起删）
$docSource = $root      # 1.0.4 起：文档就在版本根目录里（和 v1.0.3 一样）
foreach ($doc in @('使用说明书.md', '更新说明.md', '测试说明书.md', 'LICENSE')) {
    $p = Join-Path $docSource $doc
    if (Test-Path $p) { Copy-Item $p $docDir -Force }
}

@"
聲淵 —— 目录结构说明

  聲淵.exe            启动入口
  SoundVault.App.dll  主程序（含界面资源）
  lib\                程序依赖（音频、数据库、拼音）
  runtimes\win-x64\   原生库（SQLite e_sqlite3.dll）
  ai-engine\          AI 引擎程式（Python 與模型在「設定 → AI 與語意」下載，放在資料資料夾的 ai\）
  symbols\            调试符号（.pdb，可删，不影响运行）
  docs\               说明书（若有随附时存在）

標準版：從 Windows「應用程式」或「解除安裝.exe」解除安裝；設定與索引在 %LOCALAPPDATA%\SounDrawde，會保留。
可攜版：資料夾裡有 portable.txt，設定、索引、快取和日誌都在 data\；不用時直接刪除整個資料夾。
"@ | Set-Content -Path (Join-Path $appDir 'README.txt') -Encoding UTF8

# 只留 win-x64 的原生资源（框架依赖发布默认会带 browser-wasm / arm64 / x86，用不上，白占 ~6 MB）
$runtimes = Join-Path $appDir "runtimes"
if (Test-Path $runtimes) {
    Get-ChildItem $runtimes -Directory | Where-Object { $_.Name -ne 'win-x64' } | Remove-Item -Recurse -Force
}

# 清掉空目录（runtime\、docs\ 没有内容时清掉）
foreach ($d in @($rtDir, $runtimes, $docDir)) {
    if ((Test-Path $d) -and ((Get-ChildItem $d -Recurse -File | Measure-Object).Count -eq 0)) {
        Remove-Item $d -Recurse -Force
    }
}
function Count-Files([string]$dir) {
    if (-not (Test-Path $dir)) { return 0 }
    return (Get-ChildItem $dir -Recurse -File | Measure-Object).Count
}

$libN = Count-Files $libDir
$rtN  = Count-Files $rtDir
$symN = Count-Files $symDir
$docN = Count-Files $docDir
Write-Host ("    lib={0}  runtime={1}  symbols={2}  docs={3}" -f $libN, $rtN, $symN, $docN) -ForegroundColor DarkGray

$files = (Get-ChildItem $appDir -Recurse -File | Measure-Object).Count
$size  = [math]::Round(((Get-ChildItem $appDir -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 1)
Write-Host ("    程序文件夹 {0} 个文件，{1} MB" -f $files, $size) -ForegroundColor DarkGray

# ── ①c 独立卸载器（1.0.4.5）：单文件 ~264 KB，不再把自己复制成卸载器 ──
Write-Host "==> 构建卸载器" -ForegroundColor Cyan

$uninstallerOut = Join-Path $root "_local\build\uninstaller"
if (Test-Path $uninstallerOut) { Remove-Item $uninstallerOut -Recurse -Force }

dotnet publish (Join-Path $root "src\SoundVault.Uninstall") `
    -c Release -p:SelfContained=false -p:PublishSingleFile=true `
    -p:Version=$Version -o $uninstallerOut | Out-Host

if ($LASTEXITCODE -ne 0) { throw "uninstaller build failed" }

$unExe = Join-Path $uninstallerOut "解除安裝.exe"
if (-not (Test-Path $unExe)) { throw "卸载器没有生成：$unExe" }

Copy-Item $unExe (Join-Path $appDir "解除安裝.exe") -Force
Write-Host ("    卸载器 {0} KB" -f [math]::Round((Get-Item $unExe).Length / 1KB, 0)) -ForegroundColor DarkGray

# ── ①d 增量更新（1.0.4.5）：清单 + 与上一版目录的补丁 ──
Write-Host "==> 增量更新产物" -ForegroundColor Cyan

$patchProj = Join-Path $root "src\SoundVault.Patch"
$patchOut  = Join-Path $root "_local\build\patch"

if (Test-Path $patchProj) {
    dotnet publish $patchProj -c Release -p:SelfContained=false -o $patchOut | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "patch tool build failed" }
    $patchExe = Join-Path $patchOut "SoundVault.Patch.dll"

    # ① 清单：装好的目录自己带着，下次才能算"哪些文件变了"
    dotnet $patchExe manifest --dir $appDir --out (Join-Path $appDir "manifest.json") | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "patch manifest failed" }

    # ② 与上一版对比出补丁（拿 _local\dist\app-prev 当上一版，没有就跳过）
    $prev = Join-Path $dist "app-prev"

    if (Test-Path $prev) {
        dotnet $patchExe create --from $prev --to $appDir --out (Join-Path $dist "patch-$Version.zip") | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "patch create failed" }
    }
    else {
        Write-Host "    没有上一版目录（_local\dist\app-prev），跳过补丁生成" -ForegroundColor DarkGray
    }
}
# ── ② 打包 payload.zip（安装包内嵌它）────────────────────
Write-Host "==> 打包 payload.zip" -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $appDir "*") -DestinationPath $zip -CompressionLevel Optimal
Write-Host ("    payload.zip = {0} MB" -f [math]::Round((Get-Item $zip).Length / 1MB, 1)) -ForegroundColor DarkGray

# ── ③ 安装包：自己也是单文件（内嵌 zip）──────────────────
if (-not $SkipInstaller) {
    Write-Host "==> 构建安装包" -ForegroundColor Cyan

    # 自带运行时 + 单文件：目标电脑可能还没有 .NET，安装包自己必须先跑得起来，才能替它下载安装
    dotnet publish (Join-Path $root "src\SoundVault.Setup") `
        -c Release -r win-x64 -p:SelfContained=true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=embedded `
        -p:Version=$Version `
        -o $setupDir | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "installer build failed" }

    $setupExe = Join-Path $setupDir "聲淵安裝程式.exe"
    if (!(Test-Path $setupExe)) { throw "安装包没生成：$setupExe" }

    # Release 附件用纯英文名（中文名在 GitHub 上会被转义）
    Copy-Item $setupExe (Join-Path $dist "SounDrawde-$Version-Setup.exe") -Force
}

Write-Host ""
Write-Host "==> 完成" -ForegroundColor Green
Get-ChildItem $dist -File | Select-Object Name, @{ n = "MB"; e = { [math]::Round($_.Length / 1MB, 1) } } | Format-Table -AutoSize
Write-Host ("便携版（整个文件夹复制走就能用）：" + $appDir) -ForegroundColor DarkGray