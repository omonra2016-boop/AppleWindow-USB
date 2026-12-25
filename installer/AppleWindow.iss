#define AppName "AppleWindow"
#define AppVersion "0.1.10"
#define AppPublisher "AppleWindow"

[Setup]
AppId={{A7A4A7C2-87E1-4D7B-92B1-9C3F2B51C118}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={localappdata}\Programs\AppleWindow
DefaultGroupName=AppleWindow
OutputDir=..\dist
OutputBaseFilename=AppleWindow-Setup-0.1.10
Compression=lzma
SolidCompression=yes
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64
PrivilegesRequired=lowest
UninstallDisplayIcon={app}\AppleWindow.exe

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительные значки:"

[Icons]
Name: "{group}\AppleWindow"; Filename: "{app}\AppleWindow.exe"
Name: "{autodesktop}\AppleWindow"; Filename: "{app}\AppleWindow.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\AppleWindow.exe"; Description: "Запустить AppleWindow"; Flags: postinstall nowait skipifsilent
