param(
    [string]$SwInstallDir = $env:SW_INSTALL_DIR,
    [string]$TargetYear,
    [string]$PackageSource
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
        $clsidKey = Get-Item -LiteralPath 'Registry::HKEY_CLASSES_ROOT\SldWorks.Application\CLSID' -ErrorAction Stop
    }
    $clsid = $clsidKey.GetValue('')
    $command = (Get-Item -LiteralPath "Registry::HKEY_CLASSES_ROOT\CLSID\$clsid\LocalServer32").GetValue('')
    if ($command -notmatch '^"?(.+?\.exe)"?(?:\s|$)') { throw '请显式传入 -SwInstallDir。' }
    $SwInstallDir = Split-Path -Parent $Matches[1]
}
$SwInstallDir = (Get-Item -LiteralPath $SwInstallDir -ErrorAction Stop).FullName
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
    if ($version.Major -eq 33) { throw "$sw2025Message（检测到 $name $version）" }
    if ($null -eq $major) { $major = $version.Major }
    if ($major -ne 34 -or $major -ne $version.Major) { throw "不支持或混用 Interop 版本：$name $version；$sw2025Message" }
}
$year = $major + 1992
if ($TargetYear -and $year -ne [int]$TargetYear) { throw "指定目标 $TargetYear 与实际 Interop $year 不匹配。" }
$sourceArgs = if ($PackageSource) { @('--source', $PackageSource) }
dotnet restore $projectFile --locked-mode "-p:SwInstallDir=$SwInstallDir" @sourceArgs
if ($LASTEXITCODE -ne 0) { throw 'NuGet 依赖恢复失败。' }
# 发布 DLL 不写入开发机的绝对 PDB 路径。
dotnet publish $projectFile -p:DebugType=None -p:UseSharedCompilation=false -c Release --no-restore --nologo -o $serverDir "-p:SwInstallDir=$SwInstallDir"
if ($LASTEXITCODE -ne 0) { throw '构建失败。' }
# SOLIDWORKS hosts its managed add-ins in the desktop CLR. Build a small companion
# against the installed type information, without copying vendor assemblies.
$bridge = Join-Path $serverDir 'SolidworksMcp.InspectionBridge.dll'
$inspection = Join-Path $SwInstallDir '..\SOLIDWORKS Inspection\SWAddin\SolidWorks.Interop.swinspectionAddIn.dll'
$published = Join-Path $SwInstallDir 'api\redist\SolidWorks.Interop.swpublished.dll'
if ((Test-Path -LiteralPath $inspection) -and (Test-Path -LiteralPath $published) -and
    ([Reflection.AssemblyName]::GetAssemblyName((Resolve-Path -LiteralPath $inspection).Path)).Version.Major -eq $major) {
    $frameworkCompiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $bridgeSource = Join-Path $projectRoot 'src\InspectionBridge\InspectionBridge.cs'
    & $frameworkCompiler /nologo /target:library /platform:x64 /optimize+ "/out:$bridge" "/link:$published" "/link:$inspection" "/link:$SwInstallDir\api\redist\SolidWorks.Interop.sldworks.dll" $bridgeSource
    if ($LASTEXITCODE -ne 0) { throw 'Inspection 桥接构建失败。' }
} elseif (Test-Path -LiteralPath $bridge -PathType Leaf) {
    Remove-Item -LiteralPath $bridge
}
$nativeBridge = Join-Path $serverDir 'SolidworksMcp.NativeBridge.dll'
if ($major -eq 34 -and (Test-Path -LiteralPath $published)) {
    $frameworkCompiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $nativeSource = Join-Path $projectRoot 'src\NativeBridge\NativeBridge.cs'
    & $frameworkCompiler /nologo /warnaserror+ /target:library /platform:x64 /optimize+ "/out:$nativeBridge" "/link:$published" "/link:$SwInstallDir\api\redist\SolidWorks.Interop.sldworks.dll" $nativeSource
    if ($LASTEXITCODE -ne 0) { throw '进程内接口桥接构建失败。' }
} elseif (Test-Path -LiteralPath $nativeBridge -PathType Leaf) {
    Remove-Item -LiteralPath $nativeBridge
}
$bridgeAddin = Join-Path $serverDir 'SolidworksMcp.BridgeAddin.dll'
if ($major -eq 34 -and (Test-Path -LiteralPath $published)) {
    $frameworkCompiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $bridgeAddinSource = Join-Path $projectRoot 'src\BridgeAddin\BridgeAddin.cs'
    $bridgeAddinArgs = @(
        '/nologo',
        '/warnaserror+',
        '/target:library',
        '/platform:x64',
        '/optimize+',
        "/out:$bridgeAddin",
        '/r:System.Web.Extensions.dll',
        "/link:$published",
        "/link:$SwInstallDir\api\redist\SolidWorks.Interop.sldworks.dll"
    )
    if ((Test-Path -LiteralPath $inspection) -and
        ([Reflection.AssemblyName]::GetAssemblyName((Resolve-Path -LiteralPath $inspection).Path)).Version.Major -eq $major) {
        $bridgeAddinArgs += '/define:HAS_INSPECTION_INTEROP'
        $bridgeAddinArgs += "/link:$inspection"
    }
    $bridgeAddinArgs += $bridgeAddinSource
    & $frameworkCompiler @bridgeAddinArgs
    if ($LASTEXITCODE -ne 0) { throw '统一常驻桥接组件 SolidworksMcp.BridgeAddin.dll 构建失败。' }
} elseif (Test-Path -LiteralPath $bridgeAddin -PathType Leaf) {
    Remove-Item -LiteralPath $bridgeAddin
}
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
