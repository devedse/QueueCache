#Requires -Version 5.1
# Update channels (stabilization R14a): which build Update QueueCache installs, and when it asks, on
# synthetic GitHub release lists. The updater's own functions run with the release list, the download,
# the installed version, the test-signing state, the console and the installer launch replaced; it
# never contacts GitHub, downloads or runs an installer, reads the registry or waits for input. Only
# on Windows does it query the test-signing state once for real, to check that the call works.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
function Read-Text([string]$Path)
{
    # A Windows checkout may have CRLF line endings.
    return (Get-Content -LiteralPath (Join-Path $root $Path) -Raw) -replace "`r`n", "`n"
}
$tokens = $null; $errors = $null
$updaterAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'packaging/Update-QueueCache.ps1'), [ref]$tokens, [ref]$errors)
if ($errors.Count)
{
    throw ($errors | Out-String)
}
$updater = $updaterAst.Extent.Text -replace "`r`n", "`n"
$wrapper = Read-Text 'packaging/Update QueueCache.cmd'
$setup = Read-Text 'packaging/QueueCache.iss'

# The script only defines functions and runs Invoke-QueueCacheUpdate, so its functions load on their own.
$statements = @($updaterAst.EndBlock.Statements)
$functions = @($statements | Where-Object { $_ -is [Management.Automation.Language.FunctionDefinitionAst] })
$others = @($statements | Where-Object { $_ -isnot [Management.Automation.Language.FunctionDefinitionAst] } | ForEach-Object { $_.Extent.Text -replace "`r`n", "`n" })
if ($others.Count -ne 2 -or $others[0] -cne '$ErrorActionPreference = ''Stop''' -or
    $others[1] -cne "try`n{`n    Invoke-QueueCacheUpdate -Channel `$Channel -Reinstall:`$Reinstall -NonInteractive:`$NonInteractive`n}`ncatch`n{`n    Write-Error `$_; exit 1`n}")
{
    throw 'Update-QueueCache.ps1 must only define functions and run Invoke-QueueCacheUpdate, exiting 1 on any failure.'
}
# One exit (the failure), and every question goes through Read-UpdaterChoice or Wait-UpdaterClose,
# which the checks below replace: a run that must not ask fails here instead of waiting for input.
$exits = @($updaterAst.FindAll({ param($node) $node -is [Management.Automation.Language.ExitStatementAst] }, $true))
$commands = @($updaterAst.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] }, $true) | ForEach-Object { $_.GetCommandName() })
$members = @($updaterAst.FindAll({ param($node) $node -is [Management.Automation.Language.MemberExpressionAst] }, $true) | ForEach-Object { "$($_.Member)" })
$asking = @($functions | Where-Object { $_.Name -in @('Read-UpdaterChoice', 'Wait-UpdaterClose') } | ForEach-Object { $_.Body.Extent.Text })
if ($exits.Count -ne 1 -or @($commands | Where-Object { $_ -in @('Read-Host', 'pause', 'Pause') }).Count -ne 1 -or
    @($members | Where-Object { $_ -in @('PromptForChoice', 'ReadLine', 'ReadKey', 'Read') }).Count -ne 1 -or
    $asking.Count -ne 2 -or $asking[0] -notmatch '\$Host\.UI\.PromptForChoice\(' -or $asking[1] -notmatch '\bRead-Host\b')
{
    throw 'The updater may only ask through Read-UpdaterChoice ($Host.UI.PromptForChoice) and Wait-UpdaterClose (Read-Host), and exit only on failure.'
}
# The installed version comes from the uninstall entry Inno Setup writes for QueueCache.iss's AppId.
$appId = [regex]::Match($setup, '(?m)^AppId=\{(\{[0-9A-F-]{36}\})$')
if (-not $appId.Success -or $setup -notmatch '(?m)^AppVersion=\{#BuildVersion\}$' -or
    $updater -notmatch [regex]::Escape("'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\$($appId.Groups[1].Value)_is1'") -or
    $updater -notmatch "GetValue\('DisplayVersion'\)")
{
    throw 'The updater must read the installed version from the uninstall entry of QueueCache.iss''s AppId.'
}
# The wrapper cannot infer interactivity from the argument count.
if ($wrapper -notmatch '(?m)^"%SystemRoot%\\System32\\WindowsPowerShell\\v1\.0\\powershell\.exe" -NoProfile -ExecutionPolicy Bypass -File "%~dp0Update-QueueCache\.ps1" %\*$' -or
    $wrapper -notmatch '(?m)^exit /b %ERRORLEVEL%\n?\z' -or $wrapper -match '\bpause\b')
{
    throw 'Update QueueCache.cmd must pass arguments and return the exit code without pausing.'
}
foreach ($name in @('Update-QueueCache.ps1', 'Update QueueCache.cmd'))
{
    if ($setup -notmatch "(?m)^Source: `"$([regex]::Escape($name))`"; DestDir: `"\{app\}\\setup`"; Flags: ignoreversion$" -or
        $setup -notmatch "(?m)^Source: `"$([regex]::Escape($name))`"; DestDir: `"\{commondesktop\}`"; Flags: ignoreversion; Check: DesktopFileStale\('$([regex]::Escape($name))'\)$")
    {
        throw "Setup must install $name in its setup folder and refresh the desktop copy."
    }
}

# -Channel accepts Stable, Beta, Alpha and the old name IncludeBeta in any case and nothing else;
# without it, the run decides.
$parameters = [scriptblock]::Create($updaterAst.ParamBlock.Extent.Text + "`n" + '[pscustomobject]@{ Channel = $Channel; Reinstall = [bool]$Reinstall; Bound = @($PSBoundParameters.Keys) -join '','' }')
foreach ($value in @('Stable', 'Beta', 'Alpha', 'IncludeBeta', 'stable', 'BETA', 'alpha', 'INCLUDEBETA'))
{
    $bound = & $parameters -Channel $value
    if ($bound.Channel -cne $value -or $bound.Bound -cne 'Channel' -or $bound.Reinstall)
    {
        throw "-Channel $value was not accepted."
    }
}
foreach ($value in @('Bogus', 'Stable only', 'IncludeBeta ', 'Alpha ', 'Beta builds', 'Release'))
{
    $accepted = $true
    try
    {
        $null = & $parameters -Channel $value
    }
    catch [Management.Automation.ParameterBindingException]
    {
        $accepted = $false
    }
    if ($accepted)
    {
        throw "-Channel '$value' must be rejected before anything runs."
    }
}
$bound = & $parameters -Reinstall
if ($bound.Channel -or -not $bound.Reinstall -or $bound.Bound -cne 'Reinstall')
{
    throw '-Reinstall without -Channel must leave the channel to the run.'
}

foreach ($function in $functions)
{
    . ([scriptblock]::Create($function.Extent.Text))
}
$bound = & $parameters -NonInteractive
if ($bound.Bound -cne 'NonInteractive')
{
    throw 'The wrapper must be able to request an unattended run.'
}
# Check the host without touching the actual uninstall entries.
if ((Test-InteractiveSession) -isnot [bool])
{
    throw 'Test-InteractiveSession must return a Boolean.'
}
# The test-signing query only reads Code Integrity, through ntdll.dll, which only Windows has.
if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT -and (Test-TestSigningActive) -isnot [bool])
{
    throw 'Test-TestSigningActive must return a Boolean.'
}

