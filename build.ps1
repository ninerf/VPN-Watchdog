param([switch]$RunTests)
$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler)) { throw '.NET Framework 4.8 x64 compiler not found.' }
$binary = Join-Path $PSScriptRoot 'app'
New-Item -ItemType Directory -Path $binary -Force | Out-Null
$sources = Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'source') -Filter '*.cs' | ForEach-Object FullName
$outExe = Join-Path $binary 'VpnWatchdog.exe'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /debug- /warnaserror ("/out:" + $outExe) ("/win32manifest:" + (Join-Path $PSScriptRoot 'source\app.manifest')) /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.ServiceProcess.dll /reference:System.Web.Extensions.dll /reference:System.Net.Http.dll $sources
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
if ($RunTests) {
    $dummy = Join-Path $binary 'DummyClaudeTarget.exe'
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /warnaserror ("/out:" + $dummy) (Join-Path $PSScriptRoot 'tests\DummyClaudeTarget.cs')
    if ($LASTEXITCODE -ne 0) { throw 'DummyClaudeTarget build failed' }

    $test = Join-Path $binary 'VpnWatchdogTests.exe'
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /warnaserror ("/out:" + $test) ("/reference:" + $outExe) (Join-Path $PSScriptRoot 'tests\PolicyTests.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Test build failed' }
    & $test
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
}
Write-Output 'Build complete: app\VpnWatchdog.exe'
