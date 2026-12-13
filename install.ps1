param([switch]$NoStartup, [switch]$NoStart)
$ErrorActionPreference = 'Stop'
$target = Join-Path $env:LOCALAPPDATA 'VpnWatchdog\app'
$exe = Join-Path $target 'VpnWatchdog.exe'
$source = Join-Path $PSScriptRoot 'app\VpnWatchdog.exe'
if (!(Test-Path -LiteralPath $source)) { throw 'Build the app first using build.ps1.' }
$selfSession = (Get-Process -Id $PID).SessionId
$running = @(Get-Process VpnWatchdog -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $selfSession })
if ($running.Count -gt 0) {
    $signalExe = if (Test-Path -LiteralPath $exe) { $exe } else { $source }
    Start-Process -FilePath $signalExe -ArgumentList '--exit' -WindowStyle Hidden -Wait
    foreach ($process in $running) {
        if (!$process.WaitForExit(5000)) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
            if (!$process.WaitForExit(5000)) { throw 'Close the watchdog tray app before installing an update.' }
        }
    }
}
New-Item -ItemType Directory -Path $target -Force | Out-Null
if ([IO.Path]::GetFullPath($source) -ne [IO.Path]::GetFullPath($exe)) { Copy-Item -LiteralPath $source -Destination $exe -Force }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'uninstall.ps1') -Destination (Join-Path $target 'uninstall.ps1') -Force
$dataPath = Join-Path $env:LOCALAPPDATA 'VpnWatchdog\data'
New-Item -ItemType Directory -Path $dataPath -Force | Out-Null
$iniConfig = Join-Path $dataPath 'watchdog.ini'
if (!(Test-Path -LiteralPath $iniConfig)) { Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'watchdog.ini') -Destination $iniConfig }
if (!$NoStartup) { & (Join-Path $PSScriptRoot 'startup.ps1') -ExePath $exe }
if (!$NoStart) { Start-Process -FilePath $exe -WindowStyle Hidden }
Write-Output "Installed for this Windows user at $target"
