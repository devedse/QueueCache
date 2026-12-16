#Requires -Version 5.1
# Exercise setup's activation and catch, uninstall and recovery against memory only.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/../packaging/Registration.ps1"

function Assert-That($Condition, $Message)
{
    if (-not $Condition) { throw $Message }
}
function Expect-Failure([scriptblock]$Action, $Pattern)
{
    $output = [Collections.Generic.List[string]]::new()
    try { & $Action | ForEach-Object { $output.Add([string]$_) } }
    catch
    {
        if ($output -match 'Verified registration|Registration restored') { throw 'Reported success before recovery completed.' }
        if ($_.Exception.Message -notmatch $Pattern) { throw }
        return
    }
    throw "Expected failure matching '$Pattern'."
}

# Model typed reads, writes that report success without taking effect, and failed enumeration.
class MemoryKey
{
    [hashtable]$Values = @{}
    [hashtable]$Kinds = @{}
    [MemoryKey]$Service
    [string]$Ignore
    [string]$Unreadable
    [bool]$Deny
    [int]$Changes
    [void] Dispose() {}
    [void] Flush() {}
    [string[]] GetValueNames()
    {
        if ($this.Deny) { throw 'Enumeration denied' }
        return [string[]]$this.Values.Keys
    }
    [object] GetValueKind($Name) { return $this.Kinds[$Name] }
    [object] GetValue($Name, $Default, $Options)
    {
        if ($this.Unreadable -eq $Name) { return $Default }
        return $this.Values[$Name]
    }
    [void] SetValue($Name, $Value, $Kind)
    {
        $this.Changes++
        if ($Name -ne $this.Ignore)
        {
            $this.Values[$Name] = $Value
            $this.Kinds[$Name] = [Microsoft.Win32.RegistryValueKind]$Kind
        }
    }
    [void] DeleteValue($Name, $ThrowOnMissing)
    {
        $this.Changes++
        if ($Name -ne $this.Ignore) { $this.Values.Remove($Name) }
    }
    [string[]] GetSubKeyNames()
    {
        if ($this.Deny) { throw 'Enumeration denied' }
        if ($this.Service) { return @('qcachelab') }
        return @()
    }
    [MemoryKey] CreateSubKey($Name)
    {
        if (-not $this.Service) { $this.Service = [MemoryKey]::new() }
        return $this.Service
    }
    [void] DeleteSubKeyTree($Name)
    {
        $this.Changes++
        if ($Name -ne $this.Ignore) { $this.Service = $null }
    }
}
$controlSet = 'Fixture'
function Open-RegistrationKey($Path, $Writable)
{
    switch ($Path)
    {
        "$controlSet\$volumeClass" { return $classKey }
        "$controlSet\Services" { return $services }
        "$controlSet\Services\qcachelab" { return $services.Service }
        'QueueCacheRecovery\Select' { return $selectKey }
        'SYSTEM' { return $services }
        $controlSet { return $services }
        default { throw "Unexpected registry access: $Path." }
    }
}
function Reset-Fixture
{
    $script:classKey = [MemoryKey]::new()
    $script:services = [MemoryKey]::new()
    $script:selectKey = [MemoryKey]::new()
    $selectKey.SetValue('Current', 1, 'DWord')
}
function New-ItemProperty($Path, $Name, $PropertyType, $Value, [switch]$Force)
{
    $services.Service.SetValue($Name, $Value, $PropertyType)
}
function Native($Program, $Arguments)
{
    if ($Arguments[0] -eq 'create')
    {
        $service = $services.CreateSubKey('qcachelab')
        $service.SetValue('Type', 1, 'DWord')
        $service.SetValue('ErrorControl', 1, 'DWord')
        $service.SetValue('ImagePath', $relative, 'ExpandString')
        $service.SetValue('Start', 3, 'DWord')
    }
    elseif ($Arguments -contains 'binPath=') { $services.Service.SetValue('ImagePath', $relative, 'ExpandString') }
    elseif ($Arguments -contains 'boot')
    {
        $services.Service.SetValue('Start', 0, 'DWord')
        $services.Service.SetValue('Group', 'Filter', 'String')
    }
    elseif ($Arguments -contains 'demand') { $services.Service.SetValue('Start', 3, 'DWord') }
    else { throw 'Unexpected SCM request.' }
}
function sc.exe
{
    Assert-That (($args -join ' ') -eq 'delete qcachelab') 'Unexpected service deletion.'
    $services.DeleteSubKeyTree('qcachelab')
    $script:LASTEXITCODE = 0
}
function Assert-PreviousDriver($Service)
{
    if ($missingDriver) { throw 'Previous driver missing.' }
}
function FlushVolume { if ($afterActivation) { & $afterActivation } }

