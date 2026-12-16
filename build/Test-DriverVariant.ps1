#Requires -Version 7
# Compare the requested variant with both the version resource and the C++ capability
# marker. A comment alone cannot prove which controls were compiled into the SYS.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$Driver,
    [Parameter(Mandatory)][ValidateSet('Lab', 'Distribution')][string]$Variant
)
$ErrorActionPreference = 'Stop'
foreach ($path in $Driver)
{
    $file = Get-Item -LiteralPath $path
    $recorded = $file.VersionInfo.Comments
    if ($recorded -cne "QueueCache variant $Variant")
    {
        throw "Driver variant mismatch: $path records '$recorded', expected 'QueueCache variant $Variant'."
    }
    $pe = [System.Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($file.FullName))
    try
    {
        $sections = @($pe.PEHeaders.SectionHeaders | Where-Object Name -CEQ '.qcbuild')
        if ($sections.Count -ne 1 -or $sections[0].VirtualSize -ne 4 -or $sections[0].SizeOfRawData -lt 4)
        {
            throw "Driver variant mismatch: $path must have one .qcbuild capability marker."
        }
        $bytes = $pe.GetSectionData($sections[0].VirtualAddress).GetContent(0, 4)
        if ([Text.Encoding]::ASCII.GetString([byte[]]$bytes, 0, 3) -cne 'QCV' -or $bytes[3] -ne [byte]($Variant -ceq 'Lab'))
        {
            throw "Driver variant mismatch: $path capability marker disagrees with '$recorded'."
        }
    }
    finally
    {
        $pe.Dispose()
    }
}
Write-Host "Driver variant $Variant verified: $($Driver.Count) driver(s)."
