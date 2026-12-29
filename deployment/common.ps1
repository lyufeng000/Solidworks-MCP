#requires -Version 7.0
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-Platform {
    if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64' -or -not [Environment]::Is64BitProcess) {
        throw '需要 Windows x64 和 64 位 PowerShell 7；不支持 Linux、macOS、ARM64 或 32 位进程。'
    }
}

function Get-Sha256([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

function Assert-X64Exe([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    $reader = [IO.BinaryReader]::new($stream)
    try {
        if ($reader.ReadUInt16() -ne 0x5a4d) { throw "不是 PE 文件：$Path" }
        $stream.Position = 0x3c
        $offset = $reader.ReadInt32()
        $stream.Position = $offset
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) { throw "需要 x64 可执行文件：$Path" }
    } finally { $reader.Dispose(); $stream.Dispose() }
}

$script:Sw2025LegacyMessage = '当前主干仅支持 SOLIDWORKS 2026；SOLIDWORKS 2025 请使用历史归档版本 v1.1.1。'

function Get-RegisteredSw([int]$TargetYear) {
    if ($TargetYear -eq 2025) { throw $script:Sw2025LegacyMessage }
    if ($TargetYear -and $TargetYear -ne 2026) { throw "不支持的目标年份 SW $TargetYear；$script:Sw2025LegacyMessage" }
    $classes = [Microsoft.Win32.RegistryKey]::OpenBaseKey('ClassesRoot', 'Registry64')
    try {
        $progId = 'SldWorks.Application.34'
        $key = $classes.OpenSubKey("$progId\CLSID")
        if (-not $key) {
            $k33 = $classes.OpenSubKey('SldWorks.Application.33\CLSID')
            if ($k33) {
                $k33.Dispose()
                throw $script:Sw2025LegacyMessage
            }
            $progId = 'SldWorks.Application'
            $key = $classes.OpenSubKey("$progId\CLSID")
        }
        if (-not $key) { throw "未注册 64 位 SldWorks.Application.34，请检查目标版本和本机安装。" }
        try { $id = [string]$key.GetValue('') } finally { $key.Dispose() }
        $key = $classes.OpenSubKey("CLSID\$id\LocalServer32")
        if (-not $key) { throw 'SldWorks.Application 缺少 LocalServer32。' }
        try { $command = [string]$key.GetValue('') } finally { $key.Dispose() }
        if ($command -notmatch '^(?:"([^"]+\.exe)"|(.+?\.exe))(?:\s|$)') { throw "无法识别 COM 启动路径：$command" }
        $exe = if ($Matches[1]) { $Matches[1] } else { $Matches[2] }
        $exe = [Environment]::ExpandEnvironmentVariables($exe)
        if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "COM 指向不存在的文件：$exe" }
        $exe = (Get-Item -LiteralPath $exe).FullName
        Assert-X64Exe $exe
        return [pscustomobject]@{ clsid=$id; exe=$exe; directory=(Split-Path -Parent $exe) }
    } finally { $classes.Dispose() }
}

function Resolve-SwInstallation([string]$SwInstallDir, [int]$TargetYear) {
    $registered = Get-RegisteredSw $TargetYear
    $source = 'COM 注册'
    if ($SwInstallDir) { $source = '显式参数' }
    elseif ($env:SW_INSTALL_DIR) { $SwInstallDir=$env:SW_INSTALL_DIR; $source='SW_INSTALL_DIR' }
    else { $SwInstallDir=$registered.directory }
    $SwInstallDir = (Get-Item -LiteralPath $SwInstallDir -ErrorAction Stop).FullName
    $exe = Join-Path $SwInstallDir 'SLDWORKS.exe'
    foreach ($name in @('SLDWORKS.exe','api\redist\SolidWorks.Interop.sldworks.dll','api\redist\SolidWorks.Interop.swconst.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $SwInstallDir $name) -PathType Leaf)) { throw "安装目录缺少 $name ：$SwInstallDir" }
    }
    if ((Get-Sha256 $exe) -ne (Get-Sha256 $registered.exe)) {
        throw '指定目录与默认 COM 注册的 SOLIDWORKS 可执行文件版本不一致。SW_INSTALL_DIR 只选择 Interop 来源，不能切换 COM 应用版本。'
    }
    $fileVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
    $interopVersionObj = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $SwInstallDir 'api\redist\SolidWorks.Interop.sldworks.dll')).Version
    if ($interopVersionObj.Major -eq 33) { throw $script:Sw2025LegacyMessage }
    if ($interopVersionObj.Major -ne 34) { throw "不支持的 SOLIDWORKS Interop 主版本 $($interopVersionObj.Major)；$script:Sw2025LegacyMessage" }
    $interop = $interopVersionObj.ToString()
    return [pscustomobject]@{ directory=$SwInstallDir; detectedFrom=$source; registeredExe=$registered.exe; fileVersion=$fileVersion.FileVersion; interopVersion=$interop; stage1VersionMatch=(([version]$fileVersion.FileVersion).Major -eq 34 -and $interopVersionObj.Major -eq 34) }
}

