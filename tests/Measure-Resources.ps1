param([int]$Seconds = 120)
$ErrorActionPreference = 'Stop'
$process = Get-Process VpnWatchdog -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq (Get-Process -Id $PID).SessionId } | Select-Object -First 1
if (!$process) { throw 'Start the watchdog first.' }
$logFile = Join-Path $env:LOCALAPPDATA 'VpnWatchdog\data\logs\watchdog.log'
$logBefore = if (Test-Path -LiteralPath $logFile) { (Get-Item -LiteralPath $logFile).Length } else { 0 }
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
}
$report | ConvertTo-Json
