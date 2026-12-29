#ifndef TargetArch
  #error Specify x64 or arm64 for TargetArch
#endif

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
#if TargetArch == "x64"
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
#elif TargetArch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
  #error Unsupported architecture
#endif
OutputBaseFilename=SearchInstall-{#TargetArch}
MinVersion=10.0.19041
UninstallDisplayIcon={app}\Search.exe
SetupIconFile=..\Icon\Search.ico
Compression=lzma2/fast
LZMADictionarySize=2048
LZMANumBlockThreads=2
LZMABlockSize=17408
SolidCompression=yes
WizardStyle=modern
CloseApplicationsFilter=Search.exe
RestartApplications=no

[Files]
Source: "{#Payload}\win-{#TargetArch}\*"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Search"; Filename: "{app}\Search.exe"; AppUserModelID: "amichyrpi.Search.Windows"

[UninstallDelete]
Type: filesandordirs; Name: "{app}\.search-updates"

[Run]
Filename: "{app}\Search.exe"; Flags: nowait skipifsilent runasoriginaluser

[Code]
// An in-app update may be running from a version folder, leaving the
// original launcher unlocked. Include that process in Setup's close check.
procedure RegisterExtraCloseApplicationsResources;
var
  Root, Exe: String;
  Entry: TFindRec;
begin
  Root := ExpandConstant('{app}\.search-updates\');
  if FindFirst(Root + '*.*.*', Entry) then
  try
    repeat
      Exe := Root + Entry.Name + '\Search.exe';
      if (Entry.Name <> '.') and (Entry.Name <> '..') and
         ((Entry.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and FileExists(Exe) then
        RegisterExtraCloseApplicationsResource(False, Exe);
    until not FindNext(Entry);
  finally
    FindClose(Entry);
  end;
end;
