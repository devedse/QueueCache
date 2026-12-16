#Requires -Version 5.1
# Shared by setup and recovery. Paths are relative to HKLM, including the selected control set.
$volumeClass = 'Control\Class\{71a27cdd-812a-11d0-bec7-08002be2092f}'
$serviceKinds = [ordered]@{
    ImagePath = 'ExpandString'
    Group = 'String'
    LabAllowedDriverKey = 'String'
    Type = 'DWord'
    ErrorControl = 'DWord'
    ClassCoverage = 'DWord'
    Start = 'DWord'
}

function Open-RegistrationKey([string]$Path, [bool]$Writable = $false)
{
    $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($Path, $Writable)
    if ($null -eq $key) { throw "Cannot open HKLM\$Path." }
    return $key
}

# Only successful enumeration proves absence. GetValue can return its default on a read
# error. Reject that result and read ImagePath literally, even for an offline Windows tree.
function Read-RegistrationValue($Key, [string]$Name, [Microsoft.Win32.RegistryValueKind]$Kind)
{
    if ($Key.GetValueNames() -notcontains $Name) { return $null }
    if ($Key.GetValueKind($Name) -ne $Kind) { throw "Unexpected registry type for $Name (expected $Kind)." }
    $value = $Key.GetValue($Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
    if ($null -eq $value -or ($Kind -eq 'MultiString' -and $value -isnot [string[]]) -or
        ($Kind -eq 'DWord' -and $value -isnot [int]) -or
        ($Kind -in @('String', 'ExpandString') -and $value -isnot [string]))
    {
        throw "Cannot read $Name as $Kind."
    }
    # Keep a single REG_MULTI_SZ array even with zero or one entry in Windows PowerShell.
    return ,$value
}

function Set-RegistrationValue($Key, [string]$Name, [Microsoft.Win32.RegistryValueKind]$Kind, $Value)
{
    if ($null -eq $Value)
    {
        if ($Key.GetValueNames() -contains $Name) { $Key.DeleteValue($Name, $true) }
    }
    else
    {
        if ($Kind -eq 'DWord') { $Value = [int]$Value }
        $Key.SetValue($Name, $Value, $Kind)
    }
}

function Assert-FilterNames($Filters)
{
    foreach ($filter in $Filters)
    {
        if ($filter -isnot [string] -or [string]::IsNullOrWhiteSpace($filter) -or $filter.Contains([char]0))
        {
            throw 'Invalid UpperFilters entry.'
        }
    }
}

# Registry service names compare ordinally. PowerShell's culture-aware comparison
# can treat unrelated names as equal (for example, an embedded soft hyphen).
function Get-OtherClassFilters($Filters)
{
    foreach ($filter in $Filters)
    {
        if (-not [string]::Equals($filter, 'qcachelab', [StringComparison]::OrdinalIgnoreCase)) { $filter }
    }
}

function Test-QueueCacheFilter($Filters)
{
    foreach ($filter in $Filters)
    {
        if ([string]::Equals($filter, 'qcachelab', [StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    return $false
}

function Get-ClassFilters([string]$Root)
{
    $key = Open-RegistrationKey "$Root\$volumeClass"
    try
    {
        $filters = Read-RegistrationValue $key UpperFilters MultiString
        Assert-FilterNames $filters
        return ,$filters
    }
    finally { $key.Dispose() }
}

function Assert-FilterList($Actual, $Expected)
{
    if (($null -eq $Actual) -ne ($null -eq $Expected) -or $Actual.Count -ne $Expected.Count)
    {
        throw 'UpperFilters presence or entry count differs.'
    }
    for ($i = 0; $i -lt $Expected.Count; $i++)
    {
        if (-not [string]::Equals($Actual[$i], $Expected[$i], [StringComparison]::Ordinal))
        {
            throw "UpperFilters entry $i differs (including ordering)."
        }
    }
}

function Set-ClassFilters([string]$Root, $Before, $Expected)
{
    $key = Open-RegistrationKey "$Root\$volumeClass" $true
    try
    {
        Assert-FilterList (Read-RegistrationValue $key UpperFilters MultiString) $Before
        Set-RegistrationValue $key UpperFilters MultiString $Expected
    }
    finally { $key.Dispose() }
    Assert-FilterList (Get-ClassFilters $Root) $Expected
}

function Get-FilterService([string]$Root)
{
    $services = Open-RegistrationKey "$Root\Services"
    try
    {
        if ($services.GetSubKeyNames() -notcontains 'qcachelab') { return $null }
    }
    finally { $services.Dispose() }
    $key = Open-RegistrationKey "$Root\Services\qcachelab"
    try
    {
        $values = [ordered]@{}
        foreach ($name in $serviceKinds.Keys)
        {
            $values[$name] = Read-RegistrationValue $key $name $serviceKinds[$name]
        }
        return [pscustomobject]$values
    }
    finally { $key.Dispose() }
}

function Assert-FilterService([string]$Root, $Expected)
{
    $actual = Get-FilterService $Root
    if (($null -eq $actual) -ne ($null -eq $Expected)) { throw 'Unexpected qcachelab service presence.' }
    if ($null -eq $Expected) { return }
    foreach ($name in $serviceKinds.Keys)
    {
        $value = $Expected.$name
        if ($serviceKinds[$name] -eq 'DWord' -and $null -ne $value) { $value = [int]$value }
        if (-not [object]::Equals($actual.$name, $value))
        {
            throw "Service value $name differs."
        }
    }
}

# Check the complete v3 schema before treating a null as permission to delete anything.
function Assert-RegistrationTarget($Filters, $Service)
{
    Assert-FilterNames $Filters
    if ($null -eq $Service)
    {
        if (Test-QueueCacheFilter $Filters) { throw 'Cannot register a filter without its service.' }
        return
    }
    foreach ($name in $serviceKinds.Keys)
    {
        if (-not $Service.PSObject.Properties[$name]) { throw "Missing service field $name." }
        $value = $Service.$name
        if ($null -eq $value) { continue }
        if ($serviceKinds[$name] -eq 'DWord')
        {
            if (($value -isnot [int] -and $value -isnot [long]) -or $value -lt 0 -or $value -gt [int]::MaxValue)
            {
                throw "Invalid service DWORD $name."
            }
        }
        elseif ($value -isnot [string] -or $value.Contains([char]0)) { throw "Invalid service string $name." }
    }
    if ($Service.Type -ne 1 -or $Service.Start -notin 0..4 -or $Service.ErrorControl -notin 0..3 -or
        $Service.ImagePath -notmatch '^(\\SystemRoot\\)?System32\\drivers\\(qcachelab|QueueCache-[\w.-]+)\.sys\z' -or
        ((Test-QueueCacheFilter $Filters) -and $Service.Start -ne 0))
    {
        throw 'Unexpected qcachelab service or unsafe filter registration.'
    }
}

function Assert-PreviousDriver($Service)
{
    $driver = Join-Path $env:windir ($Service.ImagePath -replace '^\\SystemRoot\\', '')
    if (-not (Test-Path -LiteralPath $driver -PathType Leaf)) { throw "Previous driver missing: $driver." }
}

function Restore-PreviousRegistration([string]$Root, $Filters, $Service, [switch]$Offline)
{
    Assert-RegistrationTarget $Filters $Service
    if ($null -ne $Service -and -not $Offline) { Assert-PreviousDriver $Service }
    $current = Get-ClassFilters $Root
    # Refuse stale backups instead of overwriting another product's changes.
    Assert-FilterList @(Get-OtherClassFilters $current) @(Get-OtherClassFilters $Filters)
    $referenced = Test-QueueCacheFilter $Filters
    $existing = Get-FilterService $Root
    if ($existing) { Assert-RegistrationTarget $null $existing }
    # Remove and verify our reference BEFORE removing the service or restoring a non-boot
    # start. Conversely, never publish a restored reference until its service is verified.
    if (-not $referenced) { Set-ClassFilters $Root $current $Filters }
    if ($null -eq $Service)
    {
        if ($existing)
        {
            if ($Offline)
            {
                $parent = Open-RegistrationKey "$Root\Services" $true
                try { $parent.DeleteSubKeyTree('qcachelab') } finally { $parent.Dispose() }
            }
            else
            {
                & sc.exe delete qcachelab | Out-Host
                if ($LASTEXITCODE) { throw "Cannot delete qcachelab: exit $LASTEXITCODE." }
            }
        }
    }
    else
    {
        if ($existing) { $key = Open-RegistrationKey "$Root\Services\qcachelab" $true }
        else
        {
            $parent = Open-RegistrationKey "$Root\Services" $true
            try { $key = $parent.CreateSubKey('qcachelab') } finally { $parent.Dispose() }
        }
        try
        {
            foreach ($name in $serviceKinds.Keys)
            {
                Set-RegistrationValue $key $name $serviceKinds[$name] $Service.$name
            }
        }
        finally { $key.Dispose() }
    }
    Assert-FilterService $Root $Service
    if ($referenced) { Set-ClassFilters $Root $current $Filters }
    $key = Open-RegistrationKey $Root
    try { $key.Flush() } finally { $key.Dispose() }
    Assert-FilterList (Get-ClassFilters $Root) $Filters
    Assert-FilterService $Root $Service
}
