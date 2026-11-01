param([switch]$RunTests)
$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler)) { $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (!(Test-Path -LiteralPath $compiler)) { throw '.NET Framework 4.8 compiler not found.' }
$binary = Join-Path $PSScriptRoot 'app'
New-Item -ItemType Directory -Path $binary -Force | Out-Null
$sources = Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'source') -Filter '*.cs' | ForEach-Object FullName
& $compiler /nologo /target:winexe /platform:anycpu /optimize+ /debug- ("/out:" + (Join-Path $binary 'WindscribeWatchdog.exe')) ("/win32manifest:" + (Join-Path $PSScriptRoot 'source\app.manifest')) /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.ServiceProcess.dll $sources
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
if ($RunTests) {
    $test = Join-Path $binary 'PolicyTests.exe'
    & $compiler /nologo /target:exe /optimize+ ("/out:" + $test) ("/reference:" + (Join-Path $binary 'WindscribeWatchdog.exe')) (Join-Path $PSScriptRoot 'tests\PolicyTests.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Test build failed' }
    & $test
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
}
Write-Output 'Build complete: app\WindscribeWatchdog.exe'
