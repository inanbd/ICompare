; Builds the installer with Inno Setup 6:
;   iscc /DAppVersion=1.0.0 /DProgram=C:\path\to\ICompare.exe installer\ICompare.iss
; Whoever runs it chooses if ICompare is for one user, which needs no administrator, or for all users.
; ICompare itself runs it for updates, with these options:
;   /SILENT /CURRENTUSER or /ALLUSERS   Ask nothing, and only show the progress.
;   /ready=name     The event to set as soon as the installer runs, so that ICompare can close.
;   /program=id     The process to wait for.

#ifndef AppVersion
  #error Say which version it is: /DAppVersion=1.0.0
#endif
#ifndef Program
  #error Say where the program is: /DProgram=C:\path\to\ICompare.exe
#endif

[Setup]
; ICompare looks for this name to find out how it was installed. See Installation.cs.
AppId={{6E3C1C0B-6B0F-4D53-9E0C-2B8A3F5B7D41}
AppName=ICompare
AppVersion={#AppVersion}
AppVerName=ICompare {#AppVersion}
AppPublisher=Kaizar Tariq Inan
AppPublisherURL=https://github.com/inanbd/ICompare
AppSupportURL=https://github.com/inanbd/ICompare/issues
AppUpdatesURL=https://github.com/inanbd/ICompare/releases
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\ICompare
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputBaseFilename=ICompare-setup
SetupIconFile=..\src\ICompare.App\ICompare.ico
UninstallDisplayIcon={app}\ICompare.exe
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
; Closing windows by force could lose what somebody is typing there. PrepareToInstall asks instead.
CloseApplications=no

[Tasks]
Name: explorer; Description: "Add ICompare to Explorer's right-click menu"
Name: desktop; Description: "Put an icon on the desktop"; Flags: unchecked

[Files]
Source: "{#Program}"; DestDir: "{app}"; DestName: "ICompare.exe"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\ICompare"; Filename: "{app}\ICompare.exe"
Name: "{autodesktop}\ICompare"; Filename: "{app}\ICompare.exe"; Tasks: desktop

[Run]
; Not for updates, because the user may have turned it off in the settings since.
Filename: "{app}\ICompare.exe"; Parameters: "--enable explorer"; Flags: runasoriginaluser; Tasks: explorer; Check: not IsUpdate
Filename: "{app}\ICompare.exe"; Flags: nowait runasoriginaluser; Check: IsUpdate
Filename: "{app}\ICompare.exe"; Description: "Start ICompare"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\ICompare.exe"; Parameters: "--uninstall"; RunOnceId: "Disconnect"

[Code]
const
  RunningName = 'Global\ICompareIsRunning';
  ClosingName = 'Local\ICompareClosesNotices';
  MayWait = $00100000;
  MayChangeEvent = $0002;
  PatienceInMilliseconds = 60000;
  Attempts = 50;
  AttemptInMilliseconds = 200;

function OpenProcess(Access: Cardinal; InheritsHandle: Boolean; Id: Cardinal): Cardinal; external 'OpenProcess@kernel32.dll stdcall';
function OpenEvent(Access: Cardinal; InheritsHandle: Boolean; Name: String): Cardinal; external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(Handle: Cardinal): Boolean; external 'SetEvent@kernel32.dll stdcall';
function WaitForSingleObject(Handle: Cardinal; Milliseconds: Cardinal): Cardinal; external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(Handle: Cardinal): Boolean; external 'CloseHandle@kernel32.dll stdcall';

function IsUpdate: Boolean;
begin
  Result := ExpandConstant('{param:ready|}') <> '';
end;

{ Tells the window that has started the update that it can close now, and waits until it is gone. }
procedure ReplaceWindow;
var
  Window, Ready: Cardinal;
begin
  { Before it closes, or there would be nothing left to wait for. }
  Window := OpenProcess(MayWait, False, StrToIntDef(ExpandConstant('{param:program|0}'), 0));
  Ready := OpenEvent(MayChangeEvent, False, ExpandConstant('{param:ready|}'));
  if Ready <> 0 then
  begin
    SetEvent(Ready);
    CloseHandle(Ready);
  end;
  if Window <> 0 then
  begin
    WaitForSingleObject(Window, PatienceInMilliseconds);
    CloseHandle(Window);
  end;
end;

function InitializeSetup: Boolean;
begin
  if IsUpdate then ReplaceWindow;
  Result := True;
end;

{ Takes away messages next to the clock, which are programs too. }
procedure CloseNotices;
var
  Closing: Cardinal;
  I: Integer;
begin
  Closing := OpenEvent(MayChangeEvent, False, ClosingName);
  if Closing = 0 then Exit;
  SetEvent(Closing);
  CloseHandle(Closing);
  I := 0;
  while (I < Attempts) and CheckForMutexes(RunningName) do
  begin
    Sleep(AttemptInMilliseconds);
    I := I + 1;
  end;
end;

{ A program that is running cannot be replaced, so the user closes the other windows first. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  I: Integer;
begin
  Result := '';
  CloseNotices;

  { The window that has started the update may need a moment more. }
  I := 0;
  while IsUpdate and (I < Attempts) and CheckForMutexes(RunningName) do
  begin
    Sleep(AttemptInMilliseconds);
    I := I + 1;
  end;

  while (Result = '') and CheckForMutexes(RunningName) do
    if SuppressibleMsgBox('ICompare is open or synchronises folders. Save your changes, close all of its windows, and then click Retry.',
        mbError, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY then
      Result := 'ICompare is still open.';
end;

function InitializeUninstall: Boolean;
begin
  Result := True;
  CloseNotices;
  while Result and CheckForMutexes(RunningName) do
    Result := SuppressibleMsgBox('ICompare is open or synchronises folders. Save your changes, close all of its windows, and then click Retry.',
      mbError, MB_RETRYCANCEL, IDCANCEL) = IDRETRY;
end;
