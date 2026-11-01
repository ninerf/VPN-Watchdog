param([switch]$NoStartup, [switch]$NoStart)
$ErrorActionPreference = 'Stop'
$target = Join-Path $env:LOCALAPPDATA 'WindscribeWatchdog\app'
$exe = Join-Path $target 'WindscribeWatchdog.exe'
$source = Join-Path $PSScriptRoot 'app\WindscribeWatchdog.exe'
if (!(Test-Path -LiteralPath $source)) { throw 'Build the app first using build.ps1.' }
if (Test-Path -LiteralPath $exe) {
    Start-Process -FilePath $exe -ArgumentList '--exit' -WindowStyle Hidden -Wait
    foreach ($process in (Get-Process WindscribeWatchdog -ErrorAction SilentlyContinue)) {
        if (!$process.WaitForExit(10000)) { throw 'Close the watchdog tray app before installing an update.' }
    }
}
New-Item -ItemType Directory -Path $target -Force | Out-Null
if ([IO.Path]::GetFullPath($source) -ne [IO.Path]::GetFullPath($exe)) { Copy-Item -LiteralPath $source -Destination $exe -Force }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'uninstall.ps1') -Destination (Join-Path $target 'uninstall.ps1') -Force
$dataPath = Join-Path $env:LOCALAPPDATA 'WindscribeWatchdog\data'
New-Item -ItemType Directory -Path $dataPath -Force | Out-Null
$recoveryConfig = Join-Path $dataPath 'recovery.ini'
if (!(Test-Path -LiteralPath $recoveryConfig)) { Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'recovery.ini') -Destination $recoveryConfig }
if (!$NoStartup) { & (Join-Path $PSScriptRoot 'startup.ps1') -ExePath $exe }
if (!$NoStart) { Start-Process -FilePath $exe -WindowStyle Hidden }
Write-Output "Installed for this Windows user at $target"
