#requires -Version 7.0
# Isolated daemon. Never attaches to a pre-existing instance or kills a process.
param(
    [Parameter(Mandatory)][string]$Exe,
    [ValidateSet('diagnostics','explicit','shutdown')][string]$Scenario = 'diagnostics'
)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path -LiteralPath $Exe).Path
$previousPipe = $env:SW_CLI_PIPE
$env:SW_CLI_PIPE = "sw-lifecycle-" + [guid]::NewGuid().ToString('N')
$daemon = $null
$target = $null
function Invoke-LifecycleCli {
    $lines = & $Exe @args
    if ($LASTEXITCODE -ne 0) { throw ($lines -join "`n") }
    $reply = $lines | ConvertFrom-Json
    if (!$reply.ok) { throw ($lines -join "`n") }
    return $reply.data
}
function Assert-Lifecycle([bool]$Condition, [string]$Label) {
    if (!$Condition) { throw $Label }
    Write-Output "PASS $Label"
}
function Confirm-ExclusiveStart {
    if (Get-Process -Name SLDWORKS,sw,SolidworksMcp -ErrorAction SilentlyContinue |
        Where-Object { !$daemon -or $_.Id -ne $daemon.Id }) { throw '其他实例或服务正在运行，取消实机测试。' }
    if (Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" |
        Where-Object { $_.CommandLine -match 'SolidworksMcp\.dll' }) { throw '检测到其他 MCP 进程。' }
}
try {
    if ($Scenario -ne 'diagnostics') { Confirm-ExclusiveStart }
    $initial = Invoke-LifecycleCli daemon orphans
    Assert-Lifecycle (!(Invoke-LifecycleCli daemon status).running) 'inspection leaves daemon stopped'
    $server = Invoke-LifecycleCli daemon start
    Assert-Lifecycle ($server.started -and $server.pipe -eq $env:SW_CLI_PIPE) 'isolated server started'
    $daemon = Get-Process -Id $server.pid
    Assert-Lifecycle ($null -ne $server.startupProcessReviewCount) 'startup scan reported'
    if ($Scenario -eq 'diagnostics') {
        $busy = [IO.Pipes.NamedPipeClientStream]::new('.', $env:SW_CLI_PIPE, [IO.Pipes.PipeDirection]::InOut)
        try {
            $busy.Connect(3000)
            $denied = & $Exe daemon stop | ConvertFrom-Json
            Assert-Lifecycle ($LASTEXITCODE -eq 3 -and !$denied.ok -and !$daemon.HasExited) 'stop refused with active client'
        }
        finally { $busy.Dispose() }
        Start-Sleep -Milliseconds 150
    }
    if ($Scenario -ne 'diagnostics') {
        Confirm-ExclusiveStart
        $info = Invoke-LifecycleCli doc connect --launch true
        Assert-Lifecycle ($info.launchedBySession -and $info.visible -and $info.launchTaskId -and !$info.documents) 'new visible empty session'
        $target = Get-Process -Id $info.processId
        $record = (Invoke-LifecycleCli daemon orphans).records | Where-Object { $_.record.taskId -eq $info.launchTaskId }
        Assert-Lifecycle ($record.status -eq 'active' -and $record.record.source -eq 'daemon' -and
            $record.record.ownerPid -eq $daemon.Id -and $record.record.processId -eq $target.Id -and
            $record.record.startedUtcTicks -eq $target.StartTime.ToUniversalTime().Ticks) "tracked PID $($target.Id) and creation time"
        $state = Invoke-LifecycleCli doc status
        Assert-Lifecycle ($state.processAlive -and !$state.automationPaused -and !$state.potentiallyBlocked -and
            !$state.isHung -and $state.allProcesses.Count -eq 1 -and $state.processId -eq $target.Id) 'single unblocked window'
        if ($Scenario -eq 'explicit') {
            $blank = Invoke-LifecycleCli doc new --kind part
            $closed = Invoke-LifecycleCli doc close --document $blank.document --release-process true
            $closed | ConvertTo-Json -Depth 4 -Compress
            Assert-Lifecycle ($closed.closed -and $closed.remainingDocuments -eq 0 -and !$closed.releaseWarning -and
                $closed.processReleased -and $closed.releasedProcessId -eq $target.Id -and $target.HasExited) 'explicit release confirmed by original OS handle'
        }
    }
    $stop = Invoke-LifecycleCli daemon stop
    Assert-Lifecycle ($stop.stopped -and $stop.pid -eq $daemon.Id -and $daemon.HasExited) 'daemon exit confirmed'
    if ($target) {
        Assert-Lifecycle ($target.HasExited) 'original SOLIDWORKS process exited'
        Assert-Lifecycle (!((Invoke-LifecycleCli daemon orphans).records | Where-Object { $_.record.taskId -eq $info.launchTaskId })) 'confirmed exit removed from ledger'
    }
}
finally {
    try {
        if ($daemon -and !$daemon.HasExited) {
            $status = Invoke-LifecycleCli daemon status
            if ($status.pid -eq $daemon.Id -and !$daemon.HasExited) { Invoke-LifecycleCli daemon stop }
        }
    }
    finally {
        if ($target) { $target.Dispose() }
        if ($daemon) { $daemon.Dispose() }
        $env:SW_CLI_PIPE = $previousPipe
    }
}
