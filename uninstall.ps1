param([switch]$KeepLogs)
$ErrorActionPreference = 'Stop'
$intendedRoot = Join-Path $env:LOCALAPPDATA 'VpnWatchdog'
$root = [IO.Path]::GetFullPath($intendedRoot).TrimEnd('\')
if ($root -ne ([IO.Path]::GetFullPath($env:LOCALAPPDATA).TrimEnd('\') + '\VpnWatchdog')) { throw 'Unexpected uninstall path.' }
$exe = Join-Path $root 'app\VpnWatchdog.exe'
$selfSession = (Get-Process -Id $PID).SessionId
$running = @(Get-Process VpnWatchdog -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $selfSession })
if ($running.Count -gt 0 -and (Test-Path -LiteralPath $exe)) {
    Start-Process -FilePath $exe -ArgumentList '--exit' -WindowStyle Hidden -Wait
    foreach ($process in $running) {
        if (!$process.WaitForExit(5000)) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
            if (!$process.WaitForExit(5000)) { throw 'Close the watchdog tray app before uninstalling.' }
        }
    }
}
$shortcut = Join-Path ([Environment]::GetFolderPath('Startup')) 'VPN Watchdog.lnk'
if (Test-Path -LiteralPath $shortcut) { Remove-Item -LiteralPath $shortcut }
if (Test-Path -LiteralPath $root) {
    if ((Get-Item -LiteralPath $root).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Refusing to recursively remove a redirected installation directory.' }
    if ($KeepLogs) {
        $app = [IO.Path]::GetFullPath((Join-Path $root 'app'))
        if (!$app.StartsWith($root + '\', [StringComparison.OrdinalIgnoreCase])) { throw 'Unsafe app path.' }
        if ((Test-Path -LiteralPath $app) -and ((Get-Item -LiteralPath $app).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Refusing to remove a redirected app directory.' }
        if (Test-Path -LiteralPath $app) { Remove-Item -LiteralPath $app -Recurse -Force }
        $pause = Join-Path $root 'data\pause.txt'
        if (Test-Path -LiteralPath $pause) { Remove-Item -LiteralPath $pause }
    } else { Remove-Item -LiteralPath $root -Recurse -Force }
}
Write-Output 'Watchdog removed. Hiddify, Windscribe, and their settings/connections were not changed.'
