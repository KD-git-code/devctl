; DevCtl Inno Setup 6 Installer Script
; Per-user installation (%LOCALAPPDATA%\Programs\DevCtl) with zero UAC elevation required.
; Fixed AppId ensures upgrades install cleanly in-place while preserving %LOCALAPPDATA%\DevCtl data.

#define MyAppName "DevCtl"
#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif
#define MyAppPublisher "DevCtl"
#define MyAppExeName "DevCtl.UI.exe"
#define MyAppId "{{4E8A1C72-9D3B-4F61-B2A8-6C5E9F1D3A47}"

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=DevCtl-Setup-v{#MyAppVersion}-win-x64
SetupIconFile=..\DevCtl.UI\Assets\devctl.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
CloseApplicationsFilter=*.exe
RestartApplications=no
ChangesEnvironment=yes
UsePreviousAppDir=yes
UsePreviousGroup=yes
UsePreviousTasks=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "addpath"; Description: "Add devctl and gsw CLI shims to User PATH (recommended)"; GroupDescription: "CLI Integration:"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\DevCtl Setup Wizard"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--onboarding"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--onboarding"; Description: "Launch DevCtl First-Run Setup Wizard"; Flags: nowait postinstall skipifsilent

[Code]
function NormalizePathDir(Dir: string): string;
begin
  Result := Trim(Dir);
  while (Length(Result) > 0) and (Copy(Result, Length(Result), 1) = '\') do
    Result := Copy(Result, 1, Length(Result) - 1);
end;

procedure AddDirToUserPath(Dir: string);
var
  CurrentPath: string;
  NormDir: string;
  CheckPath: string;
  NewPath: string;
begin
  NormDir := NormalizePathDir(Dir);
  if NormDir = '' then
    Exit;

  if not RegQueryStringValue(HKCU, 'Environment', 'Path', CurrentPath) then
    CurrentPath := '';

  CheckPath := ';' + Uppercase(CurrentPath) + ';';
  if (Pos(';' + Uppercase(NormDir) + ';', CheckPath) > 0) or
     (Pos(';' + Uppercase(NormDir) + '\;', CheckPath) > 0) then
    Exit;

  if CurrentPath = '' then
    NewPath := NormDir
  else if Copy(CurrentPath, Length(CurrentPath), 1) = ';' then
    NewPath := CurrentPath + NormDir
  else
    NewPath := CurrentPath + ';' + NormDir;

  RegWriteExpandStringValue(HKCU, 'Environment', 'Path', NewPath);
end;

procedure RemoveDirFromUserPath(Dir: string);
var
  CurrentPath: string;
  NormTarget: string;
  Remaining: string;
  Part: string;
  NormPart: string;
  ResultPath: string;
  SepPos: Integer;
begin
  NormTarget := Uppercase(NormalizePathDir(Dir));
  if NormTarget = '' then
    Exit;

  if not RegQueryStringValue(HKCU, 'Environment', 'Path', CurrentPath) then
    Exit;

  Remaining := CurrentPath;
  ResultPath := '';
  while Remaining <> '' do
  begin
    SepPos := Pos(';', Remaining);
    if SepPos > 0 then
    begin
      Part := Copy(Remaining, 1, SepPos - 1);
      Delete(Remaining, 1, SepPos);
    end
    else
    begin
      Part := Remaining;
      Remaining := '';
    end;

    NormPart := Uppercase(NormalizePathDir(Part));
    if (NormPart <> '') and (NormPart <> NormTarget) then
    begin
      if ResultPath = '' then
        ResultPath := Part
      else
        ResultPath := ResultPath + ';' + Part;
    end;
  end;

  RegWriteExpandStringValue(HKCU, 'Environment', 'Path', ResultPath);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('addpath') then
    AddDirToUserPath(ExpandConstant('{app}\bin'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveDirFromUserPath(ExpandConstant('{app}\bin'));
end;
