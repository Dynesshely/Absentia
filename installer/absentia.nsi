; Absentia NSIS installer script — 系统级安装（Credential Provider + 常驻服务）
; 本文件含中文，保存时必须带 UTF-8 BOM，否则 makensis 报 Bad text encoding。

!define APP_NAME "Absentia"
!define APP_VERSION "0.2.0"
!define APP_PUBLISHER "Dynesshely"
!define APP_EXE "Absentia.exe"
!define CP_CLSID "{8E4B2A1F-3C5D-4E6A-9B7F-1D2C3A4B5E6F}"
!define TASK_NAME "AbsentiaSupervisor"

Name "${APP_NAME} ${APP_VERSION}"
OutFile "..\artifacts\Absentia-${APP_VERSION}-Setup.exe"
InstallDir "$PROGRAMFILES64\${APP_NAME}"
RequestExecutionLevel admin
SetCompressor /SOLID lzma

Page directory
Page instfiles

Section "Install"
  SetRegView 64
  ; 结束旧实例，避免文件占用
  nsExec::Exec 'taskkill /IM ${APP_EXE} /F'
  nsExec::Exec 'taskkill /IM Overlay.exe /F'
  nsExec::Exec 'taskkill /IM SupervisorSvc.exe /F'
  nsExec::Exec 'schtasks /delete /tn ${TASK_NAME} /f'
  Sleep 500

  SetOutPath "$INSTDIR"
  File /r "..\artifacts\publish\*.*"

  SetOutPath "$INSTDIR\cp"
  File "..\artifacts\cp\AbsentiaCredentialProvider.dll"
  File "..\artifacts\cp-test\Supervisor.exe"
  File "..\artifacts\cp-test\Overlay.exe"
  File "..\artifacts\cp-test\SupervisorSvc.exe"
  File "..\artifacts\cp-test\TpmSeal.exe"
  File "..\tools\setup-unlock-password.ps1"

  ; 注册 Credential Provider（LogonUI 才会在锁屏时加载它）
  WriteRegStr HKLM "SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\${CP_CLSID}" "" "${APP_NAME}"
  WriteRegStr HKLM "SOFTWARE\Classes\CLSID\${CP_CLSID}\InprocServer32" "" "$INSTDIR\cp\AbsentiaCredentialProvider.dll"
  WriteRegStr HKLM "SOFTWARE\Classes\CLSID\${CP_CLSID}\InprocServer32" "ThreadingModel" "Apartment"

  ; 状态中枢：开机以 SYSTEM 启动
  nsExec::Exec 'schtasks /create /tn ${TASK_NAME} /tr "\"$INSTDIR\cp\SupervisorSvc.exe\"" /sc onstart /ru SYSTEM /rl HIGHEST /f'
  nsExec::Exec 'schtasks /run /tn ${TASK_NAME}'

  CreateShortcut "$SMPROGRAMS\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}"
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_NAME}" "DisplayName" "${APP_NAME}"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_NAME}" "DisplayVersion" "${APP_VERSION}"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_NAME}" "Publisher" "${APP_PUBLISHER}"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_NAME}" "UninstallString" "$INSTDIR\Uninstall.exe"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "${APP_NAME}" '"$INSTDIR\${APP_EXE}"'
SectionEnd

Section "Uninstall"
  SetRegView 64
  nsExec::Exec 'taskkill /IM ${APP_EXE} /F'
  nsExec::Exec 'taskkill /IM Overlay.exe /F'
  nsExec::Exec 'taskkill /IM SupervisorSvc.exe /F'
  nsExec::Exec 'schtasks /delete /tn ${TASK_NAME} /f'

  ; 注销 CP：必须在卸载时删除，否则登录界面会残留失效磁贴
  DeleteRegKey HKLM "SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\${CP_CLSID}"
  DeleteRegKey HKLM "SOFTWARE\Classes\CLSID\${CP_CLSID}"

  Delete "$SMPROGRAMS\${APP_NAME}.lnk"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir /r "$INSTDIR"
  DeleteRegKey HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_NAME}"
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "${APP_NAME}"
SectionEnd
