#Requires -Version 5.1
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
# Explains why the installer failed, or returns nothing when it succeeded. Inno Setup's own codes 1-8
# mean Setup stopped; 101, 105 and 109 mean driver setup failed (packaging/QueueCache.iss).
function Get-InstallerFailure($ExitCode)
{
    if ($ExitCode -isnot [int])
    {
        return 'The installer did not report an exit code. Do not restart before checking its message and the setup logs.'
    }
    if ($ExitCode -in @(0, 3010))
    {
        return $null
    }
    $logs = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'QueueCache\Logs'
    if ($ExitCode -eq 101)
    {
        return "Driver setup failed (installer code 101). The previous driver registration was kept or restored, so a restart loads the same storage filter as before. See $logs, fix the error and run the update again; do not enable caching until it succeeds."
    }
    if ($ExitCode -eq 105)
    {
        return "Driver setup failed and could not restore the previous driver registration (installer code 105). Do not restart: see $logs, then run the update again or run Recover-Registration.ps1 from the QueueCache setup folder with the backup the log names."
    }
    if ($ExitCode -eq 109)
    {
        return "Driver setup could not start or ended unexpectedly (installer code 109), so the driver registration may have changed. Do not restart before checking the installer's message and $logs."
    }
    return "Installer exited with code $ExitCode."
}
try
{
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $headers = @{ 'User-Agent' = 'QueueCache-Updater'; Accept = 'application/vnd.github+json' }
    # Releases (master, tag <version>) and pre-releases (other branches, tag <version>-<branch>)
    # share one build counter: install whichever has the highest version. /latest would skip
    # pre-releases, so list the recent ones (newest first) instead.
    $releases = Invoke-RestMethod 'https://api.github.com/repos/devedse/QueueCache/releases?per_page=100' -Headers $headers
    $candidates = foreach ($candidate in $releases)
    {
        if (-not $candidate.draft -and $candidate.tag_name -match '^(\d+\.\d+\.\d+\.\d+)(-[A-Za-z0-9._-]+)?$')
        {
            [pscustomobject]@{ Release = $candidate; Version = [version]$Matches[1] }
        }
    }
    # Same version twice should not happen; if it does, prefer the full release.
    $selected = $candidates | Sort-Object @{ Expression = { $_.Version }; Descending = $true }, @{ Expression = { [bool]$_.Release.prerelease } } |
        Select-Object -First 1
    if (-not $selected)
    {
        throw 'No published QueueCache installer release found.'
    }
    $release = $selected.Release
    $version = $selected.Version.ToString()
    $assets = @($release.assets | Where-Object { $_.name -eq "QueueCache-$version-setup.exe" })
    if ($assets.Count -ne 1)
    {
        throw 'Release does not contain exactly one supported installer.'
    }
    $asset = $assets[0]
    $expectedUrl = "https://github.com/devedse/QueueCache/releases/download/$($release.tag_name)/$($asset.name)"
    if ($asset.browser_download_url -cne $expectedUrl -or $asset.digest -notmatch '^sha256:[0-9a-fA-F]{64}$')
    {
        throw 'Invalid installer URL or missing SHA-256 digest.'
    }
    $folder = Join-Path ([IO.Path]::GetTempPath()) ('QueueCache-Update-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $folder | Out-Null
    $installer = Join-Path $folder $asset.name
    Write-Host "Downloading QueueCache $version$(if ($release.prerelease) { " (pre-release $($release.tag_name))" })..."
    $ProgressPreference = 'SilentlyContinue'
    Invoke-WebRequest $expectedUrl -OutFile $installer -UseBasicParsing
    if ((Get-FileHash -LiteralPath $installer).Hash -ine $asset.digest.Substring(7))
    {
        throw 'Checksum mismatch. Installer will not run.'
    }
    Write-Host 'Checksum verified. Opening installer; approve the Windows elevation prompt. Driver is test-signed.'
    # Deliberately interactive: the installer, not this helper, owns reboot choice.
    $process = Start-Process -FilePath $installer -Verb RunAs -PassThru -Wait
    $failure = Get-InstallerFailure $process.ExitCode
    if ($failure)
    {
        throw $failure
    }
    Write-Host "Installer finished. Download retained at $installer"
}
catch
{
    Write-Error $_; exit 1
}
