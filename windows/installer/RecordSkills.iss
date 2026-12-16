#define Stage "..\out"
#define ExeName "Record Skills.exe"
#define InstanceMutex "Local\RecordSkills"

[Setup]
AppId={{91FE0C87-9337-44C8-BCC0-57D1ACE95959}
AppName=Record Skills
AppVersion={#AppVer}
AppPublisher=Tyler Dooks
AppMutex={#InstanceMutex}
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\Record Skills
DisableDirPage=yes
DisableProgramGroupPage=yes
SetupIconFile=..\..\assets\icon.ico
UninstallDisplayName=Record Skills
UninstallDisplayIcon={app}\{#ExeName}
LicenseFile={#Stage}\LICENSE
OutputDir={#Stage}
OutputBaseFilename=Record-Skills-Setup-{#AppVer}
Compression=lzma2/max
SolidCompression=yes
LZMANumBlockThreads=1
CompressionThreads=2
CloseApplications=no

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"

[InstallDelete]
Type: files; Name: "{app}\install.ps1"
Type: files; Name: "{app}\uninstall.ps1"
Type: files; Name: "{userdesktop}\Record Skills.lnk"; Tasks: not desktopicon

[UninstallDelete]
Type: dirifempty; Name: "{app}\whisper"
Type: dirifempty; Name: "{app}\ffmpeg"
Type: dirifempty; Name: "{app}"

[Files]
Source: "{#Stage}\{#ExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Stage}\{#ExeName}.config"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Stage}\whisper\*"; DestDir: "{app}\whisper"; Flags: ignoreversion
Source: "{#Stage}\ffmpeg\ffmpeg.exe"; DestDir: "{app}\ffmpeg"; Flags: ignoreversion
Source: "{#Stage}\ffmpeg\LICENSE"; DestDir: "{app}\ffmpeg"; Flags: ignoreversion
Source: "{#Stage}\ffmpeg\README.txt"; DestDir: "{app}\ffmpeg"; Flags: ignoreversion
Source: "{#Stage}\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Stage}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Stage}\THIRD_PARTY_NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\Record Skills"; Filename: "{app}\{#ExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#ExeName}"
Name: "{userdesktop}\Record Skills"; Filename: "{app}\{#ExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#ExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#ExeName}"; WorkingDir: "{app}"; Description: "Launch Record Skills"; Flags: nowait postinstall skipifsilent

[Code]
function Running: Boolean;
begin
  Result := CheckForMutexes('{#InstanceMutex}');
end;

function WaitForExit: Boolean;
var
  I: Integer;
begin
  for I := 1 to 30 do begin
    if not Running then break;
    Sleep(100);
  end;
  Result := not Running;
end;

function StopRecorder(Dir: String): Boolean;
var
  Exe: String;
  Version: Int64;
  Code: Integer;
begin
  Result := True;
  if not Running then exit;
  Exe := AddBackslash(Dir) + '{#ExeName}';
  if not FileExists(Exe) then begin
    Result := False;
    exit;
  end;
  { Earlier builds interpret unknown switches as normal launches. }
  if GetPackedVersion(Exe, Version) then
    if ComparePackedVersion(Version, PackVersionComponents(0, 1, 0, 1)) >= 0 then
      Exec(Exe, '--quit', Dir, SW_HIDE, ewWaitUntilTerminated, Code);
  if WaitForExit then exit;
  if Running then
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM "{#ExeName}"', Dir,
         SW_HIDE, ewWaitUntilTerminated, Code);
  Result := WaitForExit;
end;

{ Handle the early AppMutex check, then check again immediately before copying. }
function InitializeSetup: Boolean;
begin
  Result := StopRecorder(ExpandConstant('{localappdata}\Programs\Record Skills'));
  if not Result then
    SuppressibleMsgBox('Quit Record Skills and run setup again.', mbError, MB_OK, IDOK);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not StopRecorder(ExpandConstant('{app}')) then
    Result := 'Quit Record Skills and try again.';
end;

function InitializeUninstall: Boolean;
begin
  Result := StopRecorder(ExpandConstant('{app}'));
  if not Result then
    SuppressibleMsgBox('Quit Record Skills and try uninstalling again.', mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    if not StopRecorder(ExpandConstant('{app}')) then
      RaiseException('Quit Record Skills and try uninstalling again.');
end;
