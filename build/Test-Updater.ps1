#Requires -Version 5.1
# Update channels (stabilization R14a): which build Update QueueCache installs, and when it asks, on
# synthetic GitHub release lists. The updater's own functions run with the release list, the download,
# the installed version, the console and the installer launch replaced; it never contacts GitHub,
# downloads or runs an installer, reads the registry or waits for input.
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

# -Channel accepts Stable and IncludeBeta in any case and nothing else; without it, the run decides.
$parameters = [scriptblock]::Create($updaterAst.ParamBlock.Extent.Text + "`n" + '[pscustomobject]@{ Channel = $Channel; Reinstall = [bool]$Reinstall; Bound = @($PSBoundParameters.Keys) -join '','' }')
foreach ($value in @('Stable', 'IncludeBeta', 'stable', 'INCLUDEBETA'))
{
    $bound = & $parameters -Channel $value
    if ($bound.Channel -cne $value -or $bound.Bound -cne 'Channel' -or $bound.Reinstall)
    {
        throw "-Channel $value was not accepted."
    }
}
foreach ($value in @('Beta', 'Bogus', 'Stable only', 'IncludeBeta '))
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
function New-Release([string]$Tag, $Prerelease, $Draft = $false, [int]$Assets = 1, [string]$Version, [string]$Url, [string]$Digest)
{
    if (-not $Version)
    {
        $Version = ($Tag -split '-', 2)[0]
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
    return [pscustomobject]@{ tag_name = $Tag; draft = $Draft; prerelease = $Prerelease; assets = $files }
}
function New-Betas([int]$Count, [int]$From)
{
    return @(for ($i = 0; $i -lt $Count; $i++)
        {
            New-Release "0.4.$($From - $i).1-branch-$i" $true
        })
}

# Releases: candidates and malformed entries.
$stable = New-Release '0.4.932.1' $false
$beta = New-Release '0.4.940.1-feature-x' $true
$candidates = @(ConvertTo-UpdateCandidate @($stable, $beta))
Assert ($candidates.Count -eq 2 -and $candidates[0].Version -eq [version]'0.4.932.1' -and -not $candidates[0].Beta -and $null -eq $candidates[0].Branch -and
    $candidates[1].Version -eq [version]'0.4.940.1' -and $candidates[1].Beta -and $candidates[1].Branch -ceq 'feature-x' -and $candidates[1].Tag -ceq '0.4.940.1-feature-x') 'A stable release and a beta pre-release are both candidates.'
$rejected = @(
    New-Release '0.4.950.1' $true                    # a stable tag marked pre-release
    New-Release '0.4.951.1-feature-x' $false         # a branch tag not marked pre-release
    New-Release '0.4.952.1' $false -Draft $true      # drafts
    New-Release '0.4.953.1-feature-x' $true -Draft $true
    New-Release '0.4.954.1' $false -Draft $null      # metadata missing or of the wrong type
    New-Release '0.4.955.1' $false -Draft 'false'
    New-Release '0.4.956.1' $null
    New-Release '0.4.957.1' 'false'
    New-Release '0.4.958.1-x' 'true'
    New-Release 'v0.4.959.1' $false                  # malformed tags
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
# '0.4.969.1--' is a valid branch tag (slug '-'); everything else is skipped.
Assert ($accepted.Count -eq 1 -and $accepted[0].Tag -ceq '0.4.969.1--' -and $accepted[0].Branch -ceq '-') "Only valid, consistent releases are candidates (got $(@($accepted | ForEach-Object { $_.Tag }) -join ', '))."
Assert (@(ConvertTo-UpdateCandidate $null).Count -eq 0 -and @(ConvertTo-UpdateCandidate @()).Count -eq 0) 'No releases, no candidates.'

# Channels: newer beta versus older stable, newer stable, ties, numeric order, only betas.
function Select-Tag($Releases, [string]$Channel)
{
    $selected = Select-UpdateCandidate @(ConvertTo-UpdateCandidate $Releases) $Channel
    if ($selected)
    {
        return $selected.Tag
    }
    return $null
}
Assert ((Select-Tag @($beta, $stable) 'Stable') -ceq '0.4.932.1') 'Stable ignores a newer beta.'
Assert ((Select-Tag @($beta, $stable) 'IncludeBeta') -ceq '0.4.940.1-feature-x') 'IncludeBeta takes a newer beta.'
$newerStable = New-Release '0.4.945.1' $false
Assert ((Select-Tag @($beta, $newerStable, $stable) 'Stable') -ceq '0.4.945.1' -and (Select-Tag @($beta, $newerStable, $stable) 'IncludeBeta') -ceq '0.4.945.1') 'Both channels take a newer stable build.'
$tie = @((New-Release '0.4.950.1-zzz' $true), (New-Release '0.4.950.1' $false), (New-Release '0.4.950.1-aaa' $true))
Assert ((Select-Tag $tie 'IncludeBeta') -ceq '0.4.950.1' -and (Select-Tag $tie 'Stable') -ceq '0.4.950.1') 'On a tie the stable build wins.'
$betaTie = @((New-Release '0.4.950.1-zzz' $true), (New-Release '0.4.950.1-aaa' $true))
Assert ((Select-Tag $betaTie 'IncludeBeta') -ceq '0.4.950.1-aaa' -and (Select-Tag @($betaTie[1], $betaTie[0]) 'IncludeBeta') -ceq '0.4.950.1-aaa') 'Tied betas are ordered by tag, whatever the list order.'
$numeric = @((New-Release '0.4.999.1' $false), (New-Release '0.4.1000.1' $false), (New-Release '0.4.932.9' $false), (New-Release '0.4.932.10' $false))
Assert ((Select-Tag $numeric 'Stable') -ceq '0.4.1000.1' -and (Select-Tag @($numeric[2], $numeric[3]) 'Stable') -ceq '0.4.932.10') 'Versions sort numerically.'
Assert ($null -eq (Select-Tag @($beta) 'Stable') -and (Select-Tag @($beta) 'IncludeBeta') -ceq '0.4.940.1-feature-x') 'Stable finds nothing among betas and never broadens.'
Assert ((Select-Tag @((New-Release '0.4.990.1' $true), $stable) 'IncludeBeta') -ceq '0.4.932.1') 'A newer inconsistent release is skipped, not taken.'
$unknownChannel = $false
try
{
    $null = Select-UpdateCandidate $candidates 'Beta'
}
catch
{
    $unknownChannel = $_.Exception.Message -match 'Unknown update channel'
}
Assert $unknownChannel 'An unknown channel is refused.'

# Decisions: installed versions older, equal, newer; never a downgrade.
$stableCandidate = @(ConvertTo-UpdateCandidate $stable)[0]
$betaCandidate = @(ConvertTo-UpdateCandidate $beta)[0]
$decision = Get-UpdateDecision $stableCandidate $null 'Stable'
Assert ($decision.Action -ceq 'Install' -and $decision.Message -match 'No installed QueueCache version found') 'Nothing installed: install.'
$decision = Get-UpdateDecision $stableCandidate ([version]'0.4.931.2') 'Stable'
Assert ($decision.Action -ceq 'Install' -and $decision.Message -ceq 'Updating QueueCache 0.4.931.2 to QueueCache 0.4.932.1, the newest stable build.') 'An older installed version is updated.'
$decision = Get-UpdateDecision $betaCandidate ([version]'0.4.932.1') 'IncludeBeta'
Assert ($decision.Action -ceq 'Install' -and $decision.Message -ceq 'Updating QueueCache 0.4.932.1 to QueueCache 0.4.940.1 (beta build, tag 0.4.940.1-feature-x), the newest build, beta builds included.') 'A beta update names its tag.'
$decision = Get-UpdateDecision $stableCandidate ([version]'0.4.932.1') 'Stable'
Assert ($decision.Action -ceq 'Current' -and $decision.Message -ceq 'QueueCache 0.4.932.1 is already the newest stable build.') 'The installed newest stable build is current.'
$decision = Get-UpdateDecision $betaCandidate ([version]'0.4.940.1') 'IncludeBeta'
Assert ($decision.Action -ceq 'Current' -and $decision.Message -ceq 'QueueCache 0.4.940.1 is already the newest build, beta builds included.') 'The installed newest beta is current.'
$decision = Get-UpdateDecision $stableCandidate ([version]'0.4.940.1') 'Stable'
Assert ($decision.Action -ceq 'Newer' -and $decision.Message -match 'No newer stable build exists' -and $decision.Message -match 'never installs an older version' -and
    $decision.Message -match 'Include beta builds \(-Channel IncludeBeta\)') 'An installed beta newer than the newest stable build is kept.'
$decision = Get-UpdateDecision $betaCandidate ([version]'0.4.941.1') 'IncludeBeta'
Assert ($decision.Action -ceq 'Newer' -and $decision.Message -match 'newer than every published build' -and $decision.Message -match 'never installs an older version') 'A version newer than every build is kept.'

# The channel question: three answers, Stable only first and the default.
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
foreach ($answer in @(@(0, 'Stable'), @(1, 'IncludeBeta'), @(2, $null), @(-1, $null)))
{
    $script:answers.Enqueue($answer[0])
    $channel = Read-UpdateChannel
    Assert ($channel -ceq $answer[1]) "Answer $($answer[0]) must mean '$($answer[1])'."
}
$question = $script:questions[0]
Assert ($question.Default -eq 0 -and ($question.Labels -join '|') -ceq '&Stable only|Include &beta builds|&Cancel' -and
    $question.Message -match 'Beta builds are newer test builds from development branches') 'The question offers Stable only (default), Include beta builds and Cancel, and says what beta builds are.'

# Whole runs on a mocked GitHub, download, installed version and installer.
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
$script:downloads = @()
function Invoke-Run([object[]]$Answers = @(), [bool]$Interactive = $true, $Installed = $null, $ExitCode = 0,
    [hashtable]$Arguments = @{}, [switch]$Offline, [switch]$Bytes, [hashtable]$Links = @{}, [hashtable]$Entries = @{}, [string]$FailurePoint)
{
    $script:calls = New-Object Collections.ArrayList
    $script:lines = New-Object Collections.ArrayList
    $script:questions = New-Object Collections.ArrayList
    $script:answers = New-Object Collections.Queue
    foreach ($answer in $Answers)
    {
        $script:answers.Enqueue($answer)
    }
    $script:interactive = $Interactive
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
try
{
    $script:pages = @{ 1 = @($beta, $stable) }
    # Interactive: Stable only installs the newest stable build, the beta is ignored.
    Invoke-Run -Answers @(0) -Installed ([version]'0.4.930.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "ask Update QueueCache`n${list}1`ninstalled`n$(Get-Install '0.4.932.1')") 'Stable only installs the newest stable build.'
    Assert ($script:lines -contains 'Updating QueueCache 0.4.930.1 to QueueCache 0.4.932.1, the newest stable build.' -and $script:lines -contains 'Downloading QueueCache 0.4.932.1...') 'The run names the selected version.'
    # Include beta builds installs the newer beta and names its tag.
    Invoke-Run -Answers @(1) -Installed ([version]'0.4.932.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "ask Update QueueCache`n${list}1`ninstalled`n$(Get-Install '0.4.940.1-feature-x')") 'Include beta builds installs the newer beta.'
    Assert ($script:lines -contains 'Downloading QueueCache 0.4.940.1 (beta build 0.4.940.1-feature-x)...') 'A beta download names its tag.'
    # Cancel changes nothing and is not a failure.
    Invoke-Run -Answers @(2) -Installed ([version]'0.4.930.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq 'ask Update QueueCache' -and $script:lines -contains 'Update cancelled. Nothing was changed.') 'Cancel changes nothing.'
    # No interactive setup or elevation when unattended, even with an explicit channel.
    Invoke-Run -Interactive $false -Installed ([version]'0.4.930.1')
    Assert ($script:failure -match '0.4.932.1 requires an interactive session' -and (Get-Calls) -ceq "${list}1`ninstalled" -and $script:lines[0] -match 'only stable builds') 'Unattended defaults to Stable and refuses setup.'
    Invoke-Run -Arguments @{ NonInteractive = $true }
    Assert ($script:failure -match 'requires an interactive session' -and (Get-Calls) -ceq "${list}1`ninstalled") 'Explicit unattended mode overrides the console.'
    Invoke-Run -Arguments @{ Channel = 'IncludeBeta' } -Interactive $false
    Assert ($script:failure -match '0.4.940.1-feature-x.*requires an interactive session' -and (Get-Calls) -ceq "${list}1`ninstalled") 'Unattended IncludeBeta refuses setup.'
    # -Channel answers the question in any session, in any case.
    Invoke-Run -Arguments @{ Channel = 'includebeta' } -Installed ([version]'0.4.930.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`ninstalled`n$(Get-Install '0.4.940.1-feature-x')") '-Channel IncludeBeta does not ask.'
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Interactive $false
    Assert ($script:failure -match 'requires an interactive session' -and (Get-Calls) -ceq "${list}1`ninstalled") 'Unattended Stable refuses a fresh install.'
    Invoke-Run -Arguments @{ Channel = 'Beta' } -Interactive $false
    Assert ($script:failure -match 'Stable or IncludeBeta' -and (Get-Calls) -ceq '') 'An unknown channel fails before anything is read.'

    # Pagination: a first page of 100 betas.
    $script:pages = @{ 1 = (New-Betas 100 1100); 2 = @((New-Betas 50 1000) + $stable) }
    Invoke-Run -Answers @(0)
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "ask Update QueueCache`n${list}1`n${list}2`ninstalled`n$(Get-Install '0.4.932.1')") 'Stable reads on past a page of betas.'
    Invoke-Run -Answers @(1)
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "ask Update QueueCache`n${list}1`n${list}2`ninstalled`n$(Get-Install '0.4.1100.1-branch-0')") 'IncludeBeta keeps the higher first-page build after searching both pages.'
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Bytes
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`n${list}2`ninstalled`n$(Get-Install '0.4.932.1')") 'Byte and text responses read the same.'
    # Continue on short pages with next links, constructing every URL locally.
    $next = '<https://example.invalid/untrusted?page=99>; rel="next"'
    $last = '<https://example.invalid/last>; rel="last"'
    $script:pages = @{ 1 = @($stable); 2 = @($tie[0]); 3 = @($tie[1]) }
    $links = @{ 1 = "$last, $next"; 2 = @('<https://example.invalid/another>; rel=next', $last); 3 = $last }
    foreach ($channel in @('Stable', 'IncludeBeta'))
    {
        Invoke-Run -Arguments @{ Channel = $channel } -Links $links
        Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`n${list}2`n${list}3`ninstalled`n$(Get-Install '0.4.950.1')") "$channel finds a later higher version and prefers Stable on a cross-page tie."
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
    $script:pages[20] = New-Betas 100 2000
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Links $links
    Assert ($script:failure -match 'incomplete after 20 pages' -and $script:calls.Count -eq 20) 'Full last page without a link also fails closed.'
    $script:pages[20] = @($newerStable)
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Links $links
    Assert ($null -eq $script:failure -and (Get-Calls).EndsWith("${list}20`ninstalled`n$(Get-Install '0.4.945.1')")) 'A final short page at the limit completes the search.'
    # The list ends early (a short page or an empty one).
    $script:pages = @{ 1 = @($beta) }
    Invoke-Run -Arguments @{ Channel = 'Stable' }
    Assert ($script:failure -match '^No published stable' -and (Get-Calls) -ceq "${list}1") 'A short page ends the list.'
    $script:pages = @{ 1 = (New-Betas 100 1100); 2 = @() }
    foreach ($bytes in @($false, $true))
    {
        Invoke-Run -Arguments @{ Channel = 'Stable' } -Bytes:$bytes
        Assert ($script:failure -match '^No published stable' -and (Get-Calls) -ceq "${list}1`n${list}2") 'An empty page ends the list.'
    }
    $script:pages = @{ 1 = @() }
    Invoke-Run -Arguments @{ Channel = 'IncludeBeta' }
    Assert ($script:failure -ceq 'No published QueueCache installer release found.' -and (Get-Calls) -ceq "${list}1") 'No release at all fails.'
    # A malformed response is no release.
    $script:pages = @{ 1 = @([pscustomobject]@{ message = 'Not Found' }) }
    Invoke-Run -Arguments @{ Channel = 'IncludeBeta' } -Bytes
    Assert ($script:failure -ceq 'No published QueueCache installer release found.') 'A malformed response fails.'
    # A single release (PowerShell 7 returns the object itself).
    $script:pages = @{ 1 = @($stable) }
    Invoke-Run -Arguments @{ Channel = 'Stable' } -Bytes
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`ninstalled`n$(Get-Install '0.4.932.1')") 'A one-release page reads.'
    # Drafts, malformed tags and inconsistent metadata are skipped, even when newer.
    $script:pages = @{ 1 = @((New-Release '0.4.999.1' $false -Draft $true), (New-Release '0.4.998.1' $true), (New-Release '0.4.997.1-x' $false), (New-Release 'v0.4.996.1' $false), $stable) }
    Invoke-Run -Arguments @{ Channel = 'IncludeBeta' }
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`ninstalled`n$(Get-Install '0.4.932.1')") 'Invalid newer releases are skipped.'

    # Installed versions.
    $script:pages = @{ 1 = @($beta, $stable) }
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
        # An installed beta newer than the newest stable build: never downgraded, even with -Reinstall.
        Invoke-Run -Arguments @{ Channel = 'Stable'; Reinstall = $true } -Interactive $interactive -Installed ([version]'0.4.940.1')
        Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`ninstalled" -and @($script:lines | Where-Object { $_ -match 'No newer stable build exists' }).Count -eq 1) 'An installed newer beta is never downgraded.'
        Invoke-Run -Arguments @{ Channel = 'IncludeBeta' } -Interactive $interactive -Installed ([version]'0.4.941.1')
        Assert ($null -eq $script:failure -and (Get-Calls) -ceq "${list}1`ninstalled") 'A version newer than every build is kept.'
    }
    # Interactive without -Channel: the result stays on screen, and the installed version can be repeated.
    Invoke-Run -Answers @(0) -Installed ([version]'0.4.940.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "ask Update QueueCache`n${list}1`ninstalled`nwait") 'An interactive run waits before closing when nothing is installed.'
    Invoke-Run -Answers @(1, 0) -Installed ([version]'0.4.940.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "ask Update QueueCache`n${list}1`ninstalled`nask Reinstall?" -and $script:lines -contains 'Nothing was changed.' -and
        $script:questions[1].Default -eq 0 -and ($script:questions[1].Labels -join '|') -ceq '&Close|&Reinstall') 'Reinstalling is offered, Close by default.'
    Invoke-Run -Answers @(1, 1) -Installed ([version]'0.4.940.1')
    Assert ($null -eq $script:failure -and (Get-Calls) -ceq "ask Update QueueCache`n${list}1`ninstalled`nask Reinstall?`n$(Get-Install '0.4.940.1-feature-x')") 'Reinstall repeats the installed build.'

    # The existing safety checks: one installer asset, exact URL, digest, checksum, installer result.
    $script:pages = @{ 1 = @(New-Release '0.4.932.1' $false -Assets 0) }
    Invoke-Run -Arguments @{ Channel = 'Stable' }
    Assert ($script:failure -ceq 'Release does not contain exactly one supported installer.' -and (Get-Calls) -ceq "${list}1`ninstalled") 'A release without the installer fails.'
    $script:pages = @{ 1 = @(New-Release '0.4.932.1' $false -Assets 2) }
    Invoke-Run -Arguments @{ Channel = 'Stable' }
    Assert ($script:failure -ceq 'Release does not contain exactly one supported installer.' -and (Get-Calls) -ceq "${list}1`ninstalled") 'Two installers fail.'
    $script:pages = @{ 1 = @(New-Release '0.4.932.1' $false -Version '0.4.931.1') }
    Invoke-Run -Arguments @{ Channel = 'Stable' }
    Assert ($script:failure -ceq 'Release does not contain exactly one supported installer.') 'Another version''s installer fails.'
    $badReleases = @(
        New-Release '0.4.932.1' $false -Url 'https://example.invalid/QueueCache-0.4.932.1-setup.exe'
        New-Release '0.4.932.1' $false -Url 'https://github.com/devedse/QueueCache/releases/download/0.4.932.1/queuecache-0.4.932.1-setup.exe'
        New-Release '0.4.932.1' $false -Digest 'sha1:0000000000000000000000000000000000000000'
        New-Release '0.4.932.1' $false -Digest "sha256:$($payloadHash.Substring(1))"
        New-Release '0.4.932.1' $false -Digest ' '
    )
    foreach ($release in $badReleases)
    {
        $script:pages = @{ 1 = @($release) }
        Invoke-Run -Arguments @{ Channel = 'Stable' }
        Assert ($script:failure -ceq 'Invalid installer URL or missing SHA-256 digest.' -and (Get-Calls) -ceq "${list}1`ninstalled") 'A wrong URL or digest fails before downloading.'
    }
    $script:pages = @{ 1 = @(New-Release '0.4.932.1' $false -Digest "sha256:$('0' * 64)") }
    Invoke-Run -Arguments @{ Channel = 'Stable' }
    Assert ($script:failure -ceq 'Checksum mismatch. Installer will not run.' -and (Get-Calls) -ceq "${list}1`ninstalled`ndownload https://github.com/devedse/QueueCache/releases/download/0.4.932.1/QueueCache-0.4.932.1-setup.exe") 'A checksum mismatch never runs the installer.'
    $script:pages = @{ 1 = @(New-Release '0.4.932.1' $false -Digest "sha256:$($payloadHash.ToUpperInvariant())") }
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
