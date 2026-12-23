#Requires -Version 5.1
# Stabilization R13: platform scope, setup's production trust path and production packaging, without Windows,
# a signature or an installer. Inno Setup and setup cannot run here, so packaging/QueueCache.iss, the order of
# packaging/Install-Driver.ps1 and the workflow are checked as text. Setup's own package checks (taken from
# Install-Driver.ps1 by build/SetupChecks.ps1) run for real on synthetic Windows versions, PE images, catalogs
# and signatures. In PowerShell 7 the production assembly's checks (build/Assemble-ProductionPackage.ps1) and
# build/Test-PackageLayout.ps1 run on synthetic submissions, returned drivers, application packages and
# packages. build/Test-Packaging.ps1 runs this in Windows PowerShell 5.1 and PowerShell 7; it also runs on
# Linux (pwsh -File build/Test-ProductionPackage.ps1). Never builds, signs or installs anything.
param([string]$Controller)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
function Read-Text([string]$Path)
{
    # A Windows checkout may have CRLF line endings.
    return (Get-Content -LiteralPath (Join-Path $root $Path) -Raw) -replace "`r`n", "`n"
}
function Assert-Rejected([scriptblock]$Action, [string]$Pattern, [string]$Label)
{
    try
    {
        & $Action | Out-Null
    }
    catch
    {
        if ($_.Exception.Message -notlike $Pattern)
        {
            throw "$Label failed for another reason: $($_.Exception.Message)"
        }
        return
    }
    throw "$Label was accepted."
}
function Assert-That([bool]$Condition, [string]$Label)
{
    if (-not $Condition)
    {
        throw "Failed: $Label"
    }
}
function Get-IndexOf([string]$Text, [string]$Fragment)
{
    $index = $Text.IndexOf($Fragment, [StringComparison]::Ordinal)
    if ($index -lt 0)
    {
        throw "Missing: $Fragment"
    }
    return $index
}

# --- Installer: native x64 Windows 11 24H2 or later before anything is copied; production refuses Server and
# --- /TRUSTTESTCERTIFICATE there too. The trust path comes from the package.
$setup = Read-Text 'packaging/QueueCache.iss'
foreach ($line in 'ArchitecturesAllowed=x64os', 'ArchitecturesInstallIn64BitMode=x64os', 'MinVersion=10.0.26100')
{
    Assert-That ($setup -match "(?m)^$([regex]::Escape($line))$") "QueueCache.iss sets $line"
}
Assert-That ((@([regex]::Matches($setup, '(?m)^Architectures\w*=.*$') | ForEach-Object { $_.Value }) -join ',') -ceq 'ArchitecturesAllowed=x64os,ArchitecturesInstallIn64BitMode=x64os') 'QueueCache.iss admits no emulated or other architecture'
Assert-That ($setup -match '(?m)^#ifndef SigningMode\n  #error ' -and $setup -match '(?m)^#if SigningMode == "lab"\n#elif SigningMode == "production"\n#else\n  #error ') 'QueueCache.iss requires SigningMode lab or production'
function Get-Routine([string]$Declaration)
{
    $match = [regex]::Match($setup, '(?ms)^' + [regex]::Escape($Declaration) + '\n(.*?)^end;')
    if (-not $match.Success)
    {
        throw "QueueCache.iss has no $Declaration"
    }
    return $match.Groups[1].Value
}
$initialize = Get-Routine 'function InitializeSetup(): Boolean;'
$refusal = Get-Routine 'function PlatformRefusal(): String;'
Assert-That ($initialize -match "Refusal := PlatformRefusal\(\);\n  if Refusal <> '' then\n  begin\n    Log\(Refusal\);\n    SuppressibleMsgBox\(Refusal, mbCriticalError, MB_OK, IDOK\);\n  end;\n  Result := Refusal = '';") 'InitializeSetup refuses with the platform check before anything is copied'
$production = [regex]::Match($refusal, '(?s)#if SigningMode == "production"\n(.*?)\n#else\n(.*?)\n#endif')
Assert-That $production.Success 'PlatformRefusal separates production from lab'
Assert-That ($production.Groups[1].Value -match "(?s)^  if Version\.ProductType <> VER_NT_WORKSTATION then\n    Result := '[^']+'\n  else if TrustTestCertificateRequested\(\) then\n    Result := '[^']+';$") 'A production setup refuses Windows Server and /TRUSTTESTCERTIFICATE'
Assert-That ($production.Groups[2].Value -notmatch 'Result :=' -and $refusal -match 'GetWindowsVersionEx\(Version\);') 'A lab setup refuses no edition'
Assert-That ($setup.IndexOf('function TrustTestCertificateRequested(): Boolean;') -lt $setup.IndexOf('function PlatformRefusal(): String;')) 'TrustTestCertificateRequested is declared before use'
$builder = Read-Text 'build/Build-Installer.ps1'
Assert-That ($builder -match [regex]::Escape('"/DSigningMode=$($metadata.signing)"') -and
    $builder -match "(?s)if \(\`$metadata\.signing -ceq 'lab'\)\n\{\n    & `"\`$PSScriptRoot/Test-PackageLayout\.ps1`" -PackageDirectory \`$package -Variant Lab\n" -and
    $builder -match "(?s)elseif \(\`$metadata\.signing -ceq 'production'\)\n\{\n    & `"\`$PSScriptRoot/Test-PackageLayout\.ps1`" -PackageDirectory \`$package -Variant Distribution\n") 'Build-Installer.ps1 builds for the trust path and variant the package records'

# --- Install-Driver.ps1: identity and platform before anything else (also before the update preflight), the
# --- production checks before the registration backup, and no certificate import on the production path.
$installer = Read-Text 'packaging/Install-Driver.ps1'
$main = $installer.Substring((Get-IndexOf $installer "`n`$activating = `$false`n"))
$order = @('if (-not $Uninstall)', '$signing = Get-PackageSigning $metadata', '$refusal = Get-PlatformRefusal $platform $signing',
    "if (`$signing -ceq 'production' -and `$TrustTestCertificate)", "Native `$controller @('--managed-update-preflight')", 'if ($Uninstall)',
    "if (`$signing -ceq 'lab')", 'if (-not (TestSigningActive))', 'Assert-PackageDrivers $package $metadata', 'Assert-ProductionDrivers $package',
    '$backup = ', 'if ($TrustTestCertificate)', 'Import-Certificate', '$activating = $true')
for ($index = 1; $index -lt $order.Count; $index++)
{
    Assert-That ((Get-IndexOf $main $order[$index - 1]) -lt (Get-IndexOf $main $order[$index])) "Install-Driver.ps1 runs '$($order[$index - 1])' before '$($order[$index])'"
}
Assert-That (@([regex]::Matches($main, 'TestSigningActive')).Count -eq 1 -and @([regex]::Matches($main, 'Import-Certificate')).Count -eq 2 -and
    @([regex]::Matches($main, 'Assert-ProductionDrivers')).Count -eq 1) 'Install-Driver.ps1 checks test signing once (lab), imports only in the lab block and runs the production checks once'
Assert-That ($main -match "(?s)if \(\`$signing -ceq 'lab'\)\n    \{\n        \`$signature = Get-AuthenticodeSignature -LiteralPath \`$source\n.*?\n    \}\n    else\n    \{\n[^\n]*\n        \`$signatures = @\(Assert-ProductionDrivers \`$package\)\n") 'Production packages take the production checks instead of the lab thumbprint'

# --- Setup's checks, for real.
. "$PSScriptRoot/SetupChecks.ps1"
function New-Platform([int]$Machine, [string]$Version, [int]$Type)
{
    return [pscustomobject]@{ NativeMachine = $Machine; Version = [version]$Version; ProductType = $Type }
}
foreach ($signing in 'lab', 'production')
{
    foreach ($version in '10.0.26100', '10.0.26200', '10.0.26300', '10.0.28000')
    {
        Assert-That ($null -eq (Get-PlatformRefusal (New-Platform 0x8664 $version 1) $signing)) "Windows $version x64 client accepted ($signing)"
    }
    Assert-Rejected { throw (Get-PlatformRefusal (New-Platform 0xAA64 '10.0.26100' 1) $signing) } '*native x64*Arm64 Windows*' "Arm64 Windows ($signing)"
    Assert-Rejected { throw (Get-PlatformRefusal (New-Platform 0x014C '10.0.26100' 1) $signing) } '*native x64*x86 Windows*' "x86 Windows ($signing)"
    Assert-Rejected { throw (Get-PlatformRefusal (New-Platform 0x01C4 '10.0.26100' 1) $signing) } '*native x64*0x01C4*' "Another machine ($signing)"
    foreach ($version in '10.0.22631', '10.0.19045', '6.3.9600')
    {
        Assert-Rejected { throw (Get-PlatformRefusal (New-Platform 0x8664 $version 1) $signing) } '*24H2 (build 26100) or later*' "Windows $version ($signing)"
    }
}
foreach ($type in 0, 2, 3)
{
    Assert-That ($null -eq (Get-PlatformRefusal (New-Platform 0x8664 '10.0.26100' $type) 'lab')) "Product type $type allowed for a lab package"
    Assert-Rejected { throw (Get-PlatformRefusal (New-Platform 0x8664 '10.0.26100' $type) 'production') } '*Windows Server does not load*' "Product type $type refused for a production package"
}

