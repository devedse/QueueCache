#Requires -Version 7
# Exercise both projects' MSBuild settings without a WDK and run real package checks on
# synthetic inputs. Runs on Linux too. Never compiles, signs or installs a driver.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
function Read-Text([string]$Path)
{
    return (Get-Content -LiteralPath (Join-Path $root $Path) -Raw) -replace "`r`n", "`n"
}
function Assert-Rejected([scriptblock]$Action, [string]$Pattern, [string]$Label)
{
    try
    {
        & $Action | Out-Null
    }
    catch
    {
        if ($_.Exception.Message -notlike $Pattern)
        {
            throw "$Label failed for another reason: $($_.Exception.Message)"
        }
        return
    }
    throw "$Label was accepted."
}

function Test-ProjectVariant([string]$Project, [string]$Configuration, [string]$Variant, [string]$Controls, [string]$ErrorPattern)
{
    # Empty VC imports leave the project's own properties, item definitions and validation target intact.
    $arguments = @('msbuild', (Join-Path $root $Project), '-nologo', "-p:VCTargetsPath=$scratch",
        "-p:Configuration=$Configuration", '-t:PrepareForBuild', '-getProperty:QueueCacheVariant', '-getItem:ClCompile,ResourceCompile')
    if ($Variant) { $arguments += "-p:QueueCacheVariant=$Variant" }
    if ($Controls) { $arguments += "-p:QueueCacheLabControls=$Controls" }
    $PSNativeCommandUseErrorActionPreference = $false
    $result = & dotnet @arguments 2>&1 | Out-String
    if ($ErrorPattern)
    {
        if (!$LASTEXITCODE -or $result -notlike $ErrorPattern)
        {
            throw "$Project should reject $Variant/$Controls in $Configuration. $result"
        }
        return
    }
    if ($LASTEXITCODE) { throw "$Project failed for $Variant/$Controls in $Configuration. $result" }
    $evaluation = $result | ConvertFrom-Json
    if (!$Variant) { $Variant = 'Lab' }
    if ($evaluation.Properties.QueueCacheVariant -cne $Variant) { throw "$Project did not select $Variant." }
    $items = $evaluation.Items
    $expected = if ($Variant -ceq 'Distribution') { '0' } else { '1' }
    if ('buildvariant' -cnotin $items.ClCompile.Filename -or
        !$items.ResourceCompile -or @($items.ClCompile | Where-Object TreatWarningAsError -ne 'true').Count)
    {
        throw "$Project must compile the capability marker and version resource with C++ warnings as errors."
    }
    foreach ($item in $items.ClCompile + $items.ResourceCompile)
    {
        $flags = @($item.PreprocessorDefinitions.Split(';') -clike 'QCACHE_LAB_CONTROLS*')
        if ($flags.Count -ne 1 -or $flags[0] -cne "QCACHE_LAB_CONTROLS=$expected")
        {
            throw "$Project $($item.Identity) has incorrect Lab controls for '$Variant' in $Configuration."
        }
    }
}

