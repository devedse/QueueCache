#Requires -Version 7
# Builds the signed Stable release: the newest Microsoft-signed driver set committed under signed-drivers/ (the zip
# Partner Center returned, unchanged, in a folder named after the drivers' version), this build's applications and
# the submission CI made for those drivers. It only finds those inputs; every check is
# build/Assemble-ProductionPackage.ps1's, including that the driver sources did not change since the submission.
# It holds no key and signs, submits and publishes nothing. CI runs it on master (.github/workflows), and it runs
# the same way by hand on Windows with PowerShell 7, Inno Setup 6, the GitHub CLI and a clean full-history checkout.
# Writes the run folder of the assembler; with GITHUB_OUTPUT set, also its outputs for the release job.
[CmdletBinding()]
param(
    # This build's unsigned Release package (artifact QueueCache-x64-Release-<version>-unsigned): ZIP or folder.
    [Parameter(Mandatory)][string]$ApplicationPackage,
    [string]$Compiler,
    # Where the submission is looked up (owner/name). The GitHub CLI reads its token from GH_TOKEN.
    [string]$Repository = $env:GITHUB_REPOSITORY
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

# The newest set: signed-drivers/<four-part driver version>/ holding the one zip Partner Center returned (notes in
# .md files beside it are allowed). Any other folder there is a mistake worth stopping for.
function Get-SignedDriverSet([string]$Directory)
{
    if (-not (Test-Path -LiteralPath $Directory -PathType Container))
    {
        throw "There is no $Directory folder."
    }
    $folders = @(Get-ChildItem -LiteralPath $Directory -Directory -Force)
    # Written exactly as [version] writes it, so 0.4.01.1 and 0.4.1.1 cannot both exist.
    $misnamed = @($folders | Where-Object { $_.Name -notmatch '^\d+\.\d+\.\d+\.\d+$' -or ([version]$_.Name).ToString() -cne $_.Name })
    if ($misnamed.Count)
    {
        throw "signed-drivers/ may only hold folders named after a four-part driver version; found $(@($misnamed.Name) -join ', ')."
    }
    if (-not $folders.Count)
    {
        throw 'signed-drivers/ holds no signed driver set. Add signed-drivers/<driver version>/ with the zip Partner Center returned (signed-drivers/README.md).'
    }
    $set = $folders | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    $entries = @(Get-ChildItem -LiteralPath $set.FullName -Force)
    $zips = @($entries | Where-Object { -not $_.PSIsContainer -and $_.Extension -ieq '.zip' })
    $other = @($entries | Where-Object { $_.PSIsContainer -or $_.Extension -notin @('.zip', '.md') })
    if ($zips.Count -ne 1 -or $other.Count)
    {
        throw "signed-drivers/$($set.Name)/ must hold exactly the zip Partner Center returned (and optionally .md notes); it holds $(@($entries.Name) -join ', ')."
    }
    return [pscustomobject]@{ Version = $set.Name; Zip = $zips[0].FullName }
}

# Extracts the returned zip, refusing entries that would land outside the folder, and returns the folder that holds
# exactly the qcachelab and qcramdisk driver folders (Partner Center puts them under drivers/).
function Expand-SignedDriverSet([string]$Zip, [string]$Destination)
{
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    $base = [IO.Path]::GetFullPath($Destination).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($Zip)
    try
    {
        foreach ($entry in $archive.Entries)
        {
            $target = [IO.Path]::GetFullPath([IO.Path]::Combine($base, $entry.FullName))
            if (-not $target.StartsWith($base, [StringComparison]::Ordinal))
            {
                throw "The signed driver zip has an entry outside its own folder: $($entry.FullName)."
            }
        }
    }
    finally
    {
        $archive.Dispose()
    }
    Expand-Archive -LiteralPath $Zip -DestinationPath $Destination
    $candidates = @(@(Get-Item -LiteralPath $Destination) + @(Get-ChildItem -LiteralPath $Destination -Directory -Recurse) | Where-Object {
            (Test-Path -LiteralPath (Join-Path $_.FullName 'qcachelab/qcachelab.sys') -PathType Leaf) -and
            (Test-Path -LiteralPath (Join-Path $_.FullName 'qcramdisk/qcramdisk.sys') -PathType Leaf) })
    if ($candidates.Count -ne 1)
    {
        throw "The signed driver zip must hold one folder with qcachelab/qcachelab.sys and qcramdisk/qcramdisk.sys; found $($candidates.Count)."
    }
    return $candidates[0].FullName
}

# The submission CI built for these drivers: the CAB and its manifest, from a release of that build (release assets
# do not expire), or else from the Actions artifact of the run (kept for 90 days).
function Get-Submission([string]$Version, [string]$Repository, [string]$Destination)
{
    $name = "QueueCache-$Version-x64-attestation-unsigned"
    $cab = Join-Path $Destination "$name.cab"
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    $tags = @(& gh release list -R $Repository --limit 1000 --json tagName --jq '.[].tagName' | Where-Object { $_ -ceq $Version -or $_.StartsWith("$Version-", [StringComparison]::Ordinal) })
    if ($LASTEXITCODE)
    {
        throw "Cannot list the releases of $Repository (gh exit $LASTEXITCODE)."
    }
    foreach ($tag in $tags)
    {
        & gh release download $tag -R $Repository -D $Destination --clobber --pattern "$name.cab" --pattern "$name.json" 2>$null
        if (-not $LASTEXITCODE -and (Test-Path -LiteralPath $cab) -and (Test-Path -LiteralPath ([IO.Path]::ChangeExtension($cab, '.json'))))
        {
            Write-Host "Submission $name from release $tag."
            return $cab
        }
    }
    $artifacts = & gh api "repos/$Repository/actions/artifacts?name=$name&per_page=100" | ConvertFrom-Json
    if ($LASTEXITCODE)
    {
        throw "Cannot list the Actions artifacts of $Repository (gh exit $LASTEXITCODE)."
    }
    $artifact = @($artifacts.artifacts | Where-Object { -not $_.expired } | Sort-Object created_at -Descending) | Select-Object -First 1
    if ($artifact)
    {
        & gh run download $artifact.workflow_run.id -R $Repository -n $name -D $Destination
        if (-not $LASTEXITCODE -and (Test-Path -LiteralPath $cab))
        {
            Write-Host "Submission $name from the Actions run $($artifact.workflow_run.id)."
            return $cab
        }
    }
    throw "Cannot find the submission $name of the signed drivers: no release asset and no unexpired Actions artifact. The CAB and its manifest are needed to prove the returned drivers are what CI built."
}

$set = Get-SignedDriverSet (Join-Path $root 'signed-drivers')
Write-Host "Signed driver set: signed-drivers/$($set.Version)/$(Split-Path $set.Zip -Leaf)"
$work = Join-Path $root "artifacts/signed-release/work-$([guid]::NewGuid().ToString('N'))"
try
{
    $drivers = Expand-SignedDriverSet $set.Zip (Join-Path $work 'returned')
    foreach ($name in 'qcachelab', 'qcramdisk')
    {
        $info = (Get-Item -LiteralPath (Join-Path $drivers "$name/$name.sys")).VersionInfo
        if ($info.FileVersion -cne $set.Version)
        {
            throw "signed-drivers/$($set.Version)/ holds $name version $($info.FileVersion). Name the folder after the drivers' version."
        }
    }
    $cab = Get-Submission $set.Version $Repository (Join-Path $work 'submission')
    $before = @(Get-ChildItem -LiteralPath (Join-Path $root 'artifacts/production') -Directory -Filter 'QueueCache-*-production-*' -ErrorAction SilentlyContinue | ForEach-Object FullName)
    & "$PSScriptRoot/Assemble-ProductionPackage.ps1" -SubmissionCab $cab -SignedDrivers $drivers -ApplicationPackage $ApplicationPackage -Compiler $Compiler
    $runs = @(Get-ChildItem -LiteralPath (Join-Path $root 'artifacts/production') -Directory -Filter 'QueueCache-*-production-*' | Where-Object { $_.FullName -notin $before })
    if ($runs.Count -ne 1)
    {
        throw 'The assembler did not write exactly one production run.'
    }
    $version = ($runs[0].Name -split '-')[1]
    foreach ($file in "QueueCache-$version-setup.exe", "QueueCache-$version-x64-production.zip", "QueueCache-$version-x64-production.json")
    {
        if (-not (Test-Path -LiteralPath (Join-Path $runs[0].FullName $file) -PathType Leaf))
        {
            throw "The production run has no $file."
        }
    }
    if ($env:GITHUB_OUTPUT)
    {
        "directory=$($runs[0].FullName)" >> $env:GITHUB_OUTPUT
        "version=$version" >> $env:GITHUB_OUTPUT
        "driverVersion=$($set.Version)" >> $env:GITHUB_OUTPUT
    }
    Write-Host "Signed release $version with drivers $($set.Version): $($runs[0].FullName)"
}
finally
{
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
