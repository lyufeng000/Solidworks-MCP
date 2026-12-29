param(
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [string]$PrecisionPython,
    [string]$NativeDrawingTemplate,
    [switch]$PauseBeforeInteractive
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
if ($env:PYTHONOPTIMIZE) { throw '请启用 Python 断言，清除 PYTHONOPTIMIZE。' }
$full = [bool]($NativeDrawingTemplate -and $PrecisionPython)
$null = New-Item -ItemType Directory -Path $OutputDirectory -ErrorAction Stop
try {
    python (Join-Path $PSScriptRoot 'audit-release.py')
    if ($LASTEXITCODE) { throw '构建输入与产物审计失败。' }
    python (Join-Path $projectRoot 'tests\release_pipeline.py')
    if ($LASTEXITCODE) { throw '离线发布门禁回归未通过。' }
    dotnet run --project (Join-Path $projectRoot 'tests\Offline\Offline.csproj')
    if ($LASTEXITCODE -ne 0) { throw '版本及内置 Flow 离线测试未通过。' }
    python (Join-Path $projectRoot 'tests\protocol.py') --dll $server --output (Join-Path $OutputDirectory 'protocol') --schema (Join-Path $OutputDirectory 'tool-schema.json')
    if ($LASTEXITCODE -ne 0) { throw 'MCP 协议与目录验收未通过；查看 protocol\result.json。' }
    if ($NativeDrawingTemplate) {
        $nativeCases = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'native-suites.json') -Raw | ConvertFrom-Json
        $interactive = @('tolerance', 'plastics')
        if ($PauseBeforeInteractive) {
            $nativeCases = @($nativeCases | Where-Object { $_ -notin $interactive }) +
                           @($nativeCases | Where-Object { $_ -in $interactive })
        }
        foreach ($case in $nativeCases) {
            if (Test-Path -LiteralPath (Join-Path $OutputDirectory 'stop-requested')) { throw '收到验收停止请求。' }
            if ($PauseBeforeInteractive -and $case -in $interactive) {
                $ready = Join-Path $OutputDirectory "ready-$case"
                Write-Output "等待独占桌面，确认可使用前台和鼠标后创建空文件 $ready"
                while (!(Test-Path -LiteralPath $ready -PathType Leaf)) {
                    if (Test-Path -LiteralPath (Join-Path $OutputDirectory 'stop-requested')) { throw '收到验收停止请求。' }
                    Start-Sleep -Seconds 1
                }
            }
            $caseOutput = Join-Path $OutputDirectory "native-$case"
            python (Join-Path $projectRoot 'tests\native_workflows.py') --dll $server --output $caseOutput --case $case --template $NativeDrawingTemplate
            if ($LASTEXITCODE -ne 0) { throw "原生专项 $case 失败，请检查 $caseOutput。" }
        }
    }
    python (Join-Path $projectRoot 'tests\controlled_verification.py') --dll $server --output $OutputDirectory
    if ($LASTEXITCODE) { throw '常规套件、CLI 验收或会话清理失败。' }
    if ($PrecisionPython) {
        & $PrecisionPython (Join-Path $projectRoot 'tests\occt_precision.py') --mechanical (Join-Path $OutputDirectory 'mechanical') --precision (Join-Path $OutputDirectory 'precision') --advanced (Join-Path $OutputDirectory 'advanced') --guided (Join-Path $OutputDirectory 'guided') --analytic (Join-Path $OutputDirectory 'analytic') --output (Join-Path $OutputDirectory 'occt-precision.json')
        if ($LASTEXITCODE) { throw '独立 STEP 检查失败。' }
        & $PrecisionPython (Join-Path $projectRoot 'tests\occt_freeform.py') --results (Join-Path $OutputDirectory 'freeform') --output (Join-Path $OutputDirectory 'occt-freeform.json')
        if ($LASTEXITCODE) { throw '样条和扭转独立检查失败。' }
    }
} finally {
    $collect = @('--results', $OutputDirectory, '--output', (Join-Path $OutputDirectory 'summary.json'))
    if (!$full) { $collect += '--basic' }
    python (Join-Path $PSScriptRoot 'collect-verification.py') @collect
    $summaryExit = $LASTEXITCODE
}
if ($summaryExit) { throw "验收有失败或必测项缺失。请查看 $OutputDirectory\summary.json" }
if ($full) {
    python (Join-Path $PSScriptRoot 'audit-release.py') --results $OutputDirectory
    if ($LASTEXITCODE) { throw '原始记录复核失败。' }
    Write-Output "完整候选验收通过。结果目录 $OutputDirectory"
} else {
    Write-Warning "仅基础验收通过。完整模式需要同时指定 NativeDrawingTemplate 和 PrecisionPython。结果目录 $OutputDirectory"
}
