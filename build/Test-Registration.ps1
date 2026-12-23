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
    [hashtable]$Handle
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
        'SYSTEM\CurrentControlSet\Control\Session Manager\Environment' { return $environmentKey }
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
    if ($Arguments -contains 'binPath=') { $trace.Add('activate') }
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
# Exercise the real staging, controller calls and checked hive flush without
# opening files, querying Windows drivers or running an external program.
class FixtureNative
{
    static [int] RegFlushKey($Handle)
    {
        $Handle.Trace.Add('hive')
        $Handle.Hives++
        if ($Handle.Fault -eq "hive$($Handle.Hives)") { return 5 }
        return 0
    }
}
$setupNative = [FixtureNative]
function Get-SetupDrive($Path)
{
    if ($Path -like '*\config\SYSTEM' -or $Path -eq $destination) { return 'X:' }
    if ($Path -eq $controller) { return $controllerDrive }
    if ($Path -eq $backup) { return $backupDrive }
    throw "Unexpected staging path $Path."
}
function Get-SetupVolumeId($Drive)
{
    if ($failure -eq 'remap' -and $trace.Count) { return 'different' }
    return "id-$Drive"
}
function Get-FixtureDrivers
{
    $trace.Add('drivers')
    if ($failure -eq 'unreadable') { throw 'Cannot enumerate drivers.' }
    if ($failure -eq 'fresh' -and -not $services.Service) { return }
    $driver = [pscustomobject]@{ ServiceName = 'qcachelab'; Status = $(if ($failure -eq 'fresh') { 'Stopped' } else { 'Running' }) }
    $driver | Add-Member ScriptMethod Dispose {}
    return $driver
}
function FlushVolume($Letter)
{
    $trace.Add("fs$Letter")
    if ($failure -eq "fs$Letter") { throw 'Staging volume flush failed.' }
    if ($services.Handle.Hives -eq 2 -and $failure -eq 'rollbackFS') { throw 'Rollback volume flush failed.' }
    if ($services.Handle.Hives -eq 1 -and $afterActivation) { & $afterActivation }
}
function Invoke-FixtureController($Command, $Drive, $Option)
{
    $script:LASTEXITCODE = 0
    $phase = $services.Handle.Hives
    if ($Command -eq 'cache-status' -and $Option -eq '--json')
    {
        $trace.Add("query$Drive")
        if ($failure -in 'fresh', 'ambiguous', 'unreadable') { $script:LASTEXITCODE = 4; return }
        if ($failure -eq 'query') { $script:LASTEXITCODE = 1; return }
        $state = @{ Instance = 1; Flushes = $services.Handle.Flushes; LastError = 0; UnsafeDefer = $true
            Faulted = $false; Removed = $false; Suspended = $false }
        if ($failure -eq 'missing') { $state.Remove('Flushes') }
        if ($failure -eq 'faulted') { $state.Faulted = $true }
        if ($failure -eq 'reattach' -and $state.Flushes) { $state.Instance = 2 }
        if ($failure -eq 'changed' -and $phase) { $state.Instance = 2 }
        return ($state | ConvertTo-Json)
    }
    if ($Command -ne 'flush' -or $Option) { throw 'Unexpected controller command.' }
    $trace.Add("flush$Drive")
    if ($failure -eq "flush$phase" -or ($failure -eq 'both' -and $phase -gt 0))
    {
        $script:LASTEXITCODE = 4
        return
    }
    if ($failure -ne 'unchanged') { $services.Handle.Flushes++ }
    return 'flushed'
}

