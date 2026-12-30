# 发布一个 release：打包 Windows 单文件、生成更新清单、上传到 GitHub 与 Gitea。
#
# 本脚本解决「检查更新 → 直接下载并全量更新」功能对发布侧的三项要求：
#   ① 版本号与 tag 必须一致  —— 否则客户端会陷入更新循环（装了新版仍报旧版号）
#   ② 必须提供 update-manifest.json —— 客户端靠它拿到确切文件名与 SHA256
#   ③ 资产命名保持一致      —— 兜底挑包按「同时含 win-x64 与 .zip」匹配
#
# 用法：
#   .\tools\release.ps1 -Tag v1.4.0                # 校验 + 打包 + 生成清单（不上传）
#   .\tools\release.ps1 -Tag v1.4.0 -Upload        # 再上传到两个源
#   .\tools\release.ps1 -Tag v1.4.0 -Upload -SkipBuild   # 只重新上传已有产物
#
# 凭据（上传时需要，从环境变量读，**不写进仓库**）：
#   GITHUB_TOKEN   —— GitHub PAT，需要 repo 权限
#   GITEA_TOKEN    —— Gitea 访问令牌
param(
    [Parameter(Mandatory = $true)][string]$Tag,
    [string]$Runtime = 'win-x64',
    # 发布模式。默认 trim —— 必须与**历史 release 的构建方式一致**：
    # 历史 release 的 exe 是 41.5 MB，对应 publish.ps1 的 trim 模式；
    # single 模式同样是单文件、却是 101.3 MB（未裁剪），更新包会大约 2.4 倍
    # （17.2 MB → 42.6 MB）。两者都是「内含单个 exe」的单文件发布、格式一致，
    # 只是体积差很多，所以这里固定用 trim。
    [ValidateSet('single', 'trim')]
    [string]$Mode = 'trim',
    [switch]$Upload,
    [switch]$SkipBuild,
    # 发成预发布版（prerelease）。客户端默认**不接收**预发布版，
    # 需要在「设置 → 关于」勾选「接收预发布版更新」才看得到，因此不会打扰正式版用户。
    # tag 形如 v1.4.0-pre，版本号仍需与 tag 去掉 v 后一致。
    [switch]$Prerelease,
    # Android APK 路径（可选）。指定后会按 `UniversityTodos-<tag>-android.apk` 归档、
    # 登记进更新清单的 android 字段，并随 -Upload 一起上传到两个源。
    # Android 客户端检查更新时会读取该条目，下载并校验后调起系统安装器。
    [string]$AndroidApk = '',
    # Windows 安装包路径（可选）。不参与应用内更新链路（客户端仍用 zip），
    # 只作为 release 里的「首次安装」入口；按 `UniversityTodos-<tag>-Setup.exe` 归档并上传。
    [string]$Installer = '',
    # Linux x64 压缩包路径（可选）。指定后会按 `UniversityTodos-<tag>-linux-x64.tar.gz` 归档、
    # 登记进更新清单的 linux 字段，并随 -Upload 一起上传到两个源。
    [string]$LinuxTarGz = '',
    # 一键并行构建全平台产物：先预编共享库，再并行打包桌面端（win-x64 trim+R2R）与 Android APK，随后生成 NSIS 安装包与 Linux x64 tar.gz。
    [switch]$BuildAll,
    # 允许在工作区存在未提交改动时执行 -Upload（默认拦住脏工作区避免把未跟踪/半成品打进公开发版）。
    [switch]$AllowDirty
)

$ErrorActionPreference = 'Stop'
# 创建/上传时使用的预发布标志（贯穿 GitHub 与 Gitea 两段）。
$prereleaseFlag = [bool]$Prerelease
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

# ---- ① 版本号一致性：Tag 与 Directory.Build.props 必须相同 ----
# 这是本项目最容易踩的坑：版本号原先只写在共享项目里，桌面头用的是默认 1.0.0，
# 导致 exe 的版本信息与 tag 对不上。现在版本号集中在 Directory.Build.props。
$cleanTag = $Tag.TrimStart('v', 'V')
$propsPath = Join-Path $root 'Directory.Build.props'
if (-not (Test-Path $propsPath)) {
    Write-Host "== 找不到 $propsPath（版本号的唯一事实来源）==" -ForegroundColor Red
    exit 1
}
$m = Select-String -Path $propsPath -Pattern '<Version>([^<]+)</Version>'
if (-not $m) {
    Write-Host '== Directory.Build.props 里没有 <Version> ==' -ForegroundColor Red
    exit 1
}
$propsVersion = $m.Matches[0].Groups[1].Value.Trim()

# 比较前归一化：去掉 v 前缀与构建元数据（+sha），保留预发布后缀（-pre），
# 防止 <Version>1.9.1</Version> 与 -Tag v1.9.1-pre 被误判为一致。
function Get-NormalizedVersion {
    param([string]$Raw)
    $v = $Raw.Trim()
    if ($v.StartsWith('v') -or $v.StartsWith('V')) { $v = $v.Substring(1) }
    $plus = $v.IndexOf('+'); if ($plus -ge 0) { $v = $v.Substring(0, $plus) }
    return $v.Trim()
}
$normProps = Get-NormalizedVersion $propsVersion
$normTag = Get-NormalizedVersion $cleanTag

Write-Host "== 版本校验 ==" -ForegroundColor Cyan
Write-Host "   Tag                    : $Tag"
Write-Host "   Directory.Build.props  : $propsVersion"