function Assert([bool]$Condition, [string]$Message)
{
    if (-not $Condition)
    {
        throw "$Message`nOutput: $($script:lines -join ' | ')`nCalls: $($script:calls -join ' | ')`nError: $script:failure"
    }
}
$payload = [Text.Encoding]::ASCII.GetBytes('synthetic installer, never run')
$sha = [Security.Cryptography.SHA256]::Create()
$payloadHash = -join ($sha.ComputeHash($payload) | ForEach-Object { $_.ToString('x2') })
$sha.Dispose()
# -Production adds the build record of the tag's version that only production builds publish; -Extra
# adds assets with other names.
function New-Release([string]$Tag, $Prerelease, $Draft = $false, [int]$Assets = 1, [string]$Version, [string]$Url, [string]$Digest,
    [switch]$Production, [string[]]$Extra)
{
    $tagVersion = ($Tag -split '-', 2)[0]
    if (-not $Version)
    {
        $Version = $tagVersion
    }
    $name = "QueueCache-$Version-setup.exe"
    if (-not $Url)
    {
        $Url = "https://github.com/devedse/QueueCache/releases/download/$Tag/$name"
    }
    if (-not $Digest)
    {
        $Digest = "sha256:$payloadHash"
    }
    $files = @(for ($i = 0; $i -lt $Assets; $i++)
        {
            [pscustomobject]@{ name = $name; browser_download_url = $Url; digest = $Digest }
        })
    # Other assets of a release are ignored.
    $files += [pscustomobject]@{ name = "QueueCache-$Version-lab.zip"; browser_download_url = "https://github.com/devedse/QueueCache/releases/download/$Tag/QueueCache-$Version-lab.zip"; digest = "sha256:$payloadHash" }
    $names = @($Extra | Where-Object { $_ })
    if ($Production)
    {
        $names += "QueueCache-$tagVersion-x64-production.json"
    }
    foreach ($other in $names)
    {
        $files += [pscustomobject]@{ name = $other; browser_download_url = "https://github.com/devedse/QueueCache/releases/download/$Tag/$other"; digest = "sha256:$payloadHash" }
    }
    return [pscustomobject]@{ tag_name = $Tag; draft = $Draft; prerelease = $Prerelease; assets = $files }
}
# Branch builds from before the channels: tag <version>-<branch>, so Alpha.
function New-Alphas([int]$Count, [int]$From)
{
    return @(for ($i = 0; $i -lt $Count; $i++)
        {
            New-Release "0.4.$($From - $i).1-branch-$i" $true
        })
}

# Kinds: what the tag, the pre-release flag and the production build record make of a release.
function Assert-Kind($Release, [string]$Kind, $Suffix, [string]$Message)
{
    $found = @(ConvertTo-UpdateCandidate @($Release))
    Assert ($found.Count -eq 1 -and $found[0].Kind -ceq $Kind -and $found[0].Suffix -ceq $Suffix -and $found[0].Tag -ceq $Release.tag_name -and
        $found[0].Version -eq [version](($Release.tag_name -split '-', 2)[0]) -and [object]::ReferenceEquals($found[0].Release, $Release)) "$Message (got $(@($found | ForEach-Object { "$($_.Kind) $($_.Tag) suffix '$($_.Suffix)'" }) -join ', '))."
}
$stable = New-Release '0.4.932.1' $false -Production
$legacy = New-Release '0.4.934.1' $false
$beta = New-Release '0.4.936.1-beta' $true
$legacyAlpha = New-Release '0.4.938.1-feature-x' $true
$alpha = New-Release '0.4.940.1-alpha-feature-x' $true
Assert-Kind $stable 'Stable' $null 'A release tagged <version> with its production build record is Stable'
Assert-Kind $legacy 'Beta' $null 'A release tagged <version> without the record is a test-signed master build from before the channels: Beta'
Assert-Kind $beta 'Beta' 'beta' 'A pre-release tagged <version>-beta is Beta'
Assert-Kind $alpha 'Alpha' 'alpha-feature-x' 'A pre-release tagged <version>-alpha-<branch> is Alpha'
Assert-Kind $legacyAlpha 'Alpha' 'feature-x' 'A branch build from before the channels is Alpha'
Assert-Kind (New-Release '0.4.950.1-Beta' $true) 'Alpha' 'Beta' 'Only the exact suffix beta is Beta'
Assert-Kind (New-Release '0.4.950.1-beta.1' $true) 'Alpha' 'beta.1' 'Only the exact suffix beta is Beta'
Assert-Kind (New-Release '0.4.950.1-beta' $true -Production) 'Beta' 'beta' 'A record never makes a pre-release Stable'
Assert-Kind (New-Release '0.4.950.1-alpha-x' $true -Production) 'Alpha' 'alpha-x' 'A record never makes a pre-release Stable'
Assert-Kind (New-Release '0.4.950.1' $false -Extra 'QueueCache-0.4.950.1-x64-lab.json', 'QueueCache-0.4.950.1-x64-production.json' -Assets 0) 'Stable' $null 'The record makes a release Stable among other assets'
# Only an asset named exactly QueueCache-<version>-x64-production.json, for the tag's version, is the record.
foreach ($other in @('QueueCache-0.4.950.1-x64-production.JSON', 'queuecache-0.4.950.1-x64-production.json', 'QueueCache-0.4.950.1-arm64-production.json',
        'QueueCache-0.4.950.1-x64-production.json.sig', 'QueueCache-0.4.950.1-x64-lab.json', ' QueueCache-0.4.950.1-x64-production.json',
        'QueueCache-0.4.950.1-production.json', 'QueueCache-0.4.949.1-x64-production.json', 'QueueCache-0.4.0950.1-x64-production.json'))
{
    Assert-Kind (New-Release '0.4.950.1' $false -Extra $other) 'Beta' $null "An asset named '$other' is no production build record"
}
Assert-Kind (New-Release '0.4.950.1' $false -Version '0.4.949.1' -Extra 'QueueCache-0.4.949.1-x64-production.json') 'Beta' $null 'A record of another version is no record'
# Assets missing or not a list count as no record, and junk next to the record does not hide it.
$record = 'QueueCache-0.4.950.1-x64-production.json'
$shapes = @(
    [pscustomobject]@{ tag_name = '0.4.950.1'; draft = $false; prerelease = $false }
    [pscustomobject]@{ tag_name = '0.4.950.1'; draft = $false; prerelease = $false; assets = $null }
    [pscustomobject]@{ tag_name = '0.4.950.1'; draft = $false; prerelease = $false; assets = $record }
    [pscustomobject]@{ tag_name = '0.4.950.1'; draft = $false; prerelease = $false; assets = [pscustomobject]@{ name = $record } }
    [pscustomobject]@{ tag_name = '0.4.950.1'; draft = $false; prerelease = $false; assets = @{ name = $record } }
    [pscustomobject]@{ tag_name = '0.4.950.1'; draft = $false; prerelease = $false; assets = @([pscustomobject]@{ name = @($record) }) }
)
foreach ($shape in $shapes)
{
    Assert-Kind $shape 'Beta' $null 'Assets that are missing, not a list or of the wrong type are no record'
}
Assert-Kind ([pscustomobject]@{ tag_name = '0.4.950.1'; draft = $false; prerelease = $false; assets = @($null, 'text', 42, [pscustomobject]@{ name = 42 }, [pscustomobject]@{ name = $record }) }) 'Stable' $null 'Junk assets do not hide the record'
$rejected = @(
    New-Release '0.4.950.1' $true                    # a stable tag marked pre-release
    New-Release '0.4.950.2' $true -Production
    New-Release '0.4.951.1-feature-x' $false         # a suffix not marked pre-release
    New-Release '0.4.951.2-beta' $false
    New-Release '0.4.951.3-beta' $false -Production
    New-Release '0.4.951.4-alpha-x' $false
    New-Release '0.4.952.1' $false -Draft $true      # drafts
    New-Release '0.4.952.2' $false -Draft $true -Production
    New-Release '0.4.953.1-feature-x' $true -Draft $true
    New-Release '0.4.953.2-beta' $true -Draft $true
    New-Release '0.4.954.1' $false -Draft $null      # metadata missing or of the wrong type
    New-Release '0.4.955.1' $false -Draft 'false'
    New-Release '0.4.956.1' $null
    New-Release '0.4.957.1' 'false' -Production
    New-Release '0.4.958.1-x' 'true'
    New-Release 'v0.4.959.1' $false -Production      # malformed tags
    New-Release '0.4.960' $false
    New-Release '0.4.961.1.1' $false
    New-Release '0.4.0962.1' $false
    New-Release '0.4.963.1-' $true
    New-Release '0.4.964.1-feature/x' $true
    New-Release '0.4.965.1-feature x' $true
    New-Release "0.4.966.1`n" $false
    New-Release '0.4.967.1 ' $false
    New-Release ' 0.4.968.1' $false
    New-Release '0.4.969.1--' $true -Version '0.4.969.1'
    New-Release '99999999999.0.0.1' $false
    New-Release "0.4.97$([char]0x0661).1" $false     # a non-ASCII digit
    [pscustomobject]@{ tag_name = 970; draft = $false; prerelease = $false; assets = @() }
    [pscustomobject]@{ draft = $false; prerelease = $false }
    [pscustomobject]@{ message = 'API rate limit exceeded' }
    'not a release'
    $null
)
$accepted = @(ConvertTo-UpdateCandidate $rejected)
# '0.4.969.1--' is a valid branch tag (suffix '-'); everything else is skipped.
Assert ($accepted.Count -eq 1 -and $accepted[0].Tag -ceq '0.4.969.1--' -and $accepted[0].Kind -ceq 'Alpha' -and $accepted[0].Suffix -ceq '-') "Only valid, consistent releases are candidates (got $(@($accepted | ForEach-Object { $_.Tag }) -join ', '))."
Assert (@(ConvertTo-UpdateCandidate $null).Count -eq 0 -and @(ConvertTo-UpdateCandidate @()).Count -eq 0) 'No releases, no candidates.'

