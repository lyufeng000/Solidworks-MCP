#requires -Version 7.0
param(
    [string]$Version = '',
    [string]$ServerDirectory,
    [string]$OutputRoot = '',
    [string]$SwInstallDir = $env:SW_INSTALL_DIR,
    [string]$TargetYear,
    [string]$DotnetRoot = '',
    [string]$PackageSource = '',
    [ValidateSet('standalone','lite')][string[]]$Modes = @('standalone','lite'),
    [switch]$SkipBuild,
    [switch]$SkipSkillArchive
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$sw2025Message = '当前主干仅支持 SOLIDWORKS 2026；SOLIDWORKS 2025 请使用历史归档版本 v1.1.1。'
if ($TargetYear) {
    if ($TargetYear -eq '2025') { throw $sw2025Message }
    if ($TargetYear -ne '2026') { throw "不支持的 -TargetYear '$TargetYear'；$sw2025Message" }
}

$projectRoot = Split-Path -Parent $PSScriptRoot
if ($ServerDirectory -and !$SkipBuild) { throw '-ServerDirectory requires -SkipBuild.' }
if (!$ServerDirectory) { $ServerDirectory = Join-Path $projectRoot 'artifacts\server' }
$skillEntry = Get-Content -Raw -LiteralPath (Join-Path $projectRoot 'skills\solidworks\SKILL.md')
if ($skillEntry -notmatch '(?m)^  version: "(\d+\.\d+\.\d+)"\r?$') { throw 'Skill 缺少版本号。' }
$cleanVersion = 'v' + $Matches[1]
if ($Version -and $Version.Trim() -cne $cleanVersion) { throw "Expected -Version $cleanVersion to match SKILL.md." }
$setup = Join-Path $projectRoot 'skills\solidworks\scripts\setup.ps1'
if (!(Select-String -LiteralPath (Join-Path $PSScriptRoot 'install-remote.ps1') -SimpleMatch (Get-FileHash -LiteralPath $setup).Hash)) {
    throw 'install-remote.ps1 setupHash is stale.'
}
$bundleVer = $cleanVersion.TrimStart('v', 'V')
if (-not $OutputRoot) {
    $OutputRoot = Join-Path $projectRoot ("dist\releases\$cleanVersion")
}
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
if (Test-Path -LiteralPath $OutputRoot) {
    if (!(Test-Path -LiteralPath $OutputRoot -PathType Container) -or
        (Get-ChildItem -Force -LiteralPath $OutputRoot | Select-Object -First 1)) {
        throw "发行目录必须为空，请用 -OutputRoot 指定新目录。已保留 $OutputRoot"
    }
} else {
    New-Item -ItemType Directory -Path $OutputRoot | Out-Null
}

# 1. Build server + native sw.exe launcher
if (-not $SkipBuild) {
    $buildArgs = @{}
    if ($SwInstallDir) { $buildArgs['SwInstallDir'] = $SwInstallDir }
    if ($TargetYear) { $buildArgs['TargetYear'] = $TargetYear }
    if ($PackageSource) { $buildArgs['PackageSource'] = $PackageSource }
    & (Join-Path $PSScriptRoot 'build.ps1') @buildArgs
    if ((Test-Path variable:LASTEXITCODE) -and $LASTEXITCODE -ne 0) { throw 'scripts\build.ps1 执行失败。' }
}

$launcherExe = Join-Path $projectRoot 'artifacts\launcher\sw.exe'
. (Join-Path $projectRoot 'deployment\managed-install.ps1')
Assert-SwCandidateHashes $ServerDirectory $launcherExe
$launcherInfo = [pscustomobject]@{
    path = $launcherExe
    kind = 'cached'
    bytes = (Get-Item -LiteralPath $launcherExe).Length
    sha256 = Get-SwDigest $launcherExe
}

$targetMetaPath = Join-Path $ServerDirectory 'sw-target.json'
if (-not (Test-Path -LiteralPath $targetMetaPath -PathType Leaf)) {
    throw "缺少 $targetMetaPath，请先运行 scripts\build.ps1。"
}
foreach ($bridgeName in @(
    'SolidworksMcp.InspectionBridge.dll',
    'SolidworksMcp.NativeBridge.dll',
    'SolidworksMcp.BridgeAddin.dll'
)) {
    $bridgePath = Join-Path $ServerDirectory $bridgeName
    if (-not (Test-Path -LiteralPath $bridgePath -PathType Leaf)) {
        throw "缺少必需的进程内桥接组件：$bridgePath，请先运行 scripts\build.ps1。"
    }
}
$targetMeta = Get-Content -LiteralPath $targetMetaPath -Raw | ConvertFrom-Json
$year = [int]$targetMeta.year
if ($year -eq 2025) { throw $sw2025Message }
if ($year -ne 2026) { throw "当前构建目标 SW $year 不受支持；$sw2025Message" }
if ($TargetYear -and $year -ne [int]$TargetYear) {
    throw "当前构建目标 SW $year 与 -TargetYear $TargetYear 不一致。"
}

function Write-Sha256Sidecar([string]$ZipPath) {
    $hash = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $name = [IO.Path]::GetFileName($ZipPath)
    [IO.File]::WriteAllText("$ZipPath.sha256", "$hash  $name`n", [Text.UTF8Encoding]::new($false))
    return $hash
}

$stagingRoot = Join-Path $OutputRoot ("staging-sw$year")
New-Item -ItemType Directory -Path $stagingRoot | Out-Null

$artifacts = [Collections.Generic.List[object]]::new()
$exportScript = Join-Path $projectRoot 'deployment\export.ps1'

foreach ($m in $Modes) {
    $exportMode = if ($m -eq 'standalone') { 'private-runtime' } else { 'framework-dependent' }
    $bundleName = "SolidworksCli-$cleanVersion-sw$year-win-x64-$m"
    $stageDir = Join-Path $stagingRoot $bundleName
    $exportArgs = @{
        OutputDirectory = $stageDir
        Mode = $exportMode
        BundleVersion = $bundleVer
        ServerDirectory = $ServerDirectory
    }
    if ($DotnetRoot) { $exportArgs['DotnetRoot'] = $DotnetRoot }
    $exportJson = & $exportScript @exportArgs
    if ((Test-Path variable:LASTEXITCODE) -and $LASTEXITCODE -ne 0) { throw "导出 $m 发行目录失败。" }

    $zipPath = Join-Path $OutputRoot "$bundleName.zip"
    Compress-Archive -Path (Join-Path $stageDir '*') -DestinationPath $zipPath -CompressionLevel Optimal
    $zipHash = Write-Sha256Sidecar $zipPath
    $artifacts.Add([ordered]@{
        kind = $m
        targetYear = $year
        file = [IO.Path]::GetFileName($zipPath)
        path = $zipPath
        bytes = (Get-Item -LiteralPath $zipPath).Length
        sha256 = $zipHash
        stagingDir = $stageDir
    })
}

# Standalone Skill-only archive (for Skill marketplaces or manual Agent install)
if (-not $SkipSkillArchive) {
    $skillZip = Join-Path $OutputRoot "solidworks-skill-$cleanVersion.zip"
    Compress-Archive -Path (Join-Path $projectRoot 'skills\solidworks') -DestinationPath $skillZip -CompressionLevel Optimal
    $skillHash = Write-Sha256Sidecar $skillZip
    $artifacts.Add([ordered]@{
        kind = 'skill-only'
        targetYear = $null
        file = [IO.Path]::GetFileName($skillZip)
        path = $skillZip
        bytes = (Get-Item -LiteralPath $skillZip).Length
        sha256 = $skillHash
        stagingDir = (Join-Path $projectRoot 'skills\solidworks')
    })
}

# Keep release installs independent of the source tree and network for -FromZip.
Copy-Item -LiteralPath $setup -Destination (Join-Path $OutputRoot 'install-remote.ps1') -Force

# Portable recovery entry for older installations without sw update.
$update = Join-Path $OutputRoot 'update.ps1'
Copy-Item -LiteralPath (Join-Path $projectRoot 'skills\solidworks\scripts\update.ps1') -Destination $update
$null = Write-Sha256Sidecar $update
$null = Write-Sha256Sidecar (Join-Path $OutputRoot 'install-remote.ps1')
# Rebuild combined SHA256SUMS.txt for every executable entry and package.
$sumLines = @(Get-ChildItem -LiteralPath $OutputRoot -File | Where-Object Extension -in '.zip','.ps1' | Sort-Object Name | ForEach-Object {
    $h = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$h  $($_.Name)"
})
[IO.File]::WriteAllText((Join-Path $OutputRoot 'SHA256SUMS.txt'), ($sumLines -join "`n") + "`n", [Text.UTF8Encoding]::new($false))

[ordered]@{
    version = $cleanVersion
    targetYear = $year
    interopVersion = $targetMeta.interopVersion
    launcher = $launcherInfo
    outputRoot = $OutputRoot
    artifacts = @($artifacts.ToArray())
    checksumFile = (Join-Path $OutputRoot 'SHA256SUMS.txt')
} | ConvertTo-Json -Depth 6