$metadata = [pscustomobject]@{ signing = 'lab'; variant = 'Lab'; driverSigned = $true; version = '0.4.1.1' }
Assert-That ((Get-PackageSigning $metadata) -ceq 'lab') 'A lab package is lab'
$metadata = [pscustomobject]@{ signing = 'production'; variant = 'Distribution'; driverSigned = $true; version = '0.4.1.1' }
Assert-That ((Get-PackageSigning $metadata) -ceq 'production') 'A production package is production'
foreach ($case in @(
        @{ variant = 'Lab'; driverSigned = $true; version = '0.4.1.1' },
        @{ signing = 'unsigned'; variant = 'Lab'; driverSigned = $true; version = '0.4.1.1' },
        @{ signing = 'Lab'; variant = 'Lab'; driverSigned = $true; version = '0.4.1.1' },
        @{ signing = 'PRODUCTION'; variant = 'Distribution'; driverSigned = $true; version = '0.4.1.1' }))
{
    Assert-Rejected { Get-PackageSigning ([pscustomobject]$case) } "*records signing*Setup installs only lab or production packages." "Signing '$($case.signing)'"
}
foreach ($case in @(
        @{ signing = 'lab'; variant = 'Distribution'; driverSigned = $true; version = '0.4.1.1' },
        @{ signing = 'production'; variant = 'Lab'; driverSigned = $true; version = '0.4.1.1' },
        @{ signing = 'production'; driverSigned = $true; version = '0.4.1.1' },
        @{ signing = 'production'; variant = 'Distribution'; driverSigned = $false; version = '0.4.1.1' }))
{
    Assert-Rejected { Get-PackageSigning ([pscustomobject]$case) } '*package must hold signed*' "Signing $($case.signing) with $($case.variant) drivers, signed $($case.driverSigned)"
}
Assert-Rejected { Get-PackageSigning ([pscustomobject]@{ signing = 'lab'; variant = 'Lab'; driverSigned = $true; version = '0.4.1' }) } 'Invalid driver version.' 'A three-part version'

