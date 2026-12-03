[Setup]
AppId={{7C1B6D7E-9B3A-4E3F-9C1E-FACE0RB17001}
AppName=Face Orbit
AppVersion={#Version}
AppPublisher=Sambhav Jain
DefaultDirName={autopf}\Face Orbit
DefaultGroupName=Face Orbit
PrivilegesRequired=lowest
OutputDir=..\out
OutputBaseFilename=FaceOrbit-Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\desktop\FaceOrbit.ico
UninstallDisplayIcon={app}\FaceOrbit.exe
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Tasks]
Name: "desktopicon"; Description: "Add a desktop shortcut"; Flags: checkedonce

[Files]
Source: "..\dist\FaceOrbit\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{group}\Face Orbit"; Filename: "{app}\FaceOrbit.exe"
Name: "{autodesktop}\Face Orbit"; Filename: "{app}\FaceOrbit.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\FaceOrbit.exe"; Description: "Open Face Orbit"; Flags: nowait postinstall skipifsilent
