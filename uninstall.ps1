param([switch]$KeepLogs)
$ErrorActionPreference = 'Stop'
$intendedRoot = Join-Path $env:LOCALAPPDATA 'WindscribeWatchdog'
$root = [IO.Path]::GetFullPath($intendedRoot).TrimEnd('\')
if ($root -ne ([IO.Path]::GetFullPath($env:LOCALAPPDATA).TrimEnd('\') + '\WindscribeWatchdog')) { throw 'Unexpected uninstall path.' }
$exe = Join-Path $root 'app\WindscribeWatchdog.exe'
if (Test-Path -LiteralPath $exe) {
    Start-Process -FilePath $exe -ArgumentList '--exit' -WindowStyle Hidden -Wait
    foreach ($process in (Get-Process WindscribeWatchdog -ErrorAction SilentlyContinue)) {
        if (!$process.WaitForExit(10000)) { throw 'Close the watchdog tray app before uninstalling.' }
    }
}
$shortcut = Join-Path ([Environment]::GetFolderPath('Startup')) 'Windscribe Watchdog.lnk'
if (Test-Path -LiteralPath $shortcut) { Remove-Item -LiteralPath $shortcut }
if (Test-Path -LiteralPath $root) {
    if ((Get-Item -LiteralPath $root).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Refusing to recursively remove a redirected installation directory.' }
    if ($KeepLogs) {
        $app = [IO.Path]::GetFullPath((Join-Path $root 'app'))
        if (!$app.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe app path.' }
        if ((Test-Path -LiteralPath $app) -and ((Get-Item -LiteralPath $app).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Refusing to remove a redirected app directory.' }
        if (Test-Path -LiteralPath $app) { Remove-Item -LiteralPath $app -Recurse -Force }
        $pause = Join-Path $root 'data\pause.txt'
        if (Test-Path -LiteralPath $pause) { Remove-Item -LiteralPath $pause }
    } else { Remove-Item -LiteralPath $root -Recurse -Force }
}
Write-Output 'Watchdog removed. Windscribe, its settings, connection, services, and firewall were not changed.'
