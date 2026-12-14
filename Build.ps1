param([string] $Destination)
$ErrorActionPreference = 'Stop'
$src = Join-Path $PSScriptRoot 'src'
if (-not $Destination) { $Destination = Join-Path $PSScriptRoot 'build/CodexLink.exe' }
$Destination = [IO.Path]::GetFullPath($Destination)
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Destination)) | Out-Null
$fx = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$wpf = Join-Path $fx 'WPF'
$scopedCli = Join-Path ([IO.Path]::GetDirectoryName($Destination)) ('.scoped-cli-' + [Guid]::NewGuid().ToString('N') + '.exe')
$foldWorker = Join-Path ([IO.Path]::GetDirectoryName($Destination)) ('.fold-direct-' + [Guid]::NewGuid().ToString('N') + '.exe')
$refs = @("System.Core","System.Xml","System.Xml.Linq","System.Security","System.Xaml","System.Drawing","System.Windows.Forms") | ForEach-Object { "/r:" + (Join-Path $fx "$_.dll") }
$refs += @("PresentationCore","PresentationFramework","WindowsBase","UIAutomationTypes","UIAutomationProvider") | ForEach-Object { "/r:" + (Join-Path $wpf "$_.dll") }
$refs += & (Join-Path $PSScriptRoot "DependencyArgs.ps1") $PSScriptRoot
$sources = Get-ChildItem -LiteralPath $src -Filter '*.cs'
$files = @($sources.FullName)
$refs += "/resource:$PSScriptRoot/LICENSE,CodexLink.LICENSE"
$refs += "/resource:$PSScriptRoot/NOTICE,CodexLink.NOTICE"
$refs += "/resource:$src/OpticalLink.jpg,OpticalLink.jpg"
$refs += "/resource:$src/AntigravityLanguage.js,AntigravityLanguage.js"
$refs += "/resource:$src/AntigravityLanguage.json,AntigravityLanguage.json"
$refs += "/resource:$PSScriptRoot/vendor/AntigravityLanguage.LICENSE,AntigravityLanguage.LICENSE"
try {
    $workerFiles = @('FoldDeskMemory.cs','FoldDeskRoute.cs','FoldDeskSignalBroker.cs','FoldDeskSignalDns.cs','FoldDeskSignalSocket.cs','TunFence.cs','GlobalRouteLock.cs','Session.cs') | ForEach-Object {Join-Path $src $_}
    & (Join-Path $fx 'csc.exe') /nologo /optimize+ /target:winexe /platform:x64 /codepage:65001 /r:System.Runtime.Serialization.dll "/out:$foldWorker" (Join-Path $PSScriptRoot 'tools/FoldDeskDirect.cs') @workerFiles
    if ($LASTEXITCODE -ne 0) { throw "Fold Desk login component build failed ($LASTEXITCODE)." }
    $refs += "/resource:$foldWorker,FoldDeskDirect.exe"
    & (Join-Path $fx 'csc.exe') /nologo /optimize+ /target:exe /platform:x64 /codepage:65001 "/out:$scopedCli" (Join-Path $PSScriptRoot 'tools/ScopedCli.cs')
    if ($LASTEXITCODE -ne 0) { throw "Scoped CLI component build failed ($LASTEXITCODE)." }
    & (Join-Path $fx 'csc.exe') /nologo /optimize+ /target:winexe /platform:x64 /codepage:65001 "/out:$Destination" "/win32manifest:$src/app.manifest" "/win32icon:$src/CodexLink.ico" "/resource:$src/Shell.xaml,Shell.xaml" "/resource:$scopedCli,CodexLink.Cli.exe" @refs @files
    if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)." }
}
finally {
    if (Test-Path -LiteralPath $foldWorker) { [IO.File]::Delete($foldWorker) }
    if (Test-Path -LiteralPath $scopedCli) { [IO.File]::Delete($scopedCli) }
}
Get-Item -LiteralPath $Destination | Select-Object FullName,Length
