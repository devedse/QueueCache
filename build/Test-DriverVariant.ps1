#Requires -Version 7
# Stabilization R12: each driver records its build variant in its version resource (Comments,
# driver/qcache/qcache.rc, from the MSBuild property QueueCacheVariant). Every driver of one package must be
# the declared variant, so a mixed set, or a driver built before R12 (no variant), is rejected.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$Driver,
    [Parameter(Mandatory)][ValidateSet('Lab', 'Distribution')][string]$Variant
)
$ErrorActionPreference = 'Stop'
foreach ($path in $Driver)
{
    $recorded = (Get-Item -LiteralPath $path).VersionInfo.Comments
    if ($recorded -cne "QueueCache variant $Variant")
    {
        throw "Driver variant mismatch: $path records '$recorded', expected 'QueueCache variant $Variant'."
    }
}
Write-Host "Driver variant $Variant verified: $($Driver.Count) driver(s)."
