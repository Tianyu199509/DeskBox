// A build's signing configuration controls update eligibility, never which
// user's profile is opened. Old installations may have only an uninstall key.
function DeskBoxInstallUpdateMode(Param: string): string;
begin
#ifdef DeskBoxUseSignTool
  Result := 'Default';
#else
  Result := 'Manual';
#endif
end;

#ifndef DeskBoxIsolatedProfile
#define DeskBoxIsolatedProfile 0
#endif

function SelectRequestedOwner: Boolean;
var
  I: Integer;
  Arg, Value: string;
  Explicit: Boolean;
begin
  Result := False;
  Explicit := False;
  PlannedInstallOwner := 'Direct';
#if DeskBoxIsolatedProfile
  PlannedInstallOwner := 'Independent';
#endif
  for I := 1 to ParamCount do
  begin
    Arg := Uppercase(Trim(ParamStr(I)));
    if Pos('/DESKBOXOWNER', Arg) = 1 then
    begin
      if Explicit or (Pos('/DESKBOXOWNER=', Arg) <> 1) then Exit;
      Explicit := True;
      Value := Copy(Arg, Length('/DESKBOXOWNER=') + 1, MaxInt);
#if DeskBoxIsolatedProfile
      if Value <> 'INDEPENDENT' then Exit;
#endif
      if Value = 'INDEPENDENT' then PlannedInstallOwner := 'Independent'
      else if Value = 'WINGET' then PlannedInstallOwner := 'WinGet'
      else if Value = 'SCOOP' then PlannedInstallOwner := 'Scoop'
      else if Value <> 'DIRECT' then Exit;
    end;
  end;
  if (PlannedInstallOwner = 'Independent') and HasInstallerCmdArg('/MIGRATEPERUSER') then Exit;
  Result := True;
end;

// Bind owner and rollback metadata to the matching registration, not merely
// to a hive with an uninstall entry. A stale marker may name another folder.
function ReadInstallField(Path, Name: string): string;
var
  Hive: Integer;
  Value: string;
begin
  Result := '';
  Hive := HKEY_CURRENT_USER;
  if HasMachineRegistrationForPath(Path) then Hive := HKEY_LOCAL_MACHINE;
  if not RegistryKeyMatchesInstallPath(Hive, DeskBoxInstallStateKey, Path) then Exit;
  if not RegValueExists(Hive, DeskBoxInstallStateKey, Name) then Exit;
  if RegQueryStringValue(Hive, DeskBoxInstallStateKey, Name, Value) then
    Result := Uppercase(Trim(Value))
  else Result := 'INVALID';
end;

function ReadDeskBoxOwner(Path: string): string;
begin
  Result := ReadInstallField(Path, 'InstallOwner');
end;

function DeskBoxInstallOwner(Param: string): string;
begin
  Result := PlannedInstallOwner;
end;

function DeskBoxRollbackFloor(Param: string): string;
begin
  Result := PendingRollbackFloor;
end;

function DeskBoxRollbackFrom(Param: string): string;
begin
  Result := PendingRollbackFrom;
end;

function BaseInstallOwner(Path: string): string;
begin
  Result := ReadDeskBoxOwner(Path);
  if Result = 'ROLLBACK' then
  begin
    Result := ReadInstallField(Path, 'RollbackFrom');
    // The original rollback marker carried only the version floor.
    if Result = '' then Result := 'DIRECT';
  end;
end;

function MayUseRegisteredProfile(Previous, Requested: string; AutoMode, Approved: Boolean): Boolean;
begin
  Previous := Uppercase(Previous);
  Requested := Uppercase(Requested);
  if Previous = '' then Previous := 'DIRECT';
  Result := False;
  if AutoMode then
  begin
    Result := (Previous = 'DIRECT') and (Requested = 'DIRECT');
    Exit;
  end;
  if Previous = 'INDEPENDENT' then
    Result := (Requested = 'INDEPENDENT') or (Approved and (Requested = 'DIRECT'))
  else if Previous = 'DIRECT' then
    Result := (Requested = 'DIRECT') or (Requested = 'WINGET') or (Requested = 'SCOOP')
  else if (Previous = 'WINGET') or (Previous = 'SCOOP') then
    Result := Previous = Requested;
end;

function ValidOwnerForTarget(Path: string; AutoMode: Boolean): Boolean;
var
  Previous: string;
begin
  Result := False;
  if ManagedByAnotherInstaller(Path) then Exit;
  if (not HasMachineRegistrationForPath(Path)) and
     (not HasCurrentUserRegistrationForPath(Path)) then Exit;
  if AutoMode then
  begin
    Previous := ReadDeskBoxOwner(Path);
    if DeskBoxInstallUpdateMode('') <> 'Default' then Exit;
  end
  else Previous := BaseInstallOwner(Path);
  Result := MayUseRegisteredProfile(Previous, PlannedInstallOwner, AutoMode, ProfileSwitchApproved);
end;

// Legacy unsigned builds and explicitly independent tests used the same
// owner marker. Never guess which profile is authoritative from timestamps,
// folder contents, a signature, or the elevated administrator's account.
function ConfirmIndependentUpgrade(Path: string): Boolean;
#ifdef MyAppRuntimeArchitecture
var
  Choice: Integer;
