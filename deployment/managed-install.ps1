# Shared by source and exported installers. Only tracked files are replaceable/removable.
function Get-SwFullPath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { throw '路径为空。' }
    $full = [IO.Path]::GetFullPath($Path.Trim().Trim('"'))
    if ($full -eq [IO.Path]::GetPathRoot($full)) { throw "拒绝使用根目录 $full" }
    $full.TrimEnd('\')
}

function Assert-SwLocation([string]$Path) {
    $item = [IO.Path]::GetFullPath($Path)
    while ($item) {
        $entry = Get-Item -LiteralPath $item -Force -ErrorAction SilentlyContinue
        if ($entry -and ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "安装路径含重解析点 $item"
        }
        $item = [IO.Path]::GetDirectoryName($item)
    }
}

function Assert-SwSeparate([string]$Left,[string]$Right) {
    $a = (Get-SwFullPath $Left) + '\'
    $b = (Get-SwFullPath $Right) + '\'
    if ($a.StartsWith($b,[StringComparison]::OrdinalIgnoreCase) -or $b.StartsWith($a,[StringComparison]::OrdinalIgnoreCase)) {
        throw "路径相等或重叠 $Left / $Right"
    }
}

function Get-SwChild([string]$Root,[string]$Name) {
    if ([IO.Path]::IsPathRooted($Name) -or $Name.Contains(':') -or $Name -match '(^|[\\/])\.\.?([\\/]|$)') { throw "无效相对路径 $Name" }
    $full = [IO.Path]::GetFullPath((Join-Path $Root $Name))
    if (!$full.StartsWith($Root.TrimEnd('\') + '\',[StringComparison]::OrdinalIgnoreCase)) { throw "路径越界 $Name" }
    Assert-SwLocation $full
    return $full
}

function Get-SwDigest([string]$File) {
    (Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Assert-SwCandidateHashes([string]$ServerDirectory,[string]$Launcher) {
    $target = Get-Content -LiteralPath (Join-Path $ServerDirectory 'sw-target.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $expected = @{
        binarySha256 = Join-Path $ServerDirectory 'SolidworksMcp.dll'
        bridgeAddinSha256 = Join-Path $ServerDirectory 'SolidworksMcp.BridgeAddin.dll'
        inspectionBridgeSha256 = Join-Path $ServerDirectory 'SolidworksMcp.InspectionBridge.dll'
        nativeBridgeSha256 = Join-Path $ServerDirectory 'SolidworksMcp.NativeBridge.dll'
        launcherSha256 = $Launcher
    }
    # The framework-dependent bundle intentionally starts the DLL via dotnet.
    $appHost = Join-Path $ServerDirectory 'SolidworksMcp.exe'
    if (Test-Path -LiteralPath $appHost -PathType Leaf) { $expected['appHostSha256'] = $appHost }
    foreach ($key in $expected.Keys) {
        $field = $target.PSObject.Properties[$key]
        $path = $expected[$key]
        if (!$field -or $field.Value -notmatch '^[0-9a-f]{64}$' -or
            !(Test-Path -LiteralPath $path -PathType Leaf) -or (Get-SwDigest $path) -ne $field.Value) {
            throw "产物缺失或与 sw-target.json 不一致，请使用同一构建的文件。$path"
        }
    }
}

function Get-SwOwned([string]$Root) {
    $managed = Get-SwChild $Root '.solidworks-managed.json'
    $previous = Get-SwChild $Root 'distribution-manifest.json'
    $list = @{}
    if (Test-Path -LiteralPath $managed -PathType Leaf) {
        $record = Get-Content -LiteralPath $managed -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($record.product -ne 'SolidworksMcp' -or !$record.files) { throw '安装文件清单无效。' }
    } elseif (Test-Path -LiteralPath $previous -PathType Leaf) {
        $record = Get-Content -LiteralPath $previous -Raw -Encoding UTF8 | ConvertFrom-Json
        if (!$record.files -or !$record.binarySha256) { throw '无法确认旧版分发清单归属。' }
        $list['distribution-manifest.json'] = Get-SwDigest $previous
    } else { return $list }
    foreach ($entry in $record.files.PSObject.Properties) {
        $relative = $entry.Name.Replace('\','/')
        if ($entry.Value -notmatch '^[0-9a-f]{64}$' -or $relative -eq '.solidworks-managed.json') { throw '安装文件摘要无效。' }
        $null = Get-SwChild $Root $relative
        $list[$relative] = [string]$entry.Value
    }
    if (!$list.ContainsKey('server/SolidworksMcp.dll')) { throw '安装清单缺少主程序。' }
    return $list
}

function Assert-SwEntries([string]$Root,[string]$Bin) {
    Assert-SwSeparate $Root $Bin
    Assert-SwLocation $Root
    Assert-SwLocation $Bin
    $cfg = Get-SwChild $Bin 'sw.cfg'
    $exe = Get-SwChild $Bin 'sw.exe'
    foreach ($name in 'sw.cmd','sw.bat','sw.ps1') {
        $legacy = Get-SwChild $Bin $name
        if (Test-Path -LiteralPath $legacy) { throw "已有未受管的命令入口，保留原文件 $legacy" }
    }
    if (!(Test-Path -LiteralPath $cfg) -and !(Test-Path -LiteralPath $exe)) { return }
    if (!(Test-Path -LiteralPath $cfg -PathType Leaf)) { throw "缺少可确认归属的配置 $cfg" }
    $owned = Get-SwOwned $Root
    if (!$owned['bin/sw.exe']) { throw '缺少入口归属清单，保留原配置。' }
    $managed = Get-SwChild $Root '.solidworks-managed.json'
    $entryHash = $owned['bin/sw.exe']
    if (Test-Path -LiteralPath $managed -PathType Leaf) {
        $record = Get-Content -LiteralPath $managed -Encoding UTF8 -Raw | ConvertFrom-Json
        if ($record.entrySha256) {
            if ($record.entryDir -ine $Bin) { throw '固定入口与安装记录不匹配。' }
            $entryHash = $record.entrySha256
        }
        if ($record.configSha256 -and $record.configSha256 -ne (Get-SwDigest $cfg)) { throw 'sw.cfg 已被修改，保留原配置。' }
    }
    $lines = @(Get-Content -LiteralPath $cfg -Encoding UTF8)
    $dirs = @($lines | Where-Object { $_ -match '^APP_DIR=' })
    if ($dirs.Count -ne 1 -or (Get-SwFullPath $dirs[0].Substring(8)) -ine $Root -or
        $lines[0] -notin @('# Auto-generated by scripts/install-cli.ps1','# Auto-generated by Solidworks CLI installer')) {
        throw "sw.cfg 不属于此安装 $Root"
    }
    foreach ($pair in @(@('SERVER_DIR','server'),@('TARGET_DLL','server/SolidworksMcp.dll'),@('TARGET_EXE','server/SolidworksMcp.exe'))) {
        $found = @($lines | Where-Object { $_ -match ('^' + $pair[0] + '=') })
        if ($pair[0] -eq 'TARGET_EXE' -and !$found.Count) { continue }
        if ($found.Count -ne 1 -or (Get-SwFullPath ($found[0].Split('=',2)[1])) -ine (Get-SwChild $Root $pair[1])) {
            throw "无法确认命令入口的 $($pair[0])，保留原配置。"
        }
    }
    foreach ($name in 'server/SolidworksMcp.dll','server/SolidworksMcp.exe','runtime/dotnet.exe') {
        $file = Get-SwChild $Root $name
        if ([IO.File]::Exists($file) -and (Get-SwDigest $file) -ne $owned[$name]) {
            throw "已有启动文件无法确认归属 $file"
        }
    }
    if (Test-Path -LiteralPath $exe) {
        $installed = Get-SwChild $Root 'bin/sw.exe'
        if (!(Test-Path -LiteralPath $installed -PathType Leaf) -or (Get-SwDigest $installed) -ne $owned['bin/sw.exe'] -or (Get-SwDigest $exe) -ne $entryHash) {
            throw '已有 sw.exe 无法确认为本产品入口。'
        }
    }
}

function Stop-SwOwnedDaemon([string]$Root) {
    $server = Get-SwChild $Root 'server/SolidworksMcp.exe'
    $dll = Get-SwChild $Root 'server/SolidworksMcp.dll'
    $pattern = '(?:^|\s)"?' + [Regex]::Escape($dll) + '"?(?=\s|$)'
    foreach ($process in Get-CimInstance Win32_Process -Filter "Name='SolidworksMcp.exe' OR Name='dotnet.exe'" -ErrorAction SilentlyContinue) {
        if ($process.CommandLine -notmatch '(?:^|\s)"?daemon"?\s+"?serve"?(?:\s|$)') { continue }
        if ($process.ExecutablePath -ieq $server -or ($process.Name -ieq 'dotnet.exe' -and $process.CommandLine -match $pattern)) {
            Stop-Process -Id $process.ProcessId -Force -ErrorAction Stop
        }
    }
}

function Publish-SwManagedFile([string]$TempFile,[string]$Target,[string]$OldHash) {
    if (!$OldHash) { [IO.File]::Move($TempFile,$Target); return }
    if ((Get-SwDigest $Target) -ne $OldHash) { throw "安装期间目标已变化 $Target" }
    if ($PSVersionTable.PSVersion.Major -ge 7) { [IO.File]::Move($TempFile,$Target,$true) }
    else { [IO.File]::Replace($TempFile,$Target,[System.Management.Automation.Language.NullString]::Value) }
}

function Install-SwFiles([string]$Root,[string]$Bin,[hashtable]$Inputs,[string[]]$Config) {
    Assert-SwEntries $Root $Bin
    if (Test-Path -LiteralPath "$Bin.sw-update\state.json") {
        $state = Get-Content -LiteralPath "$Bin.sw-update\state.json" -Raw | ConvertFrom-Json
        if ($state.currentHash -or $state.pending) { throw '此入口由 sw update 管理，请使用 sw update apply 或 repair。' }
    }
    $owned = Get-SwOwned $Root
    $entry = Get-SwChild $Bin 'sw.exe'
    $cfg = Get-SwChild $Bin 'sw.cfg'
    $managed = Get-SwChild $Root '.solidworks-managed.json'
    $entryHash = if ([IO.File]::Exists($entry)) { Get-SwDigest $entry }
    $cfgHash = if ([IO.File]::Exists($cfg)) { Get-SwDigest $cfg }
    $ownerHash = if ([IO.File]::Exists($managed)) { Get-SwDigest $managed }
    if (!$Config.Count) { throw '缺少命令行配置。' }
    $new = @{}
    foreach ($relative in $Inputs.Keys) {
        $src = $Inputs[$relative]
        if (!(Test-Path -LiteralPath $src -PathType Leaf)) { throw "源文件缺失 $src" }
        $target = Get-SwChild $Root $relative
        $new[$relative] = Get-SwDigest $src
        if (Test-Path -LiteralPath $target) {
            $old = Get-SwDigest $target
            if ($old -ne $owned[$relative]) {
                throw "保留未受管或已修改的文件 $target"
            }
        }
    }
    if (!$new.ContainsKey('server/SolidworksMcp.dll') -or !$new.ContainsKey('bin/sw.exe')) { throw '部署输入不完整。' }
    foreach ($name in 'server/SolidworksMcp.exe','runtime/dotnet.exe') {
        $optional = Get-SwChild $Root $name
        if (!$new.ContainsKey($name) -and [IO.File]::Exists($optional) -and (Get-SwDigest $optional) -ne $owned[$name]) {
            throw "保留未受管启动文件 $optional"
        }
    }
    if ($owned.Count) { Stop-SwOwnedDaemon $Root }
    [void][IO.Directory]::CreateDirectory($Root)
    foreach ($relative in $Inputs.Keys) {
        $target = Get-SwChild $Root $relative
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        $exists = [IO.File]::Exists($target)
        if ($exists) {
            $actual = Get-SwDigest $target
            if ($actual -eq $new[$relative]) { continue }
            if ($actual -ne $owned[$relative]) { throw "文件已变化 $target" }
        }
        $tmp = $target + '.' + [Guid]::NewGuid().ToString('N')
        try {
            [IO.File]::Copy($Inputs[$relative],$tmp,$false)
            if ((Get-SwDigest $tmp) -ne $new[$relative]) { throw "源文件已变化 $relative" }
            $expected = if ($exists) { $owned[$relative] }
            Publish-SwManagedFile $tmp $target $expected
        } finally { if ([IO.File]::Exists($tmp)) { [IO.File]::Delete($tmp) } }
    }
    foreach ($key in $owned.Keys) {
        if ($new.ContainsKey($key)) { continue }
        $file = Get-SwChild $Root $key
        if ([IO.File]::Exists($file) -and (Get-SwDigest $file) -eq $owned[$key]) { [IO.File]::Delete($file) }
    }
    [void][IO.Directory]::CreateDirectory($Bin)
    $suffix = '.' + [Guid]::NewGuid().ToString('N')
    try {
        [IO.File]::Copy((Get-SwChild $Root 'bin/sw.exe'), $entry+$suffix, $false)
        [IO.File]::WriteAllText($cfg+$suffix, ($Config -join "`r`n") + "`r`n", [Text.UTF8Encoding]::new($false))
        $manifest = @{ product='SolidworksMcp'; entryDir=$Bin; bundleVersion=([Reflection.AssemblyName]::GetAssemblyName((Get-SwChild $Root 'server/SolidworksMcp.dll')).Version.ToString(3)); files=$new; configSha256=(Get-SwDigest ($cfg+$suffix)) } | ConvertTo-Json -Depth 4
        [IO.File]::WriteAllText($managed+$suffix,$manifest,[Text.UTF8Encoding]::new($false))
        Publish-SwManagedFile ($entry+$suffix) $entry $entryHash
        Publish-SwManagedFile ($cfg+$suffix) $cfg $cfgHash
        Publish-SwManagedFile ($managed+$suffix) $managed $ownerHash
    } finally {
        foreach ($name in $entry,$cfg,$managed) { [IO.File]::Delete($name+$suffix) }
    }
}

function Remove-SwOwnedFiles([string]$Root,[hashtable]$Owned) {
    $directories = @{}
    foreach ($relative in $Owned.Keys) {
        $path = Get-SwChild $Root $relative
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { continue }
        if ((Get-SwDigest $path) -ne $Owned[$relative]) { Write-Warning "保留已修改文件 $path"; continue }
        [IO.File]::Delete($path)
        $dir = [IO.Path]::GetDirectoryName($path)
        while ($dir -and $dir -ine $Root) {
            $directories[$dir] = $true
            $dir = [IO.Path]::GetDirectoryName($dir)
        }
    }
    if ($Owned.Count) { [IO.File]::Delete((Get-SwChild $Root '.solidworks-managed.json')) }
    $cwd = try { [IO.Path]::GetFullPath($PWD.ProviderPath).TrimEnd('\') } catch { '' }
    foreach ($dir in @($directories.Keys | Sort-Object Length -Descending) + @($Root)) {
        if ([IO.Directory]::Exists($dir) -and ![IO.Directory]::GetFileSystemEntries($dir).Length) {
            try {
                [IO.Directory]::Delete($dir,$false)
            } catch [IO.IOException] {
                $normDir = [IO.Path]::GetFullPath($dir).TrimEnd('\')
                if ($cwd -and ($cwd -ieq $normDir -or $cwd.StartsWith($normDir + '\',[StringComparison]::OrdinalIgnoreCase))) {
                    Write-Warning "当前工作目录仍位于 $dir 内，卸载完成后可离开目录并手动删除该空目录。"
                } else {
                    throw
                }
            }
        }
    }
}
