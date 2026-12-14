#Requires -Version 7.2
[CmdletBinding()]
param([string] $PackageDirectory = (Join-Path $PSScriptRoot 'build/packages'), [switch] $Offline)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$cache = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($PackageDirectory)).FullName

function Restore-CodexLinkPackage {
    param([string] $Id, [string] $Version, [string] $Digest, [hashtable] $Entries)
    $name = "$Id.$Version.nupkg"
    $package = Join-Path $cache $name
    if (-not (Test-Path -LiteralPath $package -PathType Leaf)) {
        if ($Offline) { throw "Offline package not found: $name" }
        $temp = Join-Path $cache ([Guid]::NewGuid().ToString('N') + '.tmp')
        try {
            Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/$Id/$Version/$name" -OutFile $temp -TimeoutSec 180
            if ((Get-FileHash -LiteralPath $temp).Hash -ne $Digest) { throw "Unexpected SHA-256 for $name" }
            [IO.File]::Move($temp, $package)
        } finally {
            if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
        }
    }
    if ((Get-FileHash -LiteralPath $package).Hash -ne $Digest) { throw "Cached package failed SHA-256 check: $name" }
    $archive = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        foreach ($path in $Entries.Keys) {
            $entry = $archive.GetEntry($path)
            if ($null -eq $entry) { throw "Missing $path in $name" }
            $target = Join-Path $PSScriptRoot $Entries[$path]
            $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
        }
    } finally { $archive.Dispose() }
    Write-Output "Verified $name"
}

Restore-CodexLinkPackage 'yamldotnet' '16.3.0' 'e068bcc1243c46c8bfdfe2f27a026bfff03cde7c67d9f37c2cdd70bd24a9dfd4' @{
    'lib/net47/YamlDotNet.dll' = 'vendor/YamlDotNet.dll'
}
Restore-CodexLinkPackage 'microsoft.web.webview2' '1.0.4370.26' '1c0dacac84b70109b3fd42f90c53a0ba942abc3a87590d7a4e0ccd86e4a06cf4' @{
    'lib/net462/Microsoft.Web.WebView2.Core.dll' = 'vendor/webview2/Microsoft.Web.WebView2.Core.dll'
    'lib/net462/Microsoft.Web.WebView2.Wpf.dll' = 'vendor/webview2/Microsoft.Web.WebView2.Wpf.dll'
    'runtimes/win-x64/native/WebView2Loader.dll' = 'vendor/webview2/WebView2Loader.dll'
}
$null = & (Join-Path $PSScriptRoot 'DependencyArgs.ps1') $PSScriptRoot
Write-Output 'All build dependencies verified.'
