#Requires -Version 5.1
# Exercise the actual installer verifier against one disposable HKCU key.
# Never import/run the installer or touch services, disks, or HKLM.
$ErrorActionPreference = 'Stop'
$tokens = $null; $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile(
    "$PSScriptRoot/../packaging/Install-Driver.ps1", [ref]$tokens, [ref]$errors)
if ($errors.Count)
{
    throw ($errors | Out-String)
}
$definitions = @($ast.FindAll({ param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in @('Get-QueueCacheClassFilters', 'Test-DriverRestartPending', 'Set-DriverRestartPending')
        }, $false))
if ($definitions.Count -ne 3)
{
    throw 'Expected installer filter-order and pending restart functions.'
}
foreach ($definition in $definitions)
{
    . ([scriptblock]::Create($definition.Extent.Text.Replace('::LocalMachine', '::CurrentUser')))
}

$testName = 'Software\QueueCache-RegistryTest-' + [guid]::NewGuid().ToString('N')
. "$PSScriptRoot/../packaging/Registration.ps1"
function Assert-RegistryMultiString($Expected)
{
    Assert-FilterList (Read-RegistrationValue $testKey UpperFilters MultiString) $Expected
}
$testKey = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($testName)
function Expect-Rejection([scriptblock]$Check)
{
    $rejected = $false
    try
    {
        & $Check
    }
    catch
    {
        $rejected = $true
    }
    if (-not $rejected)
    {
        throw 'Verifier accepted an invalid registry value.'
    }
}
try
{
    $restartKey = "$testName\Pending"
    try
    {
        if (Test-DriverRestartPending) { throw 'Unexpected restart marker before driver setup.' }
        Set-DriverRestartPending
        Set-DriverRestartPending
        if (-not (Test-DriverRestartPending)) { throw 'Missing restart marker on repeat install.' }
    }
    finally { [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey($restartKey, $false) }
    foreach ($case in @(
            @{ Before = @(); After = @('qcachelab') },
            @{ Before = @('volsnap'); After = @('volsnap', 'qcachelab') },
            @{ Before = @('qcachelab', 'volsnap'); After = @('volsnap', 'qcachelab') },
            @{ Before = @('volsnap', 'qcachelab'); After = @('volsnap', 'qcachelab') },
            @{ Before = @('other', 'volsnap', 'QCACHELAB', 'third', 'qcachelab'); After = @('other', 'volsnap', 'third', 'qcachelab') }
        ))
    {
        [string[]]$ordered = Get-QueueCacheClassFilters $case.Before
        if (($ordered -join '|') -cne ($case.After -join '|'))
        {
            throw 'Incorrect class-filter ordering.'
        }
        $testKey.SetValue('UpperFilters', $ordered, [Microsoft.Win32.RegistryValueKind]::MultiString)
        Assert-RegistryMultiString $case.After
    }
    foreach ($case in @(
            @{ Values = [string[]]@() },
            @{ Values = [string[]]@('qcachelab') },
            @{ Values = [string[]]@('partmgr', 'qcachelab') },
            @{ Values = [string[]]@('other-filter', 'partmgr', 'qcachelab') }
        ))
    {
        $testKey.SetValue('UpperFilters', $case.Values, [Microsoft.Win32.RegistryValueKind]::MultiString)
        Assert-RegistryMultiString $case.Values
    }
    $testKey.SetValue('UpperFilters', [string[]]@('partmgr', 'qcachelab'), [Microsoft.Win32.RegistryValueKind]::MultiString)
    Expect-Rejection { Assert-RegistryMultiString @('PARTMGR', 'QCACHELAB') }
    Expect-Rejection { Assert-RegistryMultiString @('qcachelab', 'partmgr') }
    Expect-Rejection { Assert-RegistryMultiString @('partmgr') }
    Expect-Rejection { Assert-RegistryMultiString @('partmgr', 'different') }
    # Regression: correct two-entry value must pass even if the old pipeline
    # comparison stringifies its one nested String[] element.
    $oldRead = @(Get-ItemPropertyValue "HKCU:\$testName" UpperFilters) -join '|'
    Write-Host "Old expression returned: $oldRead; corrected verifier passed."
    $testKey.SetValue('UpperFilters', 'qcachelab', [Microsoft.Win32.RegistryValueKind]::String)
    Expect-Rejection { Assert-RegistryMultiString @('qcachelab') }
    Set-RegistrationValue $testKey UpperFilters MultiString $null
    Assert-RegistryMultiString $null
    Expect-Rejection { Assert-RegistryMultiString @('qcachelab') }
    Write-Host "Registry verifier tests passed on PowerShell $($PSVersionTable.PSVersion). No disk registration changed."
}
finally
{
    $testKey.Dispose()
    # Exact GUID-named key created above, non-recursive deletion only.
    [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey($testName)
}
