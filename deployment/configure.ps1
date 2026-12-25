#requires -Version 7.0
param([string]$SwInstallDir,[string]$DotnetPath,[string]$OutputPath)
. (Join-Path $PSScriptRoot 'common.ps1')
$context=Get-DeploymentContext $SwInstallDir $DotnetPath
$config=@{mcpServers=@{solidworks=@{command=$context.runtime.path; args=@($context.server, 'mcp'); env=$context.environment}}}
Write-JsonResult $config $OutputPath
