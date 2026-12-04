[CmdletBinding()]
param([string]$SigningCertificateThumbprint)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$widgetProject = Join-Path $PSScriptRoot 'BatteryMonitor.Widget.csproj'
$output = Join-Path $repository 'artifacts\windows-widget'
$layout = Join-Path $output 'Layout'
$widget = Join-Path $layout 'Widget'
$public = Join-Path $layout 'Public'
$package = Join-Path $output 'BatteryMonitor-Widget-x64.msix'

& dotnet publish $widgetProject -c Release --self-contained false -p:DebugType=none -o $widget
if ($LASTEXITCODE -ne 0) { throw 'Widget provider publish failed.' }
$sdk = (& dotnet msbuild $widgetProject -nologo -getProperty:PkgMicrosoft_Windows_SDK_BuildTools | Select-Object -Last 1).Trim()
if ($LASTEXITCODE -ne 0 -or -not $sdk) { throw 'Windows SDK Build Tools not found.' }
$tools = Join-Path $sdk 'bin\10.0.28000.0\x64'
New-Item -ItemType Directory -Force -Path $public | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'AppxManifest.xml') -Destination $layout
& (Join-Path $PSScriptRoot 'New-PackageAssets.ps1') -OutputDirectory $public
& (Join-Path $tools 'makeappx.exe') pack /o /d $layout /p $package
if ($LASTEXITCODE -ne 0) { throw 'MSIX packaging failed.' }
if ($SigningCertificateThumbprint) {
    & (Join-Path $tools 'signtool.exe') sign /fd SHA256 /sha1 $SigningCertificateThumbprint $package
    if ($LASTEXITCODE -ne 0) { throw 'MSIX signing failed.' }
}
Write-Output $package
