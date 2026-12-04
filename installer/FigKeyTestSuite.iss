; FigKey Test Suite 安装包（Inno Setup 6）
; 用法：ISCC.exe /DSourceDir=<dotnet publish 输出目录> /DAppVersion=1.0.0 installer\FigKeyTestSuite.iss
; 发布命令：dotnet publish src/M57.App/M57.App.csproj -c Release -r win-x64 --self-contained true -o <SourceDir>

#ifndef SourceDir
  #error 需要通过 /DSourceDir=... 指定 dotnet publish 输出目录
#endif
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

#define AppName "FigKey Test Suite"
#define AppExe "FigKey Test Suite.exe"

[Setup]
AppId={{6F1D2C5B-8E4A-4C1F-9A7B-3D2E5F8C9A10}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=FigKey Technologies
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=FigKeyTestSuite_Setup_{#AppVersion}
SetupIconFile=..\src\M57.App\Assets\FigKeyLogo.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Dirs]
; 软件会在安装目录下保存台架配置 / 脚本 / 仪器数据，普通用户需可写
Name: "{app}\profiles"; Permissions: users-modify
Name: "{app}\scripts"; Permissions: users-modify
Name: "{app}\data"; Permissions: users-modify

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent runasoriginaluser