if ($normProps -ne $normTag) {
    Write-Host ''
    Write-Host "   版本号不一致！请先把 Directory.Build.props 的 <Version> 改为 $cleanTag" -ForegroundColor Red
    Write-Host '   不改的话：客户端装了新版仍报旧版号 → 每次检查都提示有更新（更新循环）。' -ForegroundColor Yellow
    exit 1
}
Write-Host '   一致 ✓' -ForegroundColor Green

if ($Upload -and -not $AllowDirty) {
    $dirty = & git status --porcelain --untracked-files=no
    if ($dirty) {
        Write-Host '== 检测到已跟踪文件有未提交改动，已中止上传（如确认要带脏工作区发布请追加 -AllowDirty）==' -ForegroundColor Red
        $dirty | Select-Object -First 15 | Write-Host
        exit 1
    }
}

# ---- ② 打包 ----
$pkgDir = Join-Path $root "publish\UniversityTodos-$Tag-$Runtime"
$zipName = "UniversityTodos-$Tag-$Runtime.zip"
$zipPath = Join-Path $root "publish\$zipName"

if (-not $SkipBuild) {
    if ($BuildAll) {
        Write-Host ''
        Write-Host "== 并行构建全平台产物（Desktop $Mode/$Runtime + Android arm64 + Linux x64 / $cleanTag）==" -ForegroundColor Cyan

        # ① 先统一还原并预编共享库（UniversityTodos.Core + UniversityTodos），避免并行发布时争抢同一份 obj\Release。
        Write-Host '   [1/4] 还原并预编共享库（Core + UI）…' -ForegroundColor DarkCyan
        $deskRestoreArgs = @('restore', 'UniversityTodos.Desktop\UniversityTodos.Desktop.csproj', '-r', $Runtime, '-p:Configuration=Release', '-v', 'minimal')
        if ($Mode -eq 'trim') {
            $deskRestoreArgs += @('-p:PublishTrimmed=true', '-p:PublishReadyToRun=true', '-p:PublishSingleFile=true')
        }
        dotnet @deskRestoreArgs
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        dotnet restore UniversityTodos.Android\UniversityTodos.Android.csproj -p:Configuration=Release -v minimal
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        dotnet build UniversityTodos\UniversityTodos.csproj -c Release --no-restore -p:Version=$cleanTag -v minimal
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        # ② 并行启动桌面端发布与 Android APK 发布（两者均跳过重复编译共享项目引用）。
        Write-Host '   [2/4] 并行构建桌面单文件（trim+R2R）与 Android APK…' -ForegroundColor DarkCyan
        $deskLog = Join-Path $env:TEMP "utodo-release-desk-$cleanTag.log"
        $andLog  = Join-Path $env:TEMP "utodo-release-android-$cleanTag.log"
        $publishScript = Join-Path $PSScriptRoot 'publish.ps1'

        $deskJob = Start-Job -ScriptBlock {
            param($script, $mode, $rt, $ver, $log)
            & $script -Mode $mode -Runtime $rt -Configuration Release -Version $ver -NoPdb -NoBuildRefs *> $log
            return $LASTEXITCODE
        } -ArgumentList $publishScript, $Mode, $Runtime, $cleanTag, $deskLog

        $andJob = Start-Job -ScriptBlock {
            param($rootDir, $ver, $log)
            Set-Location $rootDir
            dotnet publish UniversityTodos.Android\UniversityTodos.Android.csproj -c Release -f net10.0-android --no-restore -p:BuildProjectReferences=false -p:Version=$ver -v minimal *> $log
            return $LASTEXITCODE
        } -ArgumentList $root, $cleanTag, $andLog

        Wait-Job -Job $deskJob, $andJob | Out-Null
        $deskExit = Receive-Job -Job $deskJob
        $andExit  = Receive-Job -Job $andJob
        Remove-Job -Job $deskJob, $andJob -Force

        if ($deskExit -ne 0) {
            Write-Host '== 桌面端发布失败，输出最后 40 行日志 ==' -ForegroundColor Red
            Get-Content $deskLog -Tail 40 | Write-Host
            exit $deskExit
        }
        if ($andExit -ne 0) {
            Write-Host '== Android 发布失败，输出最后 40 行日志 ==' -ForegroundColor Red
            Get-Content $andLog -Tail 40 | Write-Host
            exit $andExit
        }
        Write-Host '   桌面端与 Android APK 并行构建均已成功 ✓' -ForegroundColor Green

        # ③ 清理可能的 WebView2 缓存并构建 NSIS 安装包
        $src = Join-Path $root (Join-Path 'publish' $Mode)
        Get-ChildItem $src -Directory -Filter '*.WebView2' -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force
        Write-Host '   [3/4] 生成 Windows NSIS 安装包…' -ForegroundColor DarkCyan
        & (Join-Path $PSScriptRoot 'build-installer.ps1') -Version $cleanTag
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        if (-not $Installer) {
            $Installer = Join-Path $root "publish\UniversityTodos-Setup-$cleanTag.exe"
        }
        if (-not $AndroidApk) {
            $AndroidApk = Join-Path $root 'UniversityTodos.Android\bin\Release\net10.0-android\publish\com.CompanyName.UniversityTodos-Signed.apk'
        }

        # ④ 交叉构建 Linux x64 单文件并打包为 .tar.gz（内含可执行文件 + 图标 + .desktop 快捷方式模板 + 使用说明）
        if (-not $LinuxTarGz) {
            Write-Host '   [4/4] 交叉构建 Linux x64 单文件并生成 tar.gz…' -ForegroundColor DarkCyan
            & (Join-Path $PSScriptRoot 'publish.ps1') -Mode $Mode -Runtime 'linux-x64' -Configuration Release -Version $cleanTag -NoPdb -OnlineRestore
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

            $linuxSrc = Join-Path $root "publish\$Mode-linux-x64"
            $linuxBin = Join-Path $linuxSrc 'UniversityTodos.Desktop'
            if (-not (Test-Path $linuxBin)) {
                Write-Host "== Linux 发布目录里找不到可执行文件：$linuxBin ==" -ForegroundColor Red
                exit 1
            }

            $linuxPkgDirName = "UniversityTodos-$Tag-linux-x64"
            $linuxPkgDir = Join-Path $root "publish\$linuxPkgDirName"
            if (Test-Path $linuxPkgDir) { Remove-Item $linuxPkgDir -Recurse -Force }
            New-Item -ItemType Directory -Force -Path $linuxPkgDir | Out-Null

            Copy-Item $linuxBin (Join-Path $linuxPkgDir 'UniversityTodos.Desktop') -Force
            foreach ($soFile in (Get-ChildItem $linuxSrc -File -Filter '*.so*' -ErrorAction SilentlyContinue)) {
                Copy-Item $soFile.FullName (Join-Path $linuxPkgDir $soFile.Name) -Force
            }
            $iconPng = Join-Path $root 'UniversityTodos\Assets\app.png'
            if (Test-Path $iconPng) {
                Copy-Item $iconPng (Join-Path $linuxPkgDir 'app.png') -Force
            }

            $desktopEntry = @(
                '[Desktop Entry]',
                'Type=Application',
                'Name=大学事项综合待办',
                'Name[en]=UniversityTodos',
                'Comment=高校作业、课表、考试与公告一站式待办工具',
                'Exec=./UniversityTodos.Desktop',
                'Icon=./app.png',
                'Terminal=false',
                'Categories=Education;Utility;'
            ) -join "`n"
            [System.IO.File]::WriteAllText((Join-Path $linuxPkgDir 'university-todos.desktop'), $desktopEntry + "`n", (New-Object System.Text.UTF8Encoding($false)))

            $linuxReadme = @(
                "UniversityTodos $Tag (Linux x64)",
                '',
                '运行方式：',
                '  1. 解压压缩包并进入目录：',
                "     tar -xzf UniversityTodos-$Tag-linux-x64.tar.gz && cd $linuxPkgDirName",
                '  2. 赋予可执行权限并启动：',
                '     chmod +x ./UniversityTodos.Desktop',
                '     ./UniversityTodos.Desktop',
                '',
                '说明：',
                '  - 本包为 .NET 10 自包含单文件构建，无需预装 .NET 运行时。',
                '  - 如使用应用内登录 WebView，桌面环境需安装 webkit2gtk（如 Ubuntu/Debian: sudo apt install libwebkit2gtk-4.1-0）。',
                '  - 数据默认保存在 ~/.local/share/UniversityTodos/，在程序旁新建空文件 portable.flag 可切换为便携模式。'
            ) -join "`n"
            [System.IO.File]::WriteAllText((Join-Path $linuxPkgDir 'README-Linux.txt'), $linuxReadme + "`n", (New-Object System.Text.UTF8Encoding($false)))

            $builtLinuxTar = Join-Path $root "publish\UniversityTodos-$Tag-linux-x64.tar.gz"
            if (Test-Path $builtLinuxTar) { Remove-Item $builtLinuxTar -Force }
            Push-Location (Join-Path $root 'publish')
            try {
                & tar -czf "UniversityTodos-$Tag-linux-x64.tar.gz" $linuxPkgDirName
                if ($LASTEXITCODE -ne 0) { throw "tar 打包失败，退出码 $LASTEXITCODE" }
            } finally {
                Pop-Location
            }
            $LinuxTarGz = $builtLinuxTar
            Write-Host "   Linux x64 打包完成 ✓" -ForegroundColor Green
        }
    } else {
        Write-Host ''
        Write-Host "== 打包（$Mode / $Runtime / $cleanTag）==" -ForegroundColor Cyan

        # publish.ps1 输出到 publish\<Mode>，再整理成带版本号的目录名，
        # 与实际 release 里的目录结构保持一致。
        & (Join-Path $PSScriptRoot 'publish.ps1') -Mode $Mode -Runtime $Runtime -Configuration Release -Version $cleanTag -NoPdb -OnlineRestore
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }

    $src = Join-Path $root (Join-Path 'publish' $Mode)
    if (Test-Path $pkgDir) { Remove-Item $pkgDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $pkgDir | Out-Null

    $exe = Get-ChildItem $src -Filter '*.exe' | Sort-Object Length -Descending | Select-Object -First 1
    if (-not $exe) {
        Write-Host '== 发布目录里没有 exe ==' -ForegroundColor Red
        exit 1
    }
    Copy-Item $exe.FullName $pkgDir

    # 关键：绝不把 WebView2 缓存打进包（实测 67 MB，且含本机登录 cookie）。
    $webview = Get-ChildItem $src -Directory -Filter '*.WebView2' -ErrorAction SilentlyContinue
    if ($webview) {
        Write-Host "   已排除 WebView2 缓存目录（$($webview.Count) 个）" -ForegroundColor Yellow
    }
} else {
    # -SkipBuild 重试上传时自动探测既有安装包与 Android APK，防止重写 update-manifest.json 时丢掉 android/installer 字段。
    if (-not $Installer) {
        $cand1 = Join-Path $root "publish\UniversityTodos-$Tag-Setup.exe"
        $cand2 = Join-Path $root "publish\UniversityTodos-Setup-$cleanTag.exe"
        if (Test-Path $cand1) { $Installer = $cand1 }
        elseif (Test-Path $cand2) { $Installer = $cand2 }
    }
    if (-not $AndroidApk) {
        $candApk = Join-Path $root "publish\UniversityTodos-$Tag-android.apk"
        if (Test-Path $candApk) { $AndroidApk = $candApk }
    }
    if (-not $LinuxTarGz) {
        $candLinux = Join-Path $root "publish\UniversityTodos-$Tag-linux-x64.tar.gz"
        if (Test-Path $candLinux) { $LinuxTarGz = $candLinux }
    }
}

# ---- 打包 zip（只含 exe）----
$exeInPkg = Get-ChildItem $pkgDir -Filter '*.exe' | Sort-Object Length -Descending | Select-Object -First 1
if (-not $exeInPkg) {
    Write-Host "== $pkgDir 里没有 exe，无法打包 ==" -ForegroundColor Red
    exit 1
}

# ---- ②.5 裁剪单文件启动冒烟闸门（防止 ILLink 裁掉动态 XAML / 资源导致更新后闪退）----
Write-Host ''
Write-Host "== 裁剪单文件启动冒烟校验（--selfcheck / --selfcheck-widget）==" -ForegroundColor Cyan
$smokeDir = Join-Path $env:TEMP ("utodo-smoke-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $smokeDir | Out-Null
try {
    $smokeExe = Join-Path $smokeDir $exeInPkg.Name
    Copy-Item $exeInPkg.FullName $smokeExe -Force
    New-Item -ItemType File -Path (Join-Path $smokeDir 'portable.flag') -Force | Out-Null

    foreach ($checkArg in @('--selfcheck', '--selfcheck-widget')) {
        $outTmp = Join-Path $smokeDir ("out-" + ($checkArg -replace '[^a-zA-Z0-9]', '_') + ".txt")
        $errTmp = Join-Path $smokeDir ("err-" + ($checkArg -replace '[^a-zA-Z0-9]', '_') + ".txt")
        $proc = Start-Process -FilePath $smokeExe -ArgumentList $checkArg -PassThru `
            -RedirectStandardOutput $outTmp -RedirectStandardError $errTmp
        $null = $proc.Handle # 确保 PowerShell 5.1 缓存退出句柄，WaitForExit 后可读到 ExitCode
        $exited = $proc.WaitForExit(25000)
        if ($exited) {
            $proc.WaitForExit()
            if ($proc.ExitCode -ne 0) {
                Write-Host "   [FAIL] $checkArg 退出码=$($proc.ExitCode)，中止发版！" -ForegroundColor Red
                if (Test-Path $errTmp) { Get-Content $errTmp -Tail 30 | Write-Host }
                if (Test-Path $outTmp) { Get-Content $outTmp -Tail 20 | Write-Host }
                exit 1
            }
            Write-Host "   [OK] $checkArg" -ForegroundColor Green
        } else {
            try { $proc.Kill() } catch { }
            $outText = if (Test-Path $outTmp) { "$((Get-Content $outTmp -Raw -ErrorAction SilentlyContinue))" } else { '' }
            $errText = if (Test-Path $errTmp) { "$((Get-Content $errTmp -Raw -ErrorAction SilentlyContinue))".Trim() } else { '' }
            if ($outText -match '=== Avalonia 告警/错误 ===' -and $outText -match '未发现绑定或 XAML 解析问题' -and [string]::IsNullOrWhiteSpace($errText)) {
                Write-Host "   [OK] $checkArg（自检零告警通过，已收口 Win32 单文件 ExitProcess ANGLE 退出阻塞）" -ForegroundColor Green
            } else {
                Write-Host "   [FAIL] $checkArg 超时（25s）且未通过零告警校验，中止发版！" -ForegroundColor Red
                if ($errText) { Write-Host $errText }
                if ($outText) { ($outText -split "`n" | Select-Object -Last 20) | Write-Host }
                exit 1
            }
        }
    }
} finally {
    Remove-Item $smokeDir -Recurse -Force -ErrorAction SilentlyContinue
}

