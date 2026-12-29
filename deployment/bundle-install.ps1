param(
    [string]$AppDir = '',
    [string]$BinDir = '',
    [string]$SwInstallDir = $env:SW_INSTALL_DIR,
    [string]$SkillTarget = 'auto',
    [switch]$SkipSkill,
    [switch]$SkipPathUpdate,
    [switch]$SkipDoctor,
    [switch]$NoPause
)

$ErrorActionPreference = 'Stop'

if (-not [Environment]::Is64BitOperatingSystem) {
    throw 'Solidworks CLI 仅支持 Windows x64 64 位系统。'
}

if (-not $AppDir) { $AppDir = Join-Path $env:USERPROFILE '.local\apps\solidworks' }
if (-not $BinDir) { $BinDir = Join-Path $env:USERPROFILE '.local\bin' }

$bundleRoot = [IO.Path]::GetFullPath($PSScriptRoot)
$AppDir = [IO.Path]::GetFullPath($AppDir)
$BinDir = [IO.Path]::GetFullPath($BinDir)

function Get-FileSha256Hex([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Resolve-LongPath([string]$Path) {
    if (-not $Path) { return '' }
    $expanded = [Environment]::ExpandEnvironmentVariables($Path.Trim().Trim('"'))
    if (-not $expanded) { return '' }
    $full = [IO.Path]::GetFullPath($expanded)
    if (Test-Path -LiteralPath $full) {
        return (Get-Item -LiteralPath $full).FullName
    }
    return $full
}

function Find-SwInstallDir([int]$TargetYear) {
    $progIds = @()
    if ($TargetYear -gt 0) {
        $progIds += ("SldWorks.Application.{0}" -f ($TargetYear - 1992))
    }
    $progIds += 'SldWorks.Application'

    $classes = [Microsoft.Win32.RegistryKey]::OpenBaseKey(
        [Microsoft.Win32.RegistryHive]::ClassesRoot,
        [Microsoft.Win32.RegistryView]::Registry64)
    try {
        foreach ($pidName in $progIds) {
            $k1 = $classes.OpenSubKey("$pidName\CLSID")
            if (-not $k1) { continue }
            $clsid = $null
            try { $clsid = [string]$k1.GetValue('') } finally { $k1.Dispose() }
            if (-not $clsid) { continue }
            $k2 = $classes.OpenSubKey("CLSID\$clsid\LocalServer32")
            if (-not $k2) { continue }
            $cmd = $null
            try { $cmd = [string]$k2.GetValue('') } finally { $k2.Dispose() }
            if ($cmd -and $cmd -match '^(?:"([^"]+\.exe)"|(.+?\.exe))(?:\s|$)') {
                $exe = if ($Matches[1]) { $Matches[1] } else { $Matches[2] }
                $exe = [Environment]::ExpandEnvironmentVariables($exe)
                if (Test-Path -LiteralPath $exe -PathType Leaf) {
                    return (Resolve-LongPath (Split-Path -Parent $exe))
                }
            }
        }
    } finally {
        $classes.Dispose()
    }
    return ''
}

function Stop-InstalledDaemons([string]$TargetAppDir, [string]$InstalledSwExe) {
    if ($InstalledSwExe -and (Test-Path -LiteralPath $InstalledSwExe -PathType Leaf)) {
        try {
            & $InstalledSwExe daemon stop *> $null
            Start-Sleep -Milliseconds 300
        } catch {}
    }
    $escaped = [Regex]::Escape($TargetAppDir)
    $procs = Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
        ($_.Name -in @('dotnet.exe', 'SolidworksMcp.exe', 'sw.exe')) -and
        (($_.CommandLine -and $_.CommandLine -match $escaped) -or ($_.ExecutablePath -and $_.ExecutablePath -match $escaped))
    }
    foreach ($p in $procs) {
        Write-Host ("停止占用目标目录的后台进程 PID={0} ({1})" -f $p.ProcessId, $p.Name)
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
    if ($procs) { Start-Sleep -Milliseconds 400 }
}

function Ensure-UserPathEntry([string]$Directory) {
    $norm = $Directory.TrimEnd('\')
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $entries = @()
    if ($userPath) {
        $entries = @($userPath -split ';' | Where-Object { $_ -and $_.Trim() -ne '' })
    }
    $exists = @($entries | Where-Object { $_.TrimEnd('\') -ieq $norm }).Count -gt 0
    if (-not $exists) {
        $newPath = ($entries + $Directory) -join ';'
        [Environment]::SetEnvironmentVariable('Path', $newPath, 'User')
        Write-Host "已添加到用户 PATH：$Directory"
    }
    if (@($env:Path -split ';' | Where-Object { $_.TrimEnd('\') -ieq $norm }).Count -eq 0) {
        $env:Path = "$Directory;$env:Path"
    }
}

# 1. Verify bundle manifest & complete file integrity
$manifestPath = Join-Path $bundleRoot 'distribution-manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw "未找到 distribution-manifest.json，请从解压后的发行包目录运行此脚本：$bundleRoot"
}
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifest.formatVersion -and ([int]$manifest.formatVersion -ne 1)) {
    throw "不支持的发行包清单版本：$($manifest.formatVersion)"
}
$serverDll = Join-Path $bundleRoot 'server\SolidworksMcp.dll'
$launcherSrc = Join-Path $bundleRoot 'bin\sw.exe'
if (-not (Test-Path -LiteralPath $serverDll -PathType Leaf)) {
    throw "发行包不完整，缺少：$serverDll"
}
if (-not (Test-Path -LiteralPath $launcherSrc -PathType Leaf)) {
    throw "发行包不完整，缺少：$launcherSrc"
}
$actualSha = Get-FileSha256Hex $serverDll
if ($manifest.binarySha256 -and ($actualSha -ne ([string]$manifest.binarySha256).ToLowerInvariant())) {
    throw "发行包完整性校验失败：SolidworksMcp.dll SHA-256 不匹配。"
}

if (-not $manifest.files) {
    throw "发行包清单缺少 files 校验表：$manifestPath"
}

$rootPrefix = $bundleRoot.TrimEnd('\') + '\'
$manifestFiles = @{}
foreach ($prop in $manifest.files.PSObject.Properties) {
    $relKey = ([string]$prop.Name).Replace('\', '/')
    $expectedHash = ([string]$prop.Value).ToLowerInvariant()
    if (-not $relKey -or $relKey.StartsWith('/') -or $expectedHash -notmatch '^[a-f0-9]{64}$') {
        throw "发行包清单包含无效校验项：$relKey"
    }
    $fullFile = [IO.Path]::GetFullPath((Join-Path $bundleRoot ($relKey.Replace('/', '\'))))
    if (-not $fullFile.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "发行包清单包含越界路径：$relKey"
    }
    if (-not (Test-Path -LiteralPath $fullFile -PathType Leaf)) {
        throw "发行包文件缺失：$relKey"
    }
    if ((Get-FileSha256Hex $fullFile) -ne $expectedHash) {
        throw "发行包完整性校验失败：$relKey"
    }
    $manifestFiles[$relKey.ToLowerInvariant()] = $expectedHash
}

$requiredEntries = @(
    'server/SolidworksMcp.dll',
    'server/SolidworksMcp.InspectionBridge.dll',
    'server/SolidworksMcp.NativeBridge.dll',
    'server/SolidworksMcp.BridgeAddin.dll',
    'bin/sw.exe',
    'skills/solidworks/SKILL.md',
    'skills/solidworks/scripts/setup.ps1'
)
if ($manifest.mode -eq 'private-runtime') {
    $requiredEntries += 'runtime/dotnet.exe'
}
foreach ($required in $requiredEntries) {
    if (-not $manifestFiles.ContainsKey($required.ToLowerInvariant())) {
        throw "发行包清单缺少必需文件：$required"
    }
}

foreach ($sub in @('server', 'bin', 'runtime')) {
    $subDir = Join-Path $bundleRoot $sub
    if (Test-Path -LiteralPath $subDir -PathType Container) {
        foreach ($file in Get-ChildItem -LiteralPath $subDir -File -Recurse) {
            $relActual = $file.FullName.Substring($rootPrefix.Length).Replace('\', '/').ToLowerInvariant()
            if (-not $manifestFiles.ContainsKey($relActual)) {
                throw "发行包目录存在未纳入清单校验的额外文件：$relActual"
            }
        }
    }
}
# /MIR must never target an unrelated non-empty directory.
if ($AppDir.TrimEnd('\') -ine $bundleRoot.TrimEnd('\') -and (Test-Path -LiteralPath $AppDir) -and
    ((Get-Item -LiteralPath $AppDir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint -or
    ((Get-ChildItem -LiteralPath $AppDir -Force | Select-Object -First 1) -and
    !(Test-Path -LiteralPath (Join-Path $AppDir 'server\SolidworksMcp.dll') -PathType Leaf)))) {
    throw "请使用独立的空目录或现有 Solidworks CLI 运行目录：$AppDir"
}
$targetYear = 0
if ($manifest.targetYear) { $targetYear = [int]$manifest.targetYear }
Write-Host ("准备安装 Solidworks CLI {0}（目标 SW {1}，模式 {2}）..." -f $manifest.bundleVersion, $targetYear, $manifest.mode)

# 2. Stop running daemon and deploy bundle to AppDir
$binSwExe = Join-Path $BinDir 'sw.exe'
Stop-InstalledDaemons -TargetAppDir $AppDir -InstalledSwExe $binSwExe

$sameDir = $bundleRoot.TrimEnd('\') -ieq $AppDir.TrimEnd('\')
if (-not $sameDir) {
    if (-not (Test-Path -LiteralPath $AppDir)) {
        New-Item -ItemType Directory -Path $AppDir -Force | Out-Null
    }
    & robocopy $bundleRoot $AppDir /MIR /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) {
        throw "复制安装文件到 $AppDir 失败（robocopy exit=$LASTEXITCODE）。"
    }
    Write-Host "已部署运行目录：$AppDir"
} else {
    Write-Host "当前目录即为目标运行目录：$AppDir"
}

# 3. Install sw.exe + sw.cfg into BinDir
if (-not (Test-Path -LiteralPath $BinDir)) {
    New-Item -ItemType Directory -Path $BinDir -Force | Out-Null
}
foreach ($legacy in @('sw.cmd', 'sw.bat', 'sw.ps1')) {
    $legacyPath = Join-Path $BinDir $legacy
    if (Test-Path -LiteralPath $legacyPath) {
        Remove-Item -LiteralPath $legacyPath -Force -ErrorAction SilentlyContinue
    }
}
Copy-Item -LiteralPath (Join-Path $AppDir 'bin\sw.exe') -Destination $binSwExe -Force

$privateDotnet = Join-Path $AppDir 'runtime\dotnet.exe'
$usePrivate = Test-Path -LiteralPath $privateDotnet -PathType Leaf
$dotnetRoot = ''
if ($usePrivate) {
    $dotnetRoot = Join-Path $AppDir 'runtime'
} else {
    $sysDotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($sysDotnet -and $sysDotnet.Source) {
        $dotnetRoot = Split-Path -Parent $sysDotnet.Source
    }
}

$resolvedSwDir = $SwInstallDir
if (-not $resolvedSwDir) {
    $resolvedSwDir = Find-SwInstallDir -TargetYear $targetYear
}
if ($resolvedSwDir) {
    $resolvedSwDir = Resolve-LongPath $resolvedSwDir
}

$cfgLines = @(
    '# Auto-generated by Solidworks CLI installer',
    "APP_DIR=$AppDir",
    ("SERVER_DIR={0}" -f (Join-Path $AppDir 'server')),
    ("TARGET_DLL={0}" -f (Join-Path $AppDir 'server\SolidworksMcp.dll')),
    ("TARGET_EXE={0}" -f (Join-Path $AppDir 'server\SolidworksMcp.exe')),
    ("USE_PRIVATE_RUNTIME={0}" -f ($(if ($usePrivate) { '1' } else { '0' })))
)
if ($dotnetRoot) { $cfgLines += "DOTNET_ROOT=$dotnetRoot" }
if ($resolvedSwDir) { $cfgLines += "SW_INSTALL_DIR=$resolvedSwDir" }

$cfgPath = Join-Path $BinDir 'sw.cfg'
[IO.File]::WriteAllText($cfgPath, ($cfgLines -join "`r`n") + "`r`n", [Text.UTF8Encoding]::new($false))
Write-Host "已安装全局命令：$binSwExe"

if (-not $SkipPathUpdate) {
    Ensure-UserPathEntry -Directory $BinDir
}

# 4. Sync Agent Skill via sw.exe
if (-not $SkipSkill) {
    $bundledSkill = Join-Path $AppDir 'skills\solidworks'
    if (Test-Path -LiteralPath (Join-Path $bundledSkill 'SKILL.md') -PathType Leaf) {
        Write-Host "正在同步全局 Agent Skill（target=$SkillTarget）..."
        $skillOut = & $binSwExe skill install --target $SkillTarget --source $bundledSkill
        if ($LASTEXITCODE -ne 0) {
            throw "同步全局 Skill 失败（exit=$LASTEXITCODE）：$skillOut"
        }
        $skillParsed = $skillOut | ConvertFrom-Json
        foreach ($item in $skillParsed.data.skipped) {
            Write-Warning "保留 Skill [$($item.host)] $($item.path) ($($item.action))"
        }
        foreach ($item in $skillParsed.data.synced) {
            $tag = if ($item.deduplicated) { '已共享目标' } else { "$($item.action), $($item.fileCount) 个文件" }
            Write-Host ("  - [{0}] {1} -> {2} ({3})" -f $item.host, $item.path, $item.resolvedPath, $tag)
        }
    }
}

# 5. Run read-only environment doctor
if (-not $SkipDoctor) {
    Write-Host '正在执行环境自检（sw doctor，不启动 SOLIDWORKS）...'
    $doctorArgs = @('doctor', '--pretty')
    if ($SwInstallDir -and $resolvedSwDir) { $doctorArgs += @('--sw-install-dir', $resolvedSwDir) }
    $docOut = & $binSwExe @doctorArgs
    $docExit = $LASTEXITCODE
    $docParsed = $null
    try { $docParsed = ($docOut -join "`n") | ConvertFrom-Json } catch {}
    if ($docParsed -and $docParsed.data) {
        $d = $docParsed.data
        Write-Host ("  CLI 版本: {0} | 目标 SW: {1} | 私有运行时: {2} | 工具数: {3}" -f $d.cli.version, $d.cli.targetYear, $d.cli.privateRuntime, $d.cli.toolCount)
        Write-Host ("  本机 SW:  {0} (版本 {1}, 核心 Interop={2})" -f $d.solidworks.installDir, $d.solidworks.fileVersion, $d.solidworks.coreInteropsPassed)
        foreach ($w in $d.warnings) { Write-Host "  [警告] $w" -ForegroundColor Yellow }
        foreach ($e in $d.errors) { Write-Host "  [错误] $e" -ForegroundColor Red }
        foreach ($h in $d.hints) { Write-Host "  [提示] $h" -ForegroundColor Cyan }
    } else {
        Write-Host ($docOut -join "`n")
    }
    if ($docExit -ne 0) {
        throw "环境自检未通过（exit=$docExit），请根据上方提示检查本机 SOLIDWORKS 版本或路径。"
    }
}

Write-Host ''
Write-Host '安装完成！重新打开终端后可直接运行 sw --help 与 sw doctor。' -ForegroundColor Green
