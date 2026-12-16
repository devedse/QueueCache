#Requires -Version 5.1
# Exercise the installer's Windows calls (declared in memory, without compiling C#) on one
# temporary file. Never run the installer or open a volume.
$ErrorActionPreference = 'Stop'
$tokens = $null; $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile(
    "$PSScriptRoot/../packaging/Install-Driver.ps1", [ref]$tokens, [ref]$errors)
if ($errors.Count)
{
    throw ($errors | Out-String)
}
# Add-Type compiles with csc.exe through temporary files, which failed in the installer's context on
# one PC (0.4.924.1, "A required privilege is not held by the client").
if ($ast.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Add-Type' }, $true).Count)
{
    throw 'Install-Driver.ps1 must not use Add-Type; declare Windows calls in New-SetupNative.'
}
$definitions = @($ast.FindAll({ param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in @('New-SetupNative', 'TestSigningActive', 'FlushVolume',
                'Get-SetupDrive', 'Get-SetupVolumeId', 'Get-WindowsPlatform', 'Get-PlatformRefusal', 'Get-SignatureFacts', 'Get-SignatureRefusal')
        }, $false))
if ($definitions.Count -ne 9)
{
    throw 'Expected the installer''s native declarations, test-signing check, volume identity and flush, platform check and signature checks.'
}
foreach ($definition in $definitions)
{
    . ([scriptblock]::Create($definition.Extent.Text))
}
$setupNative = New-SetupNative

# Read-only. Test signing is off on a CI runner and on in the lab; either way the query must succeed.
if ((TestSigningActive) -isnot [bool])
{
    throw 'TestSigningActive must return a Boolean.'
}

# Stabilization R13: the Windows this machine is, as setup reads it, against what Windows records elsewhere, and
# setup's decision for it: from Windows 11 24H2 (build 26100; CI runs Windows Server 2025, the same build) a lab
# package installs, and a production package only on a client edition.
$platform = Get-WindowsPlatform
$version = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$productType = @{ WinNT = 1; LanmanNT = 2; ServerNT = 3 }[(Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\ProductOptions').ProductType]
if ($platform.NativeMachine -ne 0x8664 -or $platform.Version.Major -ne 10 -or $platform.Version.Build -ne [int]$version.CurrentBuildNumber -or
    $platform.ProductType -ne $productType)
{
    throw "Setup read Windows as $($platform.Version), machine 0x$('{0:X4}' -f $platform.NativeMachine), product type $($platform.ProductType); Windows records build $($version.CurrentBuildNumber), product type $productType."
}
$supported = $platform.Version -ge [version]'10.0.26100'
if (($null -eq (Get-PlatformRefusal $platform 'lab')) -ne $supported -or
    ($null -eq (Get-PlatformRefusal $platform 'production')) -ne ($supported -and $productType -eq 1))
{
    throw "Unexpected platform decision for Windows $($platform.Version), product type $($productType): lab '$(Get-PlatformRefusal $platform 'lab')', production '$(Get-PlatformRefusal $platform 'production')'."
}
# A real signature (the .NET host, signed by Microsoft for code signing, not for drivers): its facts come from
# Windows, and setup refuses it for a production driver.
$signed = @(Get-Command dotnet -CommandType Application -ErrorAction Stop)[0].Source
$facts = Get-SignatureFacts $signed
if ($facts.Status -cne 'Valid' -or -not $facts.ChainBuilt -or @($facts.Chain).Count -lt 2 -or @($facts.Usages) -notcontains '1.3.6.1.5.5.7.3.3' -or
    (Get-SignatureRefusal 'dotnet' $facts) -notlike "dotnet is signed by *not with Microsoft's Windows hardware driver signature*")
{
    throw "Unexpected signature facts for $($signed): $($facts | ConvertTo-Json -Compress)"
}

# R17: resolve a file on the system drive without opening or flushing a volume.
$drive = Get-SetupDrive "$env:windir\System32\config\SYSTEM"
if ($drive -ne $env:SystemDrive -or -not (Get-SetupVolumeId $drive))
{
    throw 'Cannot identify the SYSTEM hive volume.'
}

# A letter without a volume: the Unicode path must reach CreateFileW and its Windows error the exception.
$used = @([IO.DriveInfo]::GetDrives() | ForEach-Object { $_.Name.Substring(0, 1).ToUpperInvariant() })
$letter = @([char[]](68..90) | ForEach-Object { [string]$_ } | Where-Object { $used -notcontains $_ })[0]
$code = $null
try
{
    FlushVolume $letter
}
catch [ComponentModel.Win32Exception]
{
    $code = $_.Exception.NativeErrorCode
    if ($_.Exception.Message -ne "Cannot open volume $($letter): to flush it")
    {
        throw "Unexpected message: $($_.Exception.Message)"
    }
}
if ($code -notin @(2, 3))
{
    throw "Opening missing volume $($letter): should fail with Windows error 2 or 3, not '$code'."
}

# FlushFileBuffers and CloseHandle on a new temporary file that is deleted when its handle closes.
$path = Join-Path ([IO.Path]::GetTempPath()) ('QueueCache-SetupNative-' + [guid]::NewGuid().ToString('N') + '.tmp')
# GENERIC_WRITE | DELETE, no sharing, CREATE_NEW, FILE_FLAG_DELETE_ON_CLOSE.
$handle = $setupNative::CreateFileW($path, [uint32]1073807360, 0, [IntPtr]::Zero, 1, [uint32]67108864, [IntPtr]::Zero)
if ($handle -eq [IntPtr]::new(-1))
{
    throw "Cannot create $path (Windows error $([Runtime.InteropServices.Marshal]::GetLastWin32Error()))."
}
try
{
    if (-not $setupNative::FlushFileBuffers($handle))
    {
        throw "Cannot flush $path (Windows error $([Runtime.InteropServices.Marshal]::GetLastWin32Error()))."
    }
}
finally
{
    if (-not $setupNative::CloseHandle($handle))
    {
        throw 'CloseHandle failed.'
    }
}
if (Test-Path -LiteralPath $path)
{
    throw "$path was not deleted when its handle closed."
}
Write-Host "Setup native calls passed in PowerShell $($PSVersionTable.PSVersion) (test signing active: $(TestSigningActive); Windows $($platform.Version), product type $($platform.ProductType))."
