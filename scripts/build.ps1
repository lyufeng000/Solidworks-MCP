param(
    [string]$SwInstallDir = 'C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS'
)
$ErrorActionPreference = 'Stop'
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
foreach ($name in $interops) {
    if (-not (Test-Path -LiteralPath (Join-Path $SwInstallDir "api\redist\$name"))) {
        throw "未找到本机接口库：$name。请传入 -SwInstallDir。"
    }
}
dotnet restore $projectFile --locked-mode "-p:SwInstallDir=$SwInstallDir"
if ($LASTEXITCODE -ne 0) { throw 'NuGet 依赖恢复失败。' }
dotnet publish $projectFile -c Release --no-restore --nologo -o $serverDir "-p:SwInstallDir=$SwInstallDir"
if ($LASTEXITCODE -ne 0) { throw '构建失败。' }
Write-Output "服务端已生成：$(Join-Path $serverDir 'SolidworksMcp.dll')"
Write-Output '运行时的 SW_INSTALL_DIR 也应指向相同安装目录。'
