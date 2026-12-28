param(
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [string]$PrecisionPython,
    [string]$NativeDrawingTemplate
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$server = Join-Path $projectRoot 'artifacts\server\SolidworksMcp.dll'
if (-not (Test-Path -LiteralPath $server)) { throw '请先运行 scripts\build.ps1。' }
if (-not [IO.Path]::IsPathFullyQualified($OutputDirectory)) { throw '输出目录必须为绝对路径。' }
if (Test-Path -LiteralPath $OutputDirectory) { throw '请选择不存在的输出目录，避免覆盖。' }
$env:PYTHONIOENCODING = 'utf-8'
# Some add-ins fail to provide a callback when loaded via a DOS 8.3 path.
$swDir = $env:SW_INSTALL_DIR
if (-not $swDir) {
    $target = Get-Content -LiteralPath (Join-Path $projectRoot 'artifacts\server\sw-target.json') -Raw | ConvertFrom-Json
    $progId = "SldWorks.Application.$([int]$target.year - 1992)"
    $classId = (Get-Item -LiteralPath "Registry::HKEY_CLASSES_ROOT\$progId\CLSID").GetValue('')
    $command = (Get-Item -LiteralPath "Registry::HKEY_CLASSES_ROOT\CLSID\$classId\LocalServer32").GetValue('')
    if ($command -notmatch '^"?(.+?\.exe)"?(?:\s|$)') { throw '请设置 SW_INSTALL_DIR。' }
    $swDir = Split-Path -Parent $Matches[1]
}
$env:SW_INSTALL_DIR = (Get-Item -LiteralPath $swDir -ErrorAction Stop).FullName
if ($NativeDrawingTemplate) {
    if ($env:SW_TEST_PROCESS_ID -or (Get-Process -Name SLDWORKS -ErrorAction SilentlyContinue)) {
        throw '原生专项需要独占的空白桌面，不能指定已有 SW 实例。'
    }
    $NativeDrawingTemplate = (Get-Item -LiteralPath $NativeDrawingTemplate -ErrorAction Stop).FullName
}
dotnet run --project (Join-Path $projectRoot 'tests\Offline\Offline.csproj')
if ($LASTEXITCODE -ne 0) { throw '版本及内置 Flow 离线测试未通过。' }
python (Join-Path $projectRoot 'tests\protocol.py') --dll $server --output (Join-Path $OutputDirectory 'protocol') --schema (Join-Path $OutputDirectory 'tool-schema.json')
if ($LASTEXITCODE -ne 0) { throw 'MCP 协议与目录验收未通过；查看 protocol\result.json。' }
if ($NativeDrawingTemplate) {
    $nativeCases = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'native-suites.json') -Raw | ConvertFrom-Json
    foreach ($case in $nativeCases) {
        $caseOutput = Join-Path $OutputDirectory "native-$case"
        python (Join-Path $projectRoot 'tests\native_workflows.py') --dll $server --output $caseOutput --case $case --template $NativeDrawingTemplate
        if ($LASTEXITCODE -ne 0) { throw "原生专项 $case 失败，请检查 $caseOutput。" }
    }
}
if ($env:SW_TEST_PROCESS_ID) {
    python (Join-Path $projectRoot 'tests\cli_safety.py') --exe (Join-Path $projectRoot 'artifacts\server\SolidworksMcp.exe') --output (Join-Path $OutputDirectory 'cli-safety')
    if ($LASTEXITCODE -ne 0) { throw 'CLI 写入保护回归失败。' }
}
python (Join-Path $projectRoot 'tests\smoke.py') --dll $server --output (Join-Path $OutputDirectory 'smoke')
if ($LASTEXITCODE -ne 0) { throw '零件/装配验收未通过；查看 smoke\result.json。' }
python (Join-Path $projectRoot 'tests\features.py') --dll $server --output (Join-Path $OutputDirectory 'features')
if ($LASTEXITCODE -ne 0) { throw '特征验收未通过；查看 features\result.json。' }
python (Join-Path $projectRoot 'tests\remaining_tools.py') --dll $server --output (Join-Path $OutputDirectory 'remaining')
if ($LASTEXITCODE -ne 0) { throw '剩余工具实机验收未通过；查看 remaining\result.json。' }
python (Join-Path $projectRoot 'tests\mechanical.py') --dll $server --output (Join-Path $OutputDirectory 'mechanical')
$mechanicalExit = $LASTEXITCODE
if ($mechanicalExit -notin @(0,2)) { throw '复杂零件/装配功能验收未通过；查看 mechanical\result.json。' }
python (Join-Path $projectRoot 'tests\precision.py') --dll $server --output (Join-Path $OutputDirectory 'precision')
if ($LASTEXITCODE -ne 0) { throw '交叉孔精度回归未通过；查看 precision\result.json。' }
python (Join-Path $projectRoot 'tests\advanced.py') --dll $server --output (Join-Path $OutputDirectory 'advanced')
if ($LASTEXITCODE -ne 0) { throw '阵列/扫描/放样与复杂装配验收未通过；查看 advanced\result.json。' }
python (Join-Path $projectRoot 'tests\guided_acceptance.py') --dll $server --output (Join-Path $OutputDirectory 'guided')
$guidedExit = $LASTEXITCODE
if ($guidedExit -notin @(0,2)) { throw '导引、闭合放样及夹具功能实测未完成；查看 guided\result.json。' }
python (Join-Path $projectRoot 'tests\analytic.py') --dll $server --guided (Join-Path $OutputDirectory 'guided') --output (Join-Path $OutputDirectory 'analytic')
if ($LASTEXITCODE -ne 0) { throw '解析导引参数和依赖回归失败；查看 analytic\result.json。' }
python (Join-Path $projectRoot 'tests\freeform.py') --dll $server --output (Join-Path $OutputDirectory 'freeform')
if ($LASTEXITCODE -ne 0) { throw '样条、扭转及机械装配实测失败；查看 freeform\result.json。' }
python (Join-Path $projectRoot 'tests\quiet_events.py') --dll $server --output (Join-Path $OutputDirectory 'quiet-events')
if ($LASTEXITCODE -ne 0) { throw '事件音效作用域及原偏好恢复失败；查看 quiet-events\result.json。' }
python (Join-Path $projectRoot 'tests\simulation.py') --dll $server --output (Join-Path $OutputDirectory 'simulation')
if ($LASTEXITCODE -ne 0) { throw 'Simulation 力学与热学实测失败；查看 simulation\result.json。' }
python (Join-Path $projectRoot 'tests\analysis_plugins.py') --dll $server --output (Join-Path $OutputDirectory 'analysis-plugins')
if ($LASTEXITCODE -ne 0) { throw '分析插件实测失败；查看 analysis-plugins\result.json。' }
python (Join-Path $projectRoot 'tests\phase2_plugins.py') --dll $server --output (Join-Path $OutputDirectory 'phase2-plugins')
if ($LASTEXITCODE -ne 0) { throw 'Phase 2 插件与 DFM/模具分析实测失败；查看 phase2-plugins\result.json。' }
if ($PrecisionPython) {
    & $PrecisionPython (Join-Path $projectRoot 'tests\occt_precision.py') --mechanical (Join-Path $OutputDirectory 'mechanical') --precision (Join-Path $OutputDirectory 'precision') --advanced (Join-Path $OutputDirectory 'advanced') --guided (Join-Path $OutputDirectory 'guided') --analytic (Join-Path $OutputDirectory 'analytic') --output (Join-Path $OutputDirectory 'occt-precision.json')
    $precisionExit = $LASTEXITCODE
    if ($precisionExit -notin @(0,2)) { throw '独立 STEP 几何检查执行失败。' }
    & $PrecisionPython (Join-Path $projectRoot 'tests\occt_freeform.py') --results (Join-Path $OutputDirectory 'freeform') --output (Join-Path $OutputDirectory 'occt-freeform.json')
    if ($LASTEXITCODE -ne 0) { throw '样条/扭转的独立 STEP 几何检查失败。' }
} else { $precisionExit = 0; Write-Warning '未指定 PrecisionPython，本次没有独立 STEP 复核。' }
python (Join-Path $projectRoot 'scripts\collect-verification.py') --results $OutputDirectory --output (Join-Path $OutputDirectory 'summary.json')
$summaryExit = $LASTEXITCODE
if ($summaryExit -notin @(0,2)) { throw '验收汇总失败。' }
if ($mechanicalExit -eq 2 -or $precisionExit -eq 2 -or $guidedExit -eq 2 -or $summaryExit -eq 2) {
    Write-Warning "验收执行完成，但精度、覆盖或窗口状态准入仍有未通过项；结果目录：$OutputDirectory"
    exit 2
}
Write-Output "本次配置的验收通过，结果目录：$OutputDirectory"
