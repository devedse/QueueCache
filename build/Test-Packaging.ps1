#Requires -Version 7
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$build = Get-Content "$root/build/Build.ps1" -Raw
$sign = Get-Content "$root/build/Sign-Lab.ps1" -Raw
if ($build -match "'publish', 'tests/" -or $sign -match 'Copy-Item.*root/lab')
{
    throw 'Do not publish standalone test applications or historical lab scripts.'
}
foreach ($project in @('LabTests', 'WriteTests', 'FileTests'))
{
    if (Test-Path "$root/tests/QueueCache.$project/QueueCache.$project.csproj")
    {
        throw "Standalone test executable project remains: $project"
    }
}
foreach ($name in @('Registration.ps1', 'Install-Driver.ps1', 'Recover-Registration.ps1', 'Update-QueueCache.ps1'))
{
    $path = Join-Path $root "packaging/$name"
    $tokens = $null; $parseErrors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$parseErrors)
    if ($parseErrors.Count)
    {
        throw ($parseErrors | Out-String)
    }
}
$recovery = Get-Content "$root/packaging/Recover-Registration.ps1" -Raw
if ($recovery -match 'qcache\.exe' -or $recovery -notmatch 'OfflineSystemHive' -or $recovery -notmatch 'ConfirmRestore')
{
    throw 'Registration recovery must be backup-driven, guarded and independent of the CLI.'
}
$installer = Get-Content "$root/packaging/Install-Driver.ps1" -Raw
if ($installer -match '\bRead-Host\b|SnapshotConfirmed|AllowFormattedDisk')
{
    throw 'Product installation must not prompt for a disk or lab confirmations.'
}
$setup = Get-Content "$root/packaging/QueueCache.iss" -Raw
# Trusting the per-build test certificate is opt-in, for unattended installs only.
$trust = [regex]::Match($installer, '(?s)if \(\$TrustTestCertificate\)\s*\{(.*?)\}').Groups[1].Value
if ($installer -notmatch '\[switch\]\$TrustTestCertificate' -or ([regex]::Matches($installer, 'Import-Certificate')).Count -ne ([regex]::Matches($trust, 'Import-Certificate')).Count -or
    $setup -notmatch "'/TRUSTTESTCERTIFICATE'")
{
    throw 'Setup may trust the test certificate only when /TRUSTTESTCERTIFICATE asks for it.'
}
if ($setup -match '\bSW_SHOW\b' -or $setup -notmatch '\{commondesktop\}\\QueueCache')
{
    throw 'Installer must hide its helper and create the UI desktop shortcut.'
}
if ($setup -notmatch 'SetupIconFile=\.\.\\assets\\branding\\queuecache\.ico')
{
    throw 'Installer must use the QueueCache icon.'
}
$icon = [IO.BinaryReader]::new([IO.File]::OpenRead("$root/assets/branding/queuecache.ico"))
try
{
    if ($icon.ReadUInt16() -ne 0 -or $icon.ReadUInt16() -ne 1 -or $icon.ReadUInt16() -ne 7)
    {
        throw 'Expected a seven-frame Windows icon.'
    }
    foreach ($size in @(16, 24, 32, 48, 64, 128, 256))
    {
        $expected = if ($size -eq 256)
        {
            0
        }
        else
        {
            $size
        }
        if ($icon.ReadByte() -ne $expected -or $icon.ReadByte() -ne $expected)
        {
            throw "Missing icon size: $size"
        }
        $null = $icon.ReadBytes(6)
        $length = $icon.ReadUInt32(); $offset = $icon.ReadUInt32()
        if ($length -eq 0 -or $offset -lt 118 -or $offset + $length -gt $icon.BaseStream.Length)
        {
            throw 'Invalid icon frame bounds.'
        }
    }
}
finally
{
    $icon.Dispose()
}
& "$env:windir/System32/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/Test-Registration.ps1"
if ($LASTEXITCODE)
{
    throw 'Windows PowerShell 5.1 registration rollback regression failed.'
}
& "$PSScriptRoot/Test-Registration.ps1"
& "$env:windir/System32/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/Test-RegistryFilters.ps1"
if ($LASTEXITCODE)
{
    throw 'Windows PowerShell 5.1 registry verification regression failed.'
}
& "$PSScriptRoot/Test-RegistryFilters.ps1"
& "$env:windir/System32/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/Test-SetupNative.ps1"
if ($LASTEXITCODE)
{
    throw 'Windows PowerShell 5.1 setup native-call regression failed.'
}
& "$PSScriptRoot/Test-SetupNative.ps1"
& "$env:windir/System32/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/Test-SetupOutcome.ps1"
if ($LASTEXITCODE)
{
    throw 'Windows PowerShell 5.1 setup failure contract failed.'
}
& "$PSScriptRoot/Test-SetupOutcome.ps1"
# Update channels (stabilization R14): in Windows PowerShell 5.1, which the wrapper runs the updater in, and 7.
& "$env:windir/System32/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/Test-Updater.ps1"
if ($LASTEXITCODE)
{
    throw 'Windows PowerShell 5.1 updater channel checks failed.'
}
& "$PSScriptRoot/Test-Updater.ps1"
# Lab and Distribution variants (stabilization R12); build scripts need PowerShell 7, so no 5.1 run.
& "$PSScriptRoot/Test-BuildVariant.ps1"
# Platform scope, setup's production trust path and production packaging (stabilization R13). Setup's checks run
# in Windows PowerShell 5.1 as setup runs them; the assembly's checks need PowerShell 7.
$controller = Get-ChildItem "$root/artifacts/packages/*/controller/qcache.exe" -File |
    Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1 -ExpandProperty FullName
if (-not $controller) { throw 'Build the controller before testing Windows signature verification.' }
& "$env:windir/System32/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/Test-ProductionPackage.ps1" -Controller $controller
if ($LASTEXITCODE)
{
    throw 'Windows PowerShell 5.1 production packaging checks failed.'
}
& "$PSScriptRoot/Test-ProductionPackage.ps1" -Controller $controller
Write-Host 'Packaging syntax/contract checks passed. No installer or updater executed.'
