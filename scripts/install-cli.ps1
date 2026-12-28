param(
    [string]$SwInstallDir = $env:SW_INSTALL_DIR,
    [string]$TargetYear,
    [string]$PackageSource = '',
    [string]$BinDir = (Join-Path $env:USERPROFILE '.local\bin'),
    [string]$AppDir = (Join-Path $env:USERPROFILE '.local\apps\solidworks'),
    [string]$SkillsDir = '',
    [string]$SkillTarget = 'auto',
    [string]$DotnetRoot = '',
    [switch]$SkipBuild,
    [string]$ServerDirectory,
    [switch]$SkipSkillSync,
    [switch]$SkipDoctor
)

$ErrorActionPreference = 'Stop'

$sw2025Message = '当前主干仅支持 SOLIDWORKS 2026；SOLIDWORKS 2025 请使用历史归档版本 v1.1.1。'
if ($TargetYear) {
    if ($TargetYear -eq '2025') { throw $sw2025Message }
    if ($TargetYear -ne '2026') { throw "不支持的 -TargetYear '$TargetYear'；$sw2025Message" }
}

if (-not $SwInstallDir) {
    $clsidKey = Get-Item -LiteralPath 'Registry::HKEY_CLASSES_ROOT\SldWorks.Application.34\CLSID' -ErrorAction SilentlyContinue
    if (-not $clsidKey) {
        if (Test-Path -LiteralPath 'Registry::HKEY_CLASSES_ROOT\SldWorks.Application.33\CLSID') {
            throw $sw2025Message
        }
        $clsidKey = Get-Item -LiteralPath 'Registry::HKEY_CLASSES_ROOT\SldWorks.Application\CLSID' -ErrorAction SilentlyContinue
    }
    $clsid = if ($clsidKey) { $clsidKey.GetValue('') } else { $null }
    $serverKey = if ($clsid) { Get-Item -LiteralPath "Registry::HKEY_CLASSES_ROOT\CLSID\$clsid\LocalServer32" -ErrorAction SilentlyContinue } else { $null }
    $command = if ($serverKey) { $serverKey.GetValue('') } else { $null }
    if ($command -and $command -match '^"?(.+?\.exe)"?(?:\s|$)') {
        $SwInstallDir = Split-Path -Parent $Matches[1]
    } else {
        $SwInstallDir = 'C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS'
    }
}
if (Test-Path -LiteralPath $SwInstallDir) {
    $SwInstallDir = (Get-Item -LiteralPath $SwInstallDir -ErrorAction Stop).FullName
}

$projectRoot = Split-Path -Parent $PSScriptRoot
$buildScript = Join-Path $PSScriptRoot 'build.ps1'
$launcherScript = Join-Path $PSScriptRoot 'build-launcher.ps1'
if ($ServerDirectory -and !$SkipBuild) { throw '-ServerDirectory requires -SkipBuild.' }
$serverDir = if ($ServerDirectory) { (Resolve-Path -LiteralPath $ServerDirectory).ProviderPath } else { Join-Path $projectRoot 'artifacts\server' }
if ($SkipBuild) {
    $built = Get-Content -Raw -LiteralPath (Join-Path $serverDir 'sw-target.json') | ConvertFrom-Json
    $interop = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $SwInstallDir 'api\redist\SolidWorks.Interop.sldworks.dll'))
    if ($built.year -eq 2025 -or $interop.Version.Major -eq 33) { throw $sw2025Message }
    if ($built.year -ne 2026 -or $interop.Version.Major -ne 34) { throw "构建产物或本机 Interop 版本不受支持；$sw2025Message" }
    if (($TargetYear -and $built.year -ne [int]$TargetYear) -or $built.year -ne ($interop.Version.Major + 1992)) {
        throw '构建产物与 SOLIDWORKS 年份不匹配。'
    }
}
$launcherExe = Join-Path $projectRoot 'artifacts\launcher\sw.exe'
$sourceSkillDir = Join-Path $projectRoot 'skills\solidworks'

function Resolve-DotnetRoot {
    param([string]$Requested)
    if ($Requested -and (Test-Path -LiteralPath (Join-Path $Requested 'dotnet.exe'))) {
        return @{ Path = $Requested; IsPrivate = $true }
    }
    $sysDotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($sysDotnet -and $sysDotnet.Source) {
        $runtimes = & $sysDotnet.Source --list-runtimes 2>$null
        if (($runtimes | Where-Object { $_ -match '^Microsoft\.WindowsDesktop\.App\s+10\.' }) -and
            ($runtimes | Where-Object { $_ -match '^Microsoft\.NETCore\.App\s+10\.' })) {
            return @{ Path = (Split-Path -Parent $sysDotnet.Source); IsPrivate = $false }
        }
    }
    $distDir = Join-Path $projectRoot 'dist'
    if (Test-Path -LiteralPath $distDir) {
        $bundledDotnet = Get-ChildItem -LiteralPath $distDir -Directory -Recurse -Depth 2 -ErrorAction SilentlyContinue |
            ForEach-Object { Join-Path $_.FullName 'runtime\dotnet.exe' } |
            Where-Object { Test-Path -LiteralPath $_ } |
            Select-Object -First 1
        if ($bundledDotnet) {
            return @{ Path = (Split-Path -Parent $bundledDotnet); IsPrivate = $true }
        }
    }
    throw '未找到 .NET 10 Desktop Runtime，请安装 .NET 10 或通过 -DotnetRoot 指定运行时目录。'
}