# Retain the actual failure handler. Return its process exit code to the test.
$installer = (Get-Content "$PSScriptRoot/../packaging/Install-Driver.ps1" -Raw) -replace "`r`n", "`n"
$start = $installer.IndexOf('function Get-QueueCacheClassFilters')
$end = $installer.IndexOf('$activating = $false')
. ([scriptblock]::Create($installer.Substring($start, $end - $start)))
$start = $installer.IndexOf('    # Do not activate from a stale snapshot.')
$end = $installer.LastIndexOf("`nfinally`n")
$body = $installer.Substring($start, $end - $start).Replace('$env:SystemDrive.Substring(0, 1)', "'X'") -replace '\bexit (\d+)', 'return $1'
Assert-That ($body -notmatch '::LocalMachine|\bexit\b') 'Isolate setup before running the fixture.'
$activation = [scriptblock]::Create('try {' + $body)
function Invoke-Activation([int]$Expected, [scriptblock]$AfterActivation)
{
    $activating = $false
    $relative = 'System32\drivers\QueueCache-1.0.sys'
    $volumeFilters = Get-ClassFilters $controlSet
    $previousService = Get-FilterService $controlSet
    $result = @(& $activation)
    Assert-That ($result[-1] -eq $Expected) "Expected $Expected from setup. Got $result"
}

$similarName = 'qcache' + [char]0x00ad + 'lab'
Assert-FilterList (Get-QueueCacheClassFilters @('QCACHELAB', $similarName)) @($similarName, 'qcachelab')
Reset-Fixture
Invoke-Activation 3010
Assert-FilterList (Get-ClassFilters $controlSet) @('qcachelab')
Assert-That ($services.Service.Values.Start -eq 0) 'Service did not reach boot start.'
# Upgrade rollback: keep the exact order, raw path, optional values and absences.
$classKey.Values.UpperFilters = [string[]]@('QCACHELAB', 'volsnap')
$services.Service.Values.ImagePath = '\SystemRoot\System32\drivers\qcachelab.sys'
$services.Service.Values.Remove('ClassCoverage')
$services.Service.Values.Remove('Group')
$previous = Get-FilterService $controlSet
Invoke-Activation 41 { throw 'Volume flush failed' }
Assert-FilterList (Get-ClassFilters $controlSet) @('QCACHELAB', 'volsnap')
Assert-FilterService $controlSet $previous
$missingDriver = $true
Invoke-Activation 5 { throw 'Volume flush failed' }
$missingDriver = $false
Assert-FilterList (Get-ClassFilters $controlSet) @('volsnap', 'qcachelab')
Reset-Fixture
Invoke-Activation 41 { throw 'Volume flush failed' }
Assert-That ($null -eq $services.Service -and $null -eq (Get-ClassFilters $controlSet)) 'Rollback left registration behind.'
Reset-Fixture
$classKey.SetValue('UpperFilters', [string[]]@(), 'MultiString')
Invoke-Activation 41 { throw 'Volume flush failed' }
Assert-FilterList (Get-ClassFilters $controlSet) @()

foreach ($fault in @(
        { $classKey.Ignore = 'UpperFilters' },
        { $classKey.Deny = $true },
        { $classKey.Unreadable = 'UpperFilters' },
        { $classKey.Kinds.UpperFilters = [Microsoft.Win32.RegistryValueKind]::String },
        { $classKey.Values.UpperFilters = [string[]]@('other', 'qcachelab') },
        { $services.Deny = $true }
    ))
{
    Reset-Fixture
    Invoke-Activation 5 { & $fault; throw 'Volume flush failed' }
    Assert-That ($services.Changes -eq 0 -and $services.Service.Values.Start -eq 0) 'Unverified rollback touched the service.'
}
Reset-Fixture
Invoke-Activation 5 { $services.Ignore = 'qcachelab'; throw 'Volume flush failed' }
Assert-That ($null -ne $services.Service) 'Expected a pending service deletion.'

Reset-Fixture
$classKey.SetValue('UpperFilters', [string[]]@('A', 'B'), 'MultiString')
Invoke-Activation 3010
$installed = Get-FilterService $controlSet
Expect-Failure { Remove-QueueCacheClassFilter @('B', 'A', 'qcachelab') $installed } 'entry 0 differs'
Assert-FilterList (Get-ClassFilters $controlSet) @('A', 'B', 'qcachelab')
$classKey.Ignore = 'UpperFilters'
Expect-Failure { Remove-QueueCacheClassFilter (Get-ClassFilters $controlSet) $installed } 'entry count'
Assert-That ($services.Service.Values.Start -eq 0) 'Uninstall changed start before verifying removal.'
$classKey.Ignore = ''
$services.Service.Ignore = 'Start'
Expect-Failure { Remove-QueueCacheClassFilter (Get-ClassFilters $controlSet) $installed } 'Start differs'
$services.Service.Ignore = ''
$classKey.Values.UpperFilters = [string[]]@('QCACHELAB', 'A', 'qcachelab', 'B')
Remove-QueueCacheClassFilter (Get-ClassFilters $controlSet) (Get-FilterService $controlSet)
Assert-FilterList (Get-ClassFilters $controlSet) @('A', 'B')
Assert-That ($services.Service.Values.Start -eq 3) 'Uninstall did not verify demand start.'

