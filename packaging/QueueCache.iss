#ifndef PackageDir
  #error PackageDir must identify a signed package
#endif
; Stabilization R13: the trust path the package records (build-info.json signing), passed by
; build/Build-Installer.ps1: lab (test-signed Lab drivers) or production (Microsoft-signed Distribution drivers).
#ifndef SigningMode
  #error SigningMode must be lab or production, as the package records it
#endif
#if SigningMode == "lab"
#elif SigningMode == "production"
#else
  #error SigningMode must be lab or production, as the package records it
#endif
#ifndef BuildVersion
  #define BuildVersion "0.3.0.0"
#endif
[Setup]
AppId={{D664F471-5707-420A-ABAB-9EDD5217B771}
AppName=QueueCache
AppVersion={#BuildVersion}
DefaultDirName={autopf}\QueueCache
DefaultGroupName=QueueCache
OutputBaseFilename=QueueCache-{#BuildVersion}-setup
OutputDir=..\artifacts\installers
; Stabilization R13: native x64 Windows 11 24H2 or later only, before anything is copied (Setup exits 1).
; x64compatible would also admit Arm64 Windows, which runs x64 programs in emulation but cannot load x64
; drivers. 10.0.26100 is the oldest Windows the driver catalogs name (Inf2Cat 10_GE_X64); it is also
; Windows Server 2025's build, which InitializeSetup refuses for a production build.
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.26100
PrivilegesRequired=admin
ChangesEnvironment=yes
Compression=lzma2
SolidCompression=yes
LicenseFile=..\LICENSE
UninstallDisplayIcon={app}\desktop\QueueCache.Desktop.exe
SetupIconFile=..\assets\branding\queuecache.ico
; Only the finish-page checkbox may launch the desktop.
RestartApplications=no

[Files]
Source: "{#PackageDir}\controller\*"; DestDir: "{tmp}\QueueCachePreflight"; Flags: dontcopy recursesubdirs createallsubdirs
Source: "{#PackageDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "Registration.ps1"; DestDir: "{app}\setup"; Flags: ignoreversion
Source: "Recover-Registration.ps1"; DestDir: "{app}\setup"; Flags: ignoreversion
; Last, so driver setup runs with every other file, including the recovery tool, in place.
Source: "Install-Driver.ps1"; DestDir: "{app}\setup"; Flags: ignoreversion; AfterInstall: SetUpDriver

[Icons]
Name: "{group}\QueueCache"; Filename: "{app}\desktop\QueueCache.Desktop.exe"
Name: "{commondesktop}\QueueCache"; Filename: "{app}\desktop\QueueCache.Desktop.exe"; Check: DesktopShortcutMissing

[Run]
Filename: "{app}\desktop\QueueCache.Desktop.exe"; Description: "Open QueueCache"; Flags: postinstall nowait skipifsilent runascurrentuser; Check: DriverSetupSucceeded and CanOpenDesktop

[UninstallDelete]
Type: files; Name: "{app}\desktop\QueueCache-update.exe"
Type: files; Name: "{commondesktop}\QueueCache.lnk"
; qcache --setup-folders creates a folder outside Program Files, so Setup does not know it as its own.
Type: dirifempty; Name: "{app}"

[InstallDelete]
; Check against the previous setup folder before [Files] replaces it. Preserve edited copies.
Type: files; Name: "{commondesktop}\Update-QueueCache.ps1"; Check: PreviousUpdaterCopy('Update-QueueCache.ps1')
Type: files; Name: "{commondesktop}\Update QueueCache.cmd"; Check: PreviousUpdaterCopy('Update QueueCache.cmd')
Type: files; Name: "{app}\setup\Update-QueueCache.ps1"
Type: files; Name: "{app}\setup\Update QueueCache.cmd"
Type: files; Name: "{app}\tests\*.exe"
Type: files; Name: "{app}\tests\*.dll"
Type: files; Name: "{app}\tests\*.pdb"
Type: files; Name: "{app}\tests\qcache-*.deps.json"
Type: files; Name: "{app}\tests\qcache-*.runtimeconfig.json"
Type: dirifempty; Name: "{app}\tests"
Type: files; Name: "{app}\write-tests\*.exe"
Type: files; Name: "{app}\write-tests\*.dll"
Type: files; Name: "{app}\write-tests\*.pdb"
Type: files; Name: "{app}\write-tests\qcache-*.deps.json"
Type: files; Name: "{app}\write-tests\qcache-*.runtimeconfig.json"
Type: dirifempty; Name: "{app}\write-tests"
Type: files; Name: "{app}\file-tests\*.exe"
Type: files; Name: "{app}\file-tests\*.dll"
Type: files; Name: "{app}\file-tests\*.pdb"
Type: files; Name: "{app}\file-tests\qcache-*.deps.json"
Type: files; Name: "{app}\file-tests\qcache-*.runtimeconfig.json"
Type: dirifempty; Name: "{app}\file-tests"
Type: files; Name: "{app}\lab\Manage-Lab.ps1"
Type: files; Name: "{app}\lab\Test-CacheFaults.ps1"
Type: files; Name: "{app}\lab\Test-LabReads.ps1"
Type: dirifempty; Name: "{app}\lab"
Type: files; Name: "{group}\Driver setup or resume after reboot.lnk"
Type: files; Name: "{app}\setup\Install-Interactive.ps1"

[Code]
// Setup's exit code when driver setup failed. Inno Setup itself returns 0 when it finished (also
// when a restart is due) and 1-8 when it stopped. See docs/DEVELOPMENT.md.
const
  DriverSetupFailedExitCode = 101;    // Install-Driver.ps1 exit 41: before activation or verified rollback
  DriverRollbackFailedExitCode = 105; // Install-Driver.ps1 exit 5: rollback unverified
  DriverSetupUnknownExitCode = 109;   // driver setup did not start, or returned another code

var
  // The outcome of driver setup as Setup's exit code, 0 once it succeeded. It starts as unknown, so
  // a run that never reached driver setup offers no restart and reports failure.
  DriverSetupExitCode: Integer;
  DriverRestartRequired: Boolean;
  // Why driver setup failed, for its message box and the last wizard page.
  DriverSetupFailure: String;
  // Whether the update preflight ran, which stops the virtual-disk service, and whether driver setup
  // ran and took over from there. See DeinitializeSetup.
  ServiceStopped, DriverSetupStarted: Boolean;

// /TRUSTTESTCERTIFICATE: an unattended install cannot answer Windows' question about the RAM
// provider's driver, so Install-Driver.ps1 trusts this build's test certificate first.
function TrustTestCertificateRequested(): Boolean;
var I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), '/TRUSTTESTCERTIFICATE') = 0 then
      Result := True;
end;

// Stabilization R13: why this Windows is refused, or ''. ArchitecturesAllowed and MinVersion have already
// required native x64 Windows 11 24H2 or later. A production build's drivers carry Microsoft's attestation
// signature, which Windows Server (2016 and later) does not load, so it needs a client edition, and it never
// trusts a certificate. A test-signed lab build may run on Windows Server, for testing only.
// Install-Driver.ps1 repeats these checks.
function PlatformRefusal(): String;
var Version: TWindowsVersion;
begin
  Result := '';
  GetWindowsVersionEx(Version);
#if SigningMode == "production"
  if Version.ProductType <> VER_NT_WORKSTATION then
    Result := 'This QueueCache build is signed for Windows 11 client editions (Home, Pro, Enterprise, Education). Windows Server does not load drivers signed that way. Nothing was changed.'
  else if TrustTestCertificateRequested() then
    Result := '/TRUSTTESTCERTIFICATE is for test-signed lab builds. This production build never trusts a certificate. Nothing was changed.';
#else
  if Version.ProductType <> VER_NT_WORKSTATION then
    Log('Windows Server: this test-signed lab build installs for testing only. Windows Server is not a supported platform.');
#endif
end;

function InitializeSetup(): Boolean;
var Refusal: String;
begin
  DriverSetupExitCode := DriverSetupUnknownExitCode;
  DriverSetupFailure := 'Driver setup did not run. Check the driver registration before restarting. Run setup again before enabling caching.';
  // Before anything is copied; returning False exits Setup with code 1.
  Refusal := PlatformRefusal();
  if Refusal <> '' then
  begin
    Log(Refusal);
    SuppressibleMsgBox(Refusal, mbCriticalError, MB_OK, IDOK);
  end;
  Result := Refusal = '';
end;

// The desktop app runs in the notification area from sign-in. It holds no cache or disk
// state (the driver and the service do), so closing it is safe.
procedure CloseDesktopApp();
var Code: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM QueueCache.Desktop.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

// Runs one check of the bundled qcache.exe. Returns '' when it passed, with what it still has to say in
// Notice; otherwise why it refused.
function CheckRefusal(Parameters: String; var Notice: String): String;
var Code, I: Integer; Output: TExecOutput; Started: Boolean;
begin
  Result := '';
  Notice := '';
  try
    Started := ExecAndCaptureOutput(ExpandConstant('{tmp}\QueueCachePreflight\qcache.exe'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, Code, Output);
  except
    Started := False;
    Log(GetExceptionMessage);
  end;
  if Started and (Code = 0) then
  begin
    for I := 0 to GetArrayLength(Output.StdOut) - 1 do
      Notice := Trim(Notice + ' ' + Trim(Output.StdOut[I]));
    Exit;
  end;
  if Started then
    for I := 0 to GetArrayLength(Output.StdErr) - 1 do
      Result := Trim(Result + ' ' + Trim(Output.StdErr[I]));
  if Result = '' then
    Result := 'qcache.exe ' + Parameters + ' did not complete (' + IntToStr(Code) + ').';
  Log(Result);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var FolderNotice, Ignored: String;
begin
  Result := '';
  // Use the bundled guard before replacing any installed recovery tools. An
  // older CLI may be unable to distinguish an unbound interrupted installation.
  ExtractTemporaryFiles('{tmp}\QueueCachePreflight\*');
  // Windows runs the service from this folder as SYSTEM, so a folder outside Program Files is protected first.
  Result := CheckRefusal('--setup-folders "' + ExpandConstant('{app}') + '"', FolderNotice);
  if Result = '' then
  begin
    ServiceStopped := True;
    Result := CheckRefusal('--managed-update-preflight', Ignored);
  end;
  if Result = '' then
  begin
    if FolderNotice <> '' then
    begin
      Log(FolderNotice);
      if not WizardSilent then SuppressibleMsgBox(FolderNotice, mbInformation, MB_OK, IDOK);
    end;
    CloseDesktopApp();
  end
  else
    Result := 'QueueCache was not changed. ' + Result;
end;

// The preflight stopped the virtual-disk service. Install-Driver.ps1 starts it again; when Setup ends
// before that (a refusal, a cancel, a file that could not be copied), start it here. It must not start
// while new drivers wait for a restart.
procedure DeinitializeSetup();
var Code: Integer;
begin
  if ServiceStopped and not DriverSetupStarted and not RegKeyExists(HKLM, 'SOFTWARE\QueueCacheDriverRestartPending') then
    Exec(ExpandConstant('{sys}\sc.exe'), 'start QueueCache.ManagedDisks', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

function PreviousUpdaterCopy(Name: String): Boolean;
var Desktop, Bundled: String;
begin
  Desktop := ExpandConstant('{commondesktop}\' + Name);
  Bundled := ExpandConstant('{app}\setup\' + Name);
  Result := FileExists(Desktop) and FileExists(Bundled) and
    (GetSHA256OfFile(Desktop) = GetSHA256OfFile(Bundled));
end;

// The shortcut's target never moves, so an existing shortcut stays where the user put it.
function DesktopShortcutMissing(): Boolean;
begin
  Result := not FileExists(ExpandConstant('{commondesktop}\QueueCache.lnk'));
end;

// Runs Install-Driver.ps1 and waits for it. Returns False when Windows could not start it; Code is
// then the Windows error. Otherwise Code is the script's exit code: 0/3010 done; 41 failed with the
// driver registration unchanged or restored; 5 could not verify rollback.
function RunDriverSetup(Uninstall: Boolean; var Code: Integer): Boolean;
var Parameters: String;
begin
  Parameters := '-NoProfile -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\setup\Install-Driver.ps1') + '"';
  if Uninstall then Parameters := Parameters + ' -Uninstall'
  else if TrustTestCertificateRequested() then Parameters := Parameters + ' -TrustTestCertificate';
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

// AfterInstall of the last [Files] entry. Inno Setup calls NeedRestart during installation, after
// [Files] and [Icons] and before ssPostInstall, so driver setup has to finish here for a failure to
// withhold the restart, including under /VERYSILENT without /NORESTART. Message boxes give way to
// /SUPPRESSMSGBOXES, so an unattended install never waits for a click; the exit code reports it.
procedure SetUpDriver();
var Code: Integer; Logs, Recovery: String; Critical: Boolean;
begin
  // From here a cancel would roll back files that the new registration and its recovery rely on.
  WizardForm.CancelButton.Enabled := False;
  WizardForm.StatusLabel.Caption := 'Setting up the QueueCache driver...';
  WizardForm.FilenameLabel.Caption := '';
  Logs := ExpandConstant('{commonappdata}\QueueCache\Logs');
  Recovery := ExpandConstant('{app}\setup\Recover-Registration.ps1');
  Critical := False;
  if not RunDriverSetup(False, Code) then
  begin
    Log('Install-Driver.ps1 could not be started: Windows error ' + IntToStr(Code) + '.');
    DriverSetupExitCode := DriverSetupUnknownExitCode;
    DriverSetupFailure := 'Driver setup could not be started: ' + SysErrorMessage(Code) + ' (Windows error ' + IntToStr(Code) + '). Do not restart until you have checked the driver registration. Run setup again before enabling caching.';
  end
  else
  begin
    Log('Install-Driver.ps1 exited with code ' + IntToStr(Code) + '.');
    // It starts the service itself. With any other code Windows may not have run it at all.
    DriverSetupStarted := (Code = 0) or (Code = 3010) or (Code = 41) or (Code = 5);
    if (Code = 0) or (Code = 3010) then
    begin
      DriverRestartRequired := Code = 3010;
      DriverSetupExitCode := 0;
    end
    else if Code = 41 then
    begin
      DriverSetupExitCode := DriverSetupFailedExitCode;
      DriverSetupFailure := 'Driver setup stopped before activation or verified the previous driver registration after rollback. See ' + Logs + ' for the error, fix it and run setup again. Applications are installed, but do not enable caching until setup succeeds.';
    end
    else if Code = 5 then
    begin
      DriverSetupExitCode := DriverRollbackFailedExitCode;
      DriverSetupFailure := 'Driver setup could not verify rollback. Do not restart. Check ' + Logs + ' and the saved registration before using ' + Recovery + ' in Safe Mode or offline.';
      Critical := True;
    end
    else
    begin
      // Includes generic PowerShell failure (1), which cannot prove rollback.
      DriverSetupExitCode := DriverSetupUnknownExitCode;
      DriverSetupFailure := 'Driver setup ended with unexpected exit code ' + IntToStr(Code) + ', so whether the previous driver registration is intact is unknown. Do not restart. Check for logs in ' + Logs + ' and verify the registration. Use ' + Recovery + ' only with a matching backup.';
      Critical := True;
    end;
  end;
  Log('Driver setup outcome: Setup exit code ' + IntToStr(DriverSetupExitCode) + '.');
  if DriverSetupExitCode <> 0 then
  begin
    Log(DriverSetupFailure);
    if Critical then
      SuppressibleMsgBox(DriverSetupFailure, mbCriticalError, MB_OK, IDOK)
    else
      SuppressibleMsgBox(DriverSetupFailure, mbError, MB_OK, IDOK);
  end;
end;

// Also the Check for any [Run] entry that launches QueueCache: none may run after a failure.
function DriverSetupSucceeded(): Boolean;
begin
  Result := DriverSetupExitCode = 0;
end;

// Called after SetUpDriver (see there): Setup offers a restart (performs it under /VERYSILENT
// without /NORESTART) only when successful driver setup explicitly requested it.
function NeedRestart(): Boolean;
begin
  Result := DriverSetupSucceeded() and DriverRestartRequired;
end;

function CanOpenDesktop(): Boolean;
begin
  Result := not DriverRestartRequired;
end;

// Called only when Setup would exit 0; returning 0 keeps that.
function GetCustomSetupExitCode(): Integer;
begin
  Result := DriverSetupExitCode;
end;

// After a failure the last page repeats it instead of "Setup has finished installing QueueCache".
procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and not DriverSetupSucceeded() then
  begin
    WizardForm.FinishedLabel.Caption := DriverSetupFailure + #13#10#13#10 + 'Setup will not restart Windows. Click Finish to exit Setup.';
    WizardForm.FinishedLabel.AdjustHeight;
  end;
end;

// usUninstall comes after the user confirmed the removal and before any file is deleted, so No leaves everything
// as it was, and Abort keeps every file, including the recovery tools, when driver removal fails.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var Code: Integer; Removed: Boolean;
begin
  if CurUninstallStep <> usUninstall then Exit;
  CloseDesktopApp();
  Removed := False;
  if RunDriverSetup(True, Code) then Removed := (Code = 0) or (Code = 3010);
  if not Removed then
  begin
    SuppressibleMsgBox('Driver removal did not complete. Application removal stopped to preserve recovery tools. Do not restart until you have checked the driver registration. See ' + ExpandConstant('{commonappdata}\QueueCache\Logs') + ' for the error.', mbError, MB_OK, IDOK);
    Abort;
  end;
end;
