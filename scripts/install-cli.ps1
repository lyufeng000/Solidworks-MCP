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
    [switch]$SkipPathUpdate,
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
if ($ServerDirectory -and !$SkipBuild) { throw '-ServerDirectory requires -SkipBuild.' }
$serverDir = if ($ServerDirectory) { (Resolve-Path -LiteralPath $ServerDirectory).ProviderPath } else { Join-Path $projectRoot 'artifacts\server' }
. (Join-Path $projectRoot 'deployment\managed-install.ps1')
$AppDir = Get-SwFullPath $AppDir
$BinDir = Get-SwFullPath $BinDir
Assert-SwEntries $AppDir $BinDir
foreach ($location in @($AppDir,$BinDir)) {
    Assert-SwSeparate $location $serverDir
    Assert-SwSeparate $location (Join-Path $projectRoot 'skills\solidworks')
}
function Assert-SwServerInput {
    $dll = Join-Path $serverDir 'SolidworksMcp.dll'
    $target = Get-Content -LiteralPath (Join-Path $serverDir 'sw-target.json') -Raw | ConvertFrom-Json
    if ($target.year -ne 2026 -or ([version]$target.interopVersion).Major -ne 34 -or
        !(Test-Path -LiteralPath $dll -PathType Leaf) -or [Reflection.AssemblyName]::GetAssemblyName($dll).Name -ne 'SolidworksMcp' -or
        ($target.binarySha256 -and (Get-SwDigest $dll) -ne $target.binarySha256)) { throw 'SOLIDWORKS 2026 构建目录无效。' }
    foreach ($name in 'SolidworksMcp.runtimeconfig.json','SolidworksMcp.deps.json','SolidworksMcp.BridgeAddin.dll','SolidworksMcp.NativeBridge.dll','SolidworksMcp.InspectionBridge.dll') {
        if (!(Test-Path -LiteralPath (Join-Path $serverDir $name) -PathType Leaf)) { throw "缺少部署文件 $name" }
    }
}
if ($SkipBuild) {
    Assert-SwServerInput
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



function Ensure-UserPathContains {
    param([string]$Directory)
    $normalized = $Directory.TrimEnd('\')
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $entries = @()
    if ($userPath) {
        $entries = @($userPath -split ';' | Where-Object { $_ -and $_.Trim() -ne '' })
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

    Write-Output '开始构建 Solidworks CLI / Daemon...'
    $buildArgs = @{ SwInstallDir = $SwInstallDir }
    if ($TargetYear) { $buildArgs['TargetYear'] = $TargetYear }
    if ($PackageSource) { $buildArgs['PackageSource'] = $PackageSource }
    & $buildScript @buildArgs
    if ($LASTEXITCODE -ne 0) {
        throw 'scripts\build.ps1 构建失败。'
    }
}
Assert-SwServerInput

Assert-SwCandidateHashes $serverDir $launcherExe

# 3. 部署统一应用目录结构（server/ + skills/solidworks/ + bin/sw.exe）
if (-not (Test-Path -LiteralPath $serverDir)) {
    throw "未找到构建产物目录：$serverDir"
}
$appServerDir = Join-Path $AppDir 'server'
$appSkillDir = Join-Path $AppDir 'skills\solidworks'
$appBinDir = Join-Path $AppDir 'bin'
$files = @{}
foreach ($tree in @(@($serverDir,'server'),@($sourceSkillDir,'skills/solidworks'))) {
    foreach ($file in Get-ChildItem -LiteralPath $tree[0] -File -Recurse -Force) {
        $key = $tree[1] + '/' + [IO.Path]::GetRelativePath($tree[0],$file.FullName).Replace('\','/')
        $files[$key] = $file.FullName
    }
}
$files['bin/sw.exe'] = $launcherExe
$files['uninstall.ps1'] = Join-Path $projectRoot 'deployment\bundle-uninstall.ps1'
$files['uninstall.cmd'] = Join-Path $projectRoot 'deployment\bundle-uninstall.cmd'
$files['deployment/managed-install.ps1'] = Join-Path $projectRoot 'deployment\managed-install.ps1'
$targetExe = Join-Path $appServerDir 'SolidworksMcp.exe'
$targetDll = Join-Path $appServerDir 'SolidworksMcp.dll'
$shimPath = Join-Path $BinDir 'sw.exe'
$cfgLines = @(
    '# Auto-generated by scripts/install-cli.ps1',
    "APP_DIR=$AppDir",
    "SERVER_DIR=$appServerDir",
    "TARGET_DLL=$targetDll",

    "DOTNET_ROOT=$($runtimeInfo.Path)",
    "USE_PRIVATE_RUNTIME=$(if ($runtimeInfo.IsPrivate) { '1' } else { '0' })",
    "SW_INSTALL_DIR=$SwInstallDir"
)
if ($files.ContainsKey('server/SolidworksMcp.exe')) { $cfgLines += "TARGET_EXE=$targetExe" }
Install-SwFiles $AppDir $BinDir $files $cfgLines
Write-Output "已部署统一运行目录 $AppDir"

if (!$SkipPathUpdate) { Ensure-UserPathContains -Directory $BinDir }
Write-Output "已安装全局 CLI 入口：$shimPath（启动器与构建清单一致，配置文件 sw.cfg）"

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

if ($SkipPathUpdate) { Write-Output "安装完成。PATH 未变，请通过 $shimPath 调用。" }
else { Write-Output '安装与同步完成。可在任意目录运行 sw --help 或 sw doctor 验证。' }
