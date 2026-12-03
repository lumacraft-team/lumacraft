; LumaCraft Studio 安装包（Inno Setup 6+）
; 先运行 windows/scripts/publish-windows.ps1 生成 dist/LumaCraft-Studio
; 再运行 windows/scripts/build-installer.ps1 或 ISCC.exe 本文件。

#define MyAppName "LumaCraft Studio"
#define MyAppVersion "1.2.2"
#define MyAppPublisher "LumaCraft Team"
#define MyAppExeName "LumaCraft.Studio.exe"

[Setup]
AppId={{7C6D2B7E-4E42-4A0A-9C1D-5B0D6E7F8A91}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\dist\installer
OutputBaseFilename=LumaCraft-Studio-Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\LumaCraft.Studio\Assets\LumaCraft.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
LicenseFile=..\..\LICENSE
SetupLogging=yes

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加快捷方式:"; Flags: unchecked

[Files]
Source: "..\dist\LumaCraft-Studio\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; 不包含 models/*.onnx 权重；首次使用时由 LumaCraft 模型管理器按需下载并校验。
Source: "..\..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
; 可选 CUDA 运行库安装脚本（不包含 NVIDIA DLL，按需联网下载）。
Source: "..\scripts\install-cuda-runtime.ps1"; DestDir: "{app}\tools"; Flags: ignoreversion

[Icons]
; 同时注册到开始菜单根与程序组，确保“所有应用/搜索”都能看到并显示品牌图标。
Name: "{userprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0; Comment: "LumaCraft Studio"
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0; Comment: "LumaCraft Studio"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "运行 {#MyAppName}"; Flags: nowait postinstall skipifsilent

; 用户设置/模型/工作流/导出位于 %LOCALAPPDATA%\LumaCraft，卸载时默认保留。