if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

Write-Host ''
Write-Host "== 生成 $zipName ==" -ForegroundColor Cyan
Compress-Archive -Path $exeInPkg.FullName -DestinationPath $zipPath -CompressionLevel Optimal
$zipSize = (Get-Item $zipPath).Length
$zipHash = (Get-FileHash $zipPath -Algorithm SHA256).Hash

# ---- ③ 生成更新清单 ----
# 客户端优先读它：有了确切的文件名与 SHA256，就不必猜资产命名、也能校验完整性
# （实测 release 正文与 HTTP 头里都没有哈希，所以这份清单是校验的唯一来源）。
$manifest = [ordered]@{
    version = $cleanTag
    file    = $zipName
    sha256  = $zipHash
    size    = $zipSize
    entry   = $exeInPkg.Name
}

# Android APK（可选）：按统一命名归档并登记进清单。
# android 字段供 Android 客户端选包、校验并调起系统安装器，也供下载页/脚本使用。
$apkPath = $null
$apkName = $null
if ($AndroidApk) {
    if (-not (Test-Path $AndroidApk)) {
        Write-Host "== 指定的 Android APK 不存在：$AndroidApk ==" -ForegroundColor Red
        exit 1
    }
    $apkName = "UniversityTodos-$Tag-android.apk"
    $apkPath = Join-Path $root "publish\$apkName"
    if ([System.IO.Path]::GetFullPath($AndroidApk) -ne [System.IO.Path]::GetFullPath($apkPath)) {
        Copy-Item $AndroidApk $apkPath -Force
    }
    $manifest['android'] = [ordered]@{
        file   = $apkName
        sha256 = (Get-FileHash $apkPath -Algorithm SHA256).Hash
        size   = (Get-Item $apkPath).Length
    }
}

