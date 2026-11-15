#requires -Version 7.0
param([string]$SwInstallDir,[string]$DotnetPath,[string]$OutputPath)
. (Join-Path $PSScriptRoot 'common.ps1')
try {
    $context=Get-DeploymentContext $SwInstallDir $DotnetPath
    $catalog=Invoke-CapturedProcess $context.runtime.path @($context.server,'--catalog-stats') $context.environment
    if ($catalog.exitCode -ne 0) { throw "本机 Interop 加载失败：$($catalog.stderr)" }
    $report=[ordered]@{passed=$true; bundleVersion=$context.manifest.bundleVersion; serverVersion=$context.manifest.serverVersion; integrity='passed'; binarySha256=(Get-Sha256 $context.server); runtime=$context.runtime; solidworks=$context.sw; catalog=($catalog.stdout | ConvertFrom-Json); startsSolidworks=$false; note='环境和元数据检查通过；尚未证明模型精度或其他 SW 版本兼容。'}
    Write-JsonResult $report $OutputPath
} catch {
    Write-JsonResult @{passed=$false; error=$_.Exception.Message; startsSolidworks=$false} $OutputPath
    exit 1
}
