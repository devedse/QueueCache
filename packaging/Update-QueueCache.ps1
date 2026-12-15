#Requires -Version 5.1
# Installs the newest published QueueCache build of a channel (stabilization R14):
#   Stable       releases from master: tag <version>, not a pre-release.
#   IncludeBeta  Stable plus beta builds: pre-releases from other branches, tag <version>-<branch>.
# Without -Channel an interactive run asks; a run nobody can answer (no interactive desktop,
# redirected input, -NonInteractive) uses Stable and never waits for input. It never installs an
# older version than the installed one; -Reinstall repeats the installed version when it is the
# newest of the channel. Exit 0: installed, nothing to install, or cancelled. Exit 1: failed.
[CmdletBinding()]
param([ValidateSet('Stable', 'IncludeBeta')][string]$Channel, [switch]$Reinstall)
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
# A four-part version written exactly as [version] writes it (no leading zeros, signs or spaces), or $null.
function ConvertTo-FourPartVersion($Text)
{
    $version = $null
    if ($Text -is [string] -and $Text -cmatch '^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+\z' -and [version]::TryParse($Text, [ref]$version) -and
        $version.ToString() -ceq $Text)
    {
        return $version
    }
    return $null
}
# The installable builds among GitHub release entries. Stable: published, not a pre-release, tag
# <version>. Beta: a published pre-release, tag <version>-<branch>. Anything else (a draft, a malformed
# tag, metadata of the wrong type, a pre-release flag that contradicts the tag) is skipped, never
# reinterpreted.
function ConvertTo-UpdateCandidate($Releases)
{
    foreach ($release in @($Releases))
    {
        if ($null -eq $release -or $release.draft -isnot [bool] -or $release.draft -or $release.prerelease -isnot [bool] -or
            $release.tag_name -isnot [string])
        {
            continue
        }
        $tag = [regex]::Match($release.tag_name, '^([0-9]+\.[0-9]+\.[0-9]+\.[0-9]+)(?:-([A-Za-z0-9._-]+))?\z')
        $version = if ($tag.Success) { ConvertTo-FourPartVersion $tag.Groups[1].Value }
        if (-not $version -or $tag.Groups[2].Success -ne $release.prerelease)
        {
            continue
        }
        $branch = if ($tag.Groups[2].Success) { $tag.Groups[2].Value }
        [pscustomobject]@{ Release = $release; Tag = $release.tag_name; Version = $version; Beta = $release.prerelease; Branch = $branch }
    }
}
# The channel's newest candidate, or nothing: Stable considers only stable builds, IncludeBeta also
# beta builds. Highest four-part version first; on a tie the stable build, then by tag.
function Select-UpdateCandidate($Candidates, [string]$Channel)
{
    if ($Channel -notin @('Stable', 'IncludeBeta'))
    {
        throw "Unknown update channel '$Channel'."
    }
    @($Candidates) | Where-Object { $null -ne $_ -and ($Channel -eq 'IncludeBeta' -or -not $_.Beta) } |
        Sort-Object @{ Expression = { $_.Version }; Descending = $true }, @{ Expression = { $_.Beta } }, @{ Expression = { $_.Tag } } |
        Select-Object -First 1
}
# Reads GitHub's release list (newest first, 100 a page) until a page holds a build of the channel or
# the list ends, at most five pages: a run of beta builds can fill the first page.
function Get-UpdateCandidates([string]$Channel)
{
    $headers = @{ 'User-Agent' = 'QueueCache-Updater'; Accept = 'application/vnd.github+json' }
    $candidates = @()
    for ($page = 1; $page -le 5; $page++)
    {
        $response = Invoke-RestMethod "https://api.github.com/repos/devedse/QueueCache/releases?per_page=100&page=$page" -Headers $headers
        # Windows PowerShell returns a JSON array as one object, PowerShell 7 enumerates it.
        $releases = @(foreach ($release in $response) { $release })
        $found = @(ConvertTo-UpdateCandidate $releases)
        $candidates += $found
        if (@(Select-UpdateCandidate $found $Channel).Count -or $releases.Count -lt 100)
        {
            break
        }
    }
    return $candidates
}
# The installed version from the uninstall entry setup writes (AppId in packaging/QueueCache.iss;
# DisplayVersion is its AppVersion), or $null when QueueCache is not installed or the entry is unreadable.
function Get-InstalledVersion
{
    $name = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{D664F471-5707-420A-ABAB-9EDD5217B771}_is1'
    foreach ($view in @([Microsoft.Win32.RegistryView]::Registry64, [Microsoft.Win32.RegistryView]::Registry32))
    {
        $hive = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, $view)
        try
        {
            $key = $hive.OpenSubKey($name)
            if ($key)
            {
                try
                {
                    return ConvertTo-FourPartVersion $key.GetValue('DisplayVersion')
                }
                finally
                {
                    $key.Dispose()
                }
            }
        }
        finally
        {
            $hive.Dispose()
        }
    }
    return $null
}
function Format-Candidate($Candidate)
{
    if ($Candidate.Beta)
    {
        return "QueueCache $($Candidate.Version) (beta build, tag $($Candidate.Tag))"
    }
    return "QueueCache $($Candidate.Version)"
}
# What to do with the channel's newest build: Install, Current (that version is installed) or Newer
# (a newer version is installed; never downgraded).
function Get-UpdateDecision($Selected, $Installed, [string]$Channel)
{
    $newest = if ($Channel -eq 'Stable') { 'the newest stable build' } else { 'the newest build, beta builds included' }
    if ($null -eq $Installed)
    {
        return [pscustomobject]@{ Action = 'Install'; Message = "No installed QueueCache version found. Installing $(Format-Candidate $Selected), $newest." }
    }
    if ($Selected.Version -gt $Installed)
    {
        return [pscustomobject]@{ Action = 'Install'; Message = "Updating QueueCache $Installed to $(Format-Candidate $Selected), $newest." }
    }
    if ($Selected.Version -eq $Installed)
    {
        return [pscustomobject]@{ Action = 'Current'; Message = "QueueCache $Installed is already $newest." }
    }
    if ($Channel -eq 'Stable')
    {
        return [pscustomobject]@{ Action = 'Newer'; Message = "The installed QueueCache $Installed is newer than $newest, $(Format-Candidate $Selected); it is probably a beta build. No newer stable build exists, and the updater never installs an older version, so nothing was changed. To look for a newer beta build, run the update again and choose Include beta builds (-Channel IncludeBeta)." }
    }
    return [pscustomobject]@{ Action = 'Newer'; Message = "The installed QueueCache $Installed is newer than every published build (the newest is $(Format-Candidate $Selected)). The updater never installs an older version, so nothing was changed." }
}
# False when nobody can answer: no interactive desktop (a service, a scheduled task, an SSH session),
# redirected input, or powershell.exe -NonInteractive.
function Test-InteractiveSession
{
    if (-not [Environment]::UserInteractive -or [Console]::IsInputRedirected)
    {
        return $false
    }
    return -not @([Environment]::GetCommandLineArgs() | Where-Object { $_ -match '^(-|--|/)noni' }).Count
}
# One console choice; returns the chosen index. Every question goes through here or Wait-UpdaterClose.
function Read-UpdaterChoice([string]$Caption, [string]$Message, [string[]]$Labels, [string[]]$Help, [int]$Default)
{
    $choices = [Management.Automation.Host.ChoiceDescription[]]@(for ($i = 0; $i -lt $Labels.Count; $i++)
        {
            New-Object Management.Automation.Host.ChoiceDescription $Labels[$i], $Help[$i]
        })
    return $Host.UI.PromptForChoice($Caption, $Message, $choices, $Default)
}
function Wait-UpdaterClose
{
    $null = Read-Host 'Press Enter to close'
}
# The quick choice before anything is downloaded: Stable, IncludeBeta, or $null to cancel.
function Read-UpdateChannel
{
    $choice = Read-UpdaterChoice 'Update QueueCache' "Which builds may the update install? Beta builds are newer test builds from development branches." `
        @('&Stable only', 'Include &beta builds', '&Cancel') `
        @('Recommended: the newest stable build.', 'The newest build, including beta builds.', 'Close without changing anything.') 0
    if ($choice -eq 0)
    {
        return 'Stable'
    }
    if ($choice -eq 1)
    {
        return 'IncludeBeta'
    }
    return $null
}
# The update. Returns when it installed, found nothing to install or was cancelled; throws on failure.
function Invoke-QueueCacheUpdate([string]$Channel, [switch]$Reinstall)
{
    # Ask only without -Channel and when someone can answer; otherwise never wait for input.
    $ask = -not $Channel -and (Test-InteractiveSession)
    if ($ask)
    {
        $Channel = Read-UpdateChannel
        if (-not $Channel)
        {
            Write-Host 'Update cancelled. Nothing was changed.'
            return
        }
    }
    elseif (-not $Channel)
    {
        $Channel = 'Stable'
        Write-Host 'No -Channel was given and this session cannot ask, so only stable builds are considered (-Channel IncludeBeta includes beta builds).'
    }
    $Channel = @('Stable', 'IncludeBeta') | Where-Object { $_ -eq $Channel }
    if (-not $Channel)
    {
        throw 'The channel must be Stable or IncludeBeta.'
    }
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $selected = Select-UpdateCandidate @(Get-UpdateCandidates $Channel) $Channel
    if (-not $selected)
    {
        if ($Channel -eq 'Stable')
        {
            throw 'No published stable QueueCache installer release found, so nothing was changed. Beta builds were not considered: choose Include beta builds (-Channel IncludeBeta) to include them.'
        }
        throw 'No published QueueCache installer release found.'
    }
    $decision = Get-UpdateDecision $selected (Get-InstalledVersion) $Channel
    Write-Host $decision.Message
    if ($decision.Action -eq 'Newer')
    {
        if ($ask)
        {
            Wait-UpdaterClose
        }
        return
    }
    if ($decision.Action -eq 'Current')
    {
        # The installed version again only on request, for example after its driver setup failed.
        if (-not $Reinstall -and (-not $ask -or (Read-UpdaterChoice 'Reinstall?' 'Reinstall only to repeat a setup that did not finish, for example after driver setup failed.' `
                        @('&Close', '&Reinstall') @('Close without changing anything.', "Download and run the installer of QueueCache $($selected.Version) again.") 0) -ne 1))
        {
            Write-Host 'Nothing was changed.'
            return
        }
        Write-Host "Reinstalling $(Format-Candidate $selected)."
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
    Write-Host "Downloading QueueCache $version$(if ($release.prerelease) { " (beta build $($release.tag_name))" })..."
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
try
{
    Invoke-QueueCacheUpdate -Channel $Channel -Reinstall:$Reinstall
}
catch
{
    Write-Error $_; exit 1
}
