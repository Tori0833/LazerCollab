#ifndef MyAppVersion
  #define MyAppVersion "1.4.1"
#endif
#ifndef Rid
  #define Rid "win-x64"
#endif
#ifndef ArchAllowed
  #define ArchAllowed "x64compatible"
#endif
#ifndef Arch64Bit
  #define Arch64Bit "x64compatible"
#endif

#define MyAppName "LazerCollab"
#define MyAppPublisher "LazerCollab"
#define MyAppExeName "LazerCollab.exe"
#define MyAppId "{{7E8C4D5A-9B31-4F2C-8A6E-3D1F9C2B7270}"

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableDirPage=no
UsePreviousAppDir=yes
DisableProgramGroupPage=yes
AllowNoIcons=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\installer
OutputBaseFilename=LazerCollab-Setup-{#MyAppVersion}-{#Rid}
SetupIconFile=..\osu.Desktop\lazer.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed={#ArchAllowed}
#if Arch64Bit != ""
ArchitecturesInstallIn64BitMode={#Arch64Bit}
#endif
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Dirs]
Name: "{app}"; Permissions: users-modify
Name: "{app}\app"; Permissions: users-modify
Name: "{app}\data"; Permissions: users-modify
Name: "{app}\beatmaps"; Permissions: users-modify

[Files]
; Clean root launcher (launches app\LazerCollab.exe)
Source: "..\publish\launcher\LazerCollab.exe"; DestDir: "{app}"; Flags: ignoreversion
; All runtime binaries and dependencies neatly tucked inside app\
Source: "..\publish\{#Rid}\*"; DestDir: "{app}\app"; Excludes: "*.pdb,*.xml"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
var
  IsUpdating: Boolean;

function TryGetInstalledVersion(var Version: String): Boolean;
var
  KeyPath: String;
begin
  Result := False;
  Version := '';

  KeyPath := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7E8C4D5A-9B31-4F2C-8A6E-3D1F9C2B7270}_is1';
  if RegQueryStringValue(HKCU, KeyPath, 'DisplayVersion', Version) then
  begin
    Result := True;
    Exit;
  end;
  if RegQueryStringValue(HKLM, KeyPath, 'DisplayVersion', Version) then
  begin
    Result := True;
    Exit;
  end;

  // Also detect earlier Velopack install if present
  KeyPath := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\osu-colab';
  if RegQueryStringValue(HKCU, KeyPath, 'DisplayVersion', Version) then
  begin
    Result := True;
    Exit;
  end;
end;

function CompareVersionStrings(const V1, V2: String): Integer;
var
  P1, P2: Int64;
begin
  if StrToVersion(V1, P1) and StrToVersion(V2, P2) then
    Result := ComparePackedVersion(P1, P2)
  else
    Result := CompareStr(V1, V2);
end;

function InitializeSetup(): Boolean;
var
  InstalledVer: String;
  Cmp: Integer;
  Answer: Integer;
begin
  Result := True;
  IsUpdating := False;

  if TryGetInstalledVersion(InstalledVer) and (InstalledVer <> '') then
  begin
    Cmp := CompareVersionStrings(InstalledVer, '{#MyAppVersion}');
    if Cmp < 0 then
    begin
      Answer := MsgBox(
        'An older version of {#MyAppName} (' + InstalledVer + ') is already installed on your computer.' + #13#10#13#10 +
        'Do you want to update it to version {#MyAppVersion} immediately?',
        mbConfirmation, MB_YESNO);
      if Answer = IDNO then
        Result := False
      else
        IsUpdating := True;
    end
    else if Cmp = 0 then
    begin
      Answer := MsgBox(
        '{#MyAppName} version {#MyAppVersion} is already installed.' + #13#10#13#10 +
        'Do you want to reinstall / repair it immediately?',
        mbConfirmation, MB_YESNO);
      if Answer = IDNO then
        Result := False
      else
        IsUpdating := True;
    end
    else
    begin
      Answer := MsgBox(
        'A newer version of {#MyAppName} (' + InstalledVer + ') is already installed on your computer.' + #13#10#13#10 +
        'Do you want to downgrade to version {#MyAppVersion} immediately?',
        mbConfirmation, MB_YESNO);
      if Answer = IDNO then
        Result := False
      else
        IsUpdating := True;
    end;
  end;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if IsUpdating then
  begin
    if (PageID = wpWelcome) or (PageID = wpSelectDir) or (PageID = wpSelectTasks) or (PageID = wpReady) then
      Result := True;
  end;
end;

procedure MoveItemIfPresent(const SrcPath, DstPath: String);
begin
  if FileExists(SrcPath) then
  begin
    if not FileExists(DstPath) then
      RenameFile(SrcPath, DstPath)
    else
      DeleteFile(SrcPath);
  end
  else if DirExists(SrcPath) then
  begin
    if not DirExists(DstPath) then
      RenameFile(SrcPath, DstPath)
    else
      DelTree(SrcPath, True, True, True);
  end;
end;

procedure DeleteMatchingRootFiles(const RootDir, Pattern: String);
var
  FindRec: TFindRec;
begin
  if FindFirst(AddBackslash(RootDir) + Pattern, FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) = 0 then
          DeleteFile(AddBackslash(RootDir) + FindRec.Name);
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

procedure CleanupLegacyRootLayout(const RootDir: String);
var
  DataDir: String;
  FindRec: TFindRec;
  NameLower: String;
  DirPath: String;
begin
  DataDir := AddBackslash(RootDir) + 'data';
  ForceDirectories(DataDir);

  // 1) Migrate existing user data & settings cleanly into data\ (zero data loss).
  MoveItemIfPresent(AddBackslash(RootDir) + 'client.realm', AddBackslash(DataDir) + 'client.realm');
  MoveItemIfPresent(AddBackslash(RootDir) + 'client.realm.lock', AddBackslash(DataDir) + 'client.realm.lock');
  MoveItemIfPresent(AddBackslash(RootDir) + 'client.realm.note', AddBackslash(DataDir) + 'client.realm.note');
  MoveItemIfPresent(AddBackslash(RootDir) + 'client.realm.management', AddBackslash(DataDir) + 'client.realm.management');
  MoveItemIfPresent(AddBackslash(RootDir) + 'files', AddBackslash(DataDir) + 'files');
  MoveItemIfPresent(AddBackslash(RootDir) + 'framework.ini', AddBackslash(DataDir) + 'framework.ini');
  MoveItemIfPresent(AddBackslash(RootDir) + 'game.ini', AddBackslash(DataDir) + 'game.ini');
  MoveItemIfPresent(AddBackslash(RootDir) + 'input.json', AddBackslash(DataDir) + 'input.json');
  MoveItemIfPresent(AddBackslash(RootDir) + 'storage.ini', AddBackslash(DataDir) + 'storage.ini');
  MoveItemIfPresent(AddBackslash(RootDir) + 'logs', AddBackslash(DataDir) + 'logs');
  MoveItemIfPresent(AddBackslash(RootDir) + 'cache', AddBackslash(DataDir) + 'cache');
  MoveItemIfPresent(AddBackslash(RootDir) + 'exports', AddBackslash(DataDir) + 'exports');
  MoveItemIfPresent(AddBackslash(RootDir) + 'recent-maps.json', AddBackslash(DataDir) + 'recent-maps.json');
  MoveItemIfPresent(AddBackslash(RootDir) + 'songs-cache.json', AddBackslash(DataDir) + 'songs-cache.json');
  MoveItemIfPresent(AddBackslash(RootDir) + 'songs-folder.txt', AddBackslash(DataDir) + 'songs-folder.txt');

  // 2) Clean unused upstream osu! files inside data\.
  DeleteFile(AddBackslash(DataDir) + 'IMPORTANT READ ME.txt');
  DeleteFile(AddBackslash(DataDir) + 'online.db');
  RemoveDir(AddBackslash(DataDir) + 'screenshots');
  RemoveDir(AddBackslash(DataDir) + 'rulesets');

  // 2b) Clean previous osu!colab / osu!collab executables & shortcuts when upgrading to LazerCollab.
  DeleteFile(AddBackslash(RootDir) + 'osu!colab.exe');
  DeleteFile(AddBackslash(RootDir) + 'app\osu!colab.exe');
  DeleteFile(AddBackslash(RootDir) + 'app\osu!colab.dll');
  DeleteFile(AddBackslash(RootDir) + 'app\osu!colab.deps.json');
  DeleteFile(AddBackslash(RootDir) + 'app\osu!colab.runtimeconfig.json');
  DeleteFile(AddBackslash(RootDir) + 'osu!collab.exe');
  DeleteFile(AddBackslash(RootDir) + 'app\osu!collab.exe');
  DeleteFile(AddBackslash(RootDir) + 'app\osu!collab.dll');
  DeleteFile(AddBackslash(RootDir) + 'app\osu!collab.deps.json');
  DeleteFile(AddBackslash(RootDir) + 'app\osu!collab.runtimeconfig.json');
  DeleteFile(ExpandConstant('{autodesktop}\osu!colab.lnk'));
  DeleteFile(ExpandConstant('{autoprograms}\osu!colab.lnk'));
  DeleteFile(ExpandConstant('{autodesktop}\osu!collab.lnk'));
  DeleteFile(ExpandConstant('{autoprograms}\osu!collab.lnk'));

  // 3) Clean legacy flat runtime files from root (they now live cleanly inside app\).
  DeleteMatchingRootFiles(RootDir, '*.dll');
  DeleteMatchingRootFiles(RootDir, '*.deps.json');
  DeleteMatchingRootFiles(RootDir, '*.runtimeconfig.json');
  DeleteMatchingRootFiles(RootDir, '*.xml');
  DeleteMatchingRootFiles(RootDir, '*.ico');
  DeleteMatchingRootFiles(RootDir, '*.tmp');
  DeleteMatchingRootFiles(RootDir, '*.pdb');
  DeleteFile(AddBackslash(RootDir) + 'createdump.exe');
  DeleteFile(AddBackslash(RootDir) + 'IMPORTANT READ ME.txt');

  // 4) Remove old flat locale folders from root (keep only app\, data\, beatmaps\).
  if FindFirst(AddBackslash(RootDir) + '*', FindRec) then
  begin
    try
      repeat
        if ((FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0)
           and (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          NameLower := LowerCase(FindRec.Name);
          if (NameLower <> 'app') and (NameLower <> 'data') and (NameLower <> 'beatmaps') then
          begin
            DirPath := AddBackslash(RootDir) + FindRec.Name;
            if FileExists(AddBackslash(DirPath) + 'Humanizer.resources.dll')
               or FileExists(AddBackslash(DirPath) + 'osu.Game.Resources.resources.dll') then
              DelTree(DirPath, True, True, True);
          end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
    CleanupLegacyRootLayout(ExpandConstant('{app}'));
end;