# Channels: Stable takes only Stable, Beta adds Beta, Alpha takes every kind; ties and numeric order.
function Select-Tag($Releases, [string]$Channel)
{
    $selected = Select-UpdateCandidate @(ConvertTo-UpdateCandidate $Releases) $Channel
    if ($selected)
    {
        return $selected.Tag
    }
    return $null
}
$all = @($alpha, $legacyAlpha, $beta, $legacy, $stable)
Assert ((Select-Tag $all 'Stable') -ceq '0.4.932.1') 'Stable ignores newer test-signed builds.'
Assert ((Select-Tag $all 'Beta') -ceq '0.4.936.1-beta') 'Beta takes a newer beta build and ignores newer alpha builds.'
Assert ((Select-Tag @($alpha, $legacy, $stable) 'Beta') -ceq '0.4.934.1') 'Beta includes test-signed master releases from before the channels.'
Assert ((Select-Tag $all 'Alpha') -ceq '0.4.940.1-alpha-feature-x') 'Alpha takes the newest build of any kind.'
Assert ((Select-Tag @($legacyAlpha, $beta, $stable) 'Alpha') -ceq '0.4.938.1-feature-x') 'Alpha includes branch builds from before the channels.'
$newerStable = New-Release '0.4.945.1' $false -Production
foreach ($channel in @('Stable', 'Beta', 'Alpha'))
{
    Assert ((Select-Tag ($all + $newerStable) $channel) -ceq '0.4.945.1') "$channel takes a newer stable build."
}
Assert ($null -eq (Select-Tag @($alpha, $legacyAlpha, $beta, $legacy) 'Stable')) 'Stable finds nothing among test-signed builds and never broadens.'
Assert ($null -eq (Select-Tag @($alpha, $legacyAlpha) 'Beta') -and (Select-Tag @($alpha, $legacyAlpha) 'Alpha') -ceq '0.4.940.1-alpha-feature-x') 'Beta finds nothing among alpha builds and never broadens.'
# On a tie Stable, then Beta, then Alpha, then the tag; every element in every position of the list.
$tieStable = New-Release '0.4.950.1' $false -Production
$tieBeta = New-Release '0.4.950.1-beta' $true
$tieAlpha = New-Release '0.4.950.1-alpha-a' $true
$tieOld = New-Release '0.4.950.1-zzz' $true
foreach ($order in @(@($tieStable, $tieBeta, $tieAlpha, $tieOld), @($tieBeta, $tieAlpha, $tieOld, $tieStable), @($tieAlpha, $tieOld, $tieStable, $tieBeta),
        @($tieOld, $tieStable, $tieBeta, $tieAlpha), @($tieOld, $tieAlpha, $tieBeta, $tieStable)))
{
    $tags = ($order | ForEach-Object { $_.tag_name }) -join ', '
    foreach ($channel in @('Stable', 'Beta', 'Alpha'))
    {
        Assert ((Select-Tag $order $channel) -ceq '0.4.950.1') "On a tie $channel takes the stable build ($tags)."
    }
    $test = @($order | Where-Object { $_.tag_name -cne '0.4.950.1' })
    Assert ((Select-Tag $test 'Beta') -ceq '0.4.950.1-beta' -and (Select-Tag $test 'Alpha') -ceq '0.4.950.1-beta') "On a tie without a stable build the beta build wins ($tags)."
    $alphas = @($test | Where-Object { $_.tag_name -cne '0.4.950.1-beta' })
    Assert ((Select-Tag $alphas 'Alpha') -ceq '0.4.950.1-alpha-a' -and $null -eq (Select-Tag $alphas 'Beta')) "Tied alpha builds are ordered by tag ($tags)."
}
$legacyTie = @((New-Release '0.4.950.1-beta' $true), (New-Release '0.4.950.1' $false))
Assert ((Select-Tag $legacyTie 'Beta') -ceq '0.4.950.1' -and (Select-Tag @($legacyTie[1], $legacyTie[0]) 'Beta') -ceq '0.4.950.1') 'Tied beta builds are ordered by tag.'
# Ordinal tag order: upper case before lower case, '-' before letters and '_', whatever the culture.
$ordinal = @((New-Release '0.4.950.1-alpha-b' $true), (New-Release '0.4.950.1-alpha_B' $true), (New-Release '0.4.950.1-alpha-B' $true))
Assert ((Select-Tag $ordinal 'Alpha') -ceq '0.4.950.1-alpha-B' -and (Select-Tag @($ordinal[2], $ordinal[1], $ordinal[0]) 'Alpha') -ceq '0.4.950.1-alpha-B') 'Tags compare ordinally, not by culture or without case.'
$hyphen = @((New-Release '0.4.950.1-ab' $true), (New-Release '0.4.950.1-a-c' $true))
Assert ((Select-Tag $hyphen 'Alpha') -ceq '0.4.950.1-a-c' -and (Select-Tag @($hyphen[1], $hyphen[0]) 'Alpha') -ceq '0.4.950.1-a-c') 'A hyphen counts in the tag order.'
$numeric = @((New-Release '0.4.999.1' $false -Production), (New-Release '0.4.1000.1' $false -Production), (New-Release '0.4.932.9' $false -Production), (New-Release '0.4.932.10' $false -Production))
Assert ((Select-Tag $numeric 'Stable') -ceq '0.4.1000.1' -and (Select-Tag @($numeric[2], $numeric[3]) 'Stable') -ceq '0.4.932.10') 'Versions sort numerically.'
Assert ((Select-Tag @((New-Release '0.4.990.1' $true -Production), (New-Release '0.4.991.1-beta' $false), $stable) 'Alpha') -ceq '0.4.932.1') 'A newer inconsistent release is skipped, not taken.'
# The run resolves the old name IncludeBeta once; selection knows only the three channels.
foreach ($channel in @('Bogus', '', 'IncludeBeta'))
{
    $unknownChannel = $false
    try
    {
        $null = Select-UpdateCandidate @(ConvertTo-UpdateCandidate $all) $channel
    }
    catch
    {
        $unknownChannel = $_.Exception.Message -match 'Unknown update channel'
    }
    Assert $unknownChannel "The channel '$channel' is refused."
}

# Messages and decisions: installed versions older, equal, newer; never a downgrade.
$stableCandidate = @(ConvertTo-UpdateCandidate $stable)[0]
$legacyCandidate = @(ConvertTo-UpdateCandidate $legacy)[0]
$betaCandidate = @(ConvertTo-UpdateCandidate $beta)[0]
$alphaCandidate = @(ConvertTo-UpdateCandidate $alpha)[0]
Assert ((Format-Candidate $stableCandidate) -ceq 'QueueCache 0.4.932.1' -and (Format-Candidate $legacyCandidate) -ceq 'QueueCache 0.4.934.1 (beta build, tag 0.4.934.1)' -and
    (Format-Candidate $betaCandidate) -ceq 'QueueCache 0.4.936.1 (beta build, tag 0.4.936.1-beta)' -and
    (Format-Candidate $alphaCandidate) -ceq 'QueueCache 0.4.940.1 (alpha build, tag 0.4.940.1-alpha-feature-x)') 'A build names its kind and tag unless it is stable.'
