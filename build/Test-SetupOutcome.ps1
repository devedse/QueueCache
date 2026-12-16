#Requires -Version 5.1
# Driver-setup failure contract (stabilization R8): after a failed driver setup, Setup must offer no
# restart and exit with a code the updater explains. Inno Setup cannot run here, so QueueCache.iss is
# checked as text; the updater's explanation runs for real on mocked installer results. Never runs an
# installer, the updater or driver setup.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
function Read-Text([string]$Path)
{
    # A Windows checkout may have CRLF line endings.
    return (Get-Content -LiteralPath (Join-Path $root $Path) -Raw) -replace "`r`n", "`n"
}
$setup = Read-Text 'packaging/QueueCache.iss'
$installer = Read-Text 'packaging/Install-Driver.ps1'
$development = Read-Text 'docs/DEVELOPMENT.md'
# The body of one [Code] routine: nested blocks are indented, so its own "end;" is the first at column 0.
function Get-Routine([string]$Declaration)
{
    $match = [regex]::Match($setup, '(?ms)^' + [regex]::Escape($Declaration) + '\n(.*?)^end;')
    if (-not $match.Success)
    {
        throw "QueueCache.iss has no $Declaration"
    }
    return $match.Groups[1].Value
}

# Setup's exit codes for a failed driver setup: distinct, documented, and none Inno Setup uses itself
# (0-8) or Windows tools read as a restart (1641, 3010).
$codes = [ordered]@{ DriverSetupFailedExitCode = 101; DriverRollbackFailedExitCode = 105; DriverSetupUnknownExitCode = 109 }
foreach ($name in @($codes.Keys))
{
    $match = [regex]::Match($setup, "(?m)^\s+$name = (\d+);")
    if (-not $match.Success -or [int]$match.Groups[1].Value -ne $codes[$name] -or $development -notmatch "(?m)^\| $($codes[$name]) \|")
    {
        throw "QueueCache.iss must define $name = $($codes[$name]), as docs/DEVELOPMENT.md documents."
    }
}
if (@($codes.Values | Sort-Object -Unique).Count -ne 3 -or @($codes.Values | Where-Object { $_ -le 8 -or $_ -in @(1641, 3010) }).Count)
{
    throw 'Driver setup exit codes must be distinct from each other, from Inno Setup''s and from restart codes.'
}

# Inno Setup calls NeedRestart during installation, before ssPostInstall, so driver setup has to run
# from the last [Files] entry (every file in place) and nowhere else.
$files = [regex]::Match($setup, '(?ms)^\[Files\]\n(.*?)(?=^\[)').Groups[1].Value
$entries = @($files -split "`n" | Where-Object { $_ -match '^Source:' })
$driverSetup = Get-Routine 'procedure SetUpDriver();'
if ($entries[-1] -notmatch '^Source: "Install-Driver\.ps1"; DestDir: "\{app\}\\setup"; Flags: ignoreversion; AfterInstall: SetUpDriver$' -or
    @($entries | Where-Object { $_ -match 'AfterInstall|BeforeInstall' }).Count -ne 1 -or $setup -match 'procedure CurStepChanged' -or
    ([regex]::Matches($setup, 'RunDriverSetup\(False, ')).Count -ne 1 -or $driverSetup -notmatch 'RunDriverSetup\(False, Code\)')
{
    throw 'Driver setup must run once, from the AfterInstall of the last [Files] entry, before Setup asks NeedRestart.'
}
# From then on a cancel would roll back files the new registration relies on.
$cancel = $driverSetup.IndexOf('WizardForm.CancelButton.Enabled := False;')
if ($cancel -lt 0 -or $cancel -gt $driverSetup.IndexOf('RunDriverSetup(False, Code)'))
{
    throw 'SetUpDriver must disable Cancel before it starts driver setup.'
}

# One outcome drives the restart, the exit code and the last page; it starts unknown (fails closed).
if ((Get-Routine 'function InitializeSetup(): Boolean;') -notmatch 'DriverSetupExitCode := DriverSetupUnknownExitCode;' -or
    (Get-Routine 'function DriverSetupSucceeded(): Boolean;') -notmatch '(?m)^  Result := DriverSetupExitCode = 0;$' -or
    (Get-Routine 'function NeedRestart(): Boolean;') -notmatch '(?m)^begin\n  Result := DriverSetupSucceeded\(\) and DriverRestartRequired;\n$' -or
    (Get-Routine 'function GetCustomSetupExitCode(): Integer;') -notmatch '(?m)^begin\n  Result := DriverSetupExitCode;\n$' -or
    (Get-Routine 'procedure CurPageChanged(CurPageID: Integer);') -notmatch '\(CurPageID = wpFinished\) and not DriverSetupSucceeded\(\)')
{
    throw 'NeedRestart, the exit code and the last page must all follow the driver setup outcome.'
}
# Every Install-Driver.ps1 exit code is mapped explicitly; any other result, including a failed
# start, is unknown and never reported as a kept or restored registration.
$tokens = $null; $errors = $null
$installerAst = [Management.Automation.Language.Parser]::ParseInput($installer, [ref]$tokens, [ref]$errors)
if ($errors.Count)
{
    throw ($errors | Out-String)
}
$exits = @($installerAst.FindAll({ param($node) $node -is [Management.Automation.Language.ExitStatementAst] }, $true) |
        ForEach-Object { "$($_.Pipeline)" } | Sort-Object -Unique)
