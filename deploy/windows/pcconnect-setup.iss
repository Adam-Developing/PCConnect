[Setup]
AppId={{8D4F62C5-4A1E-4B9E-9C3B-7F2A1E6D5C01}
AppName=PCConnect (Test Build)
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}.0
VersionInfoProductVersion={#MyAppVersion}
VersionInfoProductName=PCConnect
VersionInfoDescription=PCConnect Windows Setup
AppPublisher=PCConnect
DefaultDirName={localappdata}\Programs\PCConnect-Test
DefaultGroupName=PCConnect (Test Build)
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile={#MyRepoRoot}\clients\windows\PCConnect.Companion\Resources\pcconnect.ico
UninstallDisplayIcon={app}\PCConnect.Companion.exe
CloseApplications=force
OutputDir={#MyOutputDir}
OutputBaseFilename=PCConnect-Windows-Test-Setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
Source: "{#MyStageDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\PCConnect (Test Build)"; Filename: "{app}\PCConnect.Companion.exe"
Name: "{autodesktop}\PCConnect (Test Build)"; Filename: "{app}\PCConnect.Companion.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\PCConnect.Companion.exe"; Description: "Launch PCConnect"; Flags: nowait postinstall skipifsilent
