#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory)][string]$BackupFile,
    [string]$OfflineSystemHive,
    [Parameter(Mandatory)][switch]$ConfirmRestore
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Registration.ps1"
$backupPath = (Resolve-Path -LiteralPath $BackupFile).Path
$backup = Get-Content -LiteralPath $backupPath -Raw | ConvertFrom-Json
if (-not $ConfirmRestore -or $backup -isnot [pscustomobject] -or
    ($backup.Version -isnot [int] -and $backup.Version -isnot [long]) -or $backup.Version -ne 3 -or
    -not $backup.CreatedUtc -or -not $backup.PSObject.Properties['Service'] -or $backup.VolumeClassUpperFilters -isnot [array])
{
    throw 'A version-3 QueueCache registration backup and explicit -ConfirmRestore are required.'
}
Assert-RegistrationTarget $backup.VolumeClassUpperFilters $backup.Service
$filters = [string[]]$backup.VolumeClassUpperFilters
# Earlier v3 backups represented an absent value as []. New backups distinguish an
# existing empty REG_MULTI_SZ so the exact pre-install state can be verified.
$present = $filters.Count -gt 0
if ($backup.PSObject.Properties['VolumeClassUpperFiltersPresent'])
{
    $present = $backup.VolumeClassUpperFiltersPresent
    if ($present -isnot [bool] -or (-not $present -and $filters.Count)) { throw 'Invalid UpperFilters presence.' }
}
if (-not $present) { $filters = $null }

$target = 'HKLM\SYSTEM\CurrentControlSet'
if ($OfflineSystemHive) { $target = (Resolve-Path -LiteralPath $OfflineSystemHive).Path }
# One decision covers both halves, before even loading an offline hive.
if (-not $PSCmdlet.ShouldProcess($target, "Restore Volume UpperFilters and qcachelab service from $backupPath"))
{
    if ($WhatIfPreference)
    {
        Write-Output 'Dry run only. No registration was restored.'
        return
    }
    throw 'Recovery declined. No registration was restored.'
}

$mountName = 'QueueCacheRecovery'
$mounted = $false
try
{
    if ($OfflineSystemHive)
    {
        if ([Microsoft.Win32.Registry]::LocalMachine.GetSubKeyNames() -contains $mountName)
        {
            throw "HKLM\$mountName is already loaded. Inspect it before retrying."
        }
        & reg.exe load "HKLM\$mountName" $target | Out-Host
        if ($LASTEXITCODE) { throw "Cannot load offline SYSTEM hive: exit $LASTEXITCODE" }
        $mounted = $true
        $select = Open-RegistrationKey "$mountName\Select"
        try { $current = Read-RegistrationValue $select Current DWord } finally { $select.Dispose() }
        if ($current -lt 1 -or $current -gt 999) { throw 'Offline SYSTEM hive has an invalid current control set.' }
        $systemRoot = "$mountName\ControlSet$($current.ToString('000'))"
    }
    else
    {
        # Get-Service can omit drivers. Enumerate drivers explicitly and fail on query errors.
        $drivers = [System.ServiceProcess.ServiceController]::GetDevices()
        try
        {
            foreach ($driver in $drivers)
            {
                if ($driver.ServiceName -eq 'qcachelab' -and $driver.Status -ne 'Stopped')
                {
                    throw 'QueueCache is loaded. Use Safe Mode or an offline SYSTEM hive.'
                }
            }
        }
        finally { foreach ($driver in $drivers) { $driver.Dispose() } }
        $systemRoot = 'SYSTEM\CurrentControlSet'
    }
    Restore-PreviousRegistration $systemRoot $filters $backup.Service -Offline:([bool]$OfflineSystemHive)
}
catch
{
    throw "Recovery incomplete. Do not restart until registration is verified. $_"
}
finally
{
    if ($mounted)
    {
        & reg.exe unload "HKLM\$mountName" | Out-Host
        if ($LASTEXITCODE) { throw "Cannot unload HKLM\$mountName. Do not restart. Inspect the mounted hive." }
    }
}
Write-Output "Verified registration in $systemRoot from $backupPath. This script does not reboot."
if ($OfflineSystemHive)
{
    Write-Output "Unloaded $target. Verify the boot control set and any referenced driver file in the offline Windows installation before restarting."
}