if (($exits -join ',') -cne '0,1,3010,41,5')
{
    throw "Install-Driver.ps1 exit codes changed ($($exits -join ', ')); map each in SetUpDriver and Update-QueueCache.ps1."
}
$branches = [ordered]@{
    Started = '(?s)if not RunDriverSetup\(False, Code\) then\n  begin\n(.*?)\n  end\n  else\n'
    Succeeded = '(?s)if \(Code = 0\) or \(Code = 3010\) then\n    begin\n      DriverRestartRequired := Code = 3010;\n      DriverSetupExitCode := 0;\n    end\n    else if Code = 41 then'
    Kept = '(?s)else if Code = 41 then\n    begin\n      DriverSetupExitCode := DriverSetupFailedExitCode;\n(.*?)\n    end'
    RollbackFailed = '(?s)else if Code = 5 then\n    begin\n      DriverSetupExitCode := DriverRollbackFailedExitCode;\n(.*?)\n    end'
    Unknown = '(?s)\n    else\n    begin\n(?:      //[^\n]*\n)?      DriverSetupExitCode := DriverSetupUnknownExitCode;\n(.*?)\n    end;\n  end;'
}
$text = @{}
foreach ($branch in @($branches.Keys))
{
    $match = [regex]::Match($driverSetup, $branches[$branch])
    if (-not $match.Success)
    {
        throw "SetUpDriver does not handle the $branch case as expected."
    }
    $text[$branch] = $match.Groups[1].Value
}
if ($text.Started -notmatch 'DriverSetupExitCode := DriverSetupUnknownExitCode;' -or ([regex]::Matches($driverSetup, 'DriverSetupExitCode := ')).Count -ne 5)
{
    throw 'A driver setup that could not start must be reported as unknown.'
}
# Failure guidance names the log folder, and where the registration may be broken, says not to
# restart and names the recovery tool. Only the script's own exit 41 may claim the old registration.
if ($driverSetup -notmatch "Logs := ExpandConstant\('\{commonappdata\}\\QueueCache\\Logs'\);" -or
    $driverSetup -notmatch "Recovery := ExpandConstant\('\{app\}\\setup\\Recover-Registration\.ps1'\);" -or
    $text.Kept -notmatch "\+ Logs \+" -or $text.Kept -notmatch 'before activation or verified the previous driver registration' -or
    $driverSetup -match 'Code = 1 then|same storage filter as before')
{
    throw 'Driver setup failure messages must name the log folder and recovery tool.'
}
foreach ($branch in @('RollbackFailed', 'Unknown'))
{
    if ($text[$branch] -notmatch 'Do not restart' -or $text[$branch] -notmatch '\+ Logs \+' -or $text[$branch] -notmatch '\+ Recovery \+' -or
        $text[$branch] -match 'same storage filter as before|restored' -or $text[$branch] -notmatch 'Critical := True;')
    {
        throw "The $branch message must say not to restart, name the logs and recovery tool, and claim nothing about the registration."
    }
}
if ((Get-Routine 'function InitializeUninstall(): Boolean;') -notmatch 'if RunDriverSetup\(True, Code\) then Result := \(Code = 0\) or \(Code = 3010\);' -or
    $setup -notmatch 'if not Result then SuppressibleMsgBox\(''Driver removal did not complete.*Do not restart' -or
    $setup -notmatch '(?m)^Source: "Registration.ps1"; DestDir: "\{app\}\\setup"; Flags: ignoreversion$')
{
    throw 'Keep recovery helpers installed and stop uninstall on any unverified result.'
}
# /SUPPRESSMSGBOXES does not suppress MsgBox: an unattended install would wait for a click.
if ($setup -match '\bMsgBox\(' -or $setup -notmatch '(?m)^RestartApplications=no$')
{
    throw 'Setup must use SuppressibleMsgBox and must not restart closed applications after a failed driver setup.'
}
# Only interactive app-only updates may reopen a previously running desktop.
$run = [regex]::Match($setup, '(?ms)^\[Run\]\n(.*?)(?=^\[|\z)')
if ((Get-Routine 'function ReopenDesktop(): Boolean;') -notmatch 'Result := DesktopWasRunning and not DriverRestartRequired;' -or
    $run.Groups[1].Value -notmatch 'Flags: nowait skipifsilent; Check: DriverSetupSucceeded and ReopenDesktop' -or
    @($run.Groups[1].Value -split "`n" | Where-Object { $_ -match '^Filename:' -and $_ -notmatch 'Check: DriverSetupSucceeded' }).Count)
{
    throw 'Every [Run] entry must have Check: DriverSetupSucceeded, so nothing launches as if driver setup succeeded.'
}

