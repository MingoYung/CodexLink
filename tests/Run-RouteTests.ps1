param([string]$BuildDirectory = (Join-Path $PSScriptRoot '../build'))
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$null = New-Item -ItemType Directory -Force -Path $BuildDirectory
$exe = Join-Path (Resolve-Path -LiteralPath $BuildDirectory).Path 'RouteChecks.exe'
& $csc /nologo /codepage:65001 /define:ROUTE_TESTS "/out:$exe" (Join-Path $PSScriptRoot '../src/Route.cs') (Join-Path $PSScriptRoot 'RouteChecks.cs')
if ($LASTEXITCODE) { throw 'Route regression build failed.' }
& $exe
if ($LASTEXITCODE) { throw 'Route regression failed.' }
