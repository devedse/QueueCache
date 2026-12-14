#Requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][version]$Version,
    [Parameter(Mandatory)][ValidateSet('Debug', 'Release')][string]$Configuration
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$wdk = "$root/.packages/Microsoft.Windows.WDK.x64.10.0.28000.3231/c"
$kit = '10.0.28000.0'
$targets = '10_GE_X64,10_25H2_X64'
$date = [DateTime]::UtcNow.ToString('MM/dd/yyyy', [cultureinfo]::InvariantCulture)
$work = Join-Path $root "artifacts/driver-packages/$([guid]::NewGuid().ToString('N'))"
$drivers = @{ qcachelab = 'driver'; qcramdisk = 'ramdisk' }

# Build a separate, unsigned tree. In particular, never put the primitive
# filter INF or a pre-signing catalog into the lab installer.
foreach ($name in $drivers.Keys)
{
    $source = Join-Path $PackageDirectory $drivers[$name]
    $folder = Join-Path $work $name
    New-Item -ItemType Directory -Path $folder -Force | Out-Null
    Copy-Item "$source/$name.sys", "$source/$name.pdb" $folder
    $binary = Get-Item "$folder/$name.sys"
    if ($binary.VersionInfo.FileVersion -ne $Version.ToString() -or
        $binary.VersionInfo.ProductVersion -ne $Version.ToString())
    {
        throw "$name driver version resource does not match package version $Version."
    }
    & "$PSScriptRoot/Test-DriverSymbols.ps1" -Driver $binary.FullName -Symbols "$folder/$name.pdb"

    $template = if ($name -eq 'qcachelab') { 'qcache' } else { 'ramdisk' }
    $inf = Join-Path $folder "$name.inf"
    Copy-Item "$root/driver/$template/$name.inf" $inf
    Write-Host "StampInf: $name $date $Version"
    & "$wdk/bin/$kit/x64/stampinf.exe" -f $inf -d $date -v $Version.ToString()
    if ($LASTEXITCODE) { throw "StampInf failed for $name ($LASTEXITCODE)" }
    $stamped = Select-String -LiteralPath $inf -Pattern '^\s*DriverVer\s*=\s*(.+?)\s*$'
    if (@($stamped).Count -ne 1 -or ($stamped.Matches[0].Groups[1].Value -replace '\s', '') -ne "$date,$Version")
    {
        throw "Unexpected DriverVer in $inf"
    }
    Write-Host "InfVerif /h: $name"
    & "$wdk/tools/$kit/x64/infverif.exe" /h /v $inf
    if ($LASTEXITCODE) { throw "InfVerif failed for $name ($LASTEXITCODE)" }
    Write-Host "Inf2Cat: $name $targets"
    & "$wdk/bin/$kit/x86/Inf2Cat.exe" "/driver:$folder" "/os:$targets"
    if ($LASTEXITCODE -or (Get-Item "$folder/$name.cat").Length -eq 0)
    {
        throw "Inf2Cat failed for $name ($LASTEXITCODE)"
    }
}

# The lab signs the RAM disk SYS and regenerates its CAT over the signed file.
Copy-Item "$work/qcramdisk/qcramdisk.inf" "$PackageDirectory/ramdisk"
if ($Configuration -eq 'Release')
{
    Push-Location $work
    try
    {
        & makecab.exe /F "$PSScriptRoot/Drivers.ddf"
        if ($LASTEXITCODE) { throw "MakeCab failed ($LASTEXITCODE)" }
        $cab = "QueueCache-$Version-x64-attestation-unsigned.cab"
        Move-Item 'output/Drivers.cab' $cab
        Write-Host "Unsigned attestation CAB for external signing: $work/$cab"
    }
    finally
    {
        Pop-Location
    }
}
