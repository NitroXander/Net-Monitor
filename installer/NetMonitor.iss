; NetMonitor installer (Inno Setup 6). Build with tools\build-release.ps1, which publishes the apps first.
; ISCC /DAppVersion=0.1.1 /DSourceDir=..\publish\release\NetMonitor installer\NetMonitor.iss

#ifndef AppVersion
  #define AppVersion "0.1.1"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish\release\NetMonitor"
#endif

[Setup]
AppId={{6C1F3B9E-4D2A-4E8B-9F0A-7B5D2C8E1A43}
AppName=NetMonitor
AppVersion={#AppVersion}
AppVerName=NetMonitor {#AppVersion}
AppPublisher=NetMonitor contributors
AppPublisherURL=https://github.com/NitroXander/Net-Monitor
AppSupportURL=https://github.com/NitroXander/Net-Monitor/issues
AppUpdatesURL=https://github.com/NitroXander/Net-Monitor/releases
DefaultDirName={autopf}\NetMonitor
DefaultGroupName=NetMonitor
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
OutputDir=..\publish\release
OutputBaseFilename=NetMonitor-{#AppVersion}-Setup
SetupIconFile=..\src\NetMonitor.App\Assets\NetMonitor.ico
UninstallDisplayIcon={app}\NetMonitor.exe
UninstallDisplayName=NetMonitor
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
CloseApplications=yes
RestartApplications=no
UsedUserAreasWarning=no
VersionInfoVersion={#AppVersion}
VersionInfoProductName=NetMonitor

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "startup"; Description: "Start NetMonitor in the tray when I sign in"; GroupDescription: "Options:"
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Options:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs; Excludes: "*.pdb"

[Icons]
Name: "{autoprograms}\NetMonitor"; Filename: "{app}\NetMonitor.exe"
Name: "{autodesktop}\NetMonitor"; Filename: "{app}\NetMonitor.exe"; Tasks: desktopicon

[Registry]
; The app adds itself to each user's sign-in the first time it runs for them (see StartupEntry in the app). Setup may be
; elevated with a different administrator account, so it can't reliably write the signed-in user's Run key itself.
Root: HKLM; Subkey: "Software\NetMonitor"; ValueType: dword; ValueName: "StartWithWindows"; ValueData: 1; Tasks: startup; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\NetMonitor"; ValueName: "StartWithWindows"; Tasks: not startup; Flags: deletevalue uninsdeletekey

[Run]
Filename: "{app}\NetMonitor.Service.exe"; Parameters: "--install"; StatusMsg: "Installing the NetMonitor service..."; Flags: runhidden waituntilterminated
Filename: "{app}\NetMonitor.exe"; Description: "Open NetMonitor"; Flags: postinstall nowait skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/f /im NetMonitor.exe"; Flags: runhidden; RunOnceId: "StopUI"
Filename: "{sys}\reg.exe"; Parameters: "delete ""HKCU\Software\Microsoft\Windows\CurrentVersion\Run"" /v NetMonitor /f"; Flags: runhidden; RunOnceId: "RemoveStartup"
; Removes the service and everything NetMonitor changed in Windows (firewall rules, hosts block list, auditing).
Filename: "{app}\NetMonitor.Service.exe"; Parameters: "--uninstall"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveService"

[UninstallDelete]
Type: filesandordirs; Name: "{app}"

[Code]
const
  RuntimeUrl = 'https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe';

var
  DownloadPage: TDownloadWizardPage;

{ The window and tray app needs the .NET 10 Desktop Runtime; the service is native and needs nothing. }
function DesktopRuntimeInstalled: Boolean;
var
  FindRec: TFindRec;
begin
  Result := FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\10.*'), FindRec);
  if Result then
    FindClose(FindRec);
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), 'Downloading the .NET 10 Desktop Runtime from Microsoft...', nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  ResultCode: Integer;
begin
  Result := True;
  if (CurPageID <> wpReady) or DesktopRuntimeInstalled then
    Exit;
  DownloadPage.Clear;
  DownloadPage.Add(RuntimeUrl, 'windowsdesktop-runtime-win-x64.exe', '');
  DownloadPage.Show;
  try
    try
      DownloadPage.Download;
      DownloadPage.SetText('Installing the .NET 10 Desktop Runtime...', '');
      if not Exec(ExpandConstant('{tmp}\windowsdesktop-runtime-win-x64.exe'), '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, ResultCode)
         or not ((ResultCode = 0) or (ResultCode = 3010) or (ResultCode = 1638)) then
      begin
        MsgBox('The .NET 10 Desktop Runtime could not be installed (code ' + IntToStr(ResultCode) + '). ' +
               'Install it from https://dotnet.microsoft.com/download/dotnet/10.0 and run setup again.', mbError, MB_OK);
        Result := False;
      end;
    except
      if DownloadPage.AbortedByUser then
        Log('Runtime download cancelled')
      else
        MsgBox('Could not download the .NET 10 Desktop Runtime: ' + GetExceptionMessage + #13#10 +
               'Install it from https://dotnet.microsoft.com/download/dotnet/10.0 and run setup again.', mbError, MB_OK);
      Result := False;
    end;
  finally
    DownloadPage.Hide;
  end;
end;

{ Stop a running service (and the tray app) so their files can be replaced when upgrading. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop NetMonitor', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/f /im NetMonitor.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/f /im NetMonitor.Service.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(1500);
  Result := '';
end;