# Use a copy of a local PE as a fixture. Replace one section and stand in only
# for the Windows version API. The package check reads the real section bytes.
function Test-CapabilityMarker
{
    $path = Join-Path $scratch 'fixture.sys'
    $bytes = [IO.File]::ReadAllBytes([System.Reflection.PortableExecutable.PEReader].Assembly.Location)
    $pe = [System.Reflection.PortableExecutable.PEReader]::new([IO.MemoryStream]::new($bytes))
    try
    {
        $header = $pe.PEHeaders.PEHeaderStartOffset + $pe.PEHeaders.CoffHeader.SizeOfOptionalHeader
        $data = $pe.PEHeaders.SectionHeaders[0].PointerToRawData
    }
    finally { $pe.Dispose() }
    function Get-Item([string]$LiteralPath)
    {
        return @{ FullName = $LiteralPath; VersionInfo = @{ Comments = "QueueCache variant $fixtureVariant" } }
    }
    $check = "$PSScriptRoot/Test-DriverVariant.ps1"
    $fixtureVariant = 'Distribution'
    [IO.File]::WriteAllBytes($path, $bytes)
    Assert-Rejected { & $check -Driver $path -Variant $fixtureVariant } '*must have one .qcbuild*' 'Missing capability marker'
    [Text.Encoding]::ASCII.GetBytes('.qcbuild').CopyTo($bytes, $header)
    [BitConverter]::GetBytes([int]4).CopyTo($bytes, $header + 8)
    [Text.Encoding]::ASCII.GetBytes('QCV').CopyTo($bytes, $data)
    foreach ($fixtureVariant in 'Lab', 'Distribution')
    {
        $bytes[$data + 3] = [byte]($fixtureVariant -ceq 'Lab')
        [IO.File]::WriteAllBytes($path, $bytes)
        & $check -Driver $path -Variant $fixtureVariant
        $bytes[$data + 3] = 1 - $bytes[$data + 3]
        [IO.File]::WriteAllBytes($path, $bytes)
        Assert-Rejected { & $check -Driver $path -Variant $fixtureVariant } '*capability marker disagrees*' "Contradictory $fixtureVariant comment"
    }
    $bytes[$data + 3] = 2
    [IO.File]::WriteAllBytes($path, $bytes)
    Assert-Rejected { & $check -Driver $path -Variant Distribution } '*capability marker disagrees*' 'Invalid capability bit'
}

if ((Read-Text 'driver/qcache/qcache.rc') -notmatch '(?m)^\s+VALUE "Comments", QCACHE_VARIANT_COMMENT$' -or
    (Read-Text 'driver/shared/buildvariant.h') -notmatch '#error QCACHE_LAB_CONTROLS must be' -or
    (Read-Text 'driver/shared/buildvariant.cpp') -notmatch 'QcBuildVariant.+QCACHE_LAB_CONTROLS' -or
    (Read-Text 'driver/qcache/budget.cpp') -notmatch '#include "../shared/buildvariant.h"' -or
    (Read-Text 'driver/qcache/writecache.h') -notmatch '#include "../shared/buildvariant.h"' -or
    (Read-Text 'driver/qcache/driver.cpp') -notmatch '#include "../shared/buildvariant.h"' -or
    (Read-Text 'driver/ramdisk/provider.h') -notmatch '#include "../shared/buildvariant.h"')
{
    throw 'Every driver source must refuse to compile without a variant, and the version resource must record it.'
}
$build = Read-Text 'build/Build.ps1'
if ($build -notmatch [regex]::Escape("[ValidateSet('Lab', 'Distribution')][string]`$Variant = 'Lab'") -or
    @([regex]::Matches($build, [regex]::Escape('"/p:QueueCacheVariant=$Variant"'))).Count -ne 2 -or
    @([regex]::Matches($build, [regex]::Escape('artifacts/driver/$flavor/$Variant/$Configuration/'))).Count -ne 2 -or
    @([regex]::Matches($build, [regex]::Escape('artifacts/ramdisk/$Variant/$Configuration/'))).Count -ne 2 -or
    $build -notmatch [regex]::Escape('-Configuration $Configuration -Variant $Variant') -or
    $build -notmatch [regex]::Escape('Test-PackageLayout.ps1" -PackageDirectory $stage -Variant $Variant'))
{
    throw 'Build.ps1 must default to Lab and take both drivers from the selected variant only.'
}
if ((Read-Text 'build/Build-DriverPackages.ps1') -notmatch [regex]::Escape("if (`$Configuration -eq 'Release' -and `$Variant -eq 'Distribution')") -or
    (Read-Text 'build/Sign-Lab.ps1') -notmatch [regex]::Escape('-PackageDirectory $source -Variant Lab') -or
    (Read-Text 'build/Build-Installer.ps1') -notmatch [regex]::Escape('-PackageDirectory $package -Variant Lab'))
{
    throw 'Only Distribution drivers may make the submission CAB, and lab signing and the lab installer take Lab only.'
}
$workflow = Read-Text '.github/workflows/githubactionsbuilds.yml'
$distribution = $workflow.IndexOf("./build/Build.ps1 -Configuration '`${{ matrix.configuration }}' -Variant Distribution")
if (@([regex]::Matches($workflow, '-Variant ')).Count -ne 1 -or $distribution -lt 0 -or
    $distribution -gt $workflow.IndexOf('./build/Test-DriverCab.ps1'))
{
    throw 'CI must build Distribution in both matrix configurations, before it verifies the submission CAB, and everything else as Lab.'
}

