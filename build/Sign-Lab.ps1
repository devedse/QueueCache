#Requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$UnsignedPackageDirectory, [switch]$AllowWriteCache)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = (Resolve-Path -LiteralPath $UnsignedPackageDirectory).Path
# Lab signing takes Lab drivers only (stabilization R12): build-info.json and both drivers' version resources.
& "$PSScriptRoot/Test-PackageLayout.ps1" -PackageDirectory $source -Variant Lab
$metadata = Get-Content "$source/build-info.json" -Raw | ConvertFrom-Json
if ((-not $metadata.labPassThrough -and -not ($metadata.labWriteCache -and $AllowWriteCache)) -or $metadata.driverSigned -or
    $metadata.signing -cne 'unsigned' -or $metadata.configuration -ne 'Release')
{
    throw 'Only unsigned Release lab packages may be signed; write-cache builds require explicit -AllowWriteCache.'
}
if ((Test-Path "$source/driver/qcache.sys") -or -not (Test-Path "$source/driver/qcachelab.sys"))
{
    throw 'Unexpected driver contents.'
}
$stage = Join-Path $root "artifacts/lab/QueueCache-$($metadata.version)-test-signed-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $stage -Force | Out-Null
Copy-Item "$source/*" $stage -Recurse
# Private key remains non-exportable in this user's Windows certificate store.
# Never generate production trust or place a PFX in a package/repository.
$cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=QueueCache disposable lab $([guid]::NewGuid().ToString('N'))" `
    -CertStoreLocation Cert:\CurrentUser\My -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 `
    -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddMonths(6)
Export-Certificate -Cert $cert -FilePath "$stage/QueueCacheLab.cer" | Out-Null
$signtool = "$root/.packages/Microsoft.Windows.SDK.CPP.10.0.28000.3231/c/bin/10.0.28000.0/x64/signtool.exe"
& $signtool sign /fd SHA256 /s My /sha1 $cert.Thumbprint "$stage/driver/qcachelab.sys"
if ($LASTEXITCODE)
{
    throw "SignTool failed: $LASTEXITCODE"
}
$sig = Get-AuthenticodeSignature "$stage/driver/qcachelab.sys"
if (-not $sig.SignerCertificate -or $sig.SignerCertificate.Thumbprint -ne $cert.Thumbprint -or $sig.Status -eq 'HashMismatch')
{
    throw 'Signed binary verification failed.'
}
& $signtool sign /fd SHA256 /s My /sha1 $cert.Thumbprint "$stage/ramdisk/qcramdisk.sys"
if ($LASTEXITCODE) { throw "RAM provider signing failed: $LASTEXITCODE" }
$inf2cat = "$root/.packages/Microsoft.Windows.WDK.x64.10.0.28000.3231/c/bin/10.0.28000.0/x86/Inf2Cat.exe"
& $inf2cat "/driver:$stage/ramdisk" "/os:10_RS3_X64,10_GE_X64,10_25H2_X64"
if ($LASTEXITCODE) { throw "RAM provider catalog generation failed: $LASTEXITCODE" }
& $signtool sign /fd SHA256 /s My /sha1 $cert.Thumbprint "$stage/ramdisk/qcramdisk.cat"
if ($LASTEXITCODE) { throw "RAM provider catalog signing failed: $LASTEXITCODE" }
# Stabilization R3/R3a: the Lab power device (`verify --suite device-power`), signed and catalogued like the RAM provider.
if (-not (Test-Path -LiteralPath "$stage/powerlab/qcpowerlab.sys") -or -not (Test-Path -LiteralPath "$stage/powerlab/qcpowerlab.inf"))
{
    throw 'A Lab package must hold the Lab power device (powerlab/qcpowerlab.sys and .inf).'
}
$powerLab = $true
if ($powerLab)
{
    & $signtool sign /fd SHA256 /s My /sha1 $cert.Thumbprint "$stage/powerlab/qcpowerlab.sys"
    if ($LASTEXITCODE) { throw "Lab power device signing failed: $LASTEXITCODE" }
    & $inf2cat "/driver:$stage/powerlab" "/os:10_GE_X64,10_25H2_X64"
    if ($LASTEXITCODE) { throw "Lab power device catalog generation failed: $LASTEXITCODE" }
    & $signtool sign /fd SHA256 /s My /sha1 $cert.Thumbprint "$stage/powerlab/qcpowerlab.cat"
    if ($LASTEXITCODE) { throw "Lab power device catalog signing failed: $LASTEXITCODE" }
}
# Check image identity and Inf2Cat membership only. The lab signer is untrusted.
. "$PSScriptRoot/SetupChecks.ps1"
foreach ($driver in @('driver/qcachelab.sys', 'ramdisk/qcramdisk.sys') + @(if ($powerLab) { 'powerlab/qcpowerlab.sys' }))
{
    Assert-SignedImage -Submitted "$source/$driver" -Signed "$stage/$driver"
}
$catalog = "$stage/ramdisk/qcramdisk.cat"
if (-not (Test-BuildCatalogMember $catalog "$stage/ramdisk/qcramdisk.sys") -or -not (Test-BuildCatalogMember $catalog "$stage/ramdisk/qcramdisk.inf"))
{
    throw 'The RAM provider catalog does not list its signed driver and INF.'
}
if ($powerLab -and (-not (Test-BuildCatalogMember "$stage/powerlab/qcpowerlab.cat" "$stage/powerlab/qcpowerlab.sys") -or
        -not (Test-BuildCatalogMember "$stage/powerlab/qcpowerlab.cat" "$stage/powerlab/qcpowerlab.inf")))
{
    throw 'The Lab power device catalog does not list its signed driver and INF.'
}
$metadata.driverSigned = $true
$metadata.signing = 'lab'
$metadata | Add-Member -NotePropertyName testCertificateThumbprint -NotePropertyValue $cert.Thumbprint
$metadata | Add-Member -NotePropertyName signingPurpose -NotePropertyValue 'Disposable lab only; not production-trusted'
$metadata | ConvertTo-Json | Set-Content "$stage/build-info.json" -Encoding utf8
Get-ChildItem $stage -File -Recurse | Where-Object Name -ne SHA256SUMS.txt | Sort-Object FullName | ForEach-Object {
    '{0}  {1}' -f (Get-FileHash $_.FullName).Hash, [IO.Path]::GetRelativePath($stage, $_.FullName)
} | Set-Content "$stage/SHA256SUMS.txt" -Encoding utf8
Compress-Archive -Path "$stage/*" -DestinationPath "$stage.zip"
Write-Host "Signed lab package: $stage.zip"
Write-Host "Public certificate thumbprint: $($cert.Thumbprint). No trust stores changed; private key stays in CurrentUser/My."
