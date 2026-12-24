#define MyAppName "NiteMetrics"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "gOOvER (NiteForge)"
#define MyAppURL "https://github.com/NiteForge/NiteMetrics"
#define MyAppExeName "NiteMetrics.exe"

[Setup]
AppId={{E6F8A9C2-4B71-4D9A-9A2E-1B3C5D7E9F01}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
OutputDir=..\dist
OutputBaseFilename=NiteMetrics-Setup-{#MyAppVersion}
SetupIconFile=..\src\NiteMetrics.App\Resources\icon.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
CloseApplications=force

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "autostart"; Description: "Start NiteMetrics automatically with Windows (Task Scheduler, no UAC prompt)"; GroupDescription: "Startup:"

[Files]
Source: "..\dist\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
; Register elevated Task Scheduler autostart pointing to the installed Program Files path
Filename: "schtasks.exe"; Parameters: "/Create /TN ""NiteMetrics"" /TR ""\""{app}\{#MyAppExeName}\"" --minimized"" /SC ONLOGON /RL HIGHEST /DELAY 0000:05 /F"; Flags: runhidden waituntilterminated; Tasks: autostart
; Optional launch after install
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "taskkill.exe"; Parameters: "/F /IM {#MyAppExeName}"; Flags: runhidden; RunOnceId: "KillNiteMetrics"
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""NiteMetrics"" /F"; Flags: runhidden; RunOnceId: "DeleteNiteMetricsTask"