# Linux x64（可选）：按统一命名归档并登记进清单的 linux 字段。
$linuxPath = $null
$linuxName = $null
if ($LinuxTarGz) {
    if (-not (Test-Path $LinuxTarGz)) {
        Write-Host "== 指定的 Linux 压缩包不存在：$LinuxTarGz ==" -ForegroundColor Red
        exit 1
    }
    $linuxName = "UniversityTodos-$Tag-linux-x64.tar.gz"
    $linuxPath = Join-Path $root "publish\$linuxName"
    if ([System.IO.Path]::GetFullPath($LinuxTarGz) -ne [System.IO.Path]::GetFullPath($linuxPath)) {
        Copy-Item $LinuxTarGz $linuxPath -Force
    }
    $manifest['linux'] = [ordered]@{
        file   = $linuxName
        sha256 = (Get-FileHash $linuxPath -Algorithm SHA256).Hash
        size   = (Get-Item $linuxPath).Length
    }
}

$manifestPath = Join-Path $root 'publish\update-manifest.json'
$manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestPath -Encoding UTF8

# Windows 安装包（可选）：首次安装用，不进入更新链路。
$installerPath = $null
$installerName = $null
if ($Installer) {
    if (-not (Test-Path $Installer)) {
        Write-Host "== 指定的安装包不存在：$Installer ==" -ForegroundColor Red
        exit 1
    }
    $installerName = "UniversityTodos-$Tag-Setup.exe"
    $installerPath = Join-Path $root "publish\$installerName"
    if ([System.IO.Path]::GetFullPath($Installer) -ne [System.IO.Path]::GetFullPath($installerPath)) {
        Copy-Item $Installer $installerPath -Force
    }

    # 写进更新清单：应用内「下载安装版」据此拿到确切文件名与 SHA256。
    $manifest['installer'] = [ordered]@{
        file   = $installerName
        sha256 = (Get-FileHash $installerPath -Algorithm SHA256).Hash
        size   = (Get-Item $installerPath).Length
    }
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
}

