# Build the Archive on Delete plugin. -Package also builds the release zip in dist\ (dll +
# meta.json + MIT LICENSE + licenses/GPL-3.0.txt, so distributed binaries carry their
# licensing: source MIT, compiled plugin GPL-3.0 per Jellyfin plugin-template guidance).
#
# Default: compiles against the official Jellyfin 12.4 NuGet packages - no local Jellyfin
# installation is needed. To build against a specific server's assemblies instead (e.g. a
# Jellyfin 13 install), pass -p:JfDir="<server dir>" (see README).
#
# Installing is opt-in: set JF_PLUGINS to a Jellyfin plugins folder to copy the built dll
# into <JF_PLUGINS>\ArchiveOnDelete_<version>\; without it the script only builds and
# prints the artifact path. DOTNET overrides the dotnet SDK executable.
param([switch]$Package)
$ErrorActionPreference = 'Stop'
$dotnet = if ($env:DOTNET) { $env:DOTNET } else { 'dotnet' }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$proj = Join-Path $PSScriptRoot 'ArchiveOnDelete.csproj'
& $dotnet build $proj -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw 'build failed' }
# B3: forward slashes - Join-Path literals with backslashes are NOT path separators on
# Ubuntu runners (the package job runs there), so the built dll would not be found.
$dll = Join-Path $PSScriptRoot 'bin/Release/net10.0/Jellyfin.Plugin.ArchiveOnDelete.dll'
if ($Package)
{
    $version = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($dll).FileVersion
    $dist = Join-Path $PSScriptRoot 'dist'
    New-Item -ItemType Directory -Force -Path $dist | Out-Null
    $zip = Join-Path $dist ('ArchiveOnDelete_' + $version + '.zip')
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $fs = [System.IO.File]::Open($zip, [System.IO.FileMode]::Create)
    $za = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create)
    $entries = @(
        @('Jellyfin.Plugin.ArchiveOnDelete.dll', $dll),
        @('meta.json', (Join-Path $PSScriptRoot 'meta.json')),
        @('LICENSE', (Join-Path $PSScriptRoot 'LICENSE')),
        @('licenses/GPL-3.0.txt', (Join-Path $PSScriptRoot 'licenses/GPL-3.0.txt'))
    )
    foreach ($e in $entries) { [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($za, $e[1], $e[0]) | Out-Null }
    $za.Dispose()
    $fs.Dispose()
    Write-Host "Packaged $zip"
}
if (-not $env:JF_PLUGINS)
{
    Write-Host "Built $dll - set JF_PLUGINS to install it into a Jellyfin plugins folder."
    exit 0
}
$version = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($dll).FileVersion
$dest = Join-Path $env:JF_PLUGINS ('ArchiveOnDelete_' + $version)
New-Item -ItemType Directory -Force -Path $dest | Out-Null
Copy-Item $dll $dest -Force
Write-Host "Installed to $dest - restart the Jellyfin service to load."