# Run recovery with a fake offline hive and a synthetic backup. The single decision is
# supplied by the fixture, including a declined prompt and a dry run.
$recovery = Get-Content "$PSScriptRoot/../packaging/Recover-Registration.ps1" -Raw
$body = $recovery.Substring($recovery.IndexOf('$backupPath = '))
Assert-That (([regex]::Matches($body, '\$PSCmdlet.ShouldProcess\(')).Count -eq 1) 'Recovery must ask once.'
$body = $body.Replace('[Microsoft.Win32.Registry]::LocalMachine.GetSubKeyNames()', '@()') -replace '(?m)\$PSCmdlet.ShouldProcess\(.*\)\)', '$approve)'
Assert-That ($body -notmatch '::LocalMachine|ShouldProcess') 'Isolate recovery before running the fixture.'
$recover = [scriptblock]::Create($body)
$OfflineSystemHive = $PSCommandPath
$BackupFile = $PSCommandPath
$ConfirmRestore = $true
$controlSet = 'QueueCacheRecovery\ControlSet001'
$approve = $true
function Get-Content { return ($snapshot | ConvertTo-Json -Depth 6) }
function reg.exe
{
    $script:mountCalls += $args[0]
    $script:LASTEXITCODE = 0
    if ($args[0] -eq 'unload' -and $failUnload) { $script:LASTEXITCODE = 1 }
}

Reset-Fixture
Invoke-Activation 3010
$snapshot = [pscustomobject]@{ Version = 3; CreatedUtc = '2026-01-01'; Service = $null; VolumeClassUpperFilters = @() }
$mountCalls = ''
$approve = $false
Expect-Failure $recover 'declined'
$dry = & { $WhatIfPreference = $true; & $recover }
Assert-That ($dry -match 'Dry run' -and -not $mountCalls) 'Decline or dry run mounted the hive.'
$approve = $true
$snapshot.VolumeClassUpperFilters = @('qcachelab')
Expect-Failure $recover 'without its service'
$snapshot.VolumeClassUpperFilters = @()
$selectKey.Kinds.Current = [Microsoft.Win32.RegistryValueKind]::String
Expect-Failure $recover 'registry type'
$selectKey.Kinds.Current = [Microsoft.Win32.RegistryValueKind]::DWord
$classKey.Ignore = 'UpperFilters'
Expect-Failure $recover 'presence'
Assert-That ($services.Changes -eq 0) 'Offline recovery deleted a referenced service.'
$classKey.Ignore = ''
$failUnload = $true
Expect-Failure $recover 'Cannot unload'
Assert-That ($null -eq $services.Service) 'Legacy absent service was not removed.'
$failUnload = $false
$mountCalls = ''
$result = & $recover
Assert-That ($mountCalls -eq 'loadunload' -and $result[0] -match 'Verified registration') 'Recovery did not complete.'

$snapshot | Add-Member NoteProperty VolumeClassUpperFiltersPresent $true
& $recover | Out-Null
Assert-FilterList (Get-ClassFilters $controlSet) @()
$snapshot.Service = $installed
$snapshot.Service.Start = 0
$snapshot.VolumeClassUpperFilters = @('qcachelab')
& $recover | Out-Null
Assert-FilterService $controlSet $snapshot.Service
Assert-FilterList (Get-ClassFilters $controlSet) @('qcachelab')
$snapshot.Service.Start = 3
Expect-Failure $recover 'unsafe'
$snapshot.VolumeClassUpperFilters = @()
$snapshot.Service.Group = $null
$snapshot.Service.ClassCoverage = $null
$snapshot.Service.LabAllowedDriverKey = $null
$classKey.Ignore = 'UpperFilters'
Expect-Failure $recover 'presence'
Assert-That ($services.Service.Values.Start -eq 0) 'Recovery disabled a referenced service.'
$classKey.Ignore = ''
$services.Service.Ignore = 'Group'
Expect-Failure $recover 'Group differs'
$services.Service.Ignore = ''
& $recover | Out-Null
Assert-FilterService $controlSet $snapshot.Service
$services.Service.Kinds.Start = [Microsoft.Win32.RegistryValueKind]::String
Expect-Failure $recover 'registry type'
$snapshot.Service.Start = '3'
Expect-Failure $recover 'Invalid service DWORD'
$snapshot.Service.PSObject.Properties.Remove('Group')
Expect-Failure $recover 'Missing service field'
Write-Host "Registration failure checks passed on PowerShell $($PSVersionTable.PSVersion). Memory only."