# Each driver's version resource, as Windows reads it, is replaced here.
$script:driverInfo = @{}
function Get-DriverVersionInfo([string]$Path)
{
    return $script:driverInfo[[IO.Path]::GetFileName($Path.Replace('\', '/'))]
}
function Set-DriverInfo([string]$Filter, [string]$Ramdisk, [string]$FilterVersion = '0.4.1.1')
{
    $script:driverInfo = @{ 'qcachelab.sys' = [pscustomobject]@{ Comments = $Filter; FileVersion = $FilterVersion }
        'qcramdisk.sys' = [pscustomobject]@{ Comments = $Ramdisk; FileVersion = '0.4.1.1' } }
}
$distribution = [pscustomobject]@{ variant = 'Distribution'; version = '0.4.1.1' }
Set-DriverInfo 'QueueCache variant Distribution' 'QueueCache variant Distribution'
Assert-PackageDrivers 'package' $distribution
Set-DriverInfo 'QueueCache variant Distribution' 'QueueCache variant Lab'
Assert-Rejected { Assert-PackageDrivers 'package' $distribution } "qcramdisk.sys is not this package's Distribution driver*" 'A mixed driver set'
Set-DriverInfo 'QueueCache variant Distribution' 'QueueCache variant Distribution' '0.4.1.0'
Assert-Rejected { Assert-PackageDrivers 'package' $distribution } "qcachelab.sys is not this package's Distribution driver 0.4.1.1*" 'A stale driver'
Set-DriverInfo '' 'QueueCache variant Distribution'
Assert-Rejected { Assert-PackageDrivers 'package' $distribution } "qcachelab.sys is not this package's*" 'A driver from before R12'
# A production package can reuse drivers signed for an earlier build of the same driver sources; it records their
# version as driverVersion, and setup checks the drivers against that instead of the package version.
$reused = [pscustomobject]@{ variant = 'Distribution'; version = '0.4.2.1'; driverVersion = '0.4.1.1' }
Set-DriverInfo 'QueueCache variant Distribution' 'QueueCache variant Distribution'
Assert-PackageDrivers 'package' $reused
Assert-That ((Get-PackageDriverVersion $reused) -ceq '0.4.1.1' -and (Get-PackageDriverVersion $distribution) -ceq '0.4.1.1') 'The drivers'' version is driverVersion, or else the package version'
Assert-Rejected { Assert-PackageDrivers 'package' ([pscustomobject]@{ variant = 'Distribution'; version = '0.4.1.1'; driverVersion = '0.4.1.2' }) } "qcachelab.sys is not this package's Distribution driver 0.4.1.2*" 'Drivers of another version than driverVersion'
Assert-That ((Get-PackageSigning ([pscustomobject]@{ signing = 'production'; variant = 'Distribution'; driverSigned = $true; version = '0.4.2.1'; driverVersion = '0.4.1.1' })) -ceq 'production') 'A production package with older signed drivers'
Assert-Rejected { Get-PackageSigning ([pscustomobject]@{ signing = 'production'; variant = 'Distribution'; driverSigned = $true; version = '0.4.2.1'; driverVersion = '0.4.1' }) } 'Invalid driver version.' 'A three-part driverVersion'

# Synthetic PE32+ images: 0x400 bytes of headers, two 0x200-byte sections listed in reverse file order and an
# empty one, then optionally a short tail.
function Set-UInt32([byte[]]$Bytes, [int]$Offset, [long]$Value)
{
    [Array]::Copy([BitConverter]::GetBytes([uint32]$Value), 0, $Bytes, $Offset, 4)
}
function Set-UInt16([byte[]]$Bytes, [int]$Offset, [int]$Value)
{
    [Array]::Copy([BitConverter]::GetBytes([uint16]$Value), 0, $Bytes, $Offset, 2)
}
function New-TestImage([int]$Seed, [int]$Tail = 0)
{
    $image = [byte[]]::new(0x800 + $Tail)
    [Random]::new($Seed).NextBytes($image)
    $image[0] = 0x4D; $image[1] = 0x5A
    Set-UInt32 $image 0x3C 0x80
    Set-UInt32 $image 0x80 0x4550
    Set-UInt16 $image 0x84 0x8664
    Set-UInt16 $image 0x86 3
    Set-UInt16 $image 0x94 0xF0
    Set-UInt16 $image 0x98 0x20B
    Set-UInt32 $image 0xD4 0x400
    Set-UInt32 $image 0x104 16
    Set-UInt32 $image 0x128 0
    Set-UInt32 $image 0x12C 0
    foreach ($section in @(@(0x188, 0x200, 0x600), @(0x1B0, 0x200, 0x400), @(0x1D8, 0, 0)))
    {
        Set-UInt32 $image ($section[0] + 16) $section[1]
        Set-UInt32 $image ($section[0] + 20) $section[2]
    }
    return , $image
}
# What signing does: zero padding to 8 bytes, a certificate table at the end, its directory entry, a new checksum.
function Add-TestSignature([byte[]]$Image, [int]$Seed)
{
    $padding = (8 - $Image.Length % 8) % 8
    $signed = [byte[]]::new($Image.Length + $padding + 64)
    [Array]::Copy($Image, $signed, $Image.Length)
    $certificate = [byte[]]::new(64)
    [Random]::new($Seed).NextBytes($certificate)
    [Array]::Copy($certificate, 0, $signed, $Image.Length + $padding, 64)
    Set-UInt32 $signed ($Image.Length + $padding) 64
    Set-UInt32 $signed 0x128 ($Image.Length + $padding)
    Set-UInt32 $signed 0x12C 64
    Set-UInt32 $signed 0xD8 ($Seed + 0x1234)
    return , $signed
}
# The Authenticode digest computed independently for this layout: every byte in file order but the checksum
# and the certificate table's directory entry, up to the certificate table.
function Get-ReferenceDigest([byte[]]$Image, [int]$End, [string]$Algorithm = 'SHA256')
{
    $stream = New-Object IO.MemoryStream
    for ($offset = 0; $offset -lt $End; $offset++)
    {
        if (($offset -lt 0xD8 -or $offset -ge 0xDC) -and ($offset -lt 0x128 -or $offset -ge 0x130))
        {
            $stream.WriteByte($Image[$offset])
        }
    }
    $hash = New-DigestAlgorithm $Algorithm
    try { return , $hash.ComputeHash($stream.ToArray()) } finally { $hash.Dispose() }
}
function Get-Hex([byte[]]$Bytes)
{
    return [BitConverter]::ToString($Bytes)
}

$scratch = Join-Path ([IO.Path]::GetTempPath()) "qcache-production-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $scratch | Out-Null
try
{
    $unsigned = New-TestImage 1
    $signed = Add-TestSignature $unsigned 2
    Assert-That ((Get-Hex (Get-PeImageDigest $unsigned)) -ceq (Get-Hex (Get-ReferenceDigest $unsigned 0x800))) 'The image digest skips only the checksum and certificate entry, sections in file order'
    Assert-That ((Get-Hex (Get-PeImageDigest $unsigned 'SHA1')) -ceq (Get-Hex (Get-ReferenceDigest $unsigned 0x800 'SHA1'))) 'The SHA-1 image digest'
    Assert-That ((Get-Hex (Get-PeImageDigest $signed)) -ceq (Get-Hex (Get-PeImageDigest $unsigned))) 'Signing leaves the image digest unchanged'
    Assert-That ((Get-PeLayout $signed).CertificateSize -eq 64 -and -not (Get-PeLayout $unsigned).CertificateSize) 'The certificate table is found'
    $files = @{}
    function Write-TestFile([string]$Name, [byte[]]$Bytes)
    {
        $path = Join-Path $scratch $Name
        [IO.File]::WriteAllBytes($path, $Bytes)
        $files[$Name] = $path
        return $path
    }
    $null = Write-TestFile 'unsigned.sys' $unsigned
    $null = Write-TestFile 'signed.sys' $signed
    Assert-SignedImage -Submitted $files['unsigned.sys'] -Signed $files['signed.sys']
    # With a tail SignTool pads before the certificate table, and the signed digest includes the padding.
    $tailed = New-TestImage 3 3
    $null = Write-TestFile 'tailed.sys' $tailed
    $null = Write-TestFile 'tailed-signed.sys' (Add-TestSignature $tailed 4)
    Assert-SignedImage -Submitted $files['tailed.sys'] -Signed $files['tailed-signed.sys']
    $padded = [byte[]]::new(0x808)
    [Array]::Copy($tailed, $padded, $tailed.Length)
    Assert-That ((Get-Hex (Get-PeImageDigest ([IO.File]::ReadAllBytes($files['tailed-signed.sys'])))) -ceq (Get-Hex (Get-ReferenceDigest $padded 0x808))) 'The digest of a padded image includes the padding'
    Assert-Rejected { Assert-SignedImage -Submitted $files['unsigned.sys'] -Signed $files['unsigned.sys'] } '*has no embedded signature.' 'A returned driver without a signature'
    Assert-Rejected { Assert-SignedImage -Submitted $files['signed.sys'] -Signed $files['signed.sys'] } '*is already signed*' 'A signed binary as the submission'
    foreach ($offset in 0x88, 0x130, 0x190, 0x500, 0x7FF)
    {
        $changed = [byte[]]$signed.Clone()
        $changed[$offset] = $changed[$offset] -bxor 1
        $null = Write-TestFile 'changed.sys' $changed
        Assert-Rejected { Assert-SignedImage -Submitted $files['unsigned.sys'] -Signed $files['changed.sys'] } '*is not * with a signature added*' "A signed driver changed at 0x$('{0:X}' -f $offset)"
    }
    $null = Write-TestFile 'other-signed.sys' (Add-TestSignature (New-TestImage 5) 6)
    Assert-Rejected { Assert-SignedImage -Submitted $files['unsigned.sys'] -Signed $files['other-signed.sys'] } '*is not * with a signature added*' 'Another signed driver'
    $misplaced = [byte[]]$signed.Clone()
    Set-UInt32 $misplaced 0x12C 32
    Assert-Rejected { Get-PeLayout $misplaced } '*certificate table*is not at its end*' 'A certificate table before the end'
    $outside = [byte[]]$unsigned.Clone()
    Set-UInt32 $outside (0x188 + 20) 0x700
    Assert-Rejected { Get-PeLayout $outside } 'Not a well-formed PE image.' 'A section beyond the image'
    foreach ($bytes in @([byte[]]::new(16), [byte[]](@(0x4D, 0x5A) + @(0) * 100), [byte[]]$unsigned[0..0x3FF]))
    {
        Assert-Rejected { Get-PeLayout ([byte[]]$bytes) } 'Not a well-formed PE image.' 'A malformed image'
    }

    # R13a: noise containing correct digests used to count as a catalog.
    $inf = Write-TestFile 'driver.inf' ([Text.Encoding]::ASCII.GetBytes("[Version]`r`nSignature=`"`$WINDOWS NT`$`"`r`n"))
    $noise = [byte[]]::new(97)
    [Random]::new(7).NextBytes($noise)
    $sha256 = New-DigestAlgorithm 'SHA256'
    $catalog = Write-TestFile 'fake.cat' ([byte[]]($noise + (Get-PeImageDigest $unsigned) + $noise + $sha256.ComputeHash([IO.File]::ReadAllBytes($inf)) + $noise))
    $sha256.Dispose()
    if ($Controller)
    {
        # Run against the actual Windows provider. A missing command or broken
        # P/Invoke must not count as a trust rejection.
        function Assert-WindowsRejection([string[]]$Arguments)
        {
            $ErrorActionPreference = 'Continue'
            $reply = & $Controller --verify-driver-signature @Arguments 2>&1
            Assert-That ($LASTEXITCODE -eq 1 -and ($reply -join ' ') -match 'Driver trust failed for .*0x[0-9A-F]{8}') "Expected Windows trust rejection of $Arguments, got $reply"
        }
        Assert-WindowsRejection @($files['unsigned.sys'])
        Assert-WindowsRejection @($files['signed.sys'])
        Assert-WindowsRejection @($catalog)
        Assert-WindowsRejection @($inf, $catalog)
        Assert-That (-not (Test-BuildCatalogMember $catalog $inf)) 'Digest noise is not an Inf2Cat catalog'
        # A real Microsoft code signature must fail driver policy or the driver EKU check.
        $dotnet = @(Get-Command dotnet -CommandType Application)[0].Source
        Assert-WindowsRejection @($dotnet, $catalog)
        $codeSigner = $null
        try { $codeSigner = Get-SignatureFacts $Controller $dotnet }
        catch { Assert-WindowsRejection @($dotnet) }
        if ($codeSigner)
        {
            Assert-That ((Get-SignatureRefusal 'dotnet' $codeSigner) -like "dotnet is signed by *not with Microsoft's Windows hardware driver signature*") 'Refuse an ordinary Microsoft code signature'
        }
    }

    # Signatures: what Windows reports is replaced here; the rest is setup's own decision.
    $microsoftRoot = '3B1EFD3A66EA28B16697394703A72CA340A05BD5'
    function New-Facts([string]$Status = 'Valid', [string[]]$Usages = @('1.3.6.1.5.5.7.3.3', '1.3.6.1.4.1.311.10.3.5.1', '1.3.6.1.4.1.311.10.3.5'),
        [string[]]$Chain = @('LEAF', 'INTERMEDIATE', $microsoftRoot))
    {
        return [pscustomobject]@{ Status = $Status; Subject = 'CN=Microsoft Windows Hardware Compatibility Publisher'; Thumbprint = 'LEAF'
            Usages = $Usages; Chain = $Chain }
    }
    Assert-That ($null -eq (Get-SignatureRefusal 'x.sys' (New-Facts))) 'Attestation signing is accepted'
    Assert-That ($null -eq (Get-SignatureRefusal 'x.sys' (New-Facts -Usages '1.3.6.1.4.1.311.10.3.5'))) 'HLK dashboard signing is accepted'
    Assert-That ($null -eq (Get-SignatureRefusal 'x.sys' (New-Facts -Chain @('LEAF', $microsoftRoot.ToLowerInvariant())))) 'Thumbprints compare in any case'
    foreach ($status in 'NotTrusted', 'NotSigned', 'HashMismatch', 'UnknownError', 'Incompatible', 'Expired', 'Revoked', 'RevocationUnknown', '')
    {
        Assert-Rejected { throw (Get-SignatureRefusal 'x.sys' (New-Facts -Status $status)) } 'x.sys is not validly signed on this PC*' "Signature status '$status'"
    }
    foreach ($usages in @(@('1.3.6.1.5.5.7.3.3'), @(), @('1.3.6.1.4.1.311.10.3.6'), @('1.3.6.1.4.1.311.10.3.5.2')))
    {
        Assert-Rejected { throw (Get-SignatureRefusal 'x.sys' (New-Facts -Usages $usages)) } "x.sys is signed by *not with Microsoft's Windows hardware driver signature*" "Key usages $($usages -join ',')"
    }
    Assert-Rejected { throw (Get-SignatureRefusal 'x.sys' (New-Facts -Chain @('OTHER LEAF', $microsoftRoot))) } '*does not chain to Microsoft Root Certificate Authority 2010*' 'Signer differs from the verified chain'
    Assert-Rejected { throw (Get-SignatureRefusal 'x.sys' (New-Facts -Chain @('LEAF', 'OTHER ROOT'))) } '*does not chain to Microsoft Root Certificate Authority 2010*' 'Another root'
    Assert-Rejected { throw (Get-SignatureRefusal 'x.sys' (New-Facts -Chain @())) } '*does not chain to Microsoft Root Certificate Authority 2010*' 'No chain'

    # Exercise the actual controller invocation and JSON boundary with a test command.
    $readFacts = ${function:Get-SignatureFacts}
    $calls = [Collections.Generic.List[string]]::new()
    $failure = ''
    $refused = ''
    $unanswered = ''
    function Invoke-TestVerifier([string]$Command, [string]$Path, [string]$Catalog)
    {
        if ($Command -cne '--verify-driver-signature') { throw "Wrong command $Command" }
        $file = Split-Path $Path -Leaf
        $key = $file
        if ($Catalog)
        {
            if ($Catalog -cne [IO.Path]::ChangeExtension($Path, '.cat')) { throw 'Wrong catalog path' }
            $key += '/member'
        }
        $calls.Add($key)
        $script:LASTEXITCODE = 0
        if ($failure -eq 'empty') { return }
        if ($failure -eq 'exit' -or $key -eq $failure) { $script:LASTEXITCODE = 1 }
        $facts = New-Facts
        if ($key -eq $refused) { $facts.Usages = @('1.3.6.1.5.5.7.3.3') }
        $facts | Add-Member NoteProperty Path $Path
        $facts | Add-Member NoteProperty Catalog $Catalog
        $facts | Add-Member NoteProperty MemberTag $(if ($Catalog) { 'A' * 64 })
        $facts | Add-Member NoteProperty VerifiedAsOfUtc '2026-01-01T00:00:00Z'
        $facts | Add-Member NoteProperty RevocationChecked ($key -ne $unanswered)
        if ($failure -eq 'path') { $facts.Path = 'other.sys' }
        if ($failure -eq 'catalog') { $facts.Catalog = 'other.cat' }
        if ($failure -eq 'tag') { $facts.MemberTag = $null }
        if ($failure -eq 'revocation') { $facts.RevocationChecked = $null }
        return $facts | ConvertTo-Json -Compress
    }
    foreach ($failure in 'empty', 'exit', 'path', 'catalog', 'tag', 'revocation')
    {
        Assert-Rejected { Get-SignatureFacts Invoke-TestVerifier $inf ([IO.Path]::ChangeExtension($inf, '.cat')) } '*driver verification*' "Invalid verifier answer: $failure"
    }
    $failure = ''

    # The production checks on a synthetic package, with Windows' answers replaced.
    function New-TestDriverSet([string]$Package)
    {
        foreach ($driver in @(@('driver', 'qcachelab', 11), @('ramdisk', 'qcramdisk', 12)))
        {
            $folder = Join-Path $Package $driver[0]
            New-Item -ItemType Directory -Path $folder -Force | Out-Null
            $image = New-TestImage $driver[2]
            [IO.File]::WriteAllBytes((Join-Path $folder "$($driver[1]).sys"), (Add-TestSignature $image ($driver[2] + 1)))
            [IO.File]::WriteAllBytes((Join-Path $folder "$($driver[1]).pdb"), [Text.Encoding]::ASCII.GetBytes("symbols of $($driver[1])"))
            $infBytes = [Text.Encoding]::ASCII.GetBytes("; $($driver[1])`r`n[Version]`r`n")
            [IO.File]::WriteAllBytes((Join-Path $folder "$($driver[1]).inf"), $infBytes)
            $hash = New-DigestAlgorithm 'SHA256'
            [IO.File]::WriteAllBytes((Join-Path $folder "$($driver[1]).cat"), [byte[]]($noise + (Get-PeImageDigest $image) + $noise + $hash.ComputeHash($infBytes)))
            $hash.Dispose()
        }
    }
    $package = Join-Path $scratch 'production'
    New-TestDriverSet $package
    function Get-SignatureFacts([string]$Controller, [string]$Path, [string]$Catalog)
    {
        if ($Controller -cne (Join-Path $package 'controller/qcache.exe')) { throw 'Wrong controller' }
        & $readFacts Invoke-TestVerifier $Path $Catalog
    }
    $calls.Clear()
    $records = @(Assert-ProductionDrivers $package)
    $expected = @('qcachelab.sys', 'qcachelab.cat', 'qcachelab.sys/member', 'qcachelab.inf/member',
        'qcramdisk.sys', 'qcramdisk.cat', 'qcramdisk.sys/member', 'qcramdisk.inf/member')
    Assert-That (($calls -join ',') -ceq ($expected -join ',') -and $records.Count -eq 8 -and
        $records[7].catalog -ceq 'ramdisk/qcramdisk.cat' -and $records[7].memberTag -ceq ('A' * 64)) 'Four independent trust decisions and records per driver'
    Assert-That (-not @($records | Where-Object { -not $_.revocationChecked }).Count) 'Every record says that revocation was checked'
    # Without an answer about revocation setup continues and says so; the assembler refuses (its text is checked below).
    $unanswered = 'qcramdisk.cat'
    $offline = @(Assert-ProductionDrivers $package | Where-Object { -not $_.revocationChecked })
    Assert-That ($offline.Count -eq 1 -and $offline[0].path -ceq 'ramdisk/qcramdisk.cat') 'A PC without internet access passes and the record says what is missing'
    $unanswered = ''
    foreach ($key in $expected)
    {
        $refused = $key
        Assert-Rejected { Assert-ProductionDrivers $package } "*is signed by *not with Microsoft's*" "Wrong publisher on $key"
        $refused = ''
        $failure = $key
        Assert-Rejected { Assert-ProductionDrivers $package } 'Windows driver verification failed*' "Trust failure on $key despite digest bytes and certificate table"
        $failure = ''
    }
    [IO.File]::WriteAllBytes((Join-Path $package 'driver/qcachelab.sys'), (New-TestImage 11))
    Assert-Rejected { Assert-ProductionDrivers $package } 'qcachelab.sys has no embedded signature.' 'A production driver without an embedded signature'
    New-TestDriverSet $package
    Remove-Item -LiteralPath (Join-Path $package 'ramdisk/qcramdisk.inf')
    Assert-Rejected { Assert-ProductionDrivers $package } '*has no ramdisk\qcramdisk.inf.' 'A production package without its INF'
    New-TestDriverSet $package
    Assert-ProductionDrivers $package | Out-Null

    # The verifier stand-in above sets $script:LASTEXITCODE (on Windows only, with -Controller), which would
    # shadow the exit codes of the real git and tar calls below.
    Remove-Variable -Name LASTEXITCODE -Scope Script -ErrorAction SilentlyContinue
    # --- Production assembly (PowerShell 7, as build/Assemble-ProductionPackage.ps1 requires).
    $workflow = Read-Text '.github/workflows/githubactionsbuilds.yml'
    $assembler = Read-Text 'build/Assemble-ProductionPackage.ps1'
    # CI builds a signed release only from drivers Microsoft already signed (signed-drivers/), on master, through
    # build/Build-SignedRelease.ps1, which repeats the compatibility check in the assembler; it holds no secret but its own token.
    $signedJob = $workflow.Substring((Get-IndexOf $workflow "`n  signed_release:"))
    $signedJob = $signedJob.Substring(0, (Get-IndexOf $signedJob "`n  release_signed:"))
    $releaser = Read-Text 'build/Build-SignedRelease.ps1'
    Assert-That ($workflow -notmatch 'Assemble-ProductionPackage' -and @([regex]::Matches($workflow, 'Build-SignedRelease\.ps1 ')).Count -eq 2 -and
        $signedJob -match '\./build/Build-SignedRelease\.ps1 ' -and $signedJob -match 'fetch-depth: 0' -and
        @([regex]::Matches($workflow, 'secrets\.')).Count -eq @([regex]::Matches($workflow, 'secrets\.GITHUB_TOKEN')).Count) 'CI assembles a production package only from committed signed drivers, with no secret but its own token'
    $check = Get-IndexOf $signedJob '- name: Verify signed driver compatibility'
    $download = Get-IndexOf $signedJob 'actions/download-artifact@v4'
    $assembly = Get-IndexOf $signedJob './build/Build-SignedRelease.ps1 -ApplicationPackage'
    Assert-That ((Get-IndexOf $signedJob 'fetch-depth: 0') -lt $check -and $check -lt $download -and $download -lt $assembly -and
        $signedJob.Substring($check, $download - $check) -match 'Build-SignedRelease\.ps1 -CheckCompatibilityFor \$env:VERSION' -and
        $signedJob -match 'steps\.compatibility\.outputs\.cab' -and $signedJob -match '-SubmissionCab \$env:SUBMISSION_CAB' -and
        $signedJob -notmatch 'continue-on-error') 'Compatibility must block assembly before application download and pass the checked CAB forward'
    # Only a maintainer starts it (workflow_dispatch with signed_release, on master); no push builds or publishes one.
    $guard = Get-IndexOf $signedJob "if: github.ref != 'refs/heads/master'"
    Assert-That ($signedJob -match "`n    if: github\.event_name == 'workflow_dispatch' && inputs\.signed_release`n" -and $signedJob -notmatch "'push'" -and
        $guard -lt (Get-IndexOf $signedJob 'actions/checkout@v4') -and $signedJob.Substring($guard) -match '^[^\n]+\n\s+shell: pwsh\n\s+run: throw ') 'A signed release is built only when started by hand on master'
    $releaseJob = $workflow.Substring((Get-IndexOf $workflow "`n  release_signed:"))
    Assert-That ($workflow -notmatch 'draft: true' -and $releaseJob -match "`n    needs: \[signed_release\]`n    runs-on:" -and $releaseJob -match 'draft: false' -and
        $releaseJob -match 'make_latest: true') 'The signed release is published as the latest release, not as a draft'
    Assert-That ($releaser -notmatch '(?i)signtool|Set-AuthenticodeSignature|Import-Certificate|Import-PfxCertificate|New-SelfSignedCertificate|Cert:\\' -and
        $releaser -match '& "\$PSScriptRoot/Assemble-ProductionPackage\.ps1" -SubmissionCab \$cab -SignedDrivers \$drivers -ApplicationPackage \$ApplicationPackage') 'The signed release script signs and trusts nothing and runs the assembler'
    # Test builds are pre-releases (beta from master, alpha from branches) with their submission attached; only the
    # signed job publishes a release that is not a pre-release.
    Assert-That ($workflow -match 'echo "tag=\$VERSION-beta"' -and $workflow -match 'echo "tag=\$VERSION-alpha-\$slug"' -and
        @([regex]::Matches($workflow, 'prerelease: false')).Count -eq 1 -and $workflow.IndexOf('prerelease: false') -gt $workflow.IndexOf("`n  release_signed:") -and
        $workflow -match 'release/\*\*/\*-attestation-unsigned\.cab') 'Beta and alpha pre-releases carry their submission; only the signed job publishes Stable'
    Assert-That ($assembler -notmatch '(?i)signtool|Set-AuthenticodeSignature|Import-Certificate|Import-PfxCertificate|New-SelfSignedCertificate|Cert:\\') 'The assembler signs and trusts nothing'
    $mainAssembly = $assembler.Substring((Get-IndexOf $assembler "`n`$cab = (Resolve-Path"))
    Assert-That ($mainAssembly -match '(?s)\$signatures = @\(Assert-ProductionDrivers \$stage\)\r?\n[^\n]*\n    if \(@\(\$signatures \| Where-Object \{ -not \$_\.revocationChecked \}\)\.Count\)\r?\n    \{\r?\n        throw ') 'A release needs an answer about revocation'
    $steps = @('$manifest = Read-SubmissionManifest $cab', '$applicationMetadata = Assert-ApplicationPackage $application',
        '$head -cne $applicationMetadata.commit -or $changes', 'Assert-DriverSources $root $manifest.commit $head', 'Assert-SubmittedFiles $submitted $manifest',
        'Assert-ReturnedDrivers $returned $submitted', 'Test-DriverSymbols.ps1', 'Test-DriverVariant.ps1" -Variant Distribution',
        'New-ProductionStage $stage', 'Test-PackageLayout.ps1" -PackageDirectory $stage -Variant Distribution',
        'Assert-PackageDrivers $stage', 'Assert-ProductionDrivers $stage', 'SHA256SUMS.txt', 'Compress-Archive', 'Build-Installer.ps1', 'ConvertTo-Json -Depth 6')
    for ($index = 1; $index -lt $steps.Count; $index++)
    {
        Assert-That ((Get-IndexOf $mainAssembly $steps[$index - 1]) -lt (Get-IndexOf $mainAssembly $steps[$index])) "The assembler runs '$($steps[$index - 1])' before '$($steps[$index])'"
    }
    if ($PSVersionTable.PSVersion.Major -lt 7)
    {
        Write-Host 'Production assembly checks need PowerShell 7; skipped in this run.'
    }
    else
    {
        $tokens = $null; $errors = $null
        $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'build/Assemble-ProductionPackage.ps1'), [ref]$tokens, [ref]$errors)
        if ($errors.Count)
        {
            throw ($errors | Out-String)
        }
        $definitions = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in @(
                        'Assert-SubmittedFiles', 'Assert-ReturnedDrivers', 'Assert-ApplicationPackage',
                        'Assert-DriverSources', 'New-ProductionMetadata', 'New-ProductionStage', 'Get-FileRecords') }, $false))
        if ($definitions.Count -ne 7)
        {
            throw 'Expected the assembler''s seven checks and steps.'
        }
        foreach ($definition in $definitions)
        {
            . ([scriptblock]::Create($definition.Extent.Text))
        }

        . "$PSScriptRoot/DriverCompatibility.ps1"

        # A submission as CI makes it: eight files, a CAB and its manifest.
        $submitted = Join-Path $scratch 'submitted'
        foreach ($driver in @(@('qcachelab', 21), @('qcramdisk', 22)))
        {
            $folder = Join-Path $submitted $driver[0]
            New-Item -ItemType Directory -Path $folder -Force | Out-Null
            [IO.File]::WriteAllBytes((Join-Path $folder "$($driver[0]).sys"), (New-TestImage $driver[1]))
            [IO.File]::WriteAllBytes((Join-Path $folder "$($driver[0]).pdb"), [Text.Encoding]::ASCII.GetBytes("symbols of $($driver[0])"))
            [IO.File]::WriteAllBytes((Join-Path $folder "$($driver[0]).inf"), [Text.Encoding]::ASCII.GetBytes("; $($driver[0])`r`n[Version]`r`n"))
            [IO.File]::WriteAllBytes((Join-Path $folder "$($driver[0]).cat"), [Text.Encoding]::ASCII.GetBytes("unsigned catalog of $($driver[0])"))
        }
        $cab = Join-Path $scratch 'QueueCache-0.4.1.1-x64-attestation-unsigned.cab'
        [IO.File]::WriteAllBytes($cab, [Text.Encoding]::ASCII.GetBytes('MSCF stand-in'))
        $commit = 'c20b7764d589c05fba136e6ac5bc685becaf7b75'
        $records = @(Get-FileRecords $submitted)
        Assert-That ($records.Count -eq 8 -and $records[0].path -ceq 'qcachelab/qcachelab.cat' -and $records[0].sha256 -match '^[0-9A-F]{64}$') 'File records name each file with its SHA-256'
        function Set-Manifest([hashtable]$Change = @{}, [string[]]$Remove = @())
        {
            $values = [ordered]@{ cab = (Split-Path $cab -Leaf); cabSha256 = (Get-FileHash -LiteralPath $cab -Algorithm SHA256).Hash; variant = 'Distribution'
                version = '0.4.1.1'; configuration = 'Release'; commit = $commit; files = $records }
            foreach ($name in $Change.Keys) { $values[$name] = $Change[$name] }
            foreach ($name in $Remove) { $values.Remove($name) }
            $values | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath ([IO.Path]::ChangeExtension($cab, '.json')) -Encoding utf8
        }
        Assert-Rejected { Read-SubmissionManifest $cab } 'Missing submission manifest*' 'A CAB without its manifest'
        Set-Manifest
        $manifest = Read-SubmissionManifest $cab
        Assert-That ($manifest.commit -ceq $commit -and @($manifest.files).Count -eq 8) 'A submission manifest is read'
        foreach ($change in @(@{ variant = 'Lab' }, @{ configuration = 'Debug' }, @{ version = '0.4.1' }, @{ commit = 'c20b776' }))
        {
            Set-Manifest $change
            Assert-Rejected { Read-SubmissionManifest $cab } '*is not a Release submission of Distribution drivers*' "A submission with $($change.Keys) $($change.Values)"
        }
        Set-Manifest -Remove 'variant'
        Assert-Rejected { Read-SubmissionManifest $cab } '*is not a Release submission of Distribution drivers*' 'A submission without a variant'
        Set-Manifest @{ cabSha256 = '0' * 64 }
        Assert-Rejected { Read-SubmissionManifest $cab } '*does not describe*' 'A manifest of another CAB'
        Set-Manifest @{ files = @($records | Select-Object -First 7) }
        Assert-Rejected { Read-SubmissionManifest $cab } '*exactly the eight submitted files*' 'A manifest of seven files'
        Set-Manifest @{ files = @($records | Select-Object -First 7) + @([ordered]@{ path = 'qcramdisk/qcramdisk.dll'; sha256 = $records[7].sha256 }) }
        Assert-Rejected { Read-SubmissionManifest $cab } '*exactly the eight submitted files*' 'A manifest of another file set'
        Set-Manifest @{ files = @($records | Select-Object -First 7) + @([ordered]@{ path = $records[7].path; sha256 = 'not a hash' }) }
        Assert-Rejected { Read-SubmissionManifest $cab } '*exactly the eight submitted files*' 'A manifest without a hash'
        Set-Manifest
        $manifest = Read-SubmissionManifest $cab

        Assert-SubmittedFiles $submitted $manifest
        Set-Content -LiteralPath (Join-Path $submitted 'extra.txt') -Value 'extra'
        Assert-Rejected { Assert-SubmittedFiles $submitted $manifest } 'The submission CAB holds 9 files*' 'An extra submitted file'
        Remove-Item -LiteralPath (Join-Path $submitted 'extra.txt')
        $pdb = Join-Path $submitted 'qcramdisk/qcramdisk.pdb'
        $kept = [IO.File]::ReadAllBytes($pdb)
        Add-Content -LiteralPath $pdb -Value 'changed'
        Assert-Rejected { Assert-SubmittedFiles $submitted $manifest } "The submission CAB's qcramdisk/qcramdisk.pdb is not the file*" 'A changed submitted file'
        [IO.File]::WriteAllBytes($pdb, $kept)

        # What Partner Center returns: each SYS signed, a new catalog, the INF as submitted, maybe the PDB.
        $returned = Join-Path $scratch 'returned'
        function New-Returned([switch]$WithSymbols)
        {
            Remove-Item -LiteralPath $returned -Recurse -Force -ErrorAction SilentlyContinue
            foreach ($driver in @(@('qcachelab', 31), @('qcramdisk', 32)))
            {
                $folder = Join-Path $returned $driver[0]
                New-Item -ItemType Directory -Path $folder -Force | Out-Null
                [IO.File]::WriteAllBytes((Join-Path $folder "$($driver[0]).sys"), (Add-TestSignature ([IO.File]::ReadAllBytes((Join-Path $submitted "$($driver[0])/$($driver[0]).sys"))) $driver[1]))
                Copy-Item -LiteralPath (Join-Path $submitted "$($driver[0])/$($driver[0]).inf") -Destination $folder
                [IO.File]::WriteAllBytes((Join-Path $folder "$($driver[0]).cat"), [Text.Encoding]::ASCII.GetBytes("Microsoft's catalog of $($driver[0])"))
                if ($WithSymbols)
                {
                    Copy-Item -LiteralPath (Join-Path $submitted "$($driver[0])/$($driver[0]).pdb") -Destination $folder
                }
            }
        }
        New-Returned
        Assert-ReturnedDrivers $returned $submitted
        New-Returned -WithSymbols
        Assert-ReturnedDrivers $returned $submitted
        Add-Content -LiteralPath (Join-Path $returned 'qcachelab/qcachelab.pdb') -Value 'changed'
        Assert-Rejected { Assert-ReturnedDrivers $returned $submitted } "The signed qcachelab driver's qcachelab.pdb differs*" 'Returned symbols that differ'
        New-Returned
        Add-Content -LiteralPath (Join-Path $returned 'qcramdisk/qcramdisk.inf') -Value '; changed'
        Assert-Rejected { Assert-ReturnedDrivers $returned $submitted } "The signed qcramdisk driver's qcramdisk.inf differs*" 'A returned INF that differs'
        New-Returned
        Remove-Item -LiteralPath (Join-Path $returned 'qcachelab/qcachelab.cat')
        Assert-Rejected { Assert-ReturnedDrivers $returned $submitted } 'The signed drivers have no qcachelab/qcachelab.cat.' 'No returned catalog'
        foreach ($extra in 'qcramdisk/readme.txt', 'qcramdisk/qcramdisk.dll', 'qcachelab/x64/qcachelab.sys')
        {
            New-Returned
            New-Item -ItemType File -Path (Join-Path $returned $extra) -Force | Out-Null
            Assert-Rejected { Assert-ReturnedDrivers $returned $submitted } 'Unexpected file in the signed * driver*' "An unexpected returned $extra"
        }
        foreach ($extra in 'other/', 'notes.txt')
        {
            New-Returned
            if ($extra.EndsWith('/')) { New-Item -ItemType Directory -Path (Join-Path $returned $extra) | Out-Null } else { New-Item -ItemType File -Path (Join-Path $returned $extra) | Out-Null }
            Assert-Rejected { Assert-ReturnedDrivers $returned $submitted } 'The signed drivers must be the folders qcachelab and qcramdisk*' "An unexpected returned $extra"
        }
        New-Returned
        Remove-Item -LiteralPath (Join-Path $returned 'qcramdisk') -Recurse
        Assert-Rejected { Assert-ReturnedDrivers $returned $submitted } 'The signed drivers must be the folders qcachelab and qcramdisk*' 'One returned driver'
        New-Returned
        Copy-Item -LiteralPath (Join-Path $submitted 'qcachelab/qcachelab.sys') -Destination (Join-Path $returned 'qcachelab') -Force
        Assert-Rejected { Assert-ReturnedDrivers $returned $submitted } '*qcachelab.sys has no embedded signature.' 'A returned driver without a signature'
        New-Returned
        Copy-Item -LiteralPath (Join-Path $returned 'qcramdisk/qcramdisk.sys') -Destination (Join-Path $returned 'qcachelab/qcachelab.sys') -Force
        Assert-Rejected { Assert-ReturnedDrivers $returned $submitted } '*is not * with a signature added*' 'The other driver, signed'
        New-Returned
        $changed = [IO.File]::ReadAllBytes((Join-Path $returned 'qcramdisk/qcramdisk.sys'))
        $changed[0x480] = $changed[0x480] -bxor 0x80
        [IO.File]::WriteAllBytes((Join-Path $returned 'qcramdisk/qcramdisk.sys'), $changed)
        Assert-Rejected { Assert-ReturnedDrivers $returned $submitted } '*is not * with a signature added*' 'A returned driver whose code changed'
        New-Returned

        # The applications: an unsigned Release package from a clean tree, as its SHA256SUMS.txt lists it.
        $application = Join-Path $scratch 'application'
        function New-Application([hashtable]$Change = @{})
        {
            Remove-Item -LiteralPath $application -Recurse -Force -ErrorAction SilentlyContinue
            foreach ($file in 'controller/qcache.exe', 'controller/QueueCache.Developer.dll', 'desktop/QueueCache.Desktop.exe', 'desktop/runtimes/x.dll', 'driver/qcachelab.sys')
            {
                New-Item -ItemType File -Path (Join-Path $application $file) -Force | Out-Null
                Set-Content -LiteralPath (Join-Path $application $file) -Value "content of $file"
            }
            $values = [ordered]@{ version = '0.4.1.1'; configuration = 'Release'; variant = 'Lab'; signing = 'unsigned'; commit = $commit
                workingTreeDirty = $false; dotnetSdk = '11.0.101'; wdkSdkPackage = '10.0.28000.3231' }
            foreach ($name in $Change.Keys) { $values[$name] = $Change[$name] }
            $values | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $application 'build-info.json') -Encoding utf8
            # Windows paths, as build/Build.ps1 writes them.
            Get-ChildItem -LiteralPath $application -File -Recurse | Sort-Object FullName | ForEach-Object {
                '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash, [IO.Path]::GetRelativePath($application, $_.FullName).Replace('/', '\')
            } | Set-Content -LiteralPath (Join-Path $application 'SHA256SUMS.txt') -Encoding utf8
        }
        New-Application
        $applicationMetadata = Assert-ApplicationPackage $application
        Assert-That ($applicationMetadata.dotnetSdk -ceq '11.0.101') 'The application package is read'
        foreach ($change in @(@{ commit = 'c20b776' }, @{ version = '0.4.1' }, @{ configuration = 'Debug' }, @{ variant = 'Distribution' },
                @{ signing = 'lab' }, @{ workingTreeDirty = $true }, @{ workingTreeDirty = $null }))
        {
            New-Application $change
            Assert-Rejected { Assert-ApplicationPackage $application } 'The application package is not an unsigned Release package*' "An application package with $($change.Keys) '$($change.Values)'"
        }
        # A later build of the applications is the assembler's to accept (Assert-DriverSources), not refused here.
        New-Application @{ version = '0.4.2.1'; commit = 'd' * 40 }
        Assert-That ((Assert-ApplicationPackage $application).version -ceq '0.4.2.1') 'An application package of a later build is read'
        New-Application
        Add-Content -LiteralPath (Join-Path $application 'desktop/runtimes/x.dll') -Value 'changed'
        Assert-Rejected { Assert-ApplicationPackage $application } 'Application file desktop/runtimes/x.dll is not the one*' 'A changed application file'
        New-Application
        Set-Content -LiteralPath (Join-Path $application 'controller/unlisted.dll') -Value 'unlisted'
        Assert-Rejected { Assert-ApplicationPackage $application } 'Application file controller/unlisted.dll is not the one*' 'An unlisted application file'
        New-Application
        Remove-Item -LiteralPath (Join-Path $application 'desktop/runtimes/x.dll')
        Assert-Rejected { Assert-ApplicationPackage $application } 'Application file desktop/runtimes/x.dll is missing*' 'A missing application file'
        New-Application
        Add-Content -LiteralPath (Join-Path $application 'SHA256SUMS.txt') -Value 'not a checksum line'
        Assert-Rejected { Assert-ApplicationPackage $application } "Invalid line in the application package's SHA256SUMS.txt*" 'An invalid checksum line'
        New-Application
        Remove-Item -LiteralPath (Join-Path $application 'build-info.json')
        Assert-Rejected { Assert-ApplicationPackage $application } 'The application package has no build-info.json*' 'An application package without build-info.json'
        New-Application

        $productionMetadata = New-ProductionMetadata $manifest $applicationMetadata
        Assert-That ($productionMetadata.signing -ceq 'production' -and $productionMetadata.variant -ceq 'Distribution' -and $productionMetadata.driverSigned -and
            $productionMetadata.version -ceq '0.4.1.1' -and $productionMetadata.commit -ceq $commit -and $productionMetadata.configuration -ceq 'Release' -and
            $productionMetadata.wdkSdkPackage -ceq '10.0.28000.3231' -and $productionMetadata.submissionCabSha256 -ceq $manifest.cabSha256 -and
            $productionMetadata.driverVersion -ceq '0.4.1.1' -and $productionMetadata.driverCommit -ceq $commit -and
            -not $productionMetadata.Contains('labWriteCache')) 'Production build-info.json'
        $later = New-ProductionMetadata $manifest ([pscustomobject]@{ version = '0.4.2.1'; commit = 'd' * 40; dotnetSdk = '11.0.101'; wdkSdkPackage = '10.0.28000.3231' })
        Assert-That ($later.version -ceq '0.4.2.1' -and $later.commit -ceq ('d' * 40) -and $later.driverVersion -ceq '0.4.1.1' -and $later.driverCommit -ceq $commit -and
            (Get-PackageDriverVersion ([pscustomobject]$later)) -ceq '0.4.1.1') 'A later build records its own version and the drivers'' version and commit'

        # The signed drivers fit a later commit only while the driver sources are unchanged since the submission.
        $repo = Join-Path $scratch 'repo'
        New-Item -ItemType Directory -Path $repo | Out-Null
        function Invoke-TestGit
        {
            & git -C $repo -c user.name=test -c user.email=test@example.invalid -c commit.gpgsign=false @args
            if ($LASTEXITCODE) { throw "git $args failed" }
        }
        function Set-RepoFile([string]$Path, [string]$Content)
        {
            New-Item -ItemType File -Path (Join-Path $repo $Path) -Force | Out-Null
            Set-Content -LiteralPath (Join-Path $repo $Path) -Value $Content
            Invoke-TestGit add -- $Path
            Invoke-TestGit commit -q -m "change $Path"
            return (& git -C $repo rev-parse HEAD)
        }
        Invoke-TestGit init -q
        $null = Set-RepoFile 'driver/qcache/writecache.cpp' 'one'
        $signedCommit = Set-RepoFile 'build/packages.config' 'toolchain'
        $appOnly = Set-RepoFile 'src/app.cs' 'app'
        $labOnly = Set-RepoFile 'driver/powerlab/powerlab.cpp' 'lab fixture'
        Assert-DriverSources $repo $signedCommit $signedCommit
        Assert-DriverSources $repo $signedCommit $appOnly
        Assert-DriverSources $repo $signedCommit $labOnly
        # Run the actual workflow entry point in the fixture checkout. Only the GitHub CLI is simulated.
        function Test-CompatibilityStep([string]$ExpectedFailure)
        {
            $fixtureCab = $cab
            function gh
            {
                if ($args[0] -eq 'release' -and $args[1] -eq 'list') { return '0.4.1.1-beta' }
                if ($args[0] -ne 'release' -or $args[1] -ne 'download') { throw 'Unexpected gh command' }
                $destination = $args[[array]::IndexOf($args, '-D') + 1]
                Copy-Item -LiteralPath $fixtureCab, ([IO.Path]::ChangeExtension($fixtureCab, '.json')) -Destination $destination
            }
            $output = Join-Path $scratch 'compatibility-output'
            $summary = Join-Path $scratch 'compatibility-summary'
            $log = Join-Path $scratch 'compatibility-log'
            Remove-Item -LiteralPath $output, $summary, $log -Force -ErrorAction SilentlyContinue
            $oldOutput, $oldSummary, $oldActions = $env:GITHUB_OUTPUT, $env:GITHUB_STEP_SUMMARY, $env:GITHUB_ACTIONS
            try
            {
                $env:GITHUB_OUTPUT = $output
                $env:GITHUB_STEP_SUMMARY = $summary
                $env:GITHUB_ACTIONS = 'true'
                $runCheck = { & "$repo/build/Build-SignedRelease.ps1" -CheckCompatibilityFor '0.4.2.1' -Repository 'fixture/repo' 6> $log }
                if ($ExpectedFailure)
                {
                    Assert-Rejected $runCheck $ExpectedFailure 'The dedicated compatibility step'
                    Assert-That (-not (Test-Path $output)) 'A failed check must not pass a CAB to assembly'
                }
                else
                {
                    & $runCheck
                    $checkedCab = (Get-Content -LiteralPath $output -Raw).Trim() -replace '^cab=', ''
                    Assert-That ((Read-SubmissionManifest $checkedCab).commit -ceq $signedCommit) 'Assembly receives the checked submission and manifest'
                }
                return Get-Content -LiteralPath $summary -Raw
            }
            finally
            {
                $env:GITHUB_OUTPUT, $env:GITHUB_STEP_SUMMARY, $env:GITHUB_ACTIONS = $oldOutput, $oldSummary, $oldActions
            }
        }
        Copy-Item "$root/build/Build-SignedRelease.ps1", "$root/build/DriverCompatibility.ps1" -Destination "$repo/build"
        New-Item -ItemType File -Path "$repo/signed-drivers/0.4.1.1/Signed.zip" -Force | Out-Null
        Set-Manifest @{ commit = $signedCommit }
        $report = Test-CompatibilityStep
        Assert-That ($report -match 'Signed driver sources match' -and $report.Contains($labOnly)) 'Application and Lab-only changes still allow signing reuse'
        $driverChange = Set-RepoFile 'driver/shared/buildvariant.h' 'changed'
        Assert-Rejected { Assert-DriverSources $repo $signedCommit $driverChange } '*driver sources changed after*driver/shared/buildvariant.h*' 'A driver source changed since the signing'
        $null = Set-RepoFile 'driver/ramdisk/device.cpp' 'changed'
        $report = Test-CompatibilityStep 'Stable release blocked*driver/ramdisk/device.cpp*driver/shared/buildvariant.h*'
        $annotation = Get-Content -LiteralPath (Join-Path $scratch 'compatibility-log') -Raw
        Assert-That ($annotation.Contains('::error title=Signed drivers are outdated::Stable release blocked.') -and
            $report.Contains('Signed drivers are outdated') -and $report.Contains('driver/shared/buildvariant.h') -and
            $report.Contains('driver/ramdisk/device.cpp') -and -not $report.Contains('src/app.cs') -and
            $report.Contains('QueueCache-attestation-0.4.2.1-unsigned') -and $report.Contains('QueueCache-0.4.2.1-x64-attestation-unsigned.cab') -and
            $report.Contains('signed-drivers/0.4.2.1/')) 'Outdated drivers produce a visible error, changed files, artifact, CAB and replacement folder'
        Set-Manifest @{ commit = 'e' * 40 }
        $report = Test-CompatibilityStep '*which this checkout does not have*'
        Assert-That ($report.Contains('could not be verified') -and -not $report.Contains('outdated')) 'Missing history blocks release without claiming a source change'
        Set-Manifest
        Invoke-TestGit reset -q --hard $labOnly
        $toolchain = Set-RepoFile 'build/packages.config' 'newer toolchain'
        Assert-Rejected { Assert-DriverSources $repo $signedCommit $toolchain } '*driver sources changed after*build/packages.config*' 'A changed driver toolchain'
        Assert-Rejected { Assert-DriverSources $repo ('e' * 40) $appOnly } '*which this checkout does not have*' 'Drivers from a commit this checkout lacks'
        Assert-Rejected { Assert-DriverSources $repo $toolchain $appOnly } '*is not an ancestor of*' 'Drivers from a later commit than the applications'
        Assert-That ($productionMetadata.driverBuild.compilerResult -ceq 'notRecorded' -and
            $productionMetadata.driverBuild.staticAnalysisResult -ceq 'notRecorded' -and $null -eq $productionMetadata.driverBuild.compilerVersion) 'No invented compiler or analysis evidence'
        Set-Manifest @{ driverBuild = @{ compiler = 'MSVC'; compilerResult = 'succeeded'; msbuildVersion = '18.0' }; infVerifH = 'succeeded' }
        $reported = (New-ProductionMetadata (Read-SubmissionManifest $cab) $applicationMetadata).driverBuild
        Assert-That ($reported.compilerResult -ceq 'succeeded' -and $reported.msbuildVersion -ceq '18.0' -and
            $reported.infVerifH -ceq 'succeeded' -and $reported.staticAnalysisResult -ceq 'notRecorded') 'Build and INF checks are separate from static analysis'
        Set-Manifest
        Assert-That ((Get-PackageSigning ([pscustomobject]$productionMetadata)) -ceq 'production') 'Setup takes the production package for production'

        # The production package: returned files unchanged, submitted symbols, notices from this tree. Its
        # drivers here have no version resource, so the layout check stops only at the drivers' variant.
        $stage = Join-Path $scratch 'stage'
        New-ProductionStage $stage $application $returned $submitted $root $productionMetadata
        foreach ($driver in @(@('driver', 'qcachelab'), @('ramdisk', 'qcramdisk')))
        {
            foreach ($extension in 'sys', 'inf', 'cat')
            {
                Assert-That ((Get-FileHash -LiteralPath (Join-Path $stage "$($driver[0])/$($driver[1]).$extension")).Hash -eq
                    (Get-FileHash -LiteralPath (Join-Path $returned "$($driver[1])/$($driver[1]).$extension")).Hash) "The package has the returned $($driver[1]).$extension"
            }
            Assert-That ((Get-FileHash -LiteralPath (Join-Path $stage "$($driver[0])/$($driver[1]).pdb")).Hash -eq
                (Get-FileHash -LiteralPath (Join-Path $submitted "$($driver[1])/$($driver[1]).pdb")).Hash) "The package has the submitted $($driver[1]).pdb"
        }
        Assert-That (-not (Test-Path -LiteralPath (Join-Path $stage 'SHA256SUMS.txt')) -and
            (Get-Content -LiteralPath (Join-Path $stage 'controller/qcache.exe') -Raw) -match 'content of controller/qcache.exe') 'The package takes the applications only'
        $layout = "$PSScriptRoot/Test-PackageLayout.ps1"
        Assert-Rejected { & $layout -PackageDirectory $stage -Variant Distribution } 'Driver variant mismatch:*' 'A production package, up to the drivers'' variant'
        Assert-Rejected { & $layout -PackageDirectory $stage -Variant Lab } 'Expected a Lab package*' 'A production package as Lab'
        $info = Join-Path $stage 'build-info.json'
        $kept = Get-Content -LiteralPath $info -Raw
        foreach ($signing in 'lab', 'unsigned', 'Production', $null)
        {
            $changedMetadata = $kept | ConvertFrom-Json
            $changedMetadata.signing = $signing
            $changedMetadata | ConvertTo-Json | Set-Content -LiteralPath $info -Encoding utf8
            Assert-Rejected { & $layout -PackageDirectory $stage -Variant Distribution } "Package signing '*' is unknown or does not match its Distribution drivers." "A Distribution package signed '$signing'"
        }
        Set-Content -LiteralPath $info -Value $kept -Encoding utf8 -NoNewline
        foreach ($change in @(@('remove', 'driver/qcachelab.cat'), @('remove', 'ramdisk/qcramdisk.pdb'), @('add', 'driver/qcachelab.cer'), @('add', 'ramdisk/x64/')))
        {
            $target = Join-Path $stage $change[1]
            if ($change[0] -eq 'remove') { $saved = [IO.File]::ReadAllBytes($target); Remove-Item -LiteralPath $target }
            elseif ($change[1].EndsWith('/')) { New-Item -ItemType Directory -Path $target | Out-Null }
            else { New-Item -ItemType File -Path $target | Out-Null }
            Assert-Rejected { & $layout -PackageDirectory $stage -Variant Distribution } "A production package's * folder must hold exactly*" "A production package that changed $($change[1])"
            if ($change[0] -eq 'remove') { [IO.File]::WriteAllBytes($target, $saved) } else { Remove-Item -LiteralPath $target -Recurse }
        }
        Assert-Rejected { & $layout -PackageDirectory $stage -Variant Distribution } 'Driver variant mismatch:*' 'The restored production package'

        # build/Build-SignedRelease.ps1: the newest signed set and the folder of the returned drivers.
        $releaseAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'build/Build-SignedRelease.ps1'), [ref]$tokens, [ref]$errors)
        if ($errors.Count)
        {
            throw ($errors | Out-String)
        }
        foreach ($definition in @($releaseAst.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
                        $node.Name -in @('Get-SignedDriverSet', 'Expand-SignedDriverSet') }, $false)))
        {
            . ([scriptblock]::Create($definition.Extent.Text))
        }
        $sets = Join-Path $scratch 'signed-drivers'
        Assert-Rejected { Get-SignedDriverSet $sets } 'There is no*' 'No signed-drivers folder'
        New-Item -ItemType Directory -Path $sets | Out-Null
        Set-Content -LiteralPath (Join-Path $sets 'README.md') -Value 'notes'
        Assert-Rejected { Get-SignedDriverSet $sets } '*holds no signed driver set*' 'An empty signed-drivers folder'
        function New-Set([string]$Version, [string[]]$Files)
        {
            $folder = New-Item -ItemType Directory -Path (Join-Path $sets $Version) -Force
            foreach ($file in $Files)
            {
                if ($file.EndsWith('/')) { New-Item -ItemType Directory -Path (Join-Path $folder $file) -Force | Out-Null }
                else { Set-Content -LiteralPath (Join-Path $folder $file) -Value $file }
            }
        }
        New-Set '0.4.9.1' @('Signed_1.zip')
        New-Set '0.4.10.1' @('Signed_2.zip', 'notes.md')
        $set = Get-SignedDriverSet $sets
        Assert-That ($set.Version -ceq '0.4.10.1' -and (Split-Path $set.Zip -Leaf) -ceq 'Signed_2.zip') 'The numerically newest set is chosen'
        foreach ($wrong in @(@('0.4.11.1', @('a.zip', 'b.zip')), @('0.4.12.1', @('a.zip', 'drivers/')), @('0.4.13.1', @('a.zip', 'qcachelab.sys')), @('0.4.14.1', @())))
        {
            New-Set $wrong[0] $wrong[1]
            Assert-Rejected { Get-SignedDriverSet $sets } "signed-drivers/$($wrong[0])/ must hold exactly the zip*" "A set holding $($wrong[1] -join ', ')"
            Remove-Item -LiteralPath (Join-Path $sets $wrong[0]) -Recurse -Force
        }
        foreach ($name in @('0.4.01.1', 'latest', '0.4.1'))
        {
            New-Item -ItemType Directory -Path (Join-Path $sets $name) | Out-Null
            Assert-Rejected { Get-SignedDriverSet $sets } "*only hold folders named after a four-part driver version*$name*" "A set folder named $name"
            Remove-Item -LiteralPath (Join-Path $sets $name)
        }
        Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
        function New-ReturnedZip([string]$Path, [string[]]$Entries)
        {
            $stream = [IO.File]::Create($Path)
            $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create)
            try
            {
                foreach ($entry in $Entries)
                {
                    $writer = [IO.StreamWriter]::new($zip.CreateEntry($entry).Open())
                    $writer.Write("content of $entry")
                    $writer.Dispose()
                }
            }
            finally
            {
                $zip.Dispose(); $stream.Dispose()
            }
        }
        $partnerCenter = @('drivers/qcachelab/qcachelab.cat', 'drivers/qcachelab/qcachelab.inf', 'drivers/qcachelab/qcachelab.sys',
            'drivers/qcramdisk/qcramdisk.cat', 'drivers/qcramdisk/qcramdisk.inf', 'drivers/qcramdisk/qcramdisk.sys')
        New-ReturnedZip (Join-Path $scratch 'returned.zip') $partnerCenter
        $found = Expand-SignedDriverSet (Join-Path $scratch 'returned.zip') (Join-Path $scratch 'returned-1')
        Assert-That ((Split-Path $found -Leaf) -ceq 'drivers' -and (Test-Path -LiteralPath (Join-Path $found 'qcramdisk/qcramdisk.sys'))) 'Partner Center''s layout: the drivers folder holds both drivers'
        New-ReturnedZip (Join-Path $scratch 'flat.zip') @($partnerCenter | ForEach-Object { $_.Substring(8) })
        Assert-That ((Expand-SignedDriverSet (Join-Path $scratch 'flat.zip') (Join-Path $scratch 'returned-2')) -ceq [IO.Path]::GetFullPath((Join-Path $scratch 'returned-2'))) 'Drivers at the top of the zip'
        New-ReturnedZip (Join-Path $scratch 'traversal.zip') @($partnerCenter + '../outside.txt')
        Assert-Rejected { Expand-SignedDriverSet (Join-Path $scratch 'traversal.zip') (Join-Path $scratch 'returned-3') } '*entry outside its own folder*' 'A zip entry outside its folder'
        Assert-That (-not (Test-Path -LiteralPath (Join-Path $scratch 'outside.txt'))) 'Nothing of a refused zip is extracted'
        New-ReturnedZip (Join-Path $scratch 'partial.zip') @($partnerCenter | Where-Object { $_ -notlike '*qcramdisk.sys' })
        Assert-Rejected { Expand-SignedDriverSet (Join-Path $scratch 'partial.zip') (Join-Path $scratch 'returned-4') } '*one folder with qcachelab/qcachelab.sys and qcramdisk/qcramdisk.sys*' 'A zip without the RAM disk driver'

        # License notices: required, byte for byte as this tree has them, with no other license file. A package
        # without drivers reaches these checks here.
        $notices = Join-Path $scratch 'notices'
        New-Item -ItemType Directory -Path $notices | Out-Null
        Copy-Item -LiteralPath (Join-Path $application 'controller'), (Join-Path $application 'desktop') -Destination $notices -Recurse
        Copy-Item -LiteralPath (Join-Path $stage 'LICENSE'), (Join-Path $stage 'THIRD_PARTY_NOTICES.md') -Destination $notices
        Copy-Item -LiteralPath (Join-Path $stage 'LICENSES') -Destination (Join-Path $notices 'LICENSES') -Recurse
        Copy-Item -LiteralPath (Join-Path $stage 'docs') -Destination (Join-Path $notices 'docs') -Recurse
        [ordered]@{ version = '0.4.1.1'; variant = 'Lab'; signing = 'unsigned'; driverIncluded = $false } | ConvertTo-Json |
            Set-Content -LiteralPath (Join-Path $notices 'build-info.json') -Encoding utf8
        & $layout -PackageDirectory $notices -Variant Lab | Out-Null
        $licenses = @(Get-ChildItem -LiteralPath (Join-Path $root 'LICENSES') -File | ForEach-Object { "LICENSES/$($_.Name)" })
        foreach ($notice in @('LICENSE', 'THIRD_PARTY_NOTICES.md', 'docs/LICENSING_REVIEW.md') + $licenses)
        {
            $path = Join-Path $notices $notice
            $saved = [IO.File]::ReadAllBytes($path)
            [IO.File]::WriteAllBytes($path, [byte[]]($saved + [byte]0x20))
            Assert-Rejected { & $layout -PackageDirectory $notices } "Packaged license notice differs from the source: $notice" "A changed $notice"
            if ($notice -like 'LICENSES/*')
            {
                Remove-Item -LiteralPath $path
                Assert-Rejected { & $layout -PackageDirectory $notices } 'Packaged LICENSES differ from the source*' "A missing $notice"
            }
            else
            {
                Remove-Item -LiteralPath $path
                Assert-Rejected { & $layout -PackageDirectory $notices } "Missing license notice: $notice" "A missing $notice"
            }
            [IO.File]::WriteAllBytes($path, $saved)
        }
        Set-Content -LiteralPath (Join-Path $notices 'LICENSES/Other.txt') -Value 'another license'
        Assert-Rejected { & $layout -PackageDirectory $notices } 'Packaged LICENSES differ from the source*' 'An extra license file'
        Remove-Item -LiteralPath (Join-Path $notices 'LICENSES/Other.txt')
        & $layout -PackageDirectory $notices -Variant Lab | Out-Null
    }
}
finally
{
    Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host "Production packaging checks passed on PowerShell $($PSVersionTable.PSVersion). Nothing was built, signed or installed."
