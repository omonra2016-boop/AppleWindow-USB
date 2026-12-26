#define AppName "AppleWindow"
#define AppVersion "0.2.8"
#define AppPublisher "AppleWindow"

[Setup]
AppId={{DDA6CDA1-1DAB-42AA-913D-08B4C3C2A020}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={localappdata}\Programs\AppleWindow
DefaultGroupName=AppleWindow
OutputDir=..\dist
OutputBaseFilename=AppleWindow-Setup-0.2.8
Compression=lzma
SolidCompression=yes
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64
PrivilegesRequired=lowest
SetupIconFile=..\assets\AppleWindow.ico
UninstallDisplayIcon={app}\AppleWindow.exe

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\assets\AppleWindow.ico"; DestDir: "{app}"; Flags: ignoreversion

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительные значки:"

[Icons]
Name: "{group}\AppleWindow"; Filename: "{app}\AppleWindow.exe"; IconFilename: "{app}\AppleWindow.ico"
Name: "{autodesktop}\AppleWindow"; Filename: "{app}\AppleWindow.exe"; IconFilename: "{app}\AppleWindow.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\AppleWindow.exe"; Description: "Запустить AppleWindow"; Flags: postinstall nowait skipifsilent
