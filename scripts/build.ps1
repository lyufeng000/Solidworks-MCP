param(
    [string]$SwInstallDir = $env:SW_INSTALL_DIR,
    [ValidateSet('2025','2026')][string]$TargetYear,
    [string]$PackageSource
)
$ErrorActionPreference = 'Stop'
if (-not $SwInstallDir) {
    $progId = if ($TargetYear) { "SldWorks.Application.$([int]$TargetYear - 1992)" } else { 'SldWorks.Application' }
    $clsid = (Get-Item -LiteralPath "Registry::HKEY_CLASSES_ROOT\$progId\CLSID").GetValue('')
    $command = (Get-Item -LiteralPath "Registry::HKEY_CLASSES_ROOT\CLSID\$clsid\LocalServer32").GetValue('')
    if ($command -notmatch '^"?(.+?\.exe)"?(?:\s|$)') { throw '请显式传入 -SwInstallDir。' }
    $SwInstallDir = Split-Path -Parent $Matches[1]
}
$SwInstallDir = (Resolve-Path -LiteralPath $SwInstallDir).ProviderPath
$projectRoot = Split-Path -Parent $PSScriptRoot
$projectFile = Join-Path $projectRoot 'src\SolidworksMcp\SolidworksMcp.csproj'
$serverDir = Join-Path $projectRoot 'artifacts\server'
$interops = @(
    'SolidWorks.Interop.sldworks.dll',
    'SolidWorks.Interop.swconst.dll',
    'SolidWorks.Interop.cosworks.dll',
    'SolidWorks.Interop.swmotionstudy.dll',
    'SolidWorks.Interop.gtswutilities.dll',
    'SolidWorks.Interop.sldcostingapi.dll',
    'SolidWorks.Interop.sustainability.dll',
    'SolidWorks.Interop.dsgnchk.dll',
    'SolidWorks.Interop.swdimxpert.dll'
)
$major = $null
foreach ($name in $interops) {
    if (-not (Test-Path -LiteralPath (Join-Path $SwInstallDir "api\redist\$name"))) {
        throw "未找到本机接口库：$name。请传入 -SwInstallDir。"
    }
    $version = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $SwInstallDir "api\redist\$name")).Version
    if ($null -eq $major) { $major = $version.Major }
    if ($major -notin 33,34 -or $major -ne $version.Major) { throw "不支持或混用 Interop 版本：$name $version" }
}
$year = $major + 1992
if ($TargetYear -and $year -ne [int]$TargetYear) { throw "指定目标 $TargetYear 与实际 Interop $year 不匹配。" }
$sourceArgs = if ($PackageSource) { @('--source', $PackageSource) }
dotnet restore $projectFile --locked-mode "-p:SwInstallDir=$SwInstallDir" @sourceArgs
if ($LASTEXITCODE -ne 0) { throw 'NuGet 依赖恢复失败。' }
# 发布 DLL 不写入开发机的绝对 PDB 路径。
dotnet publish $projectFile -p:DebugType=None -p:UseSharedCompilation=false -c Release --no-restore --nologo -o $serverDir "-p:SwInstallDir=$SwInstallDir"
if ($LASTEXITCODE -ne 0) { throw '构建失败。' }
$priorInstall = $env:SW_INSTALL_DIR
try {
    $env:SW_INSTALL_DIR = $SwInstallDir
    $stats = dotnet (Join-Path $serverDir 'SolidworksMcp.dll') --catalog-stats
} finally {
    $env:SW_INSTALL_DIR = $priorInstall
}
if ($LASTEXITCODE -ne 0 -or ([version]($stats | ConvertFrom-Json).assemblyVersion).Major -ne $major) {
    throw "构建后的目标版本验证失败：$year"
}
@{year=$year; interopVersion=($stats | ConvertFrom-Json).assemblyVersion} | ConvertTo-Json |
    Set-Content -LiteralPath (Join-Path $serverDir 'sw-target.json') -Encoding utf8NoBOM
Write-Output "SW $year 服务端已生成：$(Join-Path $serverDir 'SolidworksMcp.dll')"
Write-Output '运行时的 SW_INSTALL_DIR 也应指向相同安装目录。'
