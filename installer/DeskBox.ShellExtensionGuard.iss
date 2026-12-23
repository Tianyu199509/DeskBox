[Code]
const
  ShellExtensionName = 'deskbox_shell_ext.dll';
  ShellExtensionHash = '{#GetSHA256OfFile(MyAppReleaseDir + "\deskbox_shell_ext.dll")}';
  RetiredShellPrefix = '.deskbox-shell-';
  RetiredShellSuffix = '.retired';

var
  PreviousShellPath, PreviousShellHash: string;
  ShellInstallCommitted: Boolean;

function ShellFileMatches(Path, Digest: string): Boolean;
begin
  Result := False;
  if IsPathReparsePoint(Path) or not FileExists(Path) then Exit;
  try
    Result := CompareText(GetSHA256OfFile(Path), Digest) = 0;
  except
    Log('Cannot verify the shell extension: ' + GetExceptionMessage);
  end;
end;

// A DLL loaded by a COM surrogate may deny DeleteFile while still allowing
// a same-directory rename. Never unload a module in another process or stop
// a shared host. Do not overwrite an earlier rollback file.
function PrepareShellExtension: Boolean;
var
  Path, Backup: string;
  Index: Integer;
begin
  Result := False;
  Path := AddBackslash(WizardDirValue) + ShellExtensionName;
  if IsPathReparsePoint(WizardDirValue) or IsPathReparsePoint(Path) or DirExists(Path) then Exit;
  if not FileExists(Path) then
  begin
    Result := True;
    Exit;
  end;
  try
    PreviousShellHash := GetSHA256OfFile(Path);
  except
    Log('Cannot read the shell extension: ' + GetExceptionMessage);
    Exit;
  end;
  if CompareText(PreviousShellHash, ShellExtensionHash) = 0 then
  begin
    Log('Keeping identical DeskBox shell extension.');
    Result := True;
    Exit;
  end;
  for Index := 0 to 9 do
  begin
    Backup := AddBackslash(WizardDirValue) + RetiredShellPrefix +
      PreviousShellHash + '-' + IntToStr(Index) + RetiredShellSuffix;
    if FileExists(Backup) or DirExists(Backup) or IsPathReparsePoint(Backup) then Continue;
    if RenameFile(Path, Backup) then
    begin
      PreviousShellPath := Backup;
      Log('Retired previous DeskBox shell extension before file replacement.');
      Result := True;
    end
    else
      Log('Cannot rename previous DeskBox shell extension.');
    Exit;
  end;
end;

// DestDir expansion is fatal on failure. Ignoring a copy error must never
// advance the main executable or the installation version.
function VerifiedShellExtensionDir(Param: string): string;
begin
  Result := ExpandConstant('{app}');
  if InstallingDeskBoxImage and not ShellFileMatches(AddBackslash(Result) + ShellExtensionName, ShellExtensionHash) then
    RaiseException(ExpandConstant('{cm:UpdateShellBusy}'));
end;

// A mapped copy can remain until the host exits. Limit future cleanup to
// exact, content-verified retirement names in this installation.
procedure CleanupRetiredShellExtensions(Directory: string);
var
  Entry: TFindRec;
  Path, Digest, Slot: string;
begin
  if (Directory = '') or IsPathReparsePoint(Directory) then Exit;
  if not FindFirst(AddBackslash(Directory) + RetiredShellPrefix + '*' + RetiredShellSuffix, Entry) then Exit;
  try
    repeat
      Digest := Copy(Entry.Name, Length(RetiredShellPrefix) + 1, 64);
      Slot := Copy(Entry.Name, Length(RetiredShellPrefix) + 66, 1);
      if (Length(Slot) = 1) and (Pos(Slot, '0123456789') > 0) and
         (Entry.Name = RetiredShellPrefix + Digest + '-' + Slot + RetiredShellSuffix) then
      begin
        Path := AddBackslash(Directory) + Entry.Name;
        if ShellFileMatches(Path, Digest) then
          if not DeleteFile(Path) then
            Log('Retired DeskBox shell extension is still in use. Cleanup deferred.');
      end;
    until not FindNext(Entry);
  finally
    FindClose(Entry);
  end;
end;

procedure RestorePreviousShellExtension;
var
  Path: string;
begin
  if ShellInstallCommitted or (PreviousShellPath = '') then Exit;
  Path := AddBackslash(WizardDirValue) + ShellExtensionName;
  if IsPathReparsePoint(WizardDirValue) or IsPathReparsePoint(Path) or
     not ShellFileMatches(PreviousShellPath, PreviousShellHash) then Exit;
  if FileExists(Path) or DirExists(Path) then
  begin
    Log('Retained previous shell extension because the destination exists.');
    Exit;
  end;
  if RenameFile(PreviousShellPath, Path) then
    Log('Restored previous DeskBox shell extension.')
  else
    Log('Shell extension rollback copy retained. Destination was not overwritten.');
end;