# The registration backup and logs stay outside the installation and nothing deletes them.
$deletes = @([regex]::Matches($setup, '(?ms)^\[(?:InstallDelete|UninstallDelete)\]\n(.*?)(?=^\[|\z)') | ForEach-Object { $_.Groups[1].Value }) -join "`n"
if ($deletes -match 'Recover-Registration|Install-Driver|\{commonappdata\}|ProgramData|Registration-before|Logs' -or
    $installer -notmatch '(?m)^\$stateRoot = Join-Path \$env:ProgramData ''QueueCache''$' -or
    $installer -notmatch '\$backup = "\$stateRoot\\Registration-before-' -or $installer -match 'Remove-Item[^\n]*\$(backup|log|stateRoot)\b')
{
    throw 'Setup must keep the registration backup, its logs and the recovery tool after a failure.'
}

# The updater's real explanation of each installer result, on mocked Start-Process results.
$tokens = $null; $errors = $null
$updaterAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'packaging/Update-QueueCache.ps1'), [ref]$tokens, [ref]$errors)
if ($errors.Count)
{
    throw ($errors | Out-String)
}
$definitions = @($updaterAst.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-InstallerFailure' }, $true))
$updater = $updaterAst.Extent.Text -replace "`r`n", "`n"
if ($definitions.Count -ne 1 -or
    $updater -notmatch '(?s)\$process = Start-Process -FilePath \$installer -Verb RunAs -PassThru -Wait\n    \$failure = Get-InstallerFailure \$process\.ExitCode\n    if \(\$failure\)\n    \{\n        throw \$failure\n    \}' -or
    $updater -notmatch '(?s)\ncatch\n\{\n    Write-Error \$_; exit 1\n\}')
{
    throw 'The updater must explain the installer result with Get-InstallerFailure and exit 1 on failure.'
}
. ([scriptblock]::Create($definitions[0].Extent.Text))
function Expect-Result($Process, $Pattern, [string]$Case)
{
    $failure = Get-InstallerFailure $Process.ExitCode
    if ($null -eq $Pattern)
    {
        if ($null -ne $failure)
        {
            throw "Updater treated $Case as a failure: $failure"
        }
    }
    elseif ($failure -isnot [string] -or $failure -notmatch $Pattern)
    {
        throw "Updater explained $Case as '$failure', expected /$Pattern/."
    }
}
Expect-Result ([pscustomobject]@{ ExitCode = 0 }) $null 'exit 0'
Expect-Result ([pscustomobject]@{ ExitCode = 3010 }) $null 'exit 3010'
Expect-Result ([pscustomobject]@{ ExitCode = $codes.DriverSetupFailedExitCode }) '^Driver setup failed \(installer code 101\)\. Setup stopped before activation or verified the previous driver registration' 'exit 101'
Expect-Result ([pscustomobject]@{ ExitCode = $codes.DriverRollbackFailedExitCode }) '^Driver setup could not verify rollback \(installer code 105\)\. Do not restart\. .*Recover-Registration\.ps1' 'exit 105'
Expect-Result ([pscustomobject]@{ ExitCode = $codes.DriverSetupUnknownExitCode }) '^Driver setup could not start or ended unexpectedly \(installer code 109\).*Do not restart' 'exit 109'
foreach ($code in @(1, 2, 3, 4, 5, 6, 7, 8, 9, 100, 1641, -1, -196608))
{
    Expect-Result ([pscustomobject]@{ ExitCode = $code }) "^Installer exited with code $code\.$" "exit $code"
}
# A missing exit code is never success.
Expect-Result ([pscustomobject]@{ ExitCode = $null }) '^The installer did not report an exit code\. Do not restart' 'a missing exit code'
Expect-Result ([pscustomobject]@{}) '^The installer did not report an exit code\.' 'a result without ExitCode'
Expect-Result ([pscustomobject]@{ ExitCode = '0' }) '^The installer did not report an exit code\.' 'a text exit code'
Write-Host "Setup outcome contract passed on PowerShell $($PSVersionTable.PSVersion). No installer, updater or driver setup ran."