#endif
begin
  Result := True;
  if (BaseInstallOwner(Path) <> 'INDEPENDENT') or (PlannedInstallOwner <> 'Direct') then Exit;
  if ReadDeskBoxOwner(Path) = 'ROLLBACK' then
  begin
    // Return to the very same independent profile above the rollback floor.
    PlannedInstallOwner := 'Independent';
    Exit;
  end;
  Result := False;
  if IsSilentInstallerRun or HasInstallerCmdArg('/MIGRATEPERUSER') then Exit;
#ifdef MyAppRuntimeArchitecture
  Choice := MsgBox(ExpandConstant('{cm:ProfileIndependentChoice}'), mbConfirmation,
      MB_YESNOCANCEL or MB_DEFBUTTON2);
  if Choice = IDYES then ProfileSwitchApproved := True
  else if Choice = IDNO then PlannedInstallOwner := 'Independent'
  else Exit;
  Result := True;
#endif
end;

function ReadVersionWord(Value: string; var WordValue: Cardinal): Boolean;
var
  I, Digit: Integer;
begin
  Result := False;
  if Length(Value) <> 8 then Exit;
  WordValue := 0;
  for I := 1 to 8 do
  begin
    Digit := Pos(Uppercase(Copy(Value, I, 1)), '0123456789ABCDEF') - 1;
    if Digit < 0 then Exit;
    WordValue := (WordValue shl 4) or Cardinal(Digit);
  end;
  Result := True;
end;

// Compare packed file versions, including revision. A second downgrade must
// not lower the high-water mark or resume normal writes prematurely.
function ApplyRollbackFloor(Floor: string; var OldMS, OldLS: Cardinal): Boolean;
var
  MS, LS: Cardinal;
begin
  Result := False;
  if (Length(Floor) <> 16) or (not ReadVersionWord(Copy(Floor, 1, 8), MS)) or
     (not ReadVersionWord(Copy(Floor, 9, 8), LS)) or ((MS = 0) and (LS = 0)) then Exit;
  if (MS > OldMS) or ((MS = OldMS) and (LS > OldLS)) then
  begin
    OldMS := MS;
    OldLS := LS;
  end;
  Result := True;
end;

function InspectManualVersion(Path: string): Boolean;
var
  OldMS, OldLS, NewMS, NewLS: Cardinal;
begin
  Result := True;
  if not IsDeskBoxInstallPath(Path) then Exit;
  Result := False;
  if not GetVersionNumbers(AddBackslash(Path) + DeskBoxLegacyExeName, OldMS, OldLS) then Exit;
  if not GetVersionNumbers(ExpandConstant('{srcexe}'), NewMS, NewLS) then Exit;
  if ((OldMS = 0) and (OldLS = 0)) or ((NewMS = 0) and (NewLS = 0)) then Exit;
  if ReadDeskBoxOwner(Path) = 'ROLLBACK' then
    if not ApplyRollbackFloor(ReadInstallField(Path, 'RollbackFloor'), OldMS, OldLS) then
    begin
      Log('DeskBox stopped because the rollback version marker cannot be verified.');
      Exit;
    end;
  Result := True;
  if (NewMS > OldMS) or ((NewMS = OldMS) and (NewLS >= OldLS)) then Exit;
  Result := False;
  Log('DeskBox downgrade rejected unless explicitly approved in isolated rollback mode.');
  if IsSilentInstallerRun or HasInstallerCmdArg('/MIGRATEPERUSER') or ProfileSwitchApproved then Exit;
#ifdef MyAppRuntimeArchitecture
  if MsgBox(ExpandConstant('{cm:ProfileRollback}'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then Exit;
  PendingRollbackFrom := BaseInstallOwner(Path);
  if PendingRollbackFrom = '' then PendingRollbackFrom := 'DIRECT';
  PlannedInstallOwner := 'Rollback';
  PendingRollbackFloor := Format('%.8x%.8x', [OldMS, OldLS]);
  Result := True;
#endif
end;

// Refuse a stale plan before any processes are stopped. The install owner
// can change while the directory and executable version remain identical.
function InstallProfileState(Path: string): string;
var
  MS, LS: Cardinal;
begin
  Result := '';
  if Path = '' then Exit;
  if not GetVersionNumbers(AddBackslash(Path) + DeskBoxLegacyExeName, MS, LS) then Exit;
  Result := Format('%.8x%.8x', [MS, LS]) + '/' + ReadDeskBoxOwner(Path) + '/' +
    ReadInstallField(Path, 'RollbackFloor') + '/' + ReadInstallField(Path, 'RollbackFrom');
  if HasMachineRegistrationForPath(Path) then Result := Result + '/M';
  if HasCurrentUserRegistrationForPath(Path) then Result := Result + '/U';
end;

function CanMoveInstallScope(Path: string): Boolean;
begin
  Result := (PlannedInstallOwner <> 'Independent') and (PlannedInstallOwner <> 'Rollback') and
    (not ProfileSwitchApproved) and
    (ReadDeskBoxOwner(Path) <> 'ROLLBACK') and CanMigrateCurrentUserInstallPath(Path);
end;
