param([Parameter(Mandatory=$true)][string]$OutputPath)
$ErrorActionPreference='Stop'
if(Get-Process -Name SLDWORKS -ErrorAction SilentlyContinue){throw '测量要求 SOLIDWORKS 已完全退出'}
$waitBegin=[DateTime]::UtcNow
$targetProcess=$null
while(-not $targetProcess){
    $targetProcess=Get-Process -Name SLDWORKS -ErrorAction SilentlyContinue | Select-Object -First 1
    if(([DateTime]::UtcNow-$waitBegin).TotalSeconds -gt 45){throw '等待启动超时'}
    if(-not $targetProcess){Start-Sleep -Milliseconds 20}
}
$created=$targetProcess.StartTime.ToUniversalTime()
$samples=[Collections.Generic.List[object]]::new()
$firstMain=$null
$endAt=$created.AddSeconds(15)
while([DateTime]::UtcNow -lt $endAt){
    $targetProcess.Refresh()
    if($targetProcess.HasExited){throw '目标在测量中退出'}
    $now=[DateTime]::UtcNow
    $title=$targetProcess.MainWindowTitle
    if($null -eq $firstMain -and $title -like 'SOLIDWORKS Premium*' -and $targetProcess.MainWindowHandle -ne 0){
        $firstMain=[Math]::Round(($now-$created).TotalMilliseconds)
        $endAt=$now.AddSeconds(2)
    }
    $samples.Add([pscustomobject]@{ms=[Math]::Round(($now-$created).TotalMilliseconds);title=$title;cpu_ms=[Math]::Round($targetProcess.TotalProcessorTime.TotalMilliseconds)})
    Start-Sleep -Milliseconds 30
}
$targetProcess.Refresh()
$result=[pscustomobject]@{
    pid=$targetProcess.Id
    process_created_utc=$created.ToString('o')
    main_window_ms=$firstMain
    responding=$targetProcess.Responding
    final_title=$targetProcess.MainWindowTitle
    final_modules=@($targetProcess.Modules|ForEach-Object ModuleName|Sort-Object)
    working_set=$targetProcess.WorkingSet64
    samples=$samples
}
$result|ConvertTo-Json -Depth 5|Set-Content -LiteralPath $OutputPath -Encoding utf8
[pscustomobject]@{pid=$result.pid;main_window_ms=$firstMain;responding=$result.responding;modules=$result.final_modules.Count}|ConvertTo-Json -Compress