$decision = Get-UpdateDecision $stableCandidate $null 'Stable'
Assert ($decision.Action -ceq 'Install' -and $decision.Message -ceq 'No installed QueueCache version found. Installing QueueCache 0.4.932.1, the newest stable build.') 'Nothing installed: install.'
$decision = Get-UpdateDecision $stableCandidate ([version]'0.4.931.2') 'Stable'
Assert ($decision.Action -ceq 'Install' -and $decision.Message -ceq 'Updating QueueCache 0.4.931.2 to QueueCache 0.4.932.1, the newest stable build.') 'An older installed version is updated.'
$decision = Get-UpdateDecision $betaCandidate ([version]'0.4.932.1') 'Beta'
Assert ($decision.Action -ceq 'Install' -and $decision.Message -ceq 'Updating QueueCache 0.4.932.1 to QueueCache 0.4.936.1 (beta build, tag 0.4.936.1-beta), the newest build, beta builds included.') 'A beta update names its tag.'
$decision = Get-UpdateDecision $alphaCandidate ([version]'0.4.932.1') 'Alpha'
Assert ($decision.Action -ceq 'Install' -and $decision.Message -ceq 'Updating QueueCache 0.4.932.1 to QueueCache 0.4.940.1 (alpha build, tag 0.4.940.1-alpha-feature-x), the newest build, beta and alpha builds included.') 'An alpha update names its tag.'
$decision = Get-UpdateDecision $stableCandidate ([version]'0.4.932.1') 'Stable'
Assert ($decision.Action -ceq 'Current' -and $decision.Message -ceq 'QueueCache 0.4.932.1 is already the newest stable build.') 'The installed newest stable build is current.'
# A test-signed build of the CI run that made a Stable release shares its version: the signed one replaces a
# known test-signed installation, never anything unknown or already signed.
$decision = Get-UpdateDecision $stableCandidate ([version]'0.4.932.1') 'Stable' 'lab'
Assert ($decision.Action -ceq 'Install' -and $decision.Message -ceq 'QueueCache 0.4.932.1 is installed as a test-signed build. Installing QueueCache 0.4.932.1, the Microsoft-signed build of the same version.') 'A Stable release replaces a test-signed build of its own version.'
foreach ($signing in @('production', $null, '', 'Lab'))
{
    Assert ((Get-UpdateDecision $stableCandidate ([version]'0.4.932.1') 'Stable' $signing).Action -ceq 'Current') "An installation signed '$signing' of the Stable version is current."
}
Assert ((Get-UpdateDecision $betaCandidate ([version]'0.4.936.1') 'Beta' 'lab').Action -ceq 'Current' -and
    (Get-UpdateDecision $stableCandidate ([version]'0.4.933.1') 'Stable' 'lab').Action -ceq 'Newer') 'Only a Stable release of the installed version replaces a test-signed build.'
$decision = Get-UpdateDecision $betaCandidate ([version]'0.4.936.1') 'Beta'
Assert ($decision.Action -ceq 'Current' -and $decision.Message -ceq 'QueueCache 0.4.936.1 is already the newest build, beta builds included.') 'The installed newest beta build is current.'
$decision = Get-UpdateDecision $alphaCandidate ([version]'0.4.940.1') 'Alpha'
Assert ($decision.Action -ceq 'Current' -and $decision.Message -ceq 'QueueCache 0.4.940.1 is already the newest build, beta and alpha builds included.') 'The installed newest alpha build is current.'
$decision = Get-UpdateDecision $stableCandidate ([version]'0.4.940.1') 'Stable'
Assert ($decision.Action -ceq 'Newer' -and $decision.Message -ceq 'The installed QueueCache 0.4.940.1 is newer than the newest stable build, QueueCache 0.4.932.1; it is probably a beta or alpha build. No newer stable build exists, and the updater never installs an older version, so nothing was changed. To look for a newer beta or alpha build, run the update again and choose Also beta builds (-Channel Beta) or Also alpha builds (-Channel Alpha); they are test-signed and need Windows test mode.') 'An installed build newer than the newest stable build is kept.'
$decision = Get-UpdateDecision $betaCandidate ([version]'0.4.940.1') 'Beta'
Assert ($decision.Action -ceq 'Newer' -and $decision.Message -ceq 'The installed QueueCache 0.4.940.1 is newer than every published stable and beta build (the newest is QueueCache 0.4.936.1 (beta build, tag 0.4.936.1-beta)); it is probably an alpha build. The updater never installs an older version, so nothing was changed. To look for a newer alpha build, run the update again and choose Also alpha builds (-Channel Alpha).') 'An installed build newer than the newest beta build is kept.'
$decision = Get-UpdateDecision $alphaCandidate ([version]'0.4.941.1') 'Alpha'
Assert ($decision.Action -ceq 'Newer' -and $decision.Message -ceq 'The installed QueueCache 0.4.941.1 is newer than every published build (the newest is QueueCache 0.4.940.1 (alpha build, tag 0.4.940.1-alpha-feature-x)). The updater never installs an older version, so nothing was changed.') 'A version newer than every build is kept.'
Assert ($updater -notmatch '-Channel IncludeBeta') 'No message suggests the old channel name.'

# The channel question: Stable (the default), also beta builds, also alpha builds, or cancel.
$script:questions = New-Object Collections.ArrayList
$script:answers = New-Object Collections.Queue
function Read-UpdaterChoice([string]$Caption, [string]$Message, [string[]]$Labels, [string[]]$Help, [int]$Default)
{
    [void]$script:calls.Add("ask $Caption")
    [void]$script:questions.Add([pscustomobject]@{ Caption = $Caption; Message = $Message; Labels = $Labels; Help = $Help; Default = $Default })
    if ($script:answers.Count -eq 0)
    {
        throw "Asked '$Caption' where nobody can answer."
    }
    return $script:answers.Dequeue()
}
function Wait-UpdaterClose
{
    [void]$script:calls.Add('wait')
    if (-not $script:interactive)
    {
        throw 'Waited for Enter where nobody can answer.'
    }
}
$script:calls = New-Object Collections.ArrayList
foreach ($answer in @(@(0, 'Stable'), @(1, 'Beta'), @(2, 'Alpha'), @(3, $null), @(-1, $null)))
{
    $script:answers.Enqueue($answer[0])
    $channel = Read-UpdateChannel
    Assert ($channel -ceq $answer[1]) "Answer $($answer[0]) must mean '$($answer[1])'."
}
$question = $script:questions[0]
Assert ($question.Caption -ceq 'Update QueueCache' -and $question.Default -eq 0 -and
    ($question.Labels -join '|') -ceq '&Stable|Also &beta builds|Also &alpha builds|&Cancel' -and
    ($question.Help -join '|') -ceq 'Recommended: Microsoft-signed releases.|Test-signed builds of master.|Test-signed builds of development branches.|Close without changing anything.' -and
    $question.Message -ceq 'Which builds may the update install? Stable releases are signed by Microsoft, beta builds are test-signed builds of master, and alpha builds are test-signed builds of development branches.') 'The question offers Stable (default), Also beta builds, Also alpha builds and Cancel, and says what each kind is.'

