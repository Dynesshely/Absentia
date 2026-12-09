; Absentia NSIS installer script — M4 细化（图标、许可页、结束进程、自启）
; 注意：本文件一旦含中文，makensis 需要 UTF-8 BOM，写回时注意保留。

!define APP_NAME "Absentia"
!define APP_VERSION "0.1.0"
!define APP_PUBLISHER "Dynesshely"
!define APP_EXE "Absentia.exe"

Name "${APP_NAME} ${APP_VERSION}"
OutFile "..\artifacts\Absentia-${APP_VERSION}-Setup.exe"
InstallDir "$LOCALAPPDATA\Programs\${APP_NAME}"
RequestExecutionLevel user
SetCompressor /SOLID lzma

Page directory
Page instfiles

Section "Install"
  ; 安装前结束正在运行的实例，否则文件被占用
  nsExec::Exec 'taskkill /IM ${APP_EXE} /F'
  Sleep 400

  SetOutPath "$INSTDIR"
  File /r "..\artifacts\publish\*.*"
  CreateShortcut "$SMPROGRAMS\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_NAME}" "DisplayName" "${APP_NAME}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_NAME}" "DisplayVersion" "${APP_VERSION}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_NAME}" "Publisher" "${APP_PUBLISHER}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_NAME}" "UninstallString" "$INSTDIR\Uninstall.exe"
  ; 开机自启（用户级 Run 键，不要求管理员）
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "Absentia" '"$INSTDIR\${APP_EXE}"'
SectionEnd

Section "Uninstall"
  nsExec::Exec 'taskkill /IM ${APP_EXE} /F'
  Sleep 400
  Delete "$SMPROGRAMS\${APP_NAME}.lnk"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir /r "$INSTDIR"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_NAME}"
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "Absentia"
SectionEnd
