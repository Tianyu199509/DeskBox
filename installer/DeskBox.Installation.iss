[Code]
const
  DeskBoxProductAppId = '{5E052824-3456-427E-9759-3BCAE078A1D3}';
  DeskBoxLegacyExeName = 'DeskBox.exe';
  DeskBoxUninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{5E052824-3456-427E-9759-3BCAE078A1D3}_is1';
  DeskBoxWowUninstallKey = 'Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{5E052824-3456-427E-9759-3BCAE078A1D3}_is1';
  DeskBoxInstallStateKey = 'Software\DeskBox\DirectInstall';
  DeskBoxInstallStartupRunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  DeskBoxInstallWowStartupRunKey = 'Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run';
  DeskBoxInstallStartupTaskPrefix = 'DeskBox User Startup';
  DeskBoxProcessTerminateAccess = $0001;
  DeskBoxProcessQueryLimitedInfoAccess = $1000;
  DeskBoxProcessSynchronizeAccess = $00100000;
  DeskBoxProcessStillActiveExitCode = 259;
  DeskBoxProcessWaitTimeoutMs = 5000;
  DeskBoxPidBufferCapacity = 8192;

type
  TDeskBoxPidBuffer = record
    Ids: array[0..8191] of Cardinal;
  end;

var
  InstalledProxyCheckFailed: Boolean;
  InstalledProxyFailure: string;
  DirectInstallUpgrade: Boolean;
  AutomaticUpdate: Boolean;
  PlannedInstallOwner, PendingRollbackFloor: string;
  ExistingInstallPath: string;
  ExistingInstallCount: Integer;
  ExistingInstallCandidates: string;
  RunningUnregisteredProcessPaths: TArrayOfString;
  PendingPerUserMigrationSourcePath: string;
  PendingPerUserMigrationAutoStart: Boolean;
  PendingPerUserMigrationOptOut: Boolean;

function K32EnumProcesses(var lpidProcess: TDeskBoxPidBuffer; cb: Cardinal; var lpcbNeeded: Cardinal): Cardinal;
  external 'K32EnumProcesses@kernel32.dll stdcall';
function OpenProcess(dwDesiredAccess: Cardinal; bInheritHandle: Cardinal; dwProcessId: Cardinal): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function QueryFullProcessImageNameW(hProcess: THandle; dwFlags: Cardinal; lpExeName: string; var lpdwSize: Cardinal): Cardinal;
  external 'QueryFullProcessImageNameW@kernel32.dll stdcall';
function GetExitCodeProcess(hProcess: THandle; var lpExitCode: Cardinal): Cardinal;
  external 'GetExitCodeProcess@kernel32.dll stdcall';
function TerminateProcess(hProcess: THandle; uExitCode: Cardinal): Cardinal;
  external 'TerminateProcess@kernel32.dll stdcall';
function WaitForSingleObject(hHandle: THandle; dwMilliseconds: Cardinal): Cardinal;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): Cardinal;
  external 'CloseHandle@kernel32.dll stdcall';
function GetCurrentProcessId: Cardinal;
  external 'GetCurrentProcessId@kernel32.dll stdcall';
function GetFileAttributesW(lpFileName: string): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';

function IsPathReparsePoint(Path: string): Boolean;
var
  Attrs: Cardinal;
begin
  Result := False;
  if Trim(Path) = '' then
    Exit;
  Attrs := GetFileAttributesW(Path);
  if Attrs = $FFFFFFFF then
    Exit;
  Result := (Attrs and $0400) <> 0;
end;

function NormalizeDirPath(Path: string): string;
var
  TrimmedPath: string;
begin
  TrimmedPath := Trim(Path);
  if TrimmedPath = '' then
  begin
    Result := '';
    Exit;
  end;

  if Pos('{', TrimmedPath) > 0 then
  begin
    try
      TrimmedPath := ExpandConstant(TrimmedPath);
    except
      Log('DeskBox preserved literal brace path without constant expansion: ' + TrimmedPath);
    end;
  end;

  Result := RemoveBackslashUnlessRoot(TrimmedPath);
end;

function SameInstallPath(LeftPath: string; RightPath: string): Boolean;
begin
  Result := CompareText(NormalizeDirPath(LeftPath), NormalizeDirPath(RightPath)) = 0;
end;

function IsDirectoryWithinRoot(Path: string; RootPath: string): Boolean;
var
  NormalizedPath: string;
  NormalizedRoot: string;
  RootPrefix: string;
begin
  Result := False;
  NormalizedPath := NormalizeDirPath(Path);
  NormalizedRoot := NormalizeDirPath(RootPath);
  if (NormalizedPath = '') or (NormalizedRoot = '') then
    Exit;

  if CompareText(NormalizedPath, NormalizedRoot) = 0 then
  begin
    Result := True;
    Exit;
  end;

  RootPrefix := AddBackslash(NormalizedRoot);
  Result :=
    (Length(NormalizedPath) > Length(RootPrefix)) and
    (CompareText(Copy(NormalizedPath, 1, Length(RootPrefix)), RootPrefix) = 0);
end;

function ExtractExecutablePath(CommandLine: string): string;
var
  RemainingText: string;
  EndPosition: Integer;
begin
  Result := '';
  CommandLine := Trim(CommandLine);
  if CommandLine = '' then
    Exit;

  if Copy(CommandLine, 1, 1) = '"' then
  begin
    RemainingText := Copy(CommandLine, 2, MaxInt);
    EndPosition := Pos('"', RemainingText);
    if EndPosition > 0 then
      Result := Copy(RemainingText, 1, EndPosition - 1);
    Exit;
  end;

  if FileExists(CommandLine) then
  begin
    Result := CommandLine;
    Exit;
  end;

  EndPosition := Pos(' ', CommandLine);
  if EndPosition > 0 then
    Result := Copy(CommandLine, 1, EndPosition - 1)
  else
    Result := CommandLine;
end;

function UnquoteExecutablePath(RawPath: string): string;
begin
  Result := Trim(RawPath);
  if (Length(Result) >= 2) and
     (Copy(Result, 1, 1) = '"') and
     (Copy(Result, Length(Result), 1) = '"') then
    Result := Trim(Copy(Result, 2, Length(Result) - 2))
  else if Copy(Result, 1, 1) = '"' then
    Result := ExtractExecutablePath(Result);
end;

function TryQueryProcessExecutablePath(ProcessId: Cardinal; var ExecutablePath: string): Boolean;
var
  ProcessHandle: THandle;
  Buffer: string;
  CharCount: Cardinal;
begin
  Result := False;
  ExecutablePath := '';
  if ProcessId = 0 then
    Exit;

  ProcessHandle := OpenProcess(DeskBoxProcessQueryLimitedInfoAccess, 0, ProcessId);
  if ProcessHandle = 0 then
    Exit;

  try
    SetLength(Buffer, 4096);
    CharCount := Length(Buffer);
    if (QueryFullProcessImageNameW(ProcessHandle, 0, Buffer, CharCount) <> 0) and (CharCount > 0) then
    begin
      ExecutablePath := Copy(Buffer, 1, Integer(CharCount));
      Result := True;
    end;
  finally
    CloseHandle(ProcessHandle);
  end;
end;

function IsProcessStillActive(ProcessId: Cardinal): Boolean;
var
  ProcessHandle: THandle;
  ExitCode: Cardinal;
begin
  Result := False;
  if ProcessId = 0 then
    Exit;

  ProcessHandle := OpenProcess(DeskBoxProcessQueryLimitedInfoAccess, 0, ProcessId);
  if ProcessHandle = 0 then
    Exit;

  try
    Result :=
      (GetExitCodeProcess(ProcessHandle, ExitCode) <> 0) and
      (ExitCode = DeskBoxProcessStillActiveExitCode);
  finally
    CloseHandle(ProcessHandle);
  end;
end;

function IsManagedDeskBoxProcessName(FileName: string): Boolean;
begin
  Result :=
    (CompareText(FileName, DeskBoxLegacyExeName) = 0) or
    (CompareText(FileName, 'DeskBox.Settings.exe') = 0) or
    (CompareText(FileName, 'DeskBox.ThumbnailProxy.exe') = 0) or
    (CompareText(FileName, 'DeskBox.UIAccess.exe') = 0) or
    (CompareText(FileName, 'RestartAgent.exe') = 0);
end;

function IsDeskBoxInstallPath(Path: string): Boolean;
var
  NormalizedPath: string;
begin
  NormalizedPath := NormalizeDirPath(Path);
  Result :=
    (NormalizedPath <> '') and
    DirExists(NormalizedPath) and
    FileExists(AddBackslash(NormalizedPath) + DeskBoxLegacyExeName);
end;

function IsRegisteredDeskBoxInstallPath(Path: string): Boolean;
var
  NormalizedPath: string;
begin
  NormalizedPath := NormalizeDirPath(Path);
  Result :=
    (NormalizedPath <> '') and
    DirExists(NormalizedPath) and
    (IsDeskBoxInstallPath(NormalizedPath) or
     FileExists(AddBackslash(NormalizedPath) + 'DeskBox.Updater.exe') or
     FileExists(AddBackslash(NormalizedPath) + 'DeskBox.runtimeconfig.json'));
end;

function GetUsersRootPath: string;
var
  PublicProfilePath: string;
  CurrentProfilePath: string;
  CandidateRoot: string;
begin
  Result := '';
  CandidateRoot := '';
  PublicProfilePath := NormalizeDirPath(ExpandConstant('{%PUBLIC}'));
  if PublicProfilePath <> '' then
    CandidateRoot := NormalizeDirPath(ExtractFileDir(PublicProfilePath));

  if (CandidateRoot = '') or
     (CompareText(RemoveBackslashUnlessRoot(ExtractFileDrive(CandidateRoot)), CandidateRoot) = 0) then
  begin
    CurrentProfilePath := NormalizeDirPath(ExpandConstant('{%USERPROFILE}'));
    if CurrentProfilePath <> '' then
      CandidateRoot := NormalizeDirPath(ExtractFileDir(CurrentProfilePath));
  end;

  if (CandidateRoot <> '') and
     (CompareText(RemoveBackslashUnlessRoot(ExtractFileDrive(CandidateRoot)), CandidateRoot) <> 0) and
     (not IsDirectoryWithinRoot(CandidateRoot, ExpandConstant('{win}'))) and
     (not SameInstallPath(CandidateRoot, ExpandConstant('{commonpf}'))) and
     (not SameInstallPath(CandidateRoot, ExpandConstant('{commonpf32}'))) and
     (not SameInstallPath(CandidateRoot, ExpandConstant('{commonappdata}'))) then
    Result := CandidateRoot;
