#Requires -RunAsAdministrator
[CmdletBinding()]
param([switch]$Uninstall, [switch]$TrustTestCertificate)
$ErrorActionPreference = 'Stop'
$package = Split-Path $PSScriptRoot -Parent
$controller = Join-Path $package 'controller\qcache.exe'
$stateRoot = Join-Path $env:ProgramData 'QueueCache'
New-Item -ItemType Directory -Path "$stateRoot\Logs" -Force | Out-Null
$log = "$stateRoot\Logs\Setup-$(Get-Date -Format yyyyMMdd-HHmmss)-$PID.log"
Start-Transcript -Path $log | Out-Null
function Native([string]$Program, [string[]]$Arguments)
{
    & $Program @Arguments
    if ($LASTEXITCODE)
    {
        throw "$Program failed: $LASTEXITCODE"
    }
}
# The Windows functions setup calls, declared in memory with Reflection.Emit. Add-Type would compile
# C# with csc.exe through temporary files; on one PC (0.4.924.1, Windows 11 build 26300) that failed
# with "A required privilege is not held by the client", only when the installer ran this script.
function New-SetupNative
{
    $name = New-Object Reflection.AssemblyName 'QueueCacheSetupNative'
    $module = [Reflection.Emit.AssemblyBuilder]::DefineDynamicAssembly($name, [Reflection.Emit.AssemblyBuilderAccess]::Run).DefineDynamicModule($name.Name)
    $type = $module.DefineType('QueueCacheSetupNative', 'Public, Abstract, Sealed')
    $dllImport = [Runtime.InteropServices.DllImportAttribute]
    $fields = [Reflection.FieldInfo[]]@($dllImport.GetField('SetLastError'), $dllImport.GetField('CharSet'))
    $values = [object[]]@($true, [Runtime.InteropServices.CharSet]::Unicode)
    $declare = {
        param([string]$Dll, [string]$Function, [Type]$Return, [Type[]]$Parameters)
        $method = $type.DefineMethod($Function, 'Public, Static, PinvokeImpl', $Return, $Parameters)
        $method.SetCustomAttribute((New-Object Reflection.Emit.CustomAttributeBuilder($dllImport.GetConstructor([Type[]]@([string])), [object[]]@($Dll), $fields, $values)))
    }
    & $declare 'ntdll.dll' 'NtQuerySystemInformation' ([int]) @([int], [IntPtr], [uint32], [IntPtr])
    & $declare 'kernel32.dll' 'CreateFileW' ([IntPtr]) @([string], [uint32], [uint32], [IntPtr], [uint32], [uint32], [IntPtr])
    & $declare 'kernel32.dll' 'FlushFileBuffers' ([bool]) @([IntPtr])
    & $declare 'kernel32.dll' 'GetVolumeNameForVolumeMountPointW' ([bool]) @([string], [Text.StringBuilder], [uint32])
    & $declare 'advapi32.dll' 'RegFlushKey' ([int]) @([Microsoft.Win32.SafeHandles.SafeRegistryHandle])
    & $declare 'kernel32.dll' 'CloseHandle' ([bool]) @([IntPtr])
    & $declare 'ntdll.dll' 'RtlGetVersion' ([int]) @([IntPtr])
    & $declare 'kernel32.dll' 'GetCurrentProcess' ([IntPtr]) ([Type[]]@())
    & $declare 'kernel32.dll' 'IsWow64Process2' ([bool]) @([IntPtr], [IntPtr], [IntPtr])
    return $type.CreateType()
}
# Stabilization R13: the Windows this PC runs, from Windows itself. RtlGetVersion is not subject to
# compatibility shims (OSVERSIONINFOEXW: 284 bytes, version at 4, 8 and 12, product type at 282: 1 is a
# client edition). IsWow64Process2 names the native machine even to an x64 process that Arm64 Windows
# emulates, which can run this script but cannot load x64 drivers.
function Get-WindowsPlatform
{
    $info = [Runtime.InteropServices.Marshal]::AllocHGlobal(284)
    $machines = [Runtime.InteropServices.Marshal]::AllocHGlobal(4)
    try
    {
        [Runtime.InteropServices.Marshal]::Copy([byte[]]::new(284), 0, $info, 284)
        [Runtime.InteropServices.Marshal]::WriteInt32($info, 0, 284)
        $status = $setupNative::RtlGetVersion($info)
        if ($status -lt 0)
        {
            throw "Cannot query the Windows version: $status"
        }
        if (-not $setupNative::IsWow64Process2($setupNative::GetCurrentProcess(), $machines, [IntPtr]::Add($machines, 2)))
        {
            throw [ComponentModel.Win32Exception]::new([Runtime.InteropServices.Marshal]::GetLastWin32Error(), 'Cannot query the native machine type')
        }
        return [pscustomobject]@{
            NativeMachine = [int]([Runtime.InteropServices.Marshal]::ReadInt16($machines, 2)) -band 0xFFFF
            Version = [version]::new([Runtime.InteropServices.Marshal]::ReadInt32($info, 4), [Runtime.InteropServices.Marshal]::ReadInt32($info, 8),
                [Runtime.InteropServices.Marshal]::ReadInt32($info, 12))
            ProductType = [int][Runtime.InteropServices.Marshal]::ReadByte($info, 282)
        }
    }
    finally
    {
        [Runtime.InteropServices.Marshal]::FreeHGlobal($machines)
        [Runtime.InteropServices.Marshal]::FreeHGlobal($info)
    }
}
# Stabilization R13: why setup refuses this PC, or nothing. Every package needs native x64 Windows 11,
# version 24H2 (build 26100) or later: the drivers are x64 and their catalogs are made for 24H2 and
# 25H2 (Inf2Cat 10_GE_X64, 10_25H2_X64), and no older Windows has been tested. A production package
# also needs a client edition: Microsoft's attestation signing covers Windows client editions only, and
# Windows Server 2016 and later loads only HLK-tested, dashboard-signed drivers; a filter that cannot
# load would stop every volume from starting. A test-signed lab package may run on Windows Server, for
# testing only. packaging/QueueCache.iss checks the same before it copies anything.
function Get-PlatformRefusal($Platform, [string]$Signing)
{
    if ($Platform.NativeMachine -ne 0x8664)
    {
        $machine = switch ($Platform.NativeMachine)
        {
            0xAA64 { 'Arm64' }
            0x014C { '32-bit x86' }
            default { 'machine type 0x{0:X4}' -f $Platform.NativeMachine }
        }
        return "QueueCache's drivers need native x64 Windows. This PC runs $machine Windows, which can run x64 programs in emulation but cannot load x64 drivers."
    }
    if ($Platform.Version -lt [version]'10.0.26100')
    {
        return "QueueCache needs Windows 11 version 24H2 (build 26100) or later. This PC runs Windows $($Platform.Version)."
    }
    if ($Platform.ProductType -ne 1 -and $Signing -cne 'lab')
    {
        return 'This QueueCache build is signed for Windows 11 client editions (Home, Pro, Enterprise, Education). Windows Server does not load drivers signed that way.'
    }
    return $null
}
# Stabilization R13: the package names its trust path in build-info.json (signing, written by the build);
# setup never guesses it. lab: test-signed Lab drivers (build/Sign-Lab.ps1). production: Distribution
# drivers signed by Microsoft (build/Assemble-ProductionPackage.ps1). Anything else, or the other
# variant, is refused.
function Get-PackageSigning($Metadata)
{
    $signing = [string]$Metadata.signing
    $variant = if ($signing -ceq 'lab') { 'Lab' } elseif ($signing -ceq 'production') { 'Distribution' } else { '' }
    if (-not $variant)
    {
        throw "This package records signing '$signing'. Setup installs only lab or production packages."
    }
    if ([string]$Metadata.variant -cne $variant -or -not $Metadata.driverSigned)
    {
        throw "A $signing package must hold signed $variant drivers. Its build-info.json records variant '$($Metadata.variant)', signed: $($Metadata.driverSigned)."
    }
    if ([string]$Metadata.version -notmatch '^\d+\.\d+\.\d+\.\d+$' -or (Get-PackageDriverVersion $Metadata) -notmatch '^\d+\.\d+\.\d+\.\d+$')
    {
        throw 'Invalid driver version.'
    }
    return $signing
}
# The drivers' own version. A production package can reuse drivers Microsoft signed for an earlier build of the
# same driver sources (build/Assemble-ProductionPackage.ps1 checks they did not change), so it records them as
# driverVersion; without it, as in every lab package, the drivers are the package's version.
function Get-PackageDriverVersion($Metadata)
{
    if ($Metadata.PSObject.Properties['driverVersion'])
    {
        return [string]$Metadata.driverVersion
    }
    return [string]$Metadata.version
}
function Get-DriverVersionInfo([string]$Path)
{
    return (Get-Item -LiteralPath $Path).VersionInfo
}
# Each driver records its variant and version in its version resource (build/Test-DriverVariant.ps1):
# both must be the package's, so a mixed or stale set is refused.
function Assert-PackageDrivers([string]$Package, $Metadata)
{
    $driverVersion = Get-PackageDriverVersion $Metadata
    foreach ($path in @((Join-Path (Join-Path $Package 'driver') 'qcachelab.sys'), (Join-Path (Join-Path $Package 'ramdisk') 'qcramdisk.sys')))
    {
        $info = Get-DriverVersionInfo $path
        if ($info.Comments -cne "QueueCache variant $($Metadata.variant)" -or $info.FileVersion -cne $driverVersion)
        {
            throw "$(Split-Path $path -Leaf) is not this package's $($Metadata.variant) driver $($driverVersion): it records '$($info.Comments)', version $($info.FileVersion)."
        }
    }
}
# Stabilization R13: the layout of a PE image as its Authenticode digest uses it (Microsoft's Windows
# Authenticode Portable Executable Signature Format): every byte except the checksum, the certificate
# table's directory entry and the table itself, with the sections in file order. Signing changes only
# those, so a signed driver, its catalog and the submitted binary share this digest. Throws for anything
# but a well-formed PE whose certificate table, if any, is last.
function Get-PeLayout([byte[]]$Image)
{
    $invalid = 'Not a well-formed PE image.'
    if ($Image.Length -lt 64 -or $Image[0] -ne 0x4D -or $Image[1] -ne 0x5A)
    {
        throw $invalid
    }
    $pe = [long][BitConverter]::ToInt32($Image, 0x3C)
    if ($pe -lt 64 -or $pe + 24 -gt $Image.Length -or [BitConverter]::ToUInt32($Image, [int]$pe) -ne 0x4550)
    {
        throw $invalid
    }
    $sections = [long][BitConverter]::ToUInt16($Image, [int]$pe + 6)
    $optionalSize = [long][BitConverter]::ToUInt16($Image, [int]$pe + 20)
    $optional = $pe + 24
    if ($optional + 2 -gt $Image.Length)
    {
        throw $invalid
    }
    $magic = [BitConverter]::ToUInt16($Image, [int]$optional)
    $directories = if ($magic -eq 0x20B) { 112 } elseif ($magic -eq 0x10B) { 96 } else { 0 }
    if (-not $directories -or $optionalSize -lt $directories + 5 * 8 -or $optional + $optionalSize -gt $Image.Length -or
        [BitConverter]::ToUInt32($Image, [int]($optional + $directories - 4)) -lt 5)
    {
        throw $invalid
    }
    $checksum = $optional + 64
    $entry = $optional + $directories + 4 * 8
    $certificateOffset = [long][BitConverter]::ToUInt32($Image, [int]$entry)
    $certificateSize = [long][BitConverter]::ToUInt32($Image, [int]$entry + 4)
    $headers = [long][BitConverter]::ToUInt32($Image, [int]$optional + 60)
    $table = $optional + $optionalSize
    if ($headers -gt $Image.Length -or $headers -lt $table + 40 * $sections)
    {
        throw $invalid
    }
    $end = [long]$Image.Length
    if ($certificateSize)
    {
        if ($certificateOffset + $certificateSize -ne $Image.Length -or $certificateOffset -lt $headers)
        {
            throw 'The certificate table of the PE image is not at its end.'
        }
        $end = $certificateOffset
    }
    elseif ($certificateOffset)
    {
        throw $invalid
    }
    $ranges = [Collections.Generic.List[object]]::new()
    $ranges.Add(@(0, $checksum))
    $ranges.Add(@(($checksum + 4), ($entry - $checksum - 4)))
    $ranges.Add(@(($entry + 8), ($headers - $entry - 8)))
    $raw = @(for ($index = 0; $index -lt $sections; $index++)
        {
            $header = [int]($table + 40 * $index)
            [pscustomobject]@{ Size = [long][BitConverter]::ToUInt32($Image, $header + 16); Offset = [long][BitConverter]::ToUInt32($Image, $header + 20) }
        })
    $hashed = $headers
    foreach ($section in @($raw | Where-Object { $_.Size } | Sort-Object Offset))
    {
        if ($section.Offset + $section.Size -gt $end)
        {
            throw $invalid
        }
        $ranges.Add(@($section.Offset, $section.Size))
        $hashed += $section.Size
    }
    # Whatever follows the sections, without the certificate table.
    if ($end -gt $hashed)
    {
        $ranges.Add(@($hashed, ($end - $hashed)))
    }
    return [pscustomobject]@{ Ranges = $ranges; CertificateOffset = $certificateOffset; CertificateSize = $certificateSize }
}
function New-DigestAlgorithm([string]$Algorithm)
{
    if ($Algorithm -ceq 'SHA256') { return [Security.Cryptography.SHA256]::Create() }
    if ($Algorithm -ceq 'SHA1') { return [Security.Cryptography.SHA1]::Create() }
    throw "Unsupported digest $Algorithm."
}
function Get-PeImageDigest([byte[]]$Image, [string]$Algorithm = 'SHA256')
{
    $layout = Get-PeLayout $Image
    $digest = New-DigestAlgorithm $Algorithm
    try
    {
        foreach ($range in $layout.Ranges)
        {
            if ($range[1] -gt 0)
            {
                $null = $digest.TransformBlock($Image, [int]$range[0], [int]$range[1], $null, 0)
            }
        }
        $null = $digest.TransformFinalBlock([byte[]]::new(0), 0, 0)
        return , $digest.Hash
    }
    finally
    {
        $digest.Dispose()
    }
}
# R13a: a missing/old controller or incomplete answer must never pass. No SDK or
# compilation at install time. Omit the catalog only for the file's own signature.
function Get-SignatureFacts([string]$Controller, [string]$Path, [string]$Catalog)
{
    $Path = [IO.Path]::GetFullPath($Path)
    if ($Catalog) { $Catalog = [IO.Path]::GetFullPath($Catalog) }
    $arguments = @('--verify-driver-signature', $Path)
    if ($Catalog) { $arguments += $Catalog }
    $reply = & $Controller @arguments
    $code = $LASTEXITCODE
    if ($code -ne 0 -or $reply -isnot [string])
    {
        $reason = ''
        if ($reply -is [string]) { try { $reason = " $(($reply | ConvertFrom-Json).Error)" } catch { } }
        throw "Windows driver verification failed for $Path (catalog '$Catalog', exit $code).$reason"
    }
    $facts = $reply | ConvertFrom-Json
    if ($facts -isnot [pscustomobject] -or $facts.Path -cne $Path -or [string]$facts.Catalog -cne $Catalog -or
        ($Catalog -and [string]$facts.MemberTag -cnotmatch '^[0-9A-F]{64}$') -or (-not $Catalog -and $facts.MemberTag) -or
        -not $facts.VerifiedAsOfUtc -or $facts.RevocationChecked -isnot [bool])
    {
        throw "Invalid driver verification result for $Path (catalog '$Catalog')."
    }
    return $facts
}
# Stabilization R13: why a production file's signature is refused, or nothing. It must be valid on this
# PC, issued for Windows hardware drivers (Microsoft's dashboard signing: 1.3.6.1.4.1.311.10.3.5 for
# HLK-tested drivers, .1 for attestation) and chain to Microsoft Root Certificate Authority 2010 (SHA-1
# thumbprint 3B1EFD3A...), as Windows needs to load it without test signing. A lab certificate fails,
# even one this PC trusts. If Microsoft moves driver signing to another root, update this list.
function Get-SignatureRefusal([string]$Name, $Facts)
{
    $driverSigning = @('1.3.6.1.4.1.311.10.3.5', '1.3.6.1.4.1.311.10.3.5.1')
    $roots = @('3B1EFD3A66EA28B16697394703A72CA340A05BD5')
    if ($Facts.Status -isnot [string] -or $Facts.Status -cne 'Valid')
    {
        return "$Name is not validly signed on this PC (signature status $($Facts.Status)). A production package needs Microsoft's driver signature."
    }
    if (-not @($Facts.Usages | Where-Object { $driverSigning -contains $_ }).Count)
    {
        return "$Name is signed by '$($Facts.Subject)', not with Microsoft's Windows hardware driver signature (its key usages: $(@($Facts.Usages) -join ', '))."
    }
    $chain = @($Facts.Chain)
    if ($chain.Count -lt 2 -or -not $Facts.Thumbprint -or $Facts.Thumbprint -ne $chain[0] -or $roots -notcontains $chain[$chain.Count - 1])
    {
        return "$Name's signature does not chain to Microsoft Root Certificate Authority 2010 on this PC (chain: $($chain -join ' > '))."
    }
    return $null
}
# R13a: verify both embedded signatures and both members independently. Keep the
# inputs open read-only across the four transactions. Return their actual signers
# for the assembly record, without querying signature information a second time.
# revocationChecked is false when Windows could not find out whether a certificate was
# withdrawn, as on a PC without internet access; a known revocation is refused.
function Assert-ProductionDrivers([string]$Package)
{
    $verifier = Join-Path $Package 'controller/qcache.exe'
    foreach ($driver in @(@('driver', 'qcachelab'), @('ramdisk', 'qcramdisk')))
    {
        $base = Join-Path (Join-Path $Package $driver[0]) $driver[1]
        $locks = @()
        try
        {
            foreach ($extension in @('sys', 'inf', 'cat'))
            {
                if (-not (Test-Path -LiteralPath "$base.$extension" -PathType Leaf))
                {
                    throw "The production package has no $($driver[0])\$($driver[1]).$extension."
                }
                $locks += [IO.File]::OpenRead("$base.$extension")
            }
            if (-not (Get-PeLayout ([IO.File]::ReadAllBytes("$base.sys"))).CertificateSize)
            {
                throw "$($driver[1]).sys has no embedded signature."
            }
            foreach ($check in @(@('sys', ''), @('cat', ''), @('sys', "$base.cat"), @('inf', "$base.cat")))
            {
                $path = "$base.$($check[0])"
                $facts = Get-SignatureFacts $verifier $path $check[1]
                $refusal = Get-SignatureRefusal (Split-Path $path -Leaf) $facts
                if ($refusal) { throw $refusal }
                [ordered]@{ path = "$($driver[0])/$($driver[1]).$($check[0])"; status = $facts.Status
                    catalog = $(if ($check[1]) { "$($driver[0])/$($driver[1]).cat" }); memberTag = $facts.MemberTag
                    signer = $facts.Subject; thumbprint = $facts.Thumbprint; usages = @($facts.Usages)
                    chain = @($facts.Chain); verifiedAsOfUtc = $facts.VerifiedAsOfUtc
                    revocationChecked = $facts.RevocationChecked }
            }
        }
        finally
        {
            foreach ($stream in $locks) { $stream.Dispose() }
        }
    }
}
# Active Code Integrity (SYSTEM_CODEINTEGRITY_INFORMATION: Length, then options; 2 = test signing).
function TestSigningActive
{
    $info = [Runtime.InteropServices.Marshal]::AllocHGlobal(8)
    try
    {
        [Runtime.InteropServices.Marshal]::WriteInt32($info, 0, 8)
        [Runtime.InteropServices.Marshal]::WriteInt32($info, 4, 0)
        $status = $setupNative::NtQuerySystemInformation(103, $info, 8, [IntPtr]::Zero)
        if ($status -lt 0)
        {
            throw "Cannot query active Code Integrity: $status"
        }
        return ([Runtime.InteropServices.Marshal]::ReadInt32($info, 4) -band 2) -ne 0
    }
    finally
    {
        [Runtime.InteropServices.Marshal]::FreeHGlobal($info)
    }
}
# What Write-VolumeCache does, without the Storage WMI provider (which may list no volume for C:).
function FlushVolume([string]$Letter)
{
    # GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, OPEN_EXISTING.
    $handle = $setupNative::CreateFileW("\\.\$($Letter):", [uint32]3221225472, 3, [IntPtr]::Zero, 3, 0, [IntPtr]::Zero)
    $code = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
    if ($handle -eq [IntPtr]::new(-1))
    {
        throw [ComponentModel.Win32Exception]::new($code, "Cannot open volume $($Letter): to flush it")
    }
    try
    {
        $flushed = $setupNative::FlushFileBuffers($handle)
        $code = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
        if (-not $flushed)
        {
            throw [ComponentModel.Win32Exception]::new($code, "Cannot flush volume $($Letter):")
        }
    }
    finally
    {
        $setupNative::CloseHandle($handle) | Out-Null
    }
}
# The desktop app needs administrator rights, which Windows' Run key silently skips; a scheduled
# task can start it elevated at sign-in. It starts in the notification area (--tray). Settings
# turns the task on or off; an update keeps that choice.
$signInTask = 'QueueCache-SignIn'
function Register-SignInTask
{
    $existing = Get-ScheduledTask -TaskName $signInTask -ErrorAction SilentlyContinue
    $enabled = -not $existing -or $existing.Settings.Enabled
    $desktop = Join-Path $package 'desktop\QueueCache.Desktop.exe'
    $action = New-ScheduledTaskAction -Execute $desktop -Argument '--tray'
    $trigger = New-ScheduledTaskTrigger -AtLogOn
    # Any administrator who signs in, elevated without a prompt (S-1-5-32-544 = Administrators).
    $principal = New-ScheduledTaskPrincipal -GroupId 'S-1-5-32-544' -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -Priority 4
    $settings.Enabled = $enabled
    Register-ScheduledTask -TaskName $signInTask -Action $action -Trigger $trigger -Principal $principal -Settings $settings `
        -Description 'Starts QueueCache in the notification area when you sign in. Turn off in QueueCache Settings.' -Force | Out-Null
    Write-Output "Sign-in task registered ($(if ($enabled) { 'on' } else { 'off, as chosen before' }))."
}
function UpdatePath([bool]$Remove)
{
    $entry = Join-Path $package 'controller'
    # .NET's Get/SetEnvironmentVariable would store every %VARIABLE% of other programs expanded. Keep their
    # entries and the value's type as they are. Setup tells running programs about the change (ChangesEnvironment).
    $key = Open-RegistrationKey 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment' $true
    try
    {
        $present = $key.GetValueNames() -contains 'Path'
        $kind = if ($present) { $key.GetValueKind('Path') } else { [Microsoft.Win32.RegistryValueKind]::ExpandString }
        $path = if ($present) { $key.GetValue('Path', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) } else { '' }
        if ($path -isnot [string]) { throw 'The system PATH could not be read; it was not changed.' }
        $parts = @($path -split ';')
        $others = @($parts | Where-Object { [Environment]::ExpandEnvironmentVariables($_).TrimEnd('\') -ine $entry.TrimEnd('\') })
        if ($Remove -or $others.Count -eq $parts.Count)
        {
            if (-not $Remove) { $others = @($others | Where-Object { $_ }) + $entry }
            $updated = $others -join ';'
            if ($updated -cne $path) { $key.SetValue('Path', $updated, $kind) }
        }
    }
    finally { $key.Dispose() }
}
. "$PSScriptRoot/Registration.ps1"
$controlSet = 'SYSTEM\CurrentControlSet'
# R17: the controller addresses drive letters. Never flush the apparent drive of
# a junction, mounted folder or other redirected path in place of its actual host.
function Get-SetupDrive([string]$Path)
{
    if ($Path -notmatch '^[A-Za-z]:\\' -or [IO.DriveInfo]::new($Path.Substring(0, 3)).DriveType -ne 'Fixed')
    {
        throw "Setup needs a local fixed drive for $Path."
    }
    for ($item = [IO.Path]::GetFullPath($Path); $item; $item = [IO.Path]::GetDirectoryName($item))
    {
        if ([IO.File]::GetAttributes($item) -band [IO.FileAttributes]::ReparsePoint)
        {
            throw "Cannot verify the storage behind a reparse point: $item."
        }
    }
    return $Path.Substring(0, 2).ToUpperInvariant()
}
function Get-SetupVolumeId([string]$Drive)
{
    $name = [Text.StringBuilder]::new(64)
    if (-not $setupNative::GetVolumeNameForVolumeMountPointW("$Drive\", $name, $name.Capacity) -or
        $name.ToString() -notmatch '^\\\\\?\\Volume\{[0-9a-f-]{36}\}\\\z')
    {
        throw "Cannot identify setup volume $Drive."
    }
    return $name.ToString()
}
function Assert-FilterStopped
{
    # Get-Service can omit drivers. A failed query or a transition is not evidence of absence.
    $drivers = [System.ServiceProcess.ServiceController]::GetDevices()
    try
    {
        foreach ($driver in $drivers)
        {
            if ($driver.ServiceName -eq 'qcachelab' -and $driver.Status -ne 'Stopped')
            {
                throw 'QueueCache may be loaded but did not answer the volume query.'
            }
        }
    }
    finally { foreach ($driver in $drivers) { $driver.Dispose() } }
}
function Get-SetupCacheState([string]$Drive)
{
    $json = & $controller cache-status $Drive --json
    if ($LASTEXITCODE -eq 4 -and $null -eq $json)
    {
        Assert-FilterStopped
        return $null
    }
    if ($LASTEXITCODE -ne 0) { throw "Cannot query QueueCache on $Drive (exit $LASTEXITCODE)." }
    $state = ($json -join "`n") | ConvertFrom-Json
    foreach ($field in 'Faulted', 'Removed', 'Suspended')
    {
        if ($state.$field -isnot [bool] -or $state.$field) { throw "Cannot confirm QueueCache $field is clear on $Drive." }
    }
    foreach ($field in 'Instance', 'Flushes', 'LastError')
    {
        if (($state.$field -isnot [int] -and $state.$field -isnot [long]) -or $state.$field -lt 0)
        {
            throw "Invalid QueueCache $field on $Drive."
        }
    }
    if ($state.Instance -eq 0 -or $state.LastError -ne 0) { throw "Unverified or faulted QueueCache on $Drive." }
    return $state
}
function Sync-SetupVolume([string]$Drive)
{
    $id = Get-SetupVolumeId $Drive
    if ($setupVolumes.ContainsKey($Drive) -and $setupVolumes[$Drive].Id -ne $id) { throw "Volume changed at $Drive." }
    FlushVolume $Drive.Substring(0, 1)
    # Fast may acknowledge the filesystem flush from RAM. Always issue the explicit
    # barrier to an answering filter, even if paused. New writes may follow it.
    $before = Get-SetupCacheState $Drive
    if ($setupVolumes.ContainsKey($Drive) -and $setupVolumes[$Drive].Instance -ne $before.Instance)
    {
        throw "QueueCache attachment changed on $Drive."
    }
    $setupVolumes[$Drive] = @{ Id = $id; Instance = $before.Instance }
    if ($null -ne $before)
    {
        $result = & $controller flush $Drive
        if ($LASTEXITCODE -ne 0 -or -not $result) { throw "QueueCache flush failed on $Drive (exit $LASTEXITCODE)." }
        $after = Get-SetupCacheState $Drive
        if ($after.Instance -ne $before.Instance -or $after.Flushes -le $before.Flushes)
        {
            throw "Cannot verify a completed QueueCache flush on $Drive."
        }
        Write-Output "$Drive filesystem flushed, QueueCache flushes $($before.Flushes) -> $($after.Flushes)."
    }
    else { Write-Output "$Drive filesystem flushed, no QueueCache driver loaded." }
    if ((Get-SetupVolumeId $Drive) -ne $id) { throw "Volume changed while flushing $Drive." }
}
function Sync-BootRegistration($Filters, $Service)
{
    # RegistryKey.Flush on a newly opened key may do nothing and does not
    # report RegFlushKey's return code. Check Windows' result before the volume.
    $key = Open-RegistrationKey 'SYSTEM'
    try { $code = $setupNative::RegFlushKey($key.Handle) } finally { $key.Dispose() }
    if ($code -ne 0) { throw [ComponentModel.Win32Exception]::new($code, 'Cannot flush the SYSTEM hive') }
    Sync-SetupVolume $systemDrive
    Assert-FilterList (Get-ClassFilters $controlSet) $Filters
    Assert-FilterService $controlSet $Service
}
function Get-QueueCacheClassFilters([string[]]$Existing)
{
    # QueueCache filters volumes. UpperFilters are attached in list order (last
    # entry is highest): QueueCache is last, directly below the file system, so it
    # sees file-system requests (and its own management requests on a volume handle)
    # first, and its write-back passes through snapshots (volsnap) and the Volume
    # class lower filters (BitLocker, ReadyBoost) below it. Move only our entry;
    # preserve the relative order of every other filter.
    $others = @(Get-OtherClassFilters $Existing)
    return [string[]]($others + 'qcachelab')
}
function Remove-QueueCacheClassFilter($Before, $Service)
{
    Assert-FilterService $controlSet $Service
    $remaining = $Before
    if (Test-QueueCacheFilter $Before)
    {
        $remaining = [string[]]@(Get-OtherClassFilters $Before)
        if (-not $remaining.Count) { $remaining = $null }
        Set-ClassFilters $controlSet $Before $remaining
    }
    else { Assert-FilterList (Get-ClassFilters $controlSet) $remaining }
    if ($Service)
    {
        # The loaded driver and binary stay in place. Only stop boot loading once the
        # complete list, including removal of the last entry, has been read back.
        Native sc.exe @('config', 'qcachelab', 'start=', 'demand')
        $Service.Start = 3
    }
    Assert-FilterService $controlSet $Service
    Assert-FilterList (Get-ClassFilters $controlSet) $remaining
}
# A repair can register the very same file for the next boot. Paths and hashes alone
# would then hide a pending restart on a second install. This key lasts for this boot.
$restartKey = 'SOFTWARE\QueueCacheDriverRestartPending'
function Test-DriverRestartPending
{
    $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($restartKey)
    if ($null -eq $key) { return $false }
    $key.Dispose()
    return $true
}
function Set-DriverRestartPending
{
    $key = [Microsoft.Win32.Registry]::LocalMachine.CreateSubKey($restartKey,
        [Microsoft.Win32.RegistryKeyPermissionCheck]::ReadWriteSubTree, [Microsoft.Win32.RegistryOptions]::Volatile)
    $key.Dispose()
}
function Get-RamProviderPath
{
    $adapters = @(Get-CimInstance Win32_PnPEntity -Filter "Service='qcramdisk'")
    if ($adapters.Count -ne 1 -or $adapters[0].HardwareID -notcontains 'ROOT\QueueCacheRamDisk' -or
        $adapters[0].Present -ne $true -or $adapters[0].Status -ne 'OK' -or $adapters[0].ConfigManagerErrorCode -ne 0)
    {
        throw 'Cannot confirm one healthy RAM disk adapter.'
    }
    $key = Open-RegistrationKey "$controlSet\Services\qcramdisk"
    try
    {
        if ((Read-RegistrationValue $key Type DWord) -ne 1 -or (Read-RegistrationValue $key Start DWord) -ne 3 -or
            (Read-RegistrationValue $key Group String) -ne 'SCSI Miniport' -or
            (Read-RegistrationValue $key DependOnService MultiString) -notcontains 'qcachelab')
        {
            throw 'Unexpected RAM provider registration.'
        }
        $path = Read-RegistrationValue $key ImagePath ExpandString
        if ($path -notmatch '^(\\SystemRoot\\)?System32\\DriverStore\\FileRepository\\qcramdisk\.inf_amd64_[0-9a-f]+\\qcramdisk\.sys\z')
        {
            throw 'Unexpected RAM provider path.'
        }
        return $path -replace '^\\SystemRoot\\', ''
    }
    finally { $key.Dispose() }
}
function Test-CurrentDrivers($Service, $Filters, [string]$FilterHash)
{
    if ($null -eq $Service) { return $false }
    try
    {
        if (Test-DriverRestartPending) { throw 'A previous installation still requires a restart.' }
        Assert-FilterList $Filters ([string[]](Get-QueueCacheClassFilters $Filters))
        if ($Service.Start -ne 0 -or $Service.Group -ne 'Filter' -or $Service.ClassCoverage -ne 1 -or
            $Service.ImagePath -notmatch ('\\QueueCache-\d+\.\d+\.\d+\.\d+-' + $FilterHash.Substring(0,12) + '\.sys\z'))
        {
            throw 'The boot filter registration or image differs.'
        }
        # The controller checks disk-class leftovers and diagnostic overrides as well.
        $null = & $controller developer driver registration
        if ($LASTEXITCODE -ne 0) { throw 'Filter registration check failed.' }
        $filter = "$env:windir\$($Service.ImagePath -replace '^\\SystemRoot\\', '')"
        $provider = "$env:windir\$(Get-RamProviderPath)"
        $json = & $controller developer driver loaded
        if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect loaded drivers.' }
        $loaded = ($json -join [Environment]::NewLine) | ConvertFrom-Json
        if ($loaded.Available -isnot [bool] -or -not $loaded.Available -or $loaded.Modules.Count -ne 2) { throw 'Expected both loaded drivers.' }
        $providerHash = (Get-FileHash -LiteralPath "$package\ramdisk\qcramdisk.sys").Hash
        foreach ($path in $filter, $provider)
        {
            $expected = if ($path -eq $filter) { $FilterHash } else { $providerHash }
            $found = @($loaded.Modules | Where-Object { [string]::Equals($_.FilePath, $path, [StringComparison]::OrdinalIgnoreCase) })
            if ($found.Count -ne 1 -or $found[0].FileError -or $expected -notmatch '^[0-9a-f]{64}\z' -or
                $found[0].FileSha256 -ne $expected -or $found[0].Variant -cne $metadata.variant)
            {
                throw "Loaded driver does not match the package and registration: $path"
            }
        }
        foreach ($suffix in 'inf', 'cat')
        {
            $installed = [IO.Path]::ChangeExtension($provider, $suffix)
            if ((Get-FileHash -LiteralPath $installed).Hash -ne (Get-FileHash -LiteralPath "$package\ramdisk\qcramdisk.$suffix").Hash)
            {
                throw "RAM provider package differs: $installed"
            }
        }
        if ($null -eq (Get-SetupCacheState $env:SystemDrive)) { throw 'No system volume filter.' }
        return $true
    }
    catch
    {
        Write-Host "Using full driver setup: $($_.Exception.Message)"
        return $false
    }
}
function Update-ApplicationRegistration
{
    Native $controller @('--managed-service-install')
    Unregister-ScheduledTask -TaskName 'QueueCache-Restore' -Confirm:$false -ErrorAction SilentlyContinue
    Register-SignInTask
}
function Resume-ManagedService
{
    Native $controller @('--managed-service-start')
    $broker = Get-Service -Name 'QueueCache.ManagedDisks'
    try { $broker.WaitForStatus('Running', [TimeSpan]::FromMinutes(3)) }
    finally { $broker.Dispose() }
}
$activating = $false
try
{
    if (-not [Environment]::Is64BitProcess)
    {
        throw '64-bit setup is required.'
    }
    if (-not $Uninstall)
    {
        # Stabilization R13: which package this is and whether this PC can run it, before anything else.
        # The platform check does not apply to removal.
        $metadata = Get-Content "$package\build-info.json" -Raw | ConvertFrom-Json
        $signing = Get-PackageSigning $metadata
        $setupNative = New-SetupNative
        $platform = Get-WindowsPlatform
        Write-Output "Windows $($platform.Version), native machine 0x$('{0:X4}' -f $platform.NativeMachine), product type $($platform.ProductType); $signing package $($metadata.version), drivers $(Get-PackageDriverVersion $metadata)."
        $refusal = Get-PlatformRefusal $platform $signing
        if ($refusal)
        {
            throw $refusal
        }
        if ($platform.ProductType -ne 1)
        {
            Write-Output 'Windows Server: this test-signed lab build installs for testing only. Windows Server is not a supported platform.'
        }
        if ($signing -ceq 'production' -and $TrustTestCertificate)
        {
            throw '-TrustTestCertificate (setup /TRUSTTESTCERTIFICATE) is for test-signed lab builds. This production build never trusts a certificate.'
        }
    }
    Native $controller @('--managed-update-preflight')
    if ($Uninstall)
    {
        $volumeFilters = Get-ClassFilters $controlSet
        $previousService = Get-FilterService $controlSet
        Assert-RegistrationTarget $volumeFilters $previousService
        Native $controller @('--managed-service-remove')
        Native $controller @('--managed-provider-remove')
        $volumeInstalled = Test-QueueCacheFilter $volumeFilters
        if ($volumeInstalled)
        {
            # Driver remains loaded until reboot. Do not remove its service or binary.
            # Only lettered volumes can have caching enabled; drain and disable each one
            # with a cache. Exit code 4 means no filter answers there (not loaded yet), so
            # that volume has no cache; any other failure stops uninstall.
            # DriveInfo, not Get-Volume: the Storage WMI provider does not list every
            # system's volumes (some machines report no MSFT_Volume for C:).
            foreach ($drive in [IO.DriveInfo]::GetDrives() | Where-Object { $_.DriveType -eq 'Fixed' })
            {
                $letter = $drive.Name.Substring(0, 2)
                $json = & $controller cache-status $letter --json
                if ($LASTEXITCODE -eq 4)
                {
                    Write-Output "$letter has no QueueCache filter loaded; nothing to drain."
                    continue
                }
                if ($LASTEXITCODE)
                {
                    throw "Cannot read the cache state of $letter; retaining QueueCache."
                }
                if ([uint64](($json | Out-String) | ConvertFrom-Json).BudgetBytes -gt 0)
                {
                    Native $controller @('disable', $letter)
                    Write-Output "$letter cache drained and disabled."
                }
            }
        }
        Remove-QueueCacheClassFilter $volumeFilters $previousService
        UpdatePath $true
        Unregister-ScheduledTask -TaskName 'QueueCache-Restore' -Confirm:$false -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $signInTask -Confirm:$false -ErrorAction SilentlyContinue
        Write-Output 'Verified that the Volume class no longer lists QueueCache. Restart to unload any running driver.'
        exit 3010
    }
    if ($signing -ceq 'lab')
    {
        if (-not $metadata.labWriteCache)
        {
            throw 'A signed QueueCache write-cache package is required.'
        }
        # Check active Code Integrity, not merely a pending BCD setting. Never
        # alter Secure Boot/test mode automatically as part of application setup.
        if (-not (TestSigningActive))
        {
            throw 'This driver is test-signed. Enable Windows test-signing with Secure Boot disabled, reboot, then rerun setup. No security settings were changed.'
        }
    }
    $controllerHash = $null
    foreach ($line in Get-Content "$package\SHA256SUMS.txt")
    {
        $parts = $line -split '  ', 2
        if ($parts.Count -ne 2)
        {
            throw 'Invalid checksum manifest.'
        }
        $path = [IO.Path]::GetFullPath((Join-Path $package $parts[1]))
        if (-not $path.StartsWith([IO.Path]::GetFullPath($package).TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase))
        {
            throw 'Invalid checksum path.'
        }
        if ((Get-FileHash -LiteralPath $path).Hash -ne $parts[0])
        {
            throw "Checksum mismatch: $($parts[1])"
        }
        if ($path -eq $controller) { $controllerHash = $parts[0] }
    }
    if (-not $controllerHash) { throw 'Controller missing from checksum manifest.' }
    Assert-PackageDrivers $package $metadata
    $source = "$package\driver\qcachelab.sys"
    if ($signing -ceq 'lab')
    {
        $signature = Get-AuthenticodeSignature -LiteralPath $source
        if (-not $signature.SignerCertificate -or $signature.SignerCertificate.Thumbprint -ne $metadata.testCertificateThumbprint -or
            $signature.Status -notin @('Valid', 'UnknownError', 'NotTrusted'))
        {
            throw 'Driver signature mismatch.'
        }
    }
    else
    {
        # Stabilization R13: Microsoft's signatures, valid without test signing; no certificate is trusted.
        $signatures = @(Assert-ProductionDrivers $package)
        Write-Output 'Production drivers verified: Microsoft driver signatures, catalogs and chain.'
        if (@($signatures | Where-Object { -not $_.revocationChecked }).Count)
        {
            Write-Output 'Windows could not find out whether Microsoft withdrew a driver certificate, for example because this PC is offline. Setup continues.'
        }
    }
    $volumeFilters = Get-ClassFilters $controlSet
    $previousService = Get-FilterService $controlSet
    Assert-RegistrationTarget $volumeFilters $previousService
    $hash = (Get-FileHash -LiteralPath $source).Hash
    if (Test-CurrentDrivers $previousService $volumeFilters $hash)
    {
        # The preflight stopped the broker. Keep both drivers running, including
        # the RAM provider's startup session, and restore the updated broker now.
        UpdatePath $false
        Update-ApplicationRegistration
        $setupVolumes = @{}
        Sync-SetupVolume (Get-SetupDrive $controller)
        if ((Get-FileHash -LiteralPath $controller).Hash -ne $controllerHash) { throw 'Controller verification failed.' }
        Assert-FilterList (Get-ClassFilters $controlSet) $volumeFilters
        Assert-FilterService $controlSet $previousService
        if (-not (Test-CurrentDrivers $previousService $volumeFilters $hash)) { throw 'Driver state changed during setup.' }
        Resume-ManagedService
        Write-Output 'Both drivers and registration unchanged. Managed service running. No restart required.'
        exit 0
    }
    # Capture recovery data outside the installation directory before changing boot registration.
    $backup = "$stateRoot\Registration-before-$([guid]::NewGuid().ToString('N')).json"
    $registration = [pscustomobject]@{ Version = 3; CreatedUtc = [DateTime]::UtcNow.ToString('O'); Service = $previousService
        VolumeClassUpperFilters = [string[]]@($volumeFilters | Where-Object { $_ })
        VolumeClassUpperFiltersPresent = $null -ne $volumeFilters } |
        ConvertTo-Json -Depth 8
    Set-Content -LiteralPath $backup -Value $registration -Encoding UTF8 -NoNewline
    Write-Output "Original registration saved to $backup"
    # An immutable version/hash filename can be staged while the old driver is
    # loaded. SCM uses the new ImagePath on the next boot; no live replacement.
    $relative = "System32\drivers\QueueCache-$($metadata.version)-$($hash.Substring(0,12)).sys"
    $destination = Join-Path $env:windir $relative
    # The name holds the version and hash, so only this content belongs in it. A power loss during an earlier attempt
    # can leave a damaged copy: replace it. Windows refuses that while such a file is loaded, and setup then stops.
    if (-not (Test-Path -LiteralPath $destination) -or (Get-FileHash -LiteralPath $destination).Hash -ne $hash)
    {
        Copy-Item -LiteralPath $source -Destination $destination -Force
    }
    if ((Get-FileHash -LiteralPath $destination).Hash -ne $hash) { throw 'Staged driver verification failed.' }
    # The driver's System log events take their text from its message table (qcachemsg.mc). Point
    # the qcachelab event source at the staged file; older events keep their IDs, so stay readable.
    $eventSource = 'HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\System\qcachelab'
    New-Item -Path $eventSource -Force | Out-Null
    New-ItemProperty -LiteralPath $eventSource -Name EventMessageFile -PropertyType ExpandString -Value "%SystemRoot%\System32\IoLogMsg.dll;%SystemRoot%\$relative" -Force | Out-Null
    New-ItemProperty -LiteralPath $eventSource -Name TypesSupported -PropertyType DWord -Value 7 -Force | Out-Null
    # Everything the next boot does not load comes first, so a failure (or a crash) here leaves
    # Windows booting exactly as before. Installing the RAM provider starts its root adapter
    # immediately; with no new boot filter registered yet, a crash there cannot leave a boot-start
    # driver behind that points at an unflushed file.
    # In test mode Windows loads the test-signed drivers without trusting their certificate, so
    # setup leaves Windows' trusted certificate lists alone and Windows asks once to confirm
    # installing the RAM provider's driver. An unattended install cannot answer that question:
    # setup /TRUSTTESTCERTIFICATE trusts this build's certificate first. Lab packages only: a
    # production package was refused with it above, and its Microsoft-signed drivers need no trust.
    if ($TrustTestCertificate)
    {
        Import-Certificate -FilePath "$package\QueueCacheLab.cer" -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
        Import-Certificate -FilePath "$package\QueueCacheLab.cer" -CertStoreLocation Cert:\LocalMachine\TrustedPublisher | Out-Null
        Write-Output 'Test certificate trusted (/TRUSTTESTCERTIFICATE).'
    }
    UpdatePath $false
    Set-DriverRestartPending
    & $controller --managed-provider-install "$package\ramdisk\qcramdisk.inf"
    if ($LASTEXITCODE -notin @(0, 3010)) { throw "RAM provider installation failed: $LASTEXITCODE" }
    # One startup coordinator owns managed resources before regular saved profiles.
    # Start at the required reboot, after the intended native modules are loaded.
    Update-ApplicationRegistration
    # Persist all staging volumes before changing either boot reference.
    $setupVolumes = @{}
    $systemDrive = Get-SetupDrive "$env:windir\System32\config\SYSTEM"
    if ((Get-SetupDrive $destination) -ne $systemDrive) { throw 'Driver and SYSTEM hive volumes differ.' }
    $drives = @((Get-SetupDrive $controller), (Get-SetupDrive $backup), $systemDrive)
    foreach ($drive in $drives | Select-Object -Unique) { Sync-SetupVolume $drive }
    if ((Get-FileHash -LiteralPath $controller).Hash -ne $controllerHash) { throw 'Controller verification failed.' }
    if (-not [string]::Equals((Get-Content -LiteralPath $backup -Raw -Encoding UTF8), $registration, [StringComparison]::Ordinal))
    {
        throw 'Registration backup verification failed.'
    }
    if ((Get-FileHash -LiteralPath $destination).Hash -ne $hash) { throw 'Staged driver verification failed.' }
    # Do not activate from a stale snapshot.
    Assert-FilterList (Get-ClassFilters $controlSet) $volumeFilters
    Assert-FilterService $controlSet $previousService
    $servicePath = "HKLM:\$controlSet\Services\qcachelab"
    # Activation, last: the boot-start filter service points at the staged driver and the Volume
    # class lists it. From here a failure restores the saved registration (see catch).
    $activating = $true
    if ($null -eq $previousService)
    {
        Native sc.exe @('create', 'qcachelab', 'type=', 'kernel', 'start=', 'demand', 'error=', 'normal', 'binPath=', $relative, 'DisplayName=', 'QueueCache')
        New-ItemProperty $servicePath -Name LabAllowedDriverKey -PropertyType String -Value 'unconfigured' | Out-Null
    }
    else
    {
        # Leave values outside the registration backup (including DisplayName) untouched.
        Native sc.exe @('config', 'qcachelab', 'binPath=', $relative)
    }
    # Volume-class registration covers volumes created in future as well as existing
    # volumes after restart. Preserve every unrelated filter and its ordering.
    New-ItemProperty $servicePath -Name ClassCoverage -PropertyType DWord -Value 1 -Force | Out-Null
    Native sc.exe @('config', 'qcachelab', 'start=', 'boot', 'group=', 'Filter')
    $installedService = [pscustomobject]@{
        ImagePath = $relative
        Group = 'Filter'
        LabAllowedDriverKey = if ($previousService) { $previousService.LabAllowedDriverKey } else { 'unconfigured' }
        Type = 1
        ErrorControl = if ($previousService) { $previousService.ErrorControl } else { 1 }
        ClassCoverage = 1
        Start = 0
    }
    # SCM may store a SystemRoot-relative kernel driver path with the explicit prefix.
    if ((Get-FilterService $controlSet).ImagePath -ieq "\SystemRoot\$relative") { $installedService.ImagePath = "\SystemRoot\$relative" }
    Assert-FilterService $controlSet $installedService
    [string[]]$filters = Get-QueueCacheClassFilters $volumeFilters
    Set-ClassFilters $controlSet $volumeFilters $filters
    Sync-BootRegistration $filters $installedService
    Write-Output "Driver staged at $destination. Reboot to load automatic volume coverage. No cache task was enabled.$(if ($signing -ceq 'lab') { ' Test-signing prerequisites still apply.' })"
    exit 3010
}
catch
{
    Write-Output "SETUP FAILED: $_"
    # The message alone did not show where 0.4.924.1 failed; record the statement and the exception.
    Write-Output $_.InvocationInfo.PositionMessage
    if ($_.Exception -is [ComponentModel.Win32Exception]) { Write-Output "Windows error $($_.Exception.NativeErrorCode)" }
    Write-Output $_.Exception.ToString()
    if ($Uninstall)
    {
        Write-Output 'Uninstall incomplete. Do not restart until the driver registration has been checked.'
        exit 1
    }
    if (-not $activating)
    {
        Write-Output 'Setup stopped before changing the boot filter registration.'
        # Setup.exe stopped the service before it started this script. With no restart pending, the loaded drivers are
        # still the registered ones, so virtual disks can be used again now instead of after a restart.
        if (-not (Test-DriverRestartPending) -and (Get-Service -Name 'QueueCache.ManagedDisks' -ErrorAction SilentlyContinue))
        {
            try { Resume-ManagedService; Write-Output 'Managed service running again.' }
            catch { Write-Output "The managed service did not start again: $_. Restart Windows to use virtual disks." }
        }
        exit 41
    }
    try
    {
        Restore-PreviousRegistration $controlSet $volumeFilters $previousService
        Sync-BootRegistration $volumeFilters $previousService
        Write-Output "Verified the previous boot filter registration against the snapshot saved to $backup."
        exit 41
    }
    catch
    {
        # Exit 5: setup tells the user not to restart before recovering.
        Write-Output "ROLLBACK FAILED: $_. Do not restart. Check the registration and backup $backup before recovery."
        exit 5
    }
}
finally
{
    Stop-Transcript | Out-Null
}
