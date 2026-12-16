#Requires -Version 5.1
# Installs the newest published QueueCache build of a channel (stabilization R14a):
#   Stable  Microsoft-signed releases of master: tag <version>, not a pre-release, with the
#           production build record QueueCache-<version>-x64-production.json.
#   Beta    Stable plus test-signed builds of master: pre-releases tagged <version>-beta, and the
#           older master releases tagged <version> that have no production build record.
#   Alpha   Beta plus test-signed builds of other branches: every other pre-release, tagged
#           <version>-alpha-<branch> or, before the channels, <version>-<branch>.
# IncludeBeta, the old name for every pre-release, still works and means Alpha. Setup refuses
# test-signed drivers unless Windows test signing is active, so without it only stable builds are
# considered and the run does not ask. Without -Channel an interactive run asks; a run nobody can
# answer (no interactive desktop, redirected console, -NonInteractive) defaults to Stable and exits 1
# if setup is needed. Only interactive sessions can launch setup, even with -Channel or -Reinstall.
# Never installs an older version than the installed one; -Reinstall repeats the installed version
# when it is the newest of the channel. Exit 0: installed, nothing to install, or cancelled. Exit 1:
# failed.
[CmdletBinding()]
param([ValidateSet('Stable', 'Beta', 'Alpha', 'IncludeBeta')][string]$Channel, [switch]$Reinstall, [switch]$NonInteractive)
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
# The installable builds among GitHub release entries, by Kind:
#   Stable  published, not a pre-release, tag <version>, and an asset named exactly
#           QueueCache-<version>-x64-production.json: only production builds publish that record.
#   Beta    published, not a pre-release, tag <version> without that record (test-signed master
#           releases from before the channels), or a published pre-release tagged <version>-beta.
#   Alpha   a published pre-release with any other suffix.
# Assets that are missing or not a list count as no record. Anything else (a draft, a malformed tag,
# metadata of the wrong type, a pre-release flag that contradicts the tag) is skipped, never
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
        $suffix = if ($tag.Groups[2].Success) { $tag.Groups[2].Value }
        if ($release.prerelease)
        {
            $kind = if ($suffix -ceq 'beta') { 'Beta' } else { 'Alpha' }
        }
        else
        {
            $record = "QueueCache-$version-x64-production.json"
            $kind = 'Beta'
            if ($release.assets -is [array] -and @($release.assets | Where-Object { $null -ne $_ -and $_.name -is [string] -and $_.name -ceq $record }).Count)
            {
                $kind = 'Stable'
            }
        }
        [pscustomobject]@{ Release = $release; Tag = $release.tag_name; Version = $version; Kind = $kind; Suffix = $suffix }
    }
}
# The channel's newest candidate, or nothing: Stable considers only stable builds, Beta also beta
# builds, Alpha every kind. Highest four-part version first; on a tie Stable, then Beta, then Alpha,
# then by tag compared ordinally, so the result never depends on the order of the list.
function Select-UpdateCandidate($Candidates, [string]$Channel)
{
    # A channel includes every kind up to its own rank.
    $rank = @{ Stable = 0; Beta = 1; Alpha = 2 }
    if (-not $Channel -or -not $rank.ContainsKey($Channel))
    {
        throw "Unknown update channel '$Channel'."
    }
    $best = $null
    foreach ($candidate in @($Candidates))
    {
        if ($null -eq $candidate -or $candidate.Kind -isnot [string] -or -not $rank.ContainsKey($candidate.Kind) -or
            $rank[$candidate.Kind] -gt $rank[$Channel])
        {
            continue
        }
        if ($null -eq $best -or $candidate.Version -gt $best.Version -or ($candidate.Version -eq $best.Version -and
                ($rank[$candidate.Kind] -lt $rank[$best.Kind] -or ($rank[$candidate.Kind] -eq $rank[$best.Kind] -and
                    [string]::CompareOrdinal($candidate.Tag, $best.Tag) -lt 0))))
        {
            $best = $candidate
        }
    }
    return $best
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
                return [pscustomobject]@{ DisplayVersion = $key.GetValue('DisplayVersion'); InstallLocation = $key.GetValue('InstallLocation') }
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
# How the installed build is signed, from the build-info.json in its installation folder: production, lab,
# or $null when that cannot be read. Asked only when a Stable release has the installed version: a beta
# build and the Stable release made from the same CI run share it, and the signed one should still replace
# the test-signed one.
function Get-InstalledSigning
{
    $folder = $null
    foreach ($view in @([Microsoft.Win32.RegistryView]::Registry64, [Microsoft.Win32.RegistryView]::Registry32))
    {
        $entry = Get-UninstallEntry $view
        if ($null -ne $entry -and $entry.InstallLocation -is [string] -and $entry.InstallLocation)
        {
            $folder = $entry.InstallLocation
            break
        }
    }
    if (-not $folder)
    {
        return $null
    }
    try
    {
        $info = Get-Content -LiteralPath (Join-Path $folder 'build-info.json') -Raw | ConvertFrom-Json
    }
    catch
    {
        return $null
    }
    if ($null -ne $info -and $info.signing -is [string] -and ($info.signing -ceq 'production' -or $info.signing -ceq 'lab'))
    {
        return $info.signing
    }
    return $null
}
function Format-Candidate($Candidate)
{
    if ($Candidate.Kind -cne 'Stable')
    {
        return "QueueCache $($Candidate.Version) ($($Candidate.Kind.ToLowerInvariant()) build, tag $($Candidate.Tag))"
    }
    return "QueueCache $($Candidate.Version)"
}
# What to do with the channel's newest build: Install, Current (that version is installed) or Newer
# (a newer version is installed; never downgraded). A Stable release of the installed version replaces it
# when the installed build is known to be test-signed (InstalledSigning lab).
function Get-UpdateDecision($Selected, $Installed, [string]$Channel, [string]$InstalledSigning)
{
    $newest = 'the newest build, beta and alpha builds included'
    if ($Channel -eq 'Stable')
    {
        $newest = 'the newest stable build'
    }
    elseif ($Channel -eq 'Beta')
    {
        $newest = 'the newest build, beta builds included'
    }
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
        if ($Selected.Kind -ceq 'Stable' -and $InstalledSigning -ceq 'lab')
        {
            return [pscustomobject]@{ Action = 'Install'; Message = "QueueCache $Installed is installed as a test-signed build. Installing $(Format-Candidate $Selected), the Microsoft-signed build of the same version." }
        }
        return [pscustomobject]@{ Action = 'Current'; Message = "QueueCache $Installed is already $newest." }
    }
    if ($Channel -eq 'Stable')
    {
        return [pscustomobject]@{ Action = 'Newer'; Message = "The installed QueueCache $Installed is newer than $newest, $(Format-Candidate $Selected); it is probably a beta or alpha build. No newer stable build exists, and the updater never installs an older version, so nothing was changed. To look for a newer beta or alpha build, run the update again and choose Also beta builds (-Channel Beta) or Also alpha builds (-Channel Alpha); they are test-signed and need Windows test mode." }
    }
    if ($Channel -eq 'Beta')
    {
        return [pscustomobject]@{ Action = 'Newer'; Message = "The installed QueueCache $Installed is newer than every published stable and beta build (the newest is $(Format-Candidate $Selected)); it is probably an alpha build. The updater never installs an older version, so nothing was changed. To look for a newer alpha build, run the update again and choose Also alpha builds (-Channel Alpha)." }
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
# Whether Windows enforces test signing now, which setup requires for test-signed drivers: active
# Code Integrity, as Install-Driver.ps1 checks it, not a pending boot setting
# (SYSTEM_CODEINTEGRITY_INFORMATION: Length, then options; 2 = test signing). The call is declared
# only when this function runs, so loading the updater's functions changes nothing. Reflection.Emit, as
# in Install-Driver.ps1: Add-Type compiles C# with csc.exe through temporary files, which failed on one PC.
function Test-TestSigningActive
{
    $name = New-Object Reflection.AssemblyName 'QueueCacheUpdaterNative'
    $module = [Reflection.Emit.AssemblyBuilder]::DefineDynamicAssembly($name, [Reflection.Emit.AssemblyBuilderAccess]::Run).DefineDynamicModule($name.Name)
    $type = $module.DefineType('QueueCacheUpdaterNative', 'Public, Abstract, Sealed')
    $method = $type.DefineMethod('NtQuerySystemInformation', 'Public, Static, PinvokeImpl', [int], [Type[]]@([int], [IntPtr], [uint32], [IntPtr]))
    $dllImport = [Runtime.InteropServices.DllImportAttribute].GetConstructor([Type[]]@([string]))
    $method.SetCustomAttribute((New-Object Reflection.Emit.CustomAttributeBuilder($dllImport, [object[]]@('ntdll.dll'))))
    $native = $type.CreateType()
    $info = [Runtime.InteropServices.Marshal]::AllocHGlobal(8)
    try
    {
        [Runtime.InteropServices.Marshal]::WriteInt32($info, 0, 8)
        [Runtime.InteropServices.Marshal]::WriteInt32($info, 4, 0)
        $status = $native::NtQuerySystemInformation(103, $info, 8, [IntPtr]::Zero)
        if ($status -lt 0)
        {
            throw "Cannot query whether Windows test signing is active: $status"
        }
        return ([Runtime.InteropServices.Marshal]::ReadInt32($info, 4) -band 2) -ne 0
    }
    finally
    {
        [Runtime.InteropServices.Marshal]::FreeHGlobal($info)
    }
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
# The quick choice before anything is downloaded: Stable, Beta, Alpha, or $null to cancel. Asked only
# while test signing is active; without it Stable is the only possible answer.
function Read-UpdateChannel
{
    $choice = Read-UpdaterChoice 'Update QueueCache' "Which builds may the update install? Stable releases are signed by Microsoft, beta builds are test-signed builds of master, and alpha builds are test-signed builds of development branches." `
        @('&Stable', 'Also &beta builds', 'Also &alpha builds', '&Cancel') `
        @('Recommended: Microsoft-signed releases.', 'Test-signed builds of master.', 'Test-signed builds of development branches.', 'Close without changing anything.') 0
    if ($choice -eq 0)
    {
        return 'Stable'
    }
    if ($choice -eq 1)
    {
        return 'Beta'
    }
    if ($choice -eq 2)
    {
        return 'Alpha'
    }
    return $null
}
# The update. Returns when it installed, found nothing to install or was cancelled; throws on failure.
function Invoke-QueueCacheUpdate([string]$Channel, [switch]$Reinstall, [switch]$NonInteractive)
{
    # Choosing a channel never overrides an unattended session.
    $interactive = -not $NonInteractive -and (Test-InteractiveSession)
    # A person runs this and sees the result: ask what is still open, and keep the result on screen.
    $ask = -not $Channel -and $interactive
    $testSigningOff = 'Beta and alpha builds are test-signed and need Windows test mode, which is off, so only stable builds are considered.'
    if ($Channel)
    {
        # Any case. IncludeBeta is the old name for every pre-release, which Alpha now includes.
        $Channel = @('Stable', 'Beta', 'Alpha', 'IncludeBeta') | Where-Object { $_ -eq $Channel }
        if (-not $Channel)
        {
            throw 'The channel must be Stable, Beta or Alpha.'
        }
        if ($Channel -eq 'IncludeBeta')
        {
            $Channel = 'Alpha'
        }
        # Setup would refuse a test-signed driver, so do not select one.
        if ($Channel -ne 'Stable' -and -not (Test-TestSigningActive))
        {
            Write-Host $testSigningOff
            $Channel = 'Stable'
        }
    }
    elseif (-not $interactive)
    {
        $Channel = 'Stable'
        Write-Host 'No -Channel was given and this session cannot ask, so only stable builds are considered (-Channel Beta or -Channel Alpha also considers test-signed beta or alpha builds).'
    }
    elseif (-not (Test-TestSigningActive))
    {
        $Channel = 'Stable'
        Write-Host $testSigningOff
        Write-Host 'Not asking which builds to install, because stable builds are the only ones setup accepts without test mode.'
    }
    else
    {
        $Channel = Read-UpdateChannel
        if (-not $Channel)
        {
            Write-Host 'Update cancelled. Nothing was changed.'
            return
        }
    }
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $selected = Get-UpdateCandidate $Channel
    if (-not $selected)
    {
        if ($Channel -eq 'Stable')
        {
            # Right after the channels started, every older <version> release is a test-signed Beta.
            throw 'No Microsoft-signed stable QueueCache release has been published yet, so nothing was changed. Beta and alpha builds were not considered: to include them, run the update again and choose Also beta builds (-Channel Beta) or Also alpha builds (-Channel Alpha); they are test-signed and need Windows test mode.'
        }
        if ($Channel -eq 'Beta')
        {
            throw 'No published stable or beta QueueCache release found, so nothing was changed. Alpha builds were not considered: to include them, run the update again and choose Also alpha builds (-Channel Alpha).'
        }
        throw 'No published QueueCache installer release found.'
    }
    $installed = Get-InstalledVersion
    $installedSigning = $null
    if ($null -ne $installed -and $selected.Kind -ceq 'Stable' -and $selected.Version -eq $installed)
    {
        $installedSigning = Get-InstalledSigning
    }
    $decision = Get-UpdateDecision $selected $installed $Channel $installedSigning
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
        Write-Host "Downloading QueueCache $version$(if ($selected.Kind -cne 'Stable') { " ($($selected.Kind.ToLowerInvariant()) build $($release.tag_name))" })..."
        $ProgressPreference = 'SilentlyContinue'
        Invoke-WebRequest $expectedUrl -OutFile $installer -UseBasicParsing -TimeoutSec 300
        if ((Get-FileHash -LiteralPath $installer).Hash -ine $asset.digest.Substring(7))
        {
            throw 'Checksum mismatch. Installer will not run.'
        }
        Start-QueueCacheInstaller $installer $selected.Kind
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
function Start-QueueCacheInstaller([string]$installer, [string]$Kind)
{
    $signing = 'Driver is test-signed and needs Windows test mode.'
    if ($Kind -ceq 'Stable')
    {
        $signing = 'Drivers are signed by Microsoft.'
    }
    Write-Host "Checksum verified. Opening installer; approve the Windows elevation prompt. $signing"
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
