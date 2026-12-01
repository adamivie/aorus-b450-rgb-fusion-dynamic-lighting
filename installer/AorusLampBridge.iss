; AorusLampBridge installer (Inno Setup 6.3+).
; Build: ISCC.exe /DStage=<staging dir> /DAppVersion=<version> installer\AorusLampBridge.iss
; The staging dir holds app\ (published app + WinUHid.dll + AorusDeviceSetup.exe) and native\ (the signed
; driver package with its signing manifest). All install logic lives in AorusLampBridge.exe (installer-* commands),
; which logs to %ProgramData%\AorusLampBridge\logs.

#ifndef Stage
  #define Stage "..\artifacts\stage"
#endif
#ifndef AppVersion
  #define AppVersion "0.0.0-dev"
#endif

[Setup]
AppId={{6F1D6A52-5B0E-4F53-9A4C-2B1E8D7C8295}
AppName=AorusLampBridge
AppVersion={#AppVersion}
AppVerName=AorusLampBridge {#AppVersion}
AppPublisher=AorusLampBridge contributors
AppPublisherURL=https://github.com/adamivie/aorus-b450-rgb-fusion-dynamic-lighting
AppSupportURL=https://github.com/adamivie/aorus-b450-rgb-fusion-dynamic-lighting/issues
AppComments=Windows Dynamic Lighting for the Gigabyte B450 AORUS M RGB Fusion 2 controller
DefaultDirName={autopf}\AorusLampBridge
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=no
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
LicenseFile=..\LICENSE
InfoBeforeFile=InfoBefore.txt
OutputDir=..\artifacts\installer
OutputBaseFilename=AorusLampBridge-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupLogging=yes
CloseApplications=no
RestartIfNeededByRun=no
UninstallDisplayName=AorusLampBridge (Dynamic Lighting for B450 AORUS M)
UninstallDisplayIcon={app}\AorusLampBridge.exe

[Tasks]
Name: "disablestartup"; Description: "Stop RGB Fusion / GIGABYTE Control Center / OpenRGB / SignalRGB from starting with Windows (recommended: the bridge pauses while they run; undone on uninstall)"

Name: "trayicon"; Description: "Show the AorusLampBridge tray icon at sign-in (status, pause/resume, settings)"

[Registry]
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "AorusLampBridge Tray"; ValueData: """{app}\AorusLampBridgeTray.exe"""; Tasks: trayicon; Flags: uninsdeletevalue

[Files]
; Extracted on its own for the preflight check before anything is installed.
Source: "{#Stage}\app\AorusLampBridge.exe"; Flags: dontcopy
Source: "{#Stage}\app\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion
Source: "{#Stage}\native\*"; DestDir: "{app}\native"; Flags: recursesubdirs ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\AorusLampBridge\AorusLampBridge tray"; Filename: "{app}\AorusLampBridgeTray.exe"
Name: "{autoprograms}\AorusLampBridge\Bridge logs"; Filename: "{commonappdata}\AorusLampBridge\logs"

[Run]
Filename: "{app}\AorusLampBridgeTray.exe"; Description: "Start the tray icon now"; Flags: postinstall nowait skipifsilent runasoriginaluser
Filename: "ms-settings:personalization-lighting"; Description: "Open Dynamic Lighting settings"; Flags: postinstall shellexec skipifsilent nowait unchecked

[Code]
const
  EXIT_OK = 0;
  EXIT_WRONG_BOARD = 10;
  EXIT_PAWNIO_MISSING = 11;
  EXIT_UNSUPPORTED_OS = 12;
  EXIT_COMPETITOR = 20;
  EXIT_VERIFY = 30;
  EXIT_DRIVER = 40;
  EXIT_TASK = 50;
  EXIT_REBOOT = 3010;

var
  RestartNeeded: Boolean;
  InstallFailed: Boolean;
  PurgeData: Boolean;

function LogDir(): String;
begin
  Result := ExpandConstant('{commonappdata}\AorusLampBridge\logs');
end;

function RunBridge(const Exe, Params: String): Integer;
var
  Code: Integer;
begin
  Log('Running: ' + Exe + ' ' + Params);
  if not Exec(Exe, Params, ExtractFileDir(Exe), SW_HIDE, ewWaitUntilTerminated, Code) then
    Code := -1;
  Log('Exit code: ' + IntToStr(Code));
  Result := Code;
end;

function InitializeSetup(): Boolean;
var
  Code, Dummy: Integer;
begin
  Result := False;
  ExtractTemporaryFile('AorusLampBridge.exe');
  Code := RunBridge(ExpandConstant('{tmp}\AorusLampBridge.exe'), 'preflight');
  case Code of
    EXIT_OK:
      Result := True;
    EXIT_WRONG_BOARD:
      SuppressibleMsgBox('This PC is not a Gigabyte B450 AORUS M.' + #13#10#13#10 +
        'AorusLampBridge only ever runs on that exact motherboard and will not install here.', mbCriticalError, MB_OK, IDOK);
    EXIT_PAWNIO_MISSING:
      if SuppressibleMsgBox('PawnIO is required but not installed.' + #13#10#13#10 +
        'Install PawnIO from pawnio.eu, then run this setup again. Open the PawnIO website now?',
        mbConfirmation, MB_YESNO, IDNO) = IDYES then
        ShellExec('open', 'https://pawnio.eu/', '', '', SW_SHOWNORMAL, ewNoWait, Dummy);
    EXIT_UNSUPPORTED_OS:
      SuppressibleMsgBox('Windows 11 (64-bit) is required.', mbCriticalError, MB_OK, IDOK);
  else
    SuppressibleMsgBox('The system check failed (code ' + IntToStr(Code) + ').' + #13#10 +
      'Details: ' + LogDir(), mbCriticalError, MB_OK, IDOK);
  end;
end;

// Stop a running bridge (any version, including installs made with the scripts) so its files can be replaced.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
  OldExe: String;
begin
  Result := '';
  OldExe := ExpandConstant('{app}\AorusLampBridge.exe');
  if FileExists(OldExe) then
  begin
    RunBridge(OldExe, 'stop');
    Sleep(3000);
  end;
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM AorusLampBridgeTray.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Exec(ExpandConstant('{sys}\schtasks.exe'), '/End /TN AorusLampBridge', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM AorusLampBridge.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Sleep(1000);
end;

procedure ActivateBridge();
var
  Code, Choice: Integer;
  Exe, Params: String;
  Done: Boolean;
begin
  Exe := ExpandConstant('{app}\AorusLampBridge.exe');
  Params := 'installer-install --package "' + ExpandConstant('{app}\native') + '"';
  if WizardIsTaskSelected('disablestartup') then
    Params := Params + ' --disable-competitor-startup';
  Done := False;
  repeat
    WizardForm.StatusLabel.Caption := 'Installing the virtual lighting driver and verifying the RGB controller...';
    Code := RunBridge(Exe, Params);
    case Code of
      EXIT_OK:
        Done := True;
      EXIT_REBOOT:
        begin
          RestartNeeded := True;
          Done := True;
        end;
      EXIT_COMPETITOR:
        begin
          Choice := SuppressibleMsgBox('RGB Fusion (or GIGABYTE Control Center, OpenRGB, SignalRGB) is running.' + #13#10#13#10 +
            'It must be closed so the controller can be verified.' + #13#10#13#10 +
            'Yes: close it for me and retry.' + #13#10 + 'No: I will close it myself; retry.' + #13#10 + 'Cancel: stop.',
            mbConfirmation, MB_YESNOCANCEL, IDCANCEL);
          if Choice = IDYES then
            RunBridge(Exe, 'close-competitors')
          else if Choice = IDCANCEL then
          begin
            InstallFailed := True;
            Done := True;
          end;
        end;
    else
      begin
        InstallFailed := True;
        Done := True;
      end;
    end;
  until Done;

  if InstallFailed then
    SuppressibleMsgBox('The bridge was installed but could not be activated (code ' + IntToStr(Code) + ').' + #13#10#13#10 +
      'Nothing was written to the RGB controller. Details are in:' + #13#10 + LogDir() + #13#10#13#10 +
      'Fix the reported problem and run this setup again, or uninstall it from Settings > Apps.',
      mbError, MB_OK, IDOK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    ActivateBridge();
end;

function NeedRestart(): Boolean;
begin
  Result := RestartNeeded;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo,
  MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := 'Setup will:' + NewLine +
    Space + '- install AorusLampBridge to ' + ExpandConstant('{app}') + NewLine +
    Space + '- install the WinUHid virtual HID driver (locally signed; its certificate is added to' + NewLine +
    Space + '  the machine''s trusted roots and publishers; the signing key no longer exists)' + NewLine +
    Space + '- verify the board, BIOS variant and RGB controller (one firmware-version read)' + NewLine +
    Space + '- start the bridge now and at every boot (scheduled task, runs as SYSTEM)' + NewLine +
    MemoTasksInfo + NewLine + NewLine +
    'Secure Boot, memory integrity and driver test-signing are not changed.';
end;

function InitializeUninstall(): Boolean;
begin
  PurgeData := SuppressibleMsgBox('Also delete AorusLampBridge settings and verification data?' + #13#10 +
    '(Logs are kept in ' + LogDir() + '.)', mbConfirmation, MB_YESNO, IDNO) = IDYES;
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code: Integer;
  Params: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM AorusLampBridgeTray.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
    Params := 'installer-uninstall';
    if PurgeData then
      Params := Params + ' --purge';
    Code := RunBridge(ExpandConstant('{app}\AorusLampBridge.exe'), Params);
    if Code <> EXIT_OK then
      SuppressibleMsgBox('The driver could not be removed completely (code ' + IntToStr(Code) + ').' + #13#10 +
        'Details: ' + LogDir(), mbError, MB_OK, IDOK);
  end;
end;
