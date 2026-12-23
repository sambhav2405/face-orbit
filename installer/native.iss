; The Windows app. It takes the place of the earlier one: same AppId, same folder, one entry in Windows.
[Setup]
AppId={{7C1B6D7E-9B3A-4E3F-9C1E-FACE0RB17001}
AppName=Face Orbit
AppVersion=2.0.2
AppPublisher=Sambhav Jain
DefaultDirName={autopf}\Face Orbit
DefaultGroupName=Face Orbit
PrivilegesRequired=lowest
OutputDir=..\out
OutputBaseFilename=FaceOrbit-Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\native\FaceOrbit.ico
UninstallDisplayIcon={app}\FaceOrbit.exe
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Tasks]
Name: "desktopicon"; Description: "Add a desktop shortcut"; Flags: checkedonce

[InstallDelete]
; the earlier app's program files (photos, people and settings are kept elsewhere and stay)
Type: filesandordirs; Name: "{app}\_internal"

[Files]
Source: "..\out\native\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{group}\Face Orbit"; Filename: "{app}\FaceOrbit.exe"
Name: "{autodesktop}\Face Orbit"; Filename: "{app}\FaceOrbit.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\FaceOrbit.exe"; Description: "Open Face Orbit"; Flags: nowait postinstall skipifsilent

[Code]
// the 2.0.0 and 2.0.1 installers put a second copy beside the earlier app: take it away
procedure CurStepChanged(CurStep: TSetupStep);
var Uninstaller: String; R: Integer;
begin
  if (CurStep = ssInstall) and RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7C1B6D7E-9B3A-4E3F-9C1E-FACE0RB17002}_is1', 'UninstallString', Uninstaller) then
    Exec(RemoveQuotes(Uninstaller), '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '', SW_HIDE, ewWaitUntilTerminated, R);
end;
