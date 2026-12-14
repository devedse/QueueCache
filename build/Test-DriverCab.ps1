#Requires -Version 7
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Cab)
$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Cab
$work = $file.DirectoryName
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
        if ((Get-FileHash "$work/$path").Hash -ne (Get-FileHash "$unpacked/$path").Hash)
        {
            throw "CAB contents differ from validated input: $path"
        }
    }
}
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
Write-Host "Verified both driver packages in $($file.Name) (SHA256 $((Get-FileHash $file.FullName).Hash))"
