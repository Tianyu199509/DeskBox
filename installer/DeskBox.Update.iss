// The updater belongs to the currently installed version. Keep recognizing
// the old command lines without treating ordinary unattended deployments as
// requests to update or inferring consent from a double-click on a cached file.
function IsDeskBoxUpdateRun: Boolean;
var
  CacheDir: string;
begin
  Result := HasInstallerCmdArg('/DESKBOXUPDATE');
  if Result or (not HasInstallerCmdArg('/NORESTART')) then Exit;

  CacheDir := ExtractFileDir(ExtractFileDir(ExpandConstant('{srcexe}')));
  if CompareText(ExtractFileName(CacheDir), 'updates') <> 0 then Exit;
  Result :=
    (HasInstallerCmdArg('/SILENT') and HasInstallerCmdArg('/SP-') and
     HasInstallerCmdArg('/FORCECLOSEAPPLICATIONS')) or
    (HasInstallerCmdArg('/VERYSILENT') and HasInstallerCmdArg('/SUPPRESSMSGBOXES') and
     (HasInstallerCmdArg('/CLOSEAPPLICATIONS') or HasInstallerCmdArg('/FORCECLOSEAPPLICATIONS')));
end;

function CanUpgradeDeskBoxInPlace(InstallDirectory: string): Boolean;
var
  InstalledExe: string;
  Machine: Integer;
  OldMS, OldLS, NewMS, NewLS: Cardinal;
begin
  InstalledExe := AddBackslash(InstallDirectory) + DeskBoxLegacyExeName;
  Result := TryReadPeMachine(InstalledExe, Machine) and (Machine = ExpectedInstallerPeMachine) and
    GetVersionNumbers(InstalledExe, OldMS, OldLS) and ((OldMS <> 0) or (OldLS <> 0)) and
    GetVersionNumbers(ExpandConstant('{srcexe}'), NewMS, NewLS) and
    ((NewMS > OldMS) or ((NewMS = OldMS) and (NewLS > OldLS)));
end;

// Never follow the manual installer's first-install, migration or architecture
// conversion branches on an update. Early helpers did not pass /DIR or scope.
function PrepareAutomaticUpdate(ExplicitDirectory: string): Boolean;
var
  Marked, AllUsers, CurrentUser, MachineInstall, UserInstall: Boolean;
begin
  Result := False;
  Marked := HasInstallerCmdArg('/DESKBOXUPDATE');
  AllUsers := HasInstallerCmdArg('/ALLUSERS');
  CurrentUser := HasInstallerCmdArg('/CURRENTUSER');
  if (not WizardSilent) or (not HasInstallerCmdArg('/NORESTART')) or
     HasInstallerCmdArg('/MIGRATEPERUSER') or (AllUsers and CurrentUser) or
     (Marked and ((ExplicitDirectory = '') or (not (AllUsers or CurrentUser)))) then
  begin
    Log('DeskBox update rejected: missing or conflicting automatic installation parameters.');
    Exit;
  end;

  if (ExistingInstallCount <> 1) or (not IsDeskBoxInstallPath(ExistingInstallPath)) or
     ((ExplicitDirectory <> '') and (not SameInstallPath(ExistingInstallPath, ExplicitDirectory))) then
  begin
    Log('DeskBox update rejected: no unique matching install directory.');
    Exit;
  end;

  MachineInstall := HasMachineRegistrationForPath(ExistingInstallPath);
  UserInstall := HasCurrentUserRegistrationForPath(ExistingInstallPath);
  if (IsAdminInstallMode and (CurrentUser or UserInstall or
      HasLoadedUserHiveRegistrationForPath(ExistingInstallPath) or
      ((not MachineInstall) and IsPerUserProfileInstallPath(ExistingInstallPath)))) or
     ((not IsAdminInstallMode) and (AllUsers or MachineInstall or
      IsOtherUserProfileInstallPath(ExistingInstallPath) or
      ((not UserInstall) and HasLoadedUserHiveRegistrationForPath(ExistingInstallPath)))) then
  begin
    Log('DeskBox update rejected: existing installation scope does not match.');
    Exit;
  end;

  if not CanUpgradeDeskBoxInPlace(ExistingInstallPath) then
  begin
    Log('DeskBox update rejected: incompatible architecture or version.');
    Exit;
  end;

  DirectInstallUpgrade := True;
  AutomaticUpdate := True;
  // Other unregistered builds do not belong to this update.
  SetArrayLength(RunningUnregisteredProcessPaths, 0);
  Log('DeskBox automatic update locked to ' + ExistingInstallPath + ' (' + GetInstallScopeName('') + ').');
  Result := True;
end;

