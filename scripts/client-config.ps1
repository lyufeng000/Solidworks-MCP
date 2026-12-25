param(
    [string]$SwInstallDir = $env:SW_INSTALL_DIR
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$runtime = (Get-Command dotnet -ErrorAction Stop).Source
$server = Join-Path $projectRoot 'artifacts\server\SolidworksMcp.dll'
if (-not (Test-Path -LiteralPath $server)) { throw '请先运行 scripts\build.ps1。' }
@{
    mcpServers = @{
        solidworks = @{
            command = $runtime
            args = @($server, 'mcp')
            env = $(if ($SwInstallDir) { @{ SW_INSTALL_DIR = $SwInstallDir } } else { @{} })
        }
    }
} | ConvertTo-Json -Depth 6
