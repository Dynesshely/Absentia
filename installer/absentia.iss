; Absentia Inno Setup 安装脚本 —— 系统级安装（Credential Provider + 常驻服务）
; 用法：ISCC.exe absentia.iss

#define MyAppName "Absentia"
#define MyAppVersion "0.2.0"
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
UninstallDisplayIcon={app}\\{#MyAppExeName}
SetupIconFile=
DisableWelcomePage=no

[Tasks]
Name: "autostart"; Description: "开机自动启动 Absentia"; GroupDescription: "启动选项:"

[Files]
Source: "..\\artifacts\\publish\\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\\artifacts\\cp\\AbsentiaCredentialProvider.dll"; DestDir: "{app}\\cp"; Flags: ignoreversion
Source: "..\\artifacts\\cp-test\\Supervisor.exe"; DestDir: "{app}\\cp"; Flags: ignoreversion
Source: "..\\artifacts\\cp-test\\Overlay.exe"; DestDir: "{app}\\cp"; Flags: ignoreversion
Source: "..\\artifacts\\cp-test\\SupervisorSvc.exe"; DestDir: "{app}\\cp"; Flags: ignoreversion
Source: "..\\artifacts\\cp-test\\TpmSeal.exe"; DestDir: "{app}\\cp"; Flags: ignoreversion
Source: "..\\tools\\setup-unlock-password.ps1"; DestDir: "{app}\\cp"; Flags: ignoreversion

[Registry]
; Credential Provider 注册（64 位视图由 ArchitecturesInstallIn64BitMode 保证）
Root: HKLM; Subkey: "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Authentication\\Credential Providers\\{#CP_CLSID}"; ValueType: string; ValueName: ""; ValueData: "{#MyAppName}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\\Classes\\CLSID\\{#CP_CLSID}\\InprocServer32"; ValueType: string; ValueName: ""; ValueData: "{app}\\cp\\AbsentiaCredentialProvider.dll"; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\\Classes\\CLSID\\{#CP_CLSID}\\InprocServer32"; ValueType: string; ValueName: "ThreadingModel"; ValueData: "Apartment"

[Run]
; 状态中枢：开机以 SYSTEM 启动
Filename: "schtasks.exe"; Parameters: "/create /tn {#TaskName} /tr ""{app}\\cp\\SupervisorSvc.exe"" /sc onstart /ru SYSTEM /rl HIGHEST /f"; Flags: runhidden waituntilterminated
Filename: "schtasks.exe"; Parameters: "/run /tn {#TaskName}"; Flags: runhidden waituntilterminated
Filename: "{app}\\{#MyAppExeName}"; Description: "启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "schtasks.exe"; Parameters: "/end /tn {#TaskName}"; Flags: runhidden
Filename: "schtasks.exe"; Parameters: "/delete /tn {#TaskName} /f"; Flags: runhidden

[UninstallDelete]
Type: filesandordirs; Name: "{app}"

[Code]
var
  ResultCode: Integer;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ExePath: String;
begin
  if CurStep = ssPostInstall then
  begin
    ExePath := ExpandConstant('{app}\cp\SupervisorSvc.exe');
    Log('Creating scheduled task for: ' + ExePath);

    if not Exec('schtasks.exe',
      '/create /tn {#TaskName} /tr "' + ExePath + '" /sc onstart /ru SYSTEM /rl HIGHEST /f',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
      Log('schtasks create failed to launch, code=' + IntToStr(ResultCode))
    else
      Log('schtasks create exit=' + IntToStr(ResultCode));

    if not Exec('schtasks.exe', '/run /tn {#TaskName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
      Log('schtasks run failed to launch')
    else
      Log('schtasks run exit=' + IntToStr(ResultCode));
  end;
end;

function InitializeUninstall(): Boolean;
begin
  // 卸载前结束本产品进程，避免文件占用
  Exec('taskkill.exe', '/IM {#MyAppExeName} /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill.exe', '/IM Overlay.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill.exe', '/IM SupervisorSvc.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := True;
end;
