// Wait on the process we created. The self-test emits a small BMP to stdout.
type
  TProxySecurity = record
    Size, Descriptor, Inherit: THandle;
  end;
  TProxyStartup = record
    Size, Reserved, Desktop, Title: THandle;
    X, Y, Width, Height, Columns, Rows, Fill, Flags: Cardinal;
    ShowAndReserved, ReservedPtr, StdIn, StdOut, StdErr: THandle;
  end;
  TProxyProcess = record
    ProcessHandle, ThreadHandle: THandle;
    ProcessId, ThreadId: Cardinal;
  end;

function ProxyCreatePipe(var Reader, Writer: THandle; var Security: TProxySecurity; Size: Cardinal): Boolean;
  external 'CreatePipe@kernel32.dll stdcall';
function ProxySetHandleInfo(Handle: THandle; Mask, Flags: Cardinal): Boolean;
  external 'SetHandleInformation@kernel32.dll stdcall';
function ProxyCreateProcess(Application, Command: string; ProcessSecurity, ThreadSecurity: THandle;
  Inherit: Boolean; Flags: Cardinal; Environment: THandle; Directory: string;
  var Startup: TProxyStartup; var Child: TProxyProcess): Boolean;
  external 'CreateProcessW@kernel32.dll stdcall';

function RunDeskBoxProxySelfTest(const ProxyPath: string; TimeoutMs: Cardinal): string;
var
  Reader, Writer: THandle;
  Security: TProxySecurity;
  Startup: TProxyStartup;
  Child: TProxyProcess;
  WaitResult, ExitCode: Cardinal;
begin
  Result := 'Could not open self-test output pipe';
  Security.Size := SizeOf(Security);
  Security.Inherit := 1;
  if not ProxyCreatePipe(Reader, Writer, Security, 4096) then Exit;
  try
    if not ProxySetHandleInfo(Reader, 1, 0) then Exit;
    Startup.Size := SizeOf(Startup);
    Startup.Flags := $101; // STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW; SW_HIDE
    Startup.StdOut := Writer;
    Startup.StdErr := Writer;
    if not ProxyCreateProcess(ProxyPath, '"' + ProxyPath + '" --self-test', 0, 0, True,
       $08000000, 0, ExtractFileDir(ProxyPath), Startup, Child) then
    begin
      Result := Format('Could not launch thumbnail proxy (Win32 %d)', [DLLGetLastError]);
      Exit;
    end;
    CloseHandle(Child.ThreadHandle);
    try
      WaitResult := WaitForSingleObject(Child.ProcessHandle, TimeoutMs);
      if WaitResult <> 0 then
      begin
        Result := Format('Thumbnail proxy self-test wait failed (%d)', [WaitResult]);
        if WaitResult = 258 then Result := 'Thumbnail proxy self-test timed out';
        if TerminateProcess(Child.ProcessHandle, 12) <> 0 then
          WaitForSingleObject(Child.ProcessHandle, 2000);
        Exit;
      end;
      if GetExitCodeProcess(Child.ProcessHandle, ExitCode) = 0 then
        Result := 'Cannot read thumbnail proxy self-test exit code'
      else if ExitCode <> 0 then
        Result := Format('Thumbnail proxy self-test failed (%d)', [ExitCode])
      else
        Result := '';
    finally
      CloseHandle(Child.ProcessHandle);
    end;
  finally
    CloseHandle(Writer);
    CloseHandle(Reader);
  end;
end;
