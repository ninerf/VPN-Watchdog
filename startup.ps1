param([switch]$Remove, [string]$ExePath = (Join-Path $env:LOCALAPPDATA 'VpnWatchdog\app\VpnWatchdog.exe'))
$ErrorActionPreference = 'Stop'
$startupDir = [Environment]::GetFolderPath('Startup')
$shortcut = Join-Path $startupDir 'VPN Watchdog.lnk'
$legacyShortcut = Join-Path $startupDir 'Vpn Watchdog.lnk'
if ($Remove) {
    if (Test-Path -LiteralPath $shortcut) { Remove-Item -LiteralPath $shortcut }
    if (Test-Path -LiteralPath $legacyShortcut) { Remove-Item -LiteralPath $legacyShortcut }
    Write-Output 'Watchdog startup shortcut removed.'
    return
}
if (!(Test-Path -LiteralPath $ExePath)) { throw 'Install the watchdog first.' }
if (Test-Path -LiteralPath $legacyShortcut) { Remove-Item -LiteralPath $legacyShortcut }
$wsh = New-Object -ComObject WScript.Shell
$link = $wsh.CreateShortcut($shortcut)
$link.TargetPath = [IO.Path]::GetFullPath($ExePath)
$link.WorkingDirectory = Split-Path $ExePath
$link.Description = 'Keep Hiddify/Windscribe always on and stop Claude tasks if VPN is down.'
$link.WindowStyle = 7
$link.Save()
Write-Output 'Watchdog starts at this user''s next Windows sign-in.'
