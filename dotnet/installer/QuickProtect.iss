; Inno Setup script for the QuickProtect Windows build.
; Compile via dotnet/scripts/package-windows.ps1 (it publishes the app and
; passes AppVersion/PublishDir/OutputDir), or manually:
;   iscc QuickProtect.iss /DAppVersion=1.6 /DPublishDir=..\dist\win-x64 /DOutputDir=..\dist
;
; The fallback below is only used for a manual iscc run without /DAppVersion;
; package-windows.ps1 always passes the version from Directory.Build.props.

#ifndef AppVersion
  #define AppVersion "1.6"
#endif
#ifndef PublishDir
  #define PublishDir "..\dist\win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif
#define RunKey "Software\Microsoft\Windows\CurrentVersion\Run"

[Setup]
; Stable GUID — never change, it identifies the app across upgrades.
AppId={{9C2E7B44-31D8-4F1A-A9E3-6B0C54D7F8A1}
AppName=QuickProtect
AppVersion={#AppVersion}
AppPublisher=Christian Bartels
AppPublisherURL=https://github.com/cb2206/QuickProtect
DefaultDirName={autopf}\QuickProtect
DefaultGroupName=QuickProtect
DisableProgramGroupPage=yes
OutputDir={#OutputDir}
; The "-win" token is what the in-app update checker matches on to decide a
; release carries a Windows build (UpdateChecker.HasCurrentPlatformAsset) —
; keep it in the name.
OutputBaseFilename=QuickProtect-Setup-{#AppVersion}-win-x64
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; The app is a tray agent; make upgrades close a running instance cleanly.
; "force", because up to 1.6 an app whose panel had been open refused.
CloseApplications=force
RestartApplications=no
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"
Name: "french"; MessagesFile: "compiler:Languages\French.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "italian"; MessagesFile: "compiler:Languages\Italian.isl"
Name: "dutch"; MessagesFile: "compiler:Languages\Dutch.isl"
Name: "brazilianportuguese"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\QuickProtect"; Filename: "{app}\QuickProtect.exe"
Name: "{autostartmenu}\QuickProtect"; Filename: "{app}\QuickProtect.exe"

[Registry]
; The app registers itself for notifications when alerts are first used
; (WindowsNotifications.cs); nothing is written here, only removed with the app.
Root: HKCU; Subkey: "Software\Classes\AppUserModelId\QuickProtect.Alerts"; Flags: dontcreatekey uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\quickprotect-alert"; Flags: dontcreatekey uninsdeletekey

[UninstallDelete]
; The still images of those notifications.
Type: filesandordirs; Name: "{localappdata}\QuickProtect\alerts"

[Run]
Filename: "{app}\QuickProtect.exe"; Description: "{cm:LaunchProgram,QuickProtect}"; Flags: nowait postinstall skipifsilent

[Code]
{ The uninstaller has to end a running app itself: unlike Setup it has no
  CloseApplications. It asks the Restart Manager, as Setup does, so the app can
  quit properly and only the copy in this folder is meant, not the Store version.
  Nothing is removed before the app is really gone. }

const
  RmForceShutdown = 1;
  GENERIC_WRITE = $40000000;
  OPEN_EXISTING = 3;
  INVALID_HANDLE_VALUE = -1;
  ERROR_SHARING_VIOLATION = 32;

function RmStartSession(var Session: LongWord; Flags: LongWord; Key: String): LongWord;
  external 'RmStartSession@rstrtmgr.dll stdcall uninstallonly';
function RmRegisterResources(Session: LongWord; FileCount: LongWord; Files: TArrayOfString;
  AppCount: LongWord; Apps: LongWord; ServiceCount: LongWord; Services: LongWord): LongWord;
  external 'RmRegisterResources@rstrtmgr.dll stdcall uninstallonly';
function RmShutdown(Session: LongWord; Flags: LongWord; Status: LongWord): LongWord;
  external 'RmShutdown@rstrtmgr.dll stdcall uninstallonly';
function RmEndSession(Session: LongWord): LongWord;
  external 'RmEndSession@rstrtmgr.dll stdcall uninstallonly';
function CreateFile(Name: String; Access, Share, Security, Creation, Flags, Template: LongWord): Integer;
  external 'CreateFileW@kernel32.dll stdcall uninstallonly';
function CloseHandle(Handle: Integer): Boolean;
  external 'CloseHandle@kernel32.dll stdcall uninstallonly';

{ Windows lets nobody write to the file of a running program. }
function AppIsRunning(Exe: String): Boolean;
var
  Handle: Integer;
begin
  Handle := CreateFile(Exe, GENERIC_WRITE, 0, 0, OPEN_EXISTING, 0, 0);
  Result := (Handle = INVALID_HANDLE_VALUE) and (DLLGetLastError = ERROR_SHARING_VIOLATION);
  if Handle <> INVALID_HANDLE_VALUE then
    CloseHandle(Handle);
end;

function StopApp(Exe: String): Boolean;
var
  Session, Error: LongWord;
  Files: TArrayOfString;
  I: Integer;
begin
  Result := not AppIsRunning(Exe);
  if Result then
    exit;

  Log('QuickProtect is running; closing it.');
  Error := RmStartSession(Session, 0, StringOfChar(#0, 64));
  if Error = 0 then
  begin
    SetArrayLength(Files, 1);
    Files[0] := Exe;
    Error := RmRegisterResources(Session, 1, Files, 0, 0, 0, 0);
    if Error = 0 then
      Error := RmShutdown(Session, RmForceShutdown, 0);
    RmEndSession(Session);
  end;
  Log(Format('The Restart Manager answered %d.', [Error]));

  for I := 1 to 50 do
  begin
    Result := not AppIsRunning(Exe);
    if Result then
    begin
      Log('QuickProtect has ended.');
      exit;
    end;
    Sleep(100);
  end;
  Log('QuickProtect is still running.');
end;

{ "Start at login" (LaunchAtLogin.cs) would point to a file that is gone. A copy
  of the app somewhere else may have set it instead; that one stays. }
procedure RemoveStartAtLogin(Exe: String);
var
  Command: String;
begin
  if RegQueryStringValue(HKCU, '{#RunKey}', 'QuickProtect', Command)
    and (CompareText(RemoveQuotes(Command), Exe) = 0) then
    RegDeleteValue(HKCU, '{#RunKey}', 'QuickProtect');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Exe: String;
begin
  Exe := ExpandConstant('{app}\QuickProtect.exe');
  if CurUninstallStep = usAppMutexCheck then
  begin
    while not StopApp(Exe) do
      if SuppressibleMsgBox(FmtMessage(SetupMessage(msgUninstallAppRunningError), ['QuickProtect']),
        mbError, MB_OKCANCEL, IDCANCEL) <> IDOK then
        Abort;
  end
  else if CurUninstallStep = usUninstall then
    RemoveStartAtLogin(Exe);
end;