Write-Host ''
Write-Host '== 产物 ==' -ForegroundColor Green
Write-Host "   程序     : $($exeInPkg.FullName) ($([math]::Round($exeInPkg.Length/1MB,1)) MB)"
Write-Host "   更新包   : $zipPath ($([math]::Round($zipSize/1MB,1)) MB)"
Write-Host "   SHA256   : $zipHash"
if ($installerPath) {
    Write-Host "   安装包   : $installerPath ($([math]::Round((Get-Item $installerPath).Length/1MB,1)) MB)"
}
if ($apkPath) {
    Write-Host "   Android  : $apkPath ($([math]::Round((Get-Item $apkPath).Length/1MB,1)) MB)"
}
if ($linuxPath) {
    Write-Host "   Linux    : $linuxPath ($([math]::Round((Get-Item $linuxPath).Length/1MB,1)) MB)"
}
Write-Host "   更新清单 : $manifestPath"
Write-Host ''
Write-Host '   请把下面这些文件作为同一个 release 的资产上传：' -ForegroundColor Yellow
Write-Host "     - $zipName"
if ($installerName) { Write-Host "     - $installerName" }
if ($apkName) { Write-Host "     - $apkName" }
if ($linuxName) { Write-Host "     - $linuxName" }
Write-Host "     - update-manifest.json"

# ---- ④ 上传（可选）----
if (-not $Upload) {
    Write-Host ''
    Write-Host '   （未指定 -Upload，跳过上传。加 -Upload 可自动上传到 GitHub 与 Gitea。）' -ForegroundColor Yellow
    exit 0
}

# 两个令牌都没有时，-Upload 什么也做不了；不能打印「完成」并返回 0（CI 会误判成功）。
if (-not $env:GITHUB_TOKEN -and -not $env:GITEA_TOKEN) {
    Write-Host '== 指定了 -Upload，但 GITHUB_TOKEN 与 GITEA_TOKEN 都没有设置：什么都没上传 ==' -ForegroundColor Red
    exit 1
}

$githubRepo = 'linpigeon/UniversityTodos'
$giteaApi = 'https://git.pigeon-lin.top/api/v1/repos/lin/UniversityTodos'
$giteaDownload = 'https://git.pigeon-lin.top/lin/UniversityTodos/releases/download'

