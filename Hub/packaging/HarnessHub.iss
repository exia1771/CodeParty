; Code Party - Windows 11 x64 installer.
; Framework-dependent build by default; pass /DSelfContained=1 for an offline bundle.

#define AppName "Code Party"
#define AppPublisher "Code Party"
#define AppExe "HarnessHub.Host.exe"
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\artifacts\publish\win-x64-framework-dependent"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts\installer"
#endif
#ifndef SelfContained
  #define SelfContained "0"
#endif

[Setup]
AppId={{9ED045E4-1505-49D8-8DFD-416F08AEB3BA}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\HarnessHub
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
OutputDir={#OutputDir}
OutputBaseFilename=HarnessHub-Setup-{#AppVersion}
SetupIconFile=..\app\HarnessHub.Host\Assets\HarnessHub.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern dynamic
SetupLogging=yes
CloseApplications=yes
RestartApplications=no
AppMutex=Local\HarnessHub.SingleInstance
UninstallDisplayIcon={app}\{#AppExe}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} installer

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
; Never package a previously generated update bundle back into a new installer.
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "updates\*"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
#if SelfContained == "0"
Filename: "{tmp}\windowsdesktop-runtime-10.0.10-win-x64.exe"; Parameters: "/install /quiet /norestart"; StatusMsg: "Installing the .NET 10 Desktop Runtime..."; Flags: waituntilterminated; Check: NeedDesktopRuntime
Filename: "{tmp}\aspnetcore-runtime-10.0.10-win-x64.exe"; Parameters: "/install /quiet /norestart"; StatusMsg: "Installing the ASP.NET Core Runtime..."; Flags: waituntilterminated; Check: NeedAspNetRuntime
#endif
Filename: "{app}\service\HarnessHub.Service.exe"; Parameters: "--data-dir ""{localappdata}\HarnessHub"" --backup-database ""{localappdata}\HarnessHub\backup-before-{#AppVersion}.db"""; StatusMsg: "Backing up the existing local database..."; Flags: runhidden waituntilterminated; Check: HasExistingDatabase
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent

[Code]
const
  DesktopRuntimeUrl = 'https://dotnetcli.azureedge.net/dotnet/WindowsDesktop/10.0.10/windowsdesktop-runtime-10.0.10-win-x64.exe';
  DesktopRuntimeFile = 'windowsdesktop-runtime-10.0.10-win-x64.exe';
  DesktopRuntimeSha256 = 'e82fc901c8f52d716293b2bc0830ce0dd254a06268c457a19e8fc503560a84d1';
  AspNetRuntimeUrl = 'https://dotnetcli.azureedge.net/dotnet/aspnetcore/Runtime/10.0.10/aspnetcore-runtime-10.0.10-win-x64.exe';
  AspNetRuntimeFile = 'aspnetcore-runtime-10.0.10-win-x64.exe';
  AspNetRuntimeSha256 = '586bcc0cf291ecde7bacff811d28c1cabd36b1f3fb81801ce4d2fb788c61bc88';

var
  DownloadPage: TDownloadWizardPage;
  DesktopRuntimeNeeded: Boolean;
  AspNetRuntimeNeeded: Boolean;
  ServiceWasRunning: Boolean;
  ServiceRestartHandled: Boolean;

function RuntimePresent(const RuntimeName: String): Boolean;
var
  OutputFile: String;
  ResultCode: Integer;
  Lines: TStringList;
  I: Integer;
begin
  Result := False;
  OutputFile := ExpandConstant('{tmp}\harnesshub-runtimes.txt');
  DeleteFile(OutputFile);
  if not Exec(ExpandConstant('{cmd}'), '/c dotnet --list-runtimes > "' + OutputFile + '" 2>&1', '',
      SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Exit;

  Lines := TStringList.Create;
  try
    if FileExists(OutputFile) then
    begin
      Lines.LoadFromFile(OutputFile);
      for I := 0 to Lines.Count - 1 do
        if Pos(RuntimeName + ' 10.', Lines[I]) > 0 then
        begin
          Result := True;
          Break;
        end;
    end;
  finally
    Lines.Free;
    DeleteFile(OutputFile);
  end;
end;

function NeedDesktopRuntime: Boolean;
begin
  Result := DesktopRuntimeNeeded;
end;

function NeedAspNetRuntime: Boolean;
begin
  Result := AspNetRuntimeNeeded;
end;

function HasExistingDatabase: Boolean;
begin
  Result := FileExists(ExpandConstant('{localappdata}\HarnessHub\harnesshub.db'));
end;

{ Service-aware updates: an installed gateway holds its executable open, so it must be stopped
  before [Files] and restored only when it was running before the upgrade. A stopped service
  stays stopped; a portable first install has no service and is never registered here. }
type
  TServiceStatus = record
    ServiceType: LongWord;
    CurrentState: LongWord;
    ControlsAccepted: LongWord;
    Win32ExitCode: LongWord;
    ServiceSpecificExitCode: LongWord;
    CheckPoint: LongWord;
    WaitHint: LongWord;
  end;

function OpenSCManager(MachineName, DatabaseName, Access: LongWord): THandle;
  external 'OpenSCManagerW@advapi32.dll stdcall';
function OpenService(Manager: THandle; Name: String; Access: LongWord): THandle;
  external 'OpenServiceW@advapi32.dll stdcall';
function QueryServiceStatus(Service: THandle; var Status: TServiceStatus): Boolean;
  external 'QueryServiceStatus@advapi32.dll stdcall';
function CloseServiceHandle(Service: THandle): Boolean;
  external 'CloseServiceHandle@advapi32.dll stdcall';

function ReadServiceState: Integer;
var
  Manager, Service: THandle;
  Status: TServiceStatus;
begin
  Result := -1;
  Manager := OpenSCManager(0, 0, 1);
  if Manager = 0 then Exit;
  try
    Service := OpenService(Manager, 'HarnessHub', 4);
    if Service = 0 then
    begin
      if DLLGetLastError = 1060 then Result := 0;
      Exit;
    end;
    try
      if QueryServiceStatus(Service, Status) then
        Result := Status.CurrentState;
    finally
      CloseServiceHandle(Service);
    end;
  finally
    CloseServiceHandle(Manager);
  end;
end;

function RunServiceCommand(const Action: String): Boolean;
var
  ResultCode: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\sc.exe'), Action + ' HarnessHub', '',
    SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

function StopService: Boolean;
var
  I: Integer;
begin
  if ReadServiceState() = 1 then
  begin
    Result := True;
    Exit;
  end;
  if not RunServiceCommand('stop') then
  begin
    Result := False;
    Exit;
  end;

  for I := 1 to 60 do
  begin
    if ReadServiceState() = 1 then
    begin
      Result := True;
      Exit;
    end;
    Sleep(500);
  end;

  Result := False;
end;

function StartService: Boolean;
var
  I: Integer;
begin
  if ReadServiceState() = 4 then
  begin
    Result := True;
    Exit;
  end;
  if not RunServiceCommand('start') then
  begin
    Result := False;
    Exit;
  end;

  for I := 1 to 60 do
  begin
    if ReadServiceState() = 4 then
    begin
      Result := True;
      Exit;
    end;
    Sleep(500);
  end;

  Result := False;
end;

procedure ReportServiceRestartFailure;
var
  MessageText: String;
begin
  MessageText :=
    'HarnessHub program files were updated, but the HarnessHub service did not restart.' + #13#10 +
    'Start it manually with: sc start HarnessHub';
  Log(MessageText);
  SaveStringToFile(ExpandConstant('{app}\service-restart-failed.txt'), MessageText + #13#10, False);
  if not WizardSilent then
    MsgBox(MessageText, mbError, MB_OK);
end;

procedure RestoreServiceIfNeeded;
begin
  if not ServiceWasRunning or ServiceRestartHandled then
    Exit;

  ServiceRestartHandled := True;
  if StartService() then
    Log('HarnessHub service restored after upgrade.')
  else
    ReportServiceRestartFailure;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  State: Integer;
begin
  Result := '';
  ServiceWasRunning := False;
  ServiceRestartHandled := False;

  State := ReadServiceState();
  if State = 4 then
  begin
    if not StopService() then
    begin
      Result := 'The HarnessHub service is running but could not be stopped. Stop it manually and retry the installation.';
      Exit;
    end;
    ServiceWasRunning := True;
  end
  else if (State <> 0) and (State <> 1) then
    Result := 'The HarnessHub service status could not be confirmed as stopped. Wait for it to settle and retry.';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    RestoreServiceIfNeeded;
end;

procedure DeinitializeSetup;
begin
  { Covers a cancellation/failure after the service was stopped but before ssPostInstall. }
  RestoreServiceIfNeeded;
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), nil);
  DownloadPage.ShowBaseNameInsteadOfUrl := True;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  ErrorMessage: String;
begin
  if CurPageID <> wpReady then
  begin
    Result := True;
    Exit;
  end;

#if SelfContained == "0"
  DesktopRuntimeNeeded := not RuntimePresent('Microsoft.WindowsDesktop.App');
  AspNetRuntimeNeeded := not RuntimePresent('Microsoft.AspNetCore.App');
  if not (DesktopRuntimeNeeded or AspNetRuntimeNeeded) then
  begin
    Result := True;
    Exit;
  end;

  DownloadPage.Clear;
  if DesktopRuntimeNeeded then
    DownloadPage.Add(DesktopRuntimeUrl, DesktopRuntimeFile, DesktopRuntimeSha256);
  if AspNetRuntimeNeeded then
    DownloadPage.Add(AspNetRuntimeUrl, AspNetRuntimeFile, AspNetRuntimeSha256);

  DownloadPage.Show;
  try
    try
      DownloadPage.Download;
      Result := True;
    except
      if DownloadPage.AbortedByUser then
        Log('Runtime download aborted by user.')
      else
      begin
        ErrorMessage := Format('%s: %s', [DownloadPage.LastBaseNameOrUrl, GetExceptionMessage]);
        SuppressibleMsgBox(AddPeriod(ErrorMessage), mbCriticalError, MB_OK, IDOK);
      end;
      Result := False;
    end;
  finally
    DownloadPage.Hide;
  end;
#else
  Result := True;
#endif
end;