# Retain the actual failure handler. Return its process exit code to the test.
$installer = (Get-Content "$PSScriptRoot/../packaging/Install-Driver.ps1" -Raw) -replace "`r`n", "`n"
$start = $installer.IndexOf('function Assert-FilterStopped')
$end = $installer.IndexOf('$activating = $false')
$helpers = $installer.Substring($start, $end - $start).Replace('[System.ServiceProcess.ServiceController]::GetDevices()', 'Get-FixtureDrivers')
Assert-That ($helpers -notmatch '::GetDevices') 'Isolate driver enumeration before running the fixture.'
. ([scriptblock]::Create($helpers))
$start = $installer.IndexOf('    # Persist all staging volumes')
$end = $installer.LastIndexOf("`nfinally`n")
$body = $installer.Substring($start, $end - $start) -replace '\bexit (\d+)', 'return $1'
Assert-That ($body -notmatch '::LocalMachine|\bexit\b') 'Isolate setup before running the fixture.'
$activation = [scriptblock]::Create('try {' + $body)
function Invoke-Activation([int]$Expected, [scriptblock]$AfterActivation, [string]$Failure,
    [string]$ControllerDrive = 'X:', [string]$BackupDrive = 'X:')
{
    $script:trace = [Collections.Generic.List[string]]::new()
    $services.Handle = @{ Trace = $trace; Hives = 0; Fault = $failure; Flushes = 0 }
    $controller = 'Invoke-FixtureController'
    $backup = 'fixture.json'
    $registration = 'snapshot'
    $destination = 'fixture.sys'
    $controllerHash = 'controller'
    $hash = 'image'
    function Get-FileHash($LiteralPath)
    {
        if ($LiteralPath -eq $controller) { $value = $controllerHash }
        elseif ($LiteralPath -eq $destination) { $value = $hash }
        else { throw 'Unexpected hash request.' }
        if ($failure -eq $value) { $value = 'bad' }
        return @{ Hash = $value }
    }
    function Get-Content($LiteralPath, [switch]$Raw, $Encoding)
    {
        if ($LiteralPath -ne $backup -or -not $Raw) { throw 'Unexpected backup request.' }
        if ($failure -eq 'backup') { return 'truncated' }
        return $registration
    }
    # A failure before activation starts the virtual-disk service again, unless new drivers wait for a restart.
    function Test-DriverRestartPending { return $failure -eq 'controller' }
    function Get-Service($Name) { return $Name -eq 'QueueCache.ManagedDisks' }
    function Resume-ManagedService { $trace.Add('resume') }
    $activating = $false
    $relative = 'System32\drivers\QueueCache-1.0.sys'
    $volumeFilters = Get-ClassFilters $controlSet
    $previousService = Get-FilterService $controlSet
    $result = @(& $activation)
    Assert-That ($result[-1] -eq $Expected) "Expected $Expected from setup ($failure). Got $result"
    if ($Expected -eq 5) { Assert-That (-not ($result -match 'Verified the previous')) 'Reported unverified rollback.' }
}
function Assert-Trace($Expected)
{
    Assert-That (($trace -join ' ') -ceq $Expected) "Expected '$Expected', got '$trace'."
}

