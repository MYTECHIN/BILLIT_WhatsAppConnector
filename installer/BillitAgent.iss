; Built by Build-Installer.ps1, which passes AppVersion and Stage.
#define AppName "BILLIT Device Agent"
#define AppExe "BILLIT_WhatsAppConnector.exe"
#define ServiceName "BILLIT_DeviceAgent"
#define PanelUrl "http://localhost:5050/"

[Setup]
; Never change AppId: it is how Windows recognises an upgrade.
AppId={{6B0E0C7B-6B5B-4E43-9F0B-3B8D5B1C7A52}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=MyTechin
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\BILLIT\Device Agent
; Always Program Files: the service runs as SYSTEM, so ordinary users must not be able to change its files.
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
DefaultGroupName=BILLIT
PrivilegesRequired=admin
MinVersion=10.0.17763
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputBaseFilename=BILLIT-Agent-Setup-{#AppVersion}
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
; The service is stopped below; there is nothing else to close.
CloseApplications=no
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}

[InstallDelete]
; Old library files must not survive an upgrade.
Type: filesandordirs; Name: "{app}\bridge"

[Files]
Source: "{#Stage}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[INI]
Filename: "{app}\Control Panel.url"; Section: "InternetShortcut"; Key: "URL"; String: "{#PanelUrl}"

[Icons]
Name: "{group}\BILLIT Device Agent"; Filename: "{app}\Control Panel.url"; IconFilename: "{app}\{#AppExe}"
Name: "{commondesktop}\BILLIT Device Agent"; Filename: "{app}\Control Panel.url"; IconFilename: "{app}\{#AppExe}"

[Run]
Filename: "{#PanelUrl}"; Description: "Open the control panel to pair this shop"; Flags: postinstall shellexec nowait skipifsilent; Check: ServiceInstalled

[UninstallRun]
Filename: "{app}\{#AppExe}"; Parameters: "--uninstall"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveService"

[UninstallDelete]
Type: filesandordirs; Name: "{app}"

[Code]
var
  InstallOk: Boolean;

function ServiceInstalled: Boolean;
begin
  Result := InstallOk;
end;

{ "net stop" waits until the service has really stopped. Also covers agents installed by the old .bat file. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  Result := '';
  Exec(ExpandConstant('{sys}\net.exe'), 'stop {#ServiceName}', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  if CurStep <> ssPostInstall then Exit;
  WizardForm.StatusLabel.Caption := 'Starting the BILLIT service...';
  InstallOk := Exec(ExpandConstant('{app}\{#AppExe}'), '--install', ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, Code)
    and (Code = 0);
  if not InstallOk then
    SuppressibleMsgBox('The files were copied, but the BILLIT service did not start (code ' + IntToStr(Code) + ').' + #13#10 +
      'Another program may be using port 5050. Restart the PC and run this setup again.' + #13#10#13#10 +
      'Logs: ' + ExpandConstant('{commonappdata}\BILLIT\WhatsAppConnector\logs'), mbError, MB_OK, IDOK);
end;

{ Lets a silent rollout detect that the service did not start. }
function GetCustomSetupExitCode: Integer;
begin
  if InstallOk then Result := 0 else Result := 20;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep <> usPostUninstall then Exit;
  if SuppressibleMsgBox('Also delete this shop''s pairing, WhatsApp login and logs?' + #13#10 +
    'Choose No if you are going to install the agent again.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
    DelTree(ExpandConstant('{commonappdata}\BILLIT\WhatsAppConnector'), True, True, True);
end;