function Invoke-CapturedProcess([string]$File, [string[]]$Arguments, [hashtable]$EnvironmentVariables=@{}, [int]$TimeoutSeconds=30) {
    $start = [Diagnostics.ProcessStartInfo]::new($File)
    $start.UseShellExecute=$false; $start.CreateNoWindow=$true
    $start.RedirectStandardOutput=$true; $start.RedirectStandardError=$true
    foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }
    foreach ($key in $EnvironmentVariables.Keys) { $start.Environment[$key]=[string]$EnvironmentVariables[$key] }
    $process=[Diagnostics.Process]::new(); $process.StartInfo=$start
    try {
        [void]$process.Start()
        $stdout=$process.StandardOutput.ReadToEndAsync(); $stderr=$process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutSeconds*1000)) { $process.Kill(); $process.WaitForExit(); throw "只读诊断进程超时：$File" }
        return [pscustomobject]@{ exitCode=$process.ExitCode; stdout=$stdout.GetAwaiter().GetResult(); stderr=$stderr.GetAwaiter().GetResult() }
    } finally { $process.Dispose() }
}

function Get-BundleRoot {
    $root = Split-Path -Parent $PSScriptRoot
    if (-not (Test-Path -LiteralPath (Join-Path $root 'distribution-manifest.json'))) { throw '请从已导出的分发目录运行此脚本；源码目录先运行 deployment\export.ps1。' }
    return $root
}

function Test-BundleIntegrity([string]$Root) {
    $manifest=Get-Content -LiteralPath (Join-Path $Root 'distribution-manifest.json') -Raw | ConvertFrom-Json -AsHashtable
    if ($manifest.formatVersion -ne 1) { throw '分发清单版本不受支持。' }
    foreach ($entry in $manifest.files.GetEnumerator()) {
        $path=[IO.Path]::GetFullPath((Join-Path $Root $entry.Key))
        if (-not $path.StartsWith($Root.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)) { throw '清单包含越界路径。' }
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Sha256 $path) -ne $entry.Value) { throw "分发文件缺失或校验不一致：$($entry.Key)" }
    }
    foreach ($sub in @('server','bin','runtime')) {
        $directory=Join-Path $Root $sub
        if (Test-Path -LiteralPath $directory) {
            foreach ($file in Get-ChildItem -LiteralPath $directory -File -Recurse) {
                $relative=[IO.Path]::GetRelativePath($Root,$file.FullName).Replace('\','/')
                if (-not $manifest.files.ContainsKey($relative)) { throw "运行目录出现清单以外的文件：$relative" }
            }
        }
    }
    return $manifest
}

function Resolve-DotnetHost([string]$Root, [string]$DotnetPath) {
    if (-not $DotnetPath) {
        $privateHost=Join-Path $Root 'runtime\dotnet.exe'
        $DotnetPath=if (Test-Path -LiteralPath $privateHost) { $privateHost } else { (Get-Command dotnet -ErrorAction Stop).Source }
    }
    $DotnetPath=(Resolve-Path -LiteralPath $DotnetPath).ProviderPath
    Assert-X64Exe $DotnetPath
    $r=Invoke-CapturedProcess $DotnetPath @('--list-runtimes')
    if ($r.exitCode -ne 0 -or $r.stdout -notmatch '(?m)^Microsoft.NETCore.App 10\.0\.\d+ ' -or $r.stdout -notmatch '(?m)^Microsoft.WindowsDesktop.App 10\.0\.\d+ ') {
        throw "需要完整 .NET 10 x64 Desktop Runtime（包含 NETCore 和 WindowsDesktop）：$($r.stderr)"
    }
    return [pscustomobject]@{ path=$DotnetPath; runtimes=$r.stdout.Trim(); privateRuntime=$DotnetPath.StartsWith((Join-Path $Root 'runtime')+'\',[StringComparison]::OrdinalIgnoreCase) }
}

function Get-DeploymentContext([string]$SwInstallDir, [string]$DotnetPath) {
    Assert-Platform
    $root=Get-BundleRoot
    $manifest=Test-BundleIntegrity $root
    $year=if ($manifest.ContainsKey('targetYear')) { [int]$manifest.targetYear } else { 0 }
    if ($year -eq 2025) { throw $script:Sw2025LegacyMessage }
    if ($year -and $year -ne 2026) { throw "目标 SW $year 不受支持；$script:Sw2025LegacyMessage" }
    $sw=Resolve-SwInstallation $SwInstallDir $year
    if ($year -and ([version]$sw.interopVersion).Major+1992 -ne $year) { throw "目标 SW $year 与本机 Interop 不匹配。" }
    $runtime=Resolve-DotnetHost $root $DotnetPath
    $environment=@{ SW_INSTALL_DIR=$sw.directory; DOTNET_ROOT=(Split-Path -Parent $runtime.path); DOTNET_ROOT_X64=(Split-Path -Parent $runtime.path); DOTNET_MULTILEVEL_LOOKUP='0'; DOTNET_ROLL_FORWARD='LatestPatch' }
    return [pscustomobject]@{ root=$root; manifest=$manifest; sw=$sw; runtime=$runtime; server=(Join-Path $root 'server\SolidworksMcp.dll'); environment=$environment }
}

function Write-JsonResult($Value, [string]$OutputPath) {
    $json=$Value | ConvertTo-Json -Depth 30
    if ($OutputPath) {
        $path=[IO.Path]::GetFullPath($OutputPath)
        if (Test-Path -LiteralPath $path) { throw "输出已存在，拒绝覆盖：$path" }
        [IO.File]::WriteAllText($path,$json,[Text.UTF8Encoding]::new($false))
    }
    $json
}
