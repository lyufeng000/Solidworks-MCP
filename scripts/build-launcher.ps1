param(
    [string]$OutputPath = '',
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$launcherSrcDir = Join-Path $projectRoot 'src\SwLauncher'
$cSource = Join-Path $launcherSrcDir 'sw_launcher.c'
$manifestFile = Join-Path $launcherSrcDir 'sw_launcher.manifest'
$rcFile = Join-Path $launcherSrcDir 'sw_launcher.rc'
$selfScript = $PSCommandPath

if (-not $OutputPath) {
    $OutputPath = Join-Path $projectRoot 'artifacts\launcher\sw.exe'
}
$OutputPath = [IO.Path]::GetFullPath($OutputPath)
$outDir = Split-Path -Parent $OutputPath
if (-not (Test-Path -LiteralPath $outDir)) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
}

$gcc = Get-Command gcc -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$compiler = if ($gcc -and (Test-Path -LiteralPath $cSource -PathType Leaf)) { 'gcc' } else { 'csc' }
$compilerPath = if ($compiler -eq 'gcc') { $gcc.Source } else { $csc }
$compilerHash = (Get-FileHash -LiteralPath $compilerPath -Algorithm SHA256).Hash
function Get-LauncherInputHash {
    $inputs = @($selfScript, $cSource, $manifestFile, $rcFile)
    $parts = foreach ($item in $inputs) {
        if ($item -and (Test-Path -LiteralPath $item -PathType Leaf)) {
            $h = (Get-FileHash -LiteralPath $item -Algorithm SHA256).Hash.ToLowerInvariant()
            "$(Split-Path -Leaf $item)=$h"
        } else {
            "$(Split-Path -Leaf $item)=MISSING"
        }
    }
    $parts += "$compiler=$compilerHash"
    $bytes = [Text.Encoding]::UTF8.GetBytes(($parts -join "`n"))
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        return ([BitConverter]::ToString($sha.ComputeHash($bytes)) -replace '-', '').ToLowerInvariant()
    } finally {
        $sha.Dispose()
    }
}

$inputHash = Get-LauncherInputHash
$stampDir = Join-Path $launcherSrcDir 'obj'
$stampPath = Join-Path $stampDir 'launcher-build.sha256'

