param(
    [string]$OutputPath = '',
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$cSource = Join-Path $projectRoot 'src\SwLauncher\sw_launcher.c'

if (-not $OutputPath) {
    $OutputPath = Join-Path $projectRoot 'artifacts\launcher\sw.exe'
}
$OutputPath = [IO.Path]::GetFullPath($OutputPath)
$outDir = Split-Path -Parent $OutputPath
if (-not (Test-Path -LiteralPath $outDir)) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
}

if (-not $Force -and (Test-Path -LiteralPath $OutputPath -PathType Leaf) -and (Test-Path -LiteralPath $cSource -PathType Leaf)) {
    $srcTime = (Get-Item -LiteralPath $cSource).LastWriteTimeUtc
    $outTime = (Get-Item -LiteralPath $OutputPath).LastWriteTimeUtc
    if ($outTime -ge $srcTime) {
        [pscustomobject]@{
            path = $OutputPath
            kind = 'cached'
            bytes = (Get-Item -LiteralPath $OutputPath).Length
            sha256 = (Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256).Hash.ToLowerInvariant()
        } | ConvertTo-Json -Compress
        return
    }
}

$tempDir = Join-Path ([IO.Path]::GetTempPath()) ('sw-launcher-build-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

try {
    $gcc = Get-Command gcc -ErrorAction SilentlyContinue
    $tmpExe = Join-Path $tempDir 'sw.exe'
    $kind = ''

    if ($gcc -and $gcc.Source -and (Test-Path -LiteralPath $cSource -PathType Leaf)) {
        & $gcc.Source -O2 -Wall -Wextra -municode -mconsole -static -static-libgcc -s -o $tmpExe $cSource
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

    private static string ResolveRel(string baseDir, string val)
    {
        if (string.IsNullOrEmpty(val)) return "";
        return Path.GetFullPath(Path.IsPathRooted(val) ? val : Path.Combine(baseDir, val));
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
            foreach (string raw in File.ReadAllLines(cfgPath, Encoding.UTF8))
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
'@
        [IO.File]::WriteAllText($csPath, $csCode, [Text.UTF8Encoding]::new($false))
        & $csc /nologo /optimize+ /platform:x64 /out:$tmpExe $csPath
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

    Copy-Item -LiteralPath $tmpExe -Destination $OutputPath -Force
    [pscustomobject]@{
        path = $OutputPath
        kind = $kind
        bytes = (Get-Item -LiteralPath $OutputPath).Length
        sha256 = (Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256).Hash.ToLowerInvariant()
    } | ConvertTo-Json -Compress
} finally {
    Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
}
