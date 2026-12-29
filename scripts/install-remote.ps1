#requires -Version 5.1
param(
    [string]$Version = 'latest',
    [string]$TargetYear = '',
    [ValidateSet('auto','standalone','lite')][string]$Mode = 'auto',
    [string]$SkillTarget = 'auto',
    [string]$Repo = 'lyufeng000/Solidworks-MCP',
    [string]$AppDir = '',
    [string]$BinDir = '',
    [string]$SwInstallDir = $env:SW_INSTALL_DIR,
    [string]$FromZip = '',
    [string]$FromDir = '',
    [string]$ExpectedSha256 = '',
    [switch]$SkipSkill,
    [switch]$SkipPathUpdate,
    [switch]$SkipDoctor
)

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Core') {
    try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12 } catch {}
}
# The portable Skill owns the installer. Verify the downloaded entry point for standalone use.
$setupHash = '82b9ced7a35997ba7d2d5bd6aaabc2a63ee64f70175581bffcaa65d400a1074d'
if ($PSScriptRoot -and (Test-Path -LiteralPath "$PSScriptRoot\..\skills\solidworks\scripts\setup.ps1")) {
    $localSetup = "$PSScriptRoot\..\skills\solidworks\scripts\setup.ps1"
    if ((Get-FileHash -LiteralPath $localSetup -Algorithm SHA256).Hash -ne $setupHash) { throw 'setup.ps1 SHA-256 mismatch.' }
    & $localSetup -FullInstall @PSBoundParameters
} else {
    $scriptFile = Join-Path ([IO.Path]::GetTempPath()) ("sw-setup-" + [guid]::NewGuid().ToString('N') + '.ps1')
    try {
        if ($Repo -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$' -or ($Repo.Split('/') | Where-Object { $_ -in '.', '..' })) { throw "Invalid -Repo format: $Repo" }
        $basic = if ($PSVersionTable.PSEdition -ne 'Core') { @{ UseBasicParsing = $true } } else { @{} }
        Invoke-WebRequest -Uri "https://raw.githubusercontent.com/$Repo/main/skills/solidworks/scripts/setup.ps1" -OutFile $scriptFile -TimeoutSec 30 @basic
        if ((Get-FileHash -LiteralPath $scriptFile -Algorithm SHA256).Hash -ne $setupHash) { throw 'setup.ps1 SHA-256 mismatch.' }
        & $scriptFile -FullInstall @PSBoundParameters
    } finally {
        Remove-Item -LiteralPath $scriptFile -Force -ErrorAction SilentlyContinue
    }
}
