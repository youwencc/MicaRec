; Inno Setup 6 安装脚本。先运行 build\publish.ps1 生成 publish\ 目录，再用 Inno Setup 编译本文件。
#define AppName "MicaRec"
#define AppVersion "1.26"
; 主程序文件名必须与 csproj 的 <AssemblyName> 一致（MicaRec），
; 原来写的是 ScreenRecorder.exe，安装后快捷方式指向不存在的文件，点了没反应。
#define AppExe "MicaRec.exe"

[Setup]
AppId={{6F1C2A4E-9B3D-4E57-8A21-5D0C7E9B1A42}
AppName={#AppName}
AppVerName={#AppName} · 轻录屏 {#AppVersion}
AppVersion={#AppVersion}
AppPublisher=ScreenRecorder
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir=..\dist
OutputBaseFilename=ScreenRecorder-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
UninstallDisplayIcon={app}\{#AppExe}
WizardStyle=modern

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "快捷方式:"; Flags: unchecked

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "启动 {#AppName}"; Flags: nowait postinstall skipifsilent
