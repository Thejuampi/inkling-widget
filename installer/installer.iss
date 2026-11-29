[Setup]
AppId={{E1D6B1B6-1F56-4B0A-9A12-FF850EE122E8}
AppName=Inkling Widget
AppVersion={#WidgetVersion}
DefaultDirName={localappdata}\Programs\Inkling Widget
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
MinVersion=10.0
DisableProgramGroupPage=yes
AppMutex=Local\InklingWidget.Dashboard
UninstallDisplayIcon={app}\InklingWidget.exe
OutputBaseFilename=InklingWidget-Setup-{#WidgetVersion}-x64
SourceDir={#StageDir}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "InklingWidget.exe"; DestDir: "{app}"; Flags: ignoreversion

[InstallDelete]
Type: files; Name: "{app}\backend\__init__.py"; Check: LegacyRuntimeInstalled
Type: files; Name: "{app}\backend\copilot_activity.py"; Check: LegacyRuntimeInstalled
Type: files; Name: "{app}\backend\dashboard_backend.py"; Check: LegacyRuntimeInstalled
Type: files; Name: "{app}\backend\inventory.py"; Check: LegacyRuntimeInstalled
Type: files; Name: "{app}\backend\service.py"; Check: LegacyRuntimeInstalled
Type: filesandordirs; Name: "{app}\python"; Check: LegacyRuntimeInstalled

[Icons]
Name: "{autoprograms}\Inkling Widget"; Filename: "{app}\InklingWidget.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\Inkling Widget"; Filename: "{app}\InklingWidget.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\InklingWidget.exe"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,Inkling Widget}"; Flags: nowait postinstall skipifsilent

[Code]
var
  RemoveLegacyRuntime: Boolean;

function LegacyRuntimeInstalled: Boolean;
begin
  Result := RemoveLegacyRuntime;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  PreviousLocation: String;
begin
  RemoveLegacyRuntime :=
    RegQueryStringValue(HKCU,
      'Software\Microsoft\Windows\CurrentVersion\Uninstall\{E1D6B1B6-1F56-4B0A-9A12-FF850EE122E8}_is1',
      'InstallLocation', PreviousLocation) and
    (CompareText(RemoveBackslashUnlessRoot(PreviousLocation), ExpandConstant('{app}')) = 0) and
    FileExists(ExpandConstant('{app}\python\python314._pth')) and
    FileExists(ExpandConstant('{app}\backend\dashboard_backend.py'));
  Result := '';
end;
