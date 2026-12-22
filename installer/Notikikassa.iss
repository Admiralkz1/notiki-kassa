; Установщик Notiki kassa. Сборка: ISCC.exe /DAppVersion=1.1.0 installer\Notikikassa.iss  ->  dist\Notikikassa-Setup.exe
#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif

[Setup]
AppId={{B7C0A2E4-6B7D-4C0E-9F4B-2D5C8A1E3F10}
AppName=Notiki kassa
AppVersion={#AppVersion}
AppPublisher=Notiki
; Программа (x86) ставится в C:\Program Files\Notiki kassa\ на 64-разрядной Windows; данные — отдельно в ProgramData.
DefaultDirName={autopf}\Notiki kassa
DefaultGroupName=Notiki kassa
ArchitecturesInstallIn64BitMode=x64
OutputDir=..\dist
OutputBaseFilename=Notikikassa-Setup
Compression=lzma2
SolidCompression=yes
PrivilegesRequired=admin
; 6.3 = Windows 8.1
MinVersion=6.3
WizardStyle=modern
AppMutex=Global\Notikikassa.SingleInstance
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\Notikikassa.exe
SetupIconFile=..\src\Notikikassa.Desktop\Assets\app.ico
DisableProgramGroupPage=yes

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительные значки:"

[Files]
Source: "..\src\Notikikassa.Desktop\bin\Release\net48\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,*.xml"

[Dirs]
; Каталог данных создаётся пустым и НЕ удаляется ни при обновлении, ни при удалении программы.
Name: "{commonappdata}\Notikikassa"; Permissions: users-modify
Name: "{commonappdata}\Notikikassa\Data"; Permissions: users-modify
Name: "{commonappdata}\Notikikassa\Images"; Permissions: users-modify
Name: "{commonappdata}\Notikikassa\Images\Products"; Permissions: users-modify
Name: "{commonappdata}\Notikikassa\Backups"; Permissions: users-modify
Name: "{commonappdata}\Notikikassa\Temp"; Permissions: users-modify

[Icons]
Name: "{autoprograms}\Notiki kassa"; Filename: "{app}\Notikikassa.exe"
Name: "{autodesktop}\Notiki kassa"; Filename: "{app}\Notikikassa.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Notikikassa.exe"; Description: "Запустить Notiki kassa"; Flags: nowait postinstall skipifsilent

[Code]
// .NET Framework 4.8: значение Release >= 528040
function IsDotNet48Installed: Boolean;
var
  Release: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM, 'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full', 'Release', Release)
            and (Release >= 528040);
end;

function InitializeSetup: Boolean;
begin
  Result := True;
  if not IsDotNet48Installed then
  begin
    MsgBox('Для работы Notiki kassa требуется Microsoft .NET Framework 4.8.' + #13#10 + #13#10 +
           'Установите его (автономный установщик на сайте Microsoft; для Windows 8.1 сначала нужны обновления Windows Update) ' +
           'и запустите установку Notiki kassa снова.', mbError, MB_OK);
    Result := False;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    MsgBox('Программа удалена. Данные (продажи, каталог, фотографии, резервные копии) сохранены в папке' + #13#10 +
           ExpandConstant('{commonappdata}\Notikikassa') + #13#10 + 'и будут использованы при повторной установке.',
           mbInformation, MB_OK);
end;
