#Requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    # Stabilization R12: the variant this package must be (build-info.json and every driver's version resource).
    # Lab signing and the lab installer pass Lab, production assembly and its installer Distribution. Without it,
    # a package that has build-info.json must still be one variant.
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
    # Stabilization R13: the trust path the package records, matching its drivers. Unsigned (build/Build.ps1)
    # and lab-signed (build/Sign-Lab.ps1) packages hold Lab drivers; a production package
    # (build/Assemble-ProductionPackage.ps1) holds Distribution drivers signed by Microsoft, each with its symbols,
    # INF and catalog, and nothing else beside them.
    $signing = @{ unsigned = 'Lab'; lab = 'Lab'; production = 'Distribution' }
    if ($metadata.signing -cnotin @($signing.Keys) -or $signing[$metadata.signing] -cne $metadata.variant)
    {
        throw "Package signing '$($metadata.signing)' is unknown or does not match its $($metadata.variant) drivers."
    }
    if ($metadata.signing -ceq 'production')
    {
        foreach ($folder in @(@('driver', 'qcachelab'), @('ramdisk', 'qcramdisk')))
        {
            $expected = @('cat', 'inf', 'pdb', 'sys' | ForEach-Object { "$($folder[1]).$_" })
            $present = @(Get-ChildItem -LiteralPath (Join-Path $package $folder[0]) -Force -ErrorAction SilentlyContinue |
                    ForEach-Object { if ($_.PSIsContainer) { "$($_.Name)/" } else { $_.Name } } | Sort-Object)
            if (($present -join ',') -ine ($expected -join ','))
            {
                throw "A production package's $($folder[0]) folder must hold exactly $($expected -join ', '); it holds $($present -join ', ')."
            }
        }
    }
    if ($drivers.Count)
    {
        & "$PSScriptRoot/Test-DriverVariant.ps1" -Driver $drivers -Variant $metadata.variant
    }
    # Stabilization R3/R3a: the Lab power device (verify --suite device-power) ships in Lab packages only.
    if (Test-Path -LiteralPath (Join-Path $package 'powerlab'))
    {
        if ($metadata.variant -cne 'Lab')
        {
            throw "Only a Lab package may hold the Lab power device; this one is $($metadata.variant)."
        }
        & "$PSScriptRoot/Test-DriverVariant.ps1" -Driver (Join-Path $package 'powerlab/qcpowerlab.sys') -Variant Lab
    }
    # Stabilization R13 (notices from R15): the license notices travel with the package, byte for byte as
    # this source tree has them, with no license file the tree does not have.
    $root = Split-Path $PSScriptRoot -Parent
    $licenses = @(Get-ChildItem -LiteralPath (Join-Path $root 'LICENSES') -File -Recurse |
            ForEach-Object { 'LICENSES/' + $_.FullName.Substring((Join-Path $root 'LICENSES').Length + 1).Replace('\', '/') } | Sort-Object)
    $packagedLicenses = @(Get-ChildItem -LiteralPath (Join-Path $package 'LICENSES') -File -Recurse -Force -ErrorAction SilentlyContinue |
            ForEach-Object { 'LICENSES/' + $_.FullName.Substring((Join-Path $package 'LICENSES').Length + 1).Replace('\', '/') } | Sort-Object)
    if (($packagedLicenses -join ',') -cne ($licenses -join ','))
    {
        throw "Packaged LICENSES differ from the source: expected $($licenses -join ', '); found $($packagedLicenses -join ', ')."
    }
    foreach ($notice in @('LICENSE', 'THIRD_PARTY_NOTICES.md', 'docs/LICENSING_REVIEW.md') + $licenses)
    {
        $packaged = Join-Path $package $notice
        if (-not (Test-Path -LiteralPath $packaged -PathType Leaf))
        {
            throw "Missing license notice: $notice"
        }
        if ((Get-FileHash -LiteralPath $packaged -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath (Join-Path $root $notice) -Algorithm SHA256).Hash)
        {
            throw "Packaged license notice differs from the source: $notice"
        }
    }
}
Write-Host 'Package layout verified: shared developer library; no standalone test applications.'
