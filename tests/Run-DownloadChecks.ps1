param([switch]$Edge,[switch]$CompileOnly)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$lab = Join-Path $root 'build\downloads'
$null = New-Item -ItemType Directory -Path $lab -Force
$fx = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$src = Join-Path $root 'src'
$tests = Join-Path $lab 'DownloadChecks.exe'
$refs = @('System.Core','System.Xml','System.Xml.Linq','System.Security','System.Xaml','System.Drawing','System.Windows.Forms') | ForEach-Object { '/r:' + (Join-Path $fx "$_.dll") }
$refs += @('PresentationCore','PresentationFramework','WindowsBase','UIAutomationTypes','UIAutomationProvider','UIAutomationClient') | ForEach-Object { '/r:' + (Join-Path $fx "WPF/$_.dll") }
$refs += & (Join-Path $root "DependencyArgs.ps1") $root
$refs += "/resource:$src/OpticalLink.jpg,OpticalLink.jpg"
$files = @(Get-ChildItem -LiteralPath $src -Filter '*.cs' -File | ForEach-Object FullName)
& (Join-Path $fx 'csc.exe') /nologo /codepage:65001 /platform:x64 /main:DownloadChecks "/out:$tests" "/resource:$src/Shell.xaml,Shell.xaml" "/win32icon:$src/CodexLink.ico" @refs @files (Join-Path $PSScriptRoot 'DownloadChecks.cs') (Join-Path $PSScriptRoot 'DownloadVisualChecks.cs')
if($LASTEXITCODE){throw "Download test compilation failed"}
if($CompileOnly){return}
$run = Join-Path $lab ('isolated-'+[Guid]::NewGuid().ToString('N'))
Write-Output $run
& $tests $run
if($LASTEXITCODE){throw "Download checks failed"}

if($Edge) {
    $candidate=Join-Path $root 'build\CodexLink.exe'
    if(-not (Test-Path -LiteralPath $candidate -PathType Leaf)){throw 'Run Build.ps1 first.'}
    $edgeTests=Join-Path $lab 'ReleaseTest.exe'
    & (Join-Path $fx 'csc.exe') /nologo /codepage:65001 /platform:x64 "/out:$edgeTests" (Join-Path $PSScriptRoot 'DownloadEdgeChecks.cs')
    if($LASTEXITCODE){throw 'Edge test compilation failed'}
    & $edgeTests (Join-Path $run 'edge') default 1
    if($LASTEXITCODE){throw 'Local Edge checks failed'}
}
