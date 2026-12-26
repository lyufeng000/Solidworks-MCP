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

if (-not [Environment]::Is64BitOperatingSystem) {
    throw 'Solidworks CLI requires Windows x64.'
}

try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch {}

function Detect-InstalledSwYears {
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
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $cmd -or -not $cmd.Source) { return $false }
    try {
        $out = & $cmd.Source --list-runtimes 2>$null
        $hasCore = (@($out | Where-Object { $_ -match '^Microsoft\.NETCore\.App\s+10\.' })).Count -gt 0
        $hasDesktop = (@($out | Where-Object { $_ -match '^Microsoft\.WindowsDesktop\.App\s+10\.' })).Count -gt 0
        return ($hasCore -and $hasDesktop)
    } catch {
        return $false
    }
}

function Verify-ZipChecksum([string]$ZipPath, [string]$Sha256Expected) {
    if (-not $Sha256Expected) { return }
    $actual = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $norm = $Sha256Expected.Trim().Split(' ')[0].ToLowerInvariant()
    if ($actual -ne $norm) {
        throw "SHA-256 verification failed: expected $norm, got $actual."
    }
    Write-Host "[OK] SHA-256 verified: $actual"
}

$tempWork = Join-Path ([IO.Path]::GetTempPath()) ('sw-remote-install-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $tempWork -Force | Out-Null

try {
    $bundleDir = ''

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
        Verify-ZipChecksum -ZipPath $zipFull -Sha256Expected $ExpectedSha256
        $bundleDir = Join-Path $tempWork 'bundle'
        Expand-Archive -LiteralPath $zipFull -DestinationPath $bundleDir -Force
        Write-Host "[INFO] Extracted local archive: $zipFull"
    } else {
        $resolvedYear = $TargetYear
        if (-not $resolvedYear) {
            $detected = @(Detect-InstalledSwYears)
            if ($detected.Count -eq 1) {
                $resolvedYear = [string]$detected[0]
            } elseif ($detected.Count -gt 1) {
                $resolvedYear = [string]$detected[0]
                Write-Host ("[WARN] Multiple SOLIDWORKS versions detected ({0}); selecting SW {1}. Pass -TargetYear to override." -f ($detected -join ', '), $resolvedYear) -ForegroundColor Yellow
            } else {
                throw 'No registered SOLIDWORKS 2025 or 2026 installation found. Install SOLIDWORKS first or pass -TargetYear 2025|2026.'
            }
        }

        $resolvedMode = $Mode
        if ($resolvedMode -eq 'auto') {
            if (Test-HasDotnet10Desktop) {
                $resolvedMode = 'lite'
                Write-Host '[INFO] Detected system .NET 10 Desktop Runtime; selecting lite package.'
            } else {
                $resolvedMode = 'standalone'
                Write-Host '[INFO] No system .NET 10 Desktop Runtime detected; selecting standalone package (bundled runtime).'
            }
        }

        $apiUrl = if ($Version -eq 'latest') {
            "https://api.github.com/repos/$Repo/releases/latest"
        } else {
            "https://api.github.com/repos/$Repo/releases/tags/$Version"
        }
        Write-Host "[INFO] Querying GitHub Release: $apiUrl"
        $headers = @{ 'User-Agent' = 'SolidworksCli-Installer' }
        $release = Invoke-RestMethod -Uri $apiUrl -Headers $headers -TimeoutSec 30
        $tag = [string]$release.tag_name
        $assetName = "SolidworksCli-$tag-sw$resolvedYear-win-x64-$resolvedMode.zip"
        $asset = $release.assets | Where-Object { $_.name -eq $assetName } | Select-Object -First 1
        if (-not $asset) {
            $available = ($release.assets | ForEach-Object { $_.name }) -join ', '
            throw "Asset $assetName not found in release $tag. Available assets: $available"
        }

        $zipPath = Join-Path $tempWork $assetName
        Write-Host ("[INFO] Downloading {0} ({1:N1} MB)..." -f $assetName, ($asset.size / 1MB))
        Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $zipPath -Headers $headers -TimeoutSec 600

        $shaAsset = $release.assets | Where-Object { $_.name -eq "$assetName.sha256" } | Select-Object -First 1
        if ($shaAsset) {
            $shaText = (Invoke-RestMethod -Uri $shaAsset.browser_download_url -Headers $headers -TimeoutSec 30)
            Verify-ZipChecksum -ZipPath $zipPath -Sha256Expected ([string]$shaText)
        } elseif ($ExpectedSha256) {
            Verify-ZipChecksum -ZipPath $zipPath -Sha256Expected $ExpectedSha256
        }

        $bundleDir = Join-Path $tempWork 'bundle'
        Expand-Archive -LiteralPath $zipPath -DestinationPath $bundleDir -Force
    }

    $installArgs = @{
        SkillTarget = $SkillTarget
        NoPause = $true
    }
    if ($AppDir) { $installArgs['AppDir'] = $AppDir }
    if ($BinDir) { $installArgs['BinDir'] = $BinDir }
    if ($SwInstallDir) { $installArgs['SwInstallDir'] = $SwInstallDir }
    if ($SkipSkill) { $installArgs['SkipSkill'] = $true }
    if ($SkipPathUpdate) { $installArgs['SkipPathUpdate'] = $true }
    if ($SkipDoctor) { $installArgs['SkipDoctor'] = $true }

    & (Join-Path $bundleDir 'install.ps1') @installArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Bundle install.ps1 failed with exit code $LASTEXITCODE."
    }
} finally {
    Remove-Item -LiteralPath $tempWork -Recurse -Force -ErrorAction SilentlyContinue
}
