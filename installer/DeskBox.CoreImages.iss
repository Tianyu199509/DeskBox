[Files]
; Keep the fixed COM registration path. The guard vacates it before Setup
; writes anything, or leaves an identical DLL in place for a repair install.
#if FileExists(MyAppReleaseDir + "\deskbox_shell_ext.dll")
#define public DeskBoxHasShellExtension 1
Source: "{#MyAppReleaseDir}\deskbox_shell_ext.dll"; DestDir: "{app}"; Flags: ignoreversion onlyifdoesntexist
Source: "{#MyAppReleaseDir}\DeskBox.exe"; DestDir: "{code:VerifiedShellExtensionDir}"; Flags: ignoreversion; BeforeInstall: ReleaseDeskBoxImage
#else
Source: "{#MyAppReleaseDir}\DeskBox.exe"; DestDir: "{app}"; Flags: ignoreversion; BeforeInstall: ReleaseDeskBoxImage
#endif
