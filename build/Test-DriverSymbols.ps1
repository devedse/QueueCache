#Requires -Version 7
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Driver, [Parameter(Mandatory)][string]$Symbols)
$ErrorActionPreference = 'Stop'

$pe = [System.Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($Driver))
try
{
    $headers = $pe.PEHeaders
    if ($headers.CoffHeader.Machine -ne 'Amd64' -or $headers.PEHeader.Magic -ne 'PE32Plus' -or
        $headers.PEHeader.Subsystem -ne 'Native' -or !$headers.PEHeader.AddressOfEntryPoint -or $pe.HasMetadata)
    {
        throw "Expected a native x64 driver: $Driver"
    }
    $entries = @($pe.ReadDebugDirectory() | Where-Object Type -eq CodeView)
    if ($entries.Count -ne 1) { throw "Expected one CodeView record: $Driver" }
    $record = $pe.ReadCodeViewDebugDirectoryData($entries[0])
}
finally
{
    $pe.Dispose()
}

# MSVC native PDBs use MSF 7. Stream 1 begins with version, signature, age and GUID.
# Read the block map rather than assuming a contiguous stream directory.
# https://llvm.org/docs/PDB/MsfFile.html and https://llvm.org/docs/PDB/PdbStream.html
$pdb = [IO.File]::ReadAllBytes($Symbols)
if ([Text.Encoding]::ASCII.GetString($pdb, 0, 32) -cne "Microsoft C/C++ MSF 7.00`r`n`u{1a}DS`0`0`0")
{
    throw "Expected an MSF 7 PDB: $Symbols"
}
$size = [BitConverter]::ToUInt32($pdb, 32)
$blocks = [BitConverter]::ToUInt32($pdb, 40)
$length = [BitConverter]::ToUInt32($pdb, 44)
$map = [BitConverter]::ToUInt32($pdb, 52)
if ($size -notin 512,1024,2048,4096,8192,16384,32768 -or $size * $blocks -ne $pdb.Length -or
    $length -gt $pdb.Length -or $length -lt 16 -or $length -gt $size * ($size / 4))
{
    throw "Invalid PDB block directory: $Symbols"
}
$directory = [byte[]]::new($length)
for ($offset = 0; $offset -lt $length; $offset += $size)
{
    $block = [BitConverter]::ToUInt32($pdb, $map * $size + 4 * ($offset / $size))
    [Array]::Copy($pdb, $block * $size, $directory, $offset, [Math]::Min([int]$size, [int]($length - $offset)))
}
$streams = [BitConverter]::ToUInt32($directory, 0)
$oldDirectory = [BitConverter]::ToUInt32($directory, 4)
$infoLength = [BitConverter]::ToUInt32($directory, 8)
if ($streams -lt 2 -or $infoLength -lt 28 -or $infoLength -gt $pdb.Length)
{
    throw "Missing PDB information stream: $Symbols"
}
# The block lists follow the stream sizes. Skip stream 0 (possibly absent).
$skip = if ($oldDirectory -eq [uint32]::MaxValue) { 0 } else { [Math]::Ceiling($oldDirectory / $size) }
$info = [BitConverter]::ToUInt32($directory, 4 * (1 + $streams + $skip)) * $size
$age = [BitConverter]::ToUInt32($pdb, $info + 8)
$guid = [guid]::new([byte[]]$pdb[($info + 12)..($info + 27)])
if ($guid -ne $record.Guid -or $age -ne $record.Age)
{
    throw "PDB mismatch for $Driver (expected $($record.Guid)/$($record.Age), found $guid/$age)"
}
Write-Host "Verified native x64 driver and PDB: $Driver ($guid/$age)"
