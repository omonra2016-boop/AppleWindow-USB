#define AppName "AppleWindow WPD Pilot"
#define AppVersion "0.2.4"
#define AppPublisher "AppleWindow"

[Setup]
AppId={{DDA6CDA1-1DAB-42AA-913D-08B4C3C2A020}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={localappdata}\Programs\AppleWindow-WPD-Pilot
DefaultGroupName=AppleWindow WPD Pilot
OutputDir=..\dist
OutputBaseFilename=AppleWindow-WPD-Pilot-Setup-0.2.4
Compression=lzma
SolidCompression=yes
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64
PrivilegesRequired=lowest
SetupIconFile=..\assets\AppleWindow.ico
UninstallDisplayIcon={app}\AppleWindow.exe

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительные значки:"

[Icons]
Name: "{group}\AppleWindow WPD Pilot"; Filename: "{app}\AppleWindow.exe"; IconFilename: "{app}\AppleWindow.exe"
Name: "{autodesktop}\AppleWindow WPD Pilot"; Filename: "{app}\AppleWindow.exe"; IconFilename: "{app}\AppleWindow.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\AppleWindow.exe"; Description: "Запустить AppleWindow"; Flags: postinstall nowait skipifsilent
