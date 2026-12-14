$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'src'
$stage = Join-Path $root 'build/network-recovery/regression'
[IO.Directory]::CreateDirectory($stage) | Out-Null
$utf8 = New-Object Text.UTF8Encoding($false)

# Exercise the production fence and teardown, substituting only native bindings.
# If a binding changes, compilation or the explicit allowlist stops this run.
$native = @('DnsFlushResolverCache', 'FwpmEngineClose0', 'FwpmEngineOpen0', 'FwpmFilterAdd0',
    'FwpmFilterDeleteByKey0', 'FwpmFilterGetByKey0', 'FwpmFreeMemory0',
    'FwpmGetAppIdFromFileName0', 'FwpmSubLayerAdd0', 'FwpmTransactionAbort0',
    'FwpmTransactionBegin0', 'FwpmTransactionCommit0')
$found = @()
$files = @(Get-ChildItem -LiteralPath $src -Filter '*.cs' | Where-Object { $_.Name -notin 'TunFence.cs','GlobalRouteLock.cs' } | ForEach-Object FullName)
$declaration = '(?m)^[ \t]*\[DllImport\("(?:fwpuclnt|dnsapi)\.dll"[^\]]*\)\] static extern \w+ (\w+)\([^\r\n]*\);[ \t]*\r?$'
foreach ($name in @('GlobalRouteLock.cs','TunFence.cs')) {
    $source = [IO.File]::ReadAllText((Join-Path $src $name))
    $found += @([regex]::Matches($source,$declaration) | ForEach-Object { $_.Groups[1].Value })
    $source = [regex]::Replace($source,$declaration,'')
    if ($source -match 'DllImport|static\s+extern') { throw "Unsubstituted native method in $name" }
    if ($name -eq 'GlobalRouteLock.cs') {
        $original = 'Global\CodexLink.TunOwner.232fc192'
        if ([regex]::Matches($source,[regex]::Escape($original)).Count -ne 1) { throw 'Unexpected owner event name' }
        $source = $source.Replace($original,('Local\CodexLink.Test.TunOwner.'+[Guid]::NewGuid().ToString('N')))
    }
    $output = Join-Path $stage $name
    [IO.File]::WriteAllText($output,$source,$utf8)
    $files += $output
}
if ((($found | Sort-Object) -join ',') -ne (($native | Sort-Object) -join ',')) { throw 'Native binding inventory differs from the test doubles' }

# This is a source-order check. The executable below separately tests actual
# production filter transactions and GlobalTun.Dispose with a managed WFP double.
$startup = [IO.File]::ReadAllText((Join-Path $src 'GlobalTun.cs'))
$cursor = $startup.IndexOf('static async Task<ITunSession> StartSession', [StringComparison]::Ordinal)
if ($cursor -lt 0) { throw 'StartSession missing' }
$closing = [regex]::Match($startup.Substring($cursor),'(?m)^        \}\r?$')
if (!$closing.Success) { throw 'StartSession boundary missing' }
$startup = $startup.Substring($cursor,$closing.Index+$closing.Length)
$cursor = 0
foreach ($entry in @(
    @{ Name='await verify('; Count=2 },
    @{ Name='instance.physicalGuard.BlockDirectTraffic()'; Count=1 },
    @{ Name='instance.WatchNetwork()'; Count=1 },
    @{ Name='ClashCore.StartConfigured('; Count=1 }
)) {
    if ([regex]::Matches($startup,[regex]::Escape($entry.Name)).Count -ne $entry.Count) {
        throw "Unexpected startup operation count: $($entry.Name)"
    }
}
foreach ($anchor in @('TunFence.AcquireGlobalOwner()', 'TunFence.RecoverLegacyUnderOwner()', 'PhysicalEgress(out outbound)', 'await verify(',
        'PhysicalEgress(out currentOutbound)', 'instance.physicalGuard.BlockDirectTraffic()', 'ClashCore.StartConfigured(',
        'if(!instance.Ready)', 'await verify(', 'instance.physicalGuard.AllowTunnel(', 'if(!instance.Ready)',
        'instance.WatchNetwork()',
        'return instance;', 'catch {instance.Dispose();throw;}')) {
    $index = $startup.IndexOf($anchor,$cursor,[StringComparison]::Ordinal)
    if ($index -lt 0) { throw "Missing or misordered startup operation: $anchor" }
    $cursor = $index + $anchor.Length
}
Write-Output 'PASS startup source order: legacy cleanup, preflight, dynamic block, routes, second verification, readiness, background recovery'
$fx = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$refs = @('System.Core','System.Xml','System.Xml.Linq','System.Security','System.Xaml','System.Drawing','System.Windows.Forms') |
    ForEach-Object { '/r:'+(Join-Path $fx "$_.dll") }
$refs += @('PresentationCore','PresentationFramework','WindowsBase','UIAutomationTypes','UIAutomationProvider') |
    ForEach-Object { '/r:'+(Join-Path $fx "WPF/$_.dll") }
$refs += @(& (Join-Path $root 'DependencyArgs.ps1') $root | Where-Object { $_ -like '/r:*' })
$exe = Join-Path $stage 'TunStartupRecoveryTests.exe'
$files += Join-Path $PSScriptRoot 'TunStartupRecoveryTests.cs'
& (Join-Path $fx 'csc.exe') /nologo /optimize+ /target:exe /platform:x64 /codepage:65001 '/main:CodexLink.TunRecoveryTests' "/out:$exe" @refs @files
if ($LASTEXITCODE -ne 0) { throw 'Failed to compile isolated fixture' }
& $exe
if ($LASTEXITCODE -ne 0) { throw 'Isolated recovery fixture failed' }