end;

function IsSharedOrTemplateProfileDirName(FolderName: string): Boolean;
begin
  Result :=
    (FolderName = '') or
    (FolderName = '.') or
    (FolderName = '..') or
    (CompareText(FolderName, 'Public') = 0) or
    (CompareText(FolderName, 'Default') = 0) or
    (CompareText(FolderName, 'Default User') = 0) or
    (CompareText(FolderName, 'All Users') = 0);
end;

function TryGetUserProfileRootForPath(CandidatePath: string; var ProfileRoot: string): Boolean;
var
  NormalizedPath: string;
  UsersRoot: string;
  PublicRoot: string;
  RelativePath: string;
  AccountFolder: string;
  SlashPosition: Integer;
begin
  Result := False;
  ProfileRoot := '';
  NormalizedPath := NormalizeDirPath(CandidatePath);
  UsersRoot := GetUsersRootPath;
  if (NormalizedPath = '') or (UsersRoot = '') then
    Exit;

  PublicRoot := NormalizeDirPath(ExpandConstant('{%PUBLIC}'));
  if (PublicRoot <> '') and IsDirectoryWithinRoot(NormalizedPath, PublicRoot) then
    Exit;

  if SameInstallPath(NormalizedPath, UsersRoot) or
     (not IsDirectoryWithinRoot(NormalizedPath, UsersRoot)) then
    Exit;

  RelativePath := Copy(NormalizedPath, Length(AddBackslash(UsersRoot)) + 1, MaxInt);
  SlashPosition := Pos('\', RelativePath);
  if SlashPosition > 0 then
    AccountFolder := Copy(RelativePath, 1, SlashPosition - 1)
  else
    AccountFolder := RelativePath;

  if IsSharedOrTemplateProfileDirName(AccountFolder) then
    Exit;

  ProfileRoot := AddBackslash(UsersRoot) + AccountFolder;
  Result := True;
end;

function IsPerUserProfileInstallPath(CandidatePath: string): Boolean;
var
  ProfileRoot: string;
  CurrentProfilePath: string;
begin
  CurrentProfilePath := NormalizeDirPath(ExpandConstant('{%USERPROFILE}'));
  Result :=
    IsDirectoryWithinRoot(CandidatePath, ExpandConstant('{localappdata}')) or
    IsDirectoryWithinRoot(CandidatePath, ExpandConstant('{userappdata}')) or
    ((CurrentProfilePath <> '') and
     (not IsDirectoryWithinRoot(CurrentProfilePath, ExpandConstant('{win}'))) and
     IsDirectoryWithinRoot(CandidatePath, CurrentProfilePath)) or
    TryGetUserProfileRootForPath(CandidatePath, ProfileRoot);
end;

function IsOtherUserProfileInstallPath(CandidatePath: string): Boolean;
var
  ProfileRoot: string;
  CurrentProfilePath: string;
begin
  Result := False;
  CurrentProfilePath := NormalizeDirPath(ExpandConstant('{%USERPROFILE}'));
  if (CurrentProfilePath = '') or IsDirectoryWithinRoot(CurrentProfilePath, ExpandConstant('{win}')) then
    Exit;

  if TryGetUserProfileRootForPath(CandidatePath, ProfileRoot) then
    Result := not SameInstallPath(ProfileRoot, CurrentProfilePath);
end;

function PathContainsSegment(UpperBoundedPath: string; Segment: string): Boolean;
begin
  Result := Pos(Uppercase(Segment), UpperBoundedPath) > 0;
end;

function IsExcludedHeuristicInstallPath(Path: string): Boolean;
var
  NormalizedPath: string;
  UpperBoundedPath: string;
  TempRoot: string;
  SetupTempRoot: string;
begin
  Result := False;
  NormalizedPath := NormalizeDirPath(Path);
  if NormalizedPath = '' then
  begin
    Result := True;
    Exit;
  end;

  if (not IsAdminInstallMode) and IsOtherUserProfileInstallPath(NormalizedPath) then
  begin
    Result := True;
    Exit;
  end;

  UpperBoundedPath := Uppercase(AddBackslash(NormalizedPath));

  // Exclude Microsoft Store / MSIX package and execution alias directories.
  if IsDirectoryWithinRoot(NormalizedPath, ExpandConstant('{commonpf}\WindowsApps')) or
     IsDirectoryWithinRoot(NormalizedPath, ExpandConstant('{localappdata}\Microsoft\WindowsApps')) or
     PathContainsSegment(UpperBoundedPath, '\WINDOWSAPPS\') then
  begin
    Result := True;
    Exit;
  end;

  // Exclude temporary directories and DeskBox self-update staging folders.
  TempRoot := NormalizeDirPath(ExpandConstant('{%TEMP}'));
  if (TempRoot <> '') and IsDirectoryWithinRoot(NormalizedPath, TempRoot) then
  begin
    Result := True;
    Exit;
  end;

  SetupTempRoot := '';
  if not IsUninstaller then
  begin
    try
      SetupTempRoot := NormalizeDirPath(ExpandConstant('{tmp}'));
    except
      SetupTempRoot := '';
    end;
  end;
  if (SetupTempRoot <> '') and IsDirectoryWithinRoot(NormalizedPath, SetupTempRoot) then
  begin
    Result := True;
    Exit;
  end;

  if PathContainsSegment(UpperBoundedPath, '\APPDATA\LOCAL\TEMP\') or
     PathContainsSegment(UpperBoundedPath, '\APPDATA\LOCAL\DESKBOX\UPDATES\') then
  begin
    Result := True;
    Exit;
  end;

  // Exclude repository build and packaging output directories.
  if PathContainsSegment(UpperBoundedPath, '\STEAMAPPS\COMMON\') or
     PathContainsSegment(UpperBoundedPath, '\BIN\DEBUG\') or
     PathContainsSegment(UpperBoundedPath, '\BIN\RELEASE\') or
     PathContainsSegment(UpperBoundedPath, '\.ARTIFACTS\') or
     PathContainsSegment(UpperBoundedPath, '\ARTIFACTS\') or
     PathContainsSegment(UpperBoundedPath, '\APPPACKAGES\') then
  begin
    Result := True;
    Exit;
  end;
end;

function InstallCandidateListContains(Path: string): Boolean;
var
  Needle: string;
  Haystack: string;
begin
  Needle := Uppercase(#13#10 + NormalizeDirPath(Path) + #13#10);
  Haystack := Uppercase(#13#10 + ExistingInstallCandidates + #13#10);
  Result := Pos(Needle, Haystack) > 0;
end;

procedure AddInstallCandidate(Path: string; Source: string; RequireExecutable: Boolean);
var
  NormalizedPath: string;
begin
  NormalizedPath := NormalizeDirPath(Path);
  if (NormalizedPath = '') or InstallCandidateListContains(NormalizedPath) then
    Exit;

  if RequireExecutable then
  begin
    if not IsDeskBoxInstallPath(NormalizedPath) then
      Exit;
  end
  else if not IsRegisteredDeskBoxInstallPath(NormalizedPath) then
    Exit;

  if ExistingInstallCandidates = '' then
    ExistingInstallCandidates := NormalizedPath
  else
    ExistingInstallCandidates := ExistingInstallCandidates + #13#10 + NormalizedPath;

  ExistingInstallCount := ExistingInstallCount + 1;
  if ExistingInstallPath = '' then
    ExistingInstallPath := NormalizedPath;

  Log('DeskBox install candidate detected from ' + Source + ': ' + NormalizedPath);
end;

procedure AddHeuristicInstallCandidate(Path: string; Source: string; RequireExecutable: Boolean);
var
  NormalizedPath: string;
begin
  NormalizedPath := NormalizeDirPath(Path);
  if NormalizedPath = '' then
    Exit;

  if IsExcludedHeuristicInstallPath(NormalizedPath) then
  begin
    Log('DeskBox ignored excluded heuristic install candidate from ' + Source + ': ' + NormalizedPath);
    Exit;
  end;

  AddInstallCandidate(NormalizedPath, Source, RequireExecutable);
end;

procedure AddRegistryInstallCandidate(RootKey: Integer; KeyName: string; Source: string);
var
  InstallPath: string;
begin
  InstallPath := '';
  if RegQueryStringValue(RootKey, KeyName, 'InstallLocation', InstallPath) then
    AddInstallCandidate(InstallPath, Source, False);
end;

procedure AddStartupRunInstallCandidate(RootKey: Integer; KeyName: string; Source: string);
var
  CommandValue: string;
  ExecutablePath: string;
begin
  CommandValue := '';
  if not RegQueryStringValue(RootKey, KeyName, 'DeskBox', CommandValue) then
    Exit;

  ExecutablePath := ExtractExecutablePath(CommandValue);
  if (ExecutablePath = '') or
     (CompareText(ExtractFileName(ExecutablePath), DeskBoxLegacyExeName) <> 0) then
    Exit;

  AddHeuristicInstallCandidate(ExtractFileDir(ExecutablePath), Source, True);
end;

function IsLoadedUserAccountSid(SubkeyName: string): Boolean;
var
  UpperName: string;
  ClassesSuffix: string;
begin
  Result := False;
  UpperName := Uppercase(Trim(SubkeyName));
  if (UpperName = '') or
     (UpperName = '.DEFAULT') or
     (UpperName = 'S-1-5-18') or
     (UpperName = 'S-1-5-19') or
     (UpperName = 'S-1-5-20') then
    Exit;

  if Pos('S-1-', UpperName) <> 1 then
    Exit;

  ClassesSuffix := '_CLASSES';
  if (Length(UpperName) > Length(ClassesSuffix)) and
     (Copy(UpperName, Length(UpperName) - Length(ClassesSuffix) + 1, Length(ClassesSuffix)) = ClassesSuffix) then
    Exit;

  Result := True;
end;

function RegistryKeyMatchesInstallPath(
  RootKey: Integer;
  KeyName: string;
  CandidatePath: string): Boolean;
var
  RegisteredPath: string;
begin
  Result := False;
  RegisteredPath := '';
  if RegQueryStringValue(RootKey, KeyName, 'InstallLocation', RegisteredPath) then
    Result := SameInstallPath(RegisteredPath, CandidatePath);
end;

function HasMachineRegistrationForPath(CandidatePath: string): Boolean;
begin
  Result :=
    RegistryKeyMatchesInstallPath(HKEY_LOCAL_MACHINE, DeskBoxInstallStateKey, CandidatePath) or
    RegistryKeyMatchesInstallPath(HKEY_LOCAL_MACHINE, DeskBoxUninstallKey, CandidatePath) or
    RegistryKeyMatchesInstallPath(HKEY_LOCAL_MACHINE, DeskBoxWowUninstallKey, CandidatePath);
end;

function HasCurrentUserRegistrationForPath(CandidatePath: string): Boolean;
begin
  Result :=
    RegistryKeyMatchesInstallPath(HKEY_CURRENT_USER, DeskBoxInstallStateKey, CandidatePath) or
    RegistryKeyMatchesInstallPath(HKEY_CURRENT_USER, DeskBoxUninstallKey, CandidatePath) or
    RegistryKeyMatchesInstallPath(HKEY_CURRENT_USER, DeskBoxWowUninstallKey, CandidatePath);
end;

function HasLoadedUserHiveRegistrationForPath(CandidatePath: string): Boolean;
var
  UserSids: TArrayOfString;
  Index: Integer;
  Sid: string;
begin
  Result := False;
  if not RegGetSubkeyNames(HKEY_USERS, '', UserSids) then
    Exit;

  for Index := 0 to GetArrayLength(UserSids) - 1 do
  begin
    Sid := UserSids[Index];
    if IsLoadedUserAccountSid(Sid) then
    begin
      if RegistryKeyMatchesInstallPath(HKEY_USERS, Sid + '\' + DeskBoxInstallStateKey, CandidatePath) or
         RegistryKeyMatchesInstallPath(HKEY_USERS, Sid + '\' + DeskBoxUninstallKey, CandidatePath) or
         RegistryKeyMatchesInstallPath(HKEY_USERS, Sid + '\' + DeskBoxWowUninstallKey, CandidatePath) then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;
end;

function TryReadShortcutTarget(ShortcutPath: string; var TargetPath: string): Boolean;
var
  ShellObject: Variant;
  ShortcutObject: Variant;
begin
  Result := False;
  TargetPath := '';
  if not FileExists(ShortcutPath) then
    Exit;

  try
    ShellObject := CreateOleObject('WScript.Shell');
    ShortcutObject := ShellObject.CreateShortcut(ShortcutPath);
    TargetPath := Trim(Format('%s', [ShortcutObject.TargetPath]));
    Result := TargetPath <> '';
  except
    Log('DeskBox could not inspect shortcut: ' + ShortcutPath);
  end;
end;

function ShortcutTargetsInstall(ShortcutPath: string; InstallPath: string): Boolean;
var
  TargetPath: string;
begin
  Result :=
    TryReadShortcutTarget(ShortcutPath, TargetPath) and
    SameInstallPath(ExtractFileDir(TargetPath), InstallPath) and
    (CompareText(ExtractFileName(TargetPath), DeskBoxLegacyExeName) = 0);
end;

procedure AddShortcutInstallCandidate(ShortcutPath: string);
var
  TargetPath: string;
  TargetDirectory: string;
begin
  if not TryReadShortcutTarget(ShortcutPath, TargetPath) then
    Exit;

  if CompareText(ExtractFileName(TargetPath), DeskBoxLegacyExeName) <> 0 then
    Exit;

  TargetDirectory := ExtractFileDir(TargetPath);
  AddInstallCandidate(TargetDirectory, 'shortcut ' + ShortcutPath, True);
end;

procedure AddHeuristicShortcutInstallCandidate(ShortcutPath: string);
var
  TargetPath: string;
begin
  if not TryReadShortcutTarget(ShortcutPath, TargetPath) then
    Exit;

  if CompareText(ExtractFileName(TargetPath), DeskBoxLegacyExeName) <> 0 then
    Exit;

  AddHeuristicInstallCandidate(ExtractFileDir(TargetPath), 'profile shortcut ' + ShortcutPath, True);
end;

procedure AddLoadedUserHivesCandidates;
var
  UserSids: TArrayOfString;
  Index: Integer;
  Sid: string;
begin
  if not IsAdminInstallMode then
    Exit;

  if not RegGetSubkeyNames(HKEY_USERS, '', UserSids) then
    Exit;

  for Index := 0 to GetArrayLength(UserSids) - 1 do
  begin
    Sid := UserSids[Index];
    if IsLoadedUserAccountSid(Sid) then
    begin
      AddRegistryInstallCandidate(HKEY_USERS, Sid + '\' + DeskBoxUninstallKey, 'HKU ' + Sid + ' uninstall');
      AddRegistryInstallCandidate(HKEY_USERS, Sid + '\' + DeskBoxWowUninstallKey, 'HKU ' + Sid + ' 32-bit uninstall');
      AddRegistryInstallCandidate(HKEY_USERS, Sid + '\' + DeskBoxInstallStateKey, 'HKU ' + Sid + ' DeskBox install state');
      AddStartupRunInstallCandidate(HKEY_USERS, Sid + '\' + DeskBoxInstallStartupRunKey, 'HKU ' + Sid + ' Run startup');
    end;
  end;
end;

function IsInstallStartupTaskName(TaskName: string): Boolean;
begin
  Result :=
    (CompareText(TaskName, DeskBoxInstallStartupTaskPrefix) = 0) or
    (Pos(Uppercase(DeskBoxInstallStartupTaskPrefix + '-'), Uppercase(TaskName)) = 1);
end;

procedure AddStartupScheduledTaskCandidates;
var
  ScheduleService: Variant;
  RootFolder: Variant;
  RegisteredTasks: Variant;
  RegisteredTask: Variant;
  TaskDefinition: Variant;
  Actions: Variant;
  Action: Variant;
  ActionPath: string;
  ExecutablePath: string;
  TaskName: string;
  TaskIndex: Integer;
  ActionIndex: Integer;
begin
  try
    ScheduleService := CreateOleObject('Schedule.Service');
    ScheduleService.Connect;
    RootFolder := ScheduleService.GetFolder('\');
    RegisteredTasks := RootFolder.GetTasks(1);

    for TaskIndex := 1 to RegisteredTasks.Count do
    begin
      try
        RegisteredTask := RegisteredTasks.Item(TaskIndex);
        TaskName := RegisteredTask.Name;
        if IsInstallStartupTaskName(TaskName) then
        begin
          TaskDefinition := RegisteredTask.Definition;
          Actions := TaskDefinition.Actions;
          for ActionIndex := 1 to Actions.Count do
          begin
            ActionPath := '';
            try
              Action := Actions.Item(ActionIndex);
              ActionPath := Action.Path;
            except
              ActionPath := '';
            end;

            ExecutablePath := UnquoteExecutablePath(ActionPath);
            if (ExecutablePath <> '') and
               (CompareText(ExtractFileName(ExecutablePath), DeskBoxLegacyExeName) = 0) then
              AddHeuristicInstallCandidate(
                ExtractFileDir(ExecutablePath),
                'startup scheduled task ' + TaskName,
                True);
          end;
        end;
      except
        // Skip unreadable/other-user tasks without aborting discovery of remaining tasks.
      end;
    end;
  except
    Log('DeskBox startup scheduled tasks could not be inspected during install discovery.');
  end;
end;

procedure AddAllUserProfileInstallCandidates;
var
  UsersRoot: string;
  ProfileRoot: string;
  FindRec: TFindRec;
begin
  if not IsAdminInstallMode then
    Exit;

  UsersRoot := GetUsersRootPath;
  if (UsersRoot = '') or (not DirExists(UsersRoot)) then
    Exit;

  if FindFirst(AddBackslash(UsersRoot) + '*', FindRec) then
  begin
    try
      repeat
        if ((FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and
           (not IsSharedOrTemplateProfileDirName(FindRec.Name)) then
        begin
          ProfileRoot := AddBackslash(UsersRoot) + FindRec.Name;
          AddHeuristicInstallCandidate(
            ProfileRoot + '\AppData\Local\Programs\DeskBox',
            'user profile default path (' + FindRec.Name + ')',
            True);
          AddHeuristicInstallCandidate(
            ProfileRoot + '\AppData\Local\DeskBox',
            'user profile legacy path (' + FindRec.Name + ')',
            True);
          AddHeuristicShortcutInstallCandidate(ProfileRoot + '\Desktop\DeskBox.lnk');
          AddHeuristicShortcutInstallCandidate(
            ProfileRoot + '\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\DeskBox.lnk');
          AddHeuristicShortcutInstallCandidate(
            ProfileRoot + '\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\DeskBox.lnk');
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function HasAnyInstallFootprintForPath(CandidatePath: string): Boolean;
var
  NormalizedPath: string;
begin
  NormalizedPath := NormalizeDirPath(CandidatePath);
  Result :=
    (NormalizedPath <> '') and
    (HasMachineRegistrationForPath(NormalizedPath) or
     HasCurrentUserRegistrationForPath(NormalizedPath) or
     HasLoadedUserHiveRegistrationForPath(NormalizedPath) or
     FileExists(AddBackslash(NormalizedPath) + 'unins000.dat') or
     FileExists(AddBackslash(NormalizedPath) + 'unins000.exe') or
     SameInstallPath(NormalizedPath, ExpandConstant('{commonpf}\DeskBox')) or
     SameInstallPath(NormalizedPath, ExpandConstant('{commonpf32}\DeskBox')) or
     SameInstallPath(NormalizedPath, ExpandConstant('{localappdata}\Programs\DeskBox')) or
     SameInstallPath(NormalizedPath, ExpandConstant('{localappdata}\DeskBox')));
end;

procedure AddRunningUnregisteredProcessPath(CandidatePath: string; Source: string);
var
  NormalizedPath: string;
  Count: Integer;
  Index: Integer;
begin
  NormalizedPath := NormalizeDirPath(CandidatePath);
  if NormalizedPath = '' then
    Exit;

  Count := GetArrayLength(RunningUnregisteredProcessPaths);
  for Index := 0 to Count - 1 do
  begin
    if SameInstallPath(RunningUnregisteredProcessPaths[Index], NormalizedPath) then
      Exit;
  end;

  SetArrayLength(RunningUnregisteredProcessPaths, Count + 1);
  RunningUnregisteredProcessPaths[Count] := NormalizedPath;
  Log('DeskBox ignored unregistered process from ' + Source + ': ' + NormalizedPath);
end;

procedure AddRunningExecutableCandidate(RawExecutablePath: string; Source: string);
var
  ExecutablePath: string;
  CandidateDir: string;
begin
  ExecutablePath := UnquoteExecutablePath(RawExecutablePath);
  if (ExecutablePath = '') or
     (CompareText(ExtractFileName(ExecutablePath), DeskBoxLegacyExeName) <> 0) then
    Exit;

  CandidateDir := NormalizeDirPath(ExtractFileDir(ExecutablePath));
  if IsExcludedHeuristicInstallPath(CandidateDir) then
  begin
    Log('DeskBox ignored excluded running process from ' + Source + ': ' + CandidateDir);
    Exit;
  end;

  if HasAnyInstallFootprintForPath(CandidateDir) then
    AddHeuristicInstallCandidate(CandidateDir, Source, True)
  else
    AddRunningUnregisteredProcessPath(CandidateDir, Source);
end;

function AddRunningProcessCandidatesViaWin32: Boolean;
var
  Pids: TDeskBoxPidBuffer;
  BytesReturned: Cardinal;
  Count: Integer;
  Index: Integer;
  SelfPid: Cardinal;
  Pid: Cardinal;
  ExecutablePath: string;
begin
  Result := False;
  if IsUninstaller then
    Exit;

  BytesReturned := 0;
  if K32EnumProcesses(Pids, DeskBoxPidBufferCapacity * 4, BytesReturned) = 0 then
    Exit;

  Result := True;
  SelfPid := GetCurrentProcessId;
  Count := Integer(BytesReturned div 4);
  if Count > DeskBoxPidBufferCapacity then
    Count := DeskBoxPidBufferCapacity;

  for Index := 0 to Count - 1 do
  begin
    Pid := Pids.Ids[Index];
    if (Pid = 0) or (Pid = SelfPid) then
      Continue;

    if TryQueryProcessExecutablePath(Pid, ExecutablePath) then
      AddRunningExecutableCandidate(ExecutablePath, 'running DeskBox.exe process (Win32)');
  end;
end;

procedure AddRunningProcessInstallCandidates;
var
  Locator: Variant;
  Service: Variant;
  Processes: Variant;
  ProcessItem: Variant;
  ExecutablePathValue: Variant;
  ExecutablePath: string;
  Count: Integer;
  Index: Integer;
  Win32Succeeded: Boolean;
begin
  Win32Succeeded := AddRunningProcessCandidatesViaWin32;
  if Win32Succeeded then
    Exit;

  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\cimv2');
    Processes := Service.ExecQuery('SELECT ExecutablePath FROM Win32_Process WHERE Name = ''DeskBox.exe''');
    Count := Processes.Count;
    for Index := 0 to Count - 1 do
    begin
      ProcessItem := Processes.ItemIndex(Index);
      ExecutablePathValue := ProcessItem.ExecutablePath;
      if (not VarIsNull(ExecutablePathValue)) and (not VarIsEmpty(ExecutablePathValue)) then
      begin
        ExecutablePath := ExecutablePathValue;
        AddRunningExecutableCandidate(ExecutablePath, 'running DeskBox.exe process');
      end;
    end;
  except
    Log('DeskBox WMI running-process fallback failed (' + GetExceptionMessage + ').');
  end;
end;

procedure CollectDirectInstallCandidates;
begin
  ExistingInstallPath := '';
  ExistingInstallCount := 0;
  ExistingInstallCandidates := '';
  SetArrayLength(RunningUnregisteredProcessPaths, 0);

  AddRegistryInstallCandidate(HKEY_CURRENT_USER, DeskBoxUninstallKey, 'HKCU uninstall');
  AddRegistryInstallCandidate(HKEY_CURRENT_USER, DeskBoxWowUninstallKey, 'HKCU 32-bit uninstall');
  AddRegistryInstallCandidate(HKEY_LOCAL_MACHINE, DeskBoxUninstallKey, 'HKLM uninstall');
  AddRegistryInstallCandidate(HKEY_LOCAL_MACHINE, DeskBoxWowUninstallKey, 'HKLM 32-bit uninstall');
  AddRegistryInstallCandidate(HKEY_CURRENT_USER, DeskBoxInstallStateKey, 'HKCU DeskBox install state');
  AddRegistryInstallCandidate(HKEY_LOCAL_MACHINE, DeskBoxInstallStateKey, 'HKLM DeskBox install state');

  AddInstallCandidate(ExpandConstant('{localappdata}\Programs\DeskBox'), 'current default path', True);
  AddInstallCandidate(ExpandConstant('{localappdata}\DeskBox'), 'legacy user path', True);
  AddInstallCandidate(ExpandConstant('{commonpf}\DeskBox'), 'default Program Files path', True);
  AddInstallCandidate(ExpandConstant('{commonpf32}\DeskBox'), 'default Program Files (x86) path', True);

  AddShortcutInstallCandidate(ExpandConstant('{userprograms}\DeskBox.lnk'));
  AddShortcutInstallCandidate(ExpandConstant('{commonprograms}\DeskBox.lnk'));
  AddShortcutInstallCandidate(ExpandConstant('{userdesktop}\DeskBox.lnk'));
  AddShortcutInstallCandidate(ExpandConstant('{commondesktop}\DeskBox.lnk'));
  AddShortcutInstallCandidate(ExpandConstant('{userstartup}\DeskBox.lnk'));
  AddShortcutInstallCandidate(ExpandConstant('{commonstartup}\DeskBox.lnk'));
  AddShortcutInstallCandidate(ExpandConstant('{userappdata}\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar\DeskBox.lnk'));

  AddStartupRunInstallCandidate(HKEY_CURRENT_USER, DeskBoxInstallStartupRunKey, 'HKCU Run startup');
  AddStartupRunInstallCandidate(HKEY_LOCAL_MACHINE, DeskBoxInstallStartupRunKey, 'HKLM Run startup');
  AddStartupRunInstallCandidate(HKEY_LOCAL_MACHINE, DeskBoxInstallWowStartupRunKey, 'HKLM 32-bit Run startup');
  AddLoadedUserHivesCandidates;
  AddStartupScheduledTaskCandidates;
  AddAllUserProfileInstallCandidates;
  AddRunningProcessInstallCandidates;
end;

function TryReadExplicitDirectory(var DirectoryPath: string): Boolean;
var
  Index: Integer;
  Parameter: string;
  Prefix: string;
begin
  Result := False;
  DirectoryPath := '';
  Prefix := '/DIR=';

  for Index := 1 to ParamCount do
  begin
    Parameter := ParamStr(Index);
    if CompareText(Copy(Parameter, 1, Length(Prefix)), Prefix) = 0 then
    begin
      DirectoryPath := Copy(Parameter, Length(Prefix) + 1, MaxInt);
      if (Length(DirectoryPath) >= 2) and
         (Copy(DirectoryPath, 1, 1) = '"') and
         (Copy(DirectoryPath, Length(DirectoryPath), 1) = '"') then
        DirectoryPath := Copy(DirectoryPath, 2, Length(DirectoryPath) - 2);

      DirectoryPath := Trim(DirectoryPath);
      Result := DirectoryPath <> '';
      Exit;
    end;
  end;
end;

function GetDefaultInstallDir(Param: string): string;
begin
  if DirectInstallUpgrade and (ExistingInstallPath <> '') then
    Result := ExistingInstallPath
  else
    Result := ExpandConstant('{autopf}\DeskBox');
end;

function GetInstallScopeName(Param: string): string;
begin
  if IsAdminInstallMode then
    Result := 'all-users'
  else
    Result := 'current-user';
end;

function BuildInstallCandidateList: string;
begin
  Result := ExistingInstallCandidates;
  StringChangeEx(Result, #13#10, #13#10 + '  ', True);
  if Result <> '' then
    Result := '  ' + Result;
end;

function ShouldSuppressDirectInstallMessages: Boolean;
var
  Index: Integer;
  Parameter: string;
begin
  Result := False;
  for Index := 1 to ParamCount do
  begin
    Parameter := Uppercase(ParamStr(Index));
    if (Parameter = '/VERYSILENT') or (Parameter = '/SUPPRESSMSGBOXES') then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function HasInstallerCmdArg(ArgName: string): Boolean;
var
  Index: Integer;
begin
  Result := False;
  for Index := 1 to ParamCount do
  begin
    if CompareText(ParamStr(Index), ArgName) = 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function IsSilentInstallerRun: Boolean;
begin
  Result :=
    ShouldSuppressDirectInstallMessages or
    HasInstallerCmdArg('/SILENT');
end;

function CanMigrateCurrentUserInstallPath(CandidatePath: string): Boolean;
begin
  Result :=
    (NormalizeDirPath(CandidatePath) <> '') and
    (not HasMachineRegistrationForPath(CandidatePath)) and
    (HasCurrentUserRegistrationForPath(CandidatePath) or
     (IsPerUserProfileInstallPath(CandidatePath) and
      (not IsOtherUserProfileInstallPath(CandidatePath))));
end;

function IsPerUserMigrationTargetCompatible(ExplicitDirectory: string; CandidatePath: string): Boolean;
begin
  if Trim(ExplicitDirectory) = '' then
  begin
    Result := True;
    Exit;
  end;

  Result :=
    (not SameInstallPath(ExplicitDirectory, CandidatePath)) and
    (not IsPerUserProfileInstallPath(ExplicitDirectory));
end;

function BuildPerUserMigrateAllUsersParams: string;
begin
  Result := '/ALLUSERS /MIGRATEPERUSER /LANG=' + ActiveLanguage;
end;

function ResolvePerUserUninstallerPath(InstallPath: string; var UninstallerPath: string): Boolean;
var
  UninstallCommand: string;
  CandidatePath: string;
begin
  Result := False;
  UninstallerPath := '';
  InstallPath := NormalizeDirPath(InstallPath);
  if InstallPath = '' then
    Exit;

  if RegQueryStringValue(HKEY_CURRENT_USER, DeskBoxUninstallKey, 'UninstallString', UninstallCommand) then
  begin
    CandidatePath := UnquoteExecutablePath(UninstallCommand);
    if (CandidatePath <> '') and
       SameInstallPath(ExtractFileDir(CandidatePath), InstallPath) and
       FileExists(CandidatePath) then
    begin
      UninstallerPath := CandidatePath;
      Result := True;
      Exit;
    end;
  end;

  if RegQueryStringValue(HKEY_CURRENT_USER, DeskBoxWowUninstallKey, 'UninstallString', UninstallCommand) then
  begin
    CandidatePath := UnquoteExecutablePath(UninstallCommand);
    if (CandidatePath <> '') and
       SameInstallPath(ExtractFileDir(CandidatePath), InstallPath) and
       FileExists(CandidatePath) then
    begin
      UninstallerPath := CandidatePath;
      Result := True;
      Exit;
    end;
  end;

  CandidatePath := AddBackslash(InstallPath) + 'unins000.exe';
  if FileExists(CandidatePath) then
  begin
    UninstallerPath := CandidatePath;
    Result := True;
  end;
end;

function StartupCommandTargetsInstallPath(CommandValue: string; InstallPath: string): Boolean;
var
  ExecutablePath: string;
begin
  ExecutablePath := ExtractExecutablePath(CommandValue);
  Result :=
    (ExecutablePath <> '') and
    (CompareText(ExtractFileName(ExecutablePath), DeskBoxLegacyExeName) = 0) and
    SameInstallPath(ExtractFileDir(ExecutablePath), InstallPath);
end;

function StartupApprovalDisabled(KeyName, ValueName: string): Boolean;
var
  Approval: AnsiString;
begin
  Result := False;
  if not RegValueExists(HKEY_CURRENT_USER, KeyName, ValueName) then Exit;
  // A present but unreadable approval must not turn into an opt-in.
  Result := True;
  if RegQueryBinaryValue(HKEY_CURRENT_USER, KeyName, ValueName, Approval) then
    Result := (Length(Approval) > 0) and ((Ord(Approval[1]) and 1) <> 0);
end;

function StartupAccountMatches(UserId: string): Boolean;
var
  ProfilePath: string;
begin
  Result := (CompareText(UserId, GetUserNameString) = 0) or
    (CompareText(UserId, GetEnv('USERDOMAIN') + '\' + GetUserNameString) = 0);
  if (not Result) and IsLoadedUserAccountSid(UserId) then
    if RegQueryStringValue(HKEY_LOCAL_MACHINE,
         'Software\Microsoft\Windows NT\CurrentVersion\ProfileList\' + UserId,
         'ProfileImagePath', ProfilePath) then
      Result := SameInstallPath(ProfilePath, GetEnv('USERPROFILE'));
end;

function DetectPerUserAutoStartForPath(InstallPath: string): Boolean;
var
  CommandValue: string;
  TaskEnabled: Boolean;
  Triggers, Trigger: Variant;
  ScheduleService: Variant;
  RootFolder: Variant;
  RegisteredTasks: Variant;
  RegisteredTask: Variant;
  TaskDefinition: Variant;
  Actions: Variant;
  Action: Variant;
  ActionPath: string;
  ExecutablePath: string;
  TaskName: string;
  TaskIndex: Integer;
  ActionIndex: Integer;
begin
  Result := False;
  PendingPerUserMigrationOptOut := False;
  InstallPath := NormalizeDirPath(InstallPath);
  if (InstallPath = '') or IsOtherUserProfileInstallPath(InstallPath) then Exit;

  if RegQueryStringValue(HKEY_CURRENT_USER, DeskBoxInstallStartupRunKey, 'DeskBox', CommandValue) and
     StartupCommandTargetsInstallPath(CommandValue, InstallPath) then
  begin
    PendingPerUserMigrationOptOut := StartupApprovalDisabled(
      'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run', 'DeskBox');
    if PendingPerUserMigrationOptOut then Exit;
    Result := True;
  end;

  if ShortcutTargetsInstall(ExpandConstant('{userstartup}\DeskBox.lnk'), InstallPath) then
  begin
    PendingPerUserMigrationOptOut := StartupApprovalDisabled(
      'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder', 'DeskBox.lnk');
    if PendingPerUserMigrationOptOut then
    begin
      Result := False;
      Exit;
    end;
    Result := True;
  end;

  try
    ScheduleService := CreateOleObject('Schedule.Service');
    ScheduleService.Connect;
    RootFolder := ScheduleService.GetFolder('\');
    RegisteredTasks := RootFolder.GetTasks(1);
    for TaskIndex := 1 to RegisteredTasks.Count do
    begin
      try
        RegisteredTask := RegisteredTasks.Item(TaskIndex);
        TaskName := RegisteredTask.Name;
        if IsInstallStartupTaskName(TaskName) then
        begin
          TaskDefinition := RegisteredTask.Definition;
          if not StartupAccountMatches(TaskDefinition.Principal.UserId) then Continue;
          Actions := TaskDefinition.Actions;
          for ActionIndex := 1 to Actions.Count do
          begin
            ActionPath := '';
            try
              Action := Actions.Item(ActionIndex);
              ActionPath := Action.Path;
            except
              ActionPath := '';
            end;

            ExecutablePath := UnquoteExecutablePath(ActionPath);
            if (ExecutablePath <> '') and
               (CompareText(ExtractFileName(ExecutablePath), DeskBoxLegacyExeName) = 0) and
               SameInstallPath(ExtractFileDir(ExecutablePath), InstallPath) then
            begin
              // Disabled tasks and logon triggers veto any other active entry.
              TaskEnabled := RegisteredTask.Enabled;
              Triggers := TaskDefinition.Triggers;
              if TaskEnabled and (Triggers.Count = 1) then
              begin
                Trigger := Triggers.Item(1);
                TaskEnabled := Trigger.Enabled;
              end;
              if not TaskEnabled then
              begin
                PendingPerUserMigrationOptOut := True;
                Result := False;
                Exit;
              end;
              Result := True;
            end;
          end;
        end;
      except
      end;
    end;
  except
  end;
end;

procedure ClearOwnerCheckedCurrentUserRegistry(InstallPath: string);
var
  CommandValue: string;
begin
  InstallPath := NormalizeDirPath(InstallPath);
  if InstallPath = '' then
    Exit;

  if RegistryKeyMatchesInstallPath(HKEY_CURRENT_USER, DeskBoxUninstallKey, InstallPath) then
    RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, DeskBoxUninstallKey);
  if RegistryKeyMatchesInstallPath(HKEY_CURRENT_USER, DeskBoxWowUninstallKey, InstallPath) then
    RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, DeskBoxWowUninstallKey);
  if RegistryKeyMatchesInstallPath(HKEY_CURRENT_USER, DeskBoxInstallStateKey, InstallPath) then
    RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, DeskBoxInstallStateKey);

  if RegQueryStringValue(HKEY_CURRENT_USER, DeskBoxInstallStartupRunKey, 'DeskBox', CommandValue) and
     StartupCommandTargetsInstallPath(CommandValue, InstallPath) then
    RegDeleteValue(HKEY_CURRENT_USER, DeskBoxInstallStartupRunKey, 'DeskBox');
end;

procedure RemoveOwnerCheckedPerUserShortcuts(InstallPath: string);
var
  ShortcutPath: string;
begin
  InstallPath := NormalizeDirPath(InstallPath);
  if InstallPath = '' then
    Exit;

  ShortcutPath := ExpandConstant('{userdesktop}\DeskBox.lnk');
  if ShortcutTargetsInstall(ShortcutPath, InstallPath) then
    DeleteFile(ShortcutPath);

  ShortcutPath := ExpandConstant('{userprograms}\DeskBox.lnk');
  if ShortcutTargetsInstall(ShortcutPath, InstallPath) then
    DeleteFile(ShortcutPath);

  ShortcutPath := ExpandConstant('{userstartup}\DeskBox.lnk');
  if ShortcutTargetsInstall(ShortcutPath, InstallPath) then
    DeleteFile(ShortcutPath);
end;

function MigrateOutOldPerUserInstallation(InstallPath: string; var ErrorText: string): Boolean;
var
  UninstallerPath: string;
  OldExePath: string;
  ResultCode: Integer;
  PollAttempt: Integer;
  UninstallVerified: Boolean;
begin
  Result := False;
  ErrorText := '';
  InstallPath := NormalizeDirPath(InstallPath);
  if InstallPath = '' then
  begin
    Result := True;
    Exit;
  end;

  UninstallVerified := False;
  OldExePath := AddBackslash(InstallPath) + DeskBoxLegacyExeName;
  if (not HasCurrentUserRegistrationForPath(InstallPath)) or
     HasMachineRegistrationForPath(InstallPath) or IsOtherUserProfileInstallPath(InstallPath) then
  begin
    ErrorText := FmtMessage(ExpandConstant('{cm:PerUserMigrateCleanupFailed}'), [InstallPath]);
    Exit;
  end;
  if ResolvePerUserUninstallerPath(InstallPath, UninstallerPath) and
     (CompareText(ExtractFileName(UninstallerPath), 'unins000.exe') = 0) and
     (not IsPathReparsePoint(UninstallerPath)) and (not IsPathReparsePoint(InstallPath)) then
  begin
    Log('DeskBox migrating out per-user installation using uninstaller: ' + UninstallerPath);
    ResultCode := 0;
    if ExecAsOriginalUser(UninstallerPath, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', InstallPath, SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    begin
      Log('DeskBox per-user uninstaller phase 1 completed with exitCode=' + IntToStr(ResultCode) + '.');
      if ResultCode <> 0 then
      begin
        ErrorText := FmtMessage(ExpandConstant('{cm:PerUserMigrateCleanupFailed}'), [InstallPath]);
        Exit;
      end;
      UninstallVerified := True;
      // Inno Setup uninstallers hand off final file/registry cleanup to a
      // temporary second-phase helper process before self-deleting. Wait up
      // to 15 seconds for the old executable and uninstaller to finish vanishing.
      for PollAttempt := 1 to 75 do
      begin
        if (not FileExists(UninstallerPath)) and
           (not FileExists(OldExePath)) and
           (not HasCurrentUserRegistrationForPath(InstallPath)) then
          Break;
        Sleep(200);
      end;
    end
    else
      Log('DeskBox per-user uninstaller launch failed with errorCode=' + IntToStr(ResultCode) + '.');
  end;

  if (not UninstallVerified) or FileExists(UninstallerPath) then
  begin
    ErrorText := FmtMessage(ExpandConstant('{cm:PerUserMigrateCleanupFailed}'), [InstallPath]);
    Log('DeskBox left scope migration pending because the previous uninstaller did not finish.');
    Exit;
  end;

  if not FileExists(OldExePath) then
  begin
    ClearOwnerCheckedCurrentUserRegistry(InstallPath);
    RemoveOwnerCheckedPerUserShortcuts(InstallPath);
  end;

  if FileExists(OldExePath) or HasCurrentUserRegistrationForPath(InstallPath) then
  begin
    ErrorText := FmtMessage(ExpandConstant('{cm:PerUserMigrateCleanupFailed}'), [InstallPath]);
    Log('DeskBox per-user migration failed: previous installation still present at ' + InstallPath);
    Exit;
  end;

  Log('DeskBox per-user migration cleanup succeeded for: ' + InstallPath);
  Result := True;
end;

procedure RestoreMigratedStartupFromState(TargetDir, StateKey, RunKey: string; AllUsers: Boolean);
var
  ExePath, PendingDir, ExistingRun: string;
begin
  if InstalledProxyCheckFailed or not AllUsers or PendingPerUserMigrationOptOut then Exit;
  if not PendingPerUserMigrationAutoStart then
    if not RegQueryStringValue(HKEY_CURRENT_USER, StateKey, 'PendingStartupRepairDir', PendingDir)
       or not SameInstallPath(PendingDir, TargetDir) then Exit;
  if (PendingPerUserMigrationSourcePath <> '') and
     IsOtherUserProfileInstallPath(PendingPerUserMigrationSourcePath) then
    Exit;

  TargetDir := NormalizeDirPath(TargetDir);
  ExePath := AddBackslash(TargetDir) + DeskBoxLegacyExeName;
  if not FileExists(ExePath) then
    Exit;

  // A repair can be much later. Never overwrite a new owner's startup command.
  if RegValueExists(HKEY_CURRENT_USER, RunKey, 'DeskBox') then
    if (not RegQueryStringValue(HKEY_CURRENT_USER, RunKey, 'DeskBox', ExistingRun)) or
       (not StartupCommandTargetsInstallPath(ExistingRun, TargetDir)) then
    begin
      Log('DeskBox preserved a different startup target during migration repair.');
      Exit;
    end;

  if RegWriteStringValue(
       HKEY_CURRENT_USER,
       RunKey,
       'DeskBox',
       '"' + ExePath + '" --startup') then
  begin
    RegDeleteValue(HKEY_CURRENT_USER, StateKey, 'PendingStartupRepairDir');
    Log('DeskBox restored autostart Run entry after per-user migration: ' + ExePath);
  end
  else
    Log('DeskBox could not write autostart Run entry after per-user migration.');
end;

procedure RestoreMigratedPerUserAutoStart(TargetDir: string);
begin
  RestoreMigratedStartupFromState(TargetDir, DeskBoxInstallStateKey, DeskBoxInstallStartupRunKey, IsAdminInstallMode);
end;

const
  // PE machine field (IMAGE_FILE_HEADER.Machine) of an ARM64 image. The
  // guard below only blocks this one direction: the x64 installer is the
  // default download everywhere, so it is the one that lands on ARM64
  // machines by accident; the deliberate x64 -> ARM64 conversion stays open.
  DESKBOX_PE_MACHINE_ARM64 = $AA64;

function ExpectedInstallerPeMachine: Integer;
begin
  Result := {#DeskBoxInstallerPeMachineHex};
end;

// Read the binary PE fields into preallocated byte strings. A zero-length
// buffer cannot receive a TStream.Read, even for a healthy executable.
function TryReadPeMachine(FileName: string; var Machine: Integer): Boolean;
var
  Stream: TFileStream;
  S: AnsiString;
  PeOffset: Integer;
begin
  Result := False;
  Machine := 0;
  if not FileExists(FileName) then
    Exit;
  try
    Stream := TFileStream.Create(FileName, fmOpenRead or fmShareDenyNone);
    try
      if Stream.Size < $40 then
        Exit;
      Stream.Seek($3C, soFromBeginning);
      SetLength(S, 4);
      if Stream.Read(S, 4) <> 4 then
        Exit;
      PeOffset := Ord(S[1]) or (Ord(S[2]) shl 8) or (Ord(S[3]) shl 16) or
        (Ord(S[4]) shl 24);
      if (PeOffset < 0) or (PeOffset + 6 > Stream.Size) then
        Exit;
      Stream.Seek(PeOffset, soFromBeginning);
      SetLength(S, 6);
      if Stream.Read(S, 6) <> 6 then
        Exit;
      if (S[1] <> 'P') or (S[2] <> 'E') or (S[3] <> #0) or (S[4] <> #0) then
        Exit;
      Machine := Ord(S[5]) or (Ord(S[6]) shl 8);
      Result := True;
    finally
      Stream.Free;
    end;
  except
    Result := False;
    Machine := 0;
  end;
end;

#include "DeskBox.ProxySelfTest.iss"

procedure VerifyInstalledThumbnailProxy;
var
  ProxyPath, Failure: string;
  Machine: Integer;
begin
  InstalledProxyCheckFailed := True;
  ProxyPath := ExpandConstant('{app}\DeskBox.ThumbnailProxy.exe');
  if not TryReadPeMachine(ProxyPath, Machine) or (Machine <> ExpectedInstallerPeMachine) then
    Failure := 'Missing or incompatible thumbnail proxy'
  else
    Failure := RunDeskBoxProxySelfTest(ProxyPath, 15000);
  if Failure <> '' then
  begin
    Log('Post-install verification failed: ' + Failure + '. Repair by rerunning Setup in the same directory: ' + WizardDirValue);
    InstalledProxyFailure := Failure + '. ' + ExpandConstant('{cm:ProxyRepairHint}');
    if not WizardSilent then SuppressibleMsgBox(InstalledProxyFailure, mbError, MB_OK, IDOK);
    Exit;
  end;
  InstalledProxyCheckFailed := False;
end;

function CanLaunchVerifiedDeskBox: Boolean;
begin
  Result := not InstalledProxyCheckFailed;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and InstalledProxyCheckFailed then
  begin
    WizardForm.FinishedHeadingLabel.Caption := SetupMessage(msgErrorTitle);
    WizardForm.FinishedLabel.Caption := InstalledProxyFailure;
  end;
end;

function GetCustomSetupExitCode: Integer;
begin
  if InstalledProxyCheckFailed then Result := 12 else Result := 0;
end;

function HasStoreDeskBoxUnderRegistryRoot(RootKey: Integer; SubKeyPath: string; SourceLabel: string): Boolean;
var
  SubkeyNames: TArrayOfString;
  Index: Integer;
  PackageName: string;
begin
  Result := False;
  if not RegGetSubkeyNames(RootKey, SubKeyPath, SubkeyNames) then
    Exit;

  for Index := 0 to GetArrayLength(SubkeyNames) - 1 do
  begin
    PackageName := SubkeyNames[Index];
    if (CompareText(PackageName, 'D1FC332A.DeskBoxWidgets') = 0) or
       (CompareText(Copy(PackageName, 1, Length('D1FC332A.DeskBoxWidgets_')), 'D1FC332A.DeskBoxWidgets_') = 0) then
    begin
      Result := True;
      Log('DeskBox setup detected existing Microsoft Store edition (' + SourceLabel + '): ' + PackageName);
      Exit;
    end;
  end;
end;

function IsStoreDeskBoxInstalledForSetup: Boolean;
var
  UserSids: TArrayOfString;
  Index: Integer;
  Sid: string;
begin
  Result := HasStoreDeskBoxUnderRegistryRoot(
    HKEY_CURRENT_USER,
    'Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages',
    'HKCU');
  if Result or (not IsAdminInstallMode) then
    Exit;

  // Under Over-the-Shoulder UAC elevation (standard user elevating with a
  // separate admin account), HKCU belongs to the admin; scan loaded user hives
  // so the standard user's Store DeskBox installation is still detected.
  if not RegGetSubkeyNames(HKEY_USERS, '', UserSids) then
    Exit;

  for Index := 0 to GetArrayLength(UserSids) - 1 do
  begin
    Sid := UserSids[Index];
    if IsLoadedUserAccountSid(Sid) and
       HasStoreDeskBoxUnderRegistryRoot(
         HKEY_USERS,
         Sid + '\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages',
         'HKU\' + Sid) then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

#include "DeskBox.Update.iss"

// Installation ownership is explicit. A Steam library, unpacked build or
// unrelated running process is not evidence of an Inno installation.
function ManagedByAnotherInstaller(Path: string): Boolean;
var
  Bounded: string;
begin
  Bounded := Uppercase(AddBackslash(NormalizeDirPath(Path)));
  Result :=
    PathContainsSegment(Bounded, '\STEAMAPPS\COMMON\') or
    PathContainsSegment(Bounded, '\WINDOWSAPPS\') or
    (PathContainsSegment(Bounded, '\SCOOP\APPS\') and
     (not HasInstallerCmdArg('/DESKBOXOWNER=SCOOP')));
end;

function ReadDeskBoxOwner(Path: string): string;
var
  Value: string;
begin
  Result := '';
  if HasMachineRegistrationForPath(Path) then
  begin
    if RegQueryStringValue(HKEY_LOCAL_MACHINE, DeskBoxInstallStateKey, 'InstallOwner', Value) then
      Result := Uppercase(Value);
  end
  else if HasCurrentUserRegistrationForPath(Path) then
    if RegQueryStringValue(HKEY_CURRENT_USER, DeskBoxInstallStateKey, 'InstallOwner', Value) then
      Result := Uppercase(Value);
end;

function DeskBoxInstallOwner(Param: string): string;
begin
  Result := PlannedInstallOwner;
end;

function DeskBoxRollbackFloor(Param: string): string;
begin
  Result := PendingRollbackFloor;
end;

function InspectManualVersion(Path: string): Boolean;
var
  OldMS, OldLS, NewMS, NewLS: Cardinal;
  Floor: string;
  Hive: Integer;
begin
  Result := True;
  if not IsDeskBoxInstallPath(Path) then Exit;
  Result := False;
  if not GetVersionNumbers(AddBackslash(Path) + DeskBoxLegacyExeName, OldMS, OldLS) then Exit;
  if not GetVersionNumbers(ExpandConstant('{srcexe}'), NewMS, NewLS) then Exit;
  Result := True;
  if ReadDeskBoxOwner(Path) = 'ROLLBACK' then
  begin
    Hive := HKEY_CURRENT_USER;
    if HasMachineRegistrationForPath(Path) then Hive := HKEY_LOCAL_MACHINE;
    if RegQueryStringValue(Hive, DeskBoxInstallStateKey, 'RollbackFloor', Floor) then
      if Length(Floor) = 16 then
      begin
        OldMS := StrToIntDef('$' + Copy(Floor, 1, 8), OldMS);
        OldLS := StrToIntDef('$' + Copy(Floor, 9, 8), OldLS);
      end;
  end;
  if (NewMS > OldMS) or ((NewMS = OldMS) and (NewLS >= OldLS)) then Exit;
  Result := False;
  Log('DeskBox downgrade rejected unless explicitly approved in isolated rollback mode.');
  if IsSilentInstallerRun or HasInstallerCmdArg('/MIGRATEPERUSER') then Exit;
#ifdef MyAppRuntimeArchitecture
  if MsgBox(ExpandConstant('{cm:ProfileRollback}'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then Exit;
  PlannedInstallOwner := 'Rollback';
  PendingRollbackFloor := Format('%.8x%.8x', [OldMS, OldLS]);
  Result := True;
#endif
end;

function ValidOwnerForTarget(Path: string; AutoMode: Boolean): Boolean;
var
  Previous: string;
begin
  Result := False;
  if ManagedByAnotherInstaller(Path) then Exit;
  if IsDeskBoxInstallPath(Path) and (not HasMachineRegistrationForPath(Path)) and
     (not HasCurrentUserRegistrationForPath(Path)) then Exit;
  Previous := ReadDeskBoxOwner(Path);
  if AutoMode then
  begin
    Result := ((Previous = '') or (Previous = 'DIRECT')) and
      (HasMachineRegistrationForPath(Path) or HasCurrentUserRegistrationForPath(Path));
    Exit;
  end;
  if (Previous = 'SCOOP') and (not HasInstallerCmdArg('/DESKBOXOWNER=SCOOP')) then Exit;
  if (Previous = 'WINGET') and (not HasInstallerCmdArg('/DESKBOXOWNER=WINGET')) then Exit;
  if (Previous <> '') and (Previous <> 'DIRECT') and (Previous <> 'ROLLBACK') and
     (Previous <> Uppercase(PlannedInstallOwner)) then Exit;
  if (Previous = 'DIRECT') and (PlannedInstallOwner = 'Independent') then Exit;
  Result := True;
end;

function AllowDeskBoxDesktopIcon: Boolean;
var
  Shortcut: string;
begin
  Shortcut := ExpandConstant('{autodesktop}\DeskBox.lnk');
  Result := InstallDesktopShortcut and
    ((not FileExists(Shortcut)) or ShortcutTargetsInstall(Shortcut, WizardDirValue));
end;

function PrepareDirectInstallPlan: Boolean;
var
  ExplicitDirectory: string;
  MessageText: string;
  ExistingMachine: Integer;
  MigrationApproved: Boolean;
  MigrationChoice: Integer;
  MigrationButtons: TArrayOfString;
  RelaunchErrorCode: Integer;
  PendingTarget, PendingSource: string;
begin
  Result := False;
  DirectInstallUpgrade := False;
  AutomaticUpdate := False;
  PendingRollbackFloor := '';
  PlannedInstallOwner := 'Direct';
  if HasInstallerCmdArg('/DESKBOXOWNER=WINGET') then PlannedInstallOwner := 'WinGet';
  if HasInstallerCmdArg('/DESKBOXOWNER=SCOOP') then PlannedInstallOwner := 'Scoop';
#ifndef DeskBoxUseSignTool
  PlannedInstallOwner := 'Independent';
#endif
  PendingPerUserMigrationSourcePath := '';
  PendingPerUserMigrationAutoStart := False;
  CollectDirectInstallCandidates;

  ExplicitDirectory := '';
  if TryReadExplicitDirectory(ExplicitDirectory) and IsDeskBoxInstallPath(ExplicitDirectory) then
    AddInstallCandidate(ExplicitDirectory, 'explicit /DIR path', True);

  // x64 Setup can start on ARM64 to guide old clients that picked the
  // primary feed URL. Block an incompatible payload before ANY install.
  if (ExpectedInstallerPeMachine <> DESKBOX_PE_MACHINE_ARM64) and (not IsX64Compatible) then
  begin
    Log('DeskBox update rejected: system cannot run x64.');
    ExplainUpdateRejection(ExplicitDirectory, True);
    Exit;
  end;

  if IsDeskBoxUpdateRun then
  begin
    Result := ValidOwnerForTarget(ExistingInstallPath, True) and
      PrepareAutomaticUpdate(ExplicitDirectory);
    if not Result then
      ExplainUpdateRejection(ExplicitDirectory, False);
    Exit;
  end;

  // Only resume the exact, recorded scope change. A second unrelated
  // installation must never be selected as a cleanup candidate.
  if (ExistingInstallCount = 2) and IsAdminInstallMode and (not IsSilentInstallerRun) and
     RegQueryStringValue(HKEY_CURRENT_USER, 'Software\DeskBox\InstallHandoff', 'PendingMachineTarget', PendingTarget) and
     RegQueryStringValue(HKEY_CURRENT_USER, DeskBoxInstallStateKey, 'InstallLocation', PendingSource) and
     InstallCandidateListContains(PendingTarget) and InstallCandidateListContains(PendingSource) and
     (not SameInstallPath(PendingSource, PendingTarget)) and HasMachineRegistrationForPath(PendingTarget) and
     HasCurrentUserRegistrationForPath(PendingSource) and (not IsOtherUserProfileInstallPath(PendingSource)) and
     ((ExplicitDirectory = '') or SameInstallPath(ExplicitDirectory, PendingTarget)) and
     ValidOwnerForTarget(PendingTarget, False) and ValidOwnerForTarget(PendingSource, False) then
  begin
    if (not InspectManualVersion(PendingTarget)) or (PlannedInstallOwner = 'Rollback') then Exit;
    if MsgBox(FmtMessage(ExpandConstant('{cm:PerUserMigrateConfirmBody}'), [PendingSource]),
        mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then Exit;
    ExistingInstallPath := PendingTarget;
    DirectInstallUpgrade := True;
    PendingPerUserMigrationSourcePath := PendingSource;
    Result := True;
    Exit;
  end;

  if ExistingInstallCount > 1 then
  begin
    MessageText :=
      ExpandConstant('{cm:MultipleInstallationsTitle}') + #13#10#13#10 +
      FmtMessage(ExpandConstant('{cm:MultipleInstallationsBody}'), [BuildInstallCandidateList]) + #13#10#13#10 +
      ExpandConstant('{cm:MultipleInstallationsFooter}');
    Log('DeskBox installation blocked because multiple installations were detected: ' + ExistingInstallCandidates);
    if not ShouldSuppressDirectInstallMessages then
      MsgBox(MessageText, mbError, MB_OK);
    Exit;
  end;

  if ExistingInstallCount = 1 then
  begin
    if not ValidOwnerForTarget(ExistingInstallPath, False) then
    begin
#ifdef MyAppRuntimeArchitecture
      if not IsSilentInstallerRun then MsgBox(ExpandConstant('{cm:ProfileOwnerConflict}'), mbError, MB_OK);
#endif
      Exit;
    end;
    if not InspectManualVersion(ExistingInstallPath) then Exit;
    // Architecture guard: silently replacing a native ARM64 install with
    // the emulated x64 build strands every future update on the x64 channel
    // (the running x64 process always selects x64 assets). The deliberate
    // conversion direction — the ARM64 installer over an x64 install —
    // stays allowed.
    if (ExpectedInstallerPeMachine <> DESKBOX_PE_MACHINE_ARM64) and
       TryReadPeMachine(AddBackslash(ExistingInstallPath) + '{#MyAppExeName}', ExistingMachine) and
       (ExistingMachine = DESKBOX_PE_MACHINE_ARM64) then
    begin
      MessageText := FmtMessage(ExpandConstant('{cm:ArchitectureMismatchBody}'), [ExistingInstallPath]);
      Log('DeskBox installation blocked: the existing DeskBox.exe is the native ARM64 build; this installer is x64.');
      if not ShouldSuppressDirectInstallMessages then
        MsgBox(MessageText, mbError, MB_OK);
      DirectInstallUpgrade := False;
      Exit;
    end;

    if IsAdminInstallMode and
       (not HasMachineRegistrationForPath(ExistingInstallPath)) and
       (HasCurrentUserRegistrationForPath(ExistingInstallPath) or
        HasLoadedUserHiveRegistrationForPath(ExistingInstallPath) or
        IsPerUserProfileInstallPath(ExistingInstallPath)) then
    begin
      if (PlannedInstallOwner <> 'Rollback') and
         CanMigrateCurrentUserInstallPath(ExistingInstallPath) and
         IsPerUserMigrationTargetCompatible(ExplicitDirectory, ExistingInstallPath) and
         (HasInstallerCmdArg('/MIGRATEPERUSER') or
          (not IsSilentInstallerRun) or
          HasInstallerCmdArg('/ALLUSERS')) then
      begin
        MigrationApproved :=
          HasInstallerCmdArg('/MIGRATEPERUSER') or
          ShouldSuppressDirectInstallMessages or
          (IsSilentInstallerRun and HasInstallerCmdArg('/ALLUSERS'));
        if not MigrationApproved then
        begin
          MessageText := FmtMessage(ExpandConstant('{cm:PerUserMigrateConfirmBody}'), [ExistingInstallPath]);
          MigrationApproved :=
            MsgBox(MessageText, mbConfirmation, MB_YESNO or MB_DEFBUTTON1) = IDYES;
        end;

        if not MigrationApproved then
        begin
          Log('DeskBox setup cancelled by user at per-user to all-users migration confirmation.');
          DirectInstallUpgrade := False;
          Exit;
        end;

        PendingPerUserMigrationSourcePath := ExistingInstallPath;
        DirectInstallUpgrade := False;
        Log('DeskBox will migrate per-user installation from "' + ExistingInstallPath + '" to all-users mode.');
        Result := True;
        Exit;
      end;

      MessageText := FmtMessage(ExpandConstant('{cm:PerUserUpgradeScopeMismatch}'), [ExistingInstallPath]);
      Log('DeskBox installation blocked: existing per-user installation cannot be upgraded in all-users mode: ' + ExistingInstallPath);
      if not ShouldSuppressDirectInstallMessages then
        MsgBox(MessageText, mbError, MB_OK);
      DirectInstallUpgrade := False;
      Exit;
    end;

    if (not IsAdminInstallMode) and
       HasMachineRegistrationForPath(ExistingInstallPath) then
    begin
      MessageText := FmtMessage(ExpandConstant('{cm:AllUsersUpgradeScopeMismatch}'), [ExistingInstallPath]);
      Log('DeskBox installation blocked: existing all-users installation cannot be upgraded in per-user mode: ' + ExistingInstallPath);
      if not ShouldSuppressDirectInstallMessages then
        MsgBox(MessageText, mbError, MB_OK);
      DirectInstallUpgrade := False;
      Exit;
    end;

    DirectInstallUpgrade := True;
    if (ExplicitDirectory <> '') and
       (not SameInstallPath(ExplicitDirectory, ExistingInstallPath)) then
    begin
      MessageText := FmtMessage(ExpandConstant('{cm:UpgradeDirectoryMismatch}'), [ExistingInstallPath, ExplicitDirectory]);
      Log('DeskBox installation blocked because /DIR does not match the existing install: ' + ExplicitDirectory);
      if not ShouldSuppressDirectInstallMessages then
        MsgBox(MessageText, mbError, MB_OK);
      DirectInstallUpgrade := False;
      Exit;
    end;

    // Interactive upgrade of a per-user install: because UsePreviousPrivileges=yes
    // locks normal double-clicks into per-user mode without showing the Inno scope
    // dialog, offer an optional elevated migration to Program Files so users on
    // <= 1.6.2 can unlock UIAccess hotkeys and Alt+V paste in admin windows.
    // Never trigger on DeskBox.Updater (/CURRENTUSER) or silent runs.
    if (not IsAdminInstallMode) and
       (not HasInstallerCmdArg('/CURRENTUSER')) and
       (not HasInstallerCmdArg('/MIGRATEPERUSER')) and
       (not IsSilentInstallerRun) and
       (ExplicitDirectory = '') and
       CanMigrateCurrentUserInstallPath(ExistingInstallPath) then
    begin
      MigrationButtons := [
        ExpandConstant('{cm:PerUserMigrateToAllUsersButton}'),
        ExpandConstant('{cm:PerUserKeepInPlaceButton}')];
      MigrationChoice := SuppressibleTaskDialogMsgBox(
        ExpandConstant('{cm:PerUserMigrateTitle}'),
        FmtMessage(ExpandConstant('{cm:PerUserMigratePrompt}'), [ExistingInstallPath]),
        mbConfirmation,
        MB_YESNOCANCEL,
        MigrationButtons,
        0,
        IDNO);

      if MigrationChoice = IDCANCEL then
      begin
        Log('DeskBox setup cancelled by user at per-user migration prompt.');
        DirectInstallUpgrade := False;
        Exit;
      end;

      if MigrationChoice = IDYES then
      begin
        RelaunchErrorCode := 0;
        if ShellExec(
             'runas',
             ExpandConstant('{srcexe}'),
             BuildPerUserMigrateAllUsersParams,
             '',
             SW_SHOWNORMAL,
             ewNoWait,
             RelaunchErrorCode) then
        begin
          Log('DeskBox launched elevated all-users setup to migrate per-user installation: ' + ExistingInstallPath);
          DirectInstallUpgrade := False;
          Exit;
        end;

        Log('DeskBox elevated migration relaunch declined or failed (errorCode=' + IntToStr(RelaunchErrorCode) + ').');
        MsgBox(ExpandConstant('{cm:PerUserMigrateElevationCancelled}'), mbInformation, MB_OK);
        DirectInstallUpgrade := False;
        Exit;
      end;

      Log('User chose in-place per-user upgrade at: ' + ExistingInstallPath);
    end;

    Log('DeskBox upgrade locked to existing install directory: ' + ExistingInstallPath);
  end
  else
  begin
    Log('DeskBox installation plan: first install.');
    if IsStoreDeskBoxInstalledForSetup and (not ShouldSuppressDirectInstallMessages) then
    begin
      if MsgBox(ExpandConstant('{cm:StoreEditionInstallNotice}'), mbConfirmation, MB_YESNO) <> IDYES then
      begin
        Log('DeskBox installation cancelled by user because Microsoft Store edition is already installed.');
        Exit;
      end;
      Log('User chose to continue Direct installation alongside an existing Microsoft Store edition.');
    end;
  end;

  Result := True;
end;

function OpenDeskBoxImage(Path: string; Access, Share: Cardinal; Security: THandle;
  Disposition, Flags: Cardinal; Template: THandle): THandle;
  external 'CreateFileW@kernel32.dll stdcall';

// OPEN_EXISTING never creates or truncates the file. A running image denies
// write access even when the process cannot be enumerated or queried.
function TryReserveDeskBoxImage(Path: string; var Image: THandle): Boolean;
var
  ErrorCode: Integer;
begin
  // GENERIC_WRITE | DELETE, share read/write/delete, OPEN_EXISTING.
  Image := OpenDeskBoxImage(Path, $40010000, 7, 0, 3, 0, 0);
  Result := Image <> THandle(-1);
  if Result then
    Exit;
  ErrorCode := DLLGetLastError;
  Image := 0;
  Result := (ErrorCode = 2) or (ErrorCode = 3);
  if not Result then
    Log(Format('DeskBox image unavailable: Win32=%d Path=%s', [ErrorCode, Path]));
end;

function DeskBoxOpenExitEvent(Access: Cardinal; InheritHandle: Boolean; EventName: string): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function DeskBoxSignalExit(EventHandle: THandle): Boolean;
  external 'SetEvent@kernel32.dll stdcall';
function DeskBoxGetSession(Pid: Cardinal; var Session: Cardinal): Boolean;
  external 'ProcessIdToSessionId@kernel32.dll stdcall';

function StopDeskBoxProcessesAtPath(InstallPath: string): Boolean;
var
  Pids: TDeskBoxPidBuffer;
  BytesReturned, Pid, Session, CurrentSession: Cardinal;
  Index, Pass: Integer;
  ExecutablePath: string;
  EventHandle, ProcessHandle: THandle;
begin
  Result := False;
  InstallPath := NormalizeDirPath(InstallPath);
  if InstallPath = '' then Exit;
  if not DeskBoxGetSession(GetCurrentProcessId, CurrentSession) then Exit;
  // Ask the primary to flush before waiting for its child processes. A busy
  // host or an unrelated login session must not be forcibly terminated.
  for Pass := 1 to 2 do
  begin
    BytesReturned := 0;
    if (K32EnumProcesses(Pids, DeskBoxPidBufferCapacity * 4, BytesReturned) = 0) or
      (BytesReturned >= DeskBoxPidBufferCapacity * 4) then Exit;
    for Index := 0 to Integer(BytesReturned div 4) - 1 do
    begin
      Pid := Pids.Ids[Index];
      if (Pid = 0) or (Pid = GetCurrentProcessId) then Continue;
      if not TryQueryProcessExecutablePath(Pid, ExecutablePath) then Continue;
      if (not IsManagedDeskBoxProcessName(ExtractFileName(ExecutablePath))) or
         (not SameInstallPath(ExtractFileDir(ExecutablePath), InstallPath)) then Continue;
      if not DeskBoxGetSession(Pid, Session) or (Session <> CurrentSession) then Exit;
      if Pass = 1 then
      begin
        if CompareText(ExtractFileName(ExecutablePath), DeskBoxLegacyExeName) <> 0 then Continue;
        EventHandle := DeskBoxOpenExitEvent(2, False,
          'DeskBox_GracefulExit_7F3A9B2E_' + IntToStr(Integer(Pid)));
        if EventHandle <> 0 then
        begin
          try
            DeskBoxSignalExit(EventHandle);
          finally
            CloseHandle(EventHandle);
          end;
        end;
      end
      else
      begin
        ProcessHandle := OpenProcess(DeskBoxProcessSynchronizeAccess, 0, Pid);
        if ProcessHandle <> 0 then
        begin
          try
            if WaitForSingleObject(ProcessHandle, 15000) <> 0 then Exit;
          finally
            CloseHandle(ProcessHandle);
          end;
        end
        else if IsProcessStillActive(Pid) then Exit;
      end;
    end;
  end;
  Result := True;
end;
