param(
    [string]$AppDir = '',
    [string]$BinDir = '',
    [string]$SkillTarget = 'auto',
    [switch]$KeepSkill,
    [switch]$NoPause
)

$ErrorActionPreference = 'Stop'

# A versioned installation owns a private launcher as well as a stable entry elsewhere.
$localReceipt = Join-Path $PSScriptRoot '.solidworks-managed.json'
if (!$AppDir -and (Split-Path -Leaf $PSCommandPath) -eq 'uninstall.ps1' -and (Test-Path -LiteralPath $localReceipt -PathType Leaf)) {
    $local = Get-Content -LiteralPath $localReceipt -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($local.product -eq 'SolidworksMcp' -and $local.entryDir) {
        $AppDir = $PSScriptRoot
        if (!$BinDir) { $BinDir = $local.entryDir }
    }
}
if (-not $AppDir) { $AppDir = Join-Path $env:USERPROFILE '.local\apps\solidworks' }
if (-not $BinDir) { $BinDir = Join-Path $env:USERPROFILE '.local\bin' }

$helper = if ((Split-Path -Leaf $PSCommandPath) -eq 'bundle-uninstall.ps1') {
    Join-Path $PSScriptRoot 'managed-install.ps1'
} else { Join-Path $PSScriptRoot 'deployment\managed-install.ps1' }
. $helper
$AppDir = Get-SwFullPath $AppDir
$BinDir = Get-SwFullPath $BinDir
Assert-SwEntries $AppDir $BinDir
$owned = Get-SwOwned $AppDir
$binSwExe = Join-Path $BinDir 'sw.exe'
$binSwCfg = Join-Path $BinDir 'sw.cfg'
if (!$owned.Count) { throw '缺少受管文件清单，拒绝删除未知安装目录。' }
# Assert-SwEntries verifies both the stable launcher and the bundled copy.
$stateFile = "$BinDir.sw-update\state.json"
$stateHash = $null
if (Test-Path -LiteralPath $stateFile -PathType Leaf) {
    Assert-SwLocation $stateFile
    $stateHash = Get-SwDigest $stateFile
    $state = Get-Content -LiteralPath $stateFile -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($state.product -ne 'SolidworksMcp' -or $state.pending -or
        ($state.currentHash -and $state.currentHash -ne (Get-SwDigest $binSwCfg))) {
        throw '更新记录不匹配或切换未完成，请先使用 update.ps1 恢复。'
    }
}
Stop-SwOwnedDaemon $AppDir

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

Stop-SwOwnedDaemon $AppDir
Assert-SwEntries $AppDir $BinDir
if ($stateHash) {
    # Allow a future fresh install. Discard old auto-update consent, keep history and other versions.
    $clean = @{ product='SolidworksMcp'; policy='manual'; channel='stable'; history=@($state.history)
        slots=@($state.slots | Where-Object { $_.root -ine $AppDir }) }
    $tmp = $stateFile + '.' + [guid]::NewGuid().ToString('N')
    try {
        [IO.File]::WriteAllText($tmp, ($clean | ConvertTo-Json -Depth 12 -Compress), [Text.UTF8Encoding]::new($false))
        Publish-SwManagedFile $tmp $stateFile $stateHash
    } finally { [IO.File]::Delete($tmp) }
}
foreach ($path in @($binSwExe,$binSwCfg)) {
    if ([IO.File]::Exists($path)) { [IO.File]::Delete($path) }
}

# Only reclaim a stamped registration for this exact binary, never another version or startup preference.
function Get-SwRegValue([string]$Path, [string]$Name) {
    if (!(Test-Path -LiteralPath $Path)) { return $null }
    $props = Get-ItemProperty -LiteralPath $Path -ErrorAction SilentlyContinue
    if (!$props) { return $null }
    $prop = $props.PSObject.Properties[$Name]
    if ($prop) { return $prop.Value }
    return $null
}

if (!(Get-Process -Name SLDWORKS -ErrorAction SilentlyContinue) -and $owned['server/SolidworksMcp.BridgeAddin.dll']) {
    $clsid = '{9F4E2C81-6A73-4D15-B8E4-3C9A1F7D5E26}'
    $cls = "HKCU:\Software\Classes\CLSID\$clsid"
    $prog = 'HKCU:\Software\Classes\SolidworksMcp.BridgeAddin.1'
    $owner = Get-SwRegValue $cls 'SolidworksMcpOwner'
    $linked = Get-SwRegValue $prog 'SolidworksMcpOwner'
    $source = Get-SwChild $AppDir 'server/SolidworksMcp.BridgeAddin.dll'
    $classSource = Get-SwRegValue $cls 'SolidworksMcpSource'
    $progSource = Get-SwRegValue $prog 'SolidworksMcpSource'
    $code = Get-SwRegValue "$cls\InprocServer32" 'CodeBase'
    $digest = $owned['server/SolidworksMcp.BridgeAddin.dll']
    $sha8 = $digest.Substring(0,8).ToLowerInvariant()
    $shadow = Join-Path $env:LOCALAPPDATA ("SolidworksMcp\bridge-shadow\$sha8\SolidworksMcp.BridgeAddin.$sha8.dll")
    $codePath = $null
    if ($code) {
        try {
            $uri = [Uri]$code
            if ($uri.IsFile) { $codePath = [IO.Path]::GetFullPath($uri.LocalPath) }
        } catch { $codePath = $null }
    }
    if ($owner -match '^[0-9a-f]{32}$' -and $owner -eq $linked -and
        $source -ieq $classSource -and $source -ieq $progSource -and
        (Test-Path -LiteralPath $source -PathType Leaf) -and (Get-SwDigest $source) -eq $digest -and
        $codePath -and $codePath -ieq ([IO.Path]::GetFullPath($shadow)) -and
        (Test-Path -LiteralPath $shadow -PathType Leaf) -and (Get-SwDigest $shadow) -eq $digest) {
        Assert-SwLocation $shadow
        Remove-Item -LiteralPath $prog,$cls -Recurse -Force
        try { [IO.File]::Delete($shadow); [IO.Directory]::Delete([IO.Path]::GetDirectoryName($shadow),$false) } catch { Write-Warning $_ }
    }
}
Remove-SwOwnedFiles $AppDir $owned

Write-Host '卸载完成（未改动你的 SOLIDWORKS 软件与模型文件）。' -ForegroundColor Green
