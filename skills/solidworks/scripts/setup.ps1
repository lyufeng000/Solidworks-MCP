#requires -Version 5.1
# Default to a read-only probe. Only the full installer manages Agent directories.
param(
    [switch]$Check, [switch]$Install, [switch]$FullInstall, [switch]$Json,
    [string]$Version = '',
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
$ProgressPreference = 'SilentlyContinue'
if ($PSVersionTable.PSEdition -ne 'Core') {
    try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12 } catch {}
}
if ($Repo -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$' -or ($Repo.Split('/') | Where-Object { $_ -in '.', '..' })) {
    throw "Invalid -Repo format: $Repo"
}
# pack-release.ps1 also ships this file as a self-contained full installer.
if ((Split-Path -Leaf $PSCommandPath) -eq 'install-remote.ps1') { $FullInstall = $true }

function Get-InstalledSwYears {
    $years = @()
    $classes = [Microsoft.Win32.RegistryKey]::OpenBaseKey(
        [Microsoft.Win32.RegistryHive]::ClassesRoot,
        [Microsoft.Win32.RegistryView]::Registry64)
    try {
        foreach ($pair in @(@(33, 2025), @(34, 2026))) {
            $k = $classes.OpenSubKey("SldWorks.Application.$($pair[0])\CLSID")
            if ($k) {
                $k.Dispose()
                $years += $pair[1]
            }
        }
    } finally {
        $classes.Dispose()
    }
    return $years
}

function Test-HasDotnet10Desktop {
    $cmd = Get-Command dotnet.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $cmd -or -not $cmd.Source) { return $false }
    try {
        $stream = [IO.File]::OpenRead($cmd.Source)
        try {
            $reader = [IO.BinaryReader]::new($stream)
            $stream.Position = 0x3c
            $stream.Position = $reader.ReadInt32() + 4
            if ($reader.ReadUInt16() -ne 0x8664) { return $false }
        } finally { $stream.Dispose() }
        $out = & $cmd.Source --list-runtimes 2>$null
        $hasCore = (@($out | Where-Object { $_ -match '^Microsoft\.NETCore\.App\s+10\.' })).Count -gt 0
        $hasDesktop = (@($out | Where-Object { $_ -match '^Microsoft\.WindowsDesktop\.App\s+10\.' })).Count -gt 0
        return ($hasCore -and $hasDesktop)
    } catch {
        return $false
    }
}

function Assert-ZipChecksum([string]$ZipPath, [string]$Sha256Expected) {
    if ($Sha256Expected -notmatch '^\s*[a-fA-F0-9]{64}(\s|$)') { throw 'Missing or invalid SHA-256 checksum.' }
    $actual = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $norm = $Sha256Expected.Trim().Substring(0,64).ToLowerInvariant()
    if ($actual -ne $norm) {
        throw "SHA-256 verification failed: expected $norm, got $actual."
    }
    Write-Host "[OK] SHA-256 verified: $actual"
}