$scratch = Join-Path ([IO.Path]::GetTempPath()) "qcache-variant-$([guid]::NewGuid().ToString('N'))"
try
{
    New-Item -ItemType Directory -Path $scratch | Out-Null
    foreach ($name in 'Microsoft.Cpp.Default.props', 'Microsoft.Cpp.props')
    {
        Set-Content (Join-Path $scratch $name) '<Project />'
    }
    Set-Content (Join-Path $scratch 'Microsoft.Cpp.targets') '<Project><Target Name="PrepareForBuild" /></Project>'
    foreach ($project in 'driver/qcache/QueueCache.Driver.vcxproj', 'driver/ramdisk/QueueCache.RamDisk.vcxproj')
    {
        if (@([regex]::Matches((Read-Text $project), '<(OutDir|IntDir)>[^<]*\\\$\(QueueCacheVariant\)\\\$\(Configuration\)\\</\1>')).Count -ne 2)
        {
            throw "$project must separate variant outputs."
        }
        foreach ($configuration in 'Debug', 'Release')
        {
            Test-ProjectVariant $project $configuration '' ''
            Test-ProjectVariant $project $configuration Distribution ''
            Test-ProjectVariant $project $configuration Distribution 1 '*contradicts QueueCacheVariant=Distribution*'
            Test-ProjectVariant $project $configuration Lab 0 '*contradicts QueueCacheVariant=Lab*'
        }
        Test-ProjectVariant $project Release Unknown '' '*QueueCacheVariant must be*'
        Test-ProjectVariant $project Release Lab '01' '*contradicts QueueCacheVariant=Lab*'
        Test-ProjectVariant $project Release Lab 1
        Test-ProjectVariant $project Debug Distribution 0
    }
    Test-CapabilityMarker

    # A file without a version resource (a driver built before R12 looks the same) is no variant.
    $plain = New-Item -ItemType File -Path (Join-Path $scratch 'plain.sys') -Force
    foreach ($variant in 'Lab', 'Distribution')
    {
        Assert-Rejected { & "$PSScriptRoot/Test-DriverVariant.ps1" -Driver $plain.FullName -Variant $variant } 'Driver variant mismatch:*' "A driver without a $variant variant"
    }

    $package = Join-Path $scratch 'package'
    foreach ($file in 'controller/qcache.exe', 'controller/QueueCache.Developer.dll', 'desktop/QueueCache.Desktop.exe')
    {
        New-Item -ItemType File -Path (Join-Path $package $file) -Force | Out-Null
    }
    $layout = "$PSScriptRoot/Test-PackageLayout.ps1"
    & $layout -PackageDirectory $package | Out-Null # Build.ps1's early check, before build-info.json exists.
    Assert-Rejected { & $layout -PackageDirectory $package -Variant Lab } '*variant is unspecified*' 'A package without build-info.json'
    function Set-Metadata([hashtable]$Values)
    {
        $Values | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $package 'build-info.json') -Encoding utf8
    }
    Set-Metadata @{ version = '0.1.0.0'; driverIncluded = $false }
    Assert-Rejected { & $layout -PackageDirectory $package } '*variant is unspecified or unknown*' 'A package without a variant'
    Set-Metadata @{ version = '0.1.0.0'; variant = 'lab'; driverIncluded = $false }
    Assert-Rejected { & $layout -PackageDirectory $package -Variant Lab } '*variant is unspecified or unknown*' 'A package with an unknown variant'
    # A complete package also carries the license notices and records how it is signed (stabilization R13).
    Copy-Item -LiteralPath (Join-Path $root 'LICENSE'), (Join-Path $root 'THIRD_PARTY_NOTICES.md') -Destination $package
    Copy-Item -LiteralPath (Join-Path $root 'LICENSES') -Destination (Join-Path $package 'LICENSES') -Recurse
    New-Item -ItemType Directory -Path (Join-Path $package 'docs') | Out-Null
    Copy-Item -LiteralPath (Join-Path $root 'docs/LICENSING_REVIEW.md') -Destination (Join-Path $package 'docs')
    Set-Metadata @{ version = '0.1.0.0'; variant = 'Lab'; signing = 'unsigned'; driverIncluded = $false }
    & $layout -PackageDirectory $package -Variant Lab | Out-Null
    Assert-Rejected { & $layout -PackageDirectory $package -Variant Distribution } 'Expected a Distribution package*' 'A Lab package taken as Distribution'
    Set-Metadata @{ version = '0.1.0.0'; variant = 'Distribution'; driverIncluded = $true }
    Assert-Rejected { & $layout -PackageDirectory $package -Variant Lab } 'Expected a Lab package*' 'A Distribution package signed or installed as Lab'
    Assert-Rejected { & $layout -PackageDirectory $package } '*does not contain both*' 'A package missing its drivers'
    New-Item -ItemType File -Path (Join-Path $package 'driver/qcachelab.sys'), (Join-Path $package 'ramdisk/qcramdisk.sys') -Force | Out-Null
    Set-Metadata @{ version = '0.1.0.0'; variant = 'Distribution'; signing = 'production'; driverIncluded = $true }
    foreach ($file in 'driver/qcachelab.pdb', 'driver/qcachelab.inf', 'driver/qcachelab.cat', 'ramdisk/qcramdisk.pdb', 'ramdisk/qcramdisk.inf', 'ramdisk/qcramdisk.cat')
    {
        New-Item -ItemType File -Path (Join-Path $package $file) -Force | Out-Null
    }
    Assert-Rejected { & $layout -PackageDirectory $package } 'Driver variant mismatch:*' 'Drivers that do not record the package variant'

    # The submission CAB: its manifest must name it, its hash and Distribution before anything is extracted.
    $cab = New-Item -ItemType File -Path (Join-Path $scratch 'QueueCache-0.1.0.0-x64-attestation-unsigned.cab') -Force
    Set-Content -LiteralPath $cab.FullName -Value 'not a cabinet'
    $manifest = [IO.Path]::ChangeExtension($cab.FullName, '.json')
    $check = "$PSScriptRoot/Test-DriverCab.ps1"
    Assert-Rejected { & $check -Cab $cab.FullName } 'Missing CAB manifest*' 'A CAB without its manifest'
    $hash = (Get-FileHash -LiteralPath $cab.FullName -Algorithm SHA256).Hash
    @{ cab = $cab.Name; cabSha256 = $hash; variant = 'Lab' } | ConvertTo-Json | Set-Content -LiteralPath $manifest
    Assert-Rejected { & $check -Cab $cab.FullName } 'The submission CAB must hold Distribution drivers*' 'A CAB of Lab drivers'
    @{ cab = $cab.Name; cabSha256 = $hash } | ConvertTo-Json | Set-Content -LiteralPath $manifest
    Assert-Rejected { & $check -Cab $cab.FullName } 'The submission CAB must hold Distribution drivers*' 'A CAB without a recorded variant'
    @{ cab = $cab.Name; cabSha256 = '0' * 64; variant = 'Distribution' } | ConvertTo-Json | Set-Content -LiteralPath $manifest
    Assert-Rejected { & $check -Cab $cab.FullName } 'CAB manifest * does not describe *' 'A manifest of another CAB'
}
finally
{
    Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host 'Build variant checks passed: Lab by default; no unspecified, wrong or mixed variant is packaged or submitted.'
