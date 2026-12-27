param(
    [string]$AppDir = '',
    [string]$BinDir = '',
    [string]$SkillTarget = 'auto',
    [switch]$KeepSkill,
    [switch]$NoPause
)

$ErrorActionPreference = 'Stop'

if (-not $AppDir) { $AppDir = Join-Path $env:USERPROFILE '.local\apps\solidworks' }
if (-not $BinDir) { $BinDir = Join-Path $env:USERPROFILE '.local\bin' }

$AppDir = [IO.Path]::GetFullPath($AppDir)
$BinDir = [IO.Path]::GetFullPath($BinDir)
$binSwExe = Join-Path $BinDir 'sw.exe'
$binSwCfg = Join-Path $BinDir 'sw.cfg'

if ((Test-Path -LiteralPath $AppDir) -and
    (!(Test-Path -LiteralPath (Join-Path $AppDir 'server\SolidworksMcp.dll') -PathType Leaf) -or
    ((Get-Item -LiteralPath $AppDir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint))) {
    throw "拒绝移除未识别的应用目录：$AppDir"
}
if ((Test-Path -LiteralPath $binSwExe) -and (!(Test-Path -LiteralPath $binSwCfg) -or
    (Get-Content -LiteralPath $binSwCfg -Encoding UTF8) -notcontains "APP_DIR=$AppDir")) {
    throw "sw.cfg 与目标应用目录不匹配。"
}

# 1. Stop running daemon cleanly (never touches SLDWORKS.exe)
if (Test-Path -LiteralPath $binSwExe -PathType Leaf) {
    try {
        & $binSwExe daemon stop *> $null
        Start-Sleep -Milliseconds 300
    } catch {}
}

# 2. Remove Agent Skill unless -KeepSkill
if (-not $KeepSkill -and (Test-Path -LiteralPath $binSwExe -PathType Leaf)) {
    try {
        $res = & $binSwExe skill uninstall --target $SkillTarget
        if ($LASTEXITCODE -eq 0 -and $res) {
            foreach ($entry in ($res | ConvertFrom-Json).data.removed) {
                if ($entry.removed) { Write-Host "已卸载 Skill：$($entry.path)" }
                else { Write-Host "保留 Skill：$($entry.path) ($($entry.skippedReason))" }
            }
        }
    } catch {
        Write-Host "卸载 Skill 时出现警告：$($_.Exception.Message)" -ForegroundColor Yellow
    }
}

# 3. Ensure no process holds AppDir
$escaped = [Regex]::Escape($AppDir)
$procs = Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
    ($_.Name -in @('dotnet.exe', 'SolidworksMcp.exe', 'sw.exe')) -and
    (($_.CommandLine -and $_.CommandLine -match $escaped) -or ($_.ExecutablePath -and $_.ExecutablePath -match $escaped))
}
foreach ($p in $procs) {
    Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
}
if ($procs) { Start-Sleep -Milliseconds 400 }

# 4. Remove sw.exe + sw.cfg from BinDir
foreach ($f in @($binSwExe, $binSwCfg)) {
    if (Test-Path -LiteralPath $f -PathType Leaf) {
        Remove-Item -LiteralPath $f -Force
        Write-Host "已删除：$f"
    }
}

# 5. Remove AppDir
if (Test-Path -LiteralPath $AppDir -PathType Container) {
    $runningInsideApp = ([IO.Path]::GetFullPath($PSScriptRoot)).StartsWith($AppDir.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)
    if ($runningInsideApp) {
        Get-ChildItem -LiteralPath $AppDir -Force | Where-Object { $_.Name -notin @('uninstall.ps1', 'uninstall.cmd') } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host "已清理应用目录内容：$AppDir（当前卸载脚本退出后可手动删空目录）"
    } else {
        Remove-Item -LiteralPath $AppDir -Recurse -Force
        Write-Host "已删除应用目录：$AppDir"
    }
}

Write-Host '卸载完成（未改动你的 SOLIDWORKS 软件与模型文件）。' -ForegroundColor Green
