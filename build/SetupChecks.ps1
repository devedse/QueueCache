# Stabilization R13. Dot-source (. "$PSScriptRoot/SetupChecks.ps1") for the checks packaging/Install-Driver.ps1
# makes of a package, taken from that script so that packaging, its tests and setup cannot disagree, and for
# Assert-SignedImage. Defines functions only; changes nothing.
$setupChecksErrors = $null
$setupChecksTokens = $null
$setupChecksAst = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path (Split-Path $PSScriptRoot -Parent) 'packaging/Install-Driver.ps1'), [ref]$setupChecksTokens, [ref]$setupChecksErrors)
if ($setupChecksErrors.Count)
{
    throw ($setupChecksErrors | Out-String)
}
$setupChecksDefinitions = @($setupChecksAst.FindAll({ param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in @(
                'Get-PlatformRefusal', 'Get-PackageSigning', 'Get-PackageDriverVersion', 'Get-DriverVersionInfo', 'Assert-PackageDrivers', 'Get-PeLayout',
                'New-DigestAlgorithm', 'Get-PeImageDigest', 'Get-SignatureFacts', 'Get-SignatureRefusal',
                'Assert-ProductionDrivers')
        }, $false))
if ($setupChecksDefinitions.Count -ne 11)
{
    throw "packaging/Install-Driver.ps1 must define each package check once; found $($setupChecksDefinitions.Count) of 11."
}
foreach ($setupChecksDefinition in $setupChecksDefinitions)
{
    . ([scriptblock]::Create($setupChecksDefinition.Extent.Text))
}

# A signed driver must be the submitted (unsigned) driver with an embedded signature added and nothing else
# changed: the same Authenticode digest, which leaves out only the checksum, the certificate table and its
# directory entry. SignTool first pads an image to a multiple of 8 bytes with zeros, which the digest of the
# signed image then includes. Version resource and symbols are unchanged with it (build/Test-DriverVariant.ps1,
# build/Test-DriverSymbols.ps1 check them separately).
function Assert-SignedImage([string]$Submitted, [string]$Signed)
{
    $original = [IO.File]::ReadAllBytes($Submitted)
    $image = [IO.File]::ReadAllBytes($Signed)
    if ((Get-PeLayout $original).CertificateSize)
    {
        throw "$Submitted is already signed; expected the unsigned submitted driver."
    }
    if (-not (Get-PeLayout $image).CertificateSize)
    {
        throw "$Signed has no embedded signature."
    }
    $digest = [BitConverter]::ToString((Get-PeImageDigest $image))
    $padded = $original
    if ($original.Length % 8)
    {
        $padded = [byte[]]::new($original.Length + 8 - $original.Length % 8)
        [Array]::Copy($original, $padded, $original.Length)
    }
    if ($digest -cne [BitConverter]::ToString((Get-PeImageDigest $original)) -and $digest -cne [BitConverter]::ToString((Get-PeImageDigest $padded)))
    {
        throw "$Signed is not $Submitted with a signature added: its code, data or headers differ."
    }
}

# Only for the unsigned CAB and Lab build checks. Look up an actual Inf2Cat
# member by its reference tag. This does not authenticate the catalog.
function Test-BuildCatalogMember([string]$Catalog, [string]$Path)
{
    if (-not ('QueueCacheBuildCatalog' -as [type]))
    {
        $name = [Reflection.AssemblyName]::new('QueueCacheBuildCatalog')
        $assembly = [Reflection.Emit.AssemblyBuilder]::DefineDynamicAssembly($name, 'Run')
        $type = $assembly.DefineDynamicModule($name.Name).DefineType($name.Name, 'Public, Abstract, Sealed')
        $declare = {
            param([string]$Function, [type]$Result, [type[]]$Parameters)
            $method = $type.DefinePInvokeMethod($Function, 'wintrust.dll', 'Public, Static, PinvokeImpl', 'Standard',
                $Result, $Parameters, 'Winapi', 'Unicode')
            $method.SetImplementationFlags('PreserveSig')
        }
        & $declare 'CryptCATOpen' ([IntPtr]) @([string], [uint32], [IntPtr], [uint32], [uint32])
        & $declare 'CryptCATGetMemberInfo' ([IntPtr]) @([IntPtr], [string])
        & $declare 'CryptCATClose' ([bool]) @([IntPtr])
        $null = $type.CreateType()
    }
    # CRYPTCAT_OPEN_EXISTING. Never create or register a catalog.
    $handle = [QueueCacheBuildCatalog]::CryptCATOpen($Catalog, 4, [IntPtr]::Zero, 0, 0)
    if ($handle -eq [IntPtr]::new(-1) -or $handle -eq [IntPtr]::Zero) { return $false }
    try
    {
        foreach ($algorithm in 'SHA256', 'SHA1')
        {
            if ($Path -like '*.sys')
            {
                $tag = [BitConverter]::ToString((Get-PeImageDigest ([IO.File]::ReadAllBytes($Path)) $algorithm)).Replace('-', '')
            }
            else
            {
                $tag = (Get-FileHash -LiteralPath $Path -Algorithm $algorithm).Hash
            }
            if ([QueueCacheBuildCatalog]::CryptCATGetMemberInfo($handle, $tag) -ne [IntPtr]::Zero) { return $true }
        }
        return $false
    }
    finally
    {
        $null = [QueueCacheBuildCatalog]::CryptCATClose($handle)
    }
}
