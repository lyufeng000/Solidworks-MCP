#requires -Version 7.0
param([int]$ProcessId,[string]$SwInstallDir,[string]$DotnetPath,[switch]$Connect,[string]$OutputPath)
. (Join-Path $PSScriptRoot 'common.ps1')
$process=$null; $failure=$null; $checks=[Collections.Generic.List[object]]::new()
try {
    $context=Get-DeploymentContext $SwInstallDir $DotnetPath
    $start=[Diagnostics.ProcessStartInfo]::new($context.runtime.path)
    $start.ArgumentList.Add($context.server)
    $start.ArgumentList.Add('mcp')
    $start.UseShellExecute=$false; $start.CreateNoWindow=$true
    $start.RedirectStandardInput=$true; $start.RedirectStandardOutput=$true; $start.RedirectStandardError=$true
    foreach ($key in $context.environment.Keys) { $start.Environment[$key]=[string]$context.environment[$key] }
    $process=[Diagnostics.Process]::new(); $process.StartInfo=$start
    [void]$process.Start(); $stderrTask=$process.StandardError.ReadToEndAsync(); $script:sequence=0
    function Send-Rpc([string]$Method,$Parameters,[switch]$Notification) {
        $message=@{jsonrpc='2.0';method=$Method;params=$Parameters}
        if (-not $Notification) { $script:sequence++; $message.id=$script:sequence }
        $process.StandardInput.WriteLine(($message | ConvertTo-Json -Depth 20 -Compress)); $process.StandardInput.Flush()
        if ($Notification) { return }
        $deadline=[DateTime]::UtcNow.AddSeconds(30)
        while ([DateTime]::UtcNow -lt $deadline) {
            $read=$process.StandardOutput.ReadLineAsync()
            $remaining=[Math]::Max(1,[int]($deadline-[DateTime]::UtcNow).TotalMilliseconds)
            if (-not $read.Wait($remaining)) { throw "只读 MCP 探测超时：$Method" }
            $line=$read.GetAwaiter().GetResult()
            if ($null -eq $line) { throw 'MCP 在响应前退出。' }
            $response=$line | ConvertFrom-Json -AsHashtable
            if ($response.ContainsKey('id') -and $response.id -eq $message.id) {
                if ($response.ContainsKey('error')) { throw ($response.error | ConvertTo-Json -Compress) }
                return $response.result
            }
        }
        throw "只读 MCP 探测超时：$Method"
    }
    function Call-Tool([string]$Name,$Arguments=@{}) {
        $result=Send-Rpc 'tools/call' @{name=$Name;arguments=$Arguments}
        $body=if ($result.ContainsKey('structuredContent')) { $result.structuredContent } else { $result.content[0].text | ConvertFrom-Json -AsHashtable }
        if ($result['isError'] -or -not $body.ok) { throw ($body | ConvertTo-Json -Depth 10 -Compress) }
        return $body.data
    }
    $bundleVer=if ($context.manifest.ContainsKey('bundleVersion') -and $context.manifest.bundleVersion) { [string]$context.manifest.bundleVersion } else { [Reflection.AssemblyName]::GetAssemblyName($context.server).Version.ToString(3) }
    $expectedTools=if ($context.manifest.ContainsKey('expectedToolCount') -and $context.manifest.expectedToolCount) { [int]$context.manifest.expectedToolCount } else { 91 }
    $initialized=Send-Rpc 'initialize' @{protocolVersion='2025-06-18';capabilities=@{};clientInfo=@{name='solidworks-portability-probe';version=$bundleVer}}
    if ($context.manifest.ContainsKey('serverVersion') -and $initialized.serverInfo.version -ne $context.manifest.serverVersion) {
        throw "MCP server version mismatch: $($initialized.serverInfo.version) / $($context.manifest.serverVersion)"
    }
    Send-Rpc 'notifications/initialized' @{} -Notification
    $checks.Add(@{name='MCP 初始化';passed=$true;protocolVersion=$initialized.protocolVersion})
    $list=Send-Rpc 'tools/list' @{}
    if ($list.tools.Count -ne $expectedTools) { throw "工具数量与分发清单不符：期望 $expectedTools，实际 $($list.tools.Count)" }
    $checks.Add(@{name="$expectedTools 个工具发现";passed=$true;count=$list.tools.Count})
    if ($context.manifest.ContainsKey('toolNames') -and (Compare-Object $context.manifest.toolNames @($list.tools.name) -CaseSensitive)) {
        throw '运行时工具名称与分发清单不一致。'
    }
    $cap=Call-Tool 'sw_capabilities'
    $checks.Add(@{name='本机 API 元数据';passed=$true;details=$cap.api})
    if ($Connect) {
        $connectionArgs=@{launch=$false;visible=$false}
        if ($ProcessId) { $connectionArgs.processId=$ProcessId }
        $connection=Call-Tool 'sw_connect' $connectionArgs
        $status=Call-Tool 'sw_session_status'
        if (-not $status.processAlive -or $status.potentiallyBlocked) { throw 'SW 进程不存在或被可见窗口阻塞。' }
        $documents=Call-Tool 'sw_documents'
        $checks.Add(@{name='只读连接既有 SW 会话';passed=$true;processId=$connection.processId;documents=@($documents).Count;session=$status})
    }
} catch { $failure=$_.Exception.Message }
finally {
    if ($process) {
        if (-not $process.HasExited) {
            $process.StandardInput.Close()
            if (-not $process.WaitForExit(5000)) { $process.Kill(); $process.WaitForExit() }
        }
        $process.Dispose()
    }
}
Write-JsonResult @{passed=($null -eq $failure);checks=@($checks.ToArray());error=$failure;connectRequested=[bool]$Connect;startsSolidworks=$false;modifiesDocuments=$false} $OutputPath
if ($failure) { exit 1 }
