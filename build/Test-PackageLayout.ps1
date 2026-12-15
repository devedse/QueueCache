#Requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    # Stabilization R12: the variant this package must be (build-info.json and every driver's version resource).
    # Signing and the installer pass Lab. Without it, a package that has build-info.json must still be one variant.
    [ValidateSet('Lab', 'Distribution')][string]$Variant
)
$ErrorActionPreference = 'Stop'
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
foreach ($folder in @('tests', 'write-tests', 'file-tests', 'lab'))
{
    if (Test-Path -LiteralPath (Join-Path $package $folder))
    {
        throw "Obsolete installed folder: $folder"
    }
}
foreach ($file in @('controller/qcache.exe', 'controller/QueueCache.Developer.dll', 'desktop/QueueCache.Desktop.exe'))
{
    if (-not (Test-Path -LiteralPath (Join-Path $package $file)))
    {
        throw "Missing packaged application component: $file"
    }
}
if (@(Get-ChildItem -LiteralPath $package -Filter 'qcache-*-tests.exe' -Recurse).Count)
{
    throw 'Standalone test executable leaked into package.'
}
# The early check in build/Build.ps1 runs before build-info.json exists; every later one has it.
$metadataPath = Join-Path $package 'build-info.json'
if ($Variant -or (Test-Path -LiteralPath $metadataPath))
{
    if (-not (Test-Path -LiteralPath $metadataPath))
    {
        throw 'Package has no build-info.json, so its variant is unspecified.'
    }
    $metadata = Get-Content -LiteralPath $metadataPath -Raw | ConvertFrom-Json
    if ($metadata.variant -cnotin @('Lab', 'Distribution'))
    {
        throw "Package variant is unspecified or unknown: '$($metadata.variant)'."
    }
    if ($Variant -and $metadata.variant -cne $Variant)
    {
        throw "Expected a $Variant package; build-info.json records $($metadata.variant)."
    }
    $drivers = @('driver/qcachelab.sys', 'ramdisk/qcramdisk.sys' | ForEach-Object { Join-Path $package $_ } |
            Where-Object { Test-Path -LiteralPath $_ })
    if ($metadata.driverIncluded -and $drivers.Count -ne 2)
    {
        throw 'Package records its drivers but does not contain both.'
    }
    if ($drivers.Count)
    {
        & "$PSScriptRoot/Test-DriverVariant.ps1" -Driver $drivers -Variant $metadata.variant
    }
}
Write-Host 'Package layout verified: shared developer library; no standalone test applications.'
