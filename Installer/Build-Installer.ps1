param([string]$ReleaseDirectory)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$app = Join-Path $root 'BatteryMonitor.csproj'
$installer = Join-Path $PSScriptRoot 'BatteryMonitor.Installer.wixproj'
$release = if ($ReleaseDirectory) { [IO.Path]::GetFullPath($ReleaseDirectory) }
else { Join-Path $root 'artifacts\release' }
$portable = Join-Path $release 'Portable'
$payload = Join-Path $root 'artifacts\installer-payload'
$msiOutput = Join-Path $root 'artifacts\installer-output'
$version = ([xml](Get-Content -Raw -LiteralPath $app)).Project.PropertyGroup.Version
$sha = [Security.Cryptography.SHA256]::Create()
try { $identityHash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes("BatteryMonitor MSI x64 $version")) }
finally { $sha.Dispose() }
$productCode = [Guid]::new([byte[]]$identityHash[0..15]).ToString()

& dotnet publish $app -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o $portable
if ($LASTEXITCODE -ne 0) { throw 'Portable build failed.' }

& dotnet publish $app -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o $payload
if ($LASTEXITCODE -ne 0) { throw 'Installer payload build failed.' }

$assets = Get-Content -Raw -LiteralPath (Join-Path $root 'obj\project.assets.json') | ConvertFrom-Json
$packages = $assets.packageFolders.PSObject.Properties.Name
$framework = $assets.project.frameworks.PSObject.Properties.Value
$notices = foreach ($runtime in @('Microsoft.NETCore.App.Runtime.win-x64', 'Microsoft.WindowsDesktop.App.Runtime.win-x64')) {
    $download = $framework.downloadDependencies | Where-Object name -eq $runtime
    if (-not $download) { throw "Runtime package not found in restore assets: $runtime" }
    $runtimeVersion = ($download.version.Trim('[',']') -split ',')[0].Trim()
    $folder = $packages | ForEach-Object { Join-Path $_ "$($runtime.ToLowerInvariant())\$runtimeVersion" } |
        Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $folder) { throw "Runtime license directory not found: $runtime" }
    $license = Get-ChildItem -LiteralPath $folder -File | Where-Object Name -Match '^LICENSE(\.TXT)?$' | Select-Object -First 1
    if (-not $license) { throw "Runtime license not found: $runtime" }
    "$runtime $runtimeVersion"
    Get-Content -Raw -LiteralPath $license.FullName
    $thirdParty = Join-Path $folder 'THIRD-PARTY-NOTICES.TXT'
    if (Test-Path -LiteralPath $thirdParty) { Get-Content -Raw -LiteralPath $thirdParty }
}
$notices | Set-Content -LiteralPath (Join-Path $payload 'DotNet-Notices.txt') -Encoding UTF8

& dotnet build $installer -c Release -o $msiOutput "-p:PayloadDir=$payload" "-p:ProductVersion=$version" "-p:ProductCode=$productCode"
if ($LASTEXITCODE -ne 0) { throw 'MSI build failed.' }

$msi = Get-Item -LiteralPath (Join-Path $msiOutput 'BatteryMonitor-x64.msi')
Copy-Item -LiteralPath $msi.FullName -Destination $release -Force
Write-Output (Join-Path $release $msi.Name)

$portableArchive = Join-Path $release 'BatteryMonitor-portable-x64.zip'
$archiveTemporary = Join-Path $release ('battery-monitor-' + [Guid]::NewGuid().ToString('N') + '.zip')
try {
    $portableFiles = @('BatteryMonitor.exe', 'HidSharp-LICENSE.txt', 'THIRD-PARTY-NOTICES.txt') |
        ForEach-Object { Join-Path $portable $_ }
    Compress-Archive -LiteralPath $portableFiles -DestinationPath $archiveTemporary -CompressionLevel Optimal
    Move-Item -LiteralPath $archiveTemporary -Destination $portableArchive -Force
}
finally {
    if (Test-Path -LiteralPath $archiveTemporary) { Remove-Item -LiteralPath $archiveTemporary -Force }
}
Write-Output $portableArchive

$downloadExe = Join-Path $release 'BatteryMonitor.exe'
Copy-Item -LiteralPath (Join-Path $portable 'BatteryMonitor.exe') -Destination $downloadExe -Force
Write-Output $downloadExe