# Exercise the app-only branch with the real matching logic. Reaching the
# registration backup instead means the normal restart path was selected.
function Test-ApplicationUpdate([string]$Failure, [string]$Expected)
{
    Reset-Fixture
    $trace = [Collections.Generic.List[string]]::new()
    $controller = 'Invoke-UpdateProbe'
    $controllerHash = 'controller'
    $source = 'filter.sys'
    $package = 'fixture'
    $metadata = @{ version = '2.0.0.0'; variant = 'Distribution' }
    $filterHash = 'A' * 64
    $providerHash = 'B' * 64
    $fixtureProvider = 'System32\DriverStore\FileRepository\qcramdisk.inf_amd64_0123456789abcdef\qcramdisk.sys'
    $relative = 'System32\drivers\QueueCache-1.0.0.0-AAAAAAAAAAAA.sys'
    $previousService = [pscustomobject]@{ Type = 1; Start = 0; ClassCoverage = 1; Group = 'Filter'
        ImagePath = "\SystemRoot\$relative"; ErrorControl = 1; LabAllowedDriverKey = 'unconfigured' }
    if ($Failure -eq 'fresh') { $previousService = $null }
    if ($Failure -eq 'coverage') { $previousService.ClassCoverage = 0 }
    $volumeFilters = @('volsnap', 'qcachelab')
    if ($Failure -eq 'alone') { $volumeFilters = @('qcachelab') }
    if ($Failure -eq 'order') { $volumeFilters = @('qcachelab', 'volsnap') }
    if ($Failure -eq 'duplicate') { $volumeFilters += 'qcachelab' }
    $filterModule = @{ FilePath = "$env:windir\$relative"; FileSha256 = $filterHash; Variant = 'Distribution' }
    $ramModule = @{ FilePath = "$env:windir\$fixtureProvider"; FileSha256 = $providerHash; Variant = 'Distribution' }
    if ($Failure -eq 'filter') { $filterModule.FileSha256 = 'A' * 63 + 'B' }
    if ($Failure -eq 'provider') { $ramModule.FileSha256 = 'C' * 64 }
    if ($Failure -eq 'lab') { $filterModule.Variant = 'Lab' }
    if ($Failure -eq 'staged') { $filterModule.FilePath = $filterModule.FilePath.Replace('1.0.', '0.9.') }
    if ($Failure -eq 'binding') { $ramModule.FilePath = 'elsewhere\qcramdisk.sys' }
    $modules = @($filterModule, $ramModule)
    if ($Failure -eq 'multiple') { $modules += $filterModule }
    if ($Failure -eq 'missing') { $modules = @($filterModule) }
    function Get-FileHash($LiteralPath)
    {
        if ($LiteralPath -eq $source) { return @{ Hash = $filterHash } }
        if ($LiteralPath -eq $controller) { return @{ Hash = $controllerHash } }
        if ($LiteralPath -eq "$package\ramdisk\qcramdisk.sys") { return @{ Hash = $providerHash } }
        if ($Failure -in 'inf','cat' -and $LiteralPath -eq [IO.Path]::ChangeExtension("$env:windir\$fixtureProvider", $Failure))
        {
            return @{ Hash = 'D' * 64 }
        }
        if ($LiteralPath -match '\.(inf|cat)$') { return @{ Hash = 'E' * 64 } }
        throw "Unexpected hash request: $LiteralPath"
    }
    function Test-DriverRestartPending { return $Failure -eq 'pending' }
    function Get-RamProviderPath { return $fixtureProvider }
    function Invoke-UpdateProbe
    {
        $script:LASTEXITCODE = 0
        if (($args -join ' ') -eq 'developer driver registration')
        {
            if ($Failure -eq 'diagnostic') { $script:LASTEXITCODE = 1 }
            return
        }
        if (($args -join ' ') -ne 'developer driver loaded') { throw 'Unexpected probe.' }
        if ($Failure -eq 'race' -and $trace.Count) { throw 'Drivers changed.' }
        return (@{ Available = $Failure -ne 'unknown'; Modules = $modules } | ConvertTo-Json -Depth 4)
    }
    function Get-SetupCacheState { if ($Failure -ne 'detached') { return @{ Instance = 1 } } }
    function Get-FilterService { return $previousService }
    function Get-ClassFilters { return ,$volumeFilters }
    function UpdatePath { $trace.Add('path') }
    function Update-ApplicationRegistration { $trace.Add('register') }
    function Sync-SetupVolume { $trace.Add('sync') }
    function Get-SetupDrive { return 'X:' }
    function Native($Program, $Arguments)
    {
        if ($Program -ne $controller -or $Arguments[0] -ne '--managed-service-start') { throw 'Unexpected command.' }
        $trace.Add('start')
    }
    function Get-Service($Name)
    {
        if ($Name -ne 'QueueCache.ManagedDisks') { throw 'Unexpected service.' }
        $broker = [pscustomobject]@{}
        $broker | Add-Member ScriptMethod WaitForStatus {
            param($Status, $Timeout)
            if ($Status -ne 'Running' -or $Timeout.TotalSeconds -le 0) { throw 'Bad wait.' }
            $trace.Add('wait')
            if ($Failure -eq 'broker') { throw 'Service timeout.' }
        }
        $broker | Add-Member ScriptMethod Dispose {}
        return $broker
    }
    if ($Expected -eq 'failed')
    {
        Expect-Failure $updatePathTest 'Service timeout|Driver state changed'
        return
    }
    $result = @(& $updatePathTest)
    Assert-That ($result[-1] -eq $Expected) "Unexpected application update outcome ($Failure): $result"
    if ($Expected -eq 'full') { Assert-That ($trace.Count -eq 0) "Reused drivers for $Failure." }
    else { Assert-That (($trace -join ' ') -eq 'path register sync start wait') 'Application update did not restore the broker.' }
}
$start = $installer.IndexOf('    $hash = (Get-FileHash -LiteralPath $source).Hash')
$end = $installer.IndexOf('    $backup = "$stateRoot')
$updatePathTest = [scriptblock]::Create($installer.Substring($start, $end - $start).Replace('exit 0', 'return 0') + "return 'full'")
Test-ApplicationUpdate 'current' '0'
Test-ApplicationUpdate 'alone' '0'
foreach ($case in 'fresh','coverage','order','duplicate','filter','provider','lab','staged','binding','multiple','missing',
    'inf','cat','pending','diagnostic','unknown','detached')
{
    Test-ApplicationUpdate $case 'full'
}
Test-ApplicationUpdate 'race' 'failed'
Test-ApplicationUpdate 'broker' 'failed'