# ---- ①.5 release 正文：从 CHANGELOG.md 抽取本版段落 + 追加下载表 ----
#
# 原先脚本**只发资产、不带正文**（`body` 字段根本没设），于是 release 页面上的说明是空的。
# 历史 release 里 v1.3.1 / v1.3.0 有正文，是因为它们早于本脚本、正文是手工粘贴的；
# 从脚本接管发版之后（v1.3.2 起）正文就全丢了——实测 v1.3.2 也是空的。
# 手写正文太容易漏，这里改成自动抽取，杜绝再次出现「release 说明空白」。
$changelogPath = Join-Path $root 'CHANGELOG.md'
$releaseBody = ''
if (Test-Path $changelogPath) {
    $cl = Get-Content $changelogPath -Encoding UTF8
    # 段落起点：`## <tag>` 形式的标题（tag 去掉 v 前缀，如 v1.4.0 -> 1.4.0）。
    # 用 ^## 而不是 ^# ：CHANGELOG 里 h1 是被 `>` 引用的说明块，真正的版本标题是 h2。
    $esc = [regex]::Escape($cleanTag)
    $startIdx = -1
    for ($i = 0; $i -lt $cl.Count; $i++) {
        if ($cl[$i] -match "^##\s+v?$esc(\s|（|\(|$)") { $startIdx = $i; break }
    }
    if ($startIdx -ge 0) {
        $endIdx = $cl.Count
        for ($i = $startIdx + 1; $i -lt $cl.Count; $i++) {
            if ($cl[$i] -match '^##\s') { $endIdx = $i; break }
        }
        $section = $cl[$startIdx..($endIdx - 1)]
        # 去掉段尾分隔线与空行：抽出来的段落后面通常跟着 `---`。
        while ($section.Count -gt 0) {
            $last = $section[-1].Trim()
            if ($last -eq '' -or $last -eq '---') { $section = $section[0..($section.Count - 2)] } else { break }
        }
        $releaseBody = ($section -join "`n").Trim()
    }
}

# 下载表：各版正文里都有的格式，这里按实际产物与哈希自动生成，避免手抄出错。
$dl = [System.Collections.Generic.List[string]]::new()
$dl.Add('')
$dl.Add('---')
$dl.Add('')
$dl.Add('### 下载')
$dl.Add('')
$dl.Add('| 平台 | 文件 | 说明 |')
$dl.Add('|---|---|---|')
$dl.Add("| Windows 10/11 x64 | ``UniversityTodos-$Tag-win-x64.zip`` | 内含单个 ``UniversityTodos.Desktop.exe``（$([math]::Round((Get-Item $zipPath).Length / 1MB, 2)) MB），解压即用，无需安装运行时 |")
if ($installerPath) {
    $dl.Add("| Windows 安装版（推荐）| ``UniversityTodos-$Tag-Setup.exe`` | 安装到 ``%LOCALAPPDATA%\Programs\大学事项综合待办``，创建桌面/开始菜单快捷方式；数据与缓存都收在安装目录，可迁移旧数据（$([math]::Round((Get-Item $installerPath).Length / 1MB, 2)) MB） |")
}
if ($apkPath) {
    $dl.Add("| Android（API 23+）| ``UniversityTodos-$Tag-android.apk`` | 使用 Android Debug 证书签名（$([math]::Round((Get-Item $apkPath).Length / 1MB, 2)) MB）；切换正式签名需先卸载 |")
}
if ($linuxPath) {
    $dl.Add("| Linux x64 | ``UniversityTodos-$Tag-linux-x64.tar.gz`` | 自包含单文件构建（$([math]::Round((Get-Item $linuxPath).Length / 1MB, 2)) MB），解压后 ``chmod +x ./UniversityTodos.Desktop`` 即可运行，无需安装 .NET 运行时 |")
}
$dl.Add('')
$dl.Add('| 校验 | 值 |')
$dl.Add('|---|---|')
$dl.Add("| zip SHA256 | ``$((Get-FileHash $zipPath -Algorithm SHA256).Hash)`` |")
if ($installerPath) {
    $dl.Add("| setup SHA256 | ``$((Get-FileHash $installerPath -Algorithm SHA256).Hash)`` |")
}
if ($apkPath) {
    $dl.Add("| apk SHA256 | ``$((Get-FileHash $apkPath -Algorithm SHA256).Hash)`` |")
}
if ($linuxPath) {
    $dl.Add("| linux tar.gz SHA256 | ``$((Get-FileHash $linuxPath -Algorithm SHA256).Hash)`` |")
}
$dl.Add('')
$dl.Add('> 客户端「设置 → 关于 → 检查更新」依赖同一 release 里的 `update-manifest.json`，请勿单独删除该资产。')
$releaseBody = ($releaseBody + "`n" + ($dl -join "`n")).Trim()

