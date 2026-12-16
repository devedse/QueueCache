#Requires -Version 5.1
# Installs the newest published QueueCache build of a channel (stabilization R14a):
#   Stable       releases from master: tag <version>, not a pre-release.
#   IncludeBeta  Stable plus beta builds: pre-releases from other branches, tag <version>-<branch>.
# Without -Channel an interactive run asks; a run nobody can answer (no interactive desktop,
# redirected console, -NonInteractive) defaults to Stable and exits 1 if setup is needed.
# Only interactive sessions can launch setup, even with -Channel or -Reinstall. Never installs an
# older version than the installed one; -Reinstall repeats the installed version when it is the
# newest of the channel. Exit 0: installed, nothing to install, or cancelled. Exit 1: failed.
[CmdletBinding()]
param([ValidateSet('Stable', 'IncludeBeta')][string]$Channel, [switch]$Reinstall, [switch]$NonInteractive)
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
        return "Driver setup failed (installer code 101). Setup stopped before activation or verified the previous driver registration after rollback. See $logs, fix the error and run the update again; do not enable caching until it succeeds."
    }
    if ($ExitCode -eq 105)
    {
        return "Driver setup could not verify rollback (installer code 105). Do not restart. Check $logs and the saved registration before using Recover-Registration.ps1 from the QueueCache setup folder in Safe Mode or offline."
    }
    if ($ExitCode -eq 109)
    {
        return "Driver setup could not start or ended unexpectedly (installer code 109), so the driver registration may have changed. Do not restart until you have checked the registration. Look for setup logs in $logs."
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
# Publication order is not version order. Stop on a short page with no next link.
function Get-UpdateCandidate([string]$Channel)
{
    $headers = @{ 'User-Agent' = 'QueueCache-Updater'; Accept = 'application/vnd.github+json' }
    # Newer PowerShell separates connection and response timeouts. Keep 5.1 compatibility.
    $timeouts = @{ TimeoutSec = 30 }
    if ((Get-Command Invoke-WebRequest).Parameters.ContainsKey('OperationTimeoutSeconds'))
    {
        $timeouts.OperationTimeoutSeconds = 30
    }
    $maxPages = 20
    $best = $null
    for ($page = 1; $page -le $maxPages; $page++)
    {
        $url = "https://api.github.com/repos/devedse/QueueCache/releases?per_page=100&page=$page"
        $result = Invoke-WebRequest $url -Headers $headers -UseBasicParsing @timeouts
        $content = $result.Content
        if ($content -is [byte[]])
        {
            $content = [Text.Encoding]::UTF8.GetString($content)
        }
        if ($content -isnot [string] -or $content -notmatch '^\s*\[')
        {
            throw "Invalid release list on page $page."
        }
        # Flatten both Windows PowerShell's array result and PowerShell 7's enumerated output.
        $response = ConvertFrom-Json -InputObject $content
        $releases = @(foreach ($release in $response) { $release })
        $best = Select-UpdateCandidate (@($best) + @(ConvertTo-UpdateCandidate $releases)) $Channel
        # Treat Link as a continuation hint only. Never request a URL from a response header.
        $links = $result.Headers['Link'] -join ','
        $hasNext = $links -match ';\s*rel\s*=\s*("next"|next)\s*([,;]|$)'
        if ($releases.Count -lt 100 -and -not $hasNext)
        {
            return $best
        }
    }
    throw "Release list incomplete after $maxPages pages. Cannot safely select the newest build."
}
# Keep a missing key distinct from an existing key with no DisplayVersion.
function Get-UninstallEntry($view)
{
    $name = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{D664F471-5707-420A-ABAB-9EDD5217B771}_is1'
    $hive = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, $view)
    try
    {
        $key = $hive.OpenSubKey($name)
        if ($key)
        {
            try
            {
                return [pscustomobject]@{ DisplayVersion = $key.GetValue('DisplayVersion') }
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
function Get-InstalledVersion
{
    $installed = $null
    foreach ($view in @([Microsoft.Win32.RegistryView]::Registry64, [Microsoft.Win32.RegistryView]::Registry32))
    {
        $entry = Get-UninstallEntry $view
        if ($null -ne $entry)
        {
            $version = ConvertTo-FourPartVersion $entry.DisplayVersion
            if ($null -eq $version -or ($null -ne $installed -and $installed -ne $version))
            {
                throw 'Cannot determine the installed QueueCache version. Check the uninstall entries for missing, invalid or conflicting DisplayVersion values.'
            }
            $installed = $version
        }
    }
    return $installed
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
# redirected input or output, or powershell.exe -NonInteractive.
function Test-InteractiveSession
{
    if (-not [Environment]::UserInteractive -or [Console]::IsInputRedirected -or [Console]::IsOutputRedirected)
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
function Invoke-QueueCacheUpdate([string]$Channel, [switch]$Reinstall, [switch]$NonInteractive)
{
    # Choosing a channel never overrides an unattended session.
    $interactive = -not $NonInteractive -and (Test-InteractiveSession)
    $ask = -not $Channel -and $interactive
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
    $selected = Get-UpdateCandidate $Channel
    if (-not $selected)
    {
        if ($Channel -eq 'Stable')
        {
            throw 'No published stable QueueCache installer release found, so nothing was changed. Beta builds were not considered: choose Include beta builds (-Channel IncludeBeta) to include them.'
        }
        throw 'No published QueueCache installer release found.'
    }
    $decision = Get-UpdateDecision $selected (Get-InstalledVersion) $Channel
    if (-not $interactive -and ($decision.Action -eq 'Install' -or ($decision.Action -eq 'Current' -and $Reinstall)))
    {
        throw "Installing $(Format-Candidate $selected) requires an interactive session. Run Update QueueCache interactively with -Channel $Channel. Nothing was downloaded or changed."
    }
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
    $installer = Join-Path $folder $asset.name
    New-Item -ItemType Directory -Path $folder | Out-Null
    try
    {
        Write-Host "Downloading QueueCache $version$(if ($release.prerelease) { " (beta build $($release.tag_name))" })..."
        $ProgressPreference = 'SilentlyContinue'
        Invoke-WebRequest $expectedUrl -OutFile $installer -UseBasicParsing -TimeoutSec 300
        if ((Get-FileHash -LiteralPath $installer).Hash -ine $asset.digest.Substring(7))
        {
            throw 'Checksum mismatch. Installer will not run.'
        }
        Start-QueueCacheInstaller $installer
        Write-Host 'Installer finished.'
    }
    finally
    {
        # Delete only our own download. Keep any setup or download error if cleanup also fails.
        try
        {
            [IO.File]::Delete($installer)
            [IO.Directory]::Delete($folder)
        }
        catch
        {
            Write-Warning "Could not clean up $folder. $($_.Exception.Message)"
        }
    }
}
function Start-QueueCacheInstaller([string]$installer)
{
    Write-Host 'Checksum verified. Opening installer; approve the Windows elevation prompt. Driver is test-signed.'
    # Deliberately interactive: the installer, not this helper, owns reboot choice.
    $process = Start-Process -FilePath $installer -Verb RunAs -PassThru -Wait
    $failure = Get-InstallerFailure $process.ExitCode
    if ($failure)
    {
        throw $failure
    }
}
try
{
    Invoke-QueueCacheUpdate -Channel $Channel -Reinstall:$Reinstall -NonInteractive:$NonInteractive
}
catch
{
    Write-Error $_; exit 1
}
