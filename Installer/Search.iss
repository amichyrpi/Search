[Setup]
AppId=amichyrpi.Search.Windows
AppName=Search
AppVersion={#DisplayVersion}
AppVerName=Search {#DisplayVersion}
AppPublisher=Search for Windows
AppPublisherURL=https://github.com/amichyrpi/Search
AppUpdatesURL=https://github.com/amichyrpi/Search/releases
VersionInfoVersion={#ProductVersion}.0
VersionInfoProductVersion={#ProductVersion}.0
VersionInfoProductTextVersion={#DisplayVersion}
DefaultDirName={localappdata}\Programs\Search
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os or arm64
ArchitecturesInstallIn64BitMode=x64os or arm64
MinVersion=10.0.19041
UninstallDisplayIcon={app}\Search.exe
SetupIconFile=..\Icon\Search.ico
OutputBaseFilename=SearchInstall
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplicationsFilter=Search.exe
RestartApplications=no

[Files]
Source: "{#Payload}\win-x64\*"; DestDir: "{app}"; Check: not IsArm64; Flags: ignoreversion
Source: "{#Payload}\win-arm64\*"; DestDir: "{app}"; Check: IsArm64; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Search"; Filename: "{app}\Search.exe"

[UninstallDelete]
Type: filesandordirs; Name: "{app}\.search-updates"

[Run]
Filename: "{app}\Search.exe"; Description: "{cm:LaunchProgram,Search}"; Flags: nowait postinstall skipifsilent
