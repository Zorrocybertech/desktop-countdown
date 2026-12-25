; 桌面倒计时 - Inno Setup 安装脚本
#define MyAppName "桌面倒计时"
#define MyAppVersion "2.0.2"
#define MyAppPublisher "Zorrocybertech"
#define MyAppExeName "桌面倒计时.exe"
#define MyAppId "{{6F3A8C21-9D4E-4B7A-8E12-5C9F0A1D3E77}"

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\桌面倒计时
DefaultGroupName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
OutputDir=.
OutputBaseFilename=桌面倒计时_安装包_v2.0.2
SetupIconFile=source\countdown.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64
PrivilegesRequired=admin
ChangesAssociations=yes
DisableProgramGroupPage=yes
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "chinese"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "快捷方式:"
Name: "autoStart"; Description: "开机自动启动（可在任务管理器中关闭）"; GroupDescription: "快捷方式:"

[Files]
; 主程序与界面文件
Source: "source\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "source\countdown.html"; DestDir: "{app}"; Flags: ignoreversion
Source: "source\countdown.ico"; DestDir: "{app}"; Flags: ignoreversion
; WebView2 引导程序（安装时按需运行，装完不留在目标目录）
Source: "source\MicrosoftEdgeWebview2Setup.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\countdown.ico"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\countdown.ico"; Tasks: desktopicon

[Registry]
; 开机自启：仅对安装用户生效，带 --minimized 启动后直接进托盘；卸载时清理
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "DesktopCountdown"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Flags: uninsdeletevalue; Tasks: autoStart

[Run]
; 检测 WebView2 Runtime 是否已安装，未安装则静默安装引导程序
Filename: "{tmp}\MicrosoftEdgeWebview2Setup.exe"; Parameters: "/silent /install"; Flags: waituntilterminated skipifdoesntexist; Check: NeedWebView2; StatusMsg: "正在安装 WebView2 运行时，请稍候..."
; 安装完成可选启动程序
Filename: "{app}\{#MyAppExeName}"; Description: "立即运行 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
procedure SHChangeNotify(wEventId: Integer; uFlags: Cardinal; dwItem1: Integer; dwItem2: Integer);
external 'SHChangeNotify@shell32.dll stdcall';

// 覆盖安装后主动刷新 Explorer 图标缓存，确保桌面/开始菜单快捷方式立即显示新图标
procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    SHChangeNotify($08000000, $0000, 0, 0); // SHCNE_ASSOCCHANGED / SHCNF_IDLIST
end;

// 检测 WebView2 Runtime 是否已安装（通过注册表判断）
function NeedWebView2(): Boolean;
var
  installed: Cardinal;
begin
  Result := False;
  if RegQueryDWordValue(HKEY_LOCAL_MACHINE,
       'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}',
       'pv', installed) then
  begin
    // pv 为 0 表示未安装
    Result := (installed = 0);
  end
  else
  begin
    Result := True;
  end;
end;
