param(
    [string]$SwInstallDir = $env:SW_INSTALL_DIR,
    [ValidateSet('2025','2026')][string]$TargetYear,
    [string]$PackageSource = '',
    [string]$BinDir = (Join-Path $env:USERPROFILE '.local\bin'),
    [string]$AppDir = (Join-Path $env:USERPROFILE '.local\apps\solidworks'),
    [string]$SkillsDir = (Join-Path $env:USERPROFILE '.gemini\config\skills\solidworks'),
    [string]$DotnetRoot = '',
    [switch]$SkipBuild,
    [switch]$SkipSkillSync
)

$ErrorActionPreference = 'Stop'

if (-not $SwInstallDir) {
    $progId = if ($TargetYear) { "SldWorks.Application.$([int]$TargetYear - 1992)" } else { 'SldWorks.Application' }
    $clsidKey = Get-Item -LiteralPath "Registry::HKEY_CLASSES_ROOT\$progId\CLSID" -ErrorAction SilentlyContinue
    $clsid = if ($clsidKey) { $clsidKey.GetValue('') } else { $null }
    $serverKey = if ($clsid) { Get-Item -LiteralPath "Registry::HKEY_CLASSES_ROOT\CLSID\$clsid\LocalServer32" -ErrorAction SilentlyContinue } else { $null }
    $command = if ($serverKey) { $serverKey.GetValue('') } else { $null }
    if ($command -and $command -match '^"?(.+?\.exe)"?(?:\s|$)') {
        $SwInstallDir = Split-Path -Parent $Matches[1]
    } else {
        $SwInstallDir = 'C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS'
    }
}
if (Test-Path -LiteralPath $SwInstallDir) {
    $SwInstallDir = (Resolve-Path -LiteralPath $SwInstallDir).ProviderPath
}

$projectRoot = Split-Path -Parent $PSScriptRoot
$buildScript = Join-Path $PSScriptRoot 'build.ps1'
$serverDir = Join-Path $projectRoot 'artifacts\server'
$sourceSkillDir = Join-Path $projectRoot 'skills\solidworks'

function Resolve-DotnetRoot {
    param([string]$Requested)
    if ($Requested -and (Test-Path -LiteralPath (Join-Path $Requested 'dotnet.exe'))) {
        return @{ Path = $Requested; IsPrivate = $true }
    }
    $sysDotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($sysDotnet -and $sysDotnet.Source) {
        $runtimes = & $sysDotnet.Source --list-runtimes 2>$null
        if (($runtimes | Where-Object { $_ -match '^Microsoft\.WindowsDesktop\.App\s+10\.' }) -and
            ($runtimes | Where-Object { $_ -match '^Microsoft\.NETCore\.App\s+10\.' })) {
            return @{ Path = (Split-Path -Parent $sysDotnet.Source); IsPrivate = $false }
        }
    }
    $distDir = Join-Path $projectRoot 'dist'
    if (Test-Path -LiteralPath $distDir) {
        $bundledDotnet = Get-ChildItem -LiteralPath $distDir -Directory -ErrorAction SilentlyContinue |
            ForEach-Object { Join-Path $_.FullName 'runtime\dotnet.exe' } |
            Where-Object { Test-Path -LiteralPath $_ } |
            Select-Object -First 1
        if ($bundledDotnet) {
            return @{ Path = (Split-Path -Parent $bundledDotnet); IsPrivate = $true }
        }
    }
    throw '未找到 .NET 10 Desktop Runtime，请安装 .NET 10 或通过 -DotnetRoot 指定运行时目录。'
}