# R17. Only the no-filter result with an independently stopped driver skips
# QueueCache. Each loaded volume needs a completed flush after the filesystem.
Reset-Fixture
Invoke-Activation 3010 -Failure fresh
Assert-Trace 'fsX queryX: drivers activate hive fsX queryX: drivers'
$systemFlush = 'fsX queryX: flushX: queryX:'
Invoke-Activation 3010 -ControllerDrive 'Y:' -BackupDrive 'Z:'
Assert-Trace "fsY queryY: flushY: queryY: fsZ queryZ: flushZ: queryZ: $systemFlush activate hive $systemFlush"
foreach ($case in 'fsX', 'fsY', 'fsZ', 'query', 'ambiguous', 'unreadable', 'missing', 'faulted', 'flush0', 'unchanged',
    'reattach', 'remap', 'controller', 'backup', 'image')
{
    Reset-Fixture
    Invoke-Activation 41 -Failure $case -ControllerDrive 'Y:' -BackupDrive 'Z:'
    Assert-That ($trace -notcontains 'activate' -and -not $classKey.Changes -and -not $services.Service) "Activated after staging failure $case."
    Assert-That (($trace -contains 'resume') -eq ($case -ne 'controller')) "Wrong service state after staging failure $case."
}
Reset-Fixture
Invoke-Activation 41 -Failure hive1
Assert-That ($trace -notcontains 'resume') 'Started the service after activation began.'
Assert-Trace "$systemFlush activate hive hive $systemFlush"
Invoke-Activation 41 -Failure flush1
Assert-Trace "$systemFlush activate hive fsX queryX: flushX: hive $systemFlush"
Invoke-Activation 5 -Failure both
Assert-Trace "$systemFlush activate hive fsX queryX: flushX: hive fsX queryX: flushX:"
Invoke-Activation 5 { throw 'Volume flush failed' } -Failure hive2
Assert-Trace "$systemFlush activate hive fsX hive"
Invoke-Activation 5 { throw 'Volume flush failed' } -Failure rollbackFS
Assert-Trace "$systemFlush activate hive fsX hive fsX"
Invoke-Activation 5 -Failure changed
Assert-Trace "$systemFlush activate hive fsX queryX: hive fsX queryX:"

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

# PATH: other programs' entries and the value's type stay exactly as they are, and only a change is written.
$start = $installer.IndexOf('function UpdatePath')
. ([scriptblock]::Create($installer.Substring($start, $installer.IndexOf('. "$PSScriptRoot/Registration.ps1"') - $start)))
function Join-Path($Path, $ChildPath) { return "$Path\$ChildPath" }
function Test-Path-Update([string]$Before, [string]$Kind, [bool]$Remove, [string]$After, [int]$Writes)
{
    $script:environmentKey = [MemoryKey]::new()
    if ($Kind) { $environmentKey.SetValue('Path', $Before, $Kind) }
    $environmentKey.Changes = 0
    UpdatePath $Remove
    $expectedKind = if ($Kind) { $Kind } else { 'ExpandString' }
    Assert-That ($environmentKey.Values['Path'] -ceq $After -and $environmentKey.Changes -eq $Writes -and
        (-not $After -or "$($environmentKey.Kinds['Path'])" -eq $expectedKind)) "PATH '$Before' became '$($environmentKey.Values['Path'])' in $($environmentKey.Changes) writes."
}
$package = 'C:\Program Files\QueueCache'
$env:QC_FIXTURE = $package
$own = "$package\controller"
Test-Path-Update '%SystemRoot%\system32;%SystemRoot%;D:\Tools' 'ExpandString' $false "%SystemRoot%\system32;%SystemRoot%;D:\Tools;$own" 1
Test-Path-Update "%SystemRoot%;$own\;D:\Tools;" 'ExpandString' $false "%SystemRoot%;$own\;D:\Tools;" 0
Test-Path-Update "%SystemRoot%;%QC_FIXTURE%\controller" 'ExpandString' $false "%SystemRoot%;%QC_FIXTURE%\controller" 0
Test-Path-Update "%SystemRoot%;$own;D:\Tools" 'ExpandString' $true '%SystemRoot%;D:\Tools' 1
Test-Path-Update '%SystemRoot%;D:\Tools;' 'String' $true '%SystemRoot%;D:\Tools;' 0
Test-Path-Update 'D:\Tools' 'String' $false "D:\Tools;$own" 1
Test-Path-Update '' '' $false $own 1
$environmentKey.Unreadable = 'Path'
Expect-Failure { UpdatePath $false } 'could not be read'
Remove-Item Function:\Join-Path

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