if (-not $Force -and (Test-Path -LiteralPath $OutputPath -PathType Leaf) -and (Test-Path -LiteralPath $stampPath -PathType Leaf)) {
    $outHash = (Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $expectedStamp = "$compiler $inputHash $outHash"
    $actualStamp = (Get-Content -LiteralPath $stampPath -Raw -Encoding UTF8).Trim()
    if ($actualStamp -eq $expectedStamp) {
        [pscustomobject]@{
            path = $OutputPath
            kind = 'cached'
            bytes = (Get-Item -LiteralPath $OutputPath).Length
            sha256 = $outHash
        } | ConvertTo-Json -Compress
        return
    }
}

$tempDir = Join-Path ([IO.Path]::GetTempPath()) ('sw-launcher-build-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

try {

    $tmpExe = Join-Path $tempDir 'sw.exe'
    $kind = ''

    if ($gcc -and $gcc.Source -and (Test-Path -LiteralPath $cSource -PathType Leaf)) {
        $gccArgs = @('-O2', '-Wall', '-Wextra', '-Werror', '-municode', '-mconsole', '-static', '-static-libgcc', '-s', '-o', $tmpExe, $cSource)
        if ((Test-Path -LiteralPath $rcFile -PathType Leaf) -and (Test-Path -LiteralPath $manifestFile -PathType Leaf)) {
            $gccDir = Split-Path -Parent $gcc.Source
            $windresPath = Join-Path $gccDir 'windres.exe'
            if (-not (Test-Path -LiteralPath $windresPath -PathType Leaf)) {
                $wrCmd = Get-Command windres -ErrorAction SilentlyContinue
                $windresPath = if ($wrCmd) { $wrCmd.Source } else { $null }
            }
            if (-not $windresPath) {
                throw '已检测到 gcc 但未找到 windres，无法为 sw.exe 嵌入 longPathAware 清单。'
            }
            $resObj = Join-Path $tempDir 'sw_launcher_res.o'
            Copy-Item -LiteralPath $rcFile -Destination (Join-Path $tempDir 'sw_launcher.rc') -Force
            Copy-Item -LiteralPath $manifestFile -Destination (Join-Path $tempDir 'sw_launcher.manifest') -Force
            Push-Location $tempDir
            try {
                & $windresPath --use-temp-file -O coff -i sw_launcher.rc -o sw_launcher_res.o
            } finally {
                Pop-Location
            }
            if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $resObj -PathType Leaf)) {
                throw '使用 windres 编译 src\SwLauncher\sw_launcher.rc 失败。'
            }
            # Suppress MinGW's implicit default-manifest.o so our explicit longPathAware manifest is the sole RT_MANIFEST.
            $rawSpecs = (& $gcc.Source -dumpspecs) -join "`n"
            if ($rawSpecs -match 'default-manifest\.o') {
                $patchedSpecs = [regex]::Replace($rawSpecs, '%\{!shared:%:if-exists\(default-manifest\.o%s\)\}', '')
                $specsFile = Join-Path $tempDir 'no-default-manifest.specs'
                [IO.File]::WriteAllText($specsFile, $patchedSpecs, [Text.UTF8Encoding]::new($false))
                $gccArgs = @("-specs=$specsFile") + $gccArgs
            }
            $gccArgs += $resObj
        }
        & $gcc.Source @gccArgs
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $tmpExe -PathType Leaf)) {
            throw '使用 gcc 编译 src\SwLauncher\sw_launcher.c 失败。'
        }
        $kind = 'native-c-launcher'
    } else {
        $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
        if (-not (Test-Path -LiteralPath $csc -PathType Leaf)) {
            throw '未找到 gcc 或 64 位 csc.exe，无法编译 sw.exe 启动器。'
        }
        $csPath = Join-Path $tempDir 'SwLauncher.cs'
        $csCode = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

internal static class Program
{
    private static void SetIfMissing(string name, string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (Environment.GetEnvironmentVariable(name) == null)
            Environment.SetEnvironmentVariable(name, value);
    }

    private static bool IsAbsPath(string val)
    {
        if (string.IsNullOrEmpty(val) || val.Length < 2) return false;
        if (((val[0] >= 'A' && val[0] <= 'Z') || (val[0] >= 'a' && val[0] <= 'z')) &&
            val[1] == ':' && val.Length >= 3 && (val[2] == '\\' || val[2] == '/'))
            return true;
        if ((val[0] == '\\' && val[1] == '\\') || (val[0] == '/' && val[1] == '/'))
            return true;
        return false;
    }

    private static string ResolveRel(string baseDir, string val)
    {
        if (string.IsNullOrEmpty(val)) return "";
        if (val.Length >= 2 && ((val[0] >= 'A' && val[0] <= 'Z') || (val[0] >= 'a' && val[0] <= 'z')) &&
            val[1] == ':' && (val.Length < 3 || (val[2] != '\\' && val[2] != '/')))
            return "";
        if ((val[0] == '\\' || val[0] == '/') && !IsAbsPath(val)) return "";
        return Path.GetFullPath(IsAbsPath(val) ? val : Path.Combine(baseDir, val));
    }

    private static string ReadConfigText(string cfgPath)
    {
        byte[] raw = File.ReadAllBytes(cfgPath);
        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
            return Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
        if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2);
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
            return Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
        try
        {
            return new UTF8Encoding(false, true).GetString(raw);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Default.GetString(raw);
        }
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
        string exeDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
        string cfgPath = Path.Combine(exeDir, "sw.cfg");
        var cfg = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(cfgPath))
        {
            foreach (string raw in ReadConfigText(cfgPath).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1).Trim().Trim('"');
                cfg[k] = v;
            }
        }

        string appDir = cfg.ContainsKey("APP_DIR") ? ResolveRel(exeDir, cfg["APP_DIR"]) : "";
        if (string.IsNullOrEmpty(appDir))
        {
            string parent = Directory.GetParent(exeDir) != null ? Directory.GetParent(exeDir).FullName : exeDir;
            if (File.Exists(Path.Combine(parent, "server", "SolidworksMcp.dll"))) appDir = parent;
            else if (File.Exists(Path.Combine(exeDir, "SolidworksMcp.dll"))) appDir = exeDir;
            else if (Directory.Exists(Path.Combine(parent, "apps", "solidworks"))) appDir = Path.Combine(parent, "apps", "solidworks");
            else appDir = parent;
        }

        string serverDir = cfg.ContainsKey("SERVER_DIR") ? ResolveRel(exeDir, cfg["SERVER_DIR"])
            : (Directory.Exists(Path.Combine(appDir, "server")) ? Path.Combine(appDir, "server") : appDir);
        string targetDll = cfg.ContainsKey("TARGET_DLL") ? ResolveRel(exeDir, cfg["TARGET_DLL"]) : Path.Combine(serverDir, "SolidworksMcp.dll");
        string targetExe = cfg.ContainsKey("TARGET_EXE") ? ResolveRel(exeDir, cfg["TARGET_EXE"]) : Path.Combine(serverDir, "SolidworksMcp.exe");
        string dotnetRoot = cfg.ContainsKey("DOTNET_ROOT") ? ResolveRel(exeDir, cfg["DOTNET_ROOT"]) : "";
        string swInstallDir = cfg.ContainsKey("SW_INSTALL_DIR") ? ResolveRel(exeDir, cfg["SW_INSTALL_DIR"]) : "";
        bool usePrivate = cfg.ContainsKey("USE_PRIVATE_RUNTIME") &&
            (cfg["USE_PRIVATE_RUNTIME"] == "1" || cfg["USE_PRIVATE_RUNTIME"].Equals("true", StringComparison.OrdinalIgnoreCase));

        if (string.IsNullOrEmpty(dotnetRoot) && File.Exists(Path.Combine(appDir, "runtime", "dotnet.exe")))
        {
            dotnetRoot = Path.Combine(appDir, "runtime");
            usePrivate = true;
        }

        Environment.SetEnvironmentVariable("SW_CLI_APP_DIR", appDir);
        SetIfMissing("SW_INSTALL_DIR", swInstallDir);

        string dotnetExe = string.IsNullOrEmpty(dotnetRoot) ? "" : Path.Combine(dotnetRoot, "dotnet.exe");
        string fileName;
        string argsPrefix;
        if (usePrivate && File.Exists(dotnetExe))
        {
            Environment.SetEnvironmentVariable("DOTNET_ROOT", dotnetRoot);
            Environment.SetEnvironmentVariable("DOTNET_ROOT_X64", dotnetRoot);
            Environment.SetEnvironmentVariable("DOTNET_MULTILEVEL_LOOKUP", "0");
            Environment.SetEnvironmentVariable("DOTNET_ROLL_FORWARD", "LatestPatch");
            fileName = dotnetExe;
            argsPrefix = "\"" + targetDll + "\"";
        }
        else if (File.Exists(targetExe))
        {
            SetIfMissing("DOTNET_ROOT", dotnetRoot);
            SetIfMissing("DOTNET_ROOT_X64", dotnetRoot);
            fileName = targetExe;
            argsPrefix = "";
        }
        else
        {
            SetIfMissing("DOTNET_ROOT", dotnetRoot);
            SetIfMissing("DOTNET_ROOT_X64", dotnetRoot);
            fileName = File.Exists(dotnetExe) ? dotnetExe : "dotnet.exe";
            argsPrefix = "\"" + targetDll + "\"";
        }

        if (!File.Exists(targetDll)) { Console.Error.WriteLine("sw: SolidworksMcp.dll not found."); return 3; }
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
            if (proc == null) { Console.Error.WriteLine("sw: failed to launch runtime."); return 1; }
            proc.WaitForExit();
            return proc.ExitCode;
        }
    }
}
'@
        [IO.File]::WriteAllText($csPath, $csCode, [Text.UTF8Encoding]::new($false))
        $cscArgs = @('/nologo', '/warnaserror+', '/optimize+', '/platform:x64', "/out:$tmpExe")
        if (Test-Path -LiteralPath $manifestFile -PathType Leaf) {
            $cscArgs += "/win32manifest:$manifestFile"
        }
        $cscArgs += $csPath
        & $csc @cscArgs
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $tmpExe -PathType Leaf)) {
            throw '使用 csc.exe 编译 sw.exe 启动器失败。'
        }
        $kind = 'netfx-cs-launcher'
    }

    # Verify x64 PE signature
    $fs = [IO.File]::OpenRead($tmpExe)
    $br = [IO.BinaryReader]::new($fs)
    try {
        if ($br.ReadUInt16() -ne 0x5A4D) { throw '生成的 sw.exe 不是合法 PE 文件。' }
        $fs.Position = 0x3C
        $peOffset = $br.ReadInt32()
        $fs.Position = $peOffset
        if ($br.ReadUInt32() -ne 0x4550 -or $br.ReadUInt16() -ne 0x8664) { throw '生成的 sw.exe 不是 x64 可执行文件。' }
    } finally {
        $br.Dispose()
        $fs.Dispose()
    }

    # Verify longPathAware manifest is embedded
    $rawBin = [IO.File]::ReadAllBytes($tmpExe)
    $asciiBin = [Text.Encoding]::ASCII.GetString($rawBin)
    if ($asciiBin -notmatch 'longPathAware') {
        throw '生成的 sw.exe 未包含 longPathAware 清单。'
    }

    Copy-Item -LiteralPath $tmpExe -Destination $OutputPath -Force
    $finalHash = (Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if (-not (Test-Path -LiteralPath $stampDir)) {
        New-Item -ItemType Directory -Path $stampDir -Force | Out-Null
    }
    [IO.File]::WriteAllText($stampPath, "$compiler $inputHash $finalHash`n", [Text.UTF8Encoding]::new($false))

    [pscustomobject]@{
        path = $OutputPath
        kind = $kind
        bytes = (Get-Item -LiteralPath $OutputPath).Length
        sha256 = $finalHash
    } | ConvertTo-Json -Compress
} finally {
    Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
}