function Stop-RunningCliProcesses {
    param([string]$TargetServerDir)
    # 优先尝试优雅停止热守护进程
    $existingSw = Get-Command sw -ErrorAction SilentlyContinue
    if ($existingSw) {
        try {
            & $existingSw.Source daemon stop *> $null
            Start-Sleep -Milliseconds 300
        } catch {}
    }
    # 清理仍然占用目标产物目录的 dotnet / SolidworksMcp 进程（绝不触碰 SLDWORKS.exe）
    $escaped = [Regex]::Escape($TargetServerDir)
    $procs = Get-CimInstance Win32_Process | Where-Object {
        ($_.Name -in @('dotnet.exe', 'SolidworksMcp.exe', 'sw.exe')) -and
        ($_.CommandLine -match $escaped -or $_.ExecutablePath -match $escaped)
    }
    foreach ($p in $procs) {
        Write-Output "停止占用编译产物的后台进程 PID=$($p.ProcessId) ($($p.Name))"
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
    if ($procs) {
        Start-Sleep -Milliseconds 400
    }
}

function Escape-CString {
    param([string]$Value)
    return $Value.Replace('\', '\\').Replace('"', '\"')
}

function Build-NativeShim {
    param(
        [string]$OutputExe,
        [string]$TargetExe,
        [string]$TargetDll,
        [string]$DefaultSwInstallDir,
        [string]$DefaultDotnetRoot,
        [bool]$UsePrivateRuntime
    )

    $tempDir = if (Test-Path -LiteralPath 'D:\Data\.temp') {
        Join-Path 'D:\Data\.temp' 'sw-cli-install'
    } else {
        Join-Path $env:TEMP 'sw-cli-install'
    }
    New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

    $gcc = Get-Command gcc -ErrorAction SilentlyContinue
    if ($gcc -and $gcc.Source) {
        $srcPath = Join-Path $tempDir 'sw_shim.c'
        $cTargetExe = Escape-CString $TargetExe
        $cTargetDll = Escape-CString $TargetDll
        $cSwDir = Escape-CString $DefaultSwInstallDir
        $cDotnetRoot = Escape-CString $DefaultDotnetRoot
        $cDotnetExe = Escape-CString (Join-Path $DefaultDotnetRoot 'dotnet.exe')
        $privateFlag = if ($UsePrivateRuntime) { '1' } else { '0' }

        $cCode = @"
#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#include <windows.h>
#include <wchar.h>
#include <stdlib.h>

static void set_env_if_missing(const wchar_t* name, const wchar_t* value) {
    if (value == NULL || value[0] == L'\0') return;
    DWORD len = GetEnvironmentVariableW(name, NULL, 0);
    if (len == 0 && GetLastError() == ERROR_ENVVAR_NOT_FOUND) {
        SetEnvironmentVariableW(name, value);
    }
}

static const wchar_t* skip_argv0(const wchar_t* cmd) {
    if (cmd == NULL) return L"";
    const wchar_t* p = cmd;
    while (*p == L' ' || *p == L'\t') p++;
    if (*p == L'"') {
        p++;
        while (*p && *p != L'"') p++;
        if (*p == L'"') p++;
    } else {
        while (*p && *p != L' ' && *p != L'\t') p++;
    }
    while (*p == L' ' || *p == L'\t') p++;
    return p;
}

int wmain(void) {
    set_env_if_missing(L"SW_INSTALL_DIR", L"$cSwDir");
#if $privateFlag
    set_env_if_missing(L"DOTNET_ROOT", L"$cDotnetRoot");
    set_env_if_missing(L"DOTNET_ROOT_X64", L"$cDotnetRoot");
    set_env_if_missing(L"DOTNET_MULTILEVEL_LOOKUP", L"0");
    set_env_if_missing(L"DOTNET_ROLL_FORWARD", L"LatestPatch");
    const wchar_t* appPath = L"$cDotnetExe";
    const wchar_t* prefix = L"\"$cDotnetExe\" \"$cTargetDll\"";
#else
    set_env_if_missing(L"DOTNET_ROOT", L"$cDotnetRoot");
    const wchar_t* appPath = L"$cTargetExe";
    const wchar_t* prefix = L"\"$cTargetExe\"";
#endif

    const wchar_t* tail = skip_argv0(GetCommandLineW());
    size_t prefixLen = wcslen(prefix);
    size_t tailLen = wcslen(tail);
    size_t totalLen = prefixLen + (tailLen > 0 ? 1 + tailLen : 0) + 1;

    wchar_t* cmdLine = (wchar_t*)malloc(totalLen * sizeof(wchar_t));
    if (!cmdLine) return 1;
    wcscpy(cmdLine, prefix);
    if (tailLen > 0) {
        wcscat(cmdLine, L" ");
        wcscat(cmdLine, tail);
    }

    SetConsoleCtrlHandler(NULL, TRUE);

    STARTUPINFOW si;
    PROCESS_INFORMATION pi;
    ZeroMemory(&si, sizeof(si));
    ZeroMemory(&pi, sizeof(pi));
    si.cb = sizeof(si);

    BOOL ok = CreateProcessW(
        appPath,
        cmdLine,
        NULL,
        NULL,
        TRUE,
        0,
        NULL,
        NULL,
        &si,
        &pi
    );

    free(cmdLine);
    if (!ok) {
        return 3;
    }

    WaitForSingleObject(pi.hProcess, INFINITE);
    DWORD exitCode = 1;
    GetExitCodeProcess(pi.hProcess, &exitCode);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return (int)exitCode;
}
"@
        [IO.File]::WriteAllText($srcPath, $cCode, [System.Text.UTF8Encoding]::new($false))
        $tmpExe = Join-Path $tempDir 'sw.exe'
        & $gcc.Source -O2 -municode -mconsole -static-libgcc -s -o $tmpExe $srcPath
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $tmpExe)) {
            throw '使用 gcc 编译 sw.exe 包装器失败。'
        }
        Copy-Item -LiteralPath $tmpExe -Destination $OutputExe -Force
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
        return 'native-c-shim'
    }

    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    if (Test-Path -LiteralPath $csc) {
        $srcPath = Join-Path $tempDir 'SwShim.cs'
        $csTargetExe = Escape-CString $TargetExe
        $csTargetDll = Escape-CString $TargetDll
        $csSwDir = Escape-CString $DefaultSwInstallDir
        $csDotnetRoot = Escape-CString $DefaultDotnetRoot
        $csDotnetExe = Escape-CString (Join-Path $DefaultDotnetRoot 'dotnet.exe')
        $usePriv = if ($UsePrivateRuntime) { 'true' } else { 'false' }

        $csCode = @"
using System;
using System.Diagnostics;

internal static class Program
{
    private static void SetIfMissing(string name, string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (Environment.GetEnvironmentVariable(name) == null)
            Environment.SetEnvironmentVariable(name, value);
    }

    private static string ExtractTail(string cmd)
    {
        if (string.IsNullOrEmpty(cmd)) return "";
        int i = 0;
        while (i < cmd.Length && (cmd[i] == ' ' || cmd[i] == '\t')) i++;
        if (i < cmd.Length && cmd[i] == '"')
        {
            i++;
            while (i < cmd.Length && cmd[i] != '"') i++;
            if (i < cmd.Length && cmd[i] == '"') i++;
        }
        else
        {
            while (i < cmd.Length && cmd[i] != ' ' && cmd[i] != '\t') i++;
        }
        while (i < cmd.Length && (cmd[i] == ' ' || cmd[i] == '\t')) i++;
        return i < cmd.Length ? cmd.Substring(i) : "";
    }

    public static int Main()
    {
        SetIfMissing("SW_INSTALL_DIR", "$csSwDir");
        bool usePrivate = $usePriv;
        string fileName;
        string argsPrefix;
        if (usePrivate)
        {
            SetIfMissing("DOTNET_ROOT", "$csDotnetRoot");
            SetIfMissing("DOTNET_ROOT_X64", "$csDotnetRoot");
            SetIfMissing("DOTNET_MULTILEVEL_LOOKUP", "0");
            SetIfMissing("DOTNET_ROLL_FORWARD", "LatestPatch");
            fileName = "$csDotnetExe";
            argsPrefix = "\"$csTargetDll\"";
        }
        else
        {
            SetIfMissing("DOTNET_ROOT", "$csDotnetRoot");
            fileName = "$csTargetExe";
            argsPrefix = "";
        }

        string tail = ExtractTail(Environment.CommandLine);
        string arguments = string.IsNullOrEmpty(argsPrefix)
            ? tail
            : (string.IsNullOrEmpty(tail) ? argsPrefix : argsPrefix + " " + tail);

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false
        };
        using (var proc = Process.Start(psi))
        {
            proc.WaitForExit();
            return proc.ExitCode;
        }
    }
}
"@
        [IO.File]::WriteAllText($srcPath, $csCode, [System.Text.UTF8Encoding]::new($false))
        $tmpExe = Join-Path $tempDir 'sw.exe'
        & $csc /nologo /optimize+ /platform:x64 /out:$tmpExe $srcPath
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $tmpExe)) {
            throw '使用 csc.exe 编译 sw.exe 包装器失败。'
        }
        Copy-Item -LiteralPath $tmpExe -Destination $OutputExe -Force
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
        return 'netfx-cs-shim'
    }

    throw '未找到 gcc 或 csc.exe，无法生成原生 sw.exe 包装器。'
}

