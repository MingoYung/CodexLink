param([string]$BuildDirectory = (Join-Path $PSScriptRoot '../build'))
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$null = New-Item -ItemType Directory -Force -Path $BuildDirectory
$files = @('Relay', 'Session', 'SocketOwner', 'Route', 'RoutedSession') | ForEach-Object { Join-Path $PSScriptRoot "../src/$_.cs" }
$tests = Join-Path $BuildDirectory 'RelayTests.exe'
& $csc /nologo /codepage:65001 "/out:$tests" $files (Join-Path $PSScriptRoot 'RelayTests.cs')
if ($LASTEXITCODE) { throw 'Relay regression build failed.' }
& $tests $BuildDirectory
if ($LASTEXITCODE) { throw 'Relay regression failed.' }
