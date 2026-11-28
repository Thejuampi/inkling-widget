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
Source: "backend\*.py"; DestDir: "{app}\backend"; Flags: ignoreversion
Source: "python\*"; DestDir: "{app}\python"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{autoprograms}\Inkling Widget"; Filename: "{app}\InklingWidget.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\Inkling Widget"; Filename: "{app}\InklingWidget.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\InklingWidget.exe"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,Inkling Widget}"; Flags: nowait postinstall skipifsilent
