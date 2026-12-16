#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$Version = '0.1.0.0',
    # Stabilization R12, independent of Configuration. Lab: every test control; the lab package, its signing and
    # the installer. Distribution: the two drivers without them, and from Release the unsigned attestation CAB.
    [ValidateSet('Lab', 'Distribution')][string]$Variant = 'Lab',
    [switch]$ManagedOnly
)
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+\.\d+$' -or
    @($Version.Split('.') | Where-Object { [long]$_ -gt 65535 }).Count)
{
    throw 'Version must contain four numeric fields, each in 0..65535.'
}
if ($ManagedOnly -and $Variant -ne 'Lab')
{
    throw '-ManagedOnly builds no driver; a Distribution build is drivers only.'
}
$root = Split-Path $PSScriptRoot -Parent
Push-Location $root
try
{
    function Invoke-Checked([string]$Command, [string[]]$Arguments)
    {
        & $Command @Arguments
        if ($LASTEXITCODE)
        {
            throw "$Command failed with exit code $LASTEXITCODE"
        }
    }
    $flavor = 'current'
    # Installed binary/service identity is retained for upgrade compatibility.
    $driverName = 'qcachelab'
    $kind = if ($ManagedOnly)
    {
        'controller'
    }
    elseif ($Variant -eq 'Distribution')
    {
        'distribution-drivers-unsigned'
    }
    else
    {
        'current-cache-unsigned'
    }
    # Each invocation uses a fresh staging directory; no stale binaries or private files. Distribution drivers
    # are staged apart from the lab packages that signing and the installer take.
    $name = "QueueCache-$Version-x64-$Configuration-$kind"
    $packages = if ($Variant -eq 'Distribution') { 'artifacts/distribution' } else { 'artifacts/packages' }
    $stage = Join-Path $root "$packages/$name-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    if ($Variant -eq 'Lab')
    {
        # The applications are the same for both variants; only the lab package carries them for now (R13).
        Invoke-Checked dotnet @('run', '--project', 'tests/QueueCache.Management.Tests', '-c', $Configuration)
        Invoke-Checked dotnet @('run', '--project', 'tests/QueueCache.Desktop.Tests', '-c', $Configuration)
        Invoke-Checked dotnet @('publish', 'src/QueueCache.Cli', '-c', $Configuration,
            '-r', 'win-x64', '--self-contained', 'true', "-p:Version=$Version", '-o', "$stage/controller")
        Invoke-Checked dotnet @('publish', 'src/QueueCache.Desktop', '-c', $Configuration,
            '-r', 'win-x64', '--self-contained', 'true', "-p:Version=$Version", '-o', "$stage/desktop")
        & "$PSScriptRoot/Test-PackageLayout.ps1" -PackageDirectory $stage
    }
    if (-not $ManagedOnly)
    {
        & "$PSScriptRoot/Restore-Toolchain.ps1"
        $vswhere = "${env:ProgramFiles(x86)}/Microsoft Visual Studio/Installer/vswhere.exe"
        $vsPath = & $vswhere -latest -products '*' -version '[18.0,19.0)' -property installationPath
        if (-not $vsPath)
        {
            throw 'Install Visual Studio 2026 with Desktop development with C++ and Windows Driver Kit.'
        }
        $msbuild = Join-Path $vsPath 'MSBuild/Current/Bin/MSBuild.exe'
        # Some launchers supply both Path and PATH. Framework MSBuild rejects that
        # environment when spawning CL. Normalize only this process, not Windows settings.
        $buildPath = $env:Path
        Remove-Item Env:Path -ErrorAction SilentlyContinue
        Remove-Item Env:PATH -ErrorAction SilentlyContinue
        $env:Path = $buildPath
        # Both drivers from the same variant, each from that variant's own output directory.
        Invoke-Checked $msbuild @('driver/qcache/QueueCache.Driver.vcxproj', '/m', '/t:Rebuild',
            "/p:Configuration=$Configuration", '/p:Platform=x64', "/p:BuildVersion=$Version", "/p:QueueCacheVariant=$Variant",
            "/bl:artifacts/driver-$flavor-$Variant-$Configuration.binlog")
        New-Item -ItemType Directory -Path "$stage/driver" | Out-Null
        Copy-Item "artifacts/driver/$flavor/$Variant/$Configuration/$driverName.sys", "artifacts/driver/$flavor/$Variant/$Configuration/$driverName.pdb" "$stage/driver"
        Invoke-Checked $msbuild @('driver/ramdisk/QueueCache.RamDisk.vcxproj', '/m', '/t:Rebuild',
            "/p:Configuration=$Configuration", '/p:Platform=x64', "/p:BuildVersion=$Version", "/p:QueueCacheVariant=$Variant",
            "/bl:artifacts/ramdisk-$Variant-$Configuration.binlog")
        New-Item -ItemType Directory -Path "$stage/ramdisk" | Out-Null
        Copy-Item "artifacts/ramdisk/$Variant/$Configuration/qcramdisk.sys", "artifacts/ramdisk/$Variant/$Configuration/qcramdisk.pdb" "$stage/ramdisk"
        if ($Variant -eq 'Lab')
        {
            # Stabilization R3/R3a: the Lab power device that `qcache developer verify --suite device-power` installs on a
            # root device of its own and removes again. Lab packages only; build/Sign-Lab.ps1 signs it and makes its catalog.
            Invoke-Checked $msbuild @('driver/powerlab/QueueCache.PowerLab.vcxproj', '/m', '/t:Rebuild',
                "/p:Configuration=$Configuration", '/p:Platform=x64', "/p:BuildVersion=$Version", '/p:QueueCacheVariant=Lab',
                "/bl:artifacts/powerlab-$Configuration.binlog")
            New-Item -ItemType Directory -Path "$stage/powerlab" | Out-Null
            Copy-Item "artifacts/powerlab/$Configuration/qcpowerlab.sys", "artifacts/powerlab/$Configuration/qcpowerlab.pdb", 'driver/powerlab/qcpowerlab.inf' "$stage/powerlab"
            & "$PSScriptRoot/Test-DriverVariant.ps1" -Driver "$stage/powerlab/qcpowerlab.sys" -Variant Lab
            $wdkBin = "$root/.packages/Microsoft.Windows.WDK.x64.10.0.28000.3231/c/bin/10.0.28000.0"
            $infDate = [DateTime]::UtcNow.ToString('MM/dd/yyyy', [cultureinfo]::InvariantCulture)
            Invoke-Checked "$wdkBin/x64/stampinf.exe" @('-f', "$stage/powerlab/qcpowerlab.inf", '-d', $infDate, '-v', $Version)
            Invoke-Checked "$root/.packages/Microsoft.Windows.WDK.x64.10.0.28000.3231/c/tools/10.0.28000.0/x64/infverif.exe" @('/v', "$stage/powerlab/qcpowerlab.inf")
        }
        # Both /t:Rebuild invocations succeeded. MSBuild's version is not cl.exe's
        # version, and this build collects no separate C++ analysis report.
        $driverBuild = [ordered]@{ msbuildVersion = (Get-Item -LiteralPath $msbuild).VersionInfo.ProductVersion
            compiler = 'MSVC'; compilerVersion = $null; compilerResult = 'succeeded'; staticAnalysisResult = 'notRecorded' }
        & "$PSScriptRoot/Build-DriverPackages.ps1" -PackageDirectory $stage -Version $Version -Configuration $Configuration -Variant $Variant -DriverBuild $driverBuild
    }
    if ($Variant -eq 'Distribution')
    {
        Write-Host "Distribution drivers (no lab controls): $stage"
        return
    }
    Copy-Item LICENSE, THIRD_PARTY_NOTICES.md, README.md $stage
    Copy-Item LICENSES "$stage/LICENSES" -Recurse
    New-Item -ItemType Directory -Path "$stage/docs" | Out-Null
    Copy-Item docs/KNOWN_ISSUES.md, docs/LICENSING_REVIEW.md, docs/CACHE_POLICIES.md "$stage/docs"
    $commit = & git rev-parse HEAD
    if ($LASTEXITCODE)
    {
        throw 'Cannot determine source commit.'
    }
    $dirty = [bool](& git status --porcelain --untracked-files=normal)
    # variant (R12): checked against each driver's version resource by Test-PackageLayout.ps1. signing (R13):
    # unsigned here; build/Sign-Lab.ps1 makes it lab, build/Assemble-ProductionPackage.ps1 writes production.
    [ordered]@{ version = $Version; configuration = $Configuration; variant = $Variant; signing = 'unsigned'; architecture = 'x64';
        commit = $commit; workingTreeDirty = $dirty; driverIncluded = (-not $ManagedOnly);
        driverSigned = $false; storageCorrectnessValidated = $false;
        # Compatibility schema retained while installer/signing migration is deferred.
        labPassThrough = $false; labWriteCache = $true; labSerialized = $true;
        dotnetSdk = (& dotnet --version); wdkSdkPackage = '10.0.28000.3231';
        createdUtc = [DateTime]::UtcNow.ToString('O')
    } |
        ConvertTo-Json | Set-Content "$stage/build-info.json" -Encoding utf8
    & "$PSScriptRoot/Test-PackageLayout.ps1" -PackageDirectory $stage -Variant $Variant
    Get-ChildItem $stage -File -Recurse | Sort-Object FullName | ForEach-Object {
        '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash,
        [IO.Path]::GetRelativePath($stage, $_.FullName)
    } | Set-Content "$stage/SHA256SUMS.txt" -Encoding utf8
    $archive = "$stage.zip"
    Compress-Archive -Path "$stage/*" -DestinationPath $archive
    Write-Host "Package: $archive"
    Write-Host 'Experimental build only: no driver is signed, installed or enabled by this script.'
}
finally
{
    Pop-Location
}
