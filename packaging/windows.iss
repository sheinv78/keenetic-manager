#define Entry "KeeneticManager.Desktop.exe"
[Setup]
AppId=KeeneticManager.Desktop
AppName=Keenetic Manager
AppVersion={#AppVersion}
AppPublisher=Keenetic Manager
AppPublisherURL=https://github.com/sheinv78/keenetic-manager
VersionInfoVersion={#AppVersion}.0
DefaultDirName={localappdata}\Programs\Keenetic Manager
DefaultGroupName=Keenetic Manager
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\src\KeeneticManager.Desktop\Assets\keenetic-manager.ico
UninstallDisplayIcon={app}\{#Entry}
OutputBaseFilename=KeeneticManager-{#AppVersion}-win-x64-setup
WizardStyle=modern
Compression=lzma2/fast
SolidCompression=yes
AppMutex=Local\KeeneticManager.Desktop.Running
CloseApplications=no
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#Payload}\*"; Excludes: "\START.txt"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{userprograms}\Keenetic Manager"; Filename: "{app}\{#Entry}"; WorkingDir: "{app}"
Name: "{userdesktop}\Keenetic Manager"; Filename: "{app}\{#Entry}"; WorkingDir: "{app}"; Tasks: desktopicon

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  RunKey, Command: String;
begin
  if CurUninstallStep = usPostUninstall then begin
    { Сохраняем автозапуск, если пользователь переключил его на другую копию. }
    RunKey := 'Software\Microsoft\Windows\CurrentVersion\Run';
    if RegQueryStringValue(HKCU, RunKey, 'KeeneticManager', Command) and
       (CompareText(Command, ExpandConstant('"{app}\{#Entry}" --background')) = 0) then
      RegDeleteValue(HKCU, RunKey, 'KeeneticManager');
  end;
end;
