#Requires -Version 5.1
# Driver-setup failure contract (stabilization R8): after a failed driver setup, Setup must offer no
# restart and exit with the documented code. Check QueueCache.iss as text without running setup.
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
# Setup.exe's preflight has already stopped the virtual-disk service when Install-Driver.ps1 starts, so a failure
# before activation starts it again without asking whether it ran, unless new drivers wait for a restart.
$stopped = [regex]::Match($installer, '(?ms)^    if \(-not \$activating\)\n    \{\n(.*?)^    \}').Groups[1].Value
$prepare = Get-Routine 'function PrepareToInstall(var NeedsRestart: Boolean): String;'
if ($prepare -notmatch '--managed-update-preflight' -or
    $stopped -notmatch '(?s)if \(-not \(Test-DriverRestartPending\) -and \(Get-Service -Name ''QueueCache\.ManagedDisks''[^\n]*\n.*try \{ Resume-ManagedService;.*exit 41' -or
    $installer -notmatch '(?m)^    Set-DriverRestartPending\n    & \$controller --managed-provider-install')
{
    throw 'Install-Driver.ps1 must start the virtual-disk service again when it stops before activation and no restart is pending.'
}
# Setup itself starts it again when it ends before Install-Driver.ps1 took over. The installation folder is
# protected before the service stops and before any file is copied.
$folders = $prepare.IndexOf("CheckRefusal('--setup-folders ""' + ExpandConstant('{app}') + '""', FolderNotice)")
$preflight = $prepare.IndexOf("ServiceStopped := True;`n    Result := CheckRefusal('--managed-update-preflight', Ignored);")
$ended = Get-Routine 'procedure DeinitializeSetup();'
if ($folders -lt 0 -or $preflight -lt $folders -or -not $driverSetup.Contains("DriverSetupStarted := (Code = 0) or (Code = 3010) or (Code = 41) or (Code = 5);`n") -or
    -not $prepare.Contains("if not WizardSilent then SuppressibleMsgBox(FolderNotice, mbInformation, MB_OK, IDOK);") -or
    -not $ended.Contains("if ServiceStopped and not DriverSetupStarted and not RegKeyExists(HKLM, 'SOFTWARE\QueueCacheDriverRestartPending') then") -or
    -not $ended.Contains("'start QueueCache.ManagedDisks'") -or
    -not $installer.Contains("`n`$restartKey = 'SOFTWARE\QueueCacheDriverRestartPending'`n"))
{
    throw 'Setup must protect its folder first and start the virtual-disk service again when it ends before driver setup.'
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
    throw "Install-Driver.ps1 exit codes changed ($($exits -join ', ')); map each in SetUpDriver in QueueCache.iss."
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
# InitializeUninstall runs before the user confirms the removal, so nothing may be removed there.
$removal = Get-Routine 'procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);'
if (-not $removal.Contains("begin`n  if CurUninstallStep <> usUninstall then Exit;`n") -or
    -not $removal.Contains("if RunDriverSetup(True, Code) then Removed := (Code = 0) or (Code = 3010);`n  if not Removed then`n") -or
    $removal -notmatch 'SuppressibleMsgBox\(''Driver removal did not complete[^\n]*Do not restart[^\n]*\n    Abort;' -or
    $setup -match 'function InitializeUninstall' -or ([regex]::Matches($setup, 'RunDriverSetup\(True, ')).Count -ne 1 -or
    $setup -notmatch '(?m)^Source: "Registration.ps1"; DestDir: "\{app\}\\setup"; Flags: ignoreversion$')
{
    throw 'Keep recovery helpers installed and stop uninstall on any unverified result.'
}
# /SUPPRESSMSGBOXES does not suppress MsgBox: an unattended install would wait for a click.
if ($setup -match '\bMsgBox\(' -or $setup -notmatch '(?m)^RestartApplications=no$')
{
    throw 'Setup must use SuppressibleMsgBox and must not restart closed applications after a failed driver setup.'
}
# Offer one checked launch option on the finish page after interactive success without a restart.
$run = [regex]::Match($setup, '(?ms)^\[Run\]\n(.*?)(?=^\[|\z)')
if ((Get-Routine 'function CanOpenDesktop(): Boolean;') -notmatch 'Result := not DriverRestartRequired;' -or
    $run.Groups[1].Value -notmatch '(?m)^Filename: "\{app\}\\desktop\\QueueCache\.Desktop\.exe"; Description: "Open QueueCache"; Flags: postinstall nowait skipifsilent runascurrentuser; Check: DriverSetupSucceeded and CanOpenDesktop$' -or
    @([regex]::Matches($run.Groups[1].Value, 'QueueCache\.Desktop\.exe')).Count -ne 1 -or
    @($run.Groups[1].Value -split "`n" | Where-Object { $_ -match '^Filename:' -and $_ -notmatch 'Check: DriverSetupSucceeded' }).Count)
{
    throw 'Only offer Open QueueCache on the interactive finish page after successful setup without a pending restart.'
}

# The registration backup and logs stay outside the installation and nothing deletes them.
$deletes = @([regex]::Matches($setup, '(?ms)^\[(?:InstallDelete|UninstallDelete)\]\n(.*?)(?=^\[|\z)') | ForEach-Object { $_.Groups[1].Value }) -join "`n"
if ($deletes -match 'Recover-Registration|Install-Driver|\{commonappdata\}|ProgramData|Registration-before|Logs' -or
    $installer -notmatch '(?m)^\$stateRoot = Join-Path \$env:ProgramData ''QueueCache''$' -or
    $installer -notmatch '\$backup = "\$stateRoot\\Registration-before-' -or $installer -match 'Remove-Item[^\n]*\$(backup|log|stateRoot)\b')
{
    throw 'Setup must keep the registration backup, its logs and the recovery tool after a failure.'
}

# The desktop app owns updates. Old desktop copies are compared with the installed scripts
# before removing those scripts. Never delete unrelated files by wildcard.
foreach ($name in @('Update-QueueCache.ps1', 'Update QueueCache.cmd'))
{
    $escaped = [regex]::Escape($name)
    if ((Test-Path (Join-Path $root "packaging/$name")) -or $setup -match "(?m)^Source: .*$escaped" -or
        $deletes -notmatch "(?s)\{commondesktop\}\\$escaped.*?PreviousUpdaterCopy\('$escaped'\).*?\{app\}\\setup\\$escaped")
    {
        throw "Setup must retire $name from the desktop and setup folder."
    }
}
Write-Host "Setup outcome contract passed on PowerShell $($PSVersionTable.PSVersion). No installer or driver setup ran."
