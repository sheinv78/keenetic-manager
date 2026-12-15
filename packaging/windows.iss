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
DisableWelcomePage=no
WizardSizePercent=120,130
WizardImageFile={#WizardCover}
WizardSmallImageFile=..\src\KeeneticManager.Desktop\Assets\keenetic-manager.png
Compression=lzma2/fast
SolidCompression=yes
AppMutex=Local\KeeneticManager.Desktop.Running
CloseApplications=no
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Messages]
english.WelcomeLabel1=Install [name]
russian.WelcomeLabel1=Установка [name]
english.WelcomeLabel2=Version {#AppVersion} for Windows x64 will be installed for your account.
russian.WelcomeLabel2=Версия {#AppVersion} для Windows x64 будет установлена для вашей учётной записи.
english.FinishedHeadingLabel=Installation complete
russian.FinishedHeadingLabel=Установка завершена
english.FinishedLabel=Open [name] from the Start menu.
russian.FinishedLabel=Запустите [name] из меню «Пуск».

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#Payload}\*"; Excludes: "\START.txt"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{userprograms}\Keenetic Manager"; Filename: "{app}\{#Entry}"; WorkingDir: "{app}"
Name: "{userdesktop}\Keenetic Manager"; Filename: "{app}\{#Entry}"; WorkingDir: "{app}"; Tasks: desktopicon

[Code]
{ Показываем широкую обложку над текстом с сохранением исходных пропорций. }
procedure LayoutCover(Image: TBitmapImage; Heading, Body: TNewStaticText);
var
  PageWidth, CoverHeight, Margin: Integer;
begin
  PageWidth := Image.Parent.ClientWidth;
  CoverHeight := PageWidth * Image.Bitmap.Height div Image.Bitmap.Width;
  Image.SetBounds(0, 0, PageWidth, CoverHeight);
  Margin := ScaleX(20);
  Heading.SetBounds(Margin, CoverHeight + ScaleY(18), PageWidth - 2 * Margin, 1);
  Heading.AdjustHeight;
  Body.SetBounds(Margin, Heading.Top + Heading.Height + ScaleY(10), Heading.Width, 1);
  Body.AdjustHeight;
end;

procedure InitializeWizard;
var
  Icon: TBitmapImage;
  Padding: Integer;
begin
  Icon := WizardForm.WizardSmallBitmapImage;
  Padding := ScaleY(8);
  Icon.SetBounds(Icon.Left, Icon.Top + Padding, Icon.Width - 2 * Padding, Icon.Height - 2 * Padding);
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpWelcome then
    LayoutCover(WizardForm.WizardBitmapImage, WizardForm.WelcomeLabel1, WizardForm.WelcomeLabel2)
  else if CurPageID = wpFinished then
  begin
    { При запросе перезагрузки оставляем штатное расположение переключателей. }
    if WizardForm.YesRadio.Visible then
      WizardForm.WizardBitmapImage2.Visible := False
    else
      LayoutCover(WizardForm.WizardBitmapImage2, WizardForm.FinishedHeadingLabel, WizardForm.FinishedLabel);
  end;
end;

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