function Stop-RunningCliProcesses {
    param([string]$TargetDir)
    $existingSw = Get-Command sw -ErrorAction SilentlyContinue
    if ($existingSw) {
        try {
            & $existingSw.Source daemon stop *> $null
            Start-Sleep -Milliseconds 300
        } catch {}
    }
    $escaped = [Regex]::Escape($TargetDir)
    $procs = Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
        ($_.Name -in @('dotnet.exe', 'SolidworksMcp.exe', 'sw.exe')) -and
        (($_.CommandLine -and $_.CommandLine -match $escaped) -or ($_.ExecutablePath -and $_.ExecutablePath -match $escaped))
    }
    foreach ($p in $procs) {
        Write-Output "停止占用编译产物的后台进程 PID=$($p.ProcessId) ($($p.Name))"
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
    if ($procs) { Start-Sleep -Milliseconds 400 }
}

function Ensure-UserPathContains {
    param([string]$Directory)
    $normalized = $Directory.TrimEnd('\')
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $entries = @()
    if ($userPath) {
        $entries = $userPath -split ';' | Where-Object { $_ -and $_.Trim() -ne '' }
    }
    $exists = $entries | Where-Object { $_.TrimEnd('\') -ieq $normalized }
    if (-not $exists) {
        $newPath = ($entries + $Directory) -join ';'
        [Environment]::SetEnvironmentVariable('Path', $newPath, 'User')
        if (($env:Path -split ';' | Where-Object { $_.TrimEnd('\') -ieq $normalized }).Count -eq 0) {
            $env:Path = "$Directory;$env:Path"
        }
        Write-Output "已将目录加入用户 PATH：$Directory"
    }
}

# 1. 解析运行时环境
$runtimeInfo = Resolve-DotnetRoot -Requested $DotnetRoot
Write-Output "检测到 .NET 10 运行时：$($runtimeInfo.Path)（私有运行时：$($runtimeInfo.IsPrivate)）"

# 2. 编译构建服务端与原生 sw.exe 启动器
if (-not $SkipBuild) {
    Stop-RunningCliProcesses -TargetDir $serverDir
    Stop-RunningCliProcesses -TargetDir $AppDir
    Write-Output '开始构建 Solidworks CLI / Daemon...'
    $buildArgs = @{ SwInstallDir = $SwInstallDir }
    if ($TargetYear) { $buildArgs['TargetYear'] = $TargetYear }
    if ($PackageSource) { $buildArgs['PackageSource'] = $PackageSource }
    & $buildScript @buildArgs
    if ($LASTEXITCODE -ne 0) {
        throw 'scripts\build.ps1 构建失败。'
    }
} else {
    Stop-RunningCliProcesses -TargetDir $AppDir
}

$launcherInfo = (& $launcherScript -OutputPath $launcherExe | ConvertFrom-Json)
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $launcherExe -PathType Leaf)) {
    throw '构建原生 sw.exe 启动器失败。'
}

# 3. 部署统一应用目录结构（server/ + skills/solidworks/ + bin/sw.exe）
if (-not (Test-Path -LiteralPath $serverDir)) {
    throw "未找到构建产物目录：$serverDir"
}
$appServerDir = Join-Path $AppDir 'server'
$appSkillDir = Join-Path $AppDir 'skills\solidworks'
$appBinDir = Join-Path $AppDir 'bin'
foreach ($d in @($AppDir, $appServerDir, $appSkillDir, $appBinDir)) {
    New-Item -ItemType Directory -Path $d -Force | Out-Null
}

# 清理早期平铺在 AppDir 根目录的旧 DLL/EXE（升级到 server/ 子目录结构）
Get-ChildItem -LiteralPath $AppDir -File -ErrorAction SilentlyContinue |
    Where-Object { $_.Extension -in @('.dll', '.exe', '.json', '.pdb') -and $_.Name -ne 'distribution-manifest.json' } |
    Remove-Item -Force -ErrorAction SilentlyContinue

& robocopy $serverDir $appServerDir /MIR /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) {
    throw "部署运行本体到 $appServerDir 失败（robocopy exit=$LASTEXITCODE）。"
}
if (Test-Path -LiteralPath (Join-Path $sourceSkillDir 'SKILL.md') -PathType Leaf) {
    & robocopy $sourceSkillDir $appSkillDir /MIR /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) {
        throw "部署内置 Skill 到 $appSkillDir 失败（robocopy exit=$LASTEXITCODE）。"
    }
}
Copy-Item -LiteralPath $launcherExe -Destination (Join-Path $appBinDir 'sw.exe') -Force
foreach ($pair in @(
    @('bundle-uninstall.ps1', 'uninstall.ps1'),
    @('bundle-uninstall.cmd', 'uninstall.cmd')
)) {
    $tpl = Join-Path $projectRoot ("deployment\" + $pair[0])
    if (Test-Path -LiteralPath $tpl -PathType Leaf) {
        Copy-Item -LiteralPath $tpl -Destination (Join-Path $AppDir $pair[1]) -Force
    }
}
Write-Output "已部署统一运行目录：$AppDir"

$targetExe = Join-Path $appServerDir 'SolidworksMcp.exe'
$targetDll = Join-Path $appServerDir 'SolidworksMcp.dll'
if (-not (Test-Path -LiteralPath $targetDll -PathType Leaf)) {
    throw "未找到部署后的运行本体：$targetDll"
}

# 4. 安装全局 sw.exe + sw.cfg 到 PATH 目录
New-Item -ItemType Directory -Path $BinDir -Force | Out-Null
foreach ($legacy in @('sw.cmd', 'sw.bat', 'sw.ps1')) {
    $legacyPath = Join-Path $BinDir $legacy
    if (Test-Path -LiteralPath $legacyPath) { Remove-Item -LiteralPath $legacyPath -Force }
}
$oldDotnetSw = Join-Path $env:USERPROFILE '.dotnet\tools\sw.exe'
if (($BinDir.TrimEnd('\') -ine (Split-Path -Parent $oldDotnetSw).TrimEnd('\')) -and (Test-Path -LiteralPath $oldDotnetSw)) {
    Remove-Item -LiteralPath $oldDotnetSw -Force
    Write-Output "已清理旧入口：$oldDotnetSw"
}

$shimPath = Join-Path $BinDir 'sw.exe'
Copy-Item -LiteralPath $launcherExe -Destination $shimPath -Force
$cfgLines = @(
    '# Auto-generated by scripts/install-cli.ps1',
    "APP_DIR=$AppDir",
    "SERVER_DIR=$appServerDir",
    "TARGET_DLL=$targetDll",
    "TARGET_EXE=$targetExe",
    "DOTNET_ROOT=$($runtimeInfo.Path)",
    "USE_PRIVATE_RUNTIME=$(if ($runtimeInfo.IsPrivate) { '1' } else { '0' })",
    "SW_INSTALL_DIR=$SwInstallDir"
)
[IO.File]::WriteAllText((Join-Path $BinDir 'sw.cfg'), ($cfgLines -join "`r`n") + "`r`n", [Text.UTF8Encoding]::new($false))

Ensure-UserPathContains -Directory $BinDir
Write-Output "已安装全局 CLI 入口：$shimPath（启动器：$($launcherInfo.kind)，配置：sw.cfg）"

# 5. 同步全局 Skill（复用 sw skill sync，自动识别多宿主并处理软链去重）
if (-not $SkipSkillSync) {
    $effectiveTarget = if ($SkillsDir) { $SkillsDir } else { $SkillTarget }
    $skillJson = & $shimPath skill sync --target $effectiveTarget --source $appSkillDir
    if ($LASTEXITCODE -ne 0) {
        throw "全局 Skill 同步失败（exit=$LASTEXITCODE）：$skillJson"
    }
    $parsed = $skillJson | ConvertFrom-Json
    foreach ($item in $parsed.data.skipped) {
        Write-Warning "保留 Skill [$($item.host)] $($item.path) ($($item.action))"
    }
    foreach ($item in $parsed.data.synced) {
        $note = if ($item.deduplicated) { '共享同一实际目录' } else { "$($item.action), $($item.fileCount) 个文件" }
        Write-Output "已同步全局 Skill [$($item.host)]：$($item.path) -> $($item.resolvedPath)（$note）"
    }
}

# 6. 只读环境自检
if (-not $SkipDoctor) {
    $docRaw = & $shimPath doctor
    $docExit = $LASTEXITCODE
    if ($docExit -ne 0) {
        Write-Output $docRaw
        throw "安装后 sw doctor 自检失败（exit=$docExit）。"
    }
    $doc = $docRaw | ConvertFrom-Json
    Write-Output ("环境自检通过：CLI {0} / SW {1}（Interop {2}） / 已安装宿主 {3} 个" -f $doc.data.cli.version, $doc.data.cli.targetYear, $doc.data.solidworks.fileVersion, $doc.data.skill.installedHostCount)
}

Write-Output '安装与同步完成。可在任意目录运行 sw --help 或 sw doctor 验证。'
