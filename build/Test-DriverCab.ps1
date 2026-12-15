#Requires -Version 7
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Cab)
$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Cab
$work = $file.DirectoryName
# Stabilization R12: the submission CAB holds Distribution drivers only. Its manifest (written beside it by
# build/Build-DriverPackages.ps1) must name this CAB, its hash and the Distribution variant, before anything is
# extracted; the drivers' own version resources are checked after extraction.
$manifestPath = [IO.Path]::ChangeExtension($file.FullName, '.json')
if (-not (Test-Path -LiteralPath $manifestPath)) { throw "Missing CAB manifest $manifestPath" }
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
if ($manifest.variant -cne 'Distribution')
{
    throw "The submission CAB must hold Distribution drivers; its manifest records variant '$($manifest.variant)'."
}
if ($manifest.cab -ne $file.Name -or $manifest.cabSha256 -ne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash)
{
    throw "CAB manifest $manifestPath does not describe $($file.Name)."
}
$unpacked = Join-Path $work "check-$([guid]::NewGuid().ToString('N'))"
# Use an independent reader on the CI runner and keep the directory structure.
& 7z.exe x $file.FullName "-o$unpacked"
if ($LASTEXITCODE) { throw "Failed to extract $Cab" }
$files = @(Get-ChildItem -LiteralPath $unpacked -Recurse -File -Force)
if ($files.Count -ne 8) { throw "Expected eight files in $Cab, got $($files.Count)" }
foreach ($name in 'qcachelab', 'qcramdisk')
{
    foreach ($extension in 'sys', 'pdb', 'inf', 'cat')
    {
        $path = "$name/$name.$extension"
        $hash = (Get-FileHash "$unpacked/$path").Hash
        if ((Get-FileHash "$work/$path").Hash -ne $hash)
        {
            throw "CAB contents differ from validated input: $path"
        }
        if (@($manifest.files | Where-Object { $_.path -ceq $path -and $_.sha256 -eq $hash }).Count -ne 1)
        {
            throw "CAB manifest does not record $path with its hash."
        }
    }
}
if (@($manifest.files).Count -ne 8) { throw 'CAB manifest must list exactly the eight packaged files.' }
& "$PSScriptRoot/Test-DriverVariant.ps1" -Variant Distribution -Driver "$unpacked/qcachelab/qcachelab.sys", "$unpacked/qcramdisk/qcramdisk.sys"
# Stabilization R13: setup's catalog check (packaging/Install-Driver.ps1, Test-CatalogLists), on Inf2Cat's own
# catalogs: each lists its driver's Authenticode digest and its INF's digest, and not the other driver.
. "$PSScriptRoot/SetupChecks.ps1"
foreach ($name in 'qcachelab', 'qcramdisk')
{
    $catalog = [IO.File]::ReadAllBytes("$unpacked/$name/$name.cat")
    if (-not (Test-CatalogLists $catalog "$unpacked/$name/$name.sys") -or -not (Test-CatalogLists $catalog "$unpacked/$name/$name.inf"))
    {
        throw "Setup's catalog check does not find $name.sys and $name.inf in $name.cat."
    }
}
if (Test-CatalogLists ([IO.File]::ReadAllBytes("$unpacked/qcachelab/qcachelab.cat")) "$unpacked/qcramdisk/qcramdisk.sys")
{
    throw "Setup's catalog check found the RAM disk driver in the volume filter's catalog."
}
Write-Host 'Verified setup''s catalog check on both submission catalogs.'
# Exercise the rejection path with two real, valid files from the same build
# but different driver projects.
try
{
    & "$PSScriptRoot/Test-DriverSymbols.ps1" -Driver "$unpacked/qcachelab/qcachelab.sys" -Symbols "$unpacked/qcramdisk/qcramdisk.pdb"
    throw 'The driver symbol check accepted a PDB from the wrong driver.'
}
catch
{
    if ($_.Exception.Message -notlike 'PDB mismatch for *') { throw }
    Write-Host 'Verified rejection of mismatched driver symbols.'
}
Write-Host "Verified both Distribution driver packages in $($file.Name) (SHA256 $((Get-FileHash $file.FullName).Hash))"
