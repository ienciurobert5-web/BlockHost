
#define MyAppName "BlockHost"
#define MyAppVersion GetVersionNumbersString("publish\BlockHost.exe")
#define MyAppPublisher "BlockHost"

[Setup]
AppId={{B7A2C91E-6D43-4F81-9A25-8E1C5D703B42}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}
VersionInfoProductVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\BlockHost
DefaultGroupName=BlockHost
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
OutputDir=installer-output
OutputBaseFilename=BlockHost-Setup
SetupIconFile=Assets\BlockHost.ico
UninstallDisplayIcon={app}\BlockHost.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UsePreviousAppDir=yes

[Tasks]
Name: "desktopicon"; Description: "Create a Desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
Source: "publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\BlockHost"; Filename: "{app}\BlockHost.exe"
Name: "{autodesktop}\BlockHost"; Filename: "{app}\BlockHost.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\BlockHost.exe"; Description: "Launch BlockHost"; Flags: postinstall nowait skipifsilent

[Code]
var
  DeleteServerData: Boolean;

function InitializeUninstall(): Boolean;
var
  Answer: Integer;
begin
  Result := False;
  DeleteServerData := False;

  Answer := MsgBox(
    'Would you also like to permanently delete your BlockHost server data and worlds?' + #13#10 + #13#10 +
    'Yes: Delete the Servers folder in your Documents.' + #13#10 +
    'No: Keep your servers and worlds.',
    mbConfirmation, MB_YESNOCANCEL);

  if Answer = IDCANCEL then
    Exit;

  DeleteServerData := (Answer = IDYES);

  if DeleteServerData then
  begin
    Answer := MsgBox(
      'Are you absolutely sure?' + #13#10 + #13#10 +
      'Your Minecraft server folders and worlds will be permanently deleted.' + #13#10 +
      'You can reinstall BlockHost later, but deleted server data cannot be recovered.',
      mbCriticalError, MB_YESNO);

    if Answer <> IDYES then
      Exit;
  end
  else
  begin
    Answer := MsgBox(
      'Are you sure you want to uninstall BlockHost?' + #13#10 + #13#10 +
      'Your server data and worlds will be kept in your Documents folder.' + #13#10 +
      'You can reinstall BlockHost at any time.',
      mbConfirmation, MB_YESNO);

    if Answer <> IDYES then
      Exit;
  end;

  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ServerDataDirectory: String;
begin
  if (CurUninstallStep = usPostUninstall) and DeleteServerData then
  begin
    ServerDataDirectory := ExpandConstant('{userdocs}\\BlockHost\\Servers');

    if DirExists(ServerDataDirectory) then
    begin
      if not DelTree(ServerDataDirectory, True, True, True) then
        MsgBox(
          'BlockHost was uninstalled, but Windows could not remove all server data from:' + #13#10 + ServerDataDirectory + #13#10 + #13#10 +
          'You may need to remove that folder manually.',
          mbError, MB_OK);
    end;
  end;
end;
