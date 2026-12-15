#Requires -Version 7
[CmdletBinding()]
param([Parameter(Mandatory)][string]$SignedPackageDirectory, [string]$Compiler, [string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$package = (Resolve-Path -LiteralPath $SignedPackageDirectory).Path
$metadata = Get-Content -LiteralPath "$package/build-info.json" -Raw | ConvertFrom-Json
# Stabilization R13: the installer is built for the trust path the package records, never a guessed one.
# lab: Lab drivers test-signed by build/Sign-Lab.ps1 (stabilization R12). production: Distribution drivers
# signed by Microsoft, assembled by build/Assemble-ProductionPackage.ps1.
if ($metadata.signing -ceq 'lab')
{
    & "$PSScriptRoot/Test-PackageLayout.ps1" -PackageDirectory $package -Variant Lab
    if (-not $metadata.driverSigned -or -not $metadata.labWriteCache)
    {
        throw 'Installer requires an explicitly test-signed write-cache package.'
    }
}
elseif ($metadata.signing -ceq 'production')
{
    & "$PSScriptRoot/Test-PackageLayout.ps1" -PackageDirectory $package -Variant Distribution
    if (-not $metadata.driverSigned)
    {
        throw 'A production installer requires the signed drivers.'
    }
}
else
{
    throw "Installer requires a lab or production signed package; build-info.json records signing '$($metadata.signing)'."
}
if (-not $Compiler)
{
    $Compiler = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
}
if (-not (Test-Path -LiteralPath $Compiler))
{
    throw 'Install Inno Setup 6 or specify -Compiler.'
}
$arguments = @("/DPackageDir=$package", "/DBuildVersion=$($metadata.version)", "/DSigningMode=$($metadata.signing)")
if ($OutputDirectory)
{
    $arguments += "/O$OutputDirectory"
}
& $Compiler @arguments "$root/packaging/QueueCache.iss"
if ($LASTEXITCODE)
{
    throw "Installer compiler failed: $LASTEXITCODE"
}
