param([string]$CliPath = 'C:\Program Files\Windscribe\windscribe-cli.exe')
$ErrorActionPreference = 'Stop'
$watchdog = Join-Path $env:LOCALAPPDATA 'WindscribeWatchdog\app\WindscribeWatchdog.exe'
$pauseFile = Join-Path $env:LOCALAPPDATA 'WindscribeWatchdog\data\pause.txt'
if ((Test-Path -LiteralPath $pauseFile) -and [long](Get-Content -LiteralPath $pauseFile) -gt [DateTime]::UtcNow.Ticks) { throw 'Resume the watchdog before this measurement so an existing pause is not replaced.' }
Start-Process -FilePath $watchdog -ArgumentList '--pause15' -WindowStyle Hidden -Wait
Start-Sleep -Seconds 2
$samples = @()
try {
    for ($i = 0; $i -lt 5; $i++) {
        $psi = New-Object Diagnostics.ProcessStartInfo
        $psi.FileName = $CliPath; $psi.Arguments = 'status'
        $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
        $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
        $psi.EnvironmentVariables['QT_LOGGING_RULES'] = '*=false'
        $child = New-Object Diagnostics.Process
        $child.StartInfo = $psi
        $elapsed = [Diagnostics.Stopwatch]::StartNew()
        [void]$child.Start()
        $handle = $child.Handle # Retain the handle for exit-time CPU accounting.
        $stdout = $child.StandardOutput.ReadToEndAsync()
        $stderr = $child.StandardError.ReadToEndAsync()
        $peak = 0L
        while (!$child.HasExited -and $elapsed.Elapsed.TotalSeconds -lt 20) {
            try { $child.Refresh(); $peak = [Math]::Max($peak, $child.WorkingSet64) } catch { }
            Start-Sleep -Milliseconds 5
        }
        if (!$child.HasExited) { $child.Kill(); throw 'Status CLI timed out.' }
        $child.WaitForExit()
        [void]$stdout.GetAwaiter().GetResult(); [void]$stderr.GetAwaiter().GetResult()
        $samples += [pscustomobject]@{WallSeconds=[Math]::Round($elapsed.Elapsed.TotalSeconds,4);CpuSeconds=[Math]::Round($child.TotalProcessorTime.TotalSeconds,4);PeakSampledWorkingSetMiB=[Math]::Round($peak/1MB,2);ExitCode=$child.ExitCode}
        $child.Dispose()
        Start-Sleep -Milliseconds 200
    }
} finally { Start-Process -FilePath $watchdog -ArgumentList '--resume' -WindowStyle Hidden -Wait }
$meanCpu = ($samples | Measure-Object CpuSeconds -Average).Average
$report = [ordered]@{
    StatusSamples = $samples
    MeanCliCpuSecondsPerStatus = [Math]::Round($meanCpu,4)
    EstimatedCliAveragePercentOfOneCoreAtTenSecondIntervals = [Math]::Round(100*$meanCpu/10,4)
    Note = 'Five live read-only CLI probes, measured separately while the watchdog was paused. Estimated duty cycle excludes event-driven extra checks and Windscribe GUI/service work. Memory peaks are sampled. No raw output saved.'
}
$report | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $PSScriptRoot '..\CLI-RESOURCE-USAGE.json')
$report | ConvertTo-Json -Depth 4