if ($releaseBody) {
    Write-Host "== release 正文：$(($releaseBody -split "`n").Count) 行（取自 CHANGELOG.md 的 $Tag 段落 + 下载表）=="
} else {
    Write-Host "== 警告：CHANGELOG.md 里找不到 $Tag 段落，release 正文将只有下载表 ==" -ForegroundColor Yellow
}

Write-Host ''
Write-Host '== 上传 ==' -ForegroundColor Cyan

function Test-Release {
    param([string]$Url, [hashtable]$Headers)
    try {
        $r = Invoke-RestMethod -Uri $Url -Headers $Headers -TimeoutSec 30 -ErrorAction Stop
        return $r
    } catch { return $null }
}

# JSON 请求体必须**显式声明 UTF-8**。
# Windows PowerShell 5.1 的 Invoke-RestMethod 在 -Body 收到 string 时按 ISO-8859-1 编码发送，
# 中文正文会被写成乱码字节：GitHub 回 400 Bad Request、Gitea 回 422，且响应体为空、
# 从异常信息里完全看不出原因（实测踩到过，排查了很久）。
# 加上 charset=utf-8 后同样传 string 也正常。
$jsonUtf8 = 'application/json; charset=utf-8'

# --- GitHub ---
# 每个源各自 try/catch：一个源失败（权限不足、限流、网络）不能阻断另一个源。
# 实测踩到过：GitHub 令牌缺少 Contents:write 时抛错，脚本在 $ErrorActionPreference='Stop'
# 下直接中止，导致后面的 Gitea 根本没执行。
$uploadFailed = @()
if ($env:GITHUB_TOKEN) {
    try {
        $ghHeaders = @{
            Authorization          = "Bearer $($env:GITHUB_TOKEN)"
            Accept                 = 'application/vnd.github+json'
            'User-Agent'           = 'UniversityTodos-release'
        }
        $ghApi = "https://api.github.com/repos/$githubRepo"
        $ghRelease = Test-Release -Url "$ghApi/releases/tags/$Tag" -Headers $ghHeaders
        if (-not $ghRelease) {
            Write-Host "   GitHub: 创建 release $Tag（先 draft，资产传完再公开）"
            # 先 draft：客户端按 tag 就能看到 release，若资产还没传上去，
            # 会提示「未找到适用于本平台的更新包」。上传失败时也保持 draft，不留缺包的公开 release。
            $body = @{ tag_name = $Tag; name = $Tag; body = $releaseBody; draft = $true; prerelease = $prereleaseFlag } | ConvertTo-Json
            $ghRelease = Invoke-RestMethod -Uri "$ghApi/releases" -Method Post -Headers $ghHeaders `
                -ContentType $jsonUtf8 -Body $body -TimeoutSec 60
        } else {
            # 已存在也要回写正文：脚本早先版本不带正文，光看「已存在」就跳过的话，
            # 那些空正文的 release 永远补不回来（实测补 v1.4.0 时踩到）。
            Write-Host "   GitHub: release $Tag 已存在，更新正文"
            $body = @{ body = $releaseBody } | ConvertTo-Json
            $ghRelease = Invoke-RestMethod -Uri "$ghApi/releases/$($ghRelease.id)" -Method Patch -Headers $ghHeaders `
                -ContentType $jsonUtf8 -Body $body -TimeoutSec 60
        }

        # 始终最后上传 update-manifest.json，确保所有二进制资产传完再发布清单
        foreach ($asset in (@($zipPath, $installerPath, $apkPath, $linuxPath, $manifestPath) | Where-Object { $_ })) {
            $name = Split-Path $asset -Leaf
            $encodedName = [Uri]::EscapeDataString($name)
            $existing = $ghRelease.assets | Where-Object { $_.name -eq $name }
            if ($existing) {
                Write-Host "   GitHub: 删除同名旧资产 $name"
                Invoke-RestMethod -Uri "$ghApi/releases/assets/$($existing.id)" -Method Delete -Headers $ghHeaders -TimeoutSec 60 | Out-Null
            }
            $uploadUrl = ($ghRelease.upload_url -replace '\{\?.*\}', '') + "?name=$encodedName"
            Write-Host "   GitHub: 上传 $name"
            Invoke-RestMethod -Uri $uploadUrl -Method Post -Headers $ghHeaders `
                -ContentType 'application/octet-stream' -InFile $asset -TimeoutSec 900 | Out-Null
        }

        # 资产全部上传成功后再公开（已公开的 release 这一步是幂等的）。
        $publishBody = @{ draft = $false; prerelease = $prereleaseFlag } | ConvertTo-Json
        $ghRelease = Invoke-RestMethod -Uri "$ghApi/releases/$($ghRelease.id)" -Method Patch -Headers $ghHeaders `
            -ContentType $jsonUtf8 -Body $publishBody -TimeoutSec 60
        Write-Host "   GitHub: release $Tag 已公开"
    } catch {
        $uploadFailed += "GitHub"
        Write-Host "   GitHub: 失败 —— $($_.Exception.Message)" -ForegroundColor Red
        $hint = ''
        try {
            $sr = New-Object System.IO.StreamReader($_.Exception.Response.GetResponseStream())
            $hint = $sr.ReadToEnd()
        } catch { }
        if ($hint -match 'Resource not accessible') {
            Write-Host '   GitHub: 令牌缺少「Contents: Read and write」权限（细粒度令牌需在仓库权限里勾选）。' -ForegroundColor Yellow
        }
        Write-Host '   GitHub: 继续尝试下一个源。' -ForegroundColor Yellow
    }
} else {
    Write-Host '   GitHub: 跳过（未设置 GITHUB_TOKEN）' -ForegroundColor Yellow
}

function Send-GiteaAsset {
    <#
      手工拼 multipart/form-data 上传附件。
      刻意不用 Invoke-RestMethod 的 -Form：那个参数要 PowerShell 6+，
      而发布机可能只有 PowerShell 5.1（本仓库的开发机就是 5.1）。
    #>
    param([string]$Uri, [hashtable]$Headers, [string]$FieldName, [string]$FilePath)

    $boundary = [Guid]::NewGuid().ToString('N')
    $fileName = [System.IO.Path]::GetFileName($FilePath)
    $fileBytes = [System.IO.File]::ReadAllBytes($FilePath)
    $enc = [System.Text.Encoding]::UTF8

    $head = "--$boundary`r`n" +
            "Content-Disposition: form-data; name=`"$FieldName`"; filename=`"$fileName`"`r`n" +
            "Content-Type: application/octet-stream`r`n`r`n"
    $tail = "`r`n--$boundary--`r`n"

    $headBytes = $enc.GetBytes($head)
    $tailBytes = $enc.GetBytes($tail)
    $body = New-Object byte[] ($headBytes.Length + $fileBytes.Length + $tailBytes.Length)
    [Array]::Copy($headBytes, 0, $body, 0, $headBytes.Length)
    [Array]::Copy($fileBytes, 0, $body, $headBytes.Length, $fileBytes.Length)
    [Array]::Copy($tailBytes, 0, $body, $headBytes.Length + $fileBytes.Length, $tailBytes.Length)

    $sendHeaders = @{}
    foreach ($k in $Headers.Keys) { $sendHeaders[$k] = $Headers[$k] }
    $sendHeaders['Content-Type'] = "multipart/form-data; boundary=$boundary"

    Invoke-RestMethod -Uri $Uri -Method Post -Headers $sendHeaders `
        -Body $body -TimeoutSec 900 | Out-Null
}

# --- Gitea ---
# 同样各自 try/catch：与 GitHub 互为镜像，任一失败不影响另一端。
if ($env:GITEA_TOKEN) {
    try {
        $gtHeaders = @{ Authorization = "token $($env:GITEA_TOKEN)"; 'User-Agent' = 'UniversityTodos-release' }
        $gtRelease = Test-Release -Url "$giteaApi/releases/tags/$Tag" -Headers $gtHeaders
        if (-not $gtRelease) {
            Write-Host "   Gitea: 创建 release $Tag（先 draft，资产传完再公开）"
            $body = @{ tag_name = $Tag; name = $Tag; body = $releaseBody; draft = $true; prerelease = $prereleaseFlag } | ConvertTo-Json
            $gtRelease = Invoke-RestMethod -Uri "$giteaApi/releases" -Method Post -Headers $gtHeaders `
                -ContentType $jsonUtf8 -Body $body -TimeoutSec 60
        } else {
            # 同 GitHub：已存在也回写正文，否则早先的空正文 release 补不回来。
            Write-Host "   Gitea: release $Tag 已存在，更新正文"
            $body = @{ body = $releaseBody } | ConvertTo-Json
            $gtRelease = Invoke-RestMethod -Uri "$giteaApi/releases/$($gtRelease.id)" -Method Patch -Headers $gtHeaders `
                -ContentType $jsonUtf8 -Body $body -TimeoutSec 60
        }

        # 始终最后上传 update-manifest.json
        foreach ($asset in (@($zipPath, $installerPath, $apkPath, $linuxPath, $manifestPath) | Where-Object { $_ })) {
            $name = Split-Path $asset -Leaf
            $encodedName = [Uri]::EscapeDataString($name)
            $existing = $gtRelease.assets | Where-Object { $_.name -eq $name }
            if ($existing) {
                Write-Host "   Gitea: 删除同名旧资产 $name"
                Invoke-RestMethod -Uri "$giteaApi/releases/$($gtRelease.id)/assets/$($existing.id)" `
                    -Method Delete -Headers $gtHeaders -TimeoutSec 60 | Out-Null
            }
            Write-Host "   Gitea: 上传 $name"
            # Gitea 用 multipart/form-data 上传附件。
            # 刻意不用 Invoke-RestMethod 的 -Form：那个参数要 PowerShell 6+，
            # 而发布机可能只有 PowerShell 5.1（本仓库的开发机就是 5.1）。
            Send-GiteaAsset -Uri "$giteaApi/releases/$($gtRelease.id)/assets?name=$encodedName" `
                -Headers $gtHeaders -FieldName 'attachment' -FilePath $asset
        }

        # 资产全部上传成功后再公开（Gitea 的 PATCH release 接口同样接受 draft）。
        $publishBody = @{ draft = $false; prerelease = $prereleaseFlag } | ConvertTo-Json
        $gtRelease = Invoke-RestMethod -Uri "$giteaApi/releases/$($gtRelease.id)" -Method Patch -Headers $gtHeaders `
            -ContentType $jsonUtf8 -Body $publishBody -TimeoutSec 60
        Write-Host "   Gitea: release $Tag 已公开"
    } catch {
        $uploadFailed += "Gitea"
        Write-Host "   Gitea: 失败 —— $($_.Exception.Message)" -ForegroundColor Red
    }
} else {
    Write-Host '   Gitea: 跳过（未设置 GITEA_TOKEN）' -ForegroundColor Yellow
}

Write-Host ''
if ($uploadFailed.Count -gt 0) {
    Write-Host "== 部分上传失败：$($uploadFailed -join '、') ==" -ForegroundColor Red
    Write-Host '   产物已生成在 publish\ 下，可人工补传或修好权限后重跑：'
    Write-Host "     .\tools\release.ps1 -Tag $Tag -SkipBuild -Upload"
    exit 1
}
Write-Host '== 完成 ==' -ForegroundColor Green
Write-Host "   客户端将在下次「检查更新」时看到 $Tag，并可一键下载更新。"
