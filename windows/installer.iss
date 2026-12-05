; Per-user install, so AnyCast can update itself without an admin prompt.
#define AppVersion GetEnv("ANYCAST_VERSION")

[Setup]
AppId={{84F98D6B-B279-401D-800D-CB2EE9865813}
AppName=AnyCast
AppVersion={#AppVersion}
AppPublisher=AnyCast
AppPublisherURL=https://github.com/nmbrthirteen/anycast
DefaultDirName={localappdata}\Programs\AnyCast
DisableProgramGroupPage=yes
DisableDirPage=yes
PrivilegesRequired=lowest
OutputDir=out
OutputBaseFilename=AnyCast-Setup
SetupIconFile=AnyCast\AnyCast.ico
UninstallDisplayIcon={app}\AnyCast.exe
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
CloseApplications=yes

[Files]
Source: "out\AnyCast.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\AnyCast"; Filename: "{app}\AnyCast.exe"
Name: "{userdesktop}\AnyCast"; Filename: "{app}\AnyCast.exe"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Add a desktop shortcut"; Flags: unchecked

[Run]
Filename: "{app}\AnyCast.exe"; Description: "Open AnyCast"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "taskkill.exe"; Parameters: "/IM AnyCast.exe /F"; Flags: runhidden; RunOnceId: "StopAnyCast"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "AnyCast"; Flags: uninsdeletevalue dontcreatekey
