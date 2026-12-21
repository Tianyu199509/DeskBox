[Code]
var
  ReservedDeskBoxImage: THandle;
  InstalledImageVerified: Boolean;
  InstallingDeskBoxImage: Boolean;

procedure ReleaseDeskBoxImage;
begin
  if ReservedDeskBoxImage <> 0 then
  begin
    CloseHandle(ReservedDeskBoxImage);
    ReservedDeskBoxImage := 0;
  end;
end;

// Diagnostic only. Never log the full command line or stop the AI client.
procedure LogDeskBoxImageOwners(Path: string);
var
  Locator, Service, Processes, Item: Variant;
  Index: Integer;
  Args, Role: string;
begin
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\cimv2');
    Processes := Service.ExecQuery('SELECT ProcessId, ExecutablePath, CommandLine FROM Win32_Process WHERE Name = ''DeskBox.exe''');
    for Index := 0 to Processes.Count - 1 do
    begin
      Item := Processes.ItemIndex(Index);
      if VarIsNull(Item.ExecutablePath) then
        Continue;
      if CompareText(Item.ExecutablePath, Path) <> 0 then
        Continue;
      Role := 'main/other';
      if not VarIsNull(Item.CommandLine) then
      begin
        Args := Item.CommandLine;
        Args := Lowercase(Args);
        if Pos('--mcp', Args) > 0 then
          Role := 'MCP'
        else if Pos('--settings', Args) > 0 then
          Role := 'settings';
      end;
      Log('DeskBox image still running: PID=' + IntToStr(Item.ProcessId) + ' Role=' + Role);
    end;
  except
    Log('DeskBox image owner lookup unavailable.');
  end;
end;

function ReserveDeskBoxImage(Directory: string): Boolean;
var
  Attempt: Integer;
  Path: string;
begin
  ReleaseDeskBoxImage;
  Path := AddBackslash(Directory) + DeskBoxLegacyExeName;
  for Attempt := 1 to 6 do
  begin
    Result := TryReserveDeskBoxImage(Path, ReservedDeskBoxImage);
    if Result then
      Exit;
    if Attempt < 6 then
      Sleep(200);
  end;
  LogDeskBoxImageOwners(Path);
end;

#ifdef DeskBoxHasShellExtension
#include "DeskBox.ShellExtensionGuard.iss"
#endif

// Restart Manager and dependency setup may give a client time to reconnect.
// Hold the write handle through extension staging until Inno replaces DeskBox.exe.
<event('CurStepChanged')>
procedure GuardDeskBoxReplacement(CurStep: TSetupStep);
begin
#ifdef DeskBoxHasShellExtension
  if CurStep = ssPostInstall then
  begin
    ShellInstallCommitted := True;
    CleanupRetiredShellExtensions(WizardDirValue);
  end;
#endif
  if CurStep <> ssInstall then
    Exit;
  InstallingDeskBoxImage := True;
  while not ReserveDeskBoxImage(WizardDirValue) do
  begin
    if WizardSilent then
      Abort;
    if MsgBox(ExpandConstant('{cm:UpdateImageBusy}'), mbError, MB_RETRYCANCEL) <> IDRETRY then
      Abort;
  end;
#ifdef DeskBoxHasShellExtension
  while not PrepareShellExtension do
  begin
    Log('DeskBox shell extension unavailable before main image replacement.');
    if WizardSilent then Abort;
    if MsgBox(ExpandConstant('{cm:UpdateShellBusy}'), mbError, MB_RETRYCANCEL) <> IDRETRY then Abort;
  end;
#endif
end;

<event('DeinitializeSetup')>
procedure ReleasePendingDeskBoxImage;
begin
  ReleaseDeskBoxImage;
#ifdef DeskBoxHasShellExtension
  RestorePreviousShellExtension;
#endif
end;

// Inno treats BeforeInstall exceptions as nonfatal. Fail destination expansion
// if the main executable was skipped, before copying the remaining payload.
function VerifiedDeskBoxDir(Param: string): string;
begin
  Result := ExpandConstant('{app}');
  if (not InstallingDeskBoxImage) or InstalledImageVerified then
    Exit;
  ReleaseDeskBoxImage;
  if CompareText(GetSHA256OfFile(AddBackslash(Result) + DeskBoxLegacyExeName),
      '{#GetSHA256OfFile(MyAppReleaseDir + "\DeskBox.exe")}') <> 0 then
    RaiseException(ExpandConstant('{cm:UpdateImageBusy}'));
  InstalledImageVerified := True;
end;