// The very old /VERYSILENT helpers only restart on exit code 0. If Setup
// refuses the upgrade before changing anything, recover an unambiguous
// per-user installation. Never execute a command line or an unregistered
// /DIR, never promote a user-controlled path to administrator privileges.
function LegacyUpdateSource(ExplicitDirectory: string): string;
var
  Candidate: string;
  MS, LS: Cardinal;
begin
  Result := '';
  if IsAdmin or IsAdminInstallMode or HasInstallerCmdArg('/DESKBOXUPDATE') or
     (not HasInstallerCmdArg('/VERYSILENT')) or (not HasInstallerCmdArg('/SUPPRESSMSGBOXES')) then Exit;
  Candidate := '';
  if not RegQueryStringValue(HKEY_CURRENT_USER, DeskBoxUninstallKey, 'InstallLocation', Candidate) then
    if not RegQueryStringValue(HKEY_CURRENT_USER, DeskBoxInstallStateKey, 'InstallLocation', Candidate) then Exit;
  Candidate := NormalizeDirPath(Candidate);
  if (not IsDeskBoxInstallPath(Candidate)) or IsExcludedHeuristicInstallPath(Candidate) or
     IsOtherUserProfileInstallPath(Candidate) or HasMachineRegistrationForPath(Candidate) or
     (not InstallCandidateListContains(Candidate)) or
     ((ExplicitDirectory <> '') and (not SameInstallPath(Candidate, ExplicitDirectory))) or
     (not FileExists(AddBackslash(Candidate) + 'DeskBox.Updater.exe')) then Exit;
  if not GetVersionNumbers(AddBackslash(Candidate) + DeskBoxLegacyExeName, MS, LS) then Exit;
  // Only 1.2.2 through 1.3.6 need this fallback. Later helpers own recovery.
  if ((MS = $00010002) and (LS >= $00020000)) or
     ((MS = $00010003) and (LS < $00070000)) then Result := Candidate;
end;

procedure ExplainUpdateRejection(ExplicitDirectory: string; IncompatibleSystem: Boolean);
#ifdef MyAppRuntimeArchitecture
var
  CacheDir, Path, Detail: string;
  Machine, ErrorCode: Integer;
  Managed, NeedsArm64: Boolean;
#endif
begin
#ifdef MyAppRuntimeArchitecture
  CacheDir := ExtractFileDir(ExtractFileDir(ExpandConstant('{srcexe}')));
  Managed := IsDeskBoxUpdateRun and
    SameInstallPath(CacheDir, ExpandConstant('{localappdata}\DeskBox\updates')) and
    (Pos('DESKBOX_SETUP_', Uppercase(ExtractFileName(ExpandConstant('{srcexe}')))) = 1);
  // No prompt or relaunch for arbitrary unattended deployment scripts.
  if (not Managed) and (WizardSilent or (not IncompatibleSystem)) then Exit;
  Path := '';
  if Managed then Path := LegacyUpdateSource(ExplicitDirectory);
  NeedsArm64 := IncompatibleSystem or
    ((ExpectedInstallerPeMachine <> DESKBOX_PE_MACHINE_ARM64) and
     TryReadPeMachine(AddBackslash(ExistingInstallPath) + DeskBoxLegacyExeName, Machine) and
     (Machine = DESKBOX_PE_MACHINE_ARM64));
  if Path <> '' then
  begin
    if TryReadPeMachine(AddBackslash(Path) + DeskBoxLegacyExeName, Machine) and
       (Machine = DESKBOX_PE_MACHINE_ARM64) and (Machine <> ExpectedInstallerPeMachine) then
      NeedsArm64 := True;
    if not ExecAsOriginalUser(AddBackslash(Path) + DeskBoxLegacyExeName,
       '', Path, SW_SHOWNORMAL, ewNoWait, ErrorCode) then
      Log('DeskBox legacy recovery failed, code=' + IntToStr(ErrorCode));
  end;
  if NeedsArm64 then
  begin
    Detail := FmtMessage(ExpandConstant('{cm:UpdateArm64Required}'), ['DeskBox_Setup_{#MyAppVersion}_arm64.exe']);
    if MsgBox(Detail, mbInformation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      ShellExecAsOriginalUser('open', 'https://deskbox.fun/download/', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
  end
  else if ExistingInstallCount > 1 then
    MsgBox(ExpandConstant('{cm:MultipleInstallationsTitle}') + #13#10 +
      FmtMessage(ExpandConstant('{cm:MultipleInstallationsBody}'), [BuildInstallCandidateList]) + #13#10 +
      ExpandConstant('{cm:MultipleInstallationsFooter}'), mbError, MB_OK)
  else
    MsgBox(ExpandConstant('{cm:UpdateManualRepair}'), mbError, MB_OK);
#endif
end;

function InstallDesktopShortcut: Boolean;
begin
  // In-place upgrades keep the target path. Leave a moved, customized or
  // deleted desktop shortcut exactly as the user left it.
  Result := not AutomaticUpdate;
end;
