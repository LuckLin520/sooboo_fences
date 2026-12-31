; SoobooFences Inno Setup script
; 按用户安装（{localappdata}\Programs），无需管理员；支持目录选择、桌面快捷方式、开机自启（默认勾选）

#define AppName "SooBoo Fences"
#define AppPublisher "Sooboo"
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

[Setup]
AppId={{8B3F2A1E-7C9D-4E5F-A1B2-3C4D5E6F7A8B}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL=https://github.com/sooboo/SoobooFences
DefaultDirName={localappdata}\Programs\{#AppName}
DisableDirPage=no
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=output
; 产物文件名不含空格（文件名规范），与显示名 AppName 解耦
OutputBaseFilename=SooBooFences-Setup-{#AppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
; SetupIconFile 不能直接用主程序 exe，直接引用 Assets 下的完整多尺寸源图标
; （此前由 build.ps1 从 exe 提取，ExtractAssociatedIcon 只有 32x32 单帧，安装包图标发糊发虚）
#define SetupIcon "icon.ico"
#ifexist "..\Assets\icon.ico"
#define SetupIcon "..\Assets\icon.ico"
#endif
SetupIconFile={#SetupIcon}
UninstallDisplayIcon={app}\SoobooFences.exe
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64
DisableProgramGroupPage=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
; 中文语言包未随 Inno 默认安装，需手动下载 ChineseSimplified.isl 到 Inno Setup 6\Languages\ 才会启用
#ifexist "C:\Program Files (x86)\Inno Setup 6\Languages\ChineseSimplified.isl"
Name: "chs"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#endif
#ifexist "C:\Program Files\Inno Setup 6\Languages\ChineseSimplified.isl"
Name: "chs"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#endif

[Tasks]
; dontinheritcheck（且不写 checked/unchecked 类 flag 即默认勾选）：
; 全新安装与升级安装一律默认勾选，且不继承上次安装的存储状态。
; 之前用的 checkedonce 只保证首次安装默认勾选，升级时会继承上次选择——
; 若用户首次没勾、或旧版本记录中无此任务，更新向导就显示未勾选（本次故障的根因）。
; 注意：[Tasks] 里没有 checked 这个 flag（那是 [Components] 的）。
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: dontinheritcheck
Name: "startup"; Description: "开机自启"; GroupDescription: "{cm:AdditionalIcons}"; Flags: dontinheritcheck

[Files]
; 自包含目录版整体打包（主程序集已经 Obfuscar 混淆，勿单独替换 SoobooFences.dll）
Source: "..\publish\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\SoobooFences.exe"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\SoobooFences.exe"; Tasks: desktopicon

[Registry]
; Run 项名称保持旧值不变：改名会在升级场景残留两个自启项
Root: HKCU; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "SoobooFences"; ValueData: """{app}\SoobooFences.exe"""; Tasks: startup; Flags: uninsdeletevalue

[Run]
Filename: "{app}\SoobooFences.exe"; Description: "{cm:LaunchProgram,{#StringChange(AppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{app}"
