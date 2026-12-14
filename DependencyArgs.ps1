# Compile-time references and single-file resources for the first-party GUI and full UI tests.
param([Parameter(Mandatory=$true)][string]$Root)
$vendor = Join-Path $Root 'vendor'
$yaml = Join-Path $vendor 'YamlDotNet.dll'
if ((Get-FileHash -LiteralPath $yaml -Algorithm SHA256).Hash -ne '9172F0758ED76963E0EDE3B5CA9A1FB5B82F64C7E7A92CB3A6DE39EFA933A668') { throw 'YamlDotNet digest mismatch.' }
"/r:$yaml"
"/resource:$yaml,YamlDotNet.dll"
"/resource:$vendor/mihomo-v1.19.15-LICENSE,Mihomo.LICENSE"
"/resource:$vendor/YamlDotNet-LICENSE,YamlDotNet.LICENSE"
'/r:System.IO.Compression.dll'
'/r:System.Web.Extensions.dll'
'/r:System.Runtime.Serialization.dll'
"/resource:$Root/src/Repair.xaml,Repair.xaml"
"/resource:$Root/src/维修指南.txt,RepairGuide.txt"
$web = Join-Path $vendor 'webview2'
foreach ($part in @{
    'Microsoft.Web.WebView2.Core.dll'='43319ABB99F77A74CC7E05C987E8E3DC9029BFD95BB2BBB9EEF61C4976998313'
    'Microsoft.Web.WebView2.Wpf.dll'='BACBC2252B260D20329B8BEDC09390E61DF21B7E8AEF3FC1411862D86DDBAE03'
    'WebView2Loader.dll'='37996D81F0F3A13E93549F74F722FCE25D70B00E93E4A470C34B75D7231BFD1D'
}.GetEnumerator()) {
    $path = Join-Path $web $part.Key
    if ((Get-FileHash -LiteralPath $path).Hash -ne $part.Value) { throw "WebView2 SDK digest mismatch ($($part.Key))." }
    if ($part.Key -ne 'WebView2Loader.dll') { "/r:$path" }
    "/resource:$path,$($part.Key)"
}
"/resource:$web/LICENSE.txt,WebView2.LICENSE"
"/resource:$Root/src/ProviderPortal.js,ProviderPortal.js"
"/resource:$Root/src/CodexLink.ico,CodexLink.ico"
"/resource:$Root/src/EdgeStart.html,EdgeStart.html"
