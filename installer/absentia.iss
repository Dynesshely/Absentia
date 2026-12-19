; Absentia Inno Setup 安装脚本 —— 系统级安装（Credential Provider + 常驻服务）
; 用法：ISCC.exe absentia.iss

#define MyAppName "Absentia"
#define MyAppVersion "0.8.0"
#define MyAppPublisher "Dynesshely"
#define MyAppExeName "Absentia.exe"
#define CP_CLSID "{{8E4B2A1F-3C5D-4E6A-9B7F-1D2C3A4B5E6F}"
#define TaskName "AbsentiaSupervisor"

[Setup]
AppId={{B7E1C4A2-9D3F-4A6B-8C1D-5E2F3A4B6C7D}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir=..\artifacts
OutputBaseFilename=Absentia-{#MyAppVersion}-Setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\Absentia.ico
SetupIconFile=..\src\Absentia.App\assets\app.ico
DisableWelcomePage=no
; 许可协议页：安装向导在欢迎页之后显示 licenses\LICENSE-AGREEMENT.txt，
; 用户必须选择「I accept the agreement / 我接受协议」才能点 Next 继续。
; 相对路径按本 .iss 所在目录（installer\）解析，与下方 [Files] 的 ..\ 写法一致。
LicenseFile=..\licenses\LICENSE-AGREEMENT.txt
; ---- 多语言 ----
; ShowLanguageDialog 默认值就是 yes，这里显式写出来：只要 [Languages] 条目多于 1 个，
; 安装程序启动时就会弹「选择语言」对话框，向导文案与安装过程文案一起切换。
ShowLanguageDialog=yes
; 默认选中的语言按 Windows 界面语言匹配各 .isl 里的 LanguageID；
; 匹配不到时回落到 [Languages] 的第一条（简体中文）。上次装过则沿用上次选择。
LanguageDetectionMethod=uilanguage
UsePreviousLanguage=yes

[Languages]
; 顺序即回退顺序：第一条 = 默认语言。
; 内置语言用 compiler: 前缀直接读编译器自带的 Languages\*.isl（不改 Inno Setup 安装目录）；
; 中文不在本地 Inno 里，用官方 issrc 仓库的 Files\Languages\*.isl 复制到 installer\languages\。
Name: "zhcn"; MessagesFile: "languages\ChineseSimplified.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "ko"; MessagesFile: "compiler:Languages\Korean.isl"
Name: "zhtw"; MessagesFile: "languages\ChineseTraditional.isl"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "autostart"; Description: "{cm:AutoStart}"; GroupDescription: "{cm:StartupGroup}"
Name: "desktopicon"; Description: "{cm:DesktopIcon}"; GroupDescription: "{cm:IconsGroup}"

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Absentia.ico"; IconIndex: 0; Comment: "{cm:IconComment}"
Name: "{group}\{cm:UninstallShortcut}"; Filename: "{uninstallexe}"; IconFilename: "{app}\Absentia.ico"; IconIndex: 0
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Absentia.ico"; IconIndex: 0; Tasks: desktopicon

[Files]
; 目录发布（PublishSingleFile=false）：libvlc 的原生库必须作为独立文件存在，
; 单文件模式会把 libvlc.dll 嵌进 exe，运行时 Core.Initialize 按磁盘路径找不到，视频放不出来。
Source: "..\\artifacts\\publish-final4\\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; 第三方许可、版权声明、LGPL 源码要约与接受协议全文（含 LicenseFile 用的 LICENSE-AGREEMENT.txt）。
; 安装后位于 {app}\licenses\，即安装包「接受协议」页显示的许可文本依据。
Source: "..\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion recursesubdirs createallsubdirs
; 快捷方式用独立的 ico 文件（而不是 exe 内嵌图标）：同路径 exe 的 shell 图标缓存可能滞后，
; 换一个新文件路径重写 .lnk 的 IconLocation，可以立刻绕开旧缓存。
Source: "..\\src\\Absentia.App\\assets\\app.ico"; DestDir: "{app}"; DestName: "Absentia.ico"; Flags: ignoreversion
; CP DLL 被 LogonUI 长期加载，用 comparetimestamp：内容没变就跳过替换，避免撞上文件锁（ignoreversion 会无条件强制替换）
Source: "..\\artifacts\\cp\\AbsentiaCredentialProvider.dll"; DestDir: "{app}\\cp"; Flags: comparetimestamp uninsneveruninstall
Source: "..\\artifacts\\cp-test\\Supervisor.exe"; DestDir: "{app}\\cp"; Flags: ignoreversion
Source: "..\\artifacts\\cp-test\\Overlay.exe"; DestDir: "{app}\\cp"; Flags: ignoreversion
Source: "..\\artifacts\\cp-test\\SupervisorSvc.exe"; DestDir: "{app}\\cp"; Flags: ignoreversion
Source: "..\\artifacts\\cp-test\\TpmSeal.exe"; DestDir: "{app}\\cp"; Flags: ignoreversion
Source: "..\\artifacts\\cp-test\\HidPoke.exe"; DestDir: "{app}\\cp"; Flags: ignoreversion
Source: "..\\artifacts\\cp-test\\HidPoke.dll"; DestDir: "{app}\\cp"; Flags: ignoreversion
Source: "..\\artifacts\\cp-test\\HidPoke.deps.json"; DestDir: "{app}\\cp"; Flags: ignoreversion
Source: "..\\artifacts\\cp-test\\HidPoke.runtimeconfig.json"; DestDir: "{app}\\cp"; Flags: ignoreversion
Source: "..\\artifacts\\cp-test\\HIDMaestro.Core.dll"; DestDir: "{app}\\cp"; Flags: ignoreversion
Source: "..\\tools\\setup-unlock-password.ps1"; DestDir: "{app}\\cp"; Flags: ignoreversion
Source: "..\\tools\\fix-supervisor-task.ps1"; DestDir: "{app}\\cp"; Flags: ignoreversion

[Registry]
; Credential Provider 注册（64 位视图由 ArchitecturesInstallIn64BitMode 保证）
Root: HKLM; Subkey: "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Authentication\\Credential Providers\\{#CP_CLSID}"; ValueType: string; ValueName: ""; ValueData: "{#MyAppName}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\\Classes\\CLSID\\{#CP_CLSID}\\InprocServer32"; ValueType: string; ValueName: ""; ValueData: "{app}\\cp\\AbsentiaCredentialProvider.dll"; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\\Classes\\CLSID\\{#CP_CLSID}\\InprocServer32"; ValueType: string; ValueName: "ThreadingModel"; ValueData: "Apartment"
; 开机自启（autostart 任务没有 unchecked，默认勾选）。原脚本只声明了任务没用它，HKCU Run 从未落地。
; 卸载时只删这一个值（uninsdeletevalue），不动 Run 下的其它条目。
Root: HKCU; Subkey: "Software\\Microsoft\\Windows\\CurrentVersion\\Run"; ValueType: string; ValueName: "Absentia"; ValueData: """{app}\Absentia.exe"""; Flags: uninsdeletevalue; Tasks: autostart

[Run]
; 以 Windows 服务方式注册并启动状态中枢（sc.exe 走 SCM，比 schtasks 可靠）
Filename: "{sys}\sc.exe"; Parameters: "create {#TaskName} binPath= ""{app}\cp\SupervisorSvc.exe"" start= auto obj= LocalSystem DisplayName= ""Absentia Supervisor"""; Flags: runhidden waituntilterminated
; SCM 故障恢复：5s / 15s / 60s 三次重启，reset=3600（1 小时无故障清计数），非零退出也触发恢复
Filename: "{sys}\sc.exe"; Parameters: "failure {#TaskName} reset= 3600 actions= restart/5000/restart/15000/restart/60000"; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "failureflag {#TaskName} 1"; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "start {#TaskName}"; Flags: runhidden waituntilterminated
; 安装收尾刷新 shell 图标缓存：ie4uinit -show 让 Explorer 重新读取图标，SHChangeNotify 在 [Code] 里再广播一次。
Filename: "{sys}\ie4uinit.exe"; Parameters: "-show"; Flags: runhidden waituntilterminated
; 向导模式：完成页勾选启动
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:RunApp}"; Flags: nowait postinstall
; 静默模式：直接启动（postinstall 在静默下不会触发，需要单独一条）
Filename: "{app}\{#MyAppExeName}"; Flags: nowait; Check: WizardSilent

[UninstallRun]
Filename: "{sys}\sc.exe"; Parameters: "stop {#TaskName}"; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "delete {#TaskName}"; Flags: runhidden

[UninstallDelete]
Type: filesandordirs; Name: "{app}"

[CustomMessages]
; 用户可见文案按语言分列；前缀就是上面 [Languages] 里定的 Name。
; 注意：.iss 里的文字不会按 LanguageCodePage 转码，本文件必须保持 UTF-8。
; {#MyAppName} 是编译期常量，会在这里就替换成 Absentia。

; ---- 简体中文 ----
zhcn.AutoStart=开机自动启动 {#MyAppName}
zhcn.StartupGroup=启动选项:
zhcn.DesktopIcon=创建桌面快捷方式
zhcn.IconsGroup=附加图标:
zhcn.IconComment=在场检测 · 缺席锁屏
zhcn.UninstallShortcut=卸载 {#MyAppName}
zhcn.RunApp=启动 {#MyAppName}

; ---- English ----
en.AutoStart=Start {#MyAppName} automatically
en.StartupGroup=Startup options:
en.DesktopIcon=Create a desktop shortcut
en.IconsGroup=Additional icons:
en.IconComment=Presence detection · lock when absent
en.UninstallShortcut=Uninstall {#MyAppName}
en.RunApp=Launch {#MyAppName}

; ---- 日本語 ----
ja.AutoStart={#MyAppName} を自動的に起動する
ja.StartupGroup=スタートアップ オプション:
ja.DesktopIcon=デスクトップにショートカットを作成する
ja.IconsGroup=追加のアイコン:
ja.IconComment=在席検知 · 不在時にロック
ja.UninstallShortcut={#MyAppName} のアンインストール
ja.RunApp={#MyAppName} を起動

; ---- 한국어 ----
ko.AutoStart={#MyAppName} 자동 시작
ko.StartupGroup=시작 옵션:
ko.DesktopIcon=바탕 화면에 바로 가기 만들기
ko.IconsGroup=추가 아이콘:
ko.IconComment=재실 감지 · 부재 시 잠금
ko.UninstallShortcut={#MyAppName} 제거
ko.RunApp={#MyAppName} 실행

; ---- 繁體中文 ----
zhtw.AutoStart=開機自動啟動 {#MyAppName}
zhtw.StartupGroup=啟動選項:
zhtw.DesktopIcon=建立桌面捷徑
zhtw.IconsGroup=附加圖示:
zhtw.IconComment=在場偵測 · 缺席鎖定
zhtw.UninstallShortcut=解除安裝 {#MyAppName}
zhtw.RunApp=啟動 {#MyAppName}

; ---- Français ----
fr.AutoStart=Démarrer {#MyAppName} automatiquement
fr.StartupGroup=Options de démarrage :
fr.DesktopIcon=Créer un raccourci sur le Bureau
fr.IconsGroup=Icônes supplémentaires :
fr.IconComment=Détection de présence · verrouillage en cas d'absence
fr.UninstallShortcut=Désinstaller {#MyAppName}
fr.RunApp=Lancer {#MyAppName}

; ---- Deutsch ----
de.AutoStart={#MyAppName} automatisch starten
de.StartupGroup=Startoptionen:
de.DesktopIcon=Desktop-Verknüpfung erstellen
de.IconsGroup=Zusätzliche Symbole:
de.IconComment=Anwesenheitserkennung · Sperren bei Abwesenheit
de.UninstallShortcut={#MyAppName} deinstallieren
de.RunApp={#MyAppName} starten

; ---- Español ----
es.AutoStart=Iniciar {#MyAppName} automáticamente
es.StartupGroup=Opciones de inicio:
es.DesktopIcon=Crear un acceso directo en el escritorio
es.IconsGroup=Iconos adicionales:
es.IconComment=Detección de presencia · bloqueo en ausencia
es.UninstallShortcut=Desinstalar {#MyAppName}
es.RunApp=Iniciar {#MyAppName}

[Code]
var
  ResultCode: Integer;

// 告诉 shell 图标已变更（SHCNE_ASSOCCHANGED = 0x08000000，SHCNF_IDLIST = 0，两项都是 nil）。
// 安装器通过新的 .lnk IconFilename 绕开旧缓存后，再广播一次让 Explorer 立即重绘。
procedure SHChangeNotify(wEventID: Integer; uFlags: Integer; dwItem1: Integer; dwItem2: Integer);
  external 'SHChangeNotify@shell32.dll stdcall';

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    SHChangeNotify($08000000, 0, 0, 0);
end;

// 安装器以管理员运行，必须在复制文件前结束旧实例，
// 否则 SupervisorSvc.exe（SYSTEM 进程）被占用会报 DeleteFile failed; code 5。
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  // 关键：sc stop 是异步的，服务没停完会重新拉起 overlay，导致 Overlay.exe 被占用、
  // 复制文件时报 DeleteFile failed; code 5。所以每一步之间都要等。
  Exec('schtasks.exe', '/delete /tn {#TaskName} /f', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  Exec('sc.exe', 'stop {#TaskName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(2500);

  Exec('sc.exe', 'delete {#TaskName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(800);

  Exec('taskkill.exe', '/IM {#MyAppExeName} /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill.exe', '/IM Overlay.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill.exe', '/IM Supervisor.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill.exe', '/IM SupervisorSvc.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  // CP DLL 被 LogonUI 加载着，不结束它就无法替换（DeleteFile failed; code 5）。
  // 但只杀进程不够：系统会立刻重建 LogonUI 并再次加载已注册的 CP，文件仍然锁着。
  // 所以要先把 CP 注销掉，再杀 —— 重建出来的 LogonUI 就不会加载我们的 DLL 了。
  Exec('regsvr32.exe', '/u /s "' + ExpandConstant('{app}\cp\AbsentiaCredentialProvider.dll') + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(800);
  Exec('taskkill.exe', '/IM LogonUI.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(2000);

  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  // 卸载前结束本产品进程，避免文件占用
  Exec('taskkill.exe', '/IM {#MyAppExeName} /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill.exe', '/IM Overlay.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill.exe', '/IM SupervisorSvc.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := True;
end;
