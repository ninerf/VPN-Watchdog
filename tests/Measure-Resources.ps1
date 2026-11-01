param([int]$Seconds = 120)
$ErrorActionPreference = 'Stop'
$process = Get-Process WindscribeWatchdog | Where-Object { $_.SessionId -eq (Get-Process -Id $PID).SessionId } | Select-Object -First 1
if (!$process) { throw 'Start the watchdog first.' }
$logFile = Join-Path $env:LOCALAPPDATA 'WindscribeWatchdog\data\logs\watchdog.log'
$vendorLog = Join-Path $env:LOCALAPPDATA 'Windscribe\Windscribe2\cli.log'
$logBefore = if (Test-Path -LiteralPath $logFile) { (Get-Item -LiteralPath $logFile).Length } else { 0 }
$vendorBefore = if (Test-Path -LiteralPath $vendorLog) { (Get-Item -LiteralPath $vendorLog).Length } else { 0 }
$cpuBefore = $process.TotalProcessorTime.TotalSeconds
$peakWorking = 0L; $peakPrivate = 0L
$watch = [Diagnostics.Stopwatch]::StartNew()
while ($watch.Elapsed.TotalSeconds -lt $Seconds) {
    $process.Refresh()
    $peakWorking = [Math]::Max($peakWorking, $process.WorkingSet64)
    $peakPrivate = [Math]::Max($peakPrivate, $process.PrivateMemorySize64)
    Start-Sleep -Seconds 2
}
$process.Refresh()
$cpu = $process.TotalProcessorTime.TotalSeconds - $cpuBefore
$report = [ordered]@{
    IntervalSeconds = [Math]::Round($watch.Elapsed.TotalSeconds, 2)
    WatchdogCpuSeconds = [Math]::Round($cpu, 4)
    WatchdogAveragePercentOfOneCore = [Math]::Round(100 * $cpu / $watch.Elapsed.TotalSeconds, 4)
    WatchdogPeakSampledWorkingSetMiB = [Math]::Round($peakWorking / 1MB, 2)
    WatchdogPeakSampledPrivateMiB = [Math]::Round($peakPrivate / 1MB, 2)
    WatchdogLogByteDelta = ((Get-Item -LiteralPath $logFile).Length - $logBefore)
    WindscribeCliCurrentLogBytesBefore = $vendorBefore
    WindscribeCliCurrentLogBytesAfter = (Get-Item -LiteralPath $vendorLog).Length
    IncludesCliChildCpu = $false
    Note = 'Healthy connected idle measurement. Samples every two seconds; excludes Windscribe GUI/service and CLI child CPU. Log byte deltas are not total disk I/O. CLI still opens/rotates its empty log.'
}
$output = Join-Path $PSScriptRoot '..\RESOURCE-USAGE.json'
$report | ConvertTo-Json | Set-Content -LiteralPath $output
$report | ConvertTo-Json