# Whole runs on a mocked GitHub, download, installed version, test-signing state and installer.
function Invoke-WebRequest([string]$Uri, $Headers, [string]$OutFile, [switch]$UseBasicParsing, [int]$TimeoutSec, [int]$OperationTimeoutSeconds)
{
    if (-not $UseBasicParsing -or $TimeoutSec -le 0)
    {
        throw 'Requests must use basic parsing and a finite timeout.'
    }
    if ($OutFile)
    {
        [void]$script:calls.Add("download $Uri")
        $script:downloads += $OutFile
        if ($script:failurePoint -eq 'Download')
        {
            [IO.File]::WriteAllText($OutFile, 'partial')
            throw 'Interrupted download (mock)'
        }
        [IO.File]::WriteAllBytes($OutFile, $payload)
        return
    }
    if ($TimeoutSec -ne 30 -or $OperationTimeoutSeconds -ne 30)
    {
        throw 'Bound both connection and response waits on the release list.'
    }
    [void]$script:calls.Add("list $Uri")
    if ($script:offline)
    {
        throw 'The remote name could not be resolved: api.github.com (mock)'
    }
    if ($Headers.'User-Agent' -cne 'QueueCache-Updater' -or $Headers.Accept -cne 'application/vnd.github+json')
    {
        throw 'Unexpected request headers.'
    }
    $page = [regex]::Match($Uri, '^https://api\.github\.com/repos/devedse/QueueCache/releases\?per_page=100&page=([1-9][0-9]*)$')
    if (-not $page.Success)
    {
        throw "Unexpected request $Uri"
    }
    $number = [int]$page.Groups[1].Value
    if (-not $script:pages.ContainsKey($number))
    {
        throw "Unexpected request for page $number"
    }
    $responseHeaders = @{ Link = $script:links[$number] }
    $releases = $script:pages[$number]
    if ($releases -is [string])
    {
        return [pscustomobject]@{ Headers = $responseHeaders; Content = $releases }
    }
    $json = ConvertTo-Json -InputObject @($releases) -Depth 6 -Compress
    if ($script:bytes)
    {
        return [pscustomobject]@{ Headers = $responseHeaders; Content = [Text.Encoding]::UTF8.GetBytes($json) }
    }
    return [pscustomobject]@{ Headers = $responseHeaders; Content = $json }
}
function Start-Process([string]$FilePath, [string]$Verb, [switch]$PassThru, [switch]$Wait)
{
    [void]$script:calls.Add("launch $(Split-Path $FilePath -Leaf) $Verb")
    if (-not $PassThru -or -not $Wait -or -not (Test-Path -LiteralPath $FilePath))
    {
        throw 'The installer must be started from the verified download and waited for.'
    }
    if ($script:failurePoint -eq 'Launch')
    {
        throw 'Elevation cancelled (mock)'
    }
    return [pscustomobject]@{ ExitCode = $script:exitCode }
}
function Get-UninstallEntry($View)
{
    if ($View -eq [Microsoft.Win32.RegistryView]::Registry64)
    {
        [void]$script:calls.Add('installed')
    }
    if ($script:failurePoint -eq 'Registry')
    {
        throw 'Access denied (mock)'
    }
    return $script:entries[$View.ToString()]
}
function Test-InteractiveSession
{
    return $script:interactive
}
function Test-TestSigningActive
{
    [void]$script:calls.Add('signing')
    return $script:testSigning
}
# The installed build's signing from its build-info.json, on the replaced uninstall entries; then replaced too.
$realInstalledSigning = ${function:Get-InstalledSigning}
$signingFolder = Join-Path ([IO.Path]::GetTempPath()) "qcache-updater-signing-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $signingFolder | Out-Null
try
{
    $script:calls = New-Object Collections.ArrayList
    $script:failurePoint = $null
    foreach ($case in @(@('{"signing":"lab"}', 'lab'), @('{"signing":"production"}', 'production'), @('{"signing":"unsigned"}', $null),
            @('{"signing":"Production"}', $null), @('{"signing":3}', $null), @('not json', $null)))
    {
        Set-Content -LiteralPath (Join-Path $signingFolder 'build-info.json') -Value $case[0]
        $script:entries = @{ Registry64 = @{ DisplayVersion = '0.4.932.1'; InstallLocation = $signingFolder } }
        $read = & $realInstalledSigning
        Assert ($read -ceq $case[1] -and ($null -ne $read -or $null -eq $case[1])) "The installed signing of $($case[0]) is '$($case[1])'."
    }
    $script:entries = @{ Registry32 = @{ DisplayVersion = '0.4.932.1'; InstallLocation = $signingFolder } }
    Set-Content -LiteralPath (Join-Path $signingFolder 'build-info.json') -Value '{"signing":"lab"}'
    Assert ((& $realInstalledSigning) -ceq 'lab') 'The installation folder also comes from the 32-bit view.'
    Remove-Item -LiteralPath (Join-Path $signingFolder 'build-info.json')
    Assert ($null -eq (& $realInstalledSigning)) 'No build-info.json: unknown.'
    foreach ($entries in @(@{}, @{ Registry64 = @{ DisplayVersion = '0.4.932.1' } }, @{ Registry64 = @{ DisplayVersion = '0.4.932.1'; InstallLocation = 3 } }))
    {
        $script:entries = $entries
        Assert ($null -eq (& $realInstalledSigning)) 'No usable installation folder: unknown.'
    }
}
finally
{
    Remove-Item -LiteralPath $signingFolder -Recurse -Force
}
function Get-InstalledSigning
{
    return $script:installedSigning
}
$script:downloads = @()
function Invoke-Run([object[]]$Answers = @(), [bool]$Interactive = $true, $Installed = $null, $ExitCode = 0, [hashtable]$Arguments = @{},
    [switch]$Offline, [switch]$Bytes, [hashtable]$Links = @{}, [hashtable]$Entries = @{}, [string]$FailurePoint, [bool]$TestSigning = $true,
    [string]$InstalledSigning = 'production')
{
    $script:installedSigning = $InstalledSigning
    $script:calls = New-Object Collections.ArrayList
    $script:lines = New-Object Collections.ArrayList
    $script:questions = New-Object Collections.ArrayList
    $script:answers = New-Object Collections.Queue
    foreach ($answer in $Answers)
    {
        $script:answers.Enqueue($answer)
    }
    $script:interactive = $Interactive
    $script:testSigning = $TestSigning
    $script:entries = $Entries
    if ($null -ne $Installed)
    {
        $script:entries.Registry64 = @{ DisplayVersion = $Installed.ToString() }
    }
    $script:failurePoint = $FailurePoint
    $before = $script:downloads.Count
    $script:exitCode = $ExitCode
    $script:offline = [bool]$Offline
    $script:bytes = [bool]$Bytes
    $script:links = $Links
    $script:failure = $null
    try
    {
        Invoke-QueueCacheUpdate @Arguments 6>&1 | ForEach-Object { [void]$script:lines.Add("$_") }
    }
    catch
    {
        $script:failure = $_.Exception.Message
    }
    for ($i = $before; $i -lt $script:downloads.Count; $i++)
    {
        $folder = Split-Path $script:downloads[$i] -Parent
        Assert (-not (Test-Path -LiteralPath $folder)) "Updater left a download or directory behind at $folder."
    }
    Assert ($script:answers.Count -eq 0) 'Every prepared answer must be asked for.'
}
function Get-Calls
{
    return ($script:calls -join "`n")
}
$list = 'list https://api.github.com/repos/devedse/QueueCache/releases?per_page=100&page='
function Get-Install([string]$Tag)
{
    $version = ($Tag -split '-', 2)[0]
    return "download https://github.com/devedse/QueueCache/releases/download/$Tag/QueueCache-$version-setup.exe`nlaunch QueueCache-$version-setup.exe RunAs"
}
$microsoftSigned = 'Checksum verified. Opening installer; approve the Windows elevation prompt. Drivers are signed by Microsoft.'
$testSigned = 'Checksum verified. Opening installer; approve the Windows elevation prompt. Driver is test-signed and needs Windows test mode.'
$testSigningOff = 'Beta and alpha builds are test-signed and need Windows test mode, which is off, so only stable builds are considered.'
$noStable = 'No Microsoft-signed stable QueueCache release has been published yet, so nothing was changed. Beta and alpha builds were not considered: to include them, run the update again and choose Also beta builds (-Channel Beta) or Also alpha builds (-Channel Alpha); they are test-signed and need Windows test mode.'
try
{
    $script:pages = @{ 1 = @($alpha, $beta, $legacy, $stable) }
    # Interactive with test signing: Stable installs the Microsoft-signed release and ignores newer test-signed builds.
    Invoke-Run -Answers @(0) -Installed ([version]'0.4.930.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`nask Update QueueCache`n${list}1`ninstalled`n$(Get-Install '0.4.932.1')") 'Stable installs the newest stable build.'
    Assert ($script:lines -contains 'Updating QueueCache 0.4.930.1 to QueueCache 0.4.932.1, the newest stable build.' -and $script:lines -contains 'Downloading QueueCache 0.4.932.1...' -and
        $script:lines -contains $microsoftSigned -and $script:lines -notcontains $testSigningOff) 'The run names the selected version and says its drivers are signed by Microsoft.'
    # Also beta builds installs the newer beta build, names its tag and says it is test-signed.
    Invoke-Run -Answers @(1) -Installed ([version]'0.4.932.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`nask Update QueueCache`n${list}1`ninstalled`n$(Get-Install '0.4.936.1-beta')") 'Also beta builds installs the newer beta build.'
    Assert ($script:lines -contains 'Downloading QueueCache 0.4.936.1 (beta build 0.4.936.1-beta)...' -and $script:lines -contains $testSigned) 'A beta download names its tag and says the driver is test-signed.'
    # Also alpha builds installs the newest build of any kind.
    Invoke-Run -Answers @(2) -Installed ([version]'0.4.932.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`nask Update QueueCache`n${list}1`ninstalled`n$(Get-Install '0.4.940.1-alpha-feature-x')") 'Also alpha builds installs the newer alpha build.'
    Assert ($script:lines -contains 'Downloading QueueCache 0.4.940.1 (alpha build 0.4.940.1-alpha-feature-x)...' -and $script:lines -contains $testSigned) 'An alpha download names its tag and says the driver is test-signed.'
    # Cancel, or closing the question, changes nothing and is not a failure.
    foreach ($cancel in @(3, -1))
    {
        Invoke-Run -Answers @($cancel) -Installed ([version]'0.4.930.1')
        Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`nask Update QueueCache" -and $script:lines -contains 'Update cancelled. Nothing was changed.') "Answer $cancel cancels and changes nothing."
    }
    # Without test signing only stable builds can install, so nothing is asked.
    Invoke-Run -TestSigning $false -Installed ([version]'0.4.930.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`n${list}1`ninstalled`n$(Get-Install '0.4.932.1')" -and $script:questions.Count -eq 0 -and
        $script:lines[0] -ceq $testSigningOff -and $script:lines[1] -ceq 'Not asking which builds to install, because stable builds are the only ones setup accepts without test mode.' -and
        $script:lines -contains $microsoftSigned) 'Without test signing an interactive run installs Stable without asking and says why.'
    foreach ($channel in @('Beta', 'Alpha', 'IncludeBeta', 'alpha'))
    {
        Invoke-Run -Arguments @{ Channel = $channel } -TestSigning $false -Installed ([version]'0.4.930.1')
        Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`n${list}1`ninstalled`n$(Get-Install '0.4.932.1')" -and @($script:lines | Where-Object { $_ -ceq $testSigningOff }).Count -eq 1 -and
            $script:lines -contains 'Updating QueueCache 0.4.930.1 to QueueCache 0.4.932.1, the newest stable build.') "Without test signing -Channel $channel considers only stable builds and says so once."
    }
    # Stable needs no test signing, so it is not queried.
    Invoke-Run -Arguments @{ Channel = 'Stable' } -TestSigning $false -Installed ([version]'0.4.930.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`ninstalled`n$(Get-Install '0.4.932.1')" -and $script:lines -notcontains $testSigningOff) '-Channel Stable does not query test signing.'
    # Without test signing an interactive run still keeps its result on screen and offers a reinstall.
    Invoke-Run -TestSigning $false -Installed ([version]'0.4.940.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`n${list}1`ninstalled`nwait") 'Without test signing the result stays on screen.'
    Invoke-Run -TestSigning $false -Answers @(0) -Installed ([version]'0.4.932.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`n${list}1`ninstalled`nask Reinstall?" -and $script:lines -contains 'Nothing was changed.') 'Without test signing reinstalling is still offered.'
    # -Channel answers the question in any case; IncludeBeta is the old name of Alpha.
    foreach ($case in @(@('Beta', '0.4.936.1-beta'), @('BETA', '0.4.936.1-beta'), @('alpha', '0.4.940.1-alpha-feature-x'), @('IncludeBeta', '0.4.940.1-alpha-feature-x'),
            @('includebeta', '0.4.940.1-alpha-feature-x'), @('stable', '0.4.932.1')))
    {
        $signing = if ($case[0] -ne 'Stable') { "signing`n" } else { '' }
        Invoke-Run -Arguments @{ Channel = $case[0] } -Installed ([version]'0.4.930.1')
        Assert ($null -eq $script:failure -and (Get-Calls) -ceq "$signing${list}1`ninstalled`n$(Get-Install $case[1])" -and $script:lines -notcontains $testSigningOff) "-Channel $($case[0]) installs $($case[1]) without asking."
    }
    # No interactive setup or elevation when unattended, even with an explicit channel.
    Invoke-Run -Interactive $false -Installed ([version]'0.4.930.1')
    Assert ($script:failure -match '0.4.932.1 requires an interactive session' -and (Get-Calls) -ceq "${list}1`ninstalled" -and
        $script:lines[0] -ceq 'No -Channel was given and this session cannot ask, so only stable builds are considered (-Channel Beta or -Channel Alpha also considers test-signed beta or alpha builds).') 'Unattended defaults to Stable and refuses setup.'
    Invoke-Run -Arguments @{ NonInteractive = $true }
    Assert ($script:failure -match 'requires an interactive session' -and (Get-Calls) -ceq "${list}1`ninstalled") 'Explicit unattended mode overrides the console.'
    Invoke-Run -Arguments @{ Channel = 'IncludeBeta' } -Interactive $false
    Assert ($script:failure -ceq 'Installing QueueCache 0.4.940.1 (alpha build, tag 0.4.940.1-alpha-feature-x) requires an interactive session. Run Update QueueCache interactively with -Channel Alpha. Nothing was downloaded or changed.' -and
        (Get-Calls) -ceq "signing`n${list}1`ninstalled") 'Unattended IncludeBeta refuses setup and names the channel Alpha.'
    Invoke-Run -Arguments @{ Channel = 'Beta' } -Interactive $false
    Assert ($script:failure -match '0.4.936.1-beta.*requires an interactive session' -and (Get-Calls) -ceq "signing`n${list}1`ninstalled") 'Unattended Beta refuses setup.'
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Interactive $false
    Assert ($script:failure -match 'requires an interactive session' -and (Get-Calls) -ceq "${list}1`ninstalled") 'Unattended Stable refuses a fresh install.'
    # An unknown channel fails before anything is asked, queried or read.
    foreach ($interactive in @($false, $true))
    {
        foreach ($channel in @('Bogus', 'Stable only', 'Beta '))
        {
            Invoke-Run -Arguments @{ Channel = $channel } -Interactive $interactive
            Assert ($script:failure -ceq 'The channel must be Stable, Beta or Alpha.' -and (Get-Calls) -ceq '') "The unknown channel '$channel' fails before anything is read."
        }
    }

    # Right after the channels start nothing is Microsoft-signed: the older master releases are Beta.
    $script:pages = @{ 1 = @((New-Release '0.4.935.1-old-branch' $true), $legacy) }
    Invoke-Run -Arguments @{ Channel = 'Stable' }
    Assert ($script:failure -ceq $noStable -and (Get-Calls) -ceq "${list}1") 'Without a production release Stable explains how to choose test-signed builds.'
    Invoke-Run -Answers @(0)
    Assert ($script:failure -ceq $noStable -and (Get-Calls) -ceq "signing`nask Update QueueCache`n${list}1") 'Choosing Stable finds no production release either.'
    Invoke-Run -Arguments @{ Channel = 'Beta' } -Installed ([version]'0.4.930.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`n${list}1`ninstalled`n$(Get-Install '0.4.934.1')" -and
        $script:lines -contains 'Downloading QueueCache 0.4.934.1 (beta build 0.4.934.1)...' -and $script:lines -contains $testSigned) 'Beta installs an older test-signed master release as a beta build.'
    Invoke-Run -Arguments @{ Channel = 'Alpha' } -Installed ([version]'0.4.930.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`n${list}1`ninstalled`n$(Get-Install '0.4.935.1-old-branch')") 'Alpha installs an older branch build.'
    Invoke-Run -Arguments @{ Channel = 'Beta' } -TestSigning $false
    Assert ($script:failure -ceq $noStable -and (Get-Calls) -ceq "signing`n${list}1" -and $script:lines -contains $testSigningOff) 'Without test signing Beta finds no production release.'
    $script:pages = @{ 1 = @($alpha, $legacyAlpha) }
    Invoke-Run -Arguments @{ Channel = 'Beta' }
    Assert ($script:failure -ceq 'No published stable or beta QueueCache release found, so nothing was changed. Alpha builds were not considered: to include them, run the update again and choose Also alpha builds (-Channel Alpha).' -and
        (Get-Calls) -ceq "signing`n${list}1") 'Beta among alpha builds explains how to choose them.'
    # Assets that are not a list read the same after JSON.
    $script:pages = @{ 1 = @([pscustomobject]@{ tag_name = '0.4.990.1'; draft = $false; prerelease = $false; assets = [pscustomobject]@{ name = 'QueueCache-0.4.990.1-x64-production.json' } }, $stable) }
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Bytes
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`ninstalled`n$(Get-Install '0.4.932.1')") 'A record outside an asset list does not make a release stable.'

    # Pagination: a first page of 100 alpha builds.
    $script:pages = @{ 1 = (New-Alphas 100 1100); 2 = @((New-Alphas 50 1000) + $stable) }
    Invoke-Run -Answers @(0)
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`nask Update QueueCache`n${list}1`n${list}2`ninstalled`n$(Get-Install '0.4.932.1')") 'Stable reads on past a page of alpha builds.'
    Invoke-Run -Answers @(1)
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`nask Update QueueCache`n${list}1`n${list}2`ninstalled`n$(Get-Install '0.4.932.1')") 'Beta reads on past a page of alpha builds.'
    Invoke-Run -Answers @(2)
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`nask Update QueueCache`n${list}1`n${list}2`ninstalled`n$(Get-Install '0.4.1100.1-branch-0')") 'Alpha keeps the higher first-page build after searching both pages.'
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Bytes
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`n${list}2`ninstalled`n$(Get-Install '0.4.932.1')") 'Byte and text responses read the same.'
    # Continue on short pages with next links, constructing every URL locally.
    $next = '<https://example.invalid/untrusted?page=99>; rel="next"'
    $last = '<https://example.invalid/last>; rel="last"'
    $script:pages = @{ 1 = @($stable); 2 = @($tieOld, $tieBeta); 3 = @($tieStable) }
    $links = @{ 1 = "$last, $next"; 2 = @('<https://example.invalid/another>; rel=next', $last); 3 = $last }
    foreach ($channel in @('Stable', 'Beta', 'Alpha'))
    {
        $signing = if ($channel -ne 'Stable') { "signing`n" } else { '' }
        Invoke-Run -Arguments @{ Channel = $channel } -Links $links
        Assert ($null -eq $script:failure -and (Get-Calls) -ceq "$signing${list}1`n${list}2`n${list}3`ninstalled`n$(Get-Install '0.4.950.1')") "$channel finds a later higher version and prefers Stable on a cross-page tie."
    }
    $script:pages[2] = '{"message":"error"}'
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Links $links
    Assert ($script:failure -match 'Invalid release list on page 2' -and (Get-Calls) -ceq "${list}1`n${list}2") 'A broken later page invalidates the search.'
    # Even a valid candidate must not escape an incomplete search.
    $script:pages = @{}
    $links = @{}
    foreach ($page in 1..20)
    {
        $script:pages[$page] = @($stable)
        $links[$page] = $next
    }
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Links $links
    Assert ($script:failure -match 'incomplete after 20 pages' -and $script:calls.Count -eq 20 -and $script:calls[19] -ceq "${list}20") 'Next at the limit fails without installing.'
    $links.Remove(20)
    $script:pages[20] = New-Alphas 100 2000
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Links $links
    Assert ($script:failure -match 'incomplete after 20 pages' -and $script:calls.Count -eq 20) 'Full last page without a link also fails closed.'
    $script:pages[20] = @($newerStable)
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Links $links
    Assert ($null -eq $script:failure -and (Get-Calls).EndsWith("${list}20`ninstalled`n$(Get-Install '0.4.945.1')")) 'A final short page at the limit completes the search.'
    # The list ends early (a short page or an empty one).
    $script:pages = @{ 1 = @($alpha) }
    Invoke-Run -Arguments @{ Channel = 'Stable' }
    Assert ($script:failure -ceq $noStable -and (Get-Calls) -ceq "${list}1") 'A short page ends the list.'
    $script:pages = @{ 1 = (New-Alphas 100 1100); 2 = @() }
    foreach ($bytes in @($false, $true))
    {
        Invoke-Run -Arguments @{ Channel = 'Stable' } -Bytes:$bytes
        Assert ($script:failure -ceq $noStable -and (Get-Calls) -ceq "${list}1`n${list}2") 'An empty page ends the list.'
    }
    $script:pages = @{ 1 = @() }
    Invoke-Run -Arguments @{ Channel = 'Alpha' }
    Assert ($script:failure -ceq 'No published QueueCache installer release found.' -and (Get-Calls) -ceq "signing`n${list}1") 'No release at all fails.'
    # A malformed response is no release.
    $script:pages = @{ 1 = @([pscustomobject]@{ message = 'Not Found' }) }
    Invoke-Run -Arguments @{ Channel = 'Alpha' } -Bytes
    Assert ($script:failure -ceq 'No published QueueCache installer release found.') 'A malformed response fails.'
    # A single release (PowerShell 7 returns the object itself).
    $script:pages = @{ 1 = @($stable) }
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Bytes
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`ninstalled`n$(Get-Install '0.4.932.1')") 'A one-release page reads.'
    # Drafts, malformed tags and inconsistent metadata are skipped, even when newer.
    $script:pages = @{ 1 = @((New-Release '0.4.999.1' $false -Draft $true -Production), (New-Release '0.4.998.1' $true -Production), (New-Release '0.4.997.1-x' $false),
            (New-Release '0.4.996.1-beta' $false), (New-Release 'v0.4.995.1' $false -Production), $stable) }
    Invoke-Run -Arguments @{ Channel = 'Alpha' }
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`n${list}1`ninstalled`n$(Get-Install '0.4.932.1')") 'Invalid newer releases are skipped.'

    # Installed versions.
    $script:pages = @{ 1 = @($alpha, $stable) }
    foreach ($invalid in @($null, '', '0.4.950', '0.4.0950.1', 'garbage', 42))
    {
        Invoke-Run -Arguments @{ Channel = 'Stable'; Reinstall = $true } -Entries @{ Registry64 = @{ DisplayVersion = $invalid } }
        Assert ($script:failure -match 'Cannot determine the installed' -and (Get-Calls) -ceq "${list}1`ninstalled") 'Unknown installed version refuses installation.'
    }
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Entries @{ Registry32 = @{} }
    Assert ($script:failure -match 'Cannot determine the installed' -and (Get-Calls) -ceq "${list}1`ninstalled") 'Missing DisplayVersion in the alternate view is not a fresh install.'
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Installed '0.4.931.1' -Entries @{ Registry32 = @{ DisplayVersion = '0.4.950.1' } }
    Assert ($script:failure -match 'Cannot determine the installed' -and (Get-Calls) -ceq "${list}1`ninstalled") 'Conflicting uninstall entries prevent setup.'
    Invoke-Run -Arguments @{ Channel = 'Stable' } -FailurePoint Registry
    Assert ($script:failure -match 'Access denied' -and (Get-Calls) -ceq "${list}1`ninstalled") 'Registry read errors stop installation.'
    foreach ($interactive in @($false, $true))
    {
        # The newest stable build is installed: nothing to do, unless asked to reinstall.
        Invoke-Run -Arguments @{ Channel = 'Stable' } -Interactive $interactive -Installed ([version]'0.4.932.1')
        Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`ninstalled" -and $script:lines -contains 'QueueCache 0.4.932.1 is already the newest stable build.' -and
            $script:lines -contains 'Nothing was changed.') 'An installed newest stable build is left alone.'
        Invoke-Run -Arguments @{ Channel = 'Stable'; Reinstall = $true } -Interactive $interactive -Installed ([version]'0.4.932.1')
        if ($interactive)
        {
            Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`ninstalled`n$(Get-Install '0.4.932.1')" -and $script:lines -contains 'Reinstalling QueueCache 0.4.932.1.') '-Reinstall repeats the installed newest build.'
        }
        else
        {
            Assert ($script:failure -match 'requires an interactive session' -and (Get-Calls) -ceq "${list}1`ninstalled") 'Reinstall cannot authorize unattended elevation.'
        }
        # An installed alpha build newer than the newest stable build: never downgraded, even with -Reinstall.
        Invoke-Run -Arguments @{ Channel = 'Stable'; Reinstall = $true } -Interactive $interactive -Installed ([version]'0.4.940.1')
        Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`ninstalled" -and @($script:lines | Where-Object { $_ -match 'No newer stable build exists' }).Count -eq 1) 'An installed newer build is never downgraded.'
        Invoke-Run -Arguments @{ Channel = 'IncludeBeta' } -Interactive $interactive -Installed ([version]'0.4.941.1')
        Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`n${list}1`ninstalled" -and @($script:lines | Where-Object { $_ -match 'newer than every published build' }).Count -eq 1) 'A version newer than every build is kept.'
    }
    # A test-signed installation of the Stable version (from the same CI run) is replaced, interactively only.
    $script:pages = @{ 1 = @($alpha, $stable) }
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Installed ([version]'0.4.932.1') -InstalledSigning 'lab'
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`ninstalled`n$(Get-Install '0.4.932.1')" -and
        $script:lines -contains 'QueueCache 0.4.932.1 is installed as a test-signed build. Installing QueueCache 0.4.932.1, the Microsoft-signed build of the same version.') 'A test-signed installation of the Stable version is replaced.'
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Interactive $false -Installed ([version]'0.4.932.1') -InstalledSigning 'lab'
    Assert ($script:failure -match 'requires an interactive session' -and (Get-Calls) -ceq "${list}1`ninstalled") 'Unattended, the switch to the signed build stops before download.'
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Installed ([version]'0.4.932.1') -InstalledSigning ''
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`ninstalled" -and $script:lines -contains 'QueueCache 0.4.932.1 is already the newest stable build.') 'An installation of unknown signing is left alone.'
    $script:pages = @{ 1 = @($alpha, $stable) }
    # Interactive without -Channel: the result stays on screen, and the installed version can be repeated.
    Invoke-Run -Answers @(0) -Installed ([version]'0.4.940.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`nask Update QueueCache`n${list}1`ninstalled`nwait") 'An interactive run waits before closing when nothing is installed.'
    Invoke-Run -Answers @(2, 0) -Installed ([version]'0.4.940.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`nask Update QueueCache`n${list}1`ninstalled`nask Reinstall?" -and $script:lines -contains 'Nothing was changed.' -and
        $script:questions[1].Default -eq 0 -and ($script:questions[1].Labels -join '|') -ceq '&Close|&Reinstall') 'Reinstalling is offered, Close by default.'
    Invoke-Run -Answers @(2, 1) -Installed ([version]'0.4.940.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "signing`nask Update QueueCache`n${list}1`ninstalled`nask Reinstall?`n$(Get-Install '0.4.940.1-alpha-feature-x')" -and
        $script:lines -contains 'Reinstalling QueueCache 0.4.940.1 (alpha build, tag 0.4.940.1-alpha-feature-x).') 'Reinstall repeats the installed build.'

    # The existing safety checks: one installer asset, exact URL, digest, checksum, installer result.
    $script:pages = @{ 1 = @(New-Release '0.4.932.1' $false -Assets 0 -Production) }
    Invoke-Run -Arguments @{ Channel = 'Stable' }
    Assert ($script:failure -ceq 'Release does not contain exactly one supported installer.' -and (Get-Calls) -ceq "${list}1`ninstalled") 'A release without the installer fails.'
    $script:pages = @{ 1 = @(New-Release '0.4.932.1' $false -Assets 2 -Production) }
    Invoke-Run -Arguments @{ Channel = 'Stable' }
    Assert ($script:failure -ceq 'Release does not contain exactly one supported installer.' -and (Get-Calls) -ceq "${list}1`ninstalled") 'Two installers fail.'
    $script:pages = @{ 1 = @(New-Release '0.4.932.1' $false -Version '0.4.931.1' -Production) }
    Invoke-Run -Arguments @{ Channel = 'Stable' }
    Assert ($script:failure -ceq 'Release does not contain exactly one supported installer.') 'Another version''s installer fails.'
    $badReleases = @(
        New-Release '0.4.932.1' $false -Production -Url 'https://example.invalid/QueueCache-0.4.932.1-setup.exe'
        New-Release '0.4.932.1' $false -Production -Url 'https://github.com/devedse/QueueCache/releases/download/0.4.932.1/queuecache-0.4.932.1-setup.exe'
        New-Release '0.4.932.1' $false -Production -Digest 'sha1:0000000000000000000000000000000000000000'
        New-Release '0.4.932.1' $false -Production -Digest "sha256:$($payloadHash.Substring(1))"
        New-Release '0.4.932.1' $false -Production -Digest ' '
    )
    foreach ($release in $badReleases)
    {
        $script:pages = @{ 1 = @($release) }
        Invoke-Run -Arguments @{ Channel = 'Stable' }
        Assert ($script:failure -ceq 'Invalid installer URL or missing SHA-256 digest.' -and (Get-Calls) -ceq "${list}1`ninstalled") 'A wrong URL or digest fails before downloading.'
    }
    $script:pages = @{ 1 = @(New-Release '0.4.932.1' $false -Production -Digest "sha256:$('0' * 64)") }
    Invoke-Run -Arguments @{ Channel = 'Stable' }
    Assert ($script:failure -ceq 'Checksum mismatch. Installer will not run.' -and (Get-Calls) -ceq "${list}1`ninstalled`ndownload https://github.com/devedse/QueueCache/releases/download/0.4.932.1/QueueCache-0.4.932.1-setup.exe") 'A checksum mismatch never runs the installer.'
    $script:pages = @{ 1 = @(New-Release '0.4.932.1' $false -Production -Digest "sha256:$($payloadHash.ToUpperInvariant())") }
    Invoke-Run -Arguments @{ Channel = 'Stable' }
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`ninstalled`n$(Get-Install '0.4.932.1')") 'The digest compares without case.'
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Offline
    Assert ($script:failure -match 'could not be resolved' -and (Get-Calls) -ceq "${list}1") 'Offline: fails, nothing downloaded.'
    $script:pages = @{ 1 = @($stable) }
    Invoke-Run -Arguments @{ Channel = 'Stable' } -FailurePoint Download
    Assert ($script:failure -match 'Interrupted download' -and (Get-Calls) -notmatch 'launch') 'Partial download fails before launch.'
    Invoke-Run -Arguments @{ Channel = 'Stable' } -FailurePoint Launch
    Assert ($script:failure -match 'Elevation cancelled' -and (Get-Calls) -ceq "${list}1`ninstalled`n$(Get-Install '0.4.932.1')") 'Launch failure is reported.'
    Invoke-Run -Arguments @{ Channel = 'Stable' } -ExitCode $null
    Assert ($script:failure -match 'did not report an exit code') 'No installer exit code is a failure.'
    Invoke-Run -Arguments @{ Channel = 'Stable' } -ExitCode 101
    Assert ($script:failure -match '^Driver setup failed \(installer code 101\)' -and (Get-Calls) -ceq "${list}1`ninstalled`n$(Get-Install '0.4.932.1')") 'A failed installer fails the update.'
    Invoke-Run -Arguments @{ Channel = 'Stable' } -ExitCode 3010
    Assert ($null -eq $script:failure -and $script:lines[$script:lines.Count - 1] -ceq 'Installer finished.') 'A pending restart is success.'
    # Every download went to its own new folder in the temporary directory.
    $temp = [IO.Path]::GetTempPath()
    $folders = @($script:downloads | ForEach-Object { Split-Path $_ -Parent } | Sort-Object -Unique)
    Assert ($folders.Count -eq $script:downloads.Count -and @($folders | Where-Object { (Split-Path $_ -Parent).TrimEnd('\', '/') -ne $temp.TrimEnd('\', '/') -or (Split-Path $_ -Leaf) -cnotmatch '^QueueCache-Update-[0-9a-f]{32}$' }).Count -eq 0) 'Each download has its own temporary folder.'
}
finally
{
    foreach ($download in $script:downloads)
    {
        Remove-Item -LiteralPath (Split-Path $download -Parent) -Recurse -Force -ErrorAction SilentlyContinue
    }
}
Write-Host "Updater channel checks passed on PowerShell $($PSVersionTable.PSVersion). Nothing was downloaded or installed."