function Install-SwBundle {
    $tempWork = Join-Path ([IO.Path]::GetTempPath()) ('sw-remote-install-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Path $tempWork -Force | Out-Null

    try {
        $bundleDir = ''
        if ($ExpectedSha256 -and $ExpectedSha256 -notmatch '^[a-f0-9]{64}$') { throw 'Invalid -ExpectedSha256.' }

        if ($FromDir) {
            $bundleDir = [IO.Path]::GetFullPath($FromDir)
            if (-not (Test-Path -LiteralPath (Join-Path $bundleDir 'install.ps1') -PathType Leaf)) {
                throw "Bundle directory is missing install.ps1: $bundleDir"
            }
            Write-Host "[INFO] Installing from local bundle directory: $bundleDir"
        } elseif ($FromZip) {
            $zipFull = [IO.Path]::GetFullPath($FromZip)
            if (-not (Test-Path -LiteralPath $zipFull -PathType Leaf)) {
                throw "Local zip archive not found: $zipFull"
            }
            $sidecar = "$zipFull.sha256"
            if (-not $ExpectedSha256 -and (Test-Path -LiteralPath $sidecar -PathType Leaf)) {
                $ExpectedSha256 = (Get-Content -LiteralPath $sidecar -Raw -Encoding UTF8).Trim()
            }
            Assert-ZipChecksum -ZipPath $zipFull -Sha256Expected $ExpectedSha256
            $bundleDir = Join-Path $tempWork 'bundle'
            Expand-Archive -LiteralPath $zipFull -DestinationPath $bundleDir -Force
            Write-Host "[INFO] Extracted local archive: $zipFull"
        } else {
            $apiUrl = if ($Version -eq 'latest') {
                "https://api.github.com/repos/$Repo/releases/latest"
            } else {
                "https://api.github.com/repos/$Repo/releases/tags/$Version"
            }
            Write-Host "[INFO] Querying GitHub Release: $apiUrl"
            $headers = @{ 'User-Agent' = 'SolidworksCli-Installer' }
            try { $release = Invoke-RestMethod -Uri $apiUrl -Headers $headers -TimeoutSec 30 }
            catch {
                if ($_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq 404) {
                    throw "Release $Version unavailable. Use a verified -FromZip or build from source with scripts/install-cli.ps1 -SkipSkillSync."
                }
                throw
            }
            $tag = [string]$release.tag_name
            if ($tag -notmatch '^v\d+\.\d+\.\d+$' -or ($Version -ne 'latest' -and $tag -cne $Version)) { throw "Unexpected release tag: $tag" }
            $Version = $tag
            $assetName = "SolidworksCli-$tag-sw$resolvedYear-win-x64-$resolvedMode.zip"
            $asset = $release.assets | Where-Object { $_.name -eq $assetName } | Select-Object -First 1
            if (-not $asset) {
                $available = ($release.assets | ForEach-Object { $_.name }) -join ', '
                throw "Asset $assetName not found in release $tag. Available assets: $available"
            }

            $zipPath = Join-Path $tempWork $assetName
            $shaAsset = $release.assets | Where-Object { $_.name -eq "$assetName.sha256" } | Select-Object -First 1
            $basic = if ($PSVersionTable.PSEdition -ne 'Core') { @{ UseBasicParsing = $true } } else { @{} }
            if ($shaAsset) {
                $shaFile = "$zipPath.sha256"
                Invoke-WebRequest -Uri $shaAsset.browser_download_url -OutFile $shaFile -Headers $headers -TimeoutSec 30 @basic
                $published = (Get-Content -Raw -LiteralPath $shaFile -Encoding UTF8).Trim()
                if ($published -notmatch '^[a-f0-9]{64}(\s|$)') { throw 'Invalid release SHA-256.' }
                if ($ExpectedSha256 -and $published.Substring(0,64) -ne $ExpectedSha256) { throw 'Conflicting SHA-256 checksums.' }
                $ExpectedSha256 = $published
            }
            if (!$ExpectedSha256) { throw "Missing SHA-256 for $assetName." }
            Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $zipPath -Headers $headers -TimeoutSec 600 @basic
            Assert-ZipChecksum $zipPath $ExpectedSha256

            $bundleDir = Join-Path $tempWork 'bundle'
            Expand-Archive -LiteralPath $zipPath -DestinationPath $bundleDir -Force
        }

        $manifest = Get-Content -Raw -LiteralPath (Join-Path $bundleDir 'distribution-manifest.json') -Encoding UTF8 | ConvertFrom-Json
        if ($manifest.platform -ne 'win-x64' -or $manifest.targetYear -ne $resolvedYear -or
            ($Version -ne 'latest' -and "v$($manifest.bundleVersion)" -ne $Version)) {
            throw "Unexpected bundle platform, year or version (expected win-x64 / $resolvedYear / $Version)."
        }
        if ($manifest.mode -notin 'framework-dependent','private-runtime') { throw 'Unknown runtime mode.' }
        if (!$FromZip -and !$FromDir -and (($manifest.mode -eq 'framework-dependent') -ne ($resolvedMode -eq 'lite'))) {
            throw 'Downloaded package runtime mode does not match the selected asset.'
        }
        if ($manifest.mode -eq 'framework-dependent' -and !$hasDesktop) { throw 'The lite package requires .NET 10 Desktop Runtime x64.' }
        $installArgs = @{
            SkillTarget = $SkillTarget
            NoPause = $true
        }
        if ($AppDir) { $installArgs['AppDir'] = $AppDir }
        if ($BinDir) { $installArgs['BinDir'] = $BinDir }
        if ($SwInstallDir) { $installArgs['SwInstallDir'] = $SwInstallDir }
        if ($SkipSkill -or !$FullInstall) { $installArgs['SkipSkill'] = $true }
        if ($SkipPathUpdate) { $installArgs['SkipPathUpdate'] = $true }
        if ($SkipDoctor) { $installArgs['SkipDoctor'] = $true }

        & (Join-Path $bundleDir 'install.ps1') @installArgs
    } finally {
        Remove-Item -LiteralPath $tempWork -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Assert-SwDoctorEntry([string]$ExePath) {
    $cfg = Join-Path (Split-Path -Parent $ExePath) 'sw.cfg'
    if (!(Test-Path -LiteralPath $cfg -PathType Leaf)) { throw 'Unknown sw.exe without sw.cfg. Not executed.' }
    $lines = @(Get-Content -LiteralPath $cfg -Encoding UTF8)
    $dirs = @($lines | Where-Object { $_ -match '^APP_DIR=' })
    if ($dirs.Count -ne 1 -or $lines[0] -notin '# Auto-generated by scripts/install-cli.ps1','# Auto-generated by Solidworks CLI installer') {
        throw 'Unrecognized sw.cfg. Not executed.'
    }
    $root = [IO.Path]::GetFullPath($dirs[0].Substring(8))
    if ($AppDir -and [IO.Path]::GetFullPath($AppDir).TrimEnd('\') -ine $root.TrimEnd('\')) {
        throw 'sw.cfg points to another installation.'
    }
    $managed = Join-Path $root '.solidworks-managed.json'
    $bundle = Join-Path $root 'distribution-manifest.json'
    if (Test-Path -LiteralPath $managed -PathType Leaf) {
        $record = Get-Content -LiteralPath $managed -Encoding UTF8 -Raw | ConvertFrom-Json
        if ($record.product -ne 'SolidworksMcp' -or $record.configSha256 -ne (Get-FileHash -LiteralPath $cfg -Algorithm SHA256).Hash) {
            throw 'Unverified CLI configuration. Not executed.'
        }
    } elseif (Test-Path -LiteralPath $bundle -PathType Leaf) {
        $record = Get-Content -LiteralPath $bundle -Encoding UTF8 -Raw | ConvertFrom-Json
        if ($record.binarySha256 -ne $record.files.'server/SolidworksMcp.dll') { throw 'Invalid distribution manifest.' }
        foreach ($field in 'SERVER_DIR','TARGET_DLL','TARGET_EXE') {
            $values = @($lines | Where-Object { $_ -match ('^' + $field + '=') })
            if ($field -eq 'TARGET_EXE' -and !$values.Count) { continue }
            $expected = switch ($field) {
                'SERVER_DIR' { Join-Path $root 'server' }
                'TARGET_DLL' { Join-Path $root 'server\SolidworksMcp.dll' }
                'TARGET_EXE' { Join-Path $root 'server\SolidworksMcp.exe' }
            }
            if ($values.Count -ne 1 -or $values[0] -ine "$field=$expected") { throw "Unexpected $field in sw.cfg." }
        }
    } else { throw 'Missing SolidworksMcp ownership manifest. Not executed.' }
    $entryHash = $record.files.'bin/sw.exe'
    if ($record.entrySha256) {
        if ($record.entryDir -ine (Split-Path -Parent $ExePath) -or
            (Get-FileHash -LiteralPath "$root\bin\sw.exe").Hash -ne $entryHash) { throw 'Unexpected installed launcher.' }
        $entryHash = $record.entrySha256
    }
    if ($entryHash -ne (Get-FileHash -LiteralPath $ExePath -Algorithm SHA256).Hash) {
        throw 'Unverified sw.exe. Not executed.'
    }
    foreach ($name in 'server/SolidworksMcp.dll','server/SolidworksMcp.exe','runtime/dotnet.exe') {
        $file = Join-Path $root $name
        if ($name -ne 'server/SolidworksMcp.dll' -and !(Test-Path -LiteralPath $file)) { continue }
        if ($record.files.$name -ne (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash) {
            throw "Unverified $name. Not executed."
        }
    }
}

function Get-SwState {
    $exe = Join-Path $BinDir 'sw.exe'
    if (!$customBin -and !(Test-Path -LiteralPath $exe -PathType Leaf)) {
        $cmd = Get-Command sw.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        $exe = if ($cmd) { $cmd.Source } else { $null }
    }
    $found = $exe -and (Test-Path -LiteralPath $exe -PathType Leaf)
    $doc = $null
    $diagnostic = $null
    if ($found) {
        $stderrFile = Join-Path ([IO.Path]::GetTempPath()) ('sw-doctor-err-' + [Guid]::NewGuid().ToString('N').Substring(0, 8) + '.log')
        $oldEap = $ErrorActionPreference
        try {
            Assert-SwDoctorEntry $exe
            $doctorArgs = @('doctor')
            if ($SwInstallDir) { $doctorArgs += @('--sw-install-dir', $SwInstallDir) }
            $ErrorActionPreference = 'Continue'
            $raw = & $exe @doctorArgs 2>$stderrFile
            $ErrorActionPreference = $oldEap
            $stdoutText = (@($raw) -join "`n").Trim()
            if (-not $stdoutText) {
                $errText = if (Test-Path -LiteralPath $stderrFile -PathType Leaf) {
                    (Get-Content -LiteralPath $stderrFile -Raw -Encoding UTF8).Trim()
                } else { '' }
                throw $(if ($errText) { "sw doctor returned no JSON output: $errText" } else { 'sw doctor returned empty output.' })
            }
            $doc = $stdoutText | ConvertFrom-Json
            if (!$doc.data.cli.targetYear -or $doc.data.cli.name -ne 'sw') { throw 'Unexpected sw doctor response.' }
        } catch {
            $diagnostic = $_.Exception.Message
        } finally {
            $ErrorActionPreference = $oldEap
            Remove-Item -LiteralPath $stderrFile -Force -ErrorAction SilentlyContinue
        }
    }
    $year = if ($TargetYear) { [int]$TargetYear } elseif ($supportedYears.Count -gt 0) { 2026 } else { $null }
    $installedVersion = if ($doc) {
        if ($doc.data.skill -and $doc.data.skill.bundledVersion) { $doc.data.skill.bundledVersion } else { $doc.data.cli.version }
    } else { $null }
    $action = if ($hasLegacy2025Only) { 'use_legacy_v1_1_1' }
        elseif (!$supportedYears.Count) { 'install_solidworks' }
        elseif (!$year -or $year -notin $supportedYears) { 'select_year' }
        elseif (!$found) { 'install_cli' }
        elseif ($diagnostic -or !$doc.data.passed -or !$doc.ok) { 'repair_cli' }
        elseif ($doc.data.cli.targetYear -ne $year) { 'switch_year' }
        elseif ($Version -ne 'latest' -and "v$installedVersion" -ne $Version) {
            if ($installedVersion -and [version]$installedVersion -gt [version]$Version.Substring(1)) { 'update_skill' }
            else { 'update_cli' }
        } else { 'ready' }
    [ordered]@{
        ok = $true
        ready = $action -eq 'ready'
        platform = 'windows-x64'
        solidworks = @{
            installed = $detectedYears.Count -gt 0
            years = $detectedYears
            supportedYears = $supportedYears
            selectedYear = $year
            legacy2025Only = $hasLegacy2025Only
            hint = if ($hasLegacy2025Only) { $sw2025LegacyHint } else { $null }
        }
        cli = @{ installed = [bool]$found; path = $exe; version = if ($doc) { $doc.data.cli.version } else { $null }; targetYear = if ($doc) { $doc.data.cli.targetYear } else { $null }
                 bundleVersion = $installedVersion; passed = if ($doc) { $doc.data.passed } else { $null }; diagnostic = $diagnostic; errors = if ($doc) { $doc.data.errors } else { $null } }
        skill = @{ version = $skillVersion; duplicate = [bool]($doc -and ($doc.data.skill.codexDuplicate -or $doc.data.skill.antigravityDuplicate)); drift = if ($doc) { $doc.data.skill.outOfSyncHostCount } else { $null } }
        runtime = @{ desktop10 = $hasDesktop }
        recommendedPackage = $resolvedMode
        nextAction = $action
    }
}

$state = $null
$sw2025LegacyHint = '当前主干仅支持 SOLIDWORKS 2026；SOLIDWORKS 2025 请使用历史归档版本 v1.1.1（https://github.com/lyufeng000/Solidworks-MCP/releases/tag/v1.1.1）。'
try {
    $isWin = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
    $osArch = if ($PSVersionTable.PSEdition -eq 'Core') { [string][Runtime.InteropServices.RuntimeInformation]::OSArchitecture } else { $env:PROCESSOR_ARCHITECTURE }
    if (!$isWin -or ($osArch -notin 'X64','AMD64') -or ![Environment]::Is64BitProcess) {
        throw 'Requires Windows x64 and 64-bit PowerShell (5.1 or 7).'
    }
    if (($Check -and ($Install -or $FullInstall)) -or ($FullInstall -and $Install) -or ($FromZip -and $FromDir)) {
        throw 'Choose one operation and one package source.'
    }
    if (!$FullInstall -and ($SkipDoctor -or $FromDir)) { throw 'Use a verified ZIP and keep doctor enabled for Skill setup.' }
    if ($TargetYear) {
        if ($TargetYear -eq '2025') { throw $sw2025LegacyHint }
        if ($TargetYear -ne '2026') { throw 'Invalid -TargetYear. Only 2026 is supported on main.' }
    }
    $customBin = [bool]$BinDir
    if (!$BinDir) { $BinDir = Join-Path $env:USERPROFILE '.local\bin' }
    $skillVersion = $null
    if (!$FullInstall) {
        $metadata = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '..\SKILL.md') -Encoding UTF8
        if ($metadata -notmatch '(?m)^  version: "(\d+\.\d+\.\d+)"\r?$') { throw 'Missing Skill version.' }
        $skillVersion = $Matches[1]
    }
    if (!$Version) { $Version = if ($skillVersion) { "v$skillVersion" } else { 'latest' } }
    if ($Version -notmatch '^(latest|v\d+\.\d+\.\d+)$') { throw 'Use -Version vX.Y.Z or latest.' }
    $detectedYears = @(Get-InstalledSwYears)
    $supportedYears = @($detectedYears | Where-Object { $_ -eq 2026 })
    $hasLegacy2025Only = ($supportedYears.Count -eq 0) -and ($detectedYears -contains 2025)
    $hasDesktop = Test-HasDotnet10Desktop
    $resolvedMode = if ($Mode -ne 'auto') { $Mode } elseif ($hasDesktop) { 'lite' } else { 'standalone' }
    $state = Get-SwState
    $resolvedYear = $state.solidworks.selectedYear
    if ($FullInstall -or ($Install -and !$state.ready)) {
        if ($state.nextAction -eq 'use_legacy_v1_1_1') { throw $sw2025LegacyHint }
        if ($state.nextAction -in 'install_solidworks','select_year') { throw "Check SOLIDWORKS 2026 registration and -TargetYear. Detected: $detectedYears" }
        if (!$FullInstall -and $state.cli.installed -and $state.cli.path -ine (Join-Path $BinDir 'sw.exe')) {
            throw 'A custom sw.exe is on PATH. Use its original installer or specify its -BinDir and -AppDir.'
        }
        if (!$FullInstall -and $state.nextAction -in 'update_skill','repair_cli') { throw "Cannot safely replace existing CLI: $($state.nextAction)." }
        if (!$FullInstall -and $state.nextAction -eq 'update_cli') {
            throw 'Use scripts/update.ps1 apply for side-by-side updates. The prior version remains installed.'
        }
        if ($Json) { Install-SwBundle *> $null } else { Install-SwBundle }
        if (!$SkipDoctor) {
            $state = Get-SwState
            if (!$state.ready) { throw "Post-install check failed: $($state.nextAction)." }
        }
    }
    if ($Json) { $state | ConvertTo-Json -Depth 7 -Compress }
    elseif (!$FullInstall) { $state | ConvertTo-Json -Depth 7 }
} catch {
    if (!$Json) { throw }
    $nextAct = if ($state) { $state.nextAction } else { $null }
    @{ ok = $false; ready = $false; nextAction = $nextAct; error = $_.Exception.Message } | ConvertTo-Json -Compress
    exit 1
}
