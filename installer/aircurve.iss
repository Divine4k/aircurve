; Aircurve setup. Built by GitHub Actions with Inno Setup:
;   ISCC /DAppVersion=0.2.5 /DSource=..\out\Aircurve installer\aircurve.iss
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef Source
  #define Source "..\out\Aircurve"
#endif
#define ServiceName "Aircurve"

[Setup]
AppId={{6F0B8C5E-2A51-4E0B-9C5B-A1C0F7E3D9B2}
AppName=Aircurve
AppVersion={#AppVersion}
AppPublisher=Divine4k
DefaultDirName={autopf}\Aircurve
DefaultGroupName=Aircurve
DisableProgramGroupPage=yes
DisableDirPage=no
UsePreviousAppDir=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\out
OutputBaseFilename=AircurveSetup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName=Aircurve
UninstallDisplayIcon={app}\desktop\Aircurve.exe
CloseApplications=no
SetupLogging=no

[Tasks]
Name: "autostart"; Description: "Start the tray icon when Windows starts"
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "{#Source}\service\*"; DestDir: "{app}\service"; Flags: recursesubdirs ignoreversion
Source: "{#Source}\desktop\*"; DestDir: "{app}\desktop"; Flags: recursesubdirs ignoreversion
; Microsoft's installer for the WebView2 runtime, which draws Aircurve's window. Kept next to
; the app so the window can repair itself if the runtime ever goes missing.
Source: "{#Source}\MicrosoftEdgeWebview2Setup.exe"; DestDir: "{app}\desktop"; Flags: ignoreversion
; The PawnIO driver installer is only needed during setup.
Source: "{#Source}\PawnIO_setup.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall

[InstallDelete]
; Left over from the first script-based installs.
Type: files; Name: "{app}\uninstall.ps1"
Type: files; Name: "{app}\install.ps1"

[Icons]
Name: "{group}\Aircurve"; Filename: "{app}\desktop\Aircurve.exe"
Name: "{autodesktop}\Aircurve"; Filename: "{app}\desktop\Aircurve.exe"; Tasks: desktopicon

[Registry]
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Aircurve"; ValueData: """{app}\desktop\Aircurve.exe"" --tray"; Flags: uninsdeletevalue; Tasks: autostart
; Aircurve's own notes for the uninstaller (for example whether it installed PawnIO).
Root: HKLM; Subkey: "Software\Aircurve"; Flags: uninsdeletekey

[Run]
Filename: "{app}\desktop\Aircurve.exe"; Description: "Open Aircurve"; Flags: nowait postinstall skipifsilent

[Code]
const
  ServiceName = '{#ServiceName}';
  PawnUninstallKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO';

function Sc(const Args: String): Integer;
var
  Code: Integer;
begin
  if not Exec(ExpandConstant('{sys}\sc.exe'), Args, '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Code := -1;
  Result := Code;
end;

function ServiceExists(): Boolean;
begin
  Result := Sc('query ' + ServiceName) = 0;
end;

procedure StopEverything();
var
  Code, I: Integer;
begin
  if ServiceExists() then
  begin
    Sc('stop ' + ServiceName);
    { Wait until the service has really stopped, so its files can be replaced. }
    for I := 1 to 40 do
    begin
      Exec(ExpandConstant('{cmd}'), '/c sc query ' + ServiceName + ' | find "STOPPED"', '', SW_HIDE, ewWaitUntilTerminated, Code);
      if Code = 0 then Break;
      Sleep(500);
    end;
  end;
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/f /im Aircurve.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/f /im Aircurve.Service.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Sleep(500);
end;

function PawnInstalled(): Boolean;
begin
  Result := RegKeyExists(HKLM64, PawnUninstallKey) or RegKeyExists(HKLM32, PawnUninstallKey)
    or DirExists(ExpandConstant('{commonpf64}\PawnIO'));
end;

function WebView2Version(): String;
var
  V: String;
begin
  V := '';
  if not RegQueryStringValue(HKLM32, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', V) then
    RegQueryStringValue(HKCU, 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', V);
  if V = '0.0.0.0' then V := '';
  Result := V;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopEverything();
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
  Exe, Bin: String;
begin
  if CurStep <> ssPostInstall then Exit;

  { PawnIO is the signed driver that reaches the motherboard's fan chip. }
  if not PawnInstalled() then
  begin
    WizardForm.StatusLabel.Caption := 'Installing the PawnIO driver...';
    if Exec(ExpandConstant('{tmp}\PawnIO_setup.exe'), '-install -silent', '', SW_HIDE, ewWaitUntilTerminated, Code) then
      { Remember that Aircurve brought it, so uninstall can take it away again. }
      RegWriteDWordValue(HKLM, 'Software\Aircurve', 'InstalledPawnIO', 1);
  end;

  { The WebView2 runtime draws Aircurve's window. Windows 11 normally has it, but not always. }
  if WebView2Version() = '' then
  begin
    WizardForm.StatusLabel.Caption := 'Installing the Microsoft WebView2 runtime (needs the internet)...';
    if Exec(ExpandConstant('{app}\desktop\MicrosoftEdgeWebview2Setup.exe'), '/silent /install', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0) then
      RegWriteDWordValue(HKLM, 'Software\Aircurve', 'InstalledWebView2', 1);
  end;

  { Earlier builds started the tray per user; the installer now does it for the whole PC. }
  RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Aircurve');

  WizardForm.StatusLabel.Caption := 'Starting the Aircurve service...';
  Exe := ExpandConstant('{app}\service\Aircurve.Service.exe');
  Bin := 'binPath= "\"' + Exe + '\""';
  if ServiceExists() then
    Sc('config ' + ServiceName + ' ' + Bin + ' start= auto')
  else
    Sc('create ' + ServiceName + ' ' + Bin + ' start= auto DisplayName= "Aircurve fan control"');
  Sc('description ' + ServiceName + ' "Controls fan speeds and lighting, and monitors temperatures."');
  { If the service ever crashes, Windows starts it again after 5 seconds. }
  Sc('failure ' + ServiceName + ' reset= 60 actions= restart/5000/restart/5000/restart/5000');
  { Let the person at the PC start and stop the service without an administrator prompt, so that opening
    Aircurve can bring a stopped service back by itself. Everything else stays with administrators. }
  Sc('sdset ' + ServiceName + ' D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWRPWPLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)');
  Sc('start ' + ServiceName);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code: Integer;
  Cmd: String;
  OursPawn, OursWeb: Cardinal;
  Find: TFindRec;
  Base: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    { Stopping the service hands the fans back to the BIOS. }
    StopEverything();
    Sc('delete ' + ServiceName);
    { Read this before the uninstaller removes Aircurve's registry key. }
    OursPawn := 0;
    RegQueryDWordValue(HKLM, 'Software\Aircurve', 'InstalledPawnIO', OursPawn);
    if OursPawn = 1 then
    begin
      Cmd := '';
      if not RegQueryStringValue(HKLM64, PawnUninstallKey, 'QuietUninstallString', Cmd) then
        RegQueryStringValue(HKLM32, PawnUninstallKey, 'QuietUninstallString', Cmd);
      if Cmd <> '' then
        Exec(ExpandConstant('{cmd}'), '/c "' + Cmd + '"', '', SW_HIDE, ewWaitUntilTerminated, Code);
    end;
    { Same for the WebView2 runtime: remove it only if Aircurve's setup was what installed it. }
    OursWeb := 0;
    RegQueryDWordValue(HKLM, 'Software\Aircurve', 'InstalledWebView2', OursWeb);
    if OursWeb = 1 then
    begin
      Base := ExpandConstant('{commonpf32}\Microsoft\EdgeWebView\Application\');
      if FindFirst(Base + '*', Find) then
      try
        repeat
          if (Find.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0) and FileExists(Base + Find.Name + '\Installer\setup.exe') then
            Exec(Base + Find.Name + '\Installer\setup.exe', '--uninstall --msedgewebview --system-level --force-uninstall', '', SW_HIDE, ewWaitUntilTerminated, Code);
        until not FindNext(Find);
      finally
        FindClose(Find);
      end;
    end;
  end;

  if CurUninstallStep = usPostUninstall then
  begin
    { Settings, downloaded updates, the window's browser data, logs registration, autostart. }
    DelTree(ExpandConstant('{commonappdata}\Aircurve'), True, True, True);
    DelTree(ExpandConstant('{localappdata}\Aircurve'), True, True, True);
    DelTree(ExpandConstant('{app}'), True, True, True);
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Aircurve');
    RegDeleteValue(HKLM, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Aircurve');
    RegDeleteKeyIncludingSubkeys(HKLM, 'Software\Aircurve');
    RegDeleteKeyIncludingSubkeys(HKLM, 'SYSTEM\CurrentControlSet\Services\EventLog\Application\Aircurve');
    RegDeleteKeyIncludingSubkeys(HKLM, 'SYSTEM\CurrentControlSet\Services\EventLog\Application\Aircurve.Service');
  end;
end;