function Ensure-UserPathContains {
    param([string]$Directory)
    $normalized = $Directory.TrimEnd('\')
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $entries = @()
    if ($userPath) {
        $entries = $userPath -split ';' | Where-Object { $_ -and $_.Trim() -ne '' }
    }
    $exists = $entries | Where-Object { $_.TrimEnd('\') -ieq $normalized }
    if (-not $exists) {
        $newPath = ($entries + $Directory) -join ';'
        [Environment]::SetEnvironmentVariable('Path', $newPath, 'User')
        if (($env:Path -split ';' | Where-Object { $_.TrimEnd('\') -ieq $normalized }).Count -eq 0) {
            $env:Path = "$Directory;$env:Path"
        }
        Write-Output "已将目录加入用户 PATH：$Directory"
    }
}

function Sync-SkillDirectory {
    param(
        [string]$Source,
        [string]$Destination
    )
    if (-not (Test-Path -LiteralPath $Source)) {
        throw "未找到源 Skill 目录：$Source"
    }
    if (-not (Test-Path -LiteralPath (Join-Path $Source 'SKILL.md'))) {
        throw "源 Skill 目录缺少 SKILL.md：$Source"
    }
    $resolvedDest = $Destination
    if (Test-Path -LiteralPath $Destination) {
        $destItem = Get-Item -LiteralPath $Destination -Force
        if ($destItem.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            $linkTarget = ($destItem.Target | Select-Object -First 1)
            if ($linkTarget) {
                $resolvedDest = if ([IO.Path]::IsPathRooted($linkTarget)) {
                    $linkTarget
                } else {
                    [IO.Path]::GetFullPath((Join-Path (Split-Path -Parent $Destination) $linkTarget))
                }
                Write-Output "检测到目标为符号链接，自动同步至本体目录：$resolvedDest"
            }
        }
    }
    if (Test-Path -LiteralPath $resolvedDest) {
        Get-ChildItem -LiteralPath $resolvedDest -Force | Remove-Item -Recurse -Force
    } else {
        New-Item -ItemType Directory -Path $resolvedDest -Force | Out-Null
    }
    Copy-Item -Path (Join-Path $Source '*') -Destination $resolvedDest -Recurse -Force
    $syncedFiles = Get-ChildItem -LiteralPath $resolvedDest -Recurse -File | ForEach-Object {
        $_.FullName.Substring($resolvedDest.Length).TrimStart('\')
    }
    Write-Output "已同步全局 Skill 到：$resolvedDest"
    Write-Output ("Skill 文件清单（共 {0} 个）：{1}" -f $syncedFiles.Count, ($syncedFiles -join ', '))
}

# 1. 解析运行时环境
$runtimeInfo = Resolve-DotnetRoot -Requested $DotnetRoot
Write-Output "检测到 .NET 10 运行时：$($runtimeInfo.Path)（私有运行时：$($runtimeInfo.IsPrivate)）"

# 2. 编译构建
if (-not $SkipBuild) {
    Stop-RunningCliProcesses -TargetServerDir $serverDir
    Stop-RunningCliProcesses -TargetServerDir $AppDir
    Write-Output '开始构建 Solidworks CLI / Daemon...'
    $buildArgs = @{ SwInstallDir = $SwInstallDir }
    if ($TargetYear) { $buildArgs['TargetYear'] = $TargetYear }
    if ($PackageSource) { $buildArgs['PackageSource'] = $PackageSource }
    & $buildScript @buildArgs
    if ($LASTEXITCODE -ne 0) {
        throw 'scripts\build.ps1 构建失败。'
    }
} else {
    Stop-RunningCliProcesses -TargetServerDir $AppDir
}

# 3. 将运行本体部署到独立应用目录（与源码仓库解耦）
if (-not (Test-Path -LiteralPath $serverDir)) {
    throw "未找到构建产物目录：$serverDir"
}
New-Item -ItemType Directory -Path $AppDir -Force | Out-Null
& robocopy $serverDir $AppDir /MIR /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) {
    throw "部署运行本体到 $AppDir 失败（robocopy exit=$LASTEXITCODE）。"
}
Write-Output "已部署运行本体到：$AppDir"

$targetExe = Join-Path $AppDir 'SolidworksMcp.exe'
$targetDll = Join-Path $AppDir 'SolidworksMcp.dll'
if (-not (Test-Path -LiteralPath $targetDll)) {
    $altDll = Join-Path $AppDir 'sw.dll'
    $altExe = Join-Path $AppDir 'sw.exe'
    if (Test-Path -LiteralPath $altDll) {
        $targetDll = $altDll
        $targetExe = $altExe
    } else {
        throw "未找到部署后的运行本体：$targetDll"
    }
}

# 4. 安装全局 sw.exe 入口到 PATH 目录
New-Item -ItemType Directory -Path $BinDir -Force | Out-Null
# 清理可能残留的旧同名 .cmd / .bat 包装器，避免抢占或参数转义问题
foreach ($legacy in @('sw.cmd', 'sw.bat', 'sw.ps1')) {
    $legacyPath = Join-Path $BinDir $legacy
    if (Test-Path -LiteralPath $legacyPath) {
        Remove-Item -LiteralPath $legacyPath -Force
    }
}
# 清理旧版本留在 .dotnet\tools 下的同名 sw.exe，避免 PATH 冲突
$oldDotnetSw = Join-Path $env:USERPROFILE '.dotnet\tools\sw.exe'
if (($BinDir.TrimEnd('\') -ine (Split-Path -Parent $oldDotnetSw).TrimEnd('\')) -and (Test-Path -LiteralPath $oldDotnetSw)) {
    Remove-Item -LiteralPath $oldDotnetSw -Force
    Write-Output "已清理旧入口：$oldDotnetSw"
}

$usePrivateOrDotnet = $runtimeInfo.IsPrivate -or (-not (Test-Path -LiteralPath $targetExe))
$shimPath = Join-Path $BinDir 'sw.exe'
$shimKind = Build-NativeShim `
    -OutputExe $shimPath `
    -TargetExe $targetExe `
    -TargetDll $targetDll `
    -DefaultSwInstallDir $SwInstallDir `
    -DefaultDotnetRoot $runtimeInfo.Path `
    -UsePrivateRuntime $usePrivateOrDotnet

Ensure-UserPathContains -Directory $BinDir
Write-Output "已安装全局 CLI 入口：$shimPath（模式：$shimKind -> $targetExe）"

# 5. 同步全局 Skill
if (-not $SkipSkillSync) {
    Sync-SkillDirectory -Source $sourceSkillDir -Destination $SkillsDir
}

Write-Output '安装与同步完成。可在任意目录运行 sw --help 验证。'
